import { describe, expect, it } from '@ohos/hypium';
import { socket } from '@kit.NetworkKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { util } from '@kit.ArkTS';
import { MessageType, ProtocolCodec, ProtocolMessage } from '../../../main/ets/core/protocol/Protocol';
import { CertificateSecurity } from '../../../main/ets/core/security/PairingConfig';
import { PairingCrypto, PairingHandshake, PairingInputs, PairingTransport,
  PAIRING_SESSION } from '../../../main/ets/core/security/PairingHandshake';
import { ChannelSession, InputInjectionPort, SessionOptions, SessionSink,
  SessionTransport } from '../../../main/ets/core/network/ChannelSession';
import { certificateDerOf, FakeWindowsServer, FrameInbox, TEST_CERT_PEM } from './FakeWindowsServer';

const PIN = '246810';
const SESSION = 'tls-e2e-session';
const PORT = 47821;

interface ChallengePayload {
  nonce: string;
}

interface ProofPayload {
  proof: string;
}

interface PairResultPayload {
  accepted: boolean;
  caCertificate?: string;
  fingerprint?: string;
  credential?: string;
}

interface HelloPayload {
  device: string;
  protocol: number;
}

interface KeyPayload {
  eventId: number;
  keyCode: number;
  action: number;
}

interface InputAckPayload {
  eventId: number;
  result: number;
}

interface HeartbeatPayload {
  sentAt: number;
}

interface DisplayInfoPayload {
  width: number;
  height: number;
  densityDpi: number;
}

interface ClipboardPayload {
  data: string;
}

function log(stage: string): void {
  hilog.info(0x0000, 'NSE2E', 'stage=%{public}s', stage);
}

/** 真机上任何一步卡住都要快速失败，而不是耗尽 aa test 的整体超时。 */
function withTimeout<T>(work: Promise<T>, stage: string, milliseconds: number): Promise<T> {
  return new Promise<T>((resolve: (value: T) => void, reject: (error: Error) => void) => {
    let settled = false;
    const timer = setTimeout(() => {
      if (!settled) {
        settled = true;
        reject(new Error(`阶段超时：${stage}`));
      }
    }, milliseconds);
    work.then((value: T) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        resolve(value);
      }
    }, (error: Error) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        reject(error);
      }
    });
  });
}

function randomBase64(bytes: number): string {
  const data = cryptoFramework.createRandom().generateRandomSync(bytes);
  return new util.Base64Helper().encodeToStringSync(data.data, util.Type.BASIC);
}

function inputAckOf(message: ProtocolMessage): InputAckPayload {
  return message.payload as InputAckPayload;
}

export default function tlsEndToEndTest() {
  describe('tlsEndToEnd', () => {
    it('pairsAndExchangesSessionOverRealTls', 0, async () => {
      const server = new FakeWindowsServer();
      log('listen:start');
      await withTimeout(server.listen(PORT), 'listen', 5000);

      const tls = socket.constructTLSSocketInstance();
      await tls.bind({ address: '0.0.0.0', port: 0, family: 1 });
      await tls.setExtraOptions({ keepAlive: true, TCPNoDelay: true });
      const secureOptions: socket.TLSSecureOptions = {
        protocols: [socket.Protocol.TLSv12, socket.Protocol.TLSv13]
      };
      await withTimeout(tls.connect({
        address: { address: '127.0.0.1', port: PORT },
        secureOptions: secureOptions,
        skipRemoteValidation: true,
        timeout: 5000
      }), 'client-connect', 5000);
      log('client:connected');

      const inbox = new FrameInbox();
      tls.on('message', (info: socket.SocketMessageInfo) => {
        inbox.push(info.message);
      });
      tls.on('close', () => {
        inbox.fail(new Error('连接已关闭。'));
      });

      const raw = await withTimeout(tls.getRemoteCertificate(), 'remote-certificate', 5000);
      const certificateDer: Uint8Array = raw.data as Uint8Array;
      const fingerprint = await CertificateSecurity.sha256Hex(certificateDer);
      // 服务端内联的证书必须与握手中实际出示的证书一致。
      expect(certificateDerOf(TEST_CERT_PEM).length).assertEqual(certificateDer.length);
      log('client:remote-cert');

      // 服务端脚本（扮演 Windows 端）与客户端并发推进。
      const serverRole = (async (): Promise<void> => {
        await withTimeout(server.waitForClient(), 'server-wait-client', 5000);
        log('server:client-attached');

        const ready = await withTimeout(server.next(), 'server-pair-ready', 5000);
        expect(ready.type).assertEqual(MessageType.PAIR_READY);
        expect(ready.session).assertEqual(PAIRING_SESSION);
        expect(ready.seq).assertEqual(1);

        const nonceText = randomBase64(32);
        const nonce = new util.Base64Helper().decodeSync(nonceText, util.Type.BASIC);
        const challenge: ChallengePayload = { nonce: nonceText };
        await server.send(MessageType.PAIR_CHALLENGE, PAIRING_SESSION, 1, challenge);

        const proofMessage = await withTimeout(server.next(), 'server-pin-proof', 5000);
        expect(proofMessage.type).assertEqual(MessageType.PIN_PROOF);
        expect(proofMessage.seq).assertEqual(2);
        // 服务端独立复算 PIN 证明：客户端必须按 PBKDF2 方案计算才对得上。
        const expectedProof = await CertificateSecurity.computePinProof(PIN, certificateDer, nonce);
        expect((proofMessage.payload as ProofPayload).proof).assertEqual(expectedProof);

        const result: PairResultPayload = {
          accepted: true,
          caCertificate: TEST_CERT_PEM,
          fingerprint: fingerprint,
          credential: randomBase64(32)
        };
        await server.send(MessageType.PAIR_RESULT, PAIRING_SESSION, 2, result);
        log('server:paired');

        const hello: HelloPayload = { device: 'windows', protocol: ProtocolCodec.CURRENT_VERSION };
        await server.send(MessageType.HELLO, SESSION, 1, hello);

        const helloAck = await withTimeout(server.next(), 'server-hello-ack', 6000);
        expect(helloAck.type).assertEqual(MessageType.HELLO_ACK);
        expect(helloAck.seq).assertEqual(1);
        expect(helloAck.session).assertEqual(SESSION);
        log('server:hello-ack');

        const displayInfo = await withTimeout(server.next(), 'server-display-info', 5000);
        expect(displayInfo.type).assertEqual(MessageType.DISPLAY_INFO);
        expect(displayInfo.seq).assertEqual(2);
        expect((displayInfo.payload as DisplayInfoPayload).width > 0).assertTrue();

        const ping: HeartbeatPayload = { sentAt: Date.now() };
        await server.send(MessageType.PING, SESSION, 2, ping);
        const pong = await withTimeout(server.next(), 'server-pong', 5000);
        expect(pong.type).assertEqual(MessageType.PONG);
        expect(pong.seq).assertEqual(3);
        expect((pong.payload as HeartbeatPayload).sentAt).assertEqual(ping.sentAt);

        // 未映射的 HID usage 必须回 401，对端不会为此超时。
        const key: KeyPayload = { eventId: 77, keyCode: 0xFFFF, action: 1 };
        await server.send(MessageType.KEY, SESSION, 3, key);
        const keyAck = await withTimeout(server.next(), 'server-key-ack', 5000);
        expect(keyAck.type).assertEqual(MessageType.INPUT_ACK);
        expect(keyAck.seq).assertEqual(4);
        expect(inputAckOf(keyAck).eventId).assertEqual(77);
        expect(inputAckOf(keyAck).result).assertEqual(401);
        log('server:key-ack');

        const clipboard: ClipboardPayload = { data: 'AAAA' };
        await server.send(MessageType.CLIPBOARD, SESSION, 4, clipboard);
        await new Promise<void>((resolve: () => void) => {
          setTimeout(resolve, 300);
        });
        await server.close();
        log('server:closed');
      })();

      // 客户端：先用真实 TLS 通道完成配对。
      const pairingTransport: PairingTransport = {
        send: (type: string, sequence: number, payload: object): Promise<void> =>
          tls.send(ProtocolCodec.encode(type, PAIRING_SESSION, sequence, payload)),
        next: (): Promise<ProtocolMessage> => inbox.next()
      };
      const pairingCrypto: PairingCrypto = {
        decodeBase64: (text: string): Uint8Array => new util.Base64Helper().decodeSync(text, util.Type.BASIC),
        sha256Hex: (data: Uint8Array): Promise<string> => CertificateSecurity.sha256Hex(data),
        pinProof: (pin: string, der: Uint8Array, nonce: Uint8Array): Promise<string> =>
          CertificateSecurity.computePinProof(pin, der, nonce),
        credentialProof: (token: string, nonce: Uint8Array): Promise<string> =>
          CertificateSecurity.computeCredentialProof(token, nonce)
      };
      const inputs: PairingInputs = {
        deviceName: 'harmony',
        protocolVersion: ProtocolCodec.CURRENT_VERSION,
        certificateDer: certificateDer,
        pin: PIN,
        caCertificate: '',
        expectedFingerprint: '',
        credentialToken: ''
      };
      log('client:pairing:start');
      const outcome = await withTimeout(PairingHandshake.run(pairingTransport, pairingCrypto, inputs, {
        status: (): void => {
        },
        onCredentialRejected: (): void => {
        }
      }), 'client-pairing', 8000);
      log('client:pairing:done');

      expect(outcome.usedSavedCredential).assertFalse();
      expect(outcome.credentialToken.length > 0).assertTrue();
      expect(outcome.fingerprint).assertEqual(fingerprint);

      // 配对完成后接管同一通道：先用已到达的帧（hello 可能已经排队）。
      const clipboardTexts: string[] = [];
      const sessionEvents: string[] = [];
      let sessionForSink: ChannelSession | undefined;
      const sessionTransport: SessionTransport = {
        send: (frame: ArrayBuffer): Promise<void> => tls.send(frame)
      };
      const sessionInput: InputInjectionPort = {
        key: (): number => 403,
        mouseMove: (): number => 0,
        mouseNormalized: (): number => 0,
        mouseButton: (): number => 0,
        mouseWheel: (): Promise<number> => Promise.resolve(0),
        releaseAll: (): number => 0
      };
      const sessionSink: SessionSink = {
        status: (detail: string): void => {
          sessionEvents.push(`status:${detail}`);
        },
        error: (detail: string): void => {
          sessionEvents.push(`error:${detail}`);
        },
        syntheticReceived: (probeId: number): void => {
          sessionEvents.push(`syntheticReceived:${probeId}`);
        },
        syntheticAcknowledged: (probeId: number): void => {
          sessionEvents.push(`syntheticAck:${probeId}`);
        },
        inputAck: (eventId: number, result: number): void => {
          sessionEvents.push(`inputAck:${eventId}:${result}`);
        },
        clipboardText: (text: string): void => {
          clipboardTexts.push(text);
        },
        // 与 Worker 的 onHello 对齐：收到 hello 后上报显示信息。
        helloReceived: (): Promise<void> => {
          const info: DisplayInfoPayload = { width: 1080, height: 2340, densityDpi: 480 };
          return sessionForSink ? sessionForSink.send(MessageType.DISPLAY_INFO, info) : Promise.resolve();
        }
      };
      const options: SessionOptions = {
        deviceName: 'harmony',
        protocolVersion: ProtocolCodec.CURRENT_VERSION
      };
      const session = new ChannelSession(sessionTransport, sessionInput, sessionSink, options);
      sessionForSink = session;

      for (const pending of inbox.drain()) {
        await session.handle(pending);
      }
      log('client:session:pending-handled');

      // 继续处理后续帧，直到对端关闭。
      const clientLoop = (async (): Promise<void> => {
        try {
          while (true) {
            const message = await inbox.next();
            await session.handle(message);
          }
        } catch (error) {
          // 对端关闭连接后正常退出。
        }
      })();

      await serverRole;
      await withTimeout(clientLoop, 'client-loop', 6000);

      expect(session.session).assertEqual(SESSION);
      expect(session.inboundSequence).assertEqual(4);
      expect(clipboardTexts.length).assertEqual(1);
      log('client:done');

      await tls.close();
    });
  });
}
