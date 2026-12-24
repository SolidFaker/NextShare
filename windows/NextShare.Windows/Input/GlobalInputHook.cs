using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NextShare.Windows.Input;

public enum RemoteInputKind
{
    Keyboard,
    MouseMove,
    MouseButton,
    MouseWheel
}

public sealed record RemoteInputEvent(
    RemoteInputKind Kind,
    int HidKey,
    int Action,
    int Button,
    double DeltaX,
    double DeltaY);

public enum HarmonyEdge
{
    Left,
    Right,
    Top,
    Bottom
}

public sealed class GlobalInputHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint VK_H = 0x48;
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12;

    private readonly HookProc keyboardCallback;
    private readonly HookProc mouseCallback;
    private IntPtr keyboardHook;
    private IntPtr mouseHook;
    /// <summary>锚点距屏幕边缘的余量：太小会有一个方向推不动，太大会看出光标没贴边。</summary>
    private const int AnchorMargin = 24;

    private int anchorX;
    private int anchorY;
    private int lastX;
    private int lastY;
    private double virtualX;
    private double virtualY;
    private long boundaryNotBefore;
    private System.Drawing.Rectangle remoteBounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
        ?? new System.Drawing.Rectangle(0, 0, 1, 1);
    /// <summary>移动帧的合并窗口：高回报率鼠标每秒可产生上千条移动，逐条上发会把链路压垮。</summary>
    private const int MoveFlushIntervalMs = 8;
    private const int MoveFlushIdlePeriodMs = 10;
    private readonly object moveSync = new();
    private double pendingMoveX;
    private double pendingMoveY;
    private long lastMoveFlushAt;
    private System.Threading.Timer? moveFlushTimer;

    public HarmonyEdge HarmonyEdge { get; set; } = HarmonyEdge.Right;

    /// <summary>本次穿越落在共边范围内的相对位置，用来把光标放到对端屏幕的对应高度。</summary>
    public (double X, double Y) LastEntryRatio { get; private set; } = (0.5, 0.5);

    private SpanRange remoteSpan;

    public GlobalInputHook()
    {
        keyboardCallback = KeyboardCallback;
        mouseCallback = MouseCallback;
    }

    public bool RemoteMode { get; private set; }
    public bool IsRunning => keyboardHook != IntPtr.Zero || mouseHook != IntPtr.Zero;

    public event Action? ToggleRequested;
    public event Action? EmergencyStopRequested;
    public event Action<RemoteInputEvent>? InputCaptured;
    public event Action<bool>? BoundarySwitchRequested;

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        IntPtr module = GetModuleHandle(null);
        keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, keyboardCallback, module, 0);
        if (keyboardHook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Keyboard hook installation failed.");
        }

        mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseCallback, module, 0);
        if (mouseHook == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            UnhookWindowsHookEx(keyboardHook);
            keyboardHook = IntPtr.Zero;
            throw new Win32Exception(error, "Mouse hook installation failed.");
        }
    }

    public void ConfigureRemoteScreen(HarmonyEdge edge, System.Drawing.Rectangle bounds, SpanRange span)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bounds));
        }

        HarmonyEdge = edge;
        remoteBounds = bounds;
        // 只有共边的那一段才是物理上走得通的通道；整条边留作兜底。
        remoteSpan = edge is HarmonyEdge.Right or HarmonyEdge.Left
            ? (span.Start <= 0 && span.End <= 0 ? SpanRange.Whole(bounds) : span)
            : (span.Start <= 0 && span.End <= 0 ? SpanRange.WholeX(bounds) : span);
    }

    public void SetRemoteMode(bool enabled, bool restoreEdge = false)
    {
        RemoteMode = enabled;
        boundaryNotBefore = Environment.TickCount64 + 600;
        if (!enabled)
        {
            // 退出前把最后一点位移发出去，否则光标会停在差几像素的位置。
            FlushPendingMove(force: true);
            StopMoveFlushTimer();
            if (restoreEdge)
            {
                var point = RemoteBoundary.RestorePoint(HarmonyEdge, remoteBounds, remoteSpan, virtualX, virtualY);
                SetCursorPos(point.X, point.Y);
            }

            return;
        }

        StartMoveFlushTimer();

        // 以穿越点为基准，而不是屏幕正中：
        // 光标停在用户穿出去的那个边缘，进入和返回都符合"从边界穿过去/穿回来"的直觉。
        int entryX = remoteBounds.Left + remoteBounds.Width / 2;
        int entryY = remoteBounds.Top + remoteBounds.Height / 2;
        if (GetCursorPos(out POINT current))
        {
            entryX = current.X;
            entryY = current.Y;
        }

        // 纵向/横向先夹进共边区间，光标才不会被锚到"没有屏幕"的那一段上。
        if (HarmonyEdge is HarmonyEdge.Left or HarmonyEdge.Right)
        {
            entryY = remoteSpan.Clamp(entryY);
        }
        else
        {
            entryX = remoteSpan.Clamp(entryX);
        }

        LastEntryRatio = RemoteBoundary.EntryRatio(HarmonyEdge, remoteSpan, entryX, entryY);

        // 留一点余量：锚点贴着边界时，朝外的一个方向仍要能产生位移。
        anchorX = Math.Clamp(entryX, remoteBounds.Left + AnchorMargin,
            remoteBounds.Right - 1 - AnchorMargin);
        anchorY = Math.Clamp(entryY, remoteBounds.Top + AnchorMargin,
            remoteBounds.Bottom - 1 - AnchorMargin);
        lastX = anchorX;
        lastY = anchorY;
        virtualX = HarmonyEdge switch
        {
            HarmonyEdge.Right => remoteBounds.Left,
            HarmonyEdge.Left => remoteBounds.Right - 1,
            _ => anchorX
        };
        virtualY = HarmonyEdge switch
        {
            HarmonyEdge.Bottom => remoteBounds.Top,
            HarmonyEdge.Top => remoteBounds.Bottom - 1,
            // 左右穿越时纵向从穿越点起算，返回才能回到同一个高度。
            _ => anchorY
        };
        SetCursorPos(anchorX, anchorY);
    }

    /// <summary>
    /// 把系统光标置空/恢复。必须在界面线程调用，并且调用时「光标下的窗口」属于本进程
    /// （见 CursorHiderWindow）——SetCursor 只对本线程拥有的窗口生效，
    /// 这正是直接调 ShowCursor/SetCursor 在后台程序里无效的原因。
    /// </summary>
    public static void ApplyBlankCursor(bool blank)
    {
        if (blank)
        {
            SetCursor(IntPtr.Zero);
            return;
        }

        SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)ArrowCursorResource));
    }

    private const int ArrowCursorResource = 32512;

    public void Stop()
    {
        RemoteMode = false;
        // 退出时必须把系统光标放回来，否则程序退出后桌面上会看不到指针。
        StopMoveFlushTimer();
        if (keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(keyboardHook);
            keyboardHook = IntPtr.Zero;
        }

        if (mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(mouseHook);
            mouseHook = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0)
        {
            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        KBDLLHOOKSTRUCT data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        if ((data.flags & LLKHF_INJECTED) != 0)
        {
            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        int message = wParam.ToInt32();
        if (message is not (WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP))
        {
            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        bool isDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
        if (isDown && data.vkCode == VK_H && HasControlAndAlt())
        {
            ToggleRequested?.Invoke();
            return (IntPtr)1;
        }

        if (isDown && data.vkCode == VK_ESCAPE && HasControlAndAlt())
        {
            EmergencyStopRequested?.Invoke();
            return (IntPtr)1;
        }

        if (!RemoteMode)
        {
            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        if (HidKeyMap.TryGetHidKey(data.vkCode, (data.flags & 0x01) != 0, out int hidKey))
        {
            InputCaptured?.Invoke(new RemoteInputEvent(RemoteInputKind.Keyboard, hidKey,
                isDown ? 1 : 2, 0, 0, 0));
        }
        else
        {
            // 查表失败说明这个键当前没有映射；不再静默吞掉，交给系统按本地行为处理。
            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        return (IntPtr)1;
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0)
        {
            return CallNextHookEx(mouseHook, code, wParam, lParam);
        }

        MSLLHOOKSTRUCT data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        if ((data.flags & LLMHF_INJECTED) != 0)
        {
            return CallNextHookEx(mouseHook, code, wParam, lParam);
        }

        int message = wParam.ToInt32();
        if (!RemoteMode)
        {
            if (message == WM_MOUSEMOVE)
            {
                var bounds = System.Windows.Forms.Screen.FromPoint(
                    new System.Drawing.Point(data.point.X, data.point.Y)).Bounds;
                bool entered = Environment.TickCount64 >= boundaryNotBefore && RemoteBoundary.IsEntry(
                    HarmonyEdge, bounds, remoteSpan, data.point.X, data.point.Y, lastX, lastY);
                lastX = data.point.X;
                lastY = data.point.Y;
                if (entered)
                {
                    remoteBounds = bounds;
                    BoundarySwitchRequested?.Invoke(true);
                }
            }

            return CallNextHookEx(mouseHook, code, wParam, lParam);
        }

        if (message == WM_MOUSEMOVE)
        {
            double deltaX = data.point.X - lastX;
            double deltaY = data.point.Y - lastY;
            SetCursorPos(anchorX, anchorY);
            lastX = anchorX;
            lastY = anchorY;
            virtualX += deltaX;
            virtualY += deltaY;
            bool exited = Environment.TickCount64 >= boundaryNotBefore && RemoteBoundary.IsExit(
                HarmonyEdge, remoteBounds, remoteSpan, virtualX, virtualY, deltaX, deltaY);
            if (exited)
            {
                BoundarySwitchRequested?.Invoke(false);
                return (IntPtr)1;
            }

            if (deltaX != 0 || deltaY != 0)
            {
                lock (moveSync)
                {
                    pendingMoveX += deltaX;
                    pendingMoveY += deltaY;
                }

                FlushPendingMove(force: false);
            }

            return (IntPtr)1;
        }

        // 滚轮与按键依赖光标位置，先把攒着的位移发出去，保证顺序不乱。
        FlushPendingMove(force: true);

        int wheelDelta = (short)((data.mouseData >> 16) & 0xFFFF);
        if (message is WM_MOUSEWHEEL or WM_MOUSEHWHEEL)
        {
            InputCaptured?.Invoke(new RemoteInputEvent(RemoteInputKind.MouseWheel, 0, 0, 0,
                message == WM_MOUSEHWHEEL ? wheelDelta : 0,
                message == WM_MOUSEWHEEL ? wheelDelta : 0));
            return (IntPtr)1;
        }

        int button = message switch
        {
            WM_LBUTTONDOWN or WM_LBUTTONUP => 1,
            WM_RBUTTONDOWN or WM_RBUTTONUP => 2,
            WM_MBUTTONDOWN or WM_MBUTTONUP => 3,
            WM_XBUTTONDOWN or WM_XBUTTONUP => wheelDelta == 1 ? 4 : 5,
            _ => 0
        };
        if (button != 0)
        {
            bool isDown = message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN;
            InputCaptured?.Invoke(new RemoteInputEvent(RemoteInputKind.MouseButton, 0,
                isDown ? 1 : 2, button, 0, 0));
        }

        return (IntPtr)1;
    }

    /// <summary>
    /// 把攒下来的位移合并成一帧发出去。
    /// force=false 时受 <see cref="MoveFlushIntervalMs"/> 节流，用于连续移动时限流到约 125 Hz；
    /// force=true 用于按键/滚轮前补发与退出时收尾。
    /// </summary>
    private void FlushPendingMove(bool force)
    {
        double deltaX;
        double deltaY;
        lock (moveSync)
        {
            if (pendingMoveX == 0 && pendingMoveY == 0)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (!force && now - lastMoveFlushAt < MoveFlushIntervalMs)
            {
                return;
            }

            deltaX = pendingMoveX;
            deltaY = pendingMoveY;
            pendingMoveX = 0;
            pendingMoveY = 0;
            lastMoveFlushAt = now;
        }

        InputCaptured?.Invoke(new RemoteInputEvent(RemoteInputKind.MouseMove, 0, 0, 0, deltaX, deltaY));
    }

    /// <summary>兜底：手停下后剩下的那点位移不能一直压在缓冲区里。</summary>
    private void StartMoveFlushTimer()
    {
        if (moveFlushTimer is not null)
        {
            return;
        }

        moveFlushTimer = new System.Threading.Timer(_ => FlushPendingMove(force: true), null,
            MoveFlushIdlePeriodMs, MoveFlushIdlePeriodMs);
    }

    private void StopMoveFlushTimer()
    {
        moveFlushTimer?.Dispose();
        moveFlushTimer = null;
    }

    private static bool HasControlAndAlt()
    {
        return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 && (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
}

[StructLayout(LayoutKind.Sequential)]
internal struct KBDLLHOOKSTRUCT
{
    internal uint vkCode;
    internal uint scanCode;
    internal uint flags;
    internal uint time;
    internal UIntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MSLLHOOKSTRUCT
{
    internal POINT point;
    internal uint mouseData;
    internal uint flags;
    internal uint time;
    internal UIntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct POINT
{
    internal int X;
    internal int Y;
}
