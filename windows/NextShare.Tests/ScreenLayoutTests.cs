using NextShare.Windows.Input;
using NextShare.Windows.Layout;

[TestClass]
public sealed class ScreenLayoutTests
{
    // 1920x1080 @96ppi => 20 x 11.25 英寸；1080x2340 @480ppi => 2.25 x 4.875 英寸。
    private const double MonitorCenterX = 10;
    private const double MonitorCenterY = 5.625;
    private const double HarmonyHalfWidth = 1.125;
    private const double HarmonyHalfHeight = 2.4375;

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

    private static ScreenLayoutItem Harmony(double centerX, double centerY)
    {
        return new ScreenLayoutItem
        {
            Id = "harmony",
            Name = "HarmonyOS",
            WidthPx = 1080,
            HeightPx = 2340,
            DensityDpi = 480,
            IsRemote = true,
            X = centerX - HarmonyHalfWidth,
            Y = centerY - HarmonyHalfHeight
        };
    }

    [TestMethod]
    [DataRow(40.0, 0.0, HarmonyEdge.Right)]
    [DataRow(-40.0, 0.0, HarmonyEdge.Left)]
    [DataRow(0.0, -40.0, HarmonyEdge.Top)]
    [DataRow(0.0, 40.0, HarmonyEdge.Bottom)]
    public void TransitionFollowsRelativePosition(double offsetX, double offsetY, HarmonyEdge expected)
    {
        var items = new List<ScreenLayoutItem>
        {
            Monitor(0, 0),
            Harmony(MonitorCenterX + offsetX, MonitorCenterY + offsetY)
        };

        ScreenTransition transition = new ScreenLayoutService().GetTransition(items);

        Assert.AreEqual(expected, transition.Edge);
    }

    [TestMethod]
    public void DiagonalPlacementPicksTheDominantAxis()
    {
        // 明显偏右、略微偏下：应判定为从右侧进入。
        var items = new List<ScreenLayoutItem>
        {
            Monitor(0, 0),
            Harmony(MonitorCenterX + 60, MonitorCenterY + 3)
        };

        Assert.AreEqual(HarmonyEdge.Right, new ScreenLayoutService().GetTransition(items).Edge);
    }

    [TestMethod]
    public void LeftRightPlacementIsSymmetric()
    {
        var right = new List<ScreenLayoutItem> { Monitor(0, 0), Harmony(MonitorCenterX + 30, MonitorCenterY) };
        var left = new List<ScreenLayoutItem> { Monitor(0, 0), Harmony(MonitorCenterX - 30, MonitorCenterY) };

        ScreenLayoutService service = new();
        Assert.AreEqual(HarmonyEdge.Right, service.GetTransition(right).Edge);
        Assert.AreEqual(HarmonyEdge.Left, service.GetTransition(left).Edge);
    }

    [TestMethod]
    public void WithoutRemoteScreenFallsBackToRightEdge()
    {
        var items = new List<ScreenLayoutItem> { Monitor(0, 0) };

        Assert.AreEqual(HarmonyEdge.Right, new ScreenLayoutService().GetTransition(items).Edge);
    }

    [TestMethod]
    public void RemoteIsMeasuredInPhysicalInchesNotPixels()
    {
        // 像素尺寸更小但 PPI 更高的鸿蒙屏，物理尺寸仍然偏小；
        // 若误用像素比较，这个用例会翻转成 Left。
        var items = new List<ScreenLayoutItem>
        {
            Monitor(0, 0),
            Harmony(MonitorCenterX + 8, MonitorCenterY)
        };

        Assert.AreEqual(HarmonyEdge.Right, new ScreenLayoutService().GetTransition(items).Edge);
    }
}
