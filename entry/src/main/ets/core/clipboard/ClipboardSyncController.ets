import { pasteboard, BusinessError } from '@kit.BasicServicesKit';
import { FileToSend } from '../network/ChannelMessages';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { fileIo as fs, fileUri, Environment } from '@kit.CoreFileKit';

const DOMAIN = 0x0001;
const TAG = 'NextShare';

export class ClipboardSyncController {
  private readonly board: pasteboard.SystemPasteboard = pasteboard.getSystemPasteboard();
  private readonly onUpdate: () => void;
  private onLocalText?: (text: string) => void;
  private onLocalFiles?: (uris: string[]) => void;
  private onError?: (message: string) => void;
  private listening = false;
  private readVersion = 0;
  private lastText?: string;
  private lastFiles?: string;

  constructor() {
    this.onUpdate = () => {
      this.publishCurrent().catch((error: Error) => {
        this.onError?.(`读取剪贴板失败：${error.message}`);
      });
    };
  }

  start(onLocalText: (text: string) => void, onLocalFiles: (uris: string[]) => void,
    onError: (message: string) => void): void {
    if (this.listening) {
      return;
    }
    this.onLocalText = onLocalText;
    this.onLocalFiles = onLocalFiles;
    this.onError = onError;
    this.board.on('update', this.onUpdate);
    this.listening = true;
  }

  stop(): void {
    if (!this.listening) {
      return;
    }
    this.board.off('update', this.onUpdate);
    this.listening = false;
    this.readVersion++;
  }

  reset(): void {
    this.lastText = undefined;
    this.lastFiles = undefined;
    this.readVersion++;
  }

  async readText(): Promise<string | undefined> {
    const data = await this.board.getData();
    return data.getPrimaryText() as string | undefined;
  }

  /** 剪贴板里是文件（文件管理器中复制）时，取回 file URI 列表。 */
  async readFileUris(): Promise<string[]> {
    const data = await this.board.getData();
    return ClipboardSyncController.collectFileUris(data);
  }

  /**
   * 从剪贴板取出文件 URI。
   *
   * 系统给出的形态不止一种：最常见是一条 text/uri；也可能是一条 text/want
   * （URI 藏在 Want 里）；多选复制时还可能把多个地址塞进同一条记录的文本里。
   * 这些都认，否则会静默什么都不做。
   */
  private static collectFileUris(data: pasteboard.PasteData): string[] {
    const uris: string[] = [];
    for (let index = 0; index < data.getRecordCount(); index++) {
      const record = data.getRecord(index);
      if (record.mimeType === pasteboard.MIMETYPE_TEXT_URI && record.uri.length > 0) {
        ClipboardSyncController.pushUris(uris, record.uri);
        continue;
      }
      if (record.mimeType === pasteboard.MIMETYPE_TEXT_WANT) {
        const wantUri = record.want?.uri;
        if (typeof wantUri === 'string' && wantUri.length > 0) {
          ClipboardSyncController.pushUris(uris, wantUri);
        }
      }
    }
    return uris;
  }

  /** 一条记录里可能用换行拼了多个地址；逐个拆开，避免把整串当成一个路径。 */
  private static pushUris(target: string[], raw: string): void {
    for (const part of raw.split(/[\r\n]+/)) {
      const uri = part.trim();
      if (uri.length > 0) {
        target.push(uri);
      }
    }
  }

  async publishCurrent(): Promise<void> {
    const version = ++this.readVersion;
    const data = await this.board.getData();
    if (version !== this.readVersion) {
      return;
    }

    const uris = ClipboardSyncController.collectFileUris(data);

    if (uris.length > 0) {
      const signature = uris.join('\n');
      if (signature === this.lastFiles) {
        return;
      }
      this.lastFiles = signature;
      this.lastText = undefined;
      this.onLocalFiles?.(uris);
      return;
    }

    const text = data.getPrimaryText() as string | undefined;
    if (typeof text !== 'string' || text.length === 0 || text === this.lastText) {
      return;
    }
    this.lastText = text;
    this.lastFiles = undefined;
    this.onLocalText?.(text);
  }

  /**
   * 只同步文本。
   * 连接建立时用它：剪贴板里可能还留着上一轮从对端收到的文件，
   * 全量发布会把那个文件又发回去，两端来回倒腾。
   */
  async publishCurrentTextOnly(): Promise<void> {
    const version = ++this.readVersion;
    const data = await this.board.getData();
    if (version !== this.readVersion) {
      return;
    }

    const text = data.getPrimaryText() as string | undefined;
    if (typeof text !== 'string' || text.length === 0 || text === this.lastText) {
      return;
    }
    this.lastText = text;
    this.lastFiles = undefined;
    this.onLocalText?.(text);
  }

  async applyRemote(text: string): Promise<void> {
    if (text.length === 0 || text === this.lastText) {
      return;
    }
    this.readVersion++;
    this.lastText = text;
    this.lastFiles = undefined;
    try {
      await this.board.setData(pasteboard.createData(pasteboard.MIMETYPE_TEXT_PLAIN, text));
    } catch (error) {
      this.lastText = undefined;
      this.onError?.(`写入鸿蒙剪贴板失败：${(error as Error).message}`);
    }
  }

  /**
   * 把剪贴板里的文件复制进应用沙箱再发送。
   *
   * 直接让 worker 去读外部 URI 不可靠：跨应用 URI 的读权限取决于系统授予，
   * 而且源文件可能在传输途中被改动或被回收。先落地一份自己的副本最稳。
   *
   * 注意 fs.copy 的两个入参都必须是 URI：官方示例会先用
   * fileUri.getUriFromPath 把沙箱路径转成 URI。直接传路径会被当成 URI 解析，
   * 报出与真实原因无关的 "file exists"。
   */
  async materialize(uris: string[], targetDir: string): Promise<FileToSend[]> {
    if (uris.length === 0) {
      return [];
    }

    // 每次复制落到独立子目录，文件本身保留原名：
    // 文件名会成为对端看到的文件名，不能带上去重前缀。
    const batchDir = `${targetDir}/${Date.now()}-${Math.floor(Math.random() * 1000000)}`;
    ClipboardSyncController.ensureDirectory(batchDir);
    const files: FileToSend[] = [];
    const counts: Map<string, number> = new Map();
    for (let index = 0; index < uris.length; index++) {
      const uri = uris[index];
      // 目录判断只是优化：拿不到元数据就照常尝试复制，别让探测本身把流程掐死。
      let isDirectory = false;
      try {
        isDirectory = fs.statSync(uri).isDirectory();
      } catch (probeError) {
        isDirectory = false;
      }

      // 顶层名会成为对端看到的名称，只在同一批内重名时才加序号。
      let topName = ClipboardSyncController.fileNameOf(uri);
      const sameName = counts.get(topName) ?? 0;
      counts.set(topName, sameName + 1);
      if (sameName > 0) {
        topName = `${sameName + 1}-${topName}`;
      }

      if (isDirectory) {
        // 文件夹按相对路径展开：对端据此还原目录结构。
        const collected = await ClipboardSyncController.collectDirectory(uri, batchDir, topName);
        if (collected.length === 0) {
          // 空目录或读不到内容：明确报错，别让调用方以为发送成功。
          throw new Error(`文件夹「${topName}」是空的，或没有读取权限。`);
        }
        for (const item of collected) {
          files.push(item);
        }
        continue;
      }

      const dest = `${batchDir}/${topName}`;
      try {
        await ClipboardSyncController.copyInto(uri, dest);
      } catch (error) {
        // 把现场落到沙箱里：真机上用 hdc file recv 取回即可定位。
        ClipboardSyncController.appendLog(`${targetDir}/error.log`,
          `[${new Date().toISOString()}] uri=${uri}\n` +
          `  converted=${ClipboardSyncController.describePath(uri)}\n` +
          `  error=${(error as Error).message}\n`);
        throw error as Error;
      }
      const single: FileToSend = { path: dest, name: topName };
      files.push(single);
    }
    return files;
  }

  /**
   * 递归展开一个目录：把每个文件复制进批次目录并保留相对路径，
   * 返回的名称形如 `文件夹/子目录/文件.ext`，对端据此还原结构。
   * 空目录不会被传输（虚拟文件剪贴板只描述文件）。
   */
  private static async collectDirectory(uri: string, batchDir: string,
    topName: string): Promise<FileToSend[]> {
    const collected: FileToSend[] = [];
    // listFileSync 只认沙箱路径：先做一次 URI → 路径的转换，
    // 否则列目录会直接抛错、被上面的 catch 吞掉，最终一个文件都收集不到。
    const rootPath = ClipboardSyncController.toSandboxPath(uri);
    let firstError = '';

    const walk = async (currentPath: string, relative: string): Promise<void> => {
      let names: string[] = [];
      try {
        names = fs.listFileSync(currentPath);
      } catch (error) {
        if (firstError.length === 0) {
          firstError = `${(error as BusinessError).code} ${(error as Error).message}`;
        }
        return;
      }

      for (const name of names) {
        const childPath = `${currentPath}/${name}`;
        const childRelative = relative.length === 0 ? name : `${relative}/${name}`;
        let isDirectory = false;
        try {
          isDirectory = fs.statSync(childPath).isDirectory();
        } catch (error) {
          isDirectory = false;
        }

        if (isDirectory) {
          await walk(childPath, childRelative);
          continue;
        }

        const displayName = `${topName}/${childRelative}`;
        const dest = `${batchDir}/${displayName}`;
        try {
          ClipboardSyncController.ensureDirectory(dest.substring(0, dest.lastIndexOf('/')));
          // 源已经是路径，直接按路径复制，省掉一次注定失败的 URI 尝试。
          await ClipboardSyncController.copyPathInto(childPath, dest);
          collected.push({ path: dest, name: displayName });
        } catch (error) {
          // 单个文件失败不连累整批，最后按实际收集到的清单发送。
          ClipboardSyncController.appendLog(`${batchDir}/error.log`,
            `[${new Date().toISOString()}] 跳过 ${childPath}: ${(error as Error).message}\n`);
        }
      }
    };

    await walk(rootPath, '');
    if (collected.length === 0) {
      ClipboardSyncController.appendLog(`${batchDir}/error.log`,
        `[${new Date().toISOString()}] 目录展开为空 uri=${uri} path=${rootPath} ` +
        `error=${firstError.length > 0 ? firstError : '(目录下没有文件)'}\n`);
    }
    return collected;
  }

  /** 把 URI 转成沙箱路径；转换失败就原样返回，交给后续调用报错。 */
  private static toSandboxPath(uri: string): string {
    try {
      return new fileUri.FileUri(uri).path;
    } catch (error) {
      return uri;
    }
  }

  /** 源是沙箱路径时的复制：先直接拷，失败再退回按流复制。 */
  private static async copyPathInto(sourcePath: string, destPath: string): Promise<void> {
    try {
      fs.copyFileSync(sourcePath, destPath);
      return;
    } catch (error) {
      ClipboardSyncController.copyByStream(sourcePath, destPath);
    }
  }

  /** 记录一个可诊断的路径：转换成功就写真实路径，失败写错误码。 */
  private static describePath(uri: string): string {
    try {
      return new fileUri.FileUri(uri).path;
    } catch (error) {
      return `<转换失败 code=${(error as BusinessError).code}>`;
    }
  }

  /** 只保留最近一次失败：TRUNC 覆盖写，避免日志无限增长。 */
  private static appendLog(path: string, text: string): void {
    try {
      const file = fs.openSync(path,
        fs.OpenMode.READ_WRITE | fs.OpenMode.CREATE | fs.OpenMode.TRUNC);
      try {
        fs.writeSync(file.fd, text);
      } finally {
        fs.closeSync(file);
      }
    } catch (error) {
      // 诊断日志写不进去也不该影响主流程。
    }
  }

  /**
   * 先把文件复制进沙箱，三级兜底。
   *
   * 1. fs.copy(uri, uri)：跨 URI 拷贝通道，权限要求最严，对 file://docs 常报 ENOENT
   * 2. FileUri.path 转成沙箱路径后按普通文件复制：公共目录 URI 的正规用法
   * 3. 手工按流复制：前两级都因"元数据取不到"失败时的最后手段
   * 三级都失败才上报，并带上各自的错误码，便于区分是权限还是形态问题。
   */
  private static async copyInto(uri: string, destPath: string): Promise<void> {
    let copyCode = '-';
    try {
      await fs.copy(uri, fileUri.getUriFromPath(destPath));
      return;
    } catch (error) {
      copyCode = String((error as BusinessError).code);
    }

    let pathCode = '-';
    try {
      const rawPath = new fileUri.FileUri(uri).path;
      fs.copyFileSync(rawPath, destPath);
      return;
    } catch (error) {
      pathCode = String((error as BusinessError).code);
    }

    let streamCode = '-';
    try {
      ClipboardSyncController.copyByStream(uri, destPath);
      return;
    } catch (error) {
      streamCode = String((error as BusinessError).code);
    }

    throw new Error(`读取失败（copy=${copyCode} path=${pathCode} stream=${streamCode}）来源：` +
      ClipboardSyncController.describe(uri));
  }

  private static copyByStream(uri: string, destPath: string): void {
    const source = fs.openSync(uri, fs.OpenMode.READ_ONLY);
    try {
      const target = fs.openSync(destPath,
        fs.OpenMode.READ_WRITE | fs.OpenMode.CREATE | fs.OpenMode.TRUNC);
      try {
        const buffer = new ArrayBuffer(64 * 1024);
        while (true) {
          const read = fs.readSync(source.fd, buffer);
          if (read <= 0) {
            break;
          }
          fs.writeSync(target.fd, buffer.slice(0, read));
        }
      } finally {
        fs.closeSync(target);
      }
    } finally {
      fs.closeSync(source);
    }
  }

  /** 只暴露协议与文件名，避免把用户的完整路径打到界面上。 */
  private static describe(uri: string): string {
    const match = uri.match(/^([a-zA-Z0-9+\-.]+):\/\/([^/]*)/);
    const scheme = match ? `${match[1]}://${match[2]}` : '无协议头';
    return `${scheme} · ${ClipboardSyncController.fileNameOf(uri)}`;
  }

  /**
   * 确保目录存在。
   *
   * 注意不能用 fs.accessSync 做探测：它对不存在的路径返回布尔 false 而不是抛异常，
   * 早先写成 try { accessSync } catch { mkdirSync } 就变成了永远不建目录的空操作，
   * 于是后续复制全部以 ENOENT 失败，而源文件本身完全正常。
   */
  private static ensureDirectory(path: string): void {
    try {
      fs.mkdirSync(path, true);
    } catch (error) {
      // 13900015 = EEXIST：目录已经在了，不算失败。
      if ((error as BusinessError).code !== 13900015) {
        throw error as Error;
      }
    }
  }

  /**
   * 从 URI 里取出文件名。URI 的末段是百分号编码的（空格会变成 %20），
   * 不解码就会得到一个带 %20 的文件名。
   */
  private static fileNameOf(uri: string): string {
    const cut = uri.lastIndexOf('/');
    let name = cut >= 0 ? uri.substring(cut + 1) : uri;
    const query = name.search(/[?#]/);
    if (query >= 0) {
      name = name.substring(0, query);
    }
    try {
      name = decodeURIComponent(name);
    } catch (error) {
      // 非法转义时保留原样，不要因为命名问题让整次传输失败。
    }
    return name.length > 0 ? name : 'file';
  }

  /**
   * 把收到的文件放到剪贴板（text/uri），用户在文件管理器里可以直接粘贴。
   * 系统对跨应用粘贴 file URI 的支持取决于权限授予，失败时仍保留落盘路径提示。
   */
  async applyRemoteFiles(paths: string[]): Promise<void> {
    if (paths.length === 0) {
      return;
    }
    try {
      // 多个文件必须写成多条 text/uri 记录：只放一条的话，粘贴方只能拿到第一个文件。
      const data: pasteboard.PasteData = pasteboard.createData(pasteboard.MIMETYPE_TEXT_URI,
        fileUri.getUriFromPath(paths[0]));
      for (let index = 1; index < paths.length; index++) {
        data.addRecord(pasteboard.createRecord(pasteboard.MIMETYPE_TEXT_URI,
          fileUri.getUriFromPath(paths[index])));
      }

      this.readVersion++;
      this.lastFiles = paths.length === 1
        ? fileUri.getUriFromPath(paths[0])
        : `${paths.length} 个文件`;
      this.lastText = undefined;
      await this.board.setData(data);
    } catch (error) {
      this.onError?.(`写入文件剪贴板失败：${(error as Error).message}`);
    }
  }
}
