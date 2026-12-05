import { asset } from '@kit.AssetStoreKit';
import { buffer } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';

export interface SavedPairing {
  host: string;
  port: number;
  caCertificate: string;
  fingerprint: string;
  credentialToken: string;
}

interface PublicPairingMetadata {
  host: string;
  port: number;
  caCertificate: string;
  fingerprint: string;
}

export class PairingCredentialStore {
  private static readonly DEFAULT_ALIAS: string = 'nextshare.windows.default.v1';
  private readonly alias: string;

  constructor(alias: string = PairingCredentialStore.DEFAULT_ALIAS) {
    this.alias = alias;
  }

  async save(pairing: SavedPairing): Promise<void> {
    const metadata: PublicPairingMetadata = {
      host: pairing.host,
      port: pairing.port,
      caCertificate: pairing.caCertificate,
      fingerprint: pairing.fingerprint
    };
    const secret = PairingCredentialStore.encode(pairing.credentialToken);
    const publicMetadata = PairingCredentialStore.encode(JSON.stringify(metadata));
    if (secret.length === 0 || secret.length > 1024 || publicMetadata.length > 2048) {
      throw new Error('配对信息超过系统资产存储限制。');
    }

    const attributes: asset.AssetMap = new Map();
    attributes.set(asset.Tag.SECRET, secret);
    attributes.set(asset.Tag.DATA_LABEL_NORMAL_1, publicMetadata);
    try {
      await asset.update(this.query(), attributes);
    } catch (error) {
      const failure = error as BusinessError;
      if (failure.code !== 24000002) {
        throw new Error(`${failure.code}: ${failure.message}`);
      }
      attributes.set(asset.Tag.ALIAS, PairingCredentialStore.encode(this.alias));
      attributes.set(asset.Tag.ACCESSIBILITY, asset.Accessibility.DEVICE_FIRST_UNLOCKED);
      await asset.add(attributes);
    }
  }

  load(): SavedPairing | undefined {
    const query = this.query();
    query.set(asset.Tag.RETURN_TYPE, asset.ReturnType.ALL);
    try {
      const result = asset.querySync(query);
      if (result.length === 0) {
        return undefined;
      }
      const credentialToken = this.decode(result[0].get(asset.Tag.SECRET) as Uint8Array);
      const metadataText = this.decode(result[0].get(asset.Tag.DATA_LABEL_NORMAL_1) as Uint8Array);
      const metadata = JSON.parse(metadataText) as PublicPairingMetadata;
      if (metadata.host.length === 0 || !Number.isInteger(metadata.port) ||
        metadata.port < 1 || metadata.port > 65535 || metadata.caCertificate.length === 0 ||
        !/^[0-9a-f]{64}$/.test(metadata.fingerprint) || credentialToken.length === 0) {
        return undefined;
      }
      return {
        host: metadata.host,
        port: metadata.port,
        caCertificate: metadata.caCertificate,
        fingerprint: metadata.fingerprint,
        credentialToken
      };
    } catch (error) {
      const failure = error as BusinessError;
      if (failure.code === 24000002) {
        return undefined;
      }
      throw new Error(`${failure.code}: ${failure.message}`);
    }
  }

  async remove(): Promise<void> {
    try {
      await asset.remove(this.query());
    } catch (error) {
      const failure = error as BusinessError;
      if (failure.code !== 24000002) {
        throw new Error(`${failure.code}: ${failure.message}`);
      }
    }
  }

  private query(): asset.AssetMap {
    const query: asset.AssetMap = new Map();
    query.set(asset.Tag.ALIAS, PairingCredentialStore.encode(this.alias));
    return query;
  }

  private decode(value: Uint8Array): string {
    return buffer.from(value).toString('utf-8');
  }

  private static encode(value: string): Uint8Array {
    return new Uint8Array(buffer.from(value, 'utf-8').buffer);
  }
}