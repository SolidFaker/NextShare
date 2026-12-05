import { BinaryChunk, FrameDecoder, InputBinaryEvent, MessageType, ProtocolCodec,
  ProtocolMessage } from '../protocol/Protocol';
import { harmonyKeyCode } from '../input/HidKeyMap';
import { ClipboardCodec, ClipboardPayload } from '../clipboard/ClipboardCodec';

/** 发送一帧已编码数据；实现方负责串行化。 */
export interface SessionTransport {
  send: (frame: ArrayBuffer) => Promise<void>;
}

/** 远端输入落到本机所需的能力，生产环境由 NAPI 实现，测试注入假实现。 */
export interface InputInjectionPort {
  key: (harmonyKeyCode: number, action: number) => number;
  mouseMove: (dx: number, dy: number) => number;
  mouseNormalized: (xRatio: number, yRatio: number) => number;
  mouseButton: (button: number, action: number) => number;
  mouseWheel: (deltaX: number, deltaY: number) => Promise<number>;
  releaseAll: () => number;
}

/** 会话层对外上报的事件，由 worker 转成 workerPort 消息。 */
export interface SessionSink {
  status: (detail: string) => void;
  error: (detail: string) => void;
  syntheticReceived: (probeId: number) => void;
  syntheticAcknowledged: (probeId: number) => void;
  inputAck: (eventId: number, result: number) => void;
  clipboardText: (text: string) => void;
  /** 收到 hello：上层负责上报显示信息、启动心跳并标记已连接。 */
  helloReceived: () => Promise<void>;
  /** 收到文件并落盘完成，参数是沙箱内的最终路径。 */
  filesReceived?: (paths: string[]) => void;
  /** 对端声明了一组可取的文件；此时没有任何数据传输。 */
  filesOffered?: (transferId: number, files: FileEntry[]) => void;

  /** 对端请求取走已声明的文件；fileIndex<0 表示整体取用，否则只取该范围。 */
  filesRequested?: (transferId: number, fileIndex: number, offset: number, length: number) => void;
}

export interface FileEntry {
  name: string;
  size: number;
}

/**
 * 文件落盘端口。刻意保持同步：接收侧的帧按序处理，异步写入会让相邻块乱序落盘。
 * 抛错即代表该次传输失败，会话层会回一条 fileAbort 并清理。
 */
export interface FileSink {
  accept: (transferId: number, files: FileEntry[]) => void;
  append: (transferId: number, fileIndex: number, offset: number, base64: string) => void;
  /** 二进制分块直接落盘，不做 base64 解码。 */
  appendBytes: (transferId: number, fileIndex: number, offset: number, data: Uint8Array) => void;
  complete: (transferId: number) => string[];
  abort: (transferId: number, reason: string) => void;
}

export interface SessionOptions {
  deviceName: string;
  protocolVersion: number;
}

interface HeartbeatPayload {
  sentAt: number;
}

interface ProbePayload {
  probeId: number;
}

interface InputAckPayload {
  eventId: number;
  result: number;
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
  /** 对端表示这一帧不需要回执（连续鼠标移动用），省掉一次反向写入。 */
  silent?: boolean;
}

interface HelloAckPayload {
  device: string;
  protocol: number;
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
  /** 范围请求字段：带 fileIndex 表示只要这一段，而不是整个文件。 */
  fileIndex?: number;
  offset?: number;
  length?: number;
}

/**
 * 安全会话的协议层：序号校验、消息分派与出站帧编码。
 *
 * 这里刻意不碰 TLS、workerPort 与原生注入，全部通过端口注入，
 * 因此可以在宿主环境用真实帧序列做端到端验证。
 */
export class ChannelSession {
  private readonly decoder = new FrameDecoder();
  private readonly transport: SessionTransport;
  private readonly input: InputInjectionPort;
  private readonly sink: SessionSink;
  private readonly options: SessionOptions;
  private readonly files?: FileSink;
  private sessionId: string = '';
  private sendSequence: number = 0;
  private receiveSequence: number = 0;
  private moveFailureStreak: number = 0;
  private static readonly MOVE_FAILURE_ALERT: number = 40;

  constructor(transport: SessionTransport, input: InputInjectionPort, sink: SessionSink,
    options: SessionOptions, files?: FileSink) {
    this.transport = transport;
    this.input = input;
    this.sink = sink;
    this.options = options;
    this.files = files;

    // 会话期间的二进制分块由本层解码器直接落盘：不占 JSON 序号，也不进消息队列。
    // 之前把回调挂在 PairingInbox 上，那是配对期专用的解码器，所以一块都没收到。
    // 二进制键鼠帧同样在解码阶段直接注入，不经过 JSON 与消息队列。
    this.decoder.onInputEvent = (event: InputBinaryEvent): void => {
      this.handleBinaryInput(event);
    };

    this.decoder.onBinaryChunk = (chunk: BinaryChunk): void => {
      try {
        this.applyBinaryChunk(chunk);
      } catch (error) {
        this.sink.error(`接收文件块失败：${(error as Error).message}`);
      }
    };
  }

  get session(): string {
    return this.sessionId;
  }

  get outboundSequence(): number {
    return this.sendSequence;
  }

  get inboundSequence(): number {
    return this.receiveSequence;
  }

  /** 把收到的字节拆成完整消息；分片重组由 FrameDecoder 负责。 */
  decode(data: ArrayBuffer): ProtocolMessage[] {
    return this.decoder.push(data);
  }

  reset(): void {
    this.moveFailureStreak = 0;
    this.decoder.reset();
    this.sessionId = '';
    this.sendSequence = 0;
    this.receiveSequence = 0;
  }

  /** 编码并以会话序号发送一条消息；未建立会话时直接拒绝。 */
  async send(type: string, payload: object): Promise<void> {
    if (this.sessionId.length === 0) {
      throw new Error('安全会话尚未建立。');
    }
    this.sendSequence++;
    await this.transport.send(ProtocolCodec.encode(type, this.sessionId, this.sendSequence, payload));
  }

  async handle(message: ProtocolMessage): Promise<void> {
    this.validate(message);

    switch (message.type) {
      case MessageType.HELLO: {
        this.sessionId = message.session;
        const helloAck: HelloAckPayload = {
          device: this.options.deviceName,
          protocol: this.options.protocolVersion
        };
        await this.send(MessageType.HELLO_ACK, helloAck);
        await this.sink.helloReceived();
        break;
      }
      case MessageType.PING: {
        const ping = message.payload as HeartbeatPayload;
        const pong: HeartbeatPayload = { sentAt: ping.sentAt };
        await this.send(MessageType.PONG, pong);
        break;
      }
      case MessageType.PONG:
        break;
      case MessageType.SYNTHETIC: {
        const synthetic = message.payload as ProbePayload;
        this.sink.syntheticReceived(synthetic.probeId);
        const syntheticAck: ProbePayload = { probeId: synthetic.probeId };
        await this.send(MessageType.SYNTHETIC_ACK, syntheticAck);
        break;
      }
      case MessageType.SYNTHETIC_ACK: {
        const acknowledged = message.payload as ProbePayload;
        this.sink.syntheticAcknowledged(acknowledged.probeId);
        break;
      }
      case MessageType.INPUT_ACK:
      case MessageType.CONTROL_ACK: {
        const acknowledgement = message.payload as InputAckPayload;
        this.sink.inputAck(acknowledgement.eventId, acknowledgement.result);
        break;
      }
      case MessageType.KEY: {
        const key = message.payload as InputEventPayload;
        const code = harmonyKeyCode(key.keyCode ?? 0);
        // 未映射的 HID usage 直接回 401，绝不静默丢弃——对端在等 ack。
        const result: number = code === 0 ? 401 : this.input.key(code, key.action ?? 0);
        if (result !== 0) {
          this.sink.error(`key 注入失败：${result}`);
        }
        await this.sendInputAck(key.eventId, result);
        break;
      }
      case MessageType.MOUSE_MOVE: {
        const move = message.payload as InputEventPayload;
        const result = this.input.mouseMove(move.dx ?? 0, move.dy ?? 0);
        if (result !== 0) {
          // 单次失败会自愈（下一帧继续移动即可），逐条上报只会刷屏。
          // 只有连续失败才说明真的注不进去，此时才值得告诉用户。
          this.moveFailureStreak++;
          if (this.moveFailureStreak === ChannelSession.MOVE_FAILURE_ALERT) {
            this.sink.error(`鼠标移动已连续 ${this.moveFailureStreak} 次注入失败（${result}）。`);
          }
        } else {
          this.moveFailureStreak = 0;
        }
        // 连续移动按 silent 约定不回执：对端不等待，回执纯属反向流量浪费。
        if (move.silent !== true) {
          await this.sendInputAck(move.eventId, result);
        }
        break;
      }
      case MessageType.MOUSE_NORMALIZED: {
        const normalized = message.payload as InputEventPayload;
        const result = this.input.mouseNormalized(normalized.xRatio ?? 0, normalized.yRatio ?? 0);
        if (result !== 0) {
          this.sink.error(`mouseNormalized 注入失败：${result}`);
        }
        await this.sendInputAck(normalized.eventId, result);
        break;
      }
      case MessageType.MOUSE_BUTTON: {
        const button = message.payload as InputEventPayload;
        const result = this.input.mouseButton(button.button ?? 0, button.action ?? 0);
        if (result !== 0) {
          this.sink.error(`mouseButton 注入失败：${result}`);
        }
        await this.sendInputAck(button.eventId, result);
        break;
      }
      case MessageType.MOUSE_WHEEL: {
        const wheel = message.payload as InputEventPayload;
        const result = await this.input.mouseWheel(wheel.deltaX ?? 0, wheel.deltaY ?? 0);
        if (result !== 0) {
          this.sink.error(`mouseWheel 注入失败：${result}`);
        }
        await this.sendInputAck(wheel.eventId, result);
        break;
      }
      case MessageType.CONTROL: {
        const control = message.payload as InputEventPayload;
        const result: number = control.command === 'releaseAll' ? this.input.releaseAll() : 400;
        const controlAck: InputAckPayload = { eventId: control.eventId, result };
        await this.send(MessageType.CONTROL_ACK, controlAck);
        break;
      }
      case MessageType.CLIPBOARD: {
        const clipboard = message.payload as ClipboardPayload;
        this.sink.clipboardText(ClipboardCodec.decode(clipboard));
        break;
      }
      case MessageType.FILE_OFFER: {
        const offer = message.payload as FileOfferPayload;
        // 只是"通知"：不落盘、不传数据，等用户真正要取时才发 fileRequest。
        this.sink.filesOffered?.(offer.transferId, offer.files ?? []);
        break;
      }
      case MessageType.FILE_REQUEST: {
        const request = message.payload as FileTransferIdPayload;
        this.sink.filesRequested?.(request.transferId, request.fileIndex ?? -1,
          request.offset ?? 0, request.length ?? 0);
        break;
      }
      case MessageType.FILE_CHUNK: {
        const chunk = message.payload as FileChunkPayload;
        try {
          this.files?.append(chunk.transferId, chunk.fileIndex, chunk.offset, chunk.data);
        } catch (error) {
          await this.abortTransfer(chunk.transferId, (error as Error).message);
        }
        break;
      }
      case MessageType.FILE_DONE: {
        const done = message.payload as FileTransferIdPayload;
        try {
          const paths = this.files?.complete(done.transferId) ?? [];
          this.sink.status(`已接收 ${paths.length} 个文件。`);
          this.sink.filesReceived?.(paths);
        } catch (error) {
          await this.abortTransfer(done.transferId, (error as Error).message);
        }
        break;
      }
      case MessageType.FILE_ABORT: {
        const aborted = message.payload as FileTransferIdPayload;
        const reason = aborted.reason ?? 'aborted';
        this.files?.abort(aborted.transferId, reason);
        this.sink.status(`文件传输被中断：${reason}。`);
        break;
      }
      case MessageType.ERROR:
        throw new Error('对端报告协议错误。');
      default:
        throw new Error(`不支持的消息类型 ${message.type}。`);
    }
  }

  /** 收到二进制文件块：直接写盘，帧序即落盘序。 */
  applyBinaryChunk(chunk: BinaryChunk): void {
    this.files?.appendBytes(chunk.transferId, chunk.fileIndex, chunk.offset, chunk.data);
  }

  /** 二进制键鼠帧：注入后按 silent 决定是否回执。 */
  private handleBinaryInput(event: InputBinaryEvent): void {
    if (event.kind === ProtocolCodec.INPUT_MOUSE_WHEEL) {
      this.input.mouseWheel(event.dx, event.dy)
        .then((result: number) => {
          if (!event.silent) {
            this.sendInputAck(event.eventId, result).catch(() => {
            });
          }
        })
        .catch(() => {
        });
      return;
    }

    let result = 0;
    if (event.kind === ProtocolCodec.INPUT_KEY) {
      result = this.input.key(event.keyCode, event.action);
    } else if (event.kind === ProtocolCodec.INPUT_MOUSE_MOVE) {
      result = this.input.mouseMove(event.dx, event.dy);
      if (result !== 0) {
        this.moveFailureStreak++;
        if (this.moveFailureStreak === ChannelSession.MOVE_FAILURE_ALERT) {
          this.sink.error(`鼠标移动已连续 ${this.moveFailureStreak} 次注入失败（${result}）。`);
        }
      } else {
        this.moveFailureStreak = 0;
      }
    } else if (event.kind === ProtocolCodec.INPUT_MOUSE_BUTTON) {
      result = this.input.mouseButton(event.button, event.action);
    }

    if (!event.silent) {
      this.sendInputAck(event.eventId, result).catch(() => {
      });
    }
  }

  /**
   * 发送二进制文件块：不占 JSON 序号、不做 base64。
   * 对端按 (传输号, 文件序号, 偏移) 匹配到等待中的范围请求。
   */
  async sendBinaryChunk(transferId: number, fileIndex: number, offset: number,
    data: Uint8Array): Promise<void> {
    const frame = ProtocolCodec.encodeBinaryChunk(transferId, fileIndex, offset, data);
    await this.transport.send(frame);
  }

  private async sendInputAck(eventId: number, result: number): Promise<void> {
    const payload: InputAckPayload = { eventId, result };
    await this.send(MessageType.INPUT_ACK, payload);
  }

  /** 本地校验失败时清理并回一条 fileAbort，避免对端一直往里灌数据。 */
  private async abortTransfer(transferId: number, reason: string): Promise<void> {
    this.files?.abort(transferId, reason);
    this.sink.error(`文件传输失败：${reason}。`);
    try {
      const payload: FileTransferIdPayload = { transferId, reason };
      await this.send(MessageType.FILE_ABORT, payload);
    } catch (error) {
      // 会话已断开时无需再通知。
    }
  }

  /**
   * 会话级防重放：序号必须严格 +1，首条必须是 hello，之后 session 必须一致，
   * 且不允许重复 hello。
   */
  private validate(message: ProtocolMessage): void {
    const expectedSequence = this.receiveSequence + 1;
    if (message.seq !== expectedSequence) {
      throw new Error(`invalid_sequence：期望 ${expectedSequence}，实际 ${message.seq}。`);
    }
    if (this.receiveSequence === 0) {
      if (message.type !== MessageType.HELLO) {
        throw new Error('expected_hello：首条消息必须是 hello。');
      }
    } else {
      if (message.session !== this.sessionId) {
        throw new Error('invalid_session：会话标识不一致。');
      }
      if (message.type === MessageType.HELLO) {
        throw new Error('unexpected_hello：对端重复发送 hello。');
      }
    }
    this.receiveSequence = message.seq;
  }
}
