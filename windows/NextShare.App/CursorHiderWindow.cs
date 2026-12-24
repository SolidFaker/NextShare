using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace NextShare.App;

/// <summary>
/// 远程模式下盖住桌面的透明窗口，唯一作用是让光标落在这里时不被绘制。
///
/// 为什么不用 ShowCursor / SetCursor：前者是按线程计的显示计数，
/// 后者只对「本线程拥有的窗口」生效；而远程模式下光标被钉在屏幕边缘，
/// 那里通常是别的程序的窗口，两者都改不动系统光标（实测无效）。
/// 铺一层最顶层、不接受激活的窗口，让 WM_SETCURSOR 落到我们自己身上，
/// 光标才会真的消失；鼠标消息本来就由低级钩子吞掉，不会点到这里。
/// </summary>
internal sealed class CursorHiderWindow : Window
{
    public CursorHiderWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        // 完全透明的背景在部分驱动上会被当成不参与命中的窗口，留 1/255 的不透明度更稳。
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        Cursor = Cursors.None;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        // 不抢焦点：抢走焦点会让用户当前操作的窗口失去输入。
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int style = NativeMethods.GetWindowLong(handle, NativeMethods.GwlExStyle);
        NativeMethods.SetWindowLong(handle, NativeMethods.GwlExStyle,
            style | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow);
    }
}

internal static class NativeMethods
{
    internal const int GwlExStyle = -20;
    internal const int WsExNoActivate = 0x08000000;
    internal const int WsExToolWindow = 0x00000080;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern int GetWindowLong(IntPtr window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern int SetWindowLong(IntPtr window, int index, int value);
}
