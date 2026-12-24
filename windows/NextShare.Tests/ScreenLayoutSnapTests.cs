using NextShare.Windows.Layout;

[TestClass]
public sealed class ScreenLayoutSnapTests
{
    private static ScreenLayoutItem Item(string id, double x, double y, bool remote = false,
        double widthInches = 10, double heightInches = 6)
    {
        return new ScreenLayoutItem
        {
            Id = id,
            Name = id,
            WidthPx = (int)(widthInches * 100),
            HeightPx = (int)(heightInches * 100),
            DensityDpi = 100,
            IsRemote = remote,
            X = x,
            Y = y
        };
    }

    /// <summary>靠近相邻屏幕的边时自动对齐，不用像素级地抠。</summary>
    [TestMethod]
    public void SnapsToNearbyEdge()
    {
        var left = Item("windows", 0, 0);
        var remote = Item("harmony", 10.05, 0.04, remote: true);

        var snapped = ScreenLayoutConstraint.SnapToNeighbors(remote, [left, remote], remote.X, remote.Y);

        Assert.AreEqual(10.0, snapped.X, 1e-9, "应吸到左屏的右边缘");
        Assert.AreEqual(0.0, snapped.Y, 1e-9, "应吸到上边缘对齐");
    }

    [TestMethod]
    public void KeepsPositionWhenNothingIsClose()
    {
        var left = Item("windows", 0, 0);
        var remote = Item("harmony", 30, 12, remote: true);

        var snapped = ScreenLayoutConstraint.SnapToNeighbors(remote, [left, remote], remote.X, remote.Y);

        Assert.AreEqual(30, snapped.X, 1e-9);
        Assert.AreEqual(12, snapped.Y, 1e-9);
    }

    /// <summary>
    /// 只压住 Windows 屏左边一点点：松手后鸿蒙停在落点，Windows 被挤到它右边，
    /// 而不是像以前那样整块弹回原位。
    /// </summary>
    [TestMethod]
    public void SmallOverlapPushesNeighbourAndKeepsDropPosition()
    {
        // 鸿蒙屏从 0 拖到 1：只有 1 英寸压住了 Windows 屏（10 英寸宽）的左边。
        var harmony = Item("harmony", 1, 0, remote: true);
        var windows = Item("windows", 10, 0);
        var items = new List<ScreenLayoutItem> { harmony, windows };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX: 0, startY: 0,
            deltaX: 1, deltaY: 0);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Pushed, outcome);
        Assert.AreEqual(1.0, harmony.X, 1e-9, "鸿蒙屏应留在落点，不弹回原位");
        Assert.AreEqual(11.0, windows.X, 1e-9, "Windows 屏被挤到鸿蒙右侧");
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items));
    }

    /// <summary>
    /// 拖到右边缘、整块盖住 Windows 屏：两者交换槽位，
    /// 最终 Windows 在左、鸿蒙在右。
    /// </summary>
    [TestMethod]
    public void FullCoverSwapsSlots()
    {
        var harmony = Item("harmony", 10, 0, remote: true);
        var windows = Item("windows", 10, 0);
        var items = new List<ScreenLayoutItem> { harmony, windows };
        double startX = 0;

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX, 0, deltaX: 10, deltaY: 0);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Swapped, outcome);
        Assert.AreEqual(10.0, harmony.X, 1e-9, "鸿蒙接管 Windows 原来的槽位");
        Assert.AreEqual(0.0, windows.X, 1e-9, "Windows 回到鸿蒙拖动前的槽位");
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items));
    }

    /// <summary>
    /// 把鸿蒙拖到 Windows 的右侧并压住它的一小部分：松手后鸿蒙留在右侧，
    /// Windows 被挤到左边去——而不是像以前那样被挤到更右边、鸿蒙看着"回到原位"。
    /// </summary>
    [TestMethod]
    public void DroppingOnRightSidePushesNeighbourLeft()
    {
        var harmony = Item("harmony", 18, 0, remote: true);
        var windows = Item("windows", 10, 0);
        var items = new List<ScreenLayoutItem> { harmony, windows };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX: 0, startY: 0,
            deltaX: 18, deltaY: 0);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Pushed, outcome);
        Assert.AreEqual(18.0, harmony.X, 1e-9, "鸿蒙应留在右侧落点");
        Assert.AreEqual(8.0, windows.X, 1e-9, "Windows 应被挤到鸿蒙左边");
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items));
    }

    /// <summary>松手前的预判要和真正松手的结果一致，而且预判本身不能挪动任何屏幕。</summary>
    [TestMethod]
    public void PreviewDropClassifiesWithoutMutatingLayout()
    {
        var windows = Item("windows", 0, 0);
        var harmony = Item("harmony", 12, 0, remote: true);
        var items = new List<ScreenLayoutItem> { windows, harmony };

        var clear = ScreenLayoutConstraint.PreviewDrop(harmony, items);
        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Unchanged, clear.Outcome);
        Assert.IsNull(clear.SwapTarget);
        Assert.IsEmpty(clear.PushedItems);

        harmony.X = 9.5; // 9.5..19.5 只压住 Windows（0..10）的 0.5 英寸
        var pushed = ScreenLayoutConstraint.PreviewDrop(harmony, items);
        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Pushed, pushed.Outcome);
        Assert.AreSame(windows, pushed.PushedItems.Single());
        Assert.IsNull(pushed.SwapTarget);

        harmony.X = -1; // -1..9 盖住 Windows（0..10）的 9 英寸 → 90%
        var swapped = ScreenLayoutConstraint.PreviewDrop(harmony, items);
        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Swapped, swapped.Outcome);
        Assert.AreSame(windows, swapped.SwapTarget);
        Assert.IsEmpty(swapped.PushedItems);
        Assert.AreEqual(-1.0, harmony.X, 1e-9, "预判不能移动被拖的屏幕");
        Assert.AreEqual(0.0, windows.X, 1e-9, "预判不能移动其它屏幕");
    }

    /// <summary>被挤开的屏幕又压到第三块时，要继续级联挤开，不能留下重叠。</summary>
    [TestMethod]
    public void PushCascadesAcrossMultipleScreens()
    {
        var harmony = Item("harmony", 1, 0, remote: true);
        var first = Item("windows-1", 10, 0);
        var second = Item("windows-2", 20, 0);
        var items = new List<ScreenLayoutItem> { harmony, first, second };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX: 0, startY: 0,
            deltaX: 1, deltaY: 0);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Pushed, outcome);
        Assert.AreEqual(1.0, harmony.X, 1e-9, "鸿蒙留在落点");
        Assert.AreEqual(11.0, first.X, 1e-9, "第一块被挤到鸿蒙右侧");
        Assert.AreEqual(21.0, second.X, 1e-9, "第二块被级联挤到更右侧");
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items), "级联挤开后不应再有重叠");
    }

    /// <summary>
    /// 尺寸差异很大时（鸿蒙 10.3×6.8"，Windows 26.7×15"）把鸿蒙拖到大屏上松手：
    /// 鸿蒙留在松手处，Windows 让到它左侧贴住；不能把鸿蒙瞬移到远处，也不能叠在一起。
    /// </summary>
    [TestMethod]
    public void SwappingWithBigWindowsKeepsHarmonyAtDropAndDoesNotOverlap()
    {
        var windows = Item("windows", 5.164, 12.876, widthInches: 26.667, heightInches: 15);
        var harmony = Item("harmony", 14, 16, remote: true, widthInches: 10.263, heightInches: 6.842);
        var items = new List<ScreenLayoutItem> { windows, harmony };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX: -5.099, startY: 20.619,
            deltaX: 19.099, deltaY: -4.619);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Swapped, outcome);
        Assert.AreEqual(14.0, harmony.X, 1e-9, "鸿蒙留在松手的位置，不被瞬移");
        Assert.AreEqual(16.0, harmony.Y, 1e-9);
        Assert.AreEqual(14.0 - windows.WidthInches, windows.X, 1e-9, "Windows 让到鸿蒙左侧并贴住");
        Assert.AreEqual(12.876, windows.Y, 1e-9, "垂直位置不动");
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items), "换位后不能重叠");
    }

    /// <summary>
    /// 鸿蒙原本在 Windows 正上方，拖到 Windows 上松手（换位）：
    /// 旧的「原点互换」会因尺寸不同导致两块重叠；现在 Windows 让到上方贴住。
    /// </summary>
    [TestMethod]
    public void SwappingDifferentSizesFromAboveNeverOverlaps()
    {
        var windows = Item("windows", 0, 0, widthInches: 26.667, heightInches: 15);
        var harmony = Item("harmony", 5, 6, remote: true, widthInches: 10.263, heightInches: 6.842);
        var items = new List<ScreenLayoutItem> { windows, harmony };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, startX: 5, startY: -6.842,
            deltaX: 0, deltaY: 12.842);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Swapped, outcome);
        Assert.AreEqual(5.0, harmony.X, 1e-9, "鸿蒙留在落点");
        Assert.AreEqual(6.0, harmony.Y, 1e-9);
        Assert.AreEqual(-9.0, windows.Y, 1e-9, "Windows 让到鸿蒙上方并贴住");
        Assert.AreEqual(0.0, windows.X, 1e-9);
        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items), "尺寸不同也不能叠在一起");
    }

    /// <summary>
    /// 随机落点的不变量：用真实屏幕尺寸（Windows 3840×2160@144、鸿蒙 3120×2080@304），
    /// 无论从哪里拖到哪里松手，结算后都不允许重叠，而且被拖的鸿蒙屏始终留在松手的位置。
    /// </summary>
    [TestMethod]
    public void ResolveDropNeverOverlapsAndKeepsMovingAtDropForRealScreenSizes()
    {
        var random = new Random(20261224);
        const double winWidth = 3840.0 / 144, winHeight = 2160.0 / 144;
        const double harmonyWidth = 3120.0 / 304, harmonyHeight = 2080.0 / 304;
        for (int iteration = 0; iteration < 500; iteration++)
        {
            var windows = Item("windows", 0, 0, widthInches: winWidth, heightInches: winHeight);
            // 初始位置合法（互不重叠）：放在 Windows 的左/右/上/下任一侧。
            double startX;
            double startY;
            switch (random.Next(4))
            {
                case 0:
                    startX = -harmonyWidth - random.NextDouble() * 5;
                    startY = -10 + random.NextDouble() * 25;
                    break;
                case 1:
                    startX = winWidth + random.NextDouble() * 5;
                    startY = -10 + random.NextDouble() * 25;
                    break;
                case 2:
                    startX = -10 + random.NextDouble() * 30;
                    startY = -harmonyHeight - random.NextDouble() * 5;
                    break;
                default:
                    startX = -10 + random.NextDouble() * 20;
                    startY = winHeight + random.NextDouble() * 5;
                    break;
            }

            var harmony = Item("harmony", startX, startY, remote: true,
                widthInches: harmonyWidth, heightInches: harmonyHeight);
            var items = new List<ScreenLayoutItem> { windows, harmony };
            Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items), "初始摆位必须合法");

            double dropX = -25 + random.NextDouble() * 60;
            double dropY = -20 + random.NextDouble() * 50;
            harmony.X = dropX;
            harmony.Y = dropY;

            ScreenLayoutConstraint.ResolveDrop(harmony, items, startX, startY, dropX - startX, dropY - startY);

            Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items),
                $"第 {iteration} 次落点 ({dropX:F1},{dropY:F1}) 结算后出现重叠");
            Assert.AreEqual(dropX, harmony.X, 1e-9, "被拖的屏幕不应被挪离松手位置");
            Assert.AreEqual(dropY, harmony.Y, 1e-9, "被拖的屏幕不应被挪离松手位置");
        }
    }

    [TestMethod]
    public void NoOverlapKeepsDropPosition()
    {
        var harmony = Item("harmony", 40, 0, remote: true);
        var windows = Item("windows", 0, 0);
        var items = new List<ScreenLayoutItem> { harmony, windows };

        var outcome = ScreenLayoutConstraint.ResolveDrop(harmony, items, 20, 0, 20, 0);

        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Unchanged, outcome);
        Assert.AreEqual(40.0, harmony.X, 1e-9);
        Assert.AreEqual(0.0, windows.X, 1e-9);
    }

    /// <summary>覆盖度刚好一半时按「盖住」处理：用户的意图是换位。</summary>
    [TestMethod]
    public void HalfCoverageCountsAsCovered()
    {
        var harmony = Item("harmony", 5, 0, remote: true);
        var windows = Item("windows", 0, 0);
        var items = new List<ScreenLayoutItem> { harmony, windows };

        Assert.AreEqual(0.5, ScreenLayoutConstraint.Coverage(harmony, windows), 1e-9);
        Assert.AreEqual(ScreenLayoutConstraint.DropOutcome.Swapped,
            ScreenLayoutConstraint.ResolveDrop(harmony, items, 15, 0, -10, 0));
    }
}
