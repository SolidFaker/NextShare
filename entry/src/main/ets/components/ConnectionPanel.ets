import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { Settings } from '../common/Settings';
import { ChannelController } from '../core/network/ChannelController';
import { FileToSend } from '../core/network/ChannelMessages';
import { PairingConfigValidator } from '../core/security/PairingConfig';
import { PairingCredentialStore } from '../core/security/PairingCredentialStore';
import { DiscoveryClient, DiscoveredDevice } from '../core/network/DiscoveryClient';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { ClipboardSyncController } from '../core/clipboard/ClipboardSyncController';
import { ClipboardPermission } from '../core/clipboard/ClipboardPermission';
import { FileAccessPermission } from '../core/clipboard/FileAccessPermission';

@Component
export struct ConnectionPanel {
  onChannelCreated: (channel: ChannelController) => void = () => {};
  onInputAcknowledged: (eventId: number, result: number) => void = () => {};
  @Link captureConnected: boolean;
  @State private host: string = '';
  @State private portText: string = '47653';
  @State private pin: string = '';
  @State private statusText: string = '尚未连接。';
  @State private errorText: string = '';
  @State private discoveryText: string = '正在搜索局域网中的 Windows 设备。';
  @State private devices: DiscoveredDevice[] = [];
  @State private isConnected: boolean = false;
  @State private hasSavedPairing: boolean = false;
  @State private isCredentialPersisted: boolean = false;
  @State private clipboardEnabled: boolean = true;
  @State private clipboardPermissionGranted: boolean = false;
  @State private clipboardStatus: string = '连接后可双向同步文本。';
  @State private pendingFileTransferId: number = 0;
  @State private pendingFileLabel: string = '';
  @StorageLink('backgroundConnectionEnabled') private backgroundConnectionEnabled: boolean = false;
  @StorageLink('backgroundTaskText') private backgroundTaskText: string = '未开启后台保持连接。';
  private readonly clipboardSync = new ClipboardSyncController();
  private channel?: ChannelController;
  private caCertificate = '';
  private fingerprint = '';
  private credentialToken = '';
  private savedHost = '';
  private savedPort = 0;
  private selectedPeerFingerprint = '';
  private credentialSaveError = '';
  private readonly credentialStore = new PairingCredentialStore();
  private readonly discovery = new DiscoveryClient();
  private discoveryExpiryTimer: number = -1;

  aboutToAppear(): void {
    this.channel = new ChannelController({
      onStatus: (detail: string) => {
        this.statusText = detail;
      },
      onError: (detail: string) => {
        if (detail.includes('credential_rejected')) {
          this.clearSavedPairing();
          this.credentialStore.remove().catch((error: Error) => {
            this.errorText = `清除失效凭据失败：${error.message}`;
          });
          this.statusText = '重连凭据已失效，请使用 PIN 重新配对。';
          this.errorText = this.statusText;
        } else {
          this.statusText = detail;
          this.errorText = detail;
        }
      },
      onConnectionChanged: (connected: boolean) => {
        this.captureConnected = connected;
        this.isConnected = connected;
        this.clipboardSync.reset();
        if (connected && this.clipboardEnabled && this.clipboardPermissionGranted) {
          this.clipboardSync.publishCurrentTextOnly().catch((error: Error) => {
            this.clipboardStatus = `读取剪贴板失败：${error.message}`;
          });
        }
        if (connected && this.credentialSaveError.length === 0) {
          this.errorText = '';
        }
      },
      onPaired: (caCertificate: string, fingerprint: string, credentialToken: string) => {
        this.caCertificate = caCertificate;
        this.fingerprint = fingerprint;
        this.credentialToken = credentialToken;
        this.savedHost = this.host;
        this.savedPort = Number.parseInt(this.portText, 10);
        this.hasSavedPairing = true;
        this.pin = '';
        this.selectedPeerFingerprint = fingerprint;
        this.persistPairing();
      },
      onSyntheticReceived: (probeId: number) => {
        hilog.info(0x0001, 'NextShare', 'Synthetic probe received: %{public}d', probeId);
      },
      onClipboardText: (text: string) => {
        if (this.clipboardEnabled) {
          this.receiveClipboardText(text);
        }
      },
      onFileOffered: (transferId: number, name: string, size: number, count: number) => {
        this.pendingFileTransferId = transferId;
        this.pendingFileLabel = count > 1 ? `${count} 个文件` :
          `${name}（${Math.max(1, Math.round(size / 1024))} KB）`;
        this.clipboardStatus = `Windows 剪贴板里有 ${this.pendingFileLabel}，点接收才会传输。`;
      },
      onFiles: (paths: string[]) => {
        this.receiveFiles(paths).catch((error: Error) => {
          this.clipboardStatus = `接收文件失败：${error.message}`;
        });
      },
      onInputAck: (eventId: number, result: number) => {
        this.onInputAcknowledged(eventId, result);
      }
    });
    this.onChannelCreated(this.channel);
    this.initializeClipboardPermission();
    this.restoreSavedPairing();
    this.discoveryExpiryTimer = setInterval(() => {
      this.devices = this.devices.filter((device: DiscoveredDevice) => Date.now() - device.lastSeen < 12000);
    }, 5000);
  }

  aboutToDisappear(): void {
    this.clipboardSync.stop();
    this.channel?.dispose();
    this.channel = undefined;
    if (this.discoveryExpiryTimer >= 0) {
      clearInterval(this.discoveryExpiryTimer);
      this.discoveryExpiryTimer = -1;
    }
    this.discovery.stop().catch(() => {
    });
  }

  private restoreSavedPairing(): void {
    let directHost = '';
    try {
      const saved = this.credentialStore.load();
      if (saved) {
        this.host = saved.host;
        this.portText = saved.port.toString();
        this.caCertificate = saved.caCertificate;
        this.fingerprint = saved.fingerprint;
        this.credentialToken = saved.credentialToken;
        this.savedHost = saved.host;
        this.savedPort = saved.port;
        this.hasSavedPairing = true;
        this.isCredentialPersisted = true;
        directHost = saved.host;
        this.statusText = '已恢复保存的凭据，正在重连，无需输入 PIN。';
        this.connect();
      }
    } catch (error) {
      hilog.error(0x0001, 'NextShare', 'Credential load failed: %{public}s', (error as Error).message);
      this.statusText = `读取已保存凭据失败：${(error as Error).message}`;
      this.errorText = this.statusText;
    }
    this.discovery.start((device: DiscoveredDevice) => {
      this.devices = [...this.devices.filter((candidate: DiscoveredDevice) =>
        candidate.host !== device.host || candidate.port !== device.port), device];
      this.discoveryText = '发现设备，点击选择；首次配对仍需输入 PIN。';
    }, (message: string) => {
      this.discoveryText = message;
    }, directHost).catch((error: Error) => {
      this.discoveryText = `局域网发现不可用：${error.message}；可手动输入地址。`;
    });
  }

  private connect(): void {
    try {
      const port = Number.parseInt(this.portText, 10);
      const useSaved = this.hasSavedPairing &&
        PairingConfigValidator.canResumeWithPinnedDevice(this.selectedPeerFingerprint, this.fingerprint);
      if (this.hasSavedPairing && !useSaved) {
        // 已存凭据与当前设备指纹不匹配：直接说清该怎么办，而不是抛"PIN 格式错误"。
        this.statusText = '设备证书已变化，请先「忘记凭据」，再用 PIN 重新配对。';
        this.errorText = this.statusText;
        return;
      }
      const config = useSaved
        ? PairingConfigValidator.resume(this.host, port, this.caCertificate, this.fingerprint,
          this.credentialToken, this.pin)
        : PairingConfigValidator.create(this.host, port, this.pin);
      const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
      config.baseDir = context.filesDir;
      this.errorText = '';
      this.channel?.connect(config);
    } catch (error) {
      this.statusText = `连接信息无效：${(error as Error).message}`;
      this.errorText = this.statusText;
    }
  }

  private selectDevice(device: DiscoveredDevice): void {
    this.host = device.host;
    this.portText = device.port.toString();
    this.selectedPeerFingerprint = device.fingerprint;
    if (this.hasSavedPairing && this.host === this.savedHost && device.port === this.savedPort &&
      device.fingerprint !== this.fingerprint) {
      this.statusText = '设备证书已变化，请重新输入 PIN 配对。';
    } else {
      this.statusText = this.hasSavedPairing && this.host === this.savedHost && device.port === this.savedPort
        ? '已选择保存的 Windows 设备，可直接重连。'
        : '已选择 Windows 设备，首次配对请输入 Windows 显示的 6 位 PIN。';
    }
  }

  private clearSavedPairing(): void {
    this.caCertificate = '';
    this.fingerprint = '';
    this.credentialToken = '';
    this.savedHost = '';
    this.savedPort = 0;
    this.hasSavedPairing = false;
    this.isCredentialPersisted = false;
  }


  private forgetSavedPairing(): void {
    this.channel?.disconnect();
    this.clearSavedPairing();
    this.credentialStore.remove().then(() => {
      this.statusText = '已删除本机保存的配对凭据。';
    }).catch((error: Error) => {
      this.errorText = `删除配对凭据失败：${error.message}`;
    });
  }

  private persistPairing(): void {
    this.credentialSaveError = '';
    this.credentialStore.save({
      host: this.savedHost,
      port: this.savedPort,
      caCertificate: this.caCertificate,
      fingerprint: this.fingerprint,
      credentialToken: this.credentialToken
    }).then(() => {
      this.isCredentialPersisted = true;
      this.credentialSaveError = '';
      this.errorText = '';
      this.statusText = '配对成功，凭据已由系统安全保存，下次无需 PIN。';
    }).catch((error: Error) => {
      this.isCredentialPersisted = false;
      hilog.error(0x0001, 'NextShare', 'Credential save failed: %{public}s', error.message);
      this.credentialSaveError = `凭据保存失败：${error.message}`;
      this.errorText = this.credentialSaveError;
    });
  }

  private initializeClipboardPermission(): void {
    this.clipboardPermissionGranted = ClipboardPermission.isGranted(this.getUIContext().getHostContext());
    if (this.clipboardPermissionGranted) {
      this.startClipboardSync();
      this.onClipboardSyncChanged(this.clipboardEnabled);
    } else {
      this.clipboardStatus = '未授权读取剪贴板，暂不同步文本。';
    }
  }

  private startClipboardSync(): void {
    this.clipboardSync.start((text: string) => {
      if (this.isConnected && this.clipboardEnabled && this.clipboardPermissionGranted) {
        this.channel?.sendClipboard(text);
        this.clipboardStatus = '已将鸿蒙文本安全发送到 Windows。';
      }
    }, (uris: string[]) => {
      this.sendLocalFiles(uris).catch((error: Error) => {
        const failure = error as BusinessError;
        this.clipboardStatus = `无法读取复制的文件（${failure.code}）：${failure.message}`;
      });
    }, (message: string) => {
      this.clipboardStatus = message;
    });
  }

  /** 复制过来的文件先落地到沙箱，再交给 worker 发送。 */
  private async sendLocalFiles(uris: string[]): Promise<void> {
    if (!this.isConnected || !this.clipboardEnabled || !this.clipboardPermissionGranted) {
      return;
    }

    const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
    if (!FileAccessPermission.isGranted(context)) {
      const granted = await FileAccessPermission.request(context);
      if (!granted) {
        this.clipboardStatus = '未授权访问下载/文档目录，读不到复制过来的文件。';
        return;
      }
    }

    const files = await this.clipboardSync.materialize(uris, `${context.filesDir}/outgoing`);
    if (files.length === 0) {
      this.clipboardStatus = '没有可发送的文件：文件夹为空或没有读取权限。';
      return;
    }

    const folders = files.filter((file: FileToSend) => file.name.indexOf('/') >= 0).length;
    this.clipboardStatus = folders > 0
      ? `已通知 Windows：${files.length} 个文件（含文件夹），粘贴时才会传过去。`
      : `已通知 Windows：${files.length} 个文件，粘贴时才会传过去。`;
    this.channel?.announceFiles(files);
  }

  /** 用户点了"接收"：这时才向 Windows 索要数据。 */
  private requestPendingFile(): void {
    if (this.pendingFileTransferId <= 0) {
      return;
    }
    this.channel?.requestFiles(this.pendingFileTransferId);
    this.clipboardStatus = `正在取回 ${this.pendingFileLabel}…`;
    this.pendingFileTransferId = 0;
    this.pendingFileLabel = '';
  }

  private async requestClipboardPermission(): Promise<void> {
    try {
      this.clipboardPermissionGranted = await ClipboardPermission.request(this.getUIContext().getHostContext());
      // 文件同步同样需要用户目录的读取权限，一并申请，拒绝也不影响文本同步。
      await FileAccessPermission.request(this.getUIContext().getHostContext()).catch(() => false);
      if (this.clipboardPermissionGranted) {
        this.startClipboardSync();
        this.onClipboardSyncChanged(true);
      } else {
        this.clipboardEnabled = false;
        this.clipboardStatus = '未获得剪贴板读取权限，可在系统设置中授权后重试。';
      }
    } catch (error) {
      this.clipboardStatus = `剪贴板授权失败：${(error as Error).message}`;
    }
  }

  private async receiveClipboardText(text: string): Promise<void> {
    try {
      await this.clipboardSync.applyRemote(text);
      const actual = await this.clipboardSync.readText();
      this.clipboardStatus = actual === text
        ? '已接收 Windows 文本，鸿蒙剪贴板回读一致。'
        : '已接收 Windows 文本，但鸿蒙剪贴板回读不一致。';
    } catch (error) {
      this.clipboardStatus = `写入鸿蒙剪贴板失败：${(error as Error).message}`;
    }
  }

  /** 收到 Windows 发来的文件：先落盘，再尽量放进剪贴板供直接粘贴。 */
  private async receiveFiles(paths: string[]): Promise<void> {
    if (paths.length === 0) {
      return;
    }
    try {
      if (this.clipboardEnabled && this.clipboardPermissionGranted) {
        await this.clipboardSync.applyRemoteFiles(paths);
      }
      const name = paths[0].substring(paths[0].lastIndexOf('/') + 1);
      const summary = paths.length === 1 ? name : `${paths.length} 个文件`;
      this.clipboardStatus = `已接收 ${summary}，保存在应用的收到文件目录中。`;
    } catch (error) {
      this.clipboardStatus = `接收文件失败：${(error as Error).message}`;
    }
  }


  private onClipboardSyncChanged(enabled: boolean): void {
    this.clipboardEnabled = enabled;
    this.clipboardSync.reset();
    if (!enabled) {
      this.clipboardStatus = '文本剪贴板同步已关闭。';
      return;
    }
    if (!this.clipboardPermissionGranted) {
      this.clipboardStatus = '请先点击“授权读取剪贴板”。';
      return;
    }
    this.clipboardStatus = '文本剪贴板同步已开启。';
    if (this.isConnected) {
      this.clipboardSync.publishCurrentTextOnly().catch((error: Error) => {
        this.clipboardStatus = `读取剪贴板失败：${error.message}`;
      });
    }
  }

  build() {
    Column({ space: 12 }) {
      // ── 连接 ──────────────────────────────────────────────
      Column({ space: 10 }) {
        Row() {
          Text('连接')
            .fontSize(17)
            .fontWeight(FontWeight.Bold)
            .fontColor('#171A1F')
          Blank()
          // 连接状态放在卡片里，页面顶部不需要为窗口三键避让。
          Text(this.isConnected ? '已连接' : '未连接')
            .fontSize(12)
            .fontColor(this.isConnected ? '#1F9D6B' : '#6A7280')
            .padding({ left: 10, right: 10, top: 4, bottom: 4 })
            .backgroundColor(this.isConnected ? '#E6F6EF' : '#EEF1F5')
            .borderRadius(10)
        }
        .width('100%')

        Text(this.isCredentialPersisted ? '凭据已安全保存，下次打开可直接重连。' :
          this.hasSavedPairing ? '当前凭据仅本次运行有效，尚未持久保存。' : '选择下方发现的 Windows，或手动填写地址与 6 位 PIN。')
          .width('100%')
          .fontSize(13)
          .fontColor('#6A7280')

        if (this.devices.length > 0) {
          Column({ space: 6 }) {
            ForEach(this.devices, (device: DiscoveredDevice) => {
              this.deviceRow(device);
            }, (device: DiscoveredDevice) => `${device.host}:${device.port}`)
          }
          .width('100%')
        } else if (!this.hasSavedPairing) {
          Text(this.discoveryText)
            .width('100%')
            .fontSize(12)
            .fontColor('#98A1AE')
        }

        Row({ space: 8 }) {
          Column({ space: 4 }) {
            Text('地址')
              .fontSize(12)
              .fontColor('#98A1AE')
            TextInput({ text: this.host, placeholder: '192.168.1.20' })
              .width('100%')
              .height(44)
              .fontSize(15)
              .backgroundColor('#F5F7FA')
              .borderRadius(10)
              .padding({ left: 12, right: 12 })
              .onChange((value: string) => {
                this.host = value;
                this.selectedPeerFingerprint = '';
              })
          }
          .layoutWeight(1)
          .alignItems(HorizontalAlign.Start)

          Column({ space: 4 }) {
            Text('端口')
              .fontSize(12)
              .fontColor('#98A1AE')
            TextInput({ text: this.portText, placeholder: '47653' })
              .width(96)
              .height(44)
              .fontSize(15)
              .backgroundColor('#F5F7FA')
              .borderRadius(10)
              .padding({ left: 12, right: 12 })
              .onChange((value: string) => {
                this.portText = value;
              })
          }
          .alignItems(HorizontalAlign.Start)
        }
        .width('100%')
        .alignItems(VerticalAlign.Bottom)

        if (this.hasSavedPairing) {
          Button('重新连接', { type: ButtonType.Capsule })
            .width('100%')
            .height(44)
            .fontSize(15)
            .fontColor('#FFFFFF')
            .backgroundColor('#2E6BE6')
            .onClick(() => {
              this.connect();
            })
          Text('已保存配对凭据，无需 PIN；要换设备请先「忘记凭据」。')
            .width('100%')
            .fontSize(12)
            .fontColor('#98A1AE')
        } else {
          Row({ space: 8 }) {
            Column({ space: 4 }) {
              Text('配对 PIN')
                .fontSize(12)
                .fontColor('#98A1AE')
              TextInput({ text: this.pin, placeholder: 'Windows 上显示的 6 位数字' })
                .width('100%')
                .height(44)
                .fontSize(15)
                .maxLength(6)
                .type(InputType.Number)
                .backgroundColor('#F5F7FA')
                .borderRadius(10)
                .padding({ left: 12, right: 12 })
                .onChange((value: string) => {
                  this.pin = value;
                })
            }
            .layoutWeight(1)
            .alignItems(HorizontalAlign.Start)

            Button('配对并连接', { type: ButtonType.Capsule })
              .height(44)
              .padding({ left: 22, right: 22 })
              .fontSize(15)
              .fontColor('#FFFFFF')
              .backgroundColor('#2E6BE6')
              .onClick(() => {
                this.connect();
              })
          }
          .width('100%')
          .alignItems(VerticalAlign.Bottom)
        }

        Row({ space: 8 }) {
          Button('断开', { type: ButtonType.Capsule })
            .height(36)
            .fontSize(14)
            .fontColor('#171A1F')
            .backgroundColor('#EEF1F5')
            .enabled(this.isConnected)
            .onClick(() => {
              this.channel?.disconnect();
            })
          Button('忘记凭据', { type: ButtonType.Capsule })
            .height(36)
            .fontSize(14)
            .fontColor('#171A1F')
            .backgroundColor('#EEF1F5')
            .enabled(this.hasSavedPairing)
            .onClick(() => {
              this.forgetSavedPairing();
            })
          if (this.hasSavedPairing && !this.isCredentialPersisted) {
            Button('重试保存', { type: ButtonType.Capsule })
              .height(36)
              .fontSize(14)
              .fontColor('#2E6BE6')
              .backgroundColor('#EAF0FD')
              .onClick(() => {
                this.persistPairing();
              })
          }
        }
        .width('100%')

        if (this.statusText.length > 0) {
          Text(this.statusText)
            .width('100%')
            .fontSize(13)
            .fontColor('#6A7280')
        }
        if (this.errorText.length > 0) {
          Text(this.errorText)
            .width('100%')
            .fontSize(13)
            .fontColor('#D14343')
        }
      }
      .width('100%')
      .padding(16)
      .alignItems(HorizontalAlign.Start)
      .backgroundColor('#FFFFFF')
      .borderRadius(16)
      .border({ width: 1, color: '#E3E7ED' })

      // ── 同步与后台 ────────────────────────────────────────
      Column({ space: 12 }) {
        Row() {
          Column({ space: 2 }) {
            Text('双向同步文本剪贴板')
              .fontSize(15)
              .fontColor('#171A1F')
            Text(this.clipboardStatus)
              .fontSize(12)
              .fontColor('#6A7280')
              .textOverflow({ overflow: TextOverflow.Ellipsis })
              .maxLines(2)
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.clipboardEnabled })
            .onChange((enabled: boolean) => {
              this.onClipboardSyncChanged(enabled);
            })
        }
        .width('100%')

        if (!this.clipboardPermissionGranted) {
          Button('授权读取剪贴板', { type: ButtonType.Capsule })
            .height(36)
            .fontSize(14)
            .fontColor('#2E6BE6')
            .backgroundColor('#EAF0FD')
            .onClick(() => {
              this.requestClipboardPermission();
            })
        }

        // 对端只是"声明"了文件；用户点这里才会真正传输。
        if (this.pendingFileTransferId > 0) {
          Button(`接收 ${this.pendingFileLabel}`, { type: ButtonType.Capsule })
            .height(36)
            .fontSize(14)
            .fontColor('#FFFFFF')
            .backgroundColor('#2E6BE6')
            .onClick(() => {
              this.requestPendingFile();
            })
        }

        Divider().color('#EEF1F5')

        Row() {
          Column({ space: 2 }) {
            Text('后台保持连接')
              .fontSize(15)
              .fontColor('#171A1F')
            Text(this.backgroundTaskText)
              .fontSize(12)
              .fontColor('#6A7280')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.backgroundConnectionEnabled })
            .id('backgroundConnectionToggle')
            .onChange((enabled: boolean) => {
              this.backgroundConnectionEnabled = enabled;
              this.backgroundTaskText = enabled
                ? '退到后台后仍保持与 Windows 的连接。'
                : '退到后台将断开连接。';
              // 这是用户偏好，必须落盘，否则每次启动都会丢。
              Settings.saveBackgroundConnection(this.getUIContext().getHostContext() as common.UIAbilityContext,
                enabled);
            })
        }
        .width('100%')
      }
      .width('100%')
      .padding(16)
      .alignItems(HorizontalAlign.Start)
      .backgroundColor('#FFFFFF')
      .borderRadius(16)
      .border({ width: 1, color: '#E3E7ED' })
    }
    .width('100%')
  }

  @Builder
  deviceRow(device: DiscoveredDevice) {
    Row() {
      Column({ space: 2 }) {
        Text(device.deviceName)
          .fontSize(15)
          .fontWeight(FontWeight.Medium)
          .fontColor('#171A1F')
        Text(`${device.host}:${device.port}`)
          .fontSize(12)
          .fontColor('#6A7280')
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      Text(device.host === this.host ? '已选' : '选择')
        .fontSize(13)
        .fontColor(device.host === this.host ? '#2E6BE6' : '#98A1AE')
    }
    .width('100%')
    .padding({ left: 12, right: 12, top: 10, bottom: 10 })
    .backgroundColor(device.host === this.host ? '#EAF0FD' : '#F5F7FA')
    .borderRadius(10)
    .onClick(() => {
      this.selectDevice(device);
    })
  }
}