using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NextShare.Probe;

internal enum ProbeInputKind
{
    Keyboard,
    MouseButton,
    MouseMove,
    MouseWheel
}

internal sealed record ProbeInputEvent(
    ProbeInputKind Kind,
    uint Code,
    bool IsDown,
    int X,
    int Y,
    int WheelDelta);

internal static class NativeInput
{
    internal const uint INPUT_KEYBOARD = 1;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint LLKHF_INJECTED = 0x00000010;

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

    internal static INPUT CreateKeyInput(Keys key, bool keyUp)
    {
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)key,
                    wScan = 0,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };
    }

    internal static void InjectKey(Keys key, bool keyUp)
    {
        INPUT[] inputs = { CreateKeyInput(key, keyUp) };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed.");
        }
    }

    internal static bool IsInjected(uint flags)
    {
        return (flags & LLKHF_INJECTED) != 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    internal sealed class GlobalHooks : IDisposable
    {
        private readonly HookProc keyboardCallback;
        private readonly HookProc mouseCallback;
        private IntPtr keyboardHook;
        private IntPtr mouseHook;

        internal GlobalHooks()
        {
            keyboardCallback = KeyboardCallback;
            mouseCallback = MouseCallback;
        }

        internal event Action<ProbeInputEvent>? InputObserved;

        internal void Start()
        {
            if (keyboardHook != IntPtr.Zero || mouseHook != IntPtr.Zero)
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

        internal void Stop()
        {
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
            if (code >= 0)
            {
                KBDLLHOOKSTRUCT data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (!IsInjected(data.flags))
                {
                    int message = wParam.ToInt32();
                    if (message is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
                    {
                        bool isDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                        InputObserved?.Invoke(new ProbeInputEvent(
                            ProbeInputKind.Keyboard, data.vkCode, isDown, 0, 0, 0));
                    }
                }
            }

            return CallNextHookEx(keyboardHook, code, wParam, lParam);
        }

        private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                MSLLHOOKSTRUCT data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if (!IsInjected(data.flags))
                {
                    int message = wParam.ToInt32();
                    int wheelDelta = (short)((data.mouseData >> 16) & 0xFFFF);
                    ProbeInputEvent? observed = message switch
                    {
                        WM_MOUSEMOVE => new ProbeInputEvent(ProbeInputKind.MouseMove, 0, false,
                            data.point.X, data.point.Y, 0),
                        WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN =>
                            new ProbeInputEvent(ProbeInputKind.MouseButton, (uint)message, true,
                                data.point.X, data.point.Y, 0),
                        WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP =>
                            new ProbeInputEvent(ProbeInputKind.MouseButton, (uint)message, false,
                                data.point.X, data.point.Y, 0),
                        WM_MOUSEWHEEL or WM_MOUSEHWHEEL => new ProbeInputEvent(ProbeInputKind.MouseWheel,
                            (uint)message, false, data.point.X, data.point.Y, wheelDelta),
                        _ => null
                    };
                    if (observed is not null)
                    {
                        InputObserved?.Invoke(observed);
                    }
                }
            }

            return CallNextHookEx(mouseHook, code, wParam, lParam);
        }
    }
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

[StructLayout(LayoutKind.Sequential)]
internal struct INPUT
{
    internal uint type;
    internal InputUnion U;
}

[StructLayout(LayoutKind.Explicit)]
internal struct InputUnion
{
    [FieldOffset(0)] internal MOUSEINPUT mi;
    [FieldOffset(0)] internal KEYBDINPUT ki;
    [FieldOffset(0)] internal HARDWAREINPUT hi;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MOUSEINPUT
{
    internal int dx;
    internal int dy;
    internal uint mouseData;
    internal uint dwFlags;
    internal uint time;
    internal UIntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct KEYBDINPUT
{
    internal ushort wVk;
    internal ushort wScan;
    internal uint dwFlags;
    internal uint time;
    internal UIntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HARDWAREINPUT
{
    internal uint uMsg;
    internal ushort wParamL;
    internal ushort wParamH;
}
