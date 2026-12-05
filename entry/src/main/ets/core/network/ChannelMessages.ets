/** 待发送的文件：path 是沙箱副本，name 是对端看到的名称（可含相对路径）。 */
export interface FileToSend {
  path: string;
  name: string;
}

export interface WorkerCommand {
  type: string;
  host?: string;
  port?: number;
  pin?: string;
  caCertificate?: string;
  expectedFingerprint?: string;
  credentialToken?: string;
  probeId?: number;
  text?: string;
  keyCode?: number;
  action?: number;
  button?: number;
  dx?: number;
  dy?: number;
  deltaX?: number;
  deltaY?: number;
  /** 沙箱根目录，供 worker 落地收到的文件。 */
  baseDir?: string;
  /** 待发送文件的沙箱路径或 file URI。 */
  paths?: string[];
  /** 带对端显示名的待发送清单（支持文件夹的相对路径）。 */
  files?: FileToSend[];
  /** 要取回哪个已声明的传输。 */
  transferId?: number;
}

export interface ChannelEvent {
  type: string;
  detail?: string;
  probeId?: number;
  caCertificate?: string;
  fingerprint?: string;
  credentialToken?: string;
  text?: string;
  eventId?: number;
  result?: number;
  /** 收到的文件落地后的沙箱路径。 */
  paths?: string[];
  /** 对端声明的文件信息（fileOffered 事件）。 */
  transferId?: number;
  fileName?: string;
  fileSize?: number;
  fileCount?: number;
}

export interface ChannelCallbacks {
  onStatus: (detail: string) => void;
  onError: (detail: string) => void;
  onConnectionChanged: (connected: boolean) => void;
  onPaired: (caCertificate: string, fingerprint: string, credentialToken: string) => void;
  /** 合成事件探针属于诊断能力，产品界面不再使用，按需订阅。 */
  onSyntheticReceived?: (probeId: number) => void;
  onSyntheticAcknowledged?: (probeId: number) => void;
  onClipboardText: (text: string) => void;
  onInputAck?: (eventId: number, result: number) => void;
  /** 收到对端文件并落盘完成。 */
  onFiles?: (paths: string[]) => void;
  /** 对端声明了可取的文件。 */
  onFileOffered?: (transferId: number, name: string, size: number, count: number) => void;
}
