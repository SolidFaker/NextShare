import { fileIo as fs } from '@kit.CoreFileKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { util } from '@kit.ArkTS';
import { FileEntry, FileSink } from '../network/ChannelSession';

interface ReceivedEntry {
  name: string;
  size: number;
  path: string;
}

interface IncomingTransfer {
  directory: string;
  entries: ReceivedEntry[];
  files: fs.File[];
  written: number[];
}

/**
 * 收到文件的落盘实现。分块同步写入：接收侧的帧按序处理，异步写入会让相邻块乱序。
 * 校验失败一律清理目录，不留半截文件。
 */
export class ReceivedFileStore implements FileSink {
  /** 落盘合并粒度：字段初始化会读它，必须声明在最前面。 */
  private static readonly FLUSH_BYTES: number = 1024 * 1024;
  /** 进度回调：只在百分比变化时触发，供界面显示。 */
  onProgress?: (percent: number, doneMb: number, totalMb: number) => void;
  /** 落盘攒批缓冲：复用同一块，按文件切换时清空。 */
  private readonly scratch: Uint8Array = new Uint8Array(ReceivedFileStore.FLUSH_BYTES);
  private scratchLength: number = 0;
  private scratchTransfer: number = -1;
  private scratchFile: number = -1;
  private scratchFd: number = -1;
  private progressBytes: Map<number, number> = new Map();
  private progressPercent: Map<number, number> = new Map();
  private readonly root: string;
  private readonly transfers: Map<number, IncomingTransfer> = new Map();

  constructor(root: string) {
    this.root = root;
  }

  accept(transferId: number, files: FileEntry[]): void {
    if (files.length === 0 || files.length > ReceivedFileStore.MAX_FILES) {
      throw new Error('invalid_file_list');
    }

    for (const file of files) {
      if (file.size < 0) {
        throw new Error('invalid_file_size');
      }
    }

    this.abort(transferId, 'superseded');

    const directory = `${this.root}/${transferId}`;
    fs.mkdirSync(directory, true);
    const transfer: IncomingTransfer = { directory, entries: [], files: [], written: [] };
    try {
      for (const file of files) {
        // 名称可能带相对路径（对端复制的是文件夹），保留层级并逐段清理。
        const name = ReceivedFileStore.sanitizeRelativePath(file.name);
        const path = `${directory}/${name}`;
        const parent = path.substring(0, path.lastIndexOf('/'));
        if (parent.length > directory.length) {
          fs.mkdirSync(parent, true);
        }

        const handle = fs.openSync(path,
          fs.OpenMode.READ_WRITE | fs.OpenMode.CREATE | fs.OpenMode.TRUNC);
        transfer.entries.push({ name, size: file.size, path });
        transfer.files.push(handle);
        transfer.written.push(0);
      }
    } catch (error) {
      ReceivedFileStore.closeQuietly(transfer);
      ReceivedFileStore.removeDirectory(directory);
      throw error as Error;
    }
    this.transfers.set(transferId, transfer);
  }

  append(transferId: number, fileIndex: number, offset: number, base64: string): void {
    const transfer = this.transfers.get(transferId);
    if (!transfer) {
      throw new Error('unknown_transfer');
    }
    if (fileIndex < 0 || fileIndex >= transfer.files.length) {
      throw new Error('invalid_file_index');
    }
    if (offset !== transfer.written[fileIndex]) {
      throw new Error('invalid_offset');
    }

    const chunk = new util.Base64Helper().decodeSync(base64, util.Type.BASIC);
    this.appendBytes(transferId, fileIndex, offset, chunk);
  }

  /** 二进制分块落盘：比 base64 少一次解码，接收 3.8 GB 级别文件时差别明显。 */
  appendBytes(transferId: number, fileIndex: number, offset: number, chunk: Uint8Array): void {
    const transfer = this.transfers.get(transferId);
    if (!transfer) {
      throw new Error('unknown_transfer');
    }
    if (fileIndex < 0 || fileIndex >= transfer.files.length) {
      throw new Error('invalid_file_index');
    }
    if (offset !== transfer.written[fileIndex]) {
      throw new Error('invalid_offset');
    }
    if (chunk.length === 0 || chunk.length > ReceivedFileStore.CHUNK_BYTES) {
      throw new Error('invalid_chunk_size');
    }
    // 以清单里声明的大小封顶：对端若无限灌数据，不能让它把存储撑爆。
    if (offset + chunk.length > transfer.entries[fileIndex].size) {
      throw new Error('size_overflow');
    }

    // 攒够一块再落盘：3.8 GB 按 64 KiB 逐块写是六万次系统调用，
    // 按 1 MiB 合并后降到约四千次，同时复用同一块缓冲，避免每块都新分配。
    this.stageChunk(transfer.files[fileIndex].fd, transferId, fileIndex, chunk);
    transfer.written[fileIndex] += chunk.length;
    this.reportProgress(transferId, transfer);
  }

  private stageChunk(fd: number, transferId: number, fileIndex: number, chunk: Uint8Array): void {
    if (this.scratchTransfer !== transferId || this.scratchFile !== fileIndex) {
      this.flushScratch();
      this.scratchTransfer = transferId;
      this.scratchFile = fileIndex;
      this.scratchFd = fd;
    }

    let copied = 0;
    while (copied < chunk.length) {
      const space = this.scratch.length - this.scratchLength;
      const take = Math.min(space, chunk.length - copied);
      this.scratch.set(chunk.subarray(copied, copied + take), this.scratchLength);
      this.scratchLength += take;
      copied += take;
      if (this.scratchLength === this.scratch.length) {
        this.flushScratch();
      }
    }
  }

  private flushScratch(): void {
    if (this.scratchLength === 0 || this.scratchFd < 0) {
      return;
    }

    fs.writeSync(this.scratchFd, this.scratch.buffer.slice(0, this.scratchLength));
    this.scratchLength = 0;
  }

  private reportProgress(transferId: number, transfer: IncomingTransfer): void {
    let total = 0;
    for (const entry of transfer.entries) {
      total += entry.size;
    }
    if (total <= 0) {
      return;
    }

    let done = 0;
    for (const written of transfer.written) {
      done += written;
    }
    this.progressBytes.set(transferId, done);
    const percent = Math.min(100, Math.floor(done * 100 / total));
    if (percent === (this.progressPercent.get(transferId) ?? -1)) {
      return;
    }

    this.progressPercent.set(transferId, percent);
    this.onProgress?.(percent, Math.floor(done / 1048576), Math.floor(total / 1048576));
  }

  complete(transferId: number): string[] {
    // 关文件前把缓冲里剩下的一并写出，否则最后不足一块的数据会丢。
    this.flushScratch();
    const transfer = this.transfers.get(transferId);
    if (!transfer) {
      throw new Error('unknown_transfer');
    }
    this.transfers.delete(transferId);
    this.progressBytes.delete(transferId);
    this.progressPercent.delete(transferId);

    const paths: string[] = [];
    try {
      for (let index = 0; index < transfer.files.length; index++) {
        fs.closeSync(transfer.files[index]);
        if (transfer.written[index] !== transfer.entries[index].size) {
          throw new Error('size_mismatch');
        }
        paths.push(transfer.entries[index].path);
      }
    } catch (error) {
      ReceivedFileStore.closeQuietly(transfer);
      ReceivedFileStore.removeDirectory(transfer.directory);
      throw error as Error;
    }
    return paths;
  }

  abort(transferId: number, reason: string): void {
    this.scratchLength = 0;
    const transfer = this.transfers.get(transferId);
    if (!transfer) {
      return;
    }
    this.transfers.delete(transferId);
    ReceivedFileStore.closeQuietly(transfer);
    ReceivedFileStore.removeDirectory(transfer.directory);
  }

  /** 会话断开时清空所有未完成传输。 */
  abortAll(): void {
    for (const transferId of Array.from(this.transfers.keys())) {
      this.abort(transferId, 'aborted');
    }
  }

  /**
   * 确保接收目录存在且干净。
   * 传输号在各端进程内独立计数，应用重启后会从头开始，因此同一编号可能对应
   * 上一次会话残留的目录；mkdirSync 对已存在的目录会抛 EEXIST，必须先清掉。
   */
  private static ensureDirectory(directory: string): void {
    try {
      fs.mkdirSync(directory, true);
      return;
    } catch (error) {
      if ((error as BusinessError).code !== 13900015) {
        throw error as Error;
      }
    }

    ReceivedFileStore.removeDirectory(directory);
    fs.mkdirSync(directory, true);
  }

  /**
   * 保留相对层级，但逐段清理：丢弃空段与 ..，剔除控制字符，
   * 避免对端用 ../ 之类把文件写到接收目录之外。
   */
  static sanitizeRelativePath(name: string): string {
    const segments: string[] = [];
    for (const raw of name.split(/[\\\\/]/)) {
      const segment = ReceivedFileStore.sanitizeName(raw);
      if (segment === 'file' && (raw.trim().length === 0 || raw.trim() === '.' || raw.trim() === '..')) {
        continue;
      }
      segments.push(segment);
    }
    return segments.length === 0 ? 'file' : segments.join('/');
  }

  /** 只保留文件名，剔除路径分隔符，避免写到目标目录之外。 */
  static sanitizeName(name: string): string {
    const segments = name.split(/[\\/]/);
    let candidate = segments.length > 0 ? segments[segments.length - 1] : '';
    candidate = candidate.replace(/[\u0000-\u001F:*?"<>|]/g, '_').trim();
    if (candidate.length === 0 || candidate === '.' || candidate === '..') {
      return 'file';
    }
    return candidate.length > 128 ? candidate.substring(0, 128) : candidate;
  }

  private static closeQuietly(transfer: IncomingTransfer): void {
    for (const handle of transfer.files) {
      try {
        fs.closeSync(handle);
      } catch (error) {
        // 句柄可能已经关闭。
      }
    }
    transfer.files = [];
  }

  private static removeDirectory(directory: string): void {
    try {
      const names = fs.listFileSync(directory);
      for (const name of names) {
        const path = `${directory}/${name}`;
        try {
          // 文件夹传输会在这里建出子目录，要递归删干净。
          if (fs.statSync(path).isDirectory()) {
            ReceivedFileStore.removeDirectory(path);
            continue;
          }
        } catch (error) {
          // 拿不到元数据就按文件处理。
        }
        fs.unlinkSync(path);
      }
      fs.rmdirSync(directory);
    } catch (error) {
      // 目录可能不存在。
    }
  }

  /** 与帧上限对齐：256 KiB 帧减 17 字节二进制头。 */
  static readonly CHUNK_BYTES: number = 256 * 1024 - 64;
  // 文件夹会展开成很多文件，上限放宽到能容纳常见目录。
  static readonly MAX_FILES: number = 2048;
}
