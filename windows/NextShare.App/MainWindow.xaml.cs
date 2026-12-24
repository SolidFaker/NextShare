using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using NextShare.Core.Networking;
using NextShare.Core.Protocol;
using NextShare.Core.Security;
using NextShare.HuaweiShare;
using NextShare.Windows.Clipboard;
using NextShare.Windows.Input;
using NextShare.Windows.Layout;

namespace NextShare.App;

public partial class MainWindow : Window
{
    private readonly PairingServer server = new();
    private readonly GlobalInputHook inputHook = new();
    private readonly RemoteInputInjector harmonyInputInjector = new();
    private readonly ScreenLayoutService layoutService = new();
    private readonly ClipboardMonitor clipboardMonitor = new();
    private readonly List<ScreenLayoutItem> layoutItems = [];
    private readonly TrayIconService trayIcon;
    private VirtualFileClipboard? virtualClipboard;
    private HuaweiSettings? huaweiSettings;
    private HuaweiShareService? huaweiService;
    private HuaweiIdentity? huaweiIdentity;
    private CursorHiderWindow? cursorHider;
    private bool huaweiReady;
    private bool exitRequested;
    private bool cleanupStarted;
    private bool remoteMode;
    private bool hasClient;

    public MainWindow()
    {
        InitializeComponent();
        HostBox.Text = EphemeralServerCertificate.GetLocalIPv4Addresses().FirstOrDefault()?.ToString()
            ?? "127.0.0.1";
        PortBox.Text = PairingServer.DefaultPort.ToString();
        UpdatePin();
        UpdateConnectionVisuals(false);
        server.StatusChanged += OnServerStatusChanged;
        server.InputAcknowledged += OnInputAcknowledged;
        server.ConnectionChanged += OnConnectionChanged;
        server.DisplayInfoReceived += OnDisplayInfoReceived;
        server.ClipboardReceived += OnClipboardReceived;
        server.FilesAnnounced += OnFilesAnnounced;
        server.FileTransferProgress += OnFileTransferProgress;
        server.RemoteInputReceived += OnHarmonyInput;
        clipboardMonitor.TextChanged += OnClipboardTextChanged;
        clipboardMonitor.FilesChanged += OnClipboardFilesChanged;
        clipboardMonitor.Error += message => Dispatcher.BeginInvoke(() => ShowHint(message));
        inputHook.ToggleRequested += () => Dispatcher.BeginInvoke(ToggleRemoteMode);
        inputHook.EmergencyStopRequested += () => Dispatcher.BeginInvoke(() => StopRemoteMode("已紧急释放。"));
        inputHook.InputCaptured += OnInputCaptured;
        inputHook.BoundarySwitchRequested += enable => Dispatcher.BeginInvoke(() => OnBoundarySwitch(enable));
        LayoutCanvas.LayoutChanged += ApplyLayout;
        LayoutCanvas.DragHintChanged += OnLayoutDragHintChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        inputHook.Start();
        RefreshLayout();
        ApplyLayout();
        trayIcon = new TrayIconService(RestoreFromTray, ExitFromTray);
        InitializeHuaweiShare();
    }

    /// <summary>
    /// 华为分享是 NextShare 的一个附加接收通道：手机系统自带的分享面板直接发现这台电脑。
    /// 它和配对后的键鼠/剪贴板互不依赖，可以单独开关。
    /// </summary>
    private void InitializeHuaweiShare()
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NextShare");
        huaweiSettings = new HuaweiSettings(directory).Load();
        HuaweiSavePathText.Text = huaweiSettings.EffectiveReceiveDirectory();
        huaweiReady = true;
        HuaweiShareToggle.IsChecked = huaweiSettings.Enabled;
        HuaweiStatusText.Text = huaweiSettings.Enabled ? "正在启动…" : "未开启。";
    }

    private void OnHuaweiShareChanged(object sender, RoutedEventArgs eventArgs)
    {
        if (!huaweiReady || huaweiSettings is null)
        {
            return;
        }

        bool enabled = HuaweiShareToggle.IsChecked == true;
        if (enabled)
        {
            StartHuaweiShare();
        }
        else
        {
            StopHuaweiShare();
            HuaweiStatusText.Text = "未开启。";
        }

        huaweiSettings.Enabled = enabled;
        huaweiSettings.Save();
    }

    private void StartHuaweiShare()
    {
        if (huaweiService is not null || huaweiSettings is null)
        {
            return;
        }

        try
        {
            string address = EphemeralServerCertificate.GetLocalIPv4Addresses().FirstOrDefault()?.ToString()
                ?? "127.0.0.1";
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NextShare");
            huaweiIdentity = HuaweiIdentity.Load(Path.Combine(directory, "huawei"));
            huaweiService = new HuaweiShareService(huaweiIdentity, address, Environment.MachineName)
            {
                ReceiveDirectory = huaweiSettings.EffectiveReceiveDirectory()
            };
            huaweiService.StatusChanged += message =>
                Dispatcher.BeginInvoke(() => HuaweiStatusText.Text = message);
            huaweiService.TransferProgress += (done, total) =>
                Dispatcher.BeginInvoke(() =>
                {
                    int percent = total <= 0 ? 0 : (int)Math.Clamp(done * 100 / total, 0, 100);
                    HuaweiStatusText.Text = $"正在接收 {percent}%（{done / 1024 / 1024} / {total / 1024 / 1024} MB）…";
                });
            huaweiService.FilesReceived += files => Dispatcher.BeginInvoke(() =>
                HuaweiStatusText.Text = $"已接收 {files.Count} 个文件到 {huaweiSettings.EffectiveReceiveDirectory()}。");
            huaweiService.Start();
        }
        catch (Exception exception)
        {
            StopHuaweiShare();
            HuaweiStatusText.Text = $"华为分享开启失败：{exception.Message}";
            // 起不来就把开关退回，避免界面写着「已开启」而实际上没有服务在跑。
            huaweiReady = false;
            HuaweiShareToggle.IsChecked = false;
            huaweiReady = true;
            huaweiSettings.Enabled = false;
            huaweiSettings.Save();
        }
    }

    private void StopHuaweiShare()
    {
        huaweiService?.Dispose();
        huaweiService = null;
        huaweiIdentity?.Dispose();
        huaweiIdentity = null;
    }

    /// <summary>远程模式下盖一层透明窗口，让 Windows 光标不再显示。</summary>
    private void ShowCursorHider()
    {
        try
        {
            cursorHider ??= new CursorHiderWindow();
            if (!cursorHider.IsVisible)
            {
                cursorHider.Show();
            }

            // 盖上去还不够：移动消息被钩子吞掉，系统不会再发 WM_SETCURSOR，
            // 所以要在窗口就位后主动把光标置空（此时光标下的窗口已经属于本进程）。
            GlobalInputHook.ApplyBlankCursor(true);
        }
        catch (Exception)
        {
            // 盖不上最多是光标多留一会儿，不该影响控制。
        }
    }

    private void HideCursorHider()
    {
        try
        {
            if (cursorHider is { IsVisible: true })
            {
                cursorHider.Hide();
            }
        }
        catch (Exception)
        {
            // 关闭阶段的异常忽略。
        }
    }

    private void OnHuaweiSavePathClick(object sender, RoutedEventArgs eventArgs)
    {
        if (huaweiSettings is null)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择华为分享的接收目录",
            InitialDirectory = huaweiSettings.EffectiveReceiveDirectory()
        };
        if (dialog.ShowDialog(this) != true ||
            string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        huaweiSettings.ReceiveDirectory = dialog.FolderName;
        huaweiSettings.Save();
        HuaweiSavePathText.Text = huaweiSettings.EffectiveReceiveDirectory();
        if (huaweiService is not null)
        {
            huaweiService.ReceiveDirectory = huaweiSettings.EffectiveReceiveDirectory();
            HuaweiStatusText.Text = $"接收目录已改为 {huaweiSettings.EffectiveReceiveDirectory()}。";
        }
    }

    /// <summary>提示行为空时整块收起，避免在卡片里留出一行空白。</summary>
    private void ShowHint(string message)
    {
        HintText.Text = message;
        HintText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 配对即代表要控制，所以未连接时卡片展示 PIN、已连接时展示控制入口，
    /// 不在界面上把它们当成两件事。
    /// </summary>
    private void UpdateConnectionVisuals(bool connected)
    {
        PairingPanel.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        ControlPanel.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        ConnectionBadgeText.Text = connected ? "已连接" : "未连接";
        ConnectionBadge.Background = new SolidColorBrush(connected
            ? Color.FromRgb(0xE6, 0xF6, 0xEF)
            : Color.FromRgb(0xEE, 0xF1, 0xF5));
        ConnectionBadgeText.Foreground = new SolidColorBrush(connected
            ? Color.FromRgb(0x1F, 0x9D, 0x6B)
            : Color.FromRgb(0x6A, 0x72, 0x80));
    }

    private void UpdatePin()
    {
        PinText.Text = server.PinCode;
        PinExpiryText.Text = $"PIN 有效期至 {server.PinExpiresAt.ToLocalTime():HH:mm:ss}；配对失败 5 次后锁定。";
    }


    private void OnStartClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            if (!int.TryParse(PortBox.Text, out int port) || port is < 1 or > 65535)
            {
                StatusText.Text = "端口必须是 1 到 65535 之间的整数。";
                return;
            }

            server.Start(port);
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            HostBox.IsEnabled = false;
            PortBox.IsEnabled = false;
        }
        catch (Exception exception)
        {
            StatusText.Text = $"启动失败：{exception.Message}";
        }
    }

    private async void OnStopClick(object sender, RoutedEventArgs eventArgs)
    {
        StopButton.IsEnabled = false;
        await StopRemoteMode("本地模式：服务已停止。");
        await server.StopAsync();
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        HostBox.IsEnabled = true;
        PortBox.IsEnabled = true;
    }

    private void OnCopyClick(object sender, RoutedEventArgs eventArgs)
    {
        Clipboard.SetText(server.PinCode);
        ShowHint("6 位 PIN 已复制。");
    }

    private void OnRegeneratePinClick(object sender, RoutedEventArgs eventArgs)
    {
        server.RegeneratePin();
        UpdatePin();
    }

    private void OnRemoteClick(object sender, RoutedEventArgs eventArgs)
    {
        ToggleRemoteMode();
    }

    private void OnLayoutResetClick(object sender, RoutedEventArgs eventArgs)
    {
        RefreshLayout(useSavedPositions: false);
        ApplyLayout();
    }

    private void OnLayoutSaveClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            layoutService.SaveItems(layoutItems);
            ApplyLayout();
            RemoteStatusText.Text = "屏幕排列已保存，进入和返回方向已更新。";
        }
        catch (Exception exception)
        {
            RemoteStatusText.Text = $"保存屏幕排列失败：{exception.Message}";
        }
    }

    private void RefreshLayout(bool useSavedPositions = true)
    {
        layoutItems.Clear();
        layoutItems.AddRange(layoutService.GetItems(useSavedPositions));
        LayoutCanvas.SetItems(layoutItems);
    }

    /// <summary>
    /// 由虚拟屏幕排列推导穿越方向：画布是唯一来源，鼠标从鸿蒙矩形相邻的那一侧边界进出。
    /// 使用内存中的条目，因此拖动矩形后方向立即生效；「保存排列」只负责记住摆放。
    /// </summary>
    private void ApplyLayout()
    {
        var transition = layoutService.GetTransition(layoutItems);
        inputHook.ConfigureRemoteScreen(transition.Edge, transition.Bounds, transition.Span);

        bool hasRemote = layoutItems.Any(item => item.IsRemote);
        LayoutHintText.Text = hasRemote
            ? $"拖动鸿蒙矩形调整方位：靠近会吸附，压住另一块屏幕时松手可换位，Esc 取消。当前从「{EdgeLabel(transition.Edge)}」进入，反向穿越返回 Windows。" +
                "摆放合适后点「保存排列」记住。"
            : "拖动矩形调整位置，尺寸按分辨率和 PPI 等比显示。配对后显示鸿蒙屏幕。";
    }

    /// <summary>拖动途中画布给出的实时预览提示（将交换 / 将挤开 / 放到这里）。</summary>
    private void OnLayoutDragHintChanged(string? hint)
    {
        if (hint is not null)
        {
            LayoutHintText.Text = hint;
        }
        else
        {
            ApplyLayout();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs eventArgs)
    {
        if (eventArgs.Key == System.Windows.Input.Key.Escape && LayoutCanvas.CancelDrag())
        {
            eventArgs.Handled = true;
        }
    }

    private static string EdgeLabel(HarmonyEdge edge)
    {
        return edge switch
        {
            HarmonyEdge.Right => "右侧",
            HarmonyEdge.Left => "左侧",
            HarmonyEdge.Top => "上侧",
            _ => "下侧"
        };
    }

    private void OnDisplayInfoReceived(RemoteDisplayInfo info)
    {
        layoutService.SetRemoteDisplay(info);
        Dispatcher.BeginInvoke(() =>
        {
            RefreshLayout();
            ApplyLayout();
        });
    }

    private async void OnBoundarySwitch(bool enableRemote)
    {
        if (enableRemote == remoteMode || (enableRemote && !hasClient))
        {
            return;
        }

        Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} Boundary {(enableRemote ? "entry" : "return")}: " +
            $"edge={inputHook.HarmonyEdge}");
        if (enableRemote)
        {
            ToggleRemoteMode();
        }
        else
        {
            await StopRemoteMode("已通过屏幕边界返回 Windows 本地控制。", restoreEdge: true);
        }
    }

    private async void ToggleRemoteMode()
    {
        if (!remoteMode && !hasClient)
        {
            RemoteStatusText.Text = "请先完成配对，再开始控制鸿蒙。";
            return;
        }

        if (remoteMode)
        {
            await StopRemoteMode("本地模式：已停止远程控制。");
            return;
        }

        remoteMode = true;
        inputHook.SetRemoteMode(true);
        ShowCursorHider();
        var entry = inputHook.LastEntryRatio;
        _ = server.SendMouseNormalizedAsync(entry.X, entry.Y);
        RemoteButton.Content = "停止控制鸿蒙";
        RemoteStatusText.Text = "远程模式：Windows 键鼠正在控制鸿蒙。";
    }

    private async Task StopRemoteMode(string? reason = null, bool restoreEdge = false)
    {
        string localStatus = reason ?? "本地模式：已停止远程控制。";
        remoteMode = false;
        inputHook.SetRemoteMode(false, restoreEdge);
        HideCursorHider();
        RemoteButton.Content = "开始控制鸿蒙";
        RemoteButton.IsEnabled = false;
        RemoteStatusText.Text = hasClient ? $"{localStatus} 正在等待释放确认。" : localStatus;
        if (hasClient)
        {
            try
            {
                InputAcknowledgement acknowledgement = await server.SendReleaseAllAsync();
                RemoteStatusText.Text = acknowledgement.Result == 0
                    ? $"{localStatus} 释放已确认（{acknowledgement.ElapsedMs:F1} ms）。"
                    : $"{localStatus} 释放失败，鸿蒙错误码 {acknowledgement.Result}。";
            }
            catch (Exception exception)
            {
                RemoteStatusText.Text = $"{localStatus} 释放未确认：{exception.Message}";
            }
        }
        RemoteButton.IsEnabled = hasClient;
    }

    private async void OnInputCaptured(RemoteInputEvent inputEvent)
    {
        try
        {
            switch (inputEvent.Kind)
            {
                case RemoteInputKind.Keyboard:
                    await server.SendKeyAsync(inputEvent.HidKey, inputEvent.Action);
                    break;
                case RemoteInputKind.MouseMove:
                    // 位移是连续流，不等待回执，否则高回报率鼠标会把任务队列堆满。
                    server.QueueMouseMove(inputEvent.DeltaX, inputEvent.DeltaY);
                    break;
                case RemoteInputKind.MouseButton:
                    await server.SendMouseButtonAsync(inputEvent.Button, inputEvent.Action);
                    break;
                case RemoteInputKind.MouseWheel:
                    await server.SendMouseWheelAsync(inputEvent.DeltaX, inputEvent.DeltaY);
                    break;
            }
        }
        catch (Exception exception)
        {
            _ = Dispatcher.BeginInvoke(async () => await StopRemoteMode($"发送失败，已停止远程控制：{exception.Message}"));
        }
    }

    private int OnHarmonyInput(ProtocolMessage message)
    {
        int result;
        try
        {
            result = message.Type switch
            {
                ProtocolMessageTypes.Key => harmonyInputInjector.InjectKey(
                    message.Payload.GetProperty("keyCode").GetInt32(),
                    message.Payload.GetProperty("action").GetInt32()),
                ProtocolMessageTypes.MouseMove => harmonyInputInjector.InjectMouseMove(
                    message.Payload.GetProperty("dx").GetDouble(),
                    message.Payload.GetProperty("dy").GetDouble()),
                ProtocolMessageTypes.MouseButton => harmonyInputInjector.InjectMouseButton(
                    message.Payload.GetProperty("button").GetInt32(),
                    message.Payload.GetProperty("action").GetInt32()),
                ProtocolMessageTypes.MouseWheel => harmonyInputInjector.InjectMouseWheel(
                    message.Payload.GetProperty("deltaX").GetDouble(),
                    message.Payload.GetProperty("deltaY").GetDouble()),
                ProtocolMessageTypes.Control when
                    message.Payload.GetProperty("command").GetString() == "releaseAll" =>
                    harmonyInputInjector.ReleaseAll(),
                _ => 400
            };
        }
        catch (Exception exception)
        {
            Dispatcher.BeginInvoke(() => HarmonyInputStatusText.Text = $"Windows 注入参数错误：{exception.Message}");
            return 400;
        }

        if (inputHook.RemoteMode)
        {
            _ = Dispatcher.BeginInvoke(async () => await StopRemoteMode("已停止 Windows 控制鸿蒙，接收鸿蒙获焦输入。"));
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (result != 0)
            {
                HarmonyInputStatusText.Text = $"Windows 注入失败，错误码 {result}。";
            }
            else if (message.Type == ProtocolMessageTypes.Control)
            {
                HarmonyInputStatusText.Text = "鸿蒙端已退出控制，Windows 按键已释放：" +
                    $"键盘 {harmonyInputInjector.PressedKeyCount}，鼠标 {harmonyInputInjector.PressedMouseButtonCount}。";
            }
            else if (message.Type != ProtocolMessageTypes.MouseMove)
            {
                HarmonyInputStatusText.Text = "鸿蒙获焦窗口正在控制 Windows（仅窗口内采集）：" +
                    $"键盘 {harmonyInputInjector.PressedKeyCount}，鼠标 {harmonyInputInjector.PressedMouseButtonCount}。";
            }
        });
        return result;
    }

    private void OnServerStatusChanged(string status)
    {
        Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {status}");
        Dispatcher.BeginInvoke(() => StatusText.Text = status);
    }

    private void OnInputAcknowledged(uint eventId, int result, double elapsedMs)
    {
        if (result != 0)
        {
            Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} Input {eventId} failed with result {result}.");
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (result != 0)
            {
                RemoteStatusText.Text = $"鸿蒙注入失败，错误码 {result}。";
            }
            else if (remoteMode)
            {
                RemoteStatusText.Text = $"远程模式：注入回执 {elapsedMs:F1} ms。";
            }
        });
    }

    private void OnConnectionChanged(bool connected)
    {
        hasClient = connected;
        Dispatcher.BeginInvoke(async () =>
        {
            UpdateConnectionVisuals(connected);
            clipboardMonitor.Reset();
            virtualClipboard?.Dispose();
            virtualClipboard = null;
            if (connected && ClipboardSyncToggle.IsChecked == true)
            {
                // 只发文本：剪贴板里可能还留着上一轮收到的文件，全量发会造成来回倒腾。
                clipboardMonitor.PublishCurrentTextOnly();
            }
            RemoteButton.IsEnabled = connected;
            if (connected)
            {
                if (!remoteMode)
                {
                    RemoteButton.Content = "开始控制鸿蒙";
                    RemoteStatusText.Text = "已连接，可开始控制鸿蒙。";
                }
            }
            else
            {
                int releaseResult = harmonyInputInjector.ReleaseAll();
                HarmonyInputStatusText.Text = releaseResult == 0
                    ? "连接已断开，Windows 按键已释放。"
                    : $"连接已断开，Windows 按键释放失败：{releaseResult}。";
                await StopRemoteMode("本地模式：连接已断开。");
            }
        });
    }

    private void OnClipboardSyncChanged(object sender, RoutedEventArgs eventArgs)
    {
        if (hasClient && ClipboardSyncToggle.IsChecked == true)
        {
            clipboardMonitor.Reset();
            virtualClipboard?.Dispose();
            virtualClipboard = null;
            clipboardMonitor.PublishCurrentTextOnly();
        }
    }

    private void OnClipboardReceived(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ClipboardSyncToggle.IsChecked == true)
            {
                clipboardMonitor.ApplyRemoteText(text);
            }
        });
    }

    private async void OnClipboardTextChanged(string text)
    {
        if (!hasClient || ClipboardSyncToggle.IsChecked != true)
        {
            return;
        }

        try
        {
            await server.SendClipboardAsync(text);
            ShowHint("文本已安全发送到鸿蒙剪贴板。");
        }
        catch (Exception exception)
        {
            ShowHint($"剪贴板发送失败：{exception.Message}");
        }
    }

    /// <summary>在资源管理器里复制文件后，把文件推给对端。</summary>
    private async void OnClipboardFilesChanged(IReadOnlyList<string> paths)
    {
        if (!hasClient || ClipboardSyncToggle.IsChecked != true)
        {
            return;
        }

        try
        {
            await server.AnnounceFilesAsync(paths);
            ShowHint($"已通知对端：{paths.Count} 个文件，粘贴时才会传过去。");
        }
        catch (FileTransferException exception)
        {
            ShowHint($"文件通知失败：{exception.Reason}。");
        }
        catch (Exception exception)
        {
            ShowHint($"文件通知失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 对端声明了剪贴板文件：只在 Windows 剪贴板里放"描述"，
    /// 用户真正粘贴时资源管理器才会来要内容，那一刻才开始传输。
    /// </summary>
    private void OnFilesAnnounced(FileAnnouncement announcement)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ClipboardSyncToggle.IsChecked != true)
            {
                return;
            }

            try
            {
                // 名称里可能带相对路径（对端复制的是文件夹），交给资源管理器还原目录结构。
                VirtualFile[] files = announcement.Files
                    .Select(file => new VirtualFile(
                        VirtualFileClipboard.SanitizeRelativeName(file.Name), file.Size))
                    .ToArray();
                virtualClipboard?.Dispose();
                virtualClipboard = new VirtualFileClipboard(files, index =>
                    // 粘贴时按块向对端索取，本地不留任何副本，与文件大小无关。
                    server.OpenReceivedFile(announcement.TransferId, index,
                        announcement.Files[index].Size));
                ShowHint($"对方剪贴板里有 {files.Length} 个文件，粘贴时才开始传输。");
            }
            catch (Exception exception)
            {
                ShowHint($"注册虚拟文件失败：{exception.Message}");
            }
        });
    }

    private void OnFileTransferProgress(uint transferId, long sent, long total)
    {
        Dispatcher.BeginInvoke(() =>
        {
            int percent = total <= 0 ? 100 : (int)Math.Clamp(sent * 100 / total, 0, 100);
            ShowHint($"正在传输文件… {percent}%（{sent / 1024 / 1024} / {total / 1024 / 1024} MB）");
        });
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        exitRequested = true;
        Close();
    }

    protected override async void OnClosing(CancelEventArgs eventArgs)
    {
        if (!exitRequested)
        {
            eventArgs.Cancel = true;
            Hide();
            trayIcon.ShowBackgroundHint();
            return;
        }
        if (cleanupStarted)
        {
            eventArgs.Cancel = false;
            base.OnClosing(eventArgs);
            return;
        }

        eventArgs.Cancel = true;
        cleanupStarted = true;
        try
        {
            await StopRemoteMode("本地模式：应用已退出。");
            harmonyInputInjector.ReleaseAll();
            inputHook.Dispose();
            clipboardMonitor.Dispose();
            StopHuaweiShare();
            await server.DisposeAsync();
        }
        finally
        {
            trayIcon.Dispose();
            Application.Current.Shutdown();
        }
    }
}