import { describe, expect, it } from '@ohos/hypium';
import { FrameDecoder, MessageType, ProtocolCodec, ProtocolMessage } from '../main/ets/core/protocol/Protocol';
import { ChannelSession, FileEntry, FileSink, InputInjectionPort, SessionOptions,
  SessionSink, SessionTransport } from '../main/ets/core/network/ChannelSession';

const SESSION = 'session-under-test';

interface SentFrame {
  type: string;
  sequence: number;
  payload: object;
}

interface ProbePayload {
  probeId: number;
}

interface HeartbeatPayload {
  sentAt: number;
}

interface InputAckPayload {
  eventId: number;
  result: number;
}

interface HelloAckPayload {
  device: string;
  protocol: number;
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
  silent?: boolean;
}

interface ClipboardPayload {
  data: string;
}

function keyEvent(eventId: number, keyCode: number, action: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, keyCode, action };
  return payload;
}

function moveEvent(eventId: number, dx: number, dy: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, dx, dy };
  return payload;
}

function silentMoveEvent(eventId: number, dx: number, dy: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, dx, dy, silent: true };
  return payload;
}

function normalizedEvent(eventId: number, xRatio: number, yRatio: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, xRatio, yRatio };
  return payload;
}

function buttonEvent(eventId: number, button: number, action: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, button, action };
  return payload;
}

function wheelEvent(eventId: number, deltaX: number, deltaY: number): InputEventPayload {
  const payload: InputEventPayload = { eventId, deltaX, deltaY };
  return payload;
}

function controlEvent(eventId: number, command: string): InputEventPayload {
  const payload: InputEventPayload = { eventId, command };
  return payload;
}

function heartbeat(sentAt: number): HeartbeatPayload {
  const payload: HeartbeatPayload = { sentAt };
  return payload;
}

function probe(probeId: number): ProbePayload {
  const payload: ProbePayload = { probeId };
  return payload;
}

function acknowledgement(eventId: number, result: number): InputAckPayload {
  const payload: InputAckPayload = { eventId, result };
  return payload;
}

interface FileOfferPayloadForTest {
  transferId: number;
  files: FileEntry[];
}

interface FileChunkPayloadForTest {
  transferId: number;
  fileIndex: number;
  offset: number;
  data: string;
}

interface FileTransferIdPayloadForTest {
  transferId: number;
  reason?: string;
}

function offerEvent(transferId: number): FileOfferPayloadForTest {
  const entry: FileEntry = { name: 'a.txt', size: 8 };
  const payload: FileOfferPayloadForTest = { transferId, files: [entry] };
  return payload;
}

function chunkEvent(transferId: number, fileIndex: number, offset: number,
  data: string): FileChunkPayloadForTest {
  const payload: FileChunkPayloadForTest = { transferId, fileIndex, offset, data };
  return payload;
}

function transferIdEvent(transferId: number): FileTransferIdPayloadForTest {
  const payload: FileTransferIdPayloadForTest = { transferId };
  return payload;
}

function abortEvent(transferId: number, reason: string): FileTransferIdPayloadForTest {
  const payload: FileTransferIdPayloadForTest = { transferId, reason };
  return payload;
}

/** 记录出站帧，并把入站消息编码成真实字节流交给 ChannelSession 解码。 */
class Harness {
  readonly sent: SentFrame[] = [];
  readonly events: string[] = [];
  readonly injected: string[] = [];
  readonly clipboard: string[] = [];
  keyResults: number = 0;
  helloCount: number = 0;
  readonly fileEvents: string[] = [];
  failAppend: boolean = false;
  readonly receivedFiles: string[] = [];
  readonly offered: number[] = [];
  readonly requested: number[] = [];
  readonly session: ChannelSession;

  /** 假的落盘端口：只记录调用，不做真实 IO，宿主环境也能跑。 */
  readonly fileSink: FileSink = {
    accept: (transferId: number, files: FileEntry[]): void => {
      this.fileEvents.push(`accept:${transferId}:${files.length}`);
    },
    append: (transferId: number, fileIndex: number, offset: number, base64: string): void => {
      if (this.failAppend) {
        throw new Error('disk_full');
      }
      this.fileEvents.push(`chunk:${transferId}:${fileIndex}:${offset}:${base64.length}`);
    },
    complete: (transferId: number): string[] => {
      this.fileEvents.push(`complete:${transferId}`);
      return ['/data/files/received/1/a.txt'];
    },
    appendBytes: (transferId: number, fileIndex: number, offset: number, data: Uint8Array): void => {
      if (this.failAppend) {
        throw new Error('disk_full');
      }
      this.fileEvents.push(`bytes:${transferId}:${fileIndex}:${offset}:${data.length}`);
    },
    abort: (transferId: number, reason: string): void => {
      this.fileEvents.push(`abort:${transferId}:${reason}`);
    }
  };

  constructor() {
    // 用独立的解码器回读出站帧：既记录内容，又验证出站编码能被正常解析。
    const outboundDecoder = new FrameDecoder();
    const transport: SessionTransport = {
      send: (frame: ArrayBuffer): Promise<void> => {
        const messages = outboundDecoder.push(frame);
        const message = messages[0];
        this.sent.push({ type: message.type, sequence: message.seq, payload: message.payload });
        return Promise.resolve();
      }
    };
    const input: InputInjectionPort = {
      key: (code: number, action: number): number => {
        this.injected.push(`key:${code}:${action}`);
        return this.keyResults;
      },
      mouseMove: (dx: number, dy: number): number => {
        this.injected.push(`move:${dx}:${dy}`);
        return 0;
      },
      mouseNormalized: (xRatio: number, yRatio: number): number => {
        this.injected.push(`normalized:${xRatio}:${yRatio}`);
        return 0;
      },
      mouseButton: (button: number, action: number): number => {
        this.injected.push(`button:${button}:${action}`);
        return 0;
      },
      mouseWheel: (deltaX: number, deltaY: number): Promise<number> => {
        this.injected.push(`wheel:${deltaX}:${deltaY}`);
        return Promise.resolve(0);
      },
      releaseAll: (): number => {
        this.injected.push('releaseAll');
        return 0;
      }
    };
    const sink: SessionSink = {
      status: (detail: string): void => {
        this.events.push(`status:${detail}`);
      },
      error: (detail: string): void => {
        this.events.push(`error:${detail}`);
      },
      syntheticReceived: (probeId: number): void => {
        this.events.push(`syntheticReceived:${probeId}`);
      },
      syntheticAcknowledged: (probeId: number): void => {
        this.events.push(`syntheticAck:${probeId}`);
      },
      inputAck: (eventId: number, result: number): void => {
        this.events.push(`inputAck:${eventId}:${result}`);
      },
      clipboardText: (text: string): void => {
        this.clipboard.push(text);
      },
      filesOffered: (transferId: number, files: FileEntry[]): void => {
        this.offered.push(transferId);
      },
      filesRequested: (transferId: number): void => {
        this.requested.push(transferId);
      },
      filesReceived: (paths: string[]): void => {
        for (const path of paths) {
          this.receivedFiles.push(path);
        }
      },
      helloReceived: (): Promise<void> => {
        this.helloCount++;
        return Promise.resolve();
      }
    };
    const options: SessionOptions = { deviceName: 'harmony', protocolVersion: ProtocolCodec.CURRENT_VERSION };
    this.session = new ChannelSession(transport, input, sink, options, this.fileSink);
  }

  /** 用真实编码器生成入站帧，再经 decode + handle 走完整链路。 */
  async feed(type: string, sequence: number, payload: object): Promise<void> {
    const frame = ProtocolCodec.encode(type, SESSION, sequence, payload);
    const messages = this.session.decode(frame);
    for (const message of messages) {
      await this.session.handle(message);
    }
  }

  async feedHello(sequence: number): Promise<void> {
    const payload: HelloAckPayload = { device: 'windows', protocol: ProtocolCodec.CURRENT_VERSION };
    await this.feed(MessageType.HELLO, sequence, payload);
  }
}

function ackPayload(frame: SentFrame): InputAckPayload {
  return frame.payload as InputAckPayload;
}

async function expectFailure(action: () => Promise<void>): Promise<Error> {
  try {
    await action();
  } catch (error) {
    return error as Error;
  }
  throw new Error('期望抛出异常，但消息被正常处理了。');
}

export default function channelSessionTest() {
  describe('channelSession', () => {
    it('helloEstablishesSessionAndSendsAck', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      expect(harness.session.session).assertEqual(SESSION);
      expect(harness.session.inboundSequence).assertEqual(1);
      expect(harness.sent.length).assertEqual(1);
      expect(harness.sent[0].type).assertEqual(MessageType.HELLO_ACK);
      expect(harness.sent[0].sequence).assertEqual(1);
      expect((harness.sent[0].payload as HelloAckPayload).device).assertEqual('harmony');
      expect(harness.helloCount).assertEqual(1);
    });

    it('firstMessageMustBeHello', 0, async () => {
      const harness = new Harness();

      const error = await expectFailure(() => harness.feed(MessageType.PING, 1, heartbeat(1)));

      expect(error.message).assertContain('expected_hello');
    });

    it('sequenceMustIncreaseByExactlyOne', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      const error = await expectFailure(() => harness.feed(MessageType.PING, 3, heartbeat(1)));

      expect(error.message).assertContain('invalid_sequence');
    });

    it('sessionMismatchIsRejected', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      const frame = ProtocolCodec.encode(MessageType.PING, 'other-session', 2, heartbeat(1));
      const foreign: ProtocolMessage = harness.session.decode(frame)[0];

      const error = await expectFailure(() => harness.session.handle(foreign));

      expect(error.message).assertContain('invalid_session');
    });

    it('duplicateHelloIsRejected', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      const error = await expectFailure(() => harness.feedHello(2));

      expect(error.message).assertContain('unexpected_hello');
    });

    it('pingIsEchoedAsPong', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.PING, 2, heartbeat(1700000000));

      expect(harness.sent.length).assertEqual(2);
      expect(harness.sent[1].type).assertEqual(MessageType.PONG);
      expect(harness.sent[1].sequence).assertEqual(2);
      expect((harness.sent[1].payload as HeartbeatPayload).sentAt).assertEqual(1700000000);
    });

    it('syntheticProbeIsAcknowledged', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.SYNTHETIC, 2, probe(7));

      expect(harness.events.join('|')).assertContain('syntheticReceived:7');
      expect(harness.sent[1].type).assertEqual(MessageType.SYNTHETIC_ACK);
      expect((harness.sent[1].payload as ProbePayload).probeId).assertEqual(7);
    });

    it('unmappedHidKeyIsAcknowledgedWithoutInjection', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.KEY, 2, keyEvent(11, 0xFFFF, 1));

      // 未映射的 usage 必须回 401，否则对端的 5 秒 ack 等待会超时。
      expect(harness.injected.length).assertEqual(0);
      expect(harness.sent[1].type).assertEqual(MessageType.INPUT_ACK);
      expect(ackPayload(harness.sent[1]).eventId).assertEqual(11);
      expect(ackPayload(harness.sent[1]).result).assertEqual(401);
    });

    it('mappedKeyIsInjectedAndItsResultAcknowledged', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.KEY, 2, keyEvent(12, 4, 1));

      expect(harness.injected.length).assertEqual(1);
      expect(harness.injected[0].startsWith('key:')).assertTrue();
      expect(ackPayload(harness.sent[1]).eventId).assertEqual(12);
      expect(ackPayload(harness.sent[1]).result).assertEqual(0);
    });

    it('injectionFailureIsReportedAndStillAcknowledged', 0, async () => {
      const harness = new Harness();
      harness.keyResults = 403;
      await harness.feedHello(1);

      await harness.feed(MessageType.KEY, 2, keyEvent(13, 4, 1));

      expect(ackPayload(harness.sent[1]).result).assertEqual(403);
      expect(harness.events.join('|')).assertContain('error:key 注入失败：403');
    });

    it('everyMouseVariantIsAcknowledged', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      await harness.feed(MessageType.MOUSE_MOVE, 2, moveEvent(21, 3, 4));
      await harness.feed(MessageType.MOUSE_NORMALIZED, 3, normalizedEvent(22, 0.5, 0.25));
      await harness.feed(MessageType.MOUSE_BUTTON, 4, buttonEvent(23, 1, 1));
      await harness.feed(MessageType.MOUSE_WHEEL, 5, wheelEvent(24, 0, -120));

      expect(ackPayload(harness.sent[1]).eventId).assertEqual(21);
      expect(ackPayload(harness.sent[2]).eventId).assertEqual(22);
      expect(ackPayload(harness.sent[3]).eventId).assertEqual(23);
      expect(ackPayload(harness.sent[4]).eventId).assertEqual(24);
      expect(harness.injected.length).assertEqual(4);
    });

    it('silentMouseMoveIsInjectedWithoutAck', 0, async () => {      const harness = new Harness();
      await harness.feedHello(1);
      const sentBefore = harness.sent.length;

      await harness.feed(MessageType.MOUSE_MOVE, 2, silentMoveEvent(25, 6, -7));

      // 连续移动不回执：省掉每次移动一次反向写入。
      expect(harness.injected.length).assertEqual(1);
      expect(harness.sent.length).assertEqual(sentBefore);
    });

    it('fileOfferOnlyNotifiesWithoutWriting', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.FILE_OFFER, 2, offerEvent(41));

      // 关键语义：复制只通知，不落盘、不建目录。
      expect(harness.offered.length).assertEqual(1);
      expect(harness.offered[0]).assertEqual(41);
      expect(harness.fileEvents.length).assertEqual(0);
    });

    it('fileRequestIsReportedToWorker', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.FILE_REQUEST, 2, transferIdEvent(41));

      expect(harness.requested.length).assertEqual(1);
      expect(harness.requested[0]).assertEqual(41);
    });

    it('chunksAfterAcceptWriteThroughToSink', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      // worker 收到用户的"接收"后自行 accept，会话层不再代劳。
      harness.fileSink.accept(41, [{ name: 'a.txt', size: 8 }]);

      await harness.feed(MessageType.FILE_CHUNK, 2, chunkEvent(41, 0, 0, 'AAAAAAAA'));
      await harness.feed(MessageType.FILE_DONE, 3, transferIdEvent(41));

      expect(harness.fileEvents.join('|')).assertContain('chunk:41:0:0:8');
      expect(harness.fileEvents.join('|')).assertContain('complete:41');
      expect(harness.receivedFiles.length).assertEqual(1);
    });

    it('fileChunkFailureAbortsAndNotifiesPeer', 0, async () => {
      const harness = new Harness();
      harness.failAppend = true;
      await harness.feedHello(1);
      harness.fileSink.accept(42, [{ name: 'a.txt', size: 8 }]);
      const sentBefore = harness.sent.length;

      await harness.feed(MessageType.FILE_CHUNK, 2, chunkEvent(42, 0, 0, 'AAAA'));

      // 本地写失败：清理并向对端发 fileAbort，避免对方继续灌数据。
      expect(harness.fileEvents.join('|')).assertContain('abort:42:disk_full');
      expect(harness.sent.length).assertEqual(sentBefore + 1);
      expect(harness.sent[harness.sent.length - 1].type).assertEqual(MessageType.FILE_ABORT);
    });

    it('fileAbortStopsTheTransfer', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      harness.fileSink.accept(43, [{ name: 'a.txt', size: 8 }]);

      await harness.feed(MessageType.FILE_ABORT, 2, abortEvent(43, 'cancelled'));

      expect(harness.fileEvents.join('|')).assertContain('abort:43:cancelled');
      expect(harness.events.join('|')).assertContain('文件传输被中断');
    });

    it('controlReleaseAllIsAcknowledged', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.CONTROL, 2, controlEvent(31, 'releaseAll'));

      expect(harness.injected.join('|')).assertContain('releaseAll');
      expect(harness.sent[1].type).assertEqual(MessageType.CONTROL_ACK);
      expect(ackPayload(harness.sent[1]).eventId).assertEqual(31);
      expect(ackPayload(harness.sent[1]).result).assertEqual(0);
    });

    it('unknownControlCommandIsAcknowledgedWith400', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.CONTROL, 2, controlEvent(32, 'reboot'));

      expect(ackPayload(harness.sent[1]).result).assertEqual(400);
    });

    it('clipboardPayloadIsRoutedToSink', 0, async () => {
      // 宿主单测环境没有可用的 util.Base64Helper（encodeToStringSync 返回空串），
      // 因此这里只验证消息被正确路由到剪贴板通道；文本编解码的往返
      // 由 Windows 侧 ClipboardTextTests 与真机验证覆盖。
      const harness = new Harness();
      await harness.feedHello(1);
      const payload: ClipboardPayload = { data: 'AAAA' };

      await harness.feed(MessageType.CLIPBOARD, 2, payload);

      expect(harness.clipboard.length).assertEqual(1);
    });

    it('malformedClipboardPayloadIsRejected', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      const payload: ClipboardPayload = { data: 'not-base64!' };

      const error = await expectFailure(() => harness.feed(MessageType.CLIPBOARD, 2, payload));

      expect(error.message).assertContain('剪贴板数据格式无效');
    });

    it('inputAcknowledgementFromPeerIsSurfaced', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      await harness.feed(MessageType.INPUT_ACK, 2, acknowledgement(41, 0));

      expect(harness.events.join('|')).assertContain('inputAck:41:0');
      expect(harness.sent.length).assertEqual(1);
    });

    it('unsupportedMessageTypeClosesSession', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);

      const error = await expectFailure(() => harness.feed('teleport', 2, acknowledgement(1, 0)));

      expect(error.message).assertContain('不支持的消息类型');
    });

    it('sendBeforeSessionIsEstablishedIsRejected', 0, async () => {
      const harness = new Harness();

      const error = await expectFailure(() => harness.session.send(MessageType.SYNTHETIC, probe(1)));

      expect(error.message).assertContain('安全会话尚未建立');
    });

    it('resetClearsSessionAndSequences', 0, async () => {
      const harness = new Harness();
      await harness.feedHello(1);
      expect(harness.session.session).assertEqual(SESSION);

      harness.session.reset();

      expect(harness.session.session).assertEqual('');
      expect(harness.session.outboundSequence).assertEqual(0);
      expect(harness.session.inboundSequence).assertEqual(0);
      // 重置后可以把下一条连接的 hello 当作首帧处理。
      await harness.feedHello(1);
      expect(harness.session.session).assertEqual(SESSION);
    });
  });
}
