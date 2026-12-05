import { describe, expect, it } from '@ohos/hypium';
import { CertificateSecurity, PairingConfigValidator, ProofProviders } from '../main/ets/core/security/PairingConfig';
import { pbkdf2ForTest } from './Pbkdf2Test';
import { sha256ForTest } from './Sha256Test';

/**
 * 本地单测跑在没有原生 cryptoFramework 的宿主环境里，因此用纯 TS 实现替代。
 * 为保证单测速度，实际只用较低的迭代次数；生产参数由 testProviders 内部
 * 对入参的断言锁定，跨端向量也按同一迭代数复算。
 */
const TEST_KDF_ITERATIONS = 1000;

const testProviders: ProofProviders = {
  hash: async (data: Uint8Array): Promise<Uint8Array> => sha256ForTest(data),
  kdf: async (password: Uint8Array, salt: Uint8Array, iterations: number,
    keySize: number): Promise<Uint8Array> => {
    expect(iterations).assertEqual(CertificateSecurity.PIN_DERIVATION_ITERATIONS);
    expect(keySize).assertEqual(CertificateSecurity.PIN_DERIVED_KEY_BYTES);
    return pbkdf2ForTest(password, salt, TEST_KDF_ITERATIONS, keySize);
  }
};

export default function pinProofTest() {
  describe('pinProofTest', () => {
    it('independentSha256MatchesStandardVector', 0, () => {
      const digest = sha256ForTest(new Uint8Array([97, 98, 99]));
      expect(CertificateSecurity.toHex(digest))
        .assertEqual('ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad');
    });

    it('pinDerivationParametersMatchWindows', 0, () => {
      // 与 windows/NextShare.Core/Security/PairingPin.cs 的常量必须一致。
      expect(CertificateSecurity.PIN_DERIVATION_CONTEXT).assertEqual('NextSharePIN-v2:');
      expect(CertificateSecurity.PIN_DERIVATION_ITERATIONS).assertEqual(100000);
      expect(CertificateSecurity.PIN_DERIVED_KEY_BYTES).assertEqual(32);
    });

    it('proofMatchesCrossPlatformVector', 0, async () => {
      const certificate = new Uint8Array([0, 1, 2, 253, 254, 255]);
      const nonce = new Uint8Array(32);
      for (let index = 0; index < nonce.length; index++) {
        nonce[index] = index;
      }

      const proof = await CertificateSecurity.computePinProof('123456', certificate, nonce, testProviders);

      // 该向量由 .NET 的 Rfc2898DeriveBytes.Pbkdf2 在 1000 次迭代下独立算出，
      // 覆盖盐构造、口令 UTF-8 编码、密钥长度与 HMAC 布局。
      expect(proof.length).assertEqual(64);
      expect(proof).assertEqual('9033dce841667eba8192901ed866c326a84b9383f0a4cf0839148f000b771d73');
    });

    it('wrongPinProducesDifferentProof', 0, async () => {
      const certificate = new Uint8Array([0, 1, 2, 253, 254, 255]);
      const nonce = new Uint8Array(32);
      const right = await CertificateSecurity.computePinProof('123456', certificate, nonce, testProviders);
      const wrong = await CertificateSecurity.computePinProof('123457', certificate, nonce, testProviders);
      expect(right === wrong).assertFalse();
    });

    it('derivedKeyIsBoundToCertificate', 0, async () => {
      const certificate = new Uint8Array([0, 1, 2, 253, 254, 255]);
      const otherCertificate = new Uint8Array([9, 8, 7]);

      const key = await CertificateSecurity.derivePinKey('123456', certificate, testProviders);
      const otherKey = await CertificateSecurity.derivePinKey('123456', otherCertificate, testProviders);

      expect(key.length).assertEqual(CertificateSecurity.PIN_DERIVED_KEY_BYTES);
      expect(CertificateSecurity.toHex(key) === CertificateSecurity.toHex(otherKey)).assertFalse();
    });

    it('pinMustContainSixDigits', 0, () => {
      const config = PairingConfigValidator.create(' 192.168.1.20 ', 47653, '123456');
      expect(config.host).assertEqual('192.168.1.20');
      expect(config.port).assertEqual(47653);
      let rejected = false;
      try {
        PairingConfigValidator.create('192.168.1.20', 47653, '12345');
      } catch (error) {
        rejected = true;
      }
      expect(rejected).assertTrue();
    });

    it('resumeKeepsOptionalPinForFallback', 0, () => {
      const fingerprint = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
      const withPin = PairingConfigValidator.resume('192.168.1.20', 47653, 'pem', fingerprint, 'token', '123456');
      expect(withPin.pin).assertEqual('123456');
      // 没输入 PIN 时不应把非法值带下去，否则会误导回落逻辑。
      const withoutPin = PairingConfigValidator.resume('192.168.1.20', 47653, 'pem', fingerprint, 'token', '12');
      expect(withoutPin.pin).assertEqual('');
    });

    it('resumeUsesPinnedFingerprintInsteadOfAddress', 0, () => {
      const fingerprint = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
      const otherFingerprint = '202f4b2eeb60742c24a106ac6d8fcd93e037b83b1c2660560ab892908760d9a0';
      expect(PairingConfigValidator.canResumeWithPinnedDevice('', fingerprint)).assertTrue();
      expect(PairingConfigValidator.canResumeWithPinnedDevice(fingerprint, fingerprint)).assertTrue();
      expect(PairingConfigValidator.canResumeWithPinnedDevice(otherFingerprint, fingerprint)).assertFalse();
      expect(PairingConfigValidator.canResumeWithPinnedDevice(fingerprint, 'invalid')).assertFalse();
    });
  });
}