import { describe, expect, it } from '@ohos/hypium';
import { MessageType, ProtocolCodec, ProtocolMessage } from '../main/ets/core/protocol/Protocol';
import { CertificateSecurity } from '../main/ets/core/security/PairingConfig';
import { PairingHandshake, PairingCrypto, PairingInputs, PairingOutcome, PairingRejectedError,
  PairingSink, PairingTransport, PAIRING_SESSION } from '../main/ets/core/security/PairingHandshake';
import { sha256ForTest } from './Sha256Test';

interface SentFrame {
  type: string;
  sequence: number;
  payload: object;
}

interface ProofPayload {
  proof: string;
}

interface ChallengePayload {
  nonce: string;
}

interface PairResultPayload {
  accepted: boolean;
  reason?: string;
  caCertificate?: string;
  fingerprint?: string;
  credential?: string;
}

const CERTIFICATE_DER: Uint8Array = new Uint8Array([0, 1, 2, 253, 254, 255]);
const ISSUED_CREDENTIAL = 'Y3JlZGVudGlhbC0zMmJ5dGVzLXBsYWNlaG9sZGVyISE=';

/** 把 nonce 文本直接当作字节序列：本测试只关心握手编排，真实密码学由 PinProof 测试覆盖。 */
function nonceBytes(text: string): Uint8Array {
  const bytes = new Uint8Array(text.length);
  for (let index = 0; index < text.length; index++) {
    bytes[index] = text.charCodeAt(index) & 0xFF;
  }
  return bytes;
}

function nonceHex(nonce: Uint8Array): string {
  return CertificateSecurity.toHex(nonce);
}

const crypto: PairingCrypto = {
  decodeBase64: (text: string): Uint8Array => nonceBytes(text),
  sha256Hex: (data: Uint8Array): Promise<string> =>
    Promise.resolve(CertificateSecurity.toHex(sha256ForTest(data))),
  pinProof: (pin: string, der: Uint8Array, nonce: Uint8Array): Promise<string> =>
    Promise.resolve(`pin:${pin}:${CertificateSecurity.toHex(der).length}:${nonceHex(nonce)}`),
  credentialProof: (token: string, nonce: Uint8Array): Promise<string> =>
    Promise.resolve(`cred:${token.length}:${nonceHex(nonce)}`)
};

function certificateFingerprint(): Promise<string> {
  return Promise.resolve(CertificateSecurity.toHex(sha256ForTest(CERTIFICATE_DER)));
}

function challengeMessage(sequence: number, nonce: string): ProtocolMessage {
  const payload: ChallengePayload = { nonce };
  const message: ProtocolMessage = {
    v: ProtocolCodec.CURRENT_VERSION,
    type: MessageType.PAIR_CHALLENGE,
    session: PAIRING_SESSION,
    seq: sequence,
    payload
  };
  return message;
}

function pairResultMessage(sequence: number, accepted: boolean, reason: string): ProtocolMessage {
  const payload: PairResultPayload = { accepted };
  if (!accepted) {
    payload.reason = reason;
  }
  const message: ProtocolMessage = {
    v: ProtocolCodec.CURRENT_VERSION,
    type: MessageType.PAIR_RESULT,
    session: PAIRING_SESSION,
    seq: sequence,
    payload
  };
  return message;
}

function acceptedPairResult(sequence: number, fingerprint: string): ProtocolMessage {
  const payload: PairResultPayload = {
    accepted: true,
    caCertificate: '-----BEGIN CERTIFICATE-----\nZml4ZWQ=\n-----END CERTIFICATE-----\n',
    fingerprint,
    credential: ISSUED_CREDENTIAL
  };
  const message: ProtocolMessage = {
    v: ProtocolCodec.CURRENT_VERSION,
    type: MessageType.PAIR_RESULT,
    session: PAIRING_SESSION,
    seq: sequence,
    payload
  };
  return message;
}

function proofOf(frame: SentFrame): string {
  return (frame.payload as ProofPayload).proof;
}

function freshInputs(pin: string): PairingInputs {
  return {
    deviceName: 'harmony',
    protocolVersion: ProtocolCodec.CURRENT_VERSION,
    certificateDer: CERTIFICATE_DER,
    pin,
    caCertificate: '',
    expectedFingerprint: '',
    credentialToken: ''
  };
}

function resumeInputs(pin: string): PairingInputs {
  return {
    deviceName: 'harmony',
    protocolVersion: ProtocolCodec.CURRENT_VERSION,
    certificateDer: CERTIFICATE_DER,
    pin,
    caCertificate: 'pinned-ca-pem',
    expectedFingerprint: 'a'.repeat(64),
    credentialToken: 'c2F2ZWQtY3JlZGVudGlhbC0zMmJ5dGVzLXBsYWNlaG9sZGVy'
  };
}

/** 记录出站帧、按队列投递入站帧的假传输。 */
class Harness {
  readonly sent: SentFrame[] = [];
  readonly statuses: string[] = [];
  credentialRejectedCount: number = 0;

  private readonly inbound: ProtocolMessage[];

  constructor(inbound: ProtocolMessage[]) {
    this.inbound = inbound;
  }

  get transport(): PairingTransport {
    return {
      send: (type: string, sequence: number, payload: object): Promise<void> => {
        this.sent.push({ type, sequence, payload });
        return Promise.resolve();
      },
      next: (): Promise<ProtocolMessage> => {
        const next = this.inbound.shift();
        return next === undefined
          ? Promise.reject(new Error('测试脚本没有更多入站帧。'))
          : Promise.resolve(next);
      }
    };
  }

  run(inputs: PairingInputs): Promise<PairingOutcome> {
    const transport = this.transport;
    const sink: PairingSink = {
      status: (detail: string): void => {
        this.statuses.push(detail);
      },
      onCredentialRejected: (): void => {
        this.credentialRejectedCount++;
      }
    };
    return PairingHandshake.run(transport, crypto, inputs, sink);
  }
}

async function expectFailure(action: () => Promise<PairingOutcome>): Promise<Error> {
  try {
    await action();
  } catch (error) {
    return error as Error;
  }
  throw new Error('期望抛出异常，但握手成功了。');
}

export default function pairingHandshakeTest() {
  describe('pairingHandshake', () => {
    it('pinPairingSendsReadyThenProof', 0, async () => {
      const fingerprint = await certificateFingerprint();
      const harness = new Harness([challengeMessage(1, 'NONCE-A'), acceptedPairResult(2, fingerprint)]);

      const outcome = await harness.run(freshInputs('123456'));

      expect(harness.sent.length).assertEqual(2);
      expect(harness.sent[0].type).assertEqual(MessageType.PAIR_READY);
      expect(harness.sent[0].sequence).assertEqual(1);
      expect(harness.sent[1].type).assertEqual(MessageType.PIN_PROOF);
      expect(harness.sent[1].sequence).assertEqual(2);
      expect(proofOf(harness.sent[1])).assertEqual(`pin:123456:12:${nonceHex(nonceBytes('NONCE-A'))}`);

      expect(outcome.usedSavedCredential).assertFalse();
      expect(outcome.credentialToken).assertEqual(ISSUED_CREDENTIAL);
      expect(outcome.fingerprint).assertEqual(fingerprint);
      expect(harness.credentialRejectedCount).assertEqual(0);
      expect(harness.statuses.join('|')).assertContain('PIN 证明已发送');
    });

    it('savedCredentialUsesResumeProof', 0, async () => {
      const fingerprint = await certificateFingerprint();
      const harness = new Harness([challengeMessage(1, 'NONCE-B'), acceptedPairResult(2, fingerprint)]);

      const outcome = await harness.run(resumeInputs(''));

      expect(harness.sent.length).assertEqual(2);
      expect(harness.sent[1].type).assertEqual(MessageType.PAIR_RESUME);
      expect(proofOf(harness.sent[1])).assertContain('cred:');
      expect(outcome.usedSavedCredential).assertTrue();
      expect(harness.statuses.join('|')).assertContain('正在使用已保存的凭据重连');
    });

    it('rejectedCredentialFallsBackToPinInSameConnection', 0, async () => {
      const fingerprint = await certificateFingerprint();
      const harness = new Harness([
        challengeMessage(1, 'NONCE-C'),
        challengeMessage(2, 'NONCE-D'),
        acceptedPairResult(3, fingerprint)
      ]);

      const outcome = await harness.run(resumeInputs('654321'));

      expect(harness.sent.length).assertEqual(3);
      expect(harness.sent[1].type).assertEqual(MessageType.PAIR_RESUME);
      expect(harness.sent[2].type).assertEqual(MessageType.PIN_PROOF);
      expect(harness.sent[2].sequence).assertEqual(3);
      // 回落必须使用第二次挑战的 nonce，而不是第一次的。
      expect(proofOf(harness.sent[2])).assertEqual(`pin:654321:12:${nonceHex(nonceBytes('NONCE-D'))}`);
      expect(harness.credentialRejectedCount).assertEqual(1);
      expect(outcome.usedSavedCredential).assertFalse();
      expect(harness.statuses.join('|')).assertContain('已回落到 PIN 配对');
    });

    it('rejectedCredentialWithoutPinSurfacesCredentialRejected', 0, async () => {
      const harness = new Harness([challengeMessage(1, 'NONCE-E'), challengeMessage(2, 'NONCE-F')]);

      const error = await expectFailure(() => harness.run(resumeInputs('')));

      expect(error instanceof PairingRejectedError).assertTrue();
      expect((error as PairingRejectedError).reason).assertEqual('credential_rejected');
      expect(harness.credentialRejectedCount).assertEqual(1);
      // 没有 PIN 时不应再发出第三个帧。
      expect(harness.sent.length).assertEqual(2);
    });

    it('rejectedPinPropagatesReason', 0, async () => {
      const harness = new Harness([challengeMessage(1, 'NONCE-G'), pairResultMessage(2, false, 'pin_rejected')]);

      const error = await expectFailure(() => harness.run(freshInputs('000000')));

      expect(error instanceof PairingRejectedError).assertTrue();
      expect((error as PairingRejectedError).reason).assertEqual('pin_rejected');
    });

    it('fingerprintMismatchIsRejected', 0, async () => {
      const harness = new Harness([
        challengeMessage(1, 'NONCE-H'),
        acceptedPairResult(2, 'f'.repeat(64))
      ]);

      const error = await expectFailure(() => harness.run(freshInputs('123456')));

      expect(error.message).assertContain('指纹');
    });

    it('pairResultWithoutCredentialIsRejected', 0, async () => {
      const fingerprint = await certificateFingerprint();
      const payload: PairResultPayload = { accepted: true, fingerprint };
      const incomplete: ProtocolMessage = {
        v: ProtocolCodec.CURRENT_VERSION,
        type: MessageType.PAIR_RESULT,
        session: PAIRING_SESSION,
        seq: 2,
        payload
      };
      const harness = new Harness([challengeMessage(1, 'NONCE-I'), incomplete]);

      const error = await expectFailure(() => harness.run(freshInputs('123456')));

      expect(error.message).assertContain('缺少固定证书或重连凭据');
    });

    it('challengeOnWrongSequenceIsRejected', 0, async () => {
      const harness = new Harness([challengeMessage(2, 'NONCE-J')]);

      const error = await expectFailure(() => harness.run(freshInputs('123456')));

      expect(error.message).assertContain('配对挑战格式无效');
      expect(harness.sent.length).assertEqual(1);
    });

    it('pairResultOnWrongSequenceIsRejected', 0, async () => {
      const fingerprint = await certificateFingerprint();
      const harness = new Harness([challengeMessage(1, 'NONCE-K'), acceptedPairResult(3, fingerprint)]);

      const error = await expectFailure(() => harness.run(freshInputs('123456')));

      expect(error.message).assertContain('配对结果格式无效');
    });
  });
}
