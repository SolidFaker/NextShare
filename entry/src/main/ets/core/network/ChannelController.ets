import { ErrorEvent, MessageEvents, worker } from '@kit.ArkTS';
import { PairingConfig } from '../security/PairingConfig';
import { ChannelCallbacks, ChannelEvent, FileToSend, WorkerCommand } from './ChannelMessages';

export class ChannelController {
  private channelWorker: worker.ThreadWorker;
  private disposed = false;
  private readonly callbacks: ChannelCallbacks;

  constructor(callbacks: ChannelCallbacks) {
    this.callbacks = callbacks;
    this.channelWorker = new worker.ThreadWorker('entry/ets/workers/SecureChannelWorker.ets');
    this.channelWorker.onmessage = (event: MessageEvents) => {
      const message = event.data as ChannelEvent;
      switch (message.type) {
        case 'status':
          this.callbacks.onStatus(message.detail ?? '');
          break;
        case 'error':
          this.callbacks.onError(message.detail ?? '');
          break;
        case 'connected':
          this.callbacks.onConnectionChanged(true);
          break;
        case 'disconnected':
          this.callbacks.onConnectionChanged(false);
          break;
        case 'paired':
          this.callbacks.onPaired(message.caCertificate ?? '', message.fingerprint ?? '',
            message.credentialToken ?? '');
          break;
        case 'syntheticReceived':
          this.callbacks.onSyntheticReceived?.(message.probeId ?? 0);
          break;
        case 'syntheticAck':
          this.callbacks.onSyntheticAcknowledged?.(message.probeId ?? 0);
          break;
        case 'clipboard':
          this.callbacks.onClipboardText(message.text ?? '');
          break;
        case 'files':
          this.callbacks.onFiles?.(message.paths ?? []);
          break;
        case 'fileOffered':
          this.callbacks.onFileOffered?.(message.transferId ?? 0, message.fileName ?? '',
            message.fileSize ?? 0, message.fileCount ?? 0);
          break;
        case 'inputAck':
          this.callbacks.onInputAck?.(message.eventId ?? 0, message.result ?? 400);
          break;
        default:
          break;
      }
    };
    this.channelWorker.onAllErrors = (error: ErrorEvent) => {
      this.callbacks.onError(`Worker 异常：${error.message}`);
    };
    this.channelWorker.onmessageerror = () => {
      this.callbacks.onError('Worker 消息无法序列化。');
    };
  }

  connect(config: PairingConfig): void {
    this.post({
      type: 'connect',
      host: config.host,
      port: config.port,
      pin: config.pin,
      caCertificate: config.caCertificate,
      expectedFingerprint: config.fingerprint,
      credentialToken: config.credentialToken,
      baseDir: config.baseDir
    });
  }

  disconnect(): void {
    this.post({ type: 'disconnect' });
  }

  announceFiles(files: FileToSend[]): void {
    this.post({ type: 'announceFiles', files });
  }

  requestFiles(transferId: number): void {
    this.post({ type: 'requestFiles', transferId });
  }

  sendClipboard(text: string): void {
    this.post({ type: 'clipboard', text });
  }

  sendKey(keyCode: number, action: number): void {
    this.post({ type: 'key', keyCode, action });
  }

  sendMouseMove(dx: number, dy: number): void {
    this.post({ type: 'mouseMove', dx, dy });
  }

  sendMouseButton(button: number, action: number): void {
    this.post({ type: 'mouseButton', button, action });
  }

  sendMouseWheel(deltaX: number, deltaY: number): void {
    this.post({ type: 'mouseWheel', deltaX, deltaY });
  }

  sendReleaseAll(): void {
    this.post({ type: 'releaseAll' });
  }

  dispose(): void {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    this.post({ type: 'stop' });
    setTimeout(() => {
      this.channelWorker.terminate();
    }, 50);
  }

  private post(command: WorkerCommand): void {
    if (!this.disposed) {
      this.channelWorker.postMessage(command);
    }
  }
}
