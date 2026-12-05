using System.Drawing;

namespace NextShare.Windows.Input;

public static class RemoteBoundary
{
    public static bool IsEntry(HarmonyEdge edge, Rectangle bounds, int x, int y, int previousX, int previousY)
    {
        return edge switch
        {
            HarmonyEdge.Right => x >= bounds.Right - 2 && x > previousX,
            HarmonyEdge.Left => x <= bounds.Left + 1 && x < previousX,
            HarmonyEdge.Top => y <= bounds.Top + 1 && y < previousY,
            HarmonyEdge.Bottom => y >= bounds.Bottom - 2 && y > previousY,
            _ => false
        };
    }

    public static bool IsExit(HarmonyEdge edge, Rectangle bounds, double virtualX, double virtualY,
        double deltaX, double deltaY)
    {
        return edge switch
        {
            HarmonyEdge.Right => deltaX < 0 && virtualX < bounds.Left - 32,
            HarmonyEdge.Left => deltaX > 0 && virtualX > bounds.Right + 31,
            HarmonyEdge.Top => deltaY < 0 && virtualY < bounds.Top - 32,
            HarmonyEdge.Bottom => deltaY > 0 && virtualY > bounds.Bottom + 31,
            _ => false
        };
    }

    public static (double X, double Y) EntryRatio(HarmonyEdge edge)
    {
        return edge switch
        {
            HarmonyEdge.Right => (0, 0.5),
            HarmonyEdge.Left => (1, 0.5),
            HarmonyEdge.Top => (0.5, 0),
            HarmonyEdge.Bottom => (0.5, 1),
            _ => (0.5, 0.5)
        };
    }

    public static Point RestorePoint(HarmonyEdge edge, Rectangle bounds, double virtualX, double virtualY)
    {
        int x = (int)Math.Clamp(Math.Round(virtualX), bounds.Left, bounds.Right - 1);
        int y = (int)Math.Clamp(Math.Round(virtualY), bounds.Top, bounds.Bottom - 1);
        return edge switch
        {
            HarmonyEdge.Right => new Point(bounds.Right - 1, y),
            HarmonyEdge.Left => new Point(bounds.Left, y),
            HarmonyEdge.Top => new Point(x, bounds.Top),
            HarmonyEdge.Bottom => new Point(x, bounds.Bottom - 1),
            _ => new Point(x, y)
        };
    }
}
