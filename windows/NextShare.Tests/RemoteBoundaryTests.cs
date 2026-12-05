using System.Drawing;
using NextShare.Windows.Input;

namespace NextShare.Tests;

[TestClass]
public sealed class RemoteBoundaryTests
{
    private static readonly Rectangle Bounds = new(-1920, -200, 1920, 1080);

    [TestMethod]
    [DataRow(HarmonyEdge.Right, -1, 300, -2, 300)]
    [DataRow(HarmonyEdge.Left, -1920, 300, -1919, 300)]
    [DataRow(HarmonyEdge.Top, -900, -200, -900, -199)]
    [DataRow(HarmonyEdge.Bottom, -900, 879, -900, 878)]
    public void EntryUsesSelectedEdgeAndMovementDirection(HarmonyEdge edge, int x, int y,
        int previousX, int previousY)
    {
        Assert.IsTrue(RemoteBoundary.IsEntry(edge, Bounds, x, y, previousX, previousY));
        Assert.IsFalse(RemoteBoundary.IsEntry(edge, Bounds, previousX, previousY, x, y));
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
        Assert.AreEqual(expected, RemoteBoundary.IsExit(edge, Bounds, x, y, deltaX, deltaY));
    }

    [TestMethod]
    [DataRow(HarmonyEdge.Right, 0.0, 0.5)]
    [DataRow(HarmonyEdge.Left, 1.0, 0.5)]
    [DataRow(HarmonyEdge.Top, 0.5, 0.0)]
    [DataRow(HarmonyEdge.Bottom, 0.5, 1.0)]
    public void RemoteEntryUsesOppositeEdge(HarmonyEdge edge, double expectedX, double expectedY)
    {
        Assert.AreEqual((expectedX, expectedY), RemoteBoundary.EntryRatio(edge));
    }

    [TestMethod]
    public void RestoreUsesWindowsEdgeAndClampsOtherAxis()
    {
        Assert.AreEqual(new Point(-1, 879), RemoteBoundary.RestorePoint(HarmonyEdge.Right, Bounds, 0, 9999));
        Assert.AreEqual(new Point(-1920, -200), RemoteBoundary.RestorePoint(HarmonyEdge.Left, Bounds, 0, -9999));
        Assert.AreEqual(new Point(-100, -200), RemoteBoundary.RestorePoint(HarmonyEdge.Top, Bounds, -100, 0));
        Assert.AreEqual(new Point(-100, 879), RemoteBoundary.RestorePoint(HarmonyEdge.Bottom, Bounds, -100, 0));
    }
}
