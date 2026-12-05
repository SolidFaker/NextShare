import { pasteboard, BusinessError } from '@kit.BasicServicesKit';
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
   * 文件管理器复制文件时，剪贴板可能是 text/uri，也可能是一条 text/want
   * （URI 藏在 Want 里），两种都要认，否则会静默什么也不做。
   */
  private static collectFileUris(data: pasteboard.PasteData): string[] {
    const uris: string[] = [];
    for (let index = 0; index < data.getRecordCount(); index++) {
      const record = data.getRecord(index);
      if (record.mimeType === pasteboard.MIMETYPE_TEXT_URI && record.uri.length > 0) {
        uris.push(record.uri);
        continue;
      }
      if (record.mimeType === pasteboard.MIMETYPE_TEXT_WANT) {
        const wantUri = record.want?.uri;
        if (typeof wantUri === 'string' && wantUri.length > 0) {
          uris.push(wantUri);
        }
      }
    }
    return uris;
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
  async materialize(uris: string[], targetDir: string): Promise<string[]> {
    if (uris.length === 0) {
      return [];
    }

    // 每次复制落到独立子目录，文件本身保留原名：
    // 文件名会成为对端看到的文件名，不能带上去重前缀。
    const batchDir = `${targetDir}/${Date.now()}-${Math.floor(Math.random() * 1000000)}`;
    ClipboardSyncController.ensureDirectory(batchDir);
    const paths: string[] = [];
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
      if (isDirectory) {
        throw new Error('暂不支持发送文件夹，请选择文件。');
      }

      // 文件名会成为对端看到的文件名，只在同一批内重名时才加序号。
      let name = ClipboardSyncController.fileNameOf(uri);
      const sameName = counts.get(name) ?? 0;
      counts.set(name, sameName + 1);
      if (sameName > 0) {
        name = `${sameName + 1}-${name}`;
      }
      const dest = `${batchDir}/${name}`;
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
      paths.push(dest);
    }
    return paths;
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
