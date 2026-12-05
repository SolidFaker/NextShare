import { socket } from '@kit.NetworkKit';
import { buffer } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { DiscoveryProtocol } from './DiscoveryProtocol';

export interface DiscoveredDevice {
  host: string;
  port: number;
  deviceName: string;
  fingerprint: string;
  lastSeen: number;
}

export class DiscoveryClient {
  private udp?: socket.UDPSocket;
  private queryTimer: number = -1;
  private requestCounter = 0;
  private directHost = '';
  private onDevice?: (device: DiscoveredDevice) => void;
  private onError?: (message: string) => void;

  async start(onDevice: (device: DiscoveredDevice) => void, onError: (message: string) => void,
    directHost: string = ''): Promise<void> {
    await this.stop();
    this.onDevice = onDevice;
    this.onError = onError;
    this.directHost = directHost;
    const udp = socket.constructUDPSocketInstance();
    this.udp = udp;
    udp.on('message', (info: socket.SocketMessageInfo) => {
      if (info.message.byteLength > 4096) {
        return;
      }
      const announcement = DiscoveryProtocol.decodeAdvertisement(buffer.from(info.message).toString('utf-8'));
      if (announcement) {
        this.onDevice?.({
          host: info.remoteInfo.address,
          port: announcement.port,
          deviceName: announcement.deviceName,
          fingerprint: announcement.fingerprint,
          lastSeen: Date.now()
        });
      }
    });
    udp.on('error', (error: Error) => {
      this.onError?.(`局域网发现失败：${error.message}`);
    });
    await udp.bind({ address: '0.0.0.0', port: 0, family: 1 });
    await udp.setExtraOptions({ broadcast: true });
    this.queryTimer = setInterval(() => {
      this.sendQueries().catch((error: BusinessError) => {
        this.onError?.(`局域网发现失败：${error.message}`);
      });
    }, 3000);
    await this.sendQueries();
  }

  async stop(): Promise<void> {
    if (this.queryTimer >= 0) {
      clearInterval(this.queryTimer);
      this.queryTimer = -1;
    }
    const udp = this.udp;
    this.udp = undefined;
    if (udp) {
      udp.off('message');
      udp.off('error');
      try {
        await udp.close();
      } catch (error) {
      }
    }
  }

  private async sendQueries(): Promise<void> {
    const udp = this.udp;
    if (!udp) {
      return;
    }
    this.requestCounter++;
    const query = DiscoveryProtocol.createQuery(`harmony-${Date.now()}-${this.requestCounter}`);
    await udp.send({
      data: query,
      address: { address: '255.255.255.255', port: DiscoveryProtocol.PORT, family: 1 }
    });
    if (this.directHost.length > 0) {
      await udp.send({
        data: query,
        address: { address: this.directHost, port: DiscoveryProtocol.PORT, family: 1 }
      });
    }
  }
}
