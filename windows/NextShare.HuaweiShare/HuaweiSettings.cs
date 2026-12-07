using System.Text.Json;

namespace NextShare.HuaweiShare;

/// <summary>
/// 华为分享的本地设置。
///
/// 只记一件事：收到的文件放哪儿。默认放系统「下载」目录，用户可以改成任意位置；
/// 设置存成 JSON，重启后仍然有效。
/// </summary>
public sealed class HuaweiSettings
{
    private const string FileName = "huawei-share.json";
    private readonly string path;

    public HuaweiSettings(string directory)
    {
        path = System.IO.Path.Combine(directory, FileName);
    }

    /// <summary>是否开启接收。关闭后不再广播，也不再接受连接。</summary>
    public bool Enabled { get; set; }

    /// <summary>接收目录；空值表示使用系统下载目录。</summary>
    public string? ReceiveDirectory { get; set; }

    public static string DefaultReceiveDirectory()
    {
        // 已知文件夹比 "UserProfile\Downloads" 更可靠：用户可能把下载目录挪到别的盘。
        string downloads = KnownFolderDownloads();
        if (!string.IsNullOrEmpty(downloads))
        {
            return downloads;
        }

        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static string KnownFolderDownloads()
    {
        try
        {
            Guid folder = new("374DE290-123F-4565-9164-39C4925E467B");
            return NativeMethods.GetKnownFolderPath(folder) ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public string EffectiveReceiveDirectory()
    {
        return string.IsNullOrWhiteSpace(ReceiveDirectory) ? DefaultReceiveDirectory() : ReceiveDirectory;
    }

    public HuaweiSettings Load()
    {
        try
        {
            if (File.Exists(path))
            {
                SettingsDocument? document = JsonSerializer.Deserialize<SettingsDocument>(File.ReadAllText(path));
                if (document is not null)
                {
                    Enabled = document.Enabled;
                    ReceiveDirectory = document.ReceiveDirectory;
                }
            }
        }
        catch (Exception)
        {
            // 配置文件损坏不该让功能彻底不可用，退回默认值。
        }

        return this;
    }

    public void Save()
    {
        try
        {
            string directory = System.IO.Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(
                new SettingsDocument { Enabled = Enabled, ReceiveDirectory = ReceiveDirectory },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // 设置写不进去只影响下次启动，不打断这次接收。
        }
    }

    private sealed class SettingsDocument
    {
        public bool Enabled { get; set; }

        public string? ReceiveDirectory { get; set; }
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        ref Guid folder, uint flags, IntPtr token, out IntPtr path);

    internal static string? GetKnownFolderPath(Guid folder)
    {
        IntPtr pointer = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(ref folder, 0, IntPtr.Zero, out pointer) != 0)
            {
                return null;
            }

            return System.Runtime.InteropServices.Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            if (pointer != IntPtr.Zero)
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pointer);
            }
        }
    }
}
