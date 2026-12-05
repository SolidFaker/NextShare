import { abilityAccessCtrl, bundleManager, common, Permissions } from '@kit.AbilityKit';

/**
 * 读取用户目录的权限。
 *
 * 「访问全部用户文件」对应的 ohos.permission.FILE_ACCESS_MANAGER 是 system_basic，
 * 普通应用拿不到；能申请的是下载与文档两个目录（均为 normal / user_grant）。
 * 复制自文件管理器的文件通常落在这两个目录下。
 */
export class FileAccessPermission {
  static readonly PERMISSIONS: Permissions[] = [
    'ohos.permission.READ_WRITE_DOWNLOAD_DIRECTORY',
    'ohos.permission.READ_WRITE_DOCUMENTS_DIRECTORY'
  ];

  static isGranted(context: common.Context | undefined): boolean {
    if (!context) {
      return false;
    }
    try {
      const atManager = abilityAccessCtrl.createAtManager();
      const bundleInfo = bundleManager.getBundleInfoForSelfSync(
        bundleManager.BundleFlag.GET_BUNDLE_INFO_WITH_APPLICATION);
      return FileAccessPermission.PERMISSIONS.every((permission: Permissions) =>
        atManager.checkAccessTokenSync(bundleInfo.appInfo.accessTokenId, permission) ===
          abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED);
    } catch (error) {
      return false;
    }
  }

  static async request(context: common.Context | undefined): Promise<boolean> {
    if (!context) {
      throw new Error('无法获取应用上下文。');
    }
    const atManager = abilityAccessCtrl.createAtManager();
    const result = await atManager.requestPermissionsFromUser(context, FileAccessPermission.PERMISSIONS);
    return result.authResults.length > 0 && result.authResults.every((status: number) =>
      status === abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED);
  }
}
