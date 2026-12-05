import { abilityAccessCtrl, bundleManager, common } from '@kit.AbilityKit';

export class ClipboardPermission {
  static isGranted(context: common.Context | undefined): boolean {
    if (!context) {
      return false;
    }
    try {
      const atManager = abilityAccessCtrl.createAtManager();
      const bundleInfo = bundleManager.getBundleInfoForSelfSync(
        bundleManager.BundleFlag.GET_BUNDLE_INFO_WITH_APPLICATION);
      return atManager.checkAccessTokenSync(bundleInfo.appInfo.accessTokenId,
        'ohos.permission.READ_PASTEBOARD') === abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED;
    } catch (error) {
      return false;
    }
  }

  static async request(context: common.Context | undefined): Promise<boolean> {
    if (!context) {
      throw new Error('无法获取应用上下文。');
    }
    const atManager = abilityAccessCtrl.createAtManager();
    const result = await atManager.requestPermissionsFromUser(context, ['ohos.permission.READ_PASTEBOARD']);
    return result.authResults.length > 0 && result.authResults.every((status: number) =>
      status === abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED);
  }
}
