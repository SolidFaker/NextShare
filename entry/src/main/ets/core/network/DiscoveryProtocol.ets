export interface DiscoveryAnnouncement {
  deviceName: string;
  port: number;
  fingerprint: string;
}

export interface DiscoveryQuery {
  requestId: string;
}

export class DiscoveryProtocol {
  static readonly SERVICE: string = 'nextshare-discovery';
  static readonly VERSION: number = 1;
  static readonly PORT: number = 47654;

  static createQuery(requestId: string): string {
    return JSON.stringify({
      service: DiscoveryProtocol.SERVICE,
      version: DiscoveryProtocol.VERSION,
      kind: 'query',
      requestId
    });
  }

  static decodeAdvertisement(text: string): DiscoveryAnnouncement | undefined {
    try {
      const message = JSON.parse(text) as object;
      const service = Reflect.get(message, 'service') as string;
      const version = Reflect.get(message, 'version') as number;
      const kind = Reflect.get(message, 'kind') as string;
      const deviceName = Reflect.get(message, 'deviceName') as string;
      const port = Reflect.get(message, 'port') as number;
      const fingerprint = Reflect.get(message, 'fingerprint') as string;
      if (service !== DiscoveryProtocol.SERVICE || version !== DiscoveryProtocol.VERSION ||
        kind !== 'advertisement' || typeof deviceName !== 'string' || deviceName.length === 0 ||
        deviceName.length > 128 || !Number.isInteger(port) || port < 1 || port > 65535 ||
        typeof fingerprint !== 'string' || !/^[0-9a-fA-F]{64}$/.test(fingerprint)) {
        return undefined;
      }
      return { deviceName, port, fingerprint: fingerprint.toLowerCase() };
    } catch (error) {
      return undefined;
    }
  }
}
