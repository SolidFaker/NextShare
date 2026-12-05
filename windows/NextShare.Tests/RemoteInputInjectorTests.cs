using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NextShare.Windows.Input;

[TestClass]
public sealed class RemoteInputInjectorTests
{
    [TestMethod]
    public void KeyboardInjectionIsObservedAndReleaseClearsIt()
    {
        using var hook = new InputHookProbe();
        var injector = new RemoteInputInjector();
        Assert.AreEqual(0, injector.InjectKey(4, 1));
        Assert.AreEqual(1, injector.PressedKeyCount);
        Assert.AreEqual(0, injector.ReleaseAll());
        Assert.AreEqual(0, injector.PressedKeyCount);
        hook.PumpMessages();
        CollectionAssert.Contains(hook.Events, "key:65:down");
        CollectionAssert.Contains(hook.Events, "key:65:up");
    }

    [TestMethod]
    public void MouseButtonInjectionIsObservedAndReleaseClearsIt()
    {
        using var hook = new InputHookProbe();
        var injector = new RemoteInputInjector();
        Assert.AreEqual(0, injector.InjectMouseButton(1, 1));
        Assert.AreEqual(1, injector.PressedMouseButtonCount);
        Assert.AreEqual(0, injector.ReleaseAll());
        Assert.AreEqual(0, injector.PressedMouseButtonCount);
        hook.PumpMessages();
        CollectionAssert.Contains(hook.Events, "mouse-left:down");
        CollectionAssert.Contains(hook.Events, "mouse-left:up");
    }
}

internal sealed class InputHookProbe : IDisposable
{
    private readonly List<string> events = [];
    private readonly HookProc keyboardCallback;
    private readonly HookProc mouseCallback;
    private IntPtr keyboardHook;
    private IntPtr mouseHook;

    internal InputHookProbe()
    {
        keyboardCallback = KeyboardCallback;
        mouseCallback = MouseCallback;
        IntPtr module = GetModuleHandle(null);
        keyboardHook = SetWindowsHookEx(13, keyboardCallback, module, 0);
        if (keyboardHook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        mouseHook = SetWindowsHookEx(14, mouseCallback, module, 0);
        if (mouseHook == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            UnhookWindowsHookEx(keyboardHook);
            keyboardHook = IntPtr.Zero;
            throw new Win32Exception(error);
        }
    }

    internal List<string> Events => events;

    internal void PumpMessages()
    {
        for (int index = 0; index < 40; index++)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    public void Dispose()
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

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            KeyboardData data = Marshal.PtrToStructure<KeyboardData>(lParam);
            if (data.VirtualKey == 0x41)
            {
                events.Add(wParam.ToInt32() is 0x0100 or 0x0104 ? "key:65:down" : "key:65:up");
            }
        }
        return CallNextHookEx(keyboardHook, code, wParam, lParam);
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int message = wParam.ToInt32();
            if (message == 0x0201)
            {
                events.Add("mouse-left:down");
            }
            else if (message == 0x0202)
            {
                events.Add("mouse-left:up");
            }
        }
        return CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
