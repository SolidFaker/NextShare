using System.Drawing;
using NextShare.Windows.Input;

namespace NextShare.Tests;

[TestClass]
public sealed class RemoteBoundaryTests
{
    private static readonly Rectangle Bounds = new(-1920, -200, 1920, 1080);

    /// <summary>覆盖整条边的区间，用于"对齐摆放"这种共边完整的场景。</summary>
    private static readonly SpanRange FullHeight = new(-200, 879);

    private static readonly SpanRange FullWidth = new(-1920, -1);

    [TestMethod]
    [DataRow(HarmonyEdge.Right, -1, 300, -2, 300)]
    [DataRow(HarmonyEdge.Left, -1920, 300, -1919, 300)]
    [DataRow(HarmonyEdge.Top, -900, -200, -900, -199)]
    [DataRow(HarmonyEdge.Bottom, -900, 879, -900, 878)]
    public void EntryUsesSelectedEdgeAndMovementDirection(HarmonyEdge edge, int x, int y,
        int previousX, int previousY)
    {
        SpanRange span = edge is HarmonyEdge.Top or HarmonyEdge.Bottom ? FullWidth : FullHeight;

        Assert.IsTrue(RemoteBoundary.IsEntry(edge, Bounds, span, x, y, previousX, previousY));
        Assert.IsFalse(RemoteBoundary.IsEntry(edge, Bounds, span, previousX, previousY, x, y));
    }

    /// <summary>
    /// 屏幕错位摆放时，只有真正相邻的那一段才走得通。
    /// 例如鸿蒙屏摆在右侧的上半部分，从右侧下半屏推出去不该切换。
    /// </summary>
    [TestMethod]
    public void EntryIsLimitedToSharedEdgeSegment()
    {
        // 右侧只有上半段（-200..440）与鸿蒙屏相邻。
        var upperHalf = new SpanRange(-200, 440);

        Assert.IsTrue(RemoteBoundary.IsEntry(HarmonyEdge.Right, Bounds, upperHalf, -1, 100, -2, 100),
            "上半段共边处应能进入");
        Assert.IsFalse(RemoteBoundary.IsEntry(HarmonyEdge.Right, Bounds, upperHalf, -1, 800, -2, 800),
            "下半段没有屏幕，不该切换");
    }

    [TestMethod]
    public void ExitIsLimitedToSharedEdgeSegment()
    {
        var upperHalf = new SpanRange(-200, 440);

        Assert.IsTrue(RemoteBoundary.IsExit(HarmonyEdge.Right, Bounds, upperHalf, -1960, 100, -1, 0));
        Assert.IsFalse(RemoteBoundary.IsExit(HarmonyEdge.Right, Bounds, upperHalf, -1960, 800, -1, 0),
            "在对端屏幕下方移动不该被当作返回");
    }

    [TestMethod]
    [DataRow(HarmonyEdge.Right, -1953, 300, -1.0, 0.0, true)]
    [DataRow(HarmonyEdge.Right, -1952, 300, -1.0, 0.0, false)]
    [DataRow(HarmonyEdge.Left, 32, 300, 1.0, 0.0, true)]
    [DataRow(HarmonyEdge.Left, 31, 300, 1.0, 0.0, false)]
    [DataRow(HarmonyEdge.Top, -900, -233, 0.0, -1.0, true)]
    [DataRow(HarmonyEdge.Top, -900, -232, 0.0, -1.0, false)]
    [DataRow(HarmonyEdge.Bottom, -900, 912, 0.0, 1.0, true)]
    [DataRow(HarmonyEdge.Bottom, -900, 911, 0.0, 1.0, false)]
    [DataRow(HarmonyEdge.Right, -1953, 300, 1.0, 0.0, false)]
    [DataRow(HarmonyEdge.Bottom, -900, 912, 0.0, -1.0, false)]
    public void ExitRequiresThresholdInReturnDirection(HarmonyEdge edge, double x, double y,
        double deltaX, double deltaY, bool expected)
    {
        SpanRange span = edge is HarmonyEdge.Top or HarmonyEdge.Bottom ? FullWidth : FullHeight;

        Assert.AreEqual(expected, RemoteBoundary.IsExit(edge, Bounds, span, x, y, deltaX, deltaY));
    }

    [TestMethod]
    [DataRow(HarmonyEdge.Right, 0.0, 0.5)]
    [DataRow(HarmonyEdge.Left, 1.0, 0.5)]
    [DataRow(HarmonyEdge.Top, 0.5, 0.0)]
    [DataRow(HarmonyEdge.Bottom, 0.5, 1.0)]
    public void RemoteEntryUsesOppositeEdge(HarmonyEdge edge, double expectedX, double expectedY)
    {
        // 共边区间取对称的一段，穿越点取正中，比例应恰为 0.5。
        var span = new SpanRange(0, 1000);
        Assert.AreEqual((expectedX, expectedY), RemoteBoundary.EntryRatio(edge, span, 500, 500));
    }

    /// <summary>从共边段的哪个高度穿出去，就落在对端屏幕的对应高度，而不是永远正中。</summary>
    [TestMethod]
    public void EntryRatioFollowsCrossingPosition()
    {
        var span = new SpanRange(0, 1000);

        Assert.AreEqual(0.0, RemoteBoundary.EntryRatio(HarmonyEdge.Right, span, -1, 0).Y, 1e-9);
        Assert.AreEqual(0.5, RemoteBoundary.EntryRatio(HarmonyEdge.Right, span, -1, 500).Y, 1e-9);
        Assert.AreEqual(1.0, RemoteBoundary.EntryRatio(HarmonyEdge.Right, span, -1, 1000).Y, 1e-9);
    }

    [TestMethod]
    public void RestoreUsesWindowsEdgeAndClampsOtherAxis()
    {
        Assert.AreEqual(new Point(-1, 879),
            RemoteBoundary.RestorePoint(HarmonyEdge.Right, Bounds, FullHeight, 0, 9999));
        Assert.AreEqual(new Point(-1920, -200),
            RemoteBoundary.RestorePoint(HarmonyEdge.Left, Bounds, FullHeight, 0, -9999));
        Assert.AreEqual(new Point(-100, -200),
            RemoteBoundary.RestorePoint(HarmonyEdge.Top, Bounds, FullWidth, -100, 0));
        Assert.AreEqual(new Point(-100, 879),
            RemoteBoundary.RestorePoint(HarmonyEdge.Bottom, Bounds, FullWidth, -100, 0));
    }

    /// <summary>返回点必须落在共边区间内，否则光标会被扔到"没有屏幕"的地方。</summary>
    [TestMethod]
    public void RestorePointStaysInsideSharedSegment()
    {
        var upperHalf = new SpanRange(-200, 440);

        Assert.AreEqual(new Point(-1, 440),
            RemoteBoundary.RestorePoint(HarmonyEdge.Right, Bounds, upperHalf, 0, 9999));
        Assert.AreEqual(new Point(-1, -200),
            RemoteBoundary.RestorePoint(HarmonyEdge.Right, Bounds, upperHalf, 0, -9999));
    }
}
