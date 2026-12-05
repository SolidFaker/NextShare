using NextShare.Core.Networking;
using NextShare.Windows.Layout;

[TestClass]
public sealed class ScreenLayoutConstraintTests
{
    // 1920x1080 @96ppi => 20 x 11.25 英寸；1080x2340 @480ppi => 2.25 x 4.875 英寸。
    private static ScreenLayoutItem Monitor(double x, double y)
    {
        return new ScreenLayoutItem
        {
            Id = "windows-1",
            Name = "Windows 1",
            WidthPx = 1920,
            HeightPx = 1080,
            DensityDpi = 96,
            IsRemote = false,
            X = x,
            Y = y
        };
    }

    private static ScreenLayoutItem Harmony(double x, double y)
    {
        return new ScreenLayoutItem
        {
            Id = "harmony",
            Name = "HarmonyOS",
            WidthPx = 1080,
            HeightPx = 2340,
            DensityDpi = 480,
            IsRemote = true,
            X = x,
            Y = y
        };
    }

    [TestMethod]
    public void TouchingEdgesAreNotOverlap()
    {
        Assert.IsTrue(ScreenLayoutConstraint.Overlaps(Monitor(0, 0), Harmony(10, 0)));
        Assert.IsFalse(ScreenLayoutConstraint.Overlaps(Monitor(0, 0), Harmony(20, 0)));
        Assert.IsFalse(ScreenLayoutConstraint.Overlaps(Monitor(0, 0), Harmony(0, 11.25)));
    }

    [TestMethod]
    public void DetectOverlapAcrossList()
    {
        var arranged = new List<ScreenLayoutItem> { Monitor(0, 0), Harmony(20.25, 0) };
        var overlapping = new List<ScreenLayoutItem> { Monitor(0, 0), Harmony(19, 0) };

        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(arranged));
        Assert.IsTrue(ScreenLayoutConstraint.HasOverlap(overlapping));
    }

    [TestMethod]
    public void DraggingIntoAnotherScreenKeepsLastValidPosition()
    {
        var monitor = Monitor(0, 0);
        var harmony = Harmony(20.25, 0);
        var all = new List<ScreenLayoutItem> { monitor, harmony };

        // 往左硬推 3 英寸：X 会被拒绝，Y 不受影响。
        var resolved = ScreenLayoutConstraint.ResolveMove(harmony, all, 17.25, 0, 20.25, 0);

        Assert.AreEqual(20.25, resolved.X);
        Assert.AreEqual(0.0, resolved.Y);
    }

    [TestMethod]
    public void SlidingAlongAnEdgeStaysPossible()
    {
        var monitor = Monitor(0, 0);
        var harmony = Harmony(20.25, 0);
        var all = new List<ScreenLayoutItem> { monitor, harmony };

        // 贴着右边缘往下滑动：X 保持，Y 可以变。
        var resolved = ScreenLayoutConstraint.ResolveMove(harmony, all, 20.25, 5, 20.25, 0);

        Assert.AreEqual(20.25, resolved.X);
        Assert.AreEqual(5.0, resolved.Y);
    }

    [TestMethod]
    public void DraggingIntoAnotherScreenOnlyBlocksTheCollidingAxis()
    {
        var monitor = Monitor(0, 0);
        var harmony = Harmony(20.25, 0);
        var all = new List<ScreenLayoutItem> { monitor, harmony };

        // 斜向拖进显示器：X 退回上次合法值（20.25 已避开展示器），
        // 因此 Y 仍可跟随指针，表现为沿边向下滑动。
        var resolved = ScreenLayoutConstraint.ResolveMove(harmony, all, 5, 3, 20.25, 0);

        Assert.AreEqual(20.25, resolved.X);
        Assert.AreEqual(3.0, resolved.Y);
        Assert.IsFalse(ScreenLayoutConstraint.Overlaps(monitor, harmony));
    }

    [TestMethod]
    public void NextFreeXPlacesRightOfEverything()
    {
        var items = new List<ScreenLayoutItem> { Monitor(0, 0), Monitor(20.25, 0) };

        double x = ScreenLayoutConstraint.NextFreeX(items);

        Assert.AreEqual(40.5, x, 0.0001);
    }

    [TestMethod]
    public void NewlyPairedRemoteDoesNotCoverTheMonitor()
    {
        // 回归用例：新增鸿蒙屏过去被放在 X=0，直接压在 Windows 屏上。
        var service = new ScreenLayoutService();
        service.SetRemoteDisplay(new RemoteDisplayInfo(1080, 2340, 480));

        var items = service.GetItems();

        Assert.IsFalse(ScreenLayoutConstraint.HasOverlap(items),
            string.Join(" | ", items.Select(item => $"{item.Name}@({item.X},{item.Y})")));
    }
}
