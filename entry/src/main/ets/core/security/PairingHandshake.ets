import { MessageType, ProtocolMessage } from '../protocol/Protocol';

/** 配对握手使用固定会话标识，与正式会话的随机 session id 区分开。 */
export const PAIRING_SESSION: string = 'pairing';

/** 服务端拒绝了配对；reason 直接来自 pairResult.reason。 */
export class PairingRejectedError extends Error {
  readonly reason: string;

  constructor(reason: string) {
    super(`PIN 配对被拒绝：${reason}`);
    this.reason = reason;
    this.name = 'PairingRejectedError';
  }
}

/** 握手期间的帧收发通道：生产环境绑定 TLS，测试绑定内存队列。 */
export interface PairingTransport {
  send: (type: string, sequence: number, payload: object) => Promise<void>;
  next: () => Promise<ProtocolMessage>;
}

/** 握手用到的密码学原语，全部注入以便在宿主环境复算。 */
export interface PairingCrypto {
  decodeBase64: (text: string) => Uint8Array;
  sha256Hex: (data: Uint8Array) => Promise<string>;
  pinProof: (pin: string, certificateDer: Uint8Array, nonce: Uint8Array) => Promise<string>;
  credentialProof: (credentialToken: string, nonce: Uint8Array) => Promise<string>;
}

export interface PairingInputs {
  deviceName: string;
  protocolVersion: number;
  /** 服务端叶子证书 DER，PIN 证明与指纹校验都绑定它。 */
  certificateDer: Uint8Array;
  pin: string;
  caCertificate: string;
  expectedFingerprint: string;
  credentialToken: string;
}

export interface PairingSink {
  status: (detail: string) => void;
  /** 已保存的重连凭据被服务端拒绝，调用方应立即丢弃本地凭据。 */
  onCredentialRejected: () => void;
}

export interface PairingOutcome {
  /** true 表示本次是凭据重连（含回落后失败的场景为 false）。 */
  usedSavedCredential: boolean;
  caCertificate: string;
  fingerprint: string;
  credentialToken: string;
}

interface PairReadyPayload {
  device: string;
  protocol: number;
}

interface PairChallengePayload {
  nonce: string;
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

/**
 * 完整的配对握手：pairReady → pairChallenge → (pinProof | pairResume) → pairResult。
 *
 * 凭据被拒时不做"失败即终局"：服务端会在同一连接内再挑战一次，客户端若有 PIN
 * 就立即回落，避免用户被卡在"必须手工清理凭据才能重新配对"的死胡同。
 */
export class PairingHandshake {
  static async run(transport: PairingTransport, crypto: PairingCrypto, inputs: PairingInputs,
    sink: PairingSink): Promise<PairingOutcome> {
    const ready: PairReadyPayload = { device: inputs.deviceName, protocol: inputs.protocolVersion };
    await transport.send(MessageType.PAIR_READY, 1, ready);

    const challenge = await transport.next();
    if (challenge.type !== MessageType.PAIR_CHALLENGE || challenge.session !== PAIRING_SESSION ||
      challenge.seq !== 1) {
      throw new Error('服务端配对挑战格式无效。');
    }
    let nonce = PairingHandshake.nonceOf(challenge, crypto);

    const useSavedCredential = inputs.caCertificate.length > 0 && inputs.expectedFingerprint.length > 0 &&
      inputs.credentialToken.length > 0;
    const proof = useSavedCredential
      ? await crypto.credentialProof(inputs.credentialToken, nonce)
      : await crypto.pinProof(inputs.pin, inputs.certificateDer, nonce);
    const proofPayload: PinProofPayload = { proof };
    const proofType = useSavedCredential ? MessageType.PAIR_RESUME : MessageType.PIN_PROOF;
    await transport.send(proofType, 2, proofPayload);
    sink.status(useSavedCredential ? '正在使用已保存的凭据重连。' : 'PIN 证明已发送，等待配对结果。');

    let result = await transport.next();
    let expectedSequence = 2;
    let resumedWithCredential = useSavedCredential;
    if (useSavedCredential && result.type === MessageType.PAIR_CHALLENGE &&
      result.session === PAIRING_SESSION && result.seq === 2) {
      // 服务端拒绝了重连凭据并就地再挑战：先让调用方丢弃失效凭据，再尝试回落。
      sink.onCredentialRejected();
      resumedWithCredential = false;
      sink.status('重连凭据已失效，已回落到 PIN 配对。');
      if (!/^\d{6}$/.test(inputs.pin)) {
        throw new PairingRejectedError('credential_rejected');
      }

      nonce = PairingHandshake.nonceOf(result, crypto);
      const fallbackProof = await crypto.pinProof(inputs.pin, inputs.certificateDer, nonce);
      const fallbackPayload: PinProofPayload = { proof: fallbackProof };
      await transport.send(MessageType.PIN_PROOF, 3, fallbackPayload);
      sink.status('PIN 证明已发送，等待配对结果。');
      result = await transport.next();
      expectedSequence = 3;
    }

    if (result.type !== MessageType.PAIR_RESULT || result.session !== PAIRING_SESSION ||
      result.seq !== expectedSequence) {
      throw new Error('服务端配对结果格式无效。');
    }

    const resultPayload = result.payload as PairResultPayload;
    if (!resultPayload.accepted) {
      throw new PairingRejectedError(resultPayload.reason ?? 'pin_rejected');
    }
    if (!resultPayload.caCertificate || !resultPayload.fingerprint || !resultPayload.credential) {
      throw new Error('配对结果缺少固定证书或重连凭据。');
    }

    // 服务端回报的指纹必须与实际握手的证书一致，否则说明结果被替换过。
    const actualFingerprint = await crypto.sha256Hex(inputs.certificateDer);
    if (resultPayload.fingerprint !== actualFingerprint) {
      throw new Error('配对结果中的证书指纹与实际证书不一致。');
    }

    // 最终的成功提示由调用方在 postPaired 之后发出，这里的 status 只覆盖中间过程。
    return {
      usedSavedCredential: resumedWithCredential,
      caCertificate: resultPayload.caCertificate,
      fingerprint: resultPayload.fingerprint,
      credentialToken: resultPayload.credential
    };
  }

  private static nonceOf(message: ProtocolMessage, crypto: PairingCrypto): Uint8Array {
    const payload = message.payload as PairChallengePayload;
    return crypto.decodeBase64(payload.nonce);
  }
}
