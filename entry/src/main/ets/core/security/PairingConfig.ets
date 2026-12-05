import { socket } from '@kit.NetworkKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { buffer, util } from '@kit.ArkTS';

export interface PairingConfig {
  host: string;
  port: number;
  pin: string;
  caCertificate?: string;
  fingerprint?: string;
  credentialToken?: string;
  /** 本应用沙箱根目录：worker 用它落地收到的文件。 */
  baseDir?: string;
}

export interface RemoteCertificateInfo {
  pem: string;
  fingerprint: string;
  der: Uint8Array;
}

export type HashProvider = (data: Uint8Array) => Promise<Uint8Array>;

export type KdfProvider = (password: Uint8Array, salt: Uint8Array, iterations: number,
  keySize: number) => Promise<Uint8Array>;

/** 允许测试替换哈希与密钥派生实现，避免依赖设备的原生密码学能力。 */
export interface ProofProviders {
  hash?: HashProvider;
  kdf?: KdfProvider;
}

export class PairingConfigValidator {
  static create(host: string, port: number, pin: string): PairingConfig {
    const normalizedHost = host.trim();
    if (normalizedHost.length === 0) {
      throw new Error('请输入 Windows 地址。');
    }
    if (!Number.isInteger(port) || port < 1 || port > 65535) {
      throw new Error('端口必须是 1 到 65535 之间的整数。');
    }
    if (!/^\d{6}$/.test(pin)) {
      throw new Error('PIN 必须是 6 位数字。');
    }
    return { host: normalizedHost, port, pin };
  }

  static canResumeWithPinnedDevice(selectedFingerprint: string, savedFingerprint: string): boolean {
    return /^[0-9a-f]{64}$/.test(savedFingerprint) &&
      (selectedFingerprint.length === 0 || selectedFingerprint === savedFingerprint);
  }

  /**
   * 构造"用已保存凭据重连"的配置。
   * <paramref name="pin"/> 保留用户本次输入（若有）：凭据一旦失效，服务端会就地
   * 再发一次挑战，客户端需要有 PIN 才能在同一连接内回落，否则只能请用户重输。
   */
  static resume(host: string, port: number, caCertificate: string, fingerprint: string,
    credentialToken: string, pin: string): PairingConfig {
    if (host.trim().length === 0 || !Number.isInteger(port) || port < 1 || port > 65535 ||
      caCertificate.length === 0 || !/^[0-9a-f]{64}$/.test(fingerprint) || credentialToken.length === 0) {
      throw new Error('已保存的配对凭据无效，请重新输入 PIN 配对。');
    }
    return { host: host.trim(), port, pin: /^\d{6}$/.test(pin) ? pin : '', caCertificate, fingerprint, credentialToken };
  }
}

export class CertificateSecurity {
  /** 派生时混入的域分隔符；把 KDF 版本与旧实现隔开。 */
  static readonly PIN_DERIVATION_CONTEXT: string = 'NextSharePIN-v2:';

  /** PBKDF2 迭代次数，必须与 Windows 侧 PairingPin.DerivationIterations 一致。 */
  static readonly PIN_DERIVATION_ITERATIONS: number = 100000;

  /** 派生密钥的字节长度。 */
  static readonly PIN_DERIVED_KEY_BYTES: number = 32;

  static async inspectRemote(remote: socket.X509CertRawData): Promise<RemoteCertificateInfo> {
    const bytes = remote.data as Uint8Array;
    const decoded = buffer.from(bytes).toString('utf-8');
    if (decoded.includes('-----BEGIN CERTIFICATE-----')) {
      const der = CertificateSecurity.decodePem(decoded);
      return {
        pem: decoded,
        fingerprint: await CertificateSecurity.sha256Hex(der),
        der
      };
    }

    const base64 = new util.Base64Helper().encodeToStringSync(bytes, util.Type.BASIC);
    const pem = `-----BEGIN CERTIFICATE-----\n${base64}\n-----END CERTIFICATE-----\n`;
    return {
      pem,
      fingerprint: await CertificateSecurity.sha256Hex(bytes),
      der: bytes
    };
  }

  /**
   * 由 6 位 PIN 与设备证书派生 HMAC 密钥。
   *
   * 直接对 PIN 做单轮哈希时，6 位数字只有 10^6 的密钥空间，截获一条 proof 即可
   * 离线瞬间穷举完。这里改用 PBKDF2-HMAC-SHA256 加盐拉伸，盐绑定设备证书，
   * 使攻击者既无法预计算、也必须为每个候选 PIN 付出完整迭代代价。
   * 参数必须与 Windows 侧 PairingPin 完全一致，否则两端无法配对。
   */
  static async derivePinKey(pin: string, certificateDer: Uint8Array,
    providers?: ProofProviders): Promise<Uint8Array> {
    const hash = providers?.hash ?? CertificateSecurity.sha256;
    const kdf = providers?.kdf ?? CertificateSecurity.pbkdf2;
    const context = new Uint8Array(buffer.from(CertificateSecurity.PIN_DERIVATION_CONTEXT, 'utf-8').buffer);
    const salt = await hash(CertificateSecurity.concat(context, certificateDer));
    const password = new Uint8Array(buffer.from(pin, 'utf-8').buffer);
    return kdf(password, salt, CertificateSecurity.PIN_DERIVATION_ITERATIONS,
      CertificateSecurity.PIN_DERIVED_KEY_BYTES);
  }

  static async computePinProof(pin: string, certificateDer: Uint8Array, nonce: Uint8Array,
    providers?: ProofProviders): Promise<string> {
    if (!/^\d{6}$/.test(pin)) {
      throw new Error('PIN 必须是 6 位数字。');
    }
    const key = await CertificateSecurity.derivePinKey(pin, certificateDer, providers);
    return CertificateSecurity.hmacSha256(key, CertificateSecurity.concat(certificateDer, nonce),
      providers?.hash);
  }

  static async pbkdf2(password: Uint8Array, salt: Uint8Array, iterations: number,
    keySize: number): Promise<Uint8Array> {
    const kdf = cryptoFramework.createKdf('PBKDF2|SHA256');
    const spec: cryptoFramework.PBKDF2Spec = {
      algName: 'PBKDF2',
      password,
      salt,
      iterations,
      keySize
    };
    const secret = await kdf.generateSecret(spec);
    return secret.data;
  }

  private static concat(first: Uint8Array, second: Uint8Array): Uint8Array {
    const combined = new Uint8Array(first.length + second.length);
    combined.set(first, 0);
    combined.set(second, first.length);
    return combined;
  }

  static async computeCredentialProof(credentialToken: string, nonce: Uint8Array): Promise<string> {
    const key = new util.Base64Helper().decodeSync(credentialToken, util.Type.BASIC);
    if (key.length !== 32) {
      throw new Error('重连凭据格式无效。');
    }
    const context = new Uint8Array(buffer.from('NextShareResume:', 'utf-8').buffer);
    const challenge = new Uint8Array(context.length + nonce.length);
    challenge.set(context, 0);
    challenge.set(nonce, context.length);
    return CertificateSecurity.hmacSha256(key, challenge);
  }

  static async sha256(data: Uint8Array): Promise<Uint8Array> {
    const md = cryptoFramework.createMd('SHA256');
    md.updateSync({ data });
    const digest = md.digestSync();
    return digest.data;
  }

  static async sha256Hex(data: Uint8Array): Promise<string> {
    const digest = await CertificateSecurity.sha256(data);
    return CertificateSecurity.toHex(digest);
  }

  static toHex(data: Uint8Array): string {
    let result = '';
    for (let index = 0; index < data.length; index++) {
      result += data[index].toString(16).padStart(2, '0');
    }
    return result;
  }

  private static async hmacSha256(key: Uint8Array, data: Uint8Array,
    hashProvider?: HashProvider): Promise<string> {
    const hash = hashProvider ?? CertificateSecurity.sha256;
    const innerInput = new Uint8Array(64 + data.length);
    const outerInput = new Uint8Array(64 + 32);
    for (let index = 0; index < 64; index++) {
      const keyByte = index < key.length ? key[index] : 0;
      innerInput[index] = keyByte ^ 0x36;
      outerInput[index] = keyByte ^ 0x5C;
    }
    innerInput.set(data, 64);
    const innerHash = await hash(innerInput);
    outerInput.set(innerHash, 64);
    return CertificateSecurity.toHex(await hash(outerInput));
  }

  private static decodePem(pem: string): Uint8Array {
    let base64 = pem.replace(/-----BEGIN CERTIFICATE-----/g, '');
    base64 = base64.replace(/-----END CERTIFICATE-----/g, '');
    base64 = base64.replace(/\s/g, '');
    return new util.Base64Helper().decodeSync(base64, util.Type.BASIC);
  }
}
