using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NextShare.Windows.Clipboard;

public sealed class ClipboardMonitor : System.Windows.Forms.NativeWindow, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private readonly System.Windows.Forms.Timer retryTimer = new() { Interval = 100 };
    private Func<bool>? retryAction;
    private int retryCount;
    private string? lastText;
    private string? lastFilesSignature;
    private bool disposed;

    public event Action<string>? TextChanged;

    /// <summary>剪贴板里出现文件（资源管理器里复制文件）时触发。</summary>
    public event Action<IReadOnlyList<string>>? FilesChanged;

    public event Action<string>? Error;

    public ClipboardMonitor()
    {
        CreateHandle(new System.Windows.Forms.CreateParams
        {
            Caption = "NextShareClipboard",
            Parent = (IntPtr)(-3)
        });
        if (!AddClipboardFormatListener(Handle))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Clipboard listener installation failed.");
        }

        retryTimer.Tick += OnRetry;
    }

    /// <summary>读取当前剪贴板内容；文本与文件都走这里，谁在就报谁。</summary>
    public void PublishCurrent()
    {
        RunWithRetry(() => ReadLocalContent(includeFiles: true));
    }

    /// <summary>
    /// 只发布文本。
    /// 连接建立时用它：此时剪贴板里可能还躺着上一轮从对端收到的文件，
    /// 全量发布会把那个文件又发回去，形成来回倒腾。
    /// </summary>
    public void PublishCurrentTextOnly()
    {
        RunWithRetry(() => ReadLocalContent(includeFiles: false));
    }

    public void Reset()
    {
        lastText = null;
        lastFilesSignature = null;
    }

    public void ApplyRemoteText(string text)
    {
        if (text.Length == 0 || text == lastText)
        {
            return;
        }

        lastText = text;
        lastFilesSignature = null;
        RunWithRetry(() => TryWriteText(text));
    }

    /// <summary>把对端传来的文件放到剪贴板，用户可以直接在资源管理器里粘贴。</summary>
    public void ApplyRemoteFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        lastText = null;
        lastFilesSignature = string.Join('\n', paths);
        RunWithRetry(() => TryWriteFiles(paths));
    }

    protected override void WndProc(ref System.Windows.Forms.Message message)
    {
        if (message.Msg == WmClipboardUpdate)
        {
            PublishCurrent();
        }

        base.WndProc(ref message);
    }

    private bool ReadLocalContent(bool includeFiles)
    {
        IReadOnlyList<string>? files = null;
        string? text = null;
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsFileDropList())
            {
                if (!includeFiles)
                {
                    // 不发布文件，也不退化成把路径当文本发过去。
                    return true;
                }

                files = System.Windows.Forms.Clipboard.GetFileDropList().Cast<string>().ToArray();
            }
            else if (System.Windows.Forms.Clipboard.ContainsText())
            {
                text = System.Windows.Forms.Clipboard.GetText();
            }
        }
        catch (ExternalException)
        {
            return false;
        }

        if (files is { Count: > 0 })
        {
            string signature = string.Join('\n', files);
            if (signature != lastFilesSignature)
            {
                lastFilesSignature = signature;
                lastText = null;
                FilesChanged?.Invoke(files);
            }

            return true;
        }

        if (!string.IsNullOrEmpty(text) && text != lastText)
        {
            lastText = text;
            lastFilesSignature = null;
            TextChanged?.Invoke(text);
        }

        return true;
    }

    private static bool TryWriteText(string text)
    {
        try
        {
            System.Windows.Forms.Clipboard.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static bool TryWriteFiles(IReadOnlyList<string> paths)
    {
        try
        {
            var collection = new StringCollection();
            collection.AddRange(paths.ToArray());
            System.Windows.Forms.Clipboard.SetFileDropList(collection);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private void RunWithRetry(Func<bool> operation)
    {
        if (operation())
        {
            retryTimer.Stop();
            retryAction = null;
            return;
        }

        retryAction = operation;
        retryCount = 0;
        retryTimer.Stop();
        retryTimer.Start();
    }

    private void OnRetry(object? sender, EventArgs eventArgs)
    {
        if (retryAction?.Invoke() != false)
        {
            retryTimer.Stop();
            retryAction = null;
            return;
        }

        if (++retryCount >= 5)
        {
            retryTimer.Stop();
            retryAction = null;
            Error?.Invoke("Windows 剪贴板正被其他程序占用，请稍后重试。");
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        retryTimer.Stop();
        retryTimer.Dispose();
        if (Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
        }
        GC.SuppressFinalize(this);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
