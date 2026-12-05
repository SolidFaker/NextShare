using System.ComponentModel;

namespace NextShare.Probe;

internal static class SelfTests
{
    public static int Run()
    {
        try
        {
            INPUT down = NativeInput.CreateKeyInput(Keys.A, false);
            INPUT up = NativeInput.CreateKeyInput(Keys.A, true);
            Assert(down.type == NativeInput.INPUT_KEYBOARD, "Keyboard input type");
            Assert(down.U.ki.wVk == (ushort)Keys.A, "Virtual-key mapping");
            Assert((down.U.ki.dwFlags & NativeInput.KEYEVENTF_KEYUP) == 0, "Key-down flags");
            Assert((up.U.ki.dwFlags & NativeInput.KEYEVENTF_KEYUP) != 0, "Key-up flags");
            Assert(NativeInput.IsInjected(NativeInput.LLKHF_INJECTED), "Injected-event filtering");
            Assert(!NativeInput.IsInjected(0), "Physical-event passthrough");
            Console.WriteLine("PASS: 6 input probe self-tests. No hooks were installed and no input was injected.");
            return 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            Console.Error.WriteLine($"FAIL: {exception.Message}");
            return 1;
        }
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition)
        {
            throw new InvalidOperationException(name);
        }
    }
}
