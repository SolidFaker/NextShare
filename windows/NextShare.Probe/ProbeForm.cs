using System.ComponentModel;

namespace NextShare.Probe;

internal static class ProbeApplication
{
    public static int Run()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new ProbeForm());
        return 0;
    }
}

internal sealed class ProbeForm : Form
{
    private readonly GlobalHooksAdapter hooks = new();
    private readonly TextBox input = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 16) };
    private readonly Label captureLabel = new() { AutoSize = true, Text = "全局观察未启动。" };
    private readonly Label statusLabel = new() { AutoSize = true, Text = "测试输入只会发送到本窗口输入框。" };
    private readonly Button hooksButton = new() { Text = "开始全局观察", AutoSize = true };
    private readonly Button injectButton = new() { Text = "向本输入框注入 A", AutoSize = true };

    internal ProbeForm()
    {
        Text = "NextShare M0 Windows 输入探针";
        MinimumSize = new Size(700, 420);
        StartPosition = FormStartPosition.CenterScreen;

        TableLayoutPanel layout = new()
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 7
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        Label instructions = new()
        {
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            Text = "默认不安装钩子。点击“开始全局观察”后仅显示事件，不拦截输入；" +
                "关闭窗口或停止观察会卸载钩子。"
        };
        FlowLayoutPanel actions = new() { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.Add(hooksButton);
        actions.Controls.Add(injectButton);

        layout.Controls.Add(instructions);
        layout.Controls.Add(input);
        layout.Controls.Add(actions);
        layout.Controls.Add(captureLabel);
        layout.Controls.Add(statusLabel);
        Controls.Add(layout);

        hooksButton.Click += OnHooksButtonClick;
        injectButton.Click += OnInjectButtonClick;
        hooks.InputObserved += OnInputObserved;
        FormClosed += (_, _) => hooks.Dispose();
    }

    private void OnHooksButtonClick(object? sender, EventArgs eventArgs)
    {
        try
        {
            if (hooks.IsRunning)
            {
                hooks.Stop();
                hooksButton.Text = "开始全局观察";
                captureLabel.Text = "全局观察已停止。";
            }
            else
            {
                hooks.Start();
                hooksButton.Text = "停止全局观察";
                captureLabel.Text = "正在观察物理键鼠事件；注入事件会被过滤。";
            }
        }
        catch (Win32Exception exception)
        {
            statusLabel.Text = $"钩子操作失败：{exception.Message}";
        }
    }

    private void OnInjectButtonClick(object? sender, EventArgs eventArgs)
    {
        try
        {
            input.Focus();
            NativeInput.InjectKey(Keys.A, false);
            NativeInput.InjectKey(Keys.A, true);
            statusLabel.Text = "已调用 SendInput 注入 A 的按下和抬起。";
        }
        catch (Win32Exception exception)
        {
            statusLabel.Text = $"注入失败：{exception.Message}";
        }
    }

    private void OnInputObserved(ProbeInputEvent inputEvent)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(() => OnInputObserved(inputEvent));
            return;
        }

        captureLabel.Text = inputEvent.Kind switch
        {
            ProbeInputKind.Keyboard => $"键盘：code={inputEvent.Code}，down={inputEvent.IsDown}",
            ProbeInputKind.MouseButton => $"鼠标按键：message={inputEvent.Code}，down={inputEvent.IsDown}",
            ProbeInputKind.MouseMove => $"鼠标移动：x={inputEvent.X}，y={inputEvent.Y}",
            ProbeInputKind.MouseWheel => $"滚轮：delta={inputEvent.WheelDelta}",
            _ => captureLabel.Text
        };
    }
}

internal sealed class GlobalHooksAdapter : IDisposable
{
    private readonly NativeInput.GlobalHooks hooks = new();

    internal GlobalHooksAdapter()
    {
        hooks.InputObserved += inputEvent => InputObserved?.Invoke(inputEvent);
    }

    internal event Action<ProbeInputEvent>? InputObserved;
    internal bool IsRunning { get; private set; }

    internal void Start()
    {
        hooks.Start();
        IsRunning = true;
    }

    internal void Stop()
    {
        hooks.Stop();
        IsRunning = false;
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
