using System.Drawing;

namespace NextShare.Windows.Input;

/// <summary>
/// 穿越判定。
///
/// 两个矩形只有「共边的那一段」才是物理上走得通的地方：把鸿蒙屏摆在右上角时，
/// 从右下角往外推不该切换过去——那里并没有屏幕。所以进入与返回都要带上
/// 这个区间（沿边方向的像素范围），而不是整条屏幕边。
/// </summary>
public static class RemoteBoundary
{
    public static bool IsEntry(HarmonyEdge edge, Rectangle bounds, SpanRange span, int x, int y,
        int previousX, int previousY)
    {
        return edge switch
        {
            HarmonyEdge.Right => x >= bounds.Right - 2 && x > previousX && span.Contains(y),
            HarmonyEdge.Left => x <= bounds.Left + 1 && x < previousX && span.Contains(y),
            HarmonyEdge.Top => y <= bounds.Top + 1 && y < previousY && span.Contains(x),
            HarmonyEdge.Bottom => y >= bounds.Bottom - 2 && y > previousY && span.Contains(x),
            _ => false
        };
    }

    public static bool IsExit(HarmonyEdge edge, Rectangle bounds, SpanRange span, double virtualX,
        double virtualY, double deltaX, double deltaY)
    {
        return edge switch
        {
            HarmonyEdge.Right => deltaX < 0 && virtualX < bounds.Left - 32 && span.Contains(virtualY),
            HarmonyEdge.Left => deltaX > 0 && virtualX > bounds.Right + 31 && span.Contains(virtualY),
            HarmonyEdge.Top => deltaY < 0 && virtualY < bounds.Top - 32 && span.Contains(virtualX),
            HarmonyEdge.Bottom => deltaY > 0 && virtualY > bounds.Bottom + 31 && span.Contains(virtualX),
            _ => false
        };
    }

    /// <summary>
    /// 穿越点在共边范围内的位置比例，用来把光标放到对端屏幕的对应位置。
    /// 早先固定 0.5，无论从哪儿进去都落在屏幕正中，手感很突兀。
    /// </summary>
    public static (double X, double Y) EntryRatio(HarmonyEdge edge, SpanRange span, int x, int y)
    {
        double ratio = span.Ratio(edge is HarmonyEdge.Right or HarmonyEdge.Left ? y : x);
        return edge switch
        {
            HarmonyEdge.Right => (0, ratio),
            HarmonyEdge.Left => (1, ratio),
            HarmonyEdge.Top => (ratio, 0),
            HarmonyEdge.Bottom => (ratio, 1),
            _ => (0.5, 0.5)
        };
    }

    public static Point RestorePoint(HarmonyEdge edge, Rectangle bounds, SpanRange span,
        double virtualX, double virtualY)
    {
        int x = (int)Math.Clamp(Math.Round(virtualX), bounds.Left, bounds.Right - 1);
        int y = (int)Math.Clamp(Math.Round(virtualY), bounds.Top, bounds.Bottom - 1);
        return edge switch
        {
            HarmonyEdge.Right => new Point(bounds.Right - 1, span.Clamp(y)),
            HarmonyEdge.Left => new Point(bounds.Left, span.Clamp(y)),
            HarmonyEdge.Top => new Point(span.Clamp(x), bounds.Top),
            HarmonyEdge.Bottom => new Point(span.Clamp(x), bounds.Bottom - 1),
            _ => new Point(x, y)
        };
    }
}

/// <summary>
/// 屏幕边上的闭区间（含端点）。一端不落在可用范围内时视为整条边，
/// 避免把两块只在角上相接的屏幕变成「完全过不去」。
/// </summary>
public readonly record struct SpanRange(int Start, int End)
{
    public static SpanRange Whole(Rectangle bounds) => new(bounds.Top, bounds.Bottom - 1);

    public static SpanRange WholeX(Rectangle bounds) => new(bounds.Left, bounds.Right - 1);

    public bool Contains(double value) => value >= Start - 0.5 && value <= End + 0.5;

    public int Clamp(int value) => Math.Clamp(value, Start, End);

    public double Ratio(double value)
    {
        int width = End - Start;
        if (width <= 0)
        {
            return 0.5;
        }

        return Math.Clamp((value - Start) / width, 0, 1);
    }
}
