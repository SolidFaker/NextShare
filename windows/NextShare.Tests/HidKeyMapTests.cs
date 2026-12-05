using System.Windows.Forms;
using NextShare.Windows.Input;

[TestClass]
public sealed class HidKeyMapTests
{
    private const int MinHidUsage = 4;
    private const int MaxHidUsage = 231;

    [TestMethod]
    public void CommonKeysMapInBothDirections()
    {
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.A, false, out int hidA));
        Assert.AreEqual(4, hidA);
        Assert.IsTrue(HidKeyMap.TryGetWindowsKey(hidA, out WindowsKey windowsA));
        Assert.AreEqual((ushort)Keys.A, windowsA.VirtualKey);
        Assert.IsFalse(windowsA.IsExtended);
    }

    [TestMethod]
    public void NumpadEnterIsDistinctFromMainEnter()
    {
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.Enter, true, out int numpadEnter));
        Assert.AreEqual(88, numpadEnter);
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.Enter, false, out int mainEnter));
        Assert.AreEqual(40, mainEnter);
    }

    [TestMethod]
    public void ExtendedKeysAreRegisteredOnExtendedSlot()
    {
        // 方向键、导航簇、右侧修饰键、Win/Apps 在 Windows 上使用 E0 扩展扫描码。
        // 捕获时低级钩子会置 LLKHF_EXTENDED，查表必须命中扩展槽位；
        // 注入时必须回填 IsExtended，否则会落到小键盘数字或左侧修饰键。
        AssertExtended(Keys.Up, 82);
        AssertExtended(Keys.Down, 81);
        AssertExtended(Keys.Left, 79);
        AssertExtended(Keys.Right, 80);
        AssertExtended(Keys.Insert, 73);
        AssertExtended(Keys.Home, 74);
        AssertExtended(Keys.PageUp, 75);
        AssertExtended(Keys.Delete, 76);
        AssertExtended(Keys.End, 77);
        AssertExtended(Keys.PageDown, 78);
        AssertExtended(Keys.NumLock, 83);
        AssertExtended(Keys.Divide, 84);
        AssertExtended(Keys.Apps, 101);
        AssertExtended(Keys.LWin, 227);
        AssertExtended(Keys.RControlKey, 228);
        AssertExtended(Keys.RMenu, 230);
        AssertExtended(Keys.RWin, 231);
    }

    [TestMethod]
    public void NonExtendedKeysKeepTheirSlot()
    {
        // 左侧修饰键、右 Shift、小键盘运算键都不带 E0 前缀。
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.LShiftKey, false, out int leftShift));
        Assert.AreEqual(225, leftShift);

        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.RShiftKey, false, out int rightShift));
        Assert.AreEqual(229, rightShift);
        Assert.IsTrue(HidKeyMap.TryGetWindowsKey(229, out WindowsKey windowsRightShift));
        Assert.AreEqual((ushort)Keys.RShiftKey, windowsRightShift.VirtualKey);
        Assert.IsFalse(windowsRightShift.IsExtended);

        // HID usage 86 是小键盘减号，不带 E0 前缀。
        Assert.IsTrue(HidKeyMap.TryGetWindowsKey(86, out WindowsKey windowsSubtract));
        Assert.AreEqual((ushort)Keys.Subtract, windowsSubtract.VirtualKey);
        Assert.IsFalse(windowsSubtract.IsExtended);
    }

    [TestMethod]
    public void CaptureFallsBackWhenExtendedFlagDiffers()
    {
        // 个别键盘/驱动对同一个键的扩展标志上报不一致，兜底查找必须仍能命中，
        // 否则该键会在远端模式下被静默吞掉。
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.RShiftKey, true, out int rightShift));
        Assert.AreEqual(229, rightShift);

        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)Keys.PrintScreen, true, out int printScreen));
        Assert.AreEqual(70, printScreen);
    }

    [TestMethod]
    public void EveryMappedUsageRoundTripsThroughBothDirections()
    {
        // HID usage -> (虚拟键, 扩展标志) -> HID usage 必须闭合，
        // 否则捕获表与注入表会静默漂移。
        int checkedUsages = 0;
        for (int usage = MinHidUsage; usage <= MaxHidUsage; usage++)
        {
            if (!HidKeyMap.TryGetWindowsKey(usage, out WindowsKey key))
            {
                continue;
            }

            checkedUsages++;
            Assert.IsTrue(
                HidKeyMap.TryGetHidKey(key.VirtualKey, key.IsExtended, out int roundTripped),
                $"HID {usage} 映射到 VK {key.VirtualKey}，但捕获表查不回来。");
            Assert.AreEqual(usage, roundTripped,
                $"HID {usage} 与 VK {key.VirtualKey} 往返后得到 HID {roundTripped}。");
        }

        Assert.IsGreaterThanOrEqualTo(100, checkedUsages, $"只验证到 {checkedUsages} 个映射，映射表疑似被破坏。");
    }

    [TestMethod]
    public void UnknownKeyIsRejected()
    {
        Assert.IsFalse(HidKeyMap.TryGetHidKey(uint.MaxValue, false, out _));
        Assert.IsFalse(HidKeyMap.TryGetWindowsKey(-1, out _));
    }

    private static void AssertExtended(Keys virtualKey, int expectedHid)
    {
        Assert.IsTrue(HidKeyMap.TryGetHidKey((uint)virtualKey, true, out int hid),
            $"{virtualKey} 应从扩展槽位命中。");
        Assert.AreEqual(expectedHid, hid, $"{virtualKey} 的 HID usage 不符。");

        Assert.IsTrue(HidKeyMap.TryGetWindowsKey(hid, out WindowsKey windows),
            $"HID {hid} 应能反查回虚拟键。");
        Assert.AreEqual((ushort)virtualKey, windows.VirtualKey);
        Assert.IsTrue(windows.IsExtended,
            $"HID {hid} 反查后必须保留扩展标志，否则注入会落到小键盘数字或左侧修饰键。");
    }
}
