import { BusinessError } from '@kit.BasicServicesKit';
import { socket } from '@kit.NetworkKit';
import { util } from '@kit.ArkTS';
import { FrameDecoder, ProtocolCodec, ProtocolMessage } from '../../../main/ets/core/protocol/Protocol';

/**
 * 真机 TLS 端到端测试用的自签名服务端证书与私钥。
 * 仅用于 127.0.0.1 回环测试，不具备任何信任价值，也不要用于真实配对。
 */
export const TEST_CERT_PEM: string = `-----BEGIN CERTIFICATE-----
MIIC0DCCAbigAwIBAgIIPPT4dlD3newwDQYJKoZIhvcNAQELBQAwGDEWMBQGA1UE
AxMNTmV4dFNoYXJlVGVzdDAeFw0yNjExMjcwNzI5MzFaFw0zMTExMjgwNzI5MzFa
MBgxFjAUBgNVBAMTDU5leHRTaGFyZVRlc3QwggEiMA0GCSqGSIb3DQEBAQUAA4IB
DwAwggEKAoIBAQC9+A5D3w7Ic18Y39kTbQq/hYl2EGnaaKP9vcG7Y9qPUfjVe7iU
3aidAicsI3ycy3Fr3brgJvHWEVgdDMgv7HL7a+KMYu+7EFyvNfwsXpDww30W5ENk
UfptK/ksKuH9yoZvvPCEMLTJvtVlJhNUtF6bWru6d8Q1n0lSvxFnV1w6ofkxu0Op
70cdH07TNpDfEDiyvr0ia/hFnvSUkH8hYL7KW8WAI53oPodV8lu+XQrcjicpuVJp
4nU/FK7VfHy24E7LqKmstua2oU+3zPJSM9jiJnECKioPO4PbjTQOXucFQ4EFkc/P
N+grRrNEZX5ro2rp/0LloBm7pkEGd2zsnLTlAgMBAAGjHjAcMBoGA1UdEQQTMBGC
CWxvY2FsaG9zdIcEfwAAATANBgkqhkiG9w0BAQsFAAOCAQEAfj36cZ1CMGTPJoEA
IX0ygbVU2ThzSMAD4PuTi3mygoP4NCXE6LFgCdwLZyYdRiAHI7lf2A07MkWa+r6h
iqp34r0/KdZesipvnUBQqyGVc4JabCggTqRwm6bZeAM/mLGyd2XwSFb1KjoqNQd5
jc9kkDBu9/tVHynCxIGq27BkBY/22DEI0x/yaczFYVqz9LiLM8tdaGufoXFEgeF6
6aGh18Tlb6UfX5VpsPawnTmYLlgBOmSC9DdXkuz0VGaTTnippCQIUoIigysjanxC
1f08vBJiPQF3YppeSg8HP4mzsmIzJkl1u114B35N1LX9Zzmbnt4L9l6vUdMPBtiB
XTMXCA==
-----END CERTIFICATE-----`;

export const TEST_KEY_PEM: string = `-----BEGIN PRIVATE KEY-----
MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQC9+A5D3w7Ic18Y
39kTbQq/hYl2EGnaaKP9vcG7Y9qPUfjVe7iU3aidAicsI3ycy3Fr3brgJvHWEVgd
DMgv7HL7a+KMYu+7EFyvNfwsXpDww30W5ENkUfptK/ksKuH9yoZvvPCEMLTJvtVl
JhNUtF6bWru6d8Q1n0lSvxFnV1w6ofkxu0Op70cdH07TNpDfEDiyvr0ia/hFnvSU
kH8hYL7KW8WAI53oPodV8lu+XQrcjicpuVJp4nU/FK7VfHy24E7LqKmstua2oU+3
zPJSM9jiJnECKioPO4PbjTQOXucFQ4EFkc/PN+grRrNEZX5ro2rp/0LloBm7pkEG
d2zsnLTlAgMBAAECggEATu4oDy841zSIiK9JZHbkBluXl8SOFr9vk9gqDJAamX33
o8v6D3BhxIrGd+Juvj8Raz3/jW7hAI7IS5mp+6+Evs4+nRHmhZTwzaPimRTZqA+x
g7doAODG6mFg8GcI6wgg/4BDdsk99K0jwRkm4wTmYio64ektTxJVxtm4g3WazokS
cn5UWQuNVWCOnRSTEIFjG9Uy7IlC4Yy6AtsMt+/4WYZRf3A3Q2eHr7NBDFdXa/Ka
ojkCtrIKGwOXLOhiwWH+PfrCLcEpH7iYsMp3sPI9ryX3ui2+WinzlO3m/cEGMiCt
Oz8jGLU6KkrlZUzuLibQay3/EhlJGIJBQmF35k26qQKBgQDr7N7NV3dH9vEzvYCj
3CsnBYz5JtzA21NTiWOp5jW1j+GL0DAR3Vs4CmwlNNK3E8Aqwfy4TXTwQiwFApcu
KA6gTPzBsenEAr0C+K9ANGAeClp122L/NUyQsNpFd5tBP3NXcdkZGPPSTkp1hKPs
lejXzo+5JS3J2vfIF3RTcuAFNwKBgQDOIiAIEYZbw1Do7CBiyCaQE4Qry5xPBh4r
Bb/80g3VJkIW4ri5rjOWYHY0b2aarXcS8SafRAnILd/JY5Zba9Ht+SmLgLPDKE1w
7crdbMMG7L8S+SYKkVoNjsDiaG8cVRA6w3VXEEpp6o0LX+CsozJEkWaHechEZB6A
aULRzSskwwKBgQCtZ/sTXtiTkpQS/ZSR2//zvIazkrbrIcoLOo6AkG6lts2G4EyU
tOiZNj/q0PqYCfJS+yZvqK7s8RY90HuiN1sYw717+PLjWUfn6TWWsWh8bAu1WL1Y
66oNJ5AnQxRgTuzONyXk5ow/5b+gxQ9fk4gDJxZIdWVEWqeI8IRV2beC3QKBgB4U
5M/Inu7tRfV34BIKW3ZTIsqxYBI4NlbY8/eVP+eHOcXVOFgAkA617Qoh57tS7Tma
b6R2bWcFKs9c9ShKR8yOu/1bvuAQFZ0RVrWRlbSBADFooqCQLbAk0Qk5bF2aHFA3
Dfyyp+llDUhHqaYH+uH+xhOnNg6k/b6HnfS4GD+5AoGALvNXgshlMtRIEc0lXcaH
z2l6gyxnhsxZ/ozWlrDoKtsFZOS+rSM50PDb741gO3CeqQPIXlE0tsxyL218wiPu
mBmM2EKKu9zni/yG8jQyk9CXlGRnqGSK3wdiKiUdS4v7mKX2GTo62zBlN9JxK84+
fwZ+jrsrdVOUawYvWvgxbb4=
-----END PRIVATE KEY-----`;

/** 把 PEM 证书解成 DER，用于 PIN 证明与指纹计算。 */
export function certificateDerOf(pem: string): Uint8Array {
  const base64 = pem
    .replace(/-----BEGIN CERTIFICATE-----/g, '')
    .replace(/-----END CERTIFICATE-----/g, '')
    .replace(/\s/g, '');
  return new util.Base64Helper().decodeSync(base64, util.Type.BASIC);
}

/** 把收到的字节流按帧拆开，串成可 await 的消息队列。 */
export class FrameInbox {
  private readonly decoder = new FrameDecoder();
  private readonly queued: ProtocolMessage[] = [];
  private resolve?: (message: ProtocolMessage) => void;
  private reject?: (error: Error) => void;

  push(data: ArrayBuffer): void {
    for (const message of this.decoder.push(data)) {
      const waiter = this.resolve;
      if (waiter) {
        this.resolve = undefined;
        this.reject = undefined;
        waiter(message);
      } else {
        this.queued.push(message);
      }
    }
  }

  next(): Promise<ProtocolMessage> {
    const ready = this.queued.shift();
    if (ready) {
      return Promise.resolve(ready);
    }
    return new Promise<ProtocolMessage>((resolve: (message: ProtocolMessage) => void,
      reject: (error: Error) => void) => {
      this.resolve = resolve;
      this.reject = reject;
    });
  }

  drain(): ProtocolMessage[] {
    const pending: ProtocolMessage[] = [];
    while (this.queued.length > 0) {
      const message = this.queued.shift();
      if (message) {
        pending.push(message);
      }
    }
    return pending;
  }

  fail(error: Error): void {
    const reject = this.reject;
    this.resolve = undefined;
    this.reject = undefined;
    if (reject) {
      reject(error);
    }
  }
}

/**
 * 在设备本机起一个真实的 TLS 服务端，扮演 Windows 端的线协议对端。
 * 只负责收发帧，具体的服务端状态机由测试脚本驱动，便于断言每一步。
 */
export class FakeWindowsServer {
  private server?: socket.TLSSocketServer;
  private connection?: socket.TLSSocketConnection;
  private readonly inbox = new FrameInbox();
  private readonly connected: Promise<void>;
  private markConnected?: () => void;
  private sendSequence = 0;

  constructor() {
    this.connected = new Promise<void>((resolve: () => void) => {
      this.markConnected = resolve;
    });
  }

  /** 监听 127.0.0.1 的指定端口。 */
  async listen(port: number): Promise<void> {
    const secureOptions: socket.TLSSecureOptions = {
      key: TEST_KEY_PEM,
      cert: [TEST_CERT_PEM],
      protocols: [socket.Protocol.TLSv12, socket.Protocol.TLSv13],
      useRemoteCipherPrefer: true
    };
    const address: socket.NetAddress = { address: '127.0.0.1', port: port };
    const options: socket.TLSConnectOptions = {
      address: address,
      secureOptions: secureOptions
    };

    const server = socket.constructTLSSocketServerInstance();
    await server.listen(options);
    server.on('connect', (connection: socket.TLSSocketConnection) => {
      this.attach(connection);
    });
    this.server = server;
  }

  private attach(connection: socket.TLSSocketConnection): void {
    this.connection = connection;
    connection.on('message', (info: socket.SocketMessageInfo) => {
      this.inbox.push(info.message);
    });
    connection.on('close', () => {
      this.inbox.fail(new Error('TLS 连接已关闭。'));
    });
    connection.on('error', (error: BusinessError) => {
      this.inbox.fail(new Error(`TLS 服务端错误：${error.message}`));
    });
    const mark = this.markConnected;
    if (mark) {
      this.markConnected = undefined;
      mark();
    }
  }

  /** 等待客户端接入。 */
  waitForClient(): Promise<void> {
    return this.connected;
  }

  next(): Promise<ProtocolMessage> {
    return this.inbox.next();
  }

  drain(): ProtocolMessage[] {
    return this.inbox.drain();
  }

  /** 以服务端自己的会话序号发送一帧。 */
  async send(type: string, session: string, sequence: number, payload: object): Promise<void> {
    this.sendSequence = sequence;
    await this.sendRaw(ProtocolCodec.encode(type, session, sequence, payload));
  }

  async sendRaw(frame: ArrayBuffer): Promise<void> {
    const connection = this.connection;
    if (!connection) {
      throw new Error('客户端尚未连接。');
    }
    await connection.send(frame);
  }

  get lastSentSequence(): number {
    return this.sendSequence;
  }

  async close(): Promise<void> {
    const connection = this.connection;
    this.connection = undefined;
    if (connection) {
      try {
        await connection.close();
      } catch (error) {
        // 已关闭时忽略。
      }
    }
    const server = this.server;
    this.server = undefined;
    if (server) {
      try {
        await server.close();
      } catch (error) {
        // 已关闭时忽略。
      }
    }
  }
}
