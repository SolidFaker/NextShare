import { preferences } from '@kit.ArkData';
import { common } from '@kit.AbilityKit';
import { hilog } from '@kit.PerformanceAnalysisKit';

const DOMAIN = 0x0001;
const TAG = 'NextShare';

/**
 * 应用级设置的持久化。
 *
 * 之前「后台保持连接」只写在 AppStorage 里，而 AppStorage 是内存态，
 * EntryAbility.onCreate 每次都把它重置为 false，用户的选择每次启动都会丢。
 */
export class Settings {
  private static readonly STORE: string = 'nextshare_settings';
  private static readonly KEY_BACKGROUND: string = 'backgroundConnectionEnabled';

  private static store(context: common.Context): preferences.Preferences {
    return preferences.getPreferencesSync(context, { name: Settings.STORE });
  }

  static loadBackgroundConnection(context: common.Context): boolean {
    try {
      const value = Settings.store(context).getSync(Settings.KEY_BACKGROUND, false);
      return value === true;
    } catch (error) {
      hilog.warn(DOMAIN, TAG, '读取设置失败：%{public}s', (error as Error).message);
      return false;
    }
  }

  static saveBackgroundConnection(context: common.Context, enabled: boolean): void {
    try {
      const store = Settings.store(context);
      store.putSync(Settings.KEY_BACKGROUND, enabled);
      store.flush().catch((error: Error) => {
        hilog.warn(DOMAIN, TAG, '写入设置失败：%{public}s', error.message);
      });
    } catch (error) {
      hilog.warn(DOMAIN, TAG, '写入设置失败：%{public}s', (error as Error).message);
    }
  }
}
