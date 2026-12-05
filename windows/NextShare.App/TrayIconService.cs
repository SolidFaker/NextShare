using System.Drawing;
using System.Windows.Forms;

namespace NextShare.App;

internal sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon trayIcon = new();
    private bool backgroundHintShown;

    internal TrayIconService(Action showWindow, Action exitApplication)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示 NextShare", null, (_, _) => showWindow());
        menu.Items.Add("退出", null, (_, _) => exitApplication());
        trayIcon.Icon = ResolveIcon();
        trayIcon.Text = "NextShare 键鼠共享";
        trayIcon.ContextMenuStrip = menu;
        trayIcon.DoubleClick += (_, _) => showWindow();
        trayIcon.Visible = true;
    }

    /// <summary>优先使用可执行文件自带的图标（csproj 的 ApplicationIcon），失败再退回系统图标。</summary>
    private static Icon ResolveIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch (Exception)
        {
            return SystemIcons.Application;
        }
    }

    internal void ShowBackgroundHint()
    {
        if (backgroundHintShown)
        {
            return;
        }

        backgroundHintShown = true;
        trayIcon.BalloonTipTitle = "NextShare 仍在运行";
        trayIcon.BalloonTipText = "窗口已隐藏到托盘，配对服务保持当前状态。双击图标恢复窗口。";
        trayIcon.BalloonTipIcon = ToolTipIcon.Info;
        trayIcon.ShowBalloonTip(3000);
    }

    public void Dispose()
    {
        trayIcon.Visible = false;
        trayIcon.ContextMenuStrip?.Dispose();
        trayIcon.Dispose();
    }
}
