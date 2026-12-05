import { BusinessError } from '@kit.BasicServicesKit';
import { socket } from '@kit.NetworkKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { MessageEvents, ThreadWorkerGlobalScope, util, worker } from '@kit.ArkTS';
import { fileIo as fs } from '@kit.CoreFileKit';
import nativeInput, { DisplayInfoResult } from 'libentry.so';
import { BinaryChunk, FrameDecoder, MessageType, ProtocolCodec, ProtocolMessage } from '../core/protocol/Protocol';
import { CertificateSecurity } from '../core/security/PairingConfig';
import { PairingHandshake, PairingCrypto, PairingRejectedError, PairingTransport, PAIRING_SESSION } from '../core/security/PairingHandshake';
import { mouseWheelController } from '../core/input/MouseWheelController';
import { ChannelEvent, FileToSend, WorkerCommand } from '../core/network/ChannelMessages';
import { ClipboardCodec, ClipboardPayload } from '../core/clipboard/ClipboardCodec';
import { OrderedMessagePipeline } from '../core/network/OrderedMessagePipeline';
import { ChannelSession, FileEntry, FileSink, InputInjectionPort, SessionSink,
  SessionTransport } from '../core/network/ChannelSession';
import { ReceivedFileStore } from '../core/files/ReceivedFileStore';

const workerPort: ThreadWorkerGlobalScope = worker.workerPort;

interface ProbePayload {
  probeId: number;
}

interface SyntheticPayload extends ProbePayload {
  eventType: string;
  dx: number;
  dy: number;
}

interface HeartbeatPayload {
  sentAt: number;
}

interface HelloAckPayload {
  device: string;
  protocol: number;
}

interface PairChallengePayload {
  nonce: string;
}

interface FileOfferPayload {
  transferId: number;
  files: FileEntry[];
}

interface FileChunkPayload {
  transferId: number;
  fileIndex: number;
  offset: number;
  data: string;
}

interface FileTransferIdPayload {
  transferId: number;
  reason?: string;
}

interface PinProofPayload {
  proof: string;
}

interface PairResultPayload {
  accepted: boolean;
  reason?: string;
  caCertificate?: string;
  fingerprint?: string;
  credential?: string;
}

interface InputEventPayload {
  eventId: number;
  keyCode?: number;
  action?: number;
  dx?: number;
  dy?: number;
  button?: number;
  deltaX?: number;
  deltaY?: number;
  xRatio?: number;
  yRatio?: number;
  command?: string;
}

interface InputAckPayload {
  eventId: number;
  result: number;
}

interface DisplayInfoPayload {
  width: number;
  height: number;
  densityDpi: number;
}

class PairingInbox {
  private decoder = new FrameDecoder();
  private messages: ProtocolMessage[] = [];
  private resolve?: (message: ProtocolMessage) => void;
  private reject?: (error: Error) => void;
  private timeout = -1;

  /** 二进制文件块在解码阶段就被取走，不进消息队列。 */
  onBinaryChunk?: (chunk: BinaryChunk) => void;

  constructor() {
    this.decoder.onBinaryChunk = (chunk: BinaryChunk): void => {
      this.onBinaryChunk?.(chunk);
    };
  }

  push(data: ArrayBuffer): void {
    const decoded = this.decoder.push(data);
    for (const message of decoded) {
      if (this.resolve) {
        this.clearWaiter();
        const resolve = this.resolve;
        this.resolve = undefined;
        this.reject = undefined;
        resolve(message);
      } else {
        this.messages.push(message);
      }
    }
  }

  next(): Promise<ProtocolMessage> {
    const queued = this.messages.shift();
    if (queued) {
      return Promise.resolve(queued);
    }

    return new Promise<ProtocolMessage>((resolve, reject) => {
      this.resolve = resolve;
      this.reject = reject;
      this.timeout = setTimeout(() => {
        this.resolve = undefined;
        this.reject = undefined;
        reject(new Error('配对握手超时。'));
      }, 5000);
    });
  }

  fail(error: Error): void {
    this.clearWaiter();
    const reject = this.reject;
    this.resolve = undefined;
    this.reject = undefined;
    if (reject) {
      reject(error);
    }
  }

  drain(): ProtocolMessage[] {
    const pending = this.messages;
    this.messages = [];
    return pending;
  }

  reset(): void {
    this.decoder.reset();
    this.messages = [];
    this.fail(new Error('配对握手已取消。'));
  }

  private clearWaiter(): void {
    if (this.timeout >= 0) {
      clearTimeout(this.timeout);
      this.timeout = -1;
    }
  }
}

class SecureChannel {
  private tls?: socket.TLSSocket;
  private inbox: PairingInbox = new PairingInbox();
  private pairingMode = false;
  private host = '';
  private port = 0;
  private pin = '';
  private caCertificate = '';
  private expectedFingerprint = '';
  private credentialToken = '';
  private sendChain: Promise<void> = Promise.resolve();
  private readonly inputPipeline = new OrderedMessagePipeline();
  private cleanupChain: Promise<void> = Promise.resolve();
  private connected = false;
  private manuallyClosed = false;
  private heartbeatTimer = -1;
  private watchdogTimer = -1;
  private reconnectTimer = -1;
  private reconnectAttempt = 0;
  private lastReceivedAt = 0;
  private nextInputEventId = 0;
  // 随机起点：传输号只在本进程内递增，重启后会从头开始，
  // 与上一次会话残留的目录/状态相撞。换个起点即可避免。
  private nextTransferId = Math.floor(Math.random() * 1000000);
  private baseDir = '';
  private serveBuffer?: ArrayBuffer;
  private readonly outbound: Map<number, FileToSend[]> = new Map();
  private readonly outboundSizes: Map<number, number[]> = new Map();
  /** 每个传输里已经发完的文件序号，用于判断整批何时可以清理。 */
  private readonly servedFiles: Map<number, Set<number>> = new Map();
  /** 进度统计：已发送字节、总字节、上次上报的百分比。 */
  private readonly servedBytes: Map<number, number> = new Map();
  private readonly totalBytes: Map<number, number> = new Map();
  private readonly lastPercent: Map<number, number> = new Map();
  private readonly transferNames: Map<number, string> = new Map();
  /** 范围请求会反复读同一个文件，句柄按 (传输, 文件) 缓存，读完再关。 */
  private readonly outboundHandles: Map<string, fs.File> = new Map();
  private readonly inbound: Map<number, FileEntry[]> = new Map();
  private receivedFiles?: ReceivedFileStore;
  private readonly channel: ChannelSession;

  constructor() {
    const transport: SessionTransport = {
      send: (frame: ArrayBuffer): Promise<void> => this.sendFrame(frame)
    };
    const input: InputInjectionPort = {
      key: (code: number, action: number): number => nativeInput.injectKey(code, action),
      mouseMove: (dx: number, dy: number): number => nativeInput.injectMouseMove(dx, dy),
      mouseNormalized: (xRatio: number, yRatio: number): number =>
        nativeInput.injectMouseNormalized(xRatio, yRatio),
      mouseButton: (button: number, action: number): number => nativeInput.injectMouseButton(button, action),
      mouseWheel: (deltaX: number, deltaY: number): Promise<number> =>
        mouseWheelController.inject(deltaX, deltaY),
      releaseAll: (): number => nativeInput.releaseAllInput()
    };
    // 文件落盘全部走这个端口：会话层保持纯净，磁盘 IO 留在 worker。
    const files: FileSink = {
      accept: (transferId: number, entries: FileEntry[]): void =>
        this.fileStore().accept(transferId, entries),
      append: (transferId: number, fileIndex: number, offset: number, base64: string): void =>
        this.fileStore().append(transferId, fileIndex, offset, base64),
      appendBytes: (transferId: number, fileIndex: number, offset: number,
        data: Uint8Array): void =>
        this.fileStore().appendBytes(transferId, fileIndex, offset, data),
      complete: (transferId: number): string[] => this.fileStore().complete(transferId),
      abort: (transferId: number, reason: string): void => this.fileStore().abort(transferId, reason)
    };
    const sink: SessionSink = {
      status: (detail: string): void => this.postStatus(detail),
      error: (detail: string): void => this.postError(detail),
      syntheticReceived: (probeId: number): void => this.postSyntheticReceived(probeId),
      syntheticAcknowledged: (probeId: number): void => this.postSyntheticAcknowledged(probeId),
      inputAck: (eventId: number, result: number): void => this.postInputAck(eventId, result),
      clipboardText: (text: string): void => this.postClipboardText(text),
      helloReceived: (): Promise<void> => this.onHello(),
      filesReceived: (paths: string[]): void => {
        this.postFiles(paths);
        // 收完要把进度行换掉，否则界面一直停在「正在取回」。
        this.postStatus(`已接收 ${paths.length} 个文件。`);
      },
      filesOffered: (transferId: number, entries: FileEntry[]): void => {
        this.inbound.set(transferId, entries);
        if (entries.length > 0) {
          this.postFileOffered(transferId, entries[0].name, entries[0].size, entries.length);
        }
      },
      filesRequested: (transferId: number, fileIndex: number, offset: number,
        length: number): void => {
        if (fileIndex < 0) {
          this.serveFiles(transferId).catch(() => {
          });
        } else {
          this.serveRange(transferId, fileIndex, offset, length).catch(() => {
          });
        }
      }
    };
    this.channel = new ChannelSession(transport, input, sink, {
      deviceName: 'harmony',
      protocolVersion: ProtocolCodec.CURRENT_VERSION
    }, files);

    // 二进制分块在解码阶段就落盘：不经过 JSON 解析与消息队列，
    // 接收大文件时不会再因为排队把心跳挤出去。
    this.inbox.onBinaryChunk = (chunk: BinaryChunk): void => {
      try {
        this.channel.applyBinaryChunk(chunk);
      } catch (error) {
        this.logReceiveError(`chunk t=${chunk.transferId} f=${chunk.fileIndex} ` +
          `o=${chunk.offset} len=${chunk.data.length} err=${(error as Error).message}`);
        this.postError(`接收文件块失败：${(error as Error).message}`);
      }
    };
  }

  private fileStore(): ReceivedFileStore {
    if (!this.receivedFiles) {
      const store = new ReceivedFileStore(`${this.baseDir}/received`);
      // 接收进度：界面没有别的来源，只能由落盘端自己算。
      store.onProgress = (percent: number, doneMb: number, totalMb: number): void => {
        this.postStatus(`正在取回：${percent}%（${doneMb} / ${totalMb} MB）`);
      };
      this.receivedFiles = store;
    }
    return this.receivedFiles;
  }

  /** 只声明"这边有这些文件"：不传数据，等对端发起 fileRequest。 */
  async announceFiles(files: FileToSend[]): Promise<void> {
    if (!this.connected) {
      this.postError('尚未建立安全会话，不能发送文件。');
      return;
    }
    if (files.length === 0) {
      return;
    }

    const transferId = ++this.nextTransferId;
    try {
      const entries = this.describeFiles(files);
      this.outbound.set(transferId, files);
      this.outboundSizes.set(transferId, entries.map((entry: FileEntry) => entry.size));
      this.servedBytes.set(transferId, 0);
      this.lastPercent.set(transferId, -1);
      this.totalBytes.set(transferId,
        entries.reduce((sum: number, entry: FileEntry) => sum + entry.size, 0));
      this.transferNames.set(transferId,
        entries.length === 1 ? entries[0].name : `${entries.length} 个文件`);
      this.postStatus(`已通知 Windows：${entries.length} 个文件，粘贴时才会传过去。`);
      const offer: FileOfferPayload = { transferId, files: entries };
      await this.channel.send(MessageType.FILE_OFFER, offer);
    } catch (error) {
      this.outbound.delete(transferId);
      this.postError(`文件通知失败：${(error as Error).message}`);
      this.releaseCopies(files);
    }
  }

  /** 对端发来 fileRequest：这时才真正开始流数据。 */
  async serveFiles(transferId: number): Promise<void> {
    const files = this.outbound.get(transferId);
    if (!files) {
      return;
    }
    this.outbound.delete(transferId);

    try {
      const entries = this.describeFiles(files);
      this.postStatus(`正在发送 ${entries.length} 个文件…`);

      const buffer = new ArrayBuffer(ReceivedFileStore.CHUNK_BYTES);
      for (let fileIndex = 0; fileIndex < files.length; fileIndex++) {
        const declaredSize = entries[fileIndex].size;
        const handle = fs.openSync(files[fileIndex].path, fs.OpenMode.READ_ONLY);
        try {
          let offset = 0;
          // 按声明长度收口：ReadOptions.offset 是"文件位置"而不是缓冲区偏移，
          // 早先传 offset:0 会让每次读都回到文件开头，read 永远大于 0 → 死循环，
          // 对端也就永远等不到 fileDone。这里改为顺序读，并用 size 作为硬边界。
          while (offset < declaredSize) {
            const read = fs.readSync(handle.fd, buffer);
            if (read <= 0) {
              break;
            }
            const length = Math.min(read, declaredSize - offset);
            const chunk: FileChunkPayload = {
              transferId,
              fileIndex,
              offset,
              data: new util.Base64Helper().encodeToStringSync(new Uint8Array(buffer, 0, length),
                util.Type.BASIC)
            };
            await this.channel.send(MessageType.FILE_CHUNK, chunk);
            offset += length;
          }
          if (offset !== declaredSize) {
            throw new Error('file_changed_while_reading');
          }
        } finally {
          fs.closeSync(handle);
        }
      }

      const done: FileTransferIdPayload = { transferId };
      await this.channel.send(MessageType.FILE_DONE, done);
      this.postStatus(`已发送 ${entries.length} 个文件。`);
    } catch (error) {
      this.postError(`文件发送失败：${(error as Error).message}`);
      try {
        const abort: FileTransferIdPayload = { transferId, reason: (error as Error).message };
        await this.channel.send(MessageType.FILE_ABORT, abort);
      } catch (sendError) {
        // 会话已断开时无需再通知。
      }
    } finally {
      this.releaseCopies(files);
    }
  }

  /** 对端声明的文件：本端确认要取，先按清单准备落盘再请求数据。 */
  async requestFiles(transferId: number): Promise<void> {
    const entries = this.inbound.get(transferId);
    if (!entries) {
      return;
    }
    this.inbound.delete(transferId);

    try {
      this.fileStore().accept(transferId, entries);
      const payload: FileTransferIdPayload = { transferId };
      await this.channel.send(MessageType.FILE_REQUEST, payload);
      this.postStatus(`正在取回 ${entries.length} 个文件…`);
    } catch (error) {
      this.postError(`取回文件失败：${(error as Error).message}`);
    }
  }

  /**
   * 按范围发送：对端（虚拟剪贴板）读多少要多少，每次只发一块。
   * 这样内存占用与文件大小无关，也不会出现"先整体传完再复制一遍"。
   */
  async serveRange(transferId: number, fileIndex: number, offset: number,
    length: number): Promise<void> {
    const files = this.outbound.get(transferId);
    const sizes = this.outboundSizes.get(transferId);
    if (!files || !sizes || fileIndex < 0 || fileIndex >= files.length || length <= 0) {
      return;
    }

    try {
      const handle = this.fileHandle(transferId, fileIndex, files[fileIndex].path);
      const want = Math.min(length, ReceivedFileStore.CHUNK_BYTES);
      // 复用同一块缓冲区，避免每块都新分配一个 256 KiB 的 ArrayBuffer。
      if (!this.serveBuffer || this.serveBuffer.byteLength < want) {
        this.serveBuffer = new ArrayBuffer(want);
      }
      const buffer = this.serveBuffer;
      // ReadOptions.offset 是文件位置，正好用于随机读取。
      const read = fs.readSync(handle.fd, buffer, { offset, length: want });
      const actual = read > 0 ? read : 0;
      // 二进制直传：不走 JSON、不做 base64。
      await this.channel.sendBinaryChunk(transferId, fileIndex, offset,
        new Uint8Array(buffer, 0, actual));

      this.reportProgress(transferId, actual);

      if (offset + actual >= sizes[fileIndex]) {
        this.markFileServed(transferId, fileIndex, files);
      }
    } catch (error) {
      // 只上报，不清理：对端会根据超时重发同一范围，清理掉临时副本就再也救不回来了。
      this.postError(`文件分块发送失败：${(error as Error).message}`);
    }
  }

  /** 按百分比上报进度：对端没有进度来源，只能由发送方自己算。 */
  private reportProgress(transferId: number, sent: number): void {
    const total = this.totalBytes.get(transferId) ?? 0;
    if (total <= 0) {
      return;
    }

    const done = (this.servedBytes.get(transferId) ?? 0) + sent;
    this.servedBytes.set(transferId, done);
    const percent = Math.min(100, Math.floor(done * 100 / total));
    if (percent === (this.lastPercent.get(transferId) ?? -1)) {
      return;
    }

    this.lastPercent.set(transferId, percent);
    const name = this.transferNames.get(transferId) ?? '文件';
    const doneMb = Math.floor(done / 1048576);
    const totalMb = Math.floor(total / 1048576);
    this.postStatus(`正在发送 ${name}：${percent}%（${doneMb} / ${totalMb} MB）`);
  }

  /** 记录某个文件已发送完毕；整批文件的最后一块发完才清理临时副本与句柄。 */
  private markFileServed(transferId: number, fileIndex: number, files: FileToSend[]): void {
    let served = this.servedFiles.get(transferId);
    if (!served) {
      served = new Set<number>();
      this.servedFiles.set(transferId, served);
    }
    served.add(fileIndex);

    // 多文件时，第一个文件传完绝不能动其他文件的副本。
    if (served.size >= files.length) {
      this.finishOutbound(transferId, files);
    }
  }

  private fileHandle(transferId: number, fileIndex: number, path: string): fs.File {
    const key = `${transferId}:${fileIndex}`;
    const existing = this.outboundHandles.get(key);
    if (existing) {
      return existing;
    }
    const handle = fs.openSync(path, fs.OpenMode.READ_ONLY);
    this.outboundHandles.set(key, handle);
    return handle;
  }

  /** 收尾：关闭句柄、清理临时副本与状态。 */
  private finishOutbound(transferId: number, files: FileToSend[]): void {
    const prefix = `${transferId}:`;
    for (const key of Array.from(this.outboundHandles.keys())) {
      if (key.startsWith(prefix)) {
        const handle = this.outboundHandles.get(key);
        this.outboundHandles.delete(key);
        try {
          if (handle) {
            fs.closeSync(handle);
          }
        } catch (closeError) {
          // 句柄可能已关闭。
        }
      }
    }
    this.outbound.delete(transferId);
    this.outboundSizes.delete(transferId);
    this.servedFiles.delete(transferId);
    const name = this.transferNames.get(transferId);
    this.servedBytes.delete(transferId);
    this.totalBytes.delete(transferId);
    this.lastPercent.delete(transferId);
    this.transferNames.delete(transferId);
    this.releaseCopies(files);
    if (name) {
      this.postStatus(`已发送 ${name}。`);
    }
  }

  /** 统计并校验待发送文件，供声明与流数据两处共用。 */
  private describeFiles(files: FileToSend[]): FileEntry[] {
    const entries: FileEntry[] = [];
    for (const file of files) {
      const stat = fs.statSync(file.path);
      // 名称直接沿用发送清单：文件夹会带相对路径，交给对端还原结构。
      entries.push({ name: file.name, size: stat.size });
    }
    return entries;
  }

  /** 发送用的是 UI 复制进来的临时副本，用完就删，避免沙箱里越积越多。 */
  private releaseCopies(files: FileToSend[]): void {
    for (const file of files) {
      try {
        fs.unlinkSync(file.path);
      } catch (cleanupError) {
        // 文件可能已被清理。
      }
    }
  }

  private async onHello(): Promise<void> {
    this.connected = true;
    await this.sendDisplayInfo();
    this.startHeartbeat();
    this.postConnectionChanged(true);
    this.postStatus('安全会话已建立。');
  }

  /** 出站帧串行化：保证多条消息写入 TLS 的先后顺序与序号一致。 */
  private sendFrame(frame: ArrayBuffer): Promise<void> {
    const tls = this.tls;
    if (!tls) {
      return Promise.reject(new Error('安全会话尚未建立。'));
    }
    const next = this.sendChain.then(() => tls.send(frame));
    this.sendChain = next;
    return next;
  }

  connect(command: WorkerCommand): void {
    if (!command.host || !command.port || (!command.pin && !command.credentialToken)) {
      this.postError('连接参数不完整，请输入地址、端口，并选择已保存的凭据或输入 6 位 PIN。');
      return;
    }

    this.host = command.host;
    this.port = command.port;
    this.pin = command.pin ?? '';
    this.caCertificate = command.caCertificate ?? '';
    this.expectedFingerprint = command.expectedFingerprint ?? '';
    this.credentialToken = command.credentialToken ?? '';
    this.baseDir = command.baseDir ?? this.baseDir;
    this.manuallyClosed = false;
    this.reconnectAttempt = 0;
    this.clearReconnect();
    this.open().catch((error: Error) => {
      this.handleOpenError(error);
    });
  }

  disconnect(): void {
    this.manuallyClosed = true;
    this.clearReconnect();
    this.closeTransport().catch((error: Error) => {
      this.postError(`断开清理失败：${error.message}`);
    });
    this.postConnectionChanged(false);
    this.postStatus('已主动断开。');
  }

  stop(): void {
    this.manuallyClosed = true;
    this.clearReconnect();
    this.closeTransport().then(() => {
      workerPort.close();
    }, (error: Error) => {
      this.postError(`停止清理失败：${error.message}`);
      workerPort.close();
    });
  }

  sendClipboard(text: string): void {
    if (!this.connected) {
      return;
    }
    let payload: ClipboardPayload;
    try {
      payload = ClipboardCodec.encode(text);
    } catch (error) {
      this.postError(`剪贴板发送失败：${(error as Error).message}`);
      return;
    }
    this.channel.send(MessageType.CLIPBOARD, payload).catch((error: BusinessError) => {
      this.fail(`剪贴板发送失败：${error.message}`);
    });
  }

  sendKey(keyCode: number, action: number): void {
    this.sendInput(MessageType.KEY, { eventId: ++this.nextInputEventId, keyCode, action });
  }

  sendMouseMove(dx: number, dy: number): void {
    this.sendInput(MessageType.MOUSE_MOVE, { eventId: ++this.nextInputEventId, dx, dy });
  }

  sendMouseButton(button: number, action: number): void {
    this.sendInput(MessageType.MOUSE_BUTTON, { eventId: ++this.nextInputEventId, button, action });
  }

  sendMouseWheel(deltaX: number, deltaY: number): void {
    this.sendInput(MessageType.MOUSE_WHEEL, { eventId: ++this.nextInputEventId, deltaX, deltaY });
  }

  sendReleaseAll(): void {
    this.sendInput(MessageType.CONTROL, { eventId: ++this.nextInputEventId, command: 'releaseAll' });
  }

  private sendInput(type: string, payload: InputEventPayload): void {
    if (!this.connected) {
      return;
    }
    this.channel.send(type, payload).catch((error: BusinessError) => {
      this.fail(`输入发送失败：${error.message}`);
    });
  }

  private async open(): Promise<void> {
    await this.closeTransport();
    this.pairingMode = true;
    this.postStatus(`正在连接 ${this.host}:${this.port}。`);
    const tls = socket.constructTLSSocketInstance();
    this.tls = tls;
    tls.on('message', (info: socket.SocketMessageInfo) => {
      this.onSocketMessage(info);
    });
    tls.on('error', (error: Error) => {
      this.fail(`TLS 错误：${error.message}`);
    });
    tls.on('close', () => {
      this.fail('连接已由对端关闭。');
    });

    await tls.bind({ address: '0.0.0.0', port: 0, family: 1 });
    await tls.setExtraOptions({ keepAlive: true, TCPNoDelay: true });
    const secureOptions: socket.TLSSecureOptions = {
      protocols: [socket.Protocol.TLSv12, socket.Protocol.TLSv13]
    };
    if (this.caCertificate.length > 0) {
      secureOptions.ca = [this.caCertificate];
    }
    await tls.connect({
      address: { address: this.host, port: this.port, family: 1 },
      secureOptions,
      skipRemoteValidation: this.caCertificate.length === 0,
      timeout: 5000
    });
    this.postStatus('TLS 传输已连接，正在读取服务端证书。');

    const remote = await tls.getRemoteCertificate();
    const remoteInfo = await CertificateSecurity.inspectRemote(remote);
    this.postStatus('已读取服务端证书，等待配对挑战。');
    if (this.expectedFingerprint.length > 0 && remoteInfo.fingerprint !== this.expectedFingerprint) {
      throw new Error(`证书指纹不匹配，实际值 ${remoteInfo.fingerprint}。`);
    }
    tls.off('message');
    tls.on('message', (info: socket.SocketMessageInfo) => {
      this.onSocketMessage(info);
    });
    await this.authenticatePairing(tls, remoteInfo.der);
  }

  private onSocketMessage(info: socket.SocketMessageInfo): void {
    this.lastReceivedAt = Date.now();
    if (this.pairingMode) {
      try {
        this.inbox.push(info.message);
      } catch (error) {
        this.fail(`配对消息解析失败：${(error as Error).message}`);
      }
    } else {
      this.inputPipeline.enqueue(async (epoch: number) => {
        await this.onData(info, epoch);
      }, (error: Error) => {
        this.fail(`消息处理失败：${error.message}`);
      });
    }
  }

  private async authenticatePairing(tls: socket.TLSSocket, certificateDer: Uint8Array): Promise<void> {
    const transport: PairingTransport = {
      send: (type: string, sequence: number, payload: object): Promise<void> =>
        tls.send(ProtocolCodec.encode(type, PAIRING_SESSION, sequence, payload)),
      next: (): Promise<ProtocolMessage> => this.inbox.next()
    };
    const crypto: PairingCrypto = {
      decodeBase64: (text: string): Uint8Array =>
        new util.Base64Helper().decodeSync(text, util.Type.BASIC),
      sha256Hex: (data: Uint8Array): Promise<string> => CertificateSecurity.sha256Hex(data),
      pinProof: (pin: string, der: Uint8Array, nonce: Uint8Array): Promise<string> =>
        CertificateSecurity.computePinProof(pin, der, nonce),
      credentialProof: (token: string, nonce: Uint8Array): Promise<string> =>
        CertificateSecurity.computeCredentialProof(token, nonce)
    };

    const outcome = await PairingHandshake.run(transport, crypto, {
      deviceName: 'harmony',
      protocolVersion: ProtocolCodec.CURRENT_VERSION,
      certificateDer,
      pin: this.pin,
      caCertificate: this.caCertificate,
      expectedFingerprint: this.expectedFingerprint,
      credentialToken: this.credentialToken
    }, {
      status: (detail: string): void => this.postStatus(detail),
      // 服务端明确拒绝了这枚凭据：本地必须同步丢弃，否则会一直拿死凭据重试。
      onCredentialRejected: (): void => {
        this.caCertificate = '';
        this.expectedFingerprint = '';
        this.credentialToken = '';
      }
    });

    this.caCertificate = outcome.caCertificate;
    this.expectedFingerprint = outcome.fingerprint;
    this.credentialToken = outcome.credentialToken;
    this.pin = '';
    this.pairingMode = false;
    this.lastReceivedAt = Date.now();
    this.postPaired();
    this.postStatus(outcome.usedSavedCredential ? '已使用保存的凭据恢复会话。' : 'PIN 配对成功，重连凭据已签发。');
    const pending = this.inbox.drain();
    this.inputPipeline.enqueue(async (epoch: number) => {
      for (const message of pending) {
        if (epoch !== this.inputPipeline.currentEpoch) {
          return;
        }
        await this.channel.handle(message);
      }
    }, (error: Error) => {
      this.fail(`消息处理失败：${error.message}`);
    });
  }

  private async onData(info: socket.SocketMessageInfo, epoch: number): Promise<void> {
    if (epoch !== this.inputPipeline.currentEpoch) {
      return;
    }
    this.lastReceivedAt = Date.now();
    const messages = this.channel.decode(info.message);
    for (const message of messages) {
      if (epoch !== this.inputPipeline.currentEpoch) {
        return;
      }
      await this.channel.handle(message);
    }
  }

  private async sendDisplayInfo(): Promise<void> {
    const info: DisplayInfoResult = nativeInput.getDisplayInfo();
    if (info.result !== 0) {
      this.postError(`读取显示信息失败：${info.result}`);
      return;
    }
    const payload: DisplayInfoPayload = {
      width: info.width,
      height: info.height,
      densityDpi: info.densityDpi
    };
    await this.channel.send(MessageType.DISPLAY_INFO, payload);
  }

  private startHeartbeat(): void {
    this.stopHeartbeat();
    this.heartbeatTimer = setInterval(() => {
      const ping: HeartbeatPayload = { sentAt: Date.now() };
      this.channel.send(MessageType.PING, ping).catch((error: BusinessError) => {
        this.fail(`心跳发送失败：${error.message}`);
      });
    }, 2000);
    this.watchdogTimer = setInterval(() => {
      if (this.connected && Date.now() - this.lastReceivedAt > 8000) {
        this.fail('心跳超时。');
      }
    }, 1000);
  }

  private stopHeartbeat(): void {
    if (this.heartbeatTimer >= 0) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = -1;
    }
    if (this.watchdogTimer >= 0) {
      clearInterval(this.watchdogTimer);
      this.watchdogTimer = -1;
    }
  }

  private handleOpenError(error: Error): void {
    if (error instanceof PairingRejectedError) {
      this.manuallyClosed = true;
    }
    this.fail(`连接或配对失败：${error.message}`);
  }

  private fail(reason: string): void {
    this.inbox.fail(new Error(reason));
    this.postError(reason);
    this.closeTransport().catch((error: Error) => {
      this.postError(`连接清理失败：${error.message}`);
    });
    this.postConnectionChanged(false);
    if (!this.manuallyClosed) {
      this.scheduleReconnect();
    }
  }

  private scheduleReconnect(): void {
    if (this.reconnectTimer >= 0) {
      return;
    }
    const delay = Math.min(5000, 1000 * Math.pow(2, this.reconnectAttempt++));
    this.postStatus(`${delay / 1000} 秒后重连。`);
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = -1;
      this.open().catch((error: Error) => {
        this.handleOpenError(error);
      });
    }, delay);
  }

  private clearReconnect(): void {
    if (this.reconnectTimer >= 0) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = -1;
    }
  }

  private closeTransport(): Promise<void> {
    this.inputPipeline.invalidate();
    this.stopHeartbeat();
    this.connected = false;
    this.pairingMode = false;
    this.inbox.reset();
    this.channel.reset();
    this.receivedFiles?.abortAll();
    // 断链时清掉所有待发送的传输：临时副本与打开的文件句柄都要回收。
    for (const transferId of Array.from(this.outbound.keys())) {
      this.finishOutbound(transferId, this.outbound.get(transferId) ?? []);
    }
    this.sendChain = Promise.resolve();
    const tls = this.tls;
    this.tls = undefined;
    if (tls) {
      tls.off('message');
      tls.off('error');
      tls.off('close');
      tls.close().catch(() => {
      });
    }

    const cleanup = async (): Promise<void> => {
      try {
        await this.inputPipeline.wait();
      } catch (error) {
        this.postError(`输入队列清理失败：${(error as Error).message}`);
      }
      try {
        await mouseWheelController.close();
      } catch (error) {
        this.postError(`滚轮状态清理失败：${(error as Error).message}`);
      }
      try {
        nativeInput.releaseAllInput();
      } catch (error) {
        this.postError(`按键释放失败：${(error as Error).message}`);
      }
    };
    this.cleanupChain = this.cleanupChain.then(cleanup, cleanup);
    return this.cleanupChain;
  }

  /** 把接收侧异常写进沙箱日志，便于真机排查。 */
  private logReceiveError(line: string): void {
    try {
      const path = `${this.baseDir}/receive-error.log`;
      const file = fs.openSync(path,
        fs.OpenMode.READ_WRITE | fs.OpenMode.CREATE | fs.OpenMode.APPEND);
      try {
        fs.writeSync(file.fd, `${new Date().toISOString()} ${line}\n`);
      } finally {
        fs.closeSync(file);
      }
    } catch (error) {
      // 日志失败不影响主流程。
    }
  }

  private postStatus(detail: string): void {
    hilog.info(0x0001, 'NextShare', 'Channel status: %{public}s', detail);
    workerPort.postMessage({ type: 'status', detail } as ChannelEvent);
  }

  private postError(detail: string): void {
    hilog.error(0x0001, 'NextShare', 'Channel error: %{public}s', detail);
    workerPort.postMessage({ type: 'error', detail } as ChannelEvent);
  }

  private postConnectionChanged(connected: boolean): void {
    workerPort.postMessage({ type: connected ? 'connected' : 'disconnected' } as ChannelEvent);
  }

  private postPaired(): void {
    workerPort.postMessage({
      type: 'paired',
      caCertificate: this.caCertificate,
      fingerprint: this.expectedFingerprint,
      credentialToken: this.credentialToken
    } as ChannelEvent);
  }

  private postSyntheticReceived(probeId: number): void {
    workerPort.postMessage({ type: 'syntheticReceived', probeId } as ChannelEvent);
  }

  private postSyntheticAcknowledged(probeId: number): void {
    workerPort.postMessage({ type: 'syntheticAck', probeId } as ChannelEvent);
  }

  private postInputAck(eventId: number, result: number): void {
    workerPort.postMessage({ type: 'inputAck', eventId, result } as ChannelEvent);
  }

  private postClipboardText(text: string): void {
    workerPort.postMessage({ type: 'clipboard', text } as ChannelEvent);
  }

  private postFiles(paths: string[]): void {
    workerPort.postMessage({ type: 'files', paths } as ChannelEvent);
  }

  private postFileOffered(transferId: number, name: string, size: number, count: number): void {
    workerPort.postMessage({ type: 'fileOffered', transferId, fileName: name, fileSize: size,
      fileCount: count } as ChannelEvent);
  }
}

const channel = new SecureChannel();
workerPort.onmessage = (event: MessageEvents) => {
  const command = event.data as WorkerCommand;
  switch (command.type) {
    case 'connect':
      channel.connect(command);
      break;
    case 'disconnect':
      channel.disconnect();
      break;
    case 'clipboard':
      channel.sendClipboard(command.text ?? '');
      break;
    case 'announceFiles':
      // announceFiles 内部已捕获并上报所有失败，这里只需避免未处理的 Promise。
      channel.announceFiles(command.files ?? []).catch(() => {
      });
      break;
    case 'requestFiles':
      channel.requestFiles(command.transferId ?? 0).catch(() => {
      });
      break;
    case 'key':
      channel.sendKey(command.keyCode ?? 0, command.action ?? 0);
      break;
    case 'mouseMove':
      channel.sendMouseMove(command.dx ?? 0, command.dy ?? 0);
      break;
    case 'mouseButton':
      channel.sendMouseButton(command.button ?? 0, command.action ?? 0);
      break;
    case 'mouseWheel':
      channel.sendMouseWheel(command.deltaX ?? 0, command.deltaY ?? 0);
      break;
    case 'releaseAll':
      channel.sendReleaseAll();
      break;
    case 'stop':
      channel.stop();
      break;
    default:
      break;
  }
};
