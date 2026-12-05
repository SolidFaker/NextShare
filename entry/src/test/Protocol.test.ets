import { describe, expect, it } from '@ohos/hypium';
import { FrameDecoder, ProtocolCodec } from '../main/ets/core/protocol/Protocol';

interface TestProbePayload {
  probeId: number;
}

interface TestHeartbeatPayload {
  sentAt: number;
}

function expectProtocolError(action: () => void): void {
  let threw = false;
  try {
    action();
  } catch (error) {
    threw = true;
  }
  expect(threw).assertTrue();
}

export default function protocolTest() {
  describe('protocolTest', () => {
    it('utf8EncodingProducesBytes', 0, () => {
      const bytes = ProtocolCodec.encodeUtf8('test');
      expect(bytes.length).assertEqual(4);
      expect(bytes[0]).assertEqual(116);
      expect(bytes[3]).assertEqual(116);
    });

    it('frameRoundTrip', 0, () => {
      const payload: TestProbePayload = { probeId: 42 };
      const encoded = ProtocolCodec.encode('synthetic', 'session-a', 7, payload);
      const bytes = new Uint8Array(encoded);
      expect(bytes[0]).assertEqual(0);
      expect(bytes[3]).assertEqual(encoded.byteLength - 4);
      const decoder = new FrameDecoder();
      const messages = decoder.push(encoded);
      expect(messages.length).assertEqual(1);
      expect(messages[0].type).assertEqual('synthetic');
      expect(messages[0].session).assertEqual('session-a');
      expect(messages[0].seq).assertEqual(7);
    });

    it('fragmentedFrameIsReassembled', 0, () => {
      const payload: TestHeartbeatPayload = { sentAt: 123456 };
      const encoded = ProtocolCodec.encode('ping', 'session-b', 1, payload);
      const frame = new Uint8Array(encoded);
      const decoder = new FrameDecoder();
      const first = frame.slice(0, 3).buffer as ArrayBuffer;
      const second = frame.slice(3, 11).buffer as ArrayBuffer;
      const third = frame.slice(11).buffer as ArrayBuffer;
      expect(decoder.push(first).length).assertEqual(0);
      expect(decoder.push(second).length).assertEqual(0);
      const messages = decoder.push(third);
      expect(messages.length).assertEqual(1);
    });

    it('oversizedFrameIsRejected', 0, () => {
      const decoder = new FrameDecoder();
      // 超过当前帧上限 1 字节：长度字段按大端写入。
      const oversize = ProtocolCodec.MAX_PAYLOAD_BYTES + 1;
      const header = new Uint8Array([
        (oversize >>> 24) & 0xFF, (oversize >>> 16) & 0xFF,
        (oversize >>> 8) & 0xFF, oversize & 0xFF
      ]).buffer as ArrayBuffer;
      expectProtocolError(() => {
        decoder.push(header);
      });
    });

    it('unsupportedVersionIsRejected', 0, () => {
      const json = `{"v":${ProtocolCodec.CURRENT_VERSION + 1},"type":"ping","session":"session-c","seq":1,"payload":{}}`;
      const bytes = ProtocolCodec.encodeUtf8(json);
      expectProtocolError(() => {
        ProtocolCodec.decodePayload(bytes);
      });
    });

    it('zeroSequenceIsRejected', 0, () => {
      const json = `{"v":${ProtocolCodec.CURRENT_VERSION},"type":"ping","session":"session-d","seq":0,"payload":{}}`;
      const bytes = ProtocolCodec.encodeUtf8(json);
      expectProtocolError(() => {
        ProtocolCodec.decodePayload(bytes);
      });
    });
  });
}
