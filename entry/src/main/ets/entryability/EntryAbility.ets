import { AbilityConstant, ConfigurationConstant, UIAbility, Want, wantAgent, WantAgent } from '@kit.AbilityKit';
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { window } from '@kit.ArkUI';
import { Settings } from '../common/Settings';
import { ImmersiveWindow } from '../common/ImmersiveWindow';

const DOMAIN = 0x0000;

export default class EntryAbility extends UIAbility {
  private foreground = true;
  private continuousTaskRunning = false;
  private continuousTaskId?: number;
  private continuousTaskQueue: Promise<void> = Promise.resolve();
  private readonly continuousTaskCancelHandler = (info: backgroundTaskManager.ContinuousTaskCancelInfo): void => {
    this.continuousTaskRunning = false;
    this.continuousTaskId = undefined;
    AppStorage.setOrCreate('backgroundConnectionEnabled', false);
    AppStorage.setOrCreate('backgroundTaskText', '后台任务已取消，需要时请重新开启。');
    // 系统收回了后台任务：把偏好也落成关闭，避免下次启动仍然显示"已开启"。
    Settings.saveBackgroundConnection(this.context, false);
    hilog.info(DOMAIN, 'testTag', 'Continuous task cancelled: %{public}d', info.reason);
  };

  onCreate(want: Want, launchParam: AbilityConstant.LaunchParam): void {
    // 「后台保持连接」是用户偏好，从持久化设置恢复，不能每次启动都重置。
    const backgroundEnabled = Settings.loadBackgroundConnection(this.context);
    AppStorage.setOrCreate('backgroundConnectionEnabled', backgroundEnabled);
    AppStorage.setOrCreate('backgroundTaskText', backgroundEnabled
      ? '已开启后台保持连接，退到后台后生效。'
      : '未开启后台保持连接。');
    try {
      backgroundTaskManager.on('continuousTaskCancel', this.continuousTaskCancelHandler);
    } catch (error) {
      hilog.error(DOMAIN, 'testTag', 'Continuous task listener failed: %{public}s',
        (error as BusinessError).message);
    }
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onCreate');
  }

  onDestroy(): void {
    this.foreground = true;
    AppStorage.setOrCreate('backgroundConnectionEnabled', false);
    try {
      backgroundTaskManager.off('continuousTaskCancel', this.continuousTaskCancelHandler);
    } catch (error) {
      hilog.error(DOMAIN, 'testTag', 'Continuous task listener cleanup failed: %{public}s',
        (error as BusinessError).message);
    }
    this.queueContinuousTaskSync();
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onDestroy');
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onWindowStageCreate');

    windowStage.loadContent('pages/Index', (err) => {
      if (err.code) {
        hilog.error(DOMAIN, 'testTag', 'Failed to load the content. Cause: %{public}s', JSON.stringify(err));
        return;
      }
      const mainWindow = windowStage.getMainWindowSync();
      AppStorage.setOrCreate('mainWindow', mainWindow);
      // 必须在 loadContent 之后：窗口装饰只能在内容加载完成后隐藏。
      ImmersiveWindow.hideTitleBar(mainWindow);
      hilog.info(DOMAIN, 'testTag', 'Succeeded in loading the content.');
    });

    try {
      this.context.getApplicationContext().setColorMode(ConfigurationConstant.ColorMode.COLOR_MODE_NOT_SET);
    } catch (err) {
      hilog.error(DOMAIN, 'testTag', 'Failed to set colorMode. Cause: %{public}s', JSON.stringify(err));
    }
  }

  onWindowStageDestroy(): void {
    AppStorage.setOrCreate('mainWindow', undefined);
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onWindowStageDestroy');
  }

  onForeground(): void {
    this.foreground = true;
    this.queueContinuousTaskSync();
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onForeground');
  }

  onBackground(): void {
    this.foreground = false;
    this.queueContinuousTaskSync();
    hilog.info(DOMAIN, 'testTag', '%{public}s', 'Ability onBackground');
  }

  private queueContinuousTaskSync(): void {
    this.continuousTaskQueue = this.continuousTaskQueue.then(() => this.syncContinuousTask());
  }

  private async syncContinuousTask(): Promise<void> {
    const enabled = AppStorage.get<boolean>('backgroundConnectionEnabled') === true;
    if (!this.foreground && enabled && !this.continuousTaskRunning) {
      await this.startContinuousTask();
    } else if ((this.foreground || !enabled) && this.continuousTaskRunning) {
      await this.stopContinuousTask();
    }
  }

  private async startContinuousTask(): Promise<void> {
    try {
      const agent: WantAgent = await wantAgent.getWantAgent({
        wants: [{
          bundleName: this.context.abilityInfo.bundleName,
          abilityName: this.context.abilityInfo.name
        }],
        actionType: wantAgent.OperationType.START_ABILITY,
        requestCode: 0,
        actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
      });
      const notification: backgroundTaskManager.ContinuousTaskNotification =
        await backgroundTaskManager.startBackgroundRunning(this.context, ['multiDeviceConnection'], agent);
      this.continuousTaskId = notification.continuousTaskId;
      this.continuousTaskRunning = true;
      AppStorage.setOrCreate('backgroundTaskText', '后台保持连接已启用，仅维持配对连接，不采集全局输入。');
      hilog.info(DOMAIN, 'testTag', 'Continuous task started: %{public}d', notification.continuousTaskId ?? -1);
    } catch (error) {
      const businessError = error as BusinessError;
      AppStorage.setOrCreate('backgroundTaskText',
        `后台任务启动失败（${businessError.code}）：${businessError.message}`);
      hilog.error(DOMAIN, 'testTag', 'Continuous task start failed: %{public}d %{public}s',
        businessError.code, businessError.message);
    }
  }

  private async stopContinuousTask(): Promise<void> {
    try {
      if (this.continuousTaskId !== undefined) {
        await backgroundTaskManager.stopBackgroundRunning(this.context, this.continuousTaskId);
      } else {
        await backgroundTaskManager.stopBackgroundRunning(this.context);
      }
      this.continuousTaskId = undefined;
      this.continuousTaskRunning = false;
      const enabled = AppStorage.get<boolean>('backgroundConnectionEnabled') === true;
      AppStorage.setOrCreate('backgroundTaskText',
        enabled ? '后台保持连接已开启，退到后台后生效。' : '未开启后台保持连接。');
      hilog.info(DOMAIN, 'testTag', '%{public}s', 'Continuous task stopped');
    } catch (error) {
      const businessError = error as BusinessError;
      AppStorage.setOrCreate('backgroundTaskText',
        `后台任务释放失败（${businessError.code}）：${businessError.message}`);
      hilog.error(DOMAIN, 'testTag', 'Continuous task stop failed: %{public}d %{public}s',
        businessError.code, businessError.message);
    }
  }
}
