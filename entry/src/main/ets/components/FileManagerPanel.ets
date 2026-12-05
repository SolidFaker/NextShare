import { common } from '@kit.AbilityKit';
import { fileIo as fs } from '@kit.CoreFileKit';
import { ClipboardSyncController } from '../core/clipboard/ClipboardSyncController';

interface ManagedFile {
  name: string;
  path: string;
  size: number;
}

/**
 * 已接收文件的清理面板。
 * 文件来自对端的剪贴板传输，落在 filesDir/received/<传输号>/ 下，
 * 用完不清会一直占着存储，这里给出列表、复制与删除入口。
 */
@Component
export struct FileManagerPanel {
  @State private files: ManagedFile[] = [];
  /** 已勾选文件的路径；多选后可批量复制或删除。 */
  @State private selected: string[] = [];
  @State private totalBytes: number = 0;
  @State private status: string = '';
  onClose: () => void = () => {
  };
  private readonly clipboard: ClipboardSyncController = new ClipboardSyncController();

  aboutToAppear(): void {
    this.reload();
  }

  private receivedRoot(): string {
    const context = this.getUIContext().getHostContext() as common.UIAbilityContext;
    return `${context.filesDir}/received`;
  }

  private reload(): void {
    const list: ManagedFile[] = [];
    let total = 0;
    const scan = (dir: string): void => {
      let names: string[] = [];
      try {
        names = fs.listFileSync(dir);
      } catch (error) {
        return;
      }
      for (const name of names) {
        const path = `${dir}/${name}`;
        try {
          const stat = fs.statSync(path);
          if (stat.isDirectory()) {
            scan(path);
            continue;
          }
          list.push({ name, path, size: stat.size });
          total += stat.size;
        } catch (error) {
          // 单个文件读不到就跳过，不影响整体列表。
        }
      }
    };

    scan(this.receivedRoot());
    this.files = list;
    this.totalBytes = total;
    // 列表刷新后丢掉已经不存在的选中项。
    const alive: string[] = [];
    for (const path of this.selected) {
      if (list.some((file: ManagedFile) => file.path === path)) {
        alive.push(path);
      }
    }
    this.selected = alive;
    if (list.length === 0) {
      this.status = '没有接收到的文件。';
    }
  }

  private isSelected(path: string): boolean {
    return this.selected.indexOf(path) >= 0;
  }

  private toggle(path: string): void {
    const index = this.selected.indexOf(path);
    if (index >= 0) {
      this.selected.splice(index, 1);
      this.selected = this.selected.slice(0);
    } else {
      this.selected = [...this.selected, path];
    }
  }

  private toggleAll(): void {
    if (this.selected.length === this.files.length) {
      this.selected = [];
    } else {
      this.selected = this.files.map((file: ManagedFile) => file.path);
    }
  }

  /** 复制到剪贴板：每个文件一条 text/uri 记录，随后可在文件管理器里粘贴。 */
  private async copyFiles(paths: string[]): Promise<void> {
    if (paths.length === 0) {
      return;
    }

    try {
      await this.clipboard.applyRemoteFiles(paths);
      this.status = `已复制 ${paths.length} 个文件到剪贴板，可在文件管理器粘贴。`;
    } catch (error) {
      this.status = `复制失败：${(error as Error).message}`;
    }
  }

  private removeFile(path: string): boolean {
    try {
      fs.unlinkSync(path);
    } catch (error) {
      this.status = `删除失败：${(error as Error).message}`;
      return false;
    }

    const slash = path.lastIndexOf('/');
    if (slash > 0) {
      const parent = path.substring(0, slash);
      try {
        if (fs.listFileSync(parent).length === 0) {
          fs.rmdirSync(parent);
        }
      } catch (error) {
        // 目录非空或已被清掉，忽略。
      }
    }
    return true;
  }

  private deleteFiles(paths: string[]): void {
    if (paths.length === 0) {
      return;
    }

    let removed = 0;
    for (const path of paths) {
      if (this.removeFile(path)) {
        removed++;
      }
    }
    this.selected = [];
    this.reload();
    this.status = `已删除 ${removed} 个文件。`;
  }

  private removeAll(): void {
    const all = this.files.map((file: ManagedFile) => file.path);
    if (all.length === 0) {
      this.status = '没有可清理的文件。';
      return;
    }
    this.deleteFiles(all);
  }

  private summary(): string {
    const base = `${this.files.length} 个文件 · ${(this.totalBytes / 1048576).toFixed(1)} MB`;
    return this.selected.length > 0 ? `${base} · 已选 ${this.selected.length}` : base;
  }

  build() {
    Column() {
      Row() {
        Column({ space: 2 }) {
          Text('接收的文件')
            .fontSize(20)
            .fontWeight(FontWeight.Bold)
            .fontColor('#171A1F')
          Text(this.summary())
            .fontSize(12)
            .fontColor('#6A7280')
        }
        .alignItems(HorizontalAlign.Start)
        .layoutWeight(1)

        if (this.files.length > 0) {
          Button(this.selected.length === this.files.length ? '取消全选' : '全选',
            { type: ButtonType.Capsule })
            .height(32)
            .fontSize(13)
            .fontColor('#2E6BE6')
            .backgroundColor('#EAF0FD')
            .margin({ right: 8 })
            .onClick(() => {
              this.toggleAll();
            })
        }

        Button('关闭', { type: ButtonType.Capsule })
          .height(32)
          .fontSize(13)
          .fontColor('#171A1F')
          .backgroundColor('#EEF1F5')
          .onClick(() => {
            this.onClose();
          })
      }
      .width('100%')
      .padding({ left: 20, right: 20, top: 8, bottom: 12 })

      List({ space: 8 }) {
        ForEach(this.files, (file: ManagedFile) => {
          ListItem() {
            Row({ space: 10 }) {
              // 整块左侧用于勾选，点击面积大一些。
              Row() {
                Text(this.isSelected(file.path) ? '✓' : '')
                  .fontSize(14)
                  .fontColor('#FFFFFF')
                  .textAlign(TextAlign.Center)
                  .width(20)
                  .height(20)
                  .borderRadius(6)
                  .backgroundColor(this.isSelected(file.path) ? '#2E6BE6' : '#FFFFFF')
                  .border({ width: 1, color: this.isSelected(file.path) ? '#2E6BE6' : '#C7CFDA' })
              }
              .height(44)
              .padding({ right: 2 })
              .onClick(() => {
                this.toggle(file.path);
              })

              Column({ space: 2 }) {
                Text(file.name)
                  .fontSize(15)
                  .fontColor('#171A1F')
                  .maxLines(1)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                Text(`${(file.size / 1048576).toFixed(1)} MB`)
                  .fontSize(12)
                  .fontColor('#6A7280')
              }
              .alignItems(HorizontalAlign.Start)
              .layoutWeight(1)
              .onClick(() => {
                this.toggle(file.path);
              })

              Button('复制', { type: ButtonType.Capsule })
                .height(30)
                .fontSize(13)
                .fontColor('#2E6BE6')
                .backgroundColor('#EAF0FD')
                .onClick(() => {
                  this.copyFiles([file.path]);
                })

              Button('删除', { type: ButtonType.Capsule })
                .height(30)
                .fontSize(13)
                .fontColor('#D14343')
                .backgroundColor('#FBEAEA')
                .onClick(() => {
                  this.deleteFiles([file.path]);
                })
            }
            .width('100%')
            .padding(14)
            .backgroundColor('#FFFFFF')
            .borderRadius(12)
            .border({ width: 1, color: '#E3E7ED' })
          }
        }, (file: ManagedFile) => file.path)
      }
      .layoutWeight(1)
      .width('100%')
      .padding({ left: 20, right: 20 })
      .scrollBar(BarState.Off)

      if (this.status.length > 0) {
        Text(this.status)
          .width('100%')
          .fontSize(12)
          .fontColor('#6A7280')
          .padding({ left: 24, right: 24, top: 8 })
      }

      Row({ space: 10 }) {
        if (this.selected.length > 0) {
          Button(`复制 ${this.selected.length} 个`, { type: ButtonType.Capsule })
            .layoutWeight(1)
            .height(44)
            .fontSize(15)
            .fontColor('#FFFFFF')
            .backgroundColor('#2E6BE6')
            .onClick(() => {
              this.copyFiles(this.selected);
            })
          Button(`删除 ${this.selected.length} 个`, { type: ButtonType.Capsule })
            .layoutWeight(1)
            .height(44)
            .fontSize(15)
            .fontColor('#FFFFFF')
            .backgroundColor('#D14343')
            .onClick(() => {
              this.deleteFiles(this.selected);
            })
        } else {
          Button('全部清空', { type: ButtonType.Capsule })
            .width('100%')
            .height(44)
            .fontSize(15)
            .fontColor('#FFFFFF')
            .backgroundColor('#D14343')
            .enabled(this.files.length > 0)
            .onClick(() => {
              this.removeAll();
            })
        }
      }
      .width('100%')
      .padding({ left: 20, right: 20, top: 8, bottom: 16 })
    }
    .width('100%')
    .height('100%')
    .backgroundColor('#F1F3F6')
  }
}
