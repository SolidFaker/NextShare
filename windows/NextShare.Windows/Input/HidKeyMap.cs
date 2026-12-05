using System.Windows.Forms;

namespace NextShare.Windows.Input;

public readonly record struct WindowsKey(ushort VirtualKey, bool IsExtended);

public static class HidKeyMap
{
    private const uint ExtendedFlag = 0x00010000;
    private static readonly Dictionary<uint, int> Capture = new();
    private static readonly Dictionary<int, WindowsKey> Injection = new();

    static HidKeyMap()
    {
        for (int index = 0; index < 26; index++)
        {
            Add(4 + index, (uint)(Keys.A + index));
        }

        for (int index = 0; index < 9; index++)
        {
            Add(30 + index, (uint)(Keys.D1 + index));
        }

        Add(39, (uint)Keys.D0);
        for (int index = 0; index < 12; index++)
        {
            Add(58 + index, (uint)(Keys.F1 + index));
        }

        for (int index = 0; index < 10; index++)
        {
            Add(89 + index, (uint)(Keys.NumPad1 + index));
        }

        Add(98, (uint)Keys.NumPad0);
        Add(40, (uint)Keys.Enter);
        Add(88, (uint)Keys.Enter, true);
        Add(41, (uint)Keys.Escape);
        Add(42, (uint)Keys.Back);
        Add(43, (uint)Keys.Tab);
        Add(44, (uint)Keys.Space);
        Add(45, (uint)Keys.OemMinus);
        Add(46, (uint)Keys.Oemplus);
        Add(47, (uint)Keys.OemOpenBrackets);
        Add(48, (uint)Keys.OemCloseBrackets);
        Add(49, (uint)Keys.OemPipe);
        Add(51, (uint)Keys.OemSemicolon);
        Add(52, (uint)Keys.OemQuotes);
        Add(53, (uint)Keys.Oemtilde);
        Add(54, (uint)Keys.Oemcomma);
        Add(55, (uint)Keys.OemPeriod);
        Add(56, (uint)Keys.OemQuestion);
        Add(57, (uint)Keys.CapsLock);
        Add(70, (uint)Keys.PrintScreen);
        Add(71, (uint)Keys.Scroll);
        Add(72, (uint)Keys.Pause);

        // 以下按键在 Windows 上使用 E0 扩展扫描码。捕获时低级键盘钩子会把
        // LLKHF_EXTENDED 置位、注入时必须带 KEYEVENTF_EXTENDEDKEY，否则会落到
        // 小键盘数字（NumLock 亮起时）或与左侧修饰键混淆。因此必须登记在
        // 扩展槽位上，否则捕获查不到、注入也发不出正确的键。
        Add(73, (uint)Keys.Insert, true);
        Add(74, (uint)Keys.Home, true);
        Add(75, (uint)Keys.PageUp, true);
        Add(76, (uint)Keys.Delete, true);
        Add(77, (uint)Keys.End, true);
        Add(78, (uint)Keys.PageDown, true);
        Add(79, (uint)Keys.Left, true);
        Add(80, (uint)Keys.Right, true);
        Add(81, (uint)Keys.Down, true);
        Add(82, (uint)Keys.Up, true);
        Add(83, (uint)Keys.NumLock, true);
        Add(84, (uint)Keys.Divide, true);
        Add(85, (uint)Keys.Multiply);
        Add(86, (uint)Keys.Subtract);
        Add(87, (uint)Keys.Add);
        Add(99, (uint)Keys.Decimal);
        Add(101, (uint)Keys.Apps, true);
        Add(224, (uint)Keys.LControlKey);
        Add(225, (uint)Keys.LShiftKey);
        Add(226, (uint)Keys.LMenu);
        Add(227, (uint)Keys.LWin, true);
        Add(228, (uint)Keys.RControlKey, true);
        Add(229, (uint)Keys.RShiftKey);
        Add(230, (uint)Keys.RMenu, true);
        Add(231, (uint)Keys.RWin, true);
    }

    public static bool TryGetHidKey(uint virtualKey, bool extended, out int hidKey)
    {
        // 优先按扩展标志精确查表。
        if (Capture.TryGetValue(virtualKey | (extended ? ExtendedFlag : 0), out hidKey))
        {
            return true;
        }

        // 不同键盘/驱动对个别按键的扩展标志上报并不一致（例如 PrintScreen 走的是
        // E0 2A E0 37 两段 make code）。退回不带标志的槽位，避免整键被静默吞掉。
        if (Capture.TryGetValue(virtualKey, out hidKey))
        {
            return true;
        }

        // 最后再试一次扩展槽位：小键盘在 NumLock 关闭时会发出**不带扩展标志**的
        // 方向键/Home/End 等 VK（0x21-0x28），而表里只登记了扩展槽位。
        // 不回退的话这些键会被钩子当成未映射直接吞掉。
        return Capture.TryGetValue(virtualKey | ExtendedFlag, out hidKey);
    }

    public static bool TryGetWindowsKey(int hidKey, out WindowsKey windowsKey)
    {
        return Injection.TryGetValue(hidKey, out windowsKey);
    }

    private static void Add(int hidKey, uint virtualKey, bool extended = false)
    {
        Capture[virtualKey | (extended ? ExtendedFlag : 0)] = hidKey;
        Injection[hidKey] = new WindowsKey((ushort)virtualKey, extended);
    }
}
