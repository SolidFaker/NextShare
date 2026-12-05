import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { window } from '@kit.ArkUI';

const DOMAIN = 0x0001;
const TAG = 'NextShare';

/**
 * 安全区扩展（沉浸式全屏）+ 系统栏高度回传。
 *
 * 顺序是关键：
 * 1. 先读 avoidArea —— 拿到状态栏与手势条的真实高度（px）；
 * 2. 再 setWindowLayoutFullScreen(true)，让页面背景一直画到状态栏和手势条底下；
 * 3. 最后把状态栏/导航栏图标改成与页面背景对比度足够的颜色，
 *    否则浅色背景上默认的白色图标会看不见。
 *
 * 全屏之后内容会顶到屏幕边缘，所以必须把 inset 通过 AppStorage 交给页面，
 * 由页面用 padding 让开，而不是靠系统默认避让。
 * 任何一步失败都把 inset 归零：宁可退回系统默认避让，也不能让内容被切掉。
 */
export class ImmersiveWindow {
  static readonly TOP_INSET_KEY: string = 'topInset';
  static readonly BOTTOM_INSET_KEY: string = 'bottomInset';
  /** 窗口标题栏三键所占的顶部高度（vp）；手机上为 0。 */
  static readonly TITLE_BAR_HEIGHT_KEY: string = 'titleBarHeight';

  static apply(uiContext: UIContext, systemBarContentColor: string): void {
    try {
      const context = uiContext.getHostContext() as common.UIAbilityContext;
      window.getLastWindow(context).then((appWindow: window.Window) => {
        const topArea: window.AvoidArea =
          appWindow.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
        const bottomArea: window.AvoidArea =
          appWindow.getWindowAvoidArea(window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR);

        ImmersiveWindow.publish(uiContext.px2vp(topArea.topRect.height),
          uiContext.px2vp(bottomArea.bottomRect.height));

        appWindow.setWindowLayoutFullScreen(true).catch((error: BusinessError) => {
          hilog.error(DOMAIN, TAG, 'setWindowLayoutFullScreen failed: %{public}s', error.message);
          ImmersiveWindow.publish(0, 0);
        });

        appWindow.setWindowSystemBarProperties({
          statusBarContentColor: systemBarContentColor,
          navigationBarContentColor: systemBarContentColor
        }).catch((error: BusinessError) => {
          // 图标颜色设置失败不影响布局，仅影响状态栏可读性。
          hilog.warn(DOMAIN, TAG, 'setWindowSystemBarProperties failed: %{public}s', error.message);
        });
      }).catch((error: BusinessError) => {
        hilog.error(DOMAIN, TAG, 'getLastWindow failed: %{public}s', error.message);
        ImmersiveWindow.publish(0, 0);
      });
    } catch (error) {
      hilog.error(DOMAIN, TAG, 'immersive setup failed: %{public}s', (error as Error).message);
      ImmersiveWindow.publish(0, 0);
    }
  }

  private static publish(top: number, bottom: number): void {
    AppStorage.setOrCreate<number>(ImmersiveWindow.TOP_INSET_KEY, top);
    AppStorage.setOrCreate<number>(ImmersiveWindow.BOTTOM_INSET_KEY, bottom);
    hilog.info(DOMAIN, TAG, `safe area insets: top=${top} bottom=${bottom}`);
  }

  /**
   * 隐藏系统标题栏，保留右上角的最小化/最大化/关闭三键。
   *
   * 三键会浮在窗口内容之上，但页面顶部不再特意留白——连接状态等右侧内容
   * 放在卡片内部，不会与按钮重叠。
   * 手机上没有窗口装饰，这些调用会抛 801（能力不支持），忽略即可。
   */
  static hideTitleBar(appWindow: window.Window): void {
    let decorHidden = false;
    try {
      appWindow.setWindowDecorVisible(false);
      decorHidden = true;
    } catch (error) {
      hilog.info(DOMAIN, TAG, 'setWindowDecorVisible 不可用：%{public}d',
        (error as BusinessError).code);
    }

    // 全屏后鼠标划过窗口顶部会浮出标题栏，这里一并禁用。
    try {
      appWindow.setTitleAndDockHoverShown(false, false);
    } catch (error) {
      hilog.info(DOMAIN, TAG, 'setTitleAndDockHoverShown 不可用：%{public}d',
        (error as BusinessError).code);
    }

    // 三键浮在窗口右上角，全屏面板必须让开这一条。
    AppStorage.setOrCreate<number>(ImmersiveWindow.TITLE_BAR_HEIGHT_KEY, decorHidden ? 44 : 0);
    hilog.info(DOMAIN, TAG, `title bar hidden=${decorHidden}`);
  }
}
