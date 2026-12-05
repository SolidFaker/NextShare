import { ConnectionPanel } from '../components/ConnectionPanel';
import { ImmersiveWindow } from '../common/ImmersiveWindow';
import { ChannelController } from '../core/network/ChannelController';
import { FileManagerPanel } from '../components/FileManagerPanel';

@Entry
@Component
struct Index {
  @State private noticeText: string = '';
  @State private captureConnected: boolean = false;
  @State private showFileManager: boolean = false;
  /** 状态栏高度（vp）：页面铺满整屏，靠内边距躲开状态栏 */
  @StorageProp('topInset') private topInset: number = 0;
  /** 底部手势条高度（vp） */
  @StorageProp('bottomInset') private bottomInset: number = 0;
  private channel?: ChannelController;
  private readonly scroller: Scroller = new Scroller();

  aboutToAppear(): void {
    // 页面背景铺满整屏，状态栏与手势条区域也属于本页，靠 topInset/bottomInset 让开。
    ImmersiveWindow.apply(this.getUIContext(), '#171A1F');
  }

  private onChannelCreated(channel: ChannelController): void {
    this.channel = channel;
  }

  @Builder
  fileManagerSheet() {
    FileManagerPanel({
      onClose: () => {
        this.showFileManager = false;
      }
    })
  }

  build() {
    Column() {
        // ── 顶栏 ──────────────────────────────────────────────
        // 系统标题栏已隐藏；连接状态在连接卡片里显示，这里不再避让窗口三键。
        Column({ space: 2 }) {
          Text('NextShare')
            .fontSize(24)
            .fontWeight(FontWeight.Bold)
            .fontColor('#171A1F')
          Text('鸿蒙与 Windows 键鼠、剪贴板互通')
            .fontSize(12)
            .fontColor('#6A7280')
        }
        .alignItems(HorizontalAlign.Start)
        .width('100%')
        .padding({ left: 20, right: 20, top: this.topInset + 16, bottom: 12 })

        Scroll(this.scroller) {
          Column({ space: 12 }) {
            ConnectionPanel({
              captureConnected: $captureConnected,
              onChannelCreated: (channel: ChannelController): void => {
                this.onChannelCreated(channel);
              }
            })

            Button('管理接收的文件', { type: ButtonType.Capsule })
              .width('100%')
              .height(44)
              .fontSize(15)
              .fontColor('#171A1F')
              .backgroundColor('#FFFFFF')
              .border({ width: 1, color: '#E3E7ED' })
              .onClick(() => {
                this.showFileManager = true;
              })

            if (this.noticeText.length > 0) {
              Text(this.noticeText)
                .width('100%')
                .fontSize(13)
                .fontColor('#6A7280')
                .padding({ left: 4, right: 4 })
            }
          }
          .width('100%')
          .padding({ left: 20, right: 20, bottom: this.bottomInset + 24 })
        }
        .layoutWeight(1)
        .align(Alignment.Top)
        .scrollBar(BarState.Off)
    }
    .width('100%')
    .height('100%')
    .backgroundColor('#F1F3F6')
    .bindSheet(this.showFileManager, this.fileManagerSheet(), {
      // 居中弹窗，而不是从底部升起。
      preferType: SheetType.CENTER,
      width: '90%',
      height: '90%',
      dragBar: false,
      showClose: false,
      backgroundColor: '#F1F3F6',
      onDisappear: () => {
        this.showFileManager = false;
      }
    })
  }
}
