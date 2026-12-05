namespace NextShare.Windows.Layout;

/// <summary>
/// 排列约束：屏幕矩形之间不允许相互遮挡。
///
/// 物理上的显示器不可能叠在一起，所以"虚拟排列"也必须保持这个不变量：
/// 无论拖拽还是自动摆放，都只产生互不重叠的布局。穿越方向由相对位置推导，
/// 一旦允许重叠，方向就会变得含糊甚至自相矛盾。
/// </summary>
public static class ScreenLayoutConstraint
{
    private const double Tolerance = 1e-6;
    private const double DefaultGapInches = 0.25;

    /// <summary>两个矩形是否真正交叠。恰好贴边不算遮挡。</summary>
    public static bool Overlaps(ScreenLayoutItem a, ScreenLayoutItem b)
    {
        return a.X < b.X + b.WidthInches - Tolerance
            && b.X < a.X + a.WidthInches - Tolerance
            && a.Y < b.Y + b.HeightInches - Tolerance
            && b.Y < a.Y + a.HeightInches - Tolerance;
    }

    public static bool HasOverlap(IReadOnlyList<ScreenLayoutItem> items)
    {
        for (int first = 0; first < items.Count; first++)
        {
            for (int second = first + 1; second < items.Count; second++)
            {
                if (Overlaps(items[first], items[second]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 解算一次拖拽：先沿 X 再沿 Y 尝试，某一轴会压到别的屏幕就退回该轴上一个合法值。
    /// 这样矩形会贴着相邻屏幕滑动，而不是穿过去。
    /// </summary>
    public static (double X, double Y) ResolveMove(ScreenLayoutItem moving, IReadOnlyList<ScreenLayoutItem> all,
        double proposedX, double proposedY, double lastValidX, double lastValidY)
    {
        double x = Collides(all, moving, proposedX, moving.Y) ? lastValidX : proposedX;
        double y = Collides(all, moving, x, proposedY) ? lastValidY : proposedY;
        if (Collides(all, moving, x, y))
        {
            return (lastValidX, lastValidY);
        }

        return (x, y);
    }

    /// <summary>新屏幕的落位：接在最右侧屏幕之后，保持固定间距。</summary>
    public static double NextFreeX(IReadOnlyList<ScreenLayoutItem> items, ScreenLayoutItem? excluding = null)
    {
        double? right = null;
        foreach (var item in items)
        {
            if (excluding is not null && ReferenceEquals(item, excluding))
            {
                continue;
            }

            double itemRight = item.X + item.WidthInches;
            right = right is null ? itemRight : Math.Max(right.Value, itemRight);
        }

        return right is null ? 0 : right.Value + DefaultGapInches;
    }

    private static bool Collides(IReadOnlyList<ScreenLayoutItem> all, ScreenLayoutItem moving, double x, double y)
    {
        foreach (var other in all)
        {
            if (ReferenceEquals(other, moving))
            {
                continue;
            }

            if (x < other.X + other.WidthInches - Tolerance
                && other.X < x + moving.WidthInches - Tolerance
                && y < other.Y + other.HeightInches - Tolerance
                && other.Y < y + moving.HeightInches - Tolerance)
            {
                return true;
            }
        }

        return false;
    }
}
