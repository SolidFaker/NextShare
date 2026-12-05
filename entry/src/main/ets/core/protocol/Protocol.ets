import { buffer } from '@kit.ArkTS';

export interface ProtocolMessage {
  v: number;
  type: string;
  session: string;
  seq: number;
  payload: object;
}

export class MessageType {
  static readonly HELLO: string = 'hello';
  static readonly HELLO_ACK: string = 'helloAck';
  static readonly PING: string = 'ping';
  static readonly PONG: string = 'pong';
  static readonly SYNTHETIC: string = 'synthetic';
  static readonly SYNTHETIC_ACK: string = 'syntheticAck';
  static readonly ERROR: string = 'error';
  static readonly PAIR_READY: string = 'pairReady';
  static readonly PAIR_CHALLENGE: string = 'pairChallenge';
  static readonly PIN_PROOF: string = 'pinProof';
  static readonly PAIR_RESUME: string = 'pairResume';
  static readonly PAIR_RESULT: string = 'pairResult';
  static readonly KEY: string = 'key';
  static readonly MOUSE_MOVE: string = 'mouseMove';
  static readonly MOUSE_NORMALIZED: string = 'mouseNormalized';
  static readonly MOUSE_BUTTON: string = 'mouseButton';
  static readonly MOUSE_WHEEL: string = 'mouseWheel';
  static readonly INPUT_ACK: string = 'inputAck';
  static readonly CONTROL: string = 'control';
  static readonly CONTROL_ACK: string = 'controlAck';
  static readonly DISPLAY_INFO: string = 'displayInfo';
  static readonly CLIPBOARD: string = 'clipboard';
  static readonly FILE_OFFER: string = 'fileOffer';
  static readonly FILE_CHUNK: string = 'fileChunk';
  static readonly FILE_DONE: string = 'fileDone';
  static readonly FILE_ABORT: string = 'fileAbort';
  static readonly FILE_REQUEST: string = 'fileRequest';
}

export class ProtocolError extends Error {
  readonly code: string;

  constructor(code: string, message: string) {
    super(message);
    this.code = code;
    this.name = 'ProtocolError';
  }
}

export class ProtocolCodec {
  static readonly CURRENT_VERSION: number = 2;
  /** 二进制分块帧：首字节标记 + 传输号(4) + 文件序号(4) + 偏移(8)。 */
  static readonly BINARY_MARKER: number = 0;
  static readonly INPUT_MARKER: number = 1;
  static readonly INPUT_HEADER_BYTES: number = 7;
  static readonly INPUT_KEY: number = 1;
  static readonly INPUT_MOUSE_MOVE: number = 2;
  static readonly INPUT_MOUSE_BUTTON: number = 3;
  static readonly INPUT_MOUSE_WHEEL: number = 4;
  static readonly BINARY_HEADER_BYTES: number = 17;
  /** 帧上限：文件块走二进制后不再受 base64 膨胀约束，256 KiB 让每块固定开销摊薄 4 倍。 */
  static readonly MAX_PAYLOAD_BYTES: number = 256 * 1024;

  static encodeUtf8(text: string): Uint8Array {
    return new Uint8Array(buffer.from(text, 'utf-8').buffer);
  }

  static encode(type: string, session: string, sequence: number, payload: object): ArrayBuffer {
    const message: ProtocolMessage = {
      v: ProtocolCodec.CURRENT_VERSION,
      type,
      session,
      seq: sequence,
      payload
    };
    const json = JSON.stringify(message);
    const body = ProtocolCodec.encodeUtf8(json);
    if (body.length === 0) {
      throw new ProtocolError('invalid_json', 'Encoded message is empty.');
    }
    const frame = new Uint8Array(4 + body.length);
    frame[0] = (body.length >>> 24) & 0xFF;
    frame[1] = (body.length >>> 16) & 0xFF;
    frame[2] = (body.length >>> 8) & 0xFF;
    frame[3] = body.length & 0xFF;
    for (let index = 0; index < body.length; index++) {
      frame[4 + index] = body[index];
    }
    return frame.buffer;
  }

  /**
   * 编码文件数据块：不套 JSON、不做 base64，省掉 33% 膨胀与编解码开销。
   * 首字节 0x00 作标记，JSON 对象必以 '{' 开头，两者不会混淆。
   */
  static encodeBinaryChunk(transferId: number, fileIndex: number, offset: number,
    data: Uint8Array): ArrayBuffer {
    const bodyLength = ProtocolCodec.BINARY_HEADER_BYTES + data.length;
    const frame = new Uint8Array(4 + bodyLength);
    frame[0] = (bodyLength >>> 24) & 0xFF;
    frame[1] = (bodyLength >>> 16) & 0xFF;
    frame[2] = (bodyLength >>> 8) & 0xFF;
    frame[3] = bodyLength & 0xFF;
    frame[4] = ProtocolCodec.BINARY_MARKER;
    ProtocolCodec.writeUint32(frame, 5, transferId);
    ProtocolCodec.writeUint32(frame, 9, fileIndex);
    // 偏移按 64 位写入：高 32 位 = floor(offset / 2^32)，低 32 位 = offset mod 2^32。
    ProtocolCodec.writeUint32(frame, 13, Math.floor(offset / 4294967296));
    ProtocolCodec.writeUint32(frame, 17, offset % 4294967296);
    frame.set(data, 4 + ProtocolCodec.BINARY_HEADER_BYTES);
    return frame.buffer;
  }

  private static writeUint32(frame: Uint8Array, at: number, value: number): void {
    frame[at] = (value >>> 24) & 0xFF;
    frame[at + 1] = (value >>> 16) & 0xFF;
    frame[at + 2] = (value >>> 8) & 0xFF;
    frame[at + 3] = value & 0xFF;
  }

  /** 解析二进制键鼠帧：[标记][类型][eventId(4)][silent(1)][载荷]。 */
  static decodeInputFrame(payload: Uint8Array): InputBinaryEvent {
    const kind = payload[1];
    const eventId = ProtocolCodec.readUint32(payload, 2);
    const silent = payload[6] === 1;
    const body = ProtocolCodec.INPUT_HEADER_BYTES;
    const event: InputBinaryEvent = {
      kind, eventId, silent, keyCode: 0, action: 0, dx: 0, dy: 0, button: 0
    };

    if (kind === ProtocolCodec.INPUT_KEY && payload.length >= body + 3) {
      event.keyCode = (payload[body] << 8) + payload[body + 1];
      event.action = payload[body + 2];
    } else if ((kind === ProtocolCodec.INPUT_MOUSE_MOVE ||
      kind === ProtocolCodec.INPUT_MOUSE_WHEEL) && payload.length >= body + 8) {
      event.dx = ProtocolCodec.readInt32(payload, body);
      event.dy = ProtocolCodec.readInt32(payload, body + 4);
    } else if (kind === ProtocolCodec.INPUT_MOUSE_BUTTON && payload.length >= body + 2) {
      event.button = payload[body];
      event.action = payload[body + 1];
    }
    return event;
  }

  private static readInt32(source: Uint8Array, at: number): number {
    const value = ProtocolCodec.readUint32(source, at);
    return value >= 0x80000000 ? value - 0x100000000 : value;
  }

  /** 解析二进制分块：标记(1) + 传输号(4) + 文件序号(4) + 偏移(8) + 数据。 */
  static decodeBinaryChunk(payload: Uint8Array): BinaryChunk {
    const transferId = ProtocolCodec.readUint32(payload, 1);
    const fileIndex = ProtocolCodec.readUint32(payload, 5);
    const high = ProtocolCodec.readUint32(payload, 9);
    const low = ProtocolCodec.readUint32(payload, 13);
    // payload 已是去掉 4 字节长度前缀后的载荷，数据直接从头部之后开始。
    const header = ProtocolCodec.BINARY_HEADER_BYTES;
    const chunk: BinaryChunk = {
      transferId,
      fileIndex,
      offset: high * 4294967296 + low,
      // 用视图而不是复制：每块 64 KiB 都拷一份，3.8 GB 就是 3.8 GB 的额外分配。
      data: payload.subarray(header)
    };
    return chunk;
  }

  private static readUint32(source: Uint8Array, at: number): number {
    return source[at] * 0x1000000 + (source[at + 1] << 16) + (source[at + 2] << 8) + source[at + 3];
  }

  static decodePayload(payload: Uint8Array): ProtocolMessage {
    const json = buffer.from(payload).toString('utf-8');
    const message = JSON.parse(json) as ProtocolMessage;
    if (message.v !== ProtocolCodec.CURRENT_VERSION) {
      throw new ProtocolError('unsupported_version', `Unsupported protocol version ${message.v}.`);
    }
    if (typeof message.type !== 'string' || message.type.length === 0 || message.type.length > 32) {
      throw new ProtocolError('invalid_type', 'The message type is missing or too long.');
    }
    if (typeof message.session !== 'string' || message.session.length === 0 || message.session.length > 64) {
      throw new ProtocolError('invalid_session', 'The session identifier is missing or too long.');
    }
    if (!Number.isInteger(message.seq) || message.seq <= 0) {
      throw new ProtocolError('invalid_sequence', 'Message sequence numbers start at one.');
    }
    if (message.payload === null || typeof message.payload !== 'object' || Array.isArray(message.payload)) {
      throw new ProtocolError('invalid_payload', 'The message payload must be a JSON object.');
    }
    return message;
  }
}

/** 二进制键鼠事件：和文件块共用二进制外框，靠首字节区分。 */
export interface InputBinaryEvent {
  kind: number;
  eventId: number;
  silent: boolean;
  keyCode: number;
  action: number;
  dx: number;
  dy: number;
  button: number;
}

/** 收到的二进制文件块。 */
export interface BinaryChunk {
  transferId: number;
  fileIndex: number;
  offset: number;
  data: Uint8Array;
}

export class FrameDecoder {
  private buffer: Uint8Array = new Uint8Array(0);
  /** 二进制分块不走 JSON 解析，直接交给上层落盘；帧序由解码顺序保证。 */
  onBinaryChunk?: (chunk: BinaryChunk) => void;
  /** 二进制键鼠事件，同样不走 JSON 解析。 */
  onInputEvent?: (event: InputBinaryEvent) => void;

  reset(): void {
    this.buffer = new Uint8Array(0);
  }

  push(data: ArrayBuffer): ProtocolMessage[] {
    const incoming = new Uint8Array(data);
    // 没有残留时直接解析本次数据，避免每次都整块拼接复制；
    // 大批量文件传输下这条路径每毫秒都在跑，复制开销很可观。
    let source: Uint8Array;
    if (this.buffer.length === 0) {
      source = incoming;
    } else {
      source = new Uint8Array(this.buffer.length + incoming.length);
      source.set(this.buffer, 0);
      source.set(incoming, this.buffer.length);
    }
    this.buffer = source;

    const messages: ProtocolMessage[] = [];
    let offset = 0;
    while (this.buffer.length - offset >= 4) {
      const payloadSize = this.buffer[offset] * 0x1000000 +
        (this.buffer[offset + 1] << 16) +
        (this.buffer[offset + 2] << 8) +
        this.buffer[offset + 3];
      if (payloadSize <= 0 || payloadSize > ProtocolCodec.MAX_PAYLOAD_BYTES) {
        throw new ProtocolError('invalid_frame_size', `Frame payload size ${payloadSize} is invalid.`);
      }
      if (this.buffer.length - offset < 4 + payloadSize) {
        break;
      }

      const payload = this.buffer.slice(offset + 4, offset + 4 + payloadSize);
      if (payload.length > 0 && payload[0] === ProtocolCodec.BINARY_MARKER) {
        this.onBinaryChunk?.(ProtocolCodec.decodeBinaryChunk(payload));
      } else if (payload.length > 0 && payload[0] === ProtocolCodec.INPUT_MARKER) {
        this.onInputEvent?.(ProtocolCodec.decodeInputFrame(payload));
      } else {
        messages.push(ProtocolCodec.decodePayload(payload));
      }
      offset += 4 + payloadSize;
    }

    this.buffer = this.buffer.slice(offset);
    return messages;
  }
}
