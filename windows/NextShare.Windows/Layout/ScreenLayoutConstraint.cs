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

    /// <summary>拖拽时的吸附阈值（英寸，约 3 毫米）：再靠近一点就自动对齐到相邻屏幕的边。</summary>
    public const double SnapInches = 0.12;

    /// <summary>
    /// 边吸附：把 X/Y 各自微调到一个让「某条边与相邻屏幕的某条边重合」的位置。
    /// 只吸附真正靠近的边（阈值内），否则保留用户拖到的位置。
    /// </summary>
    public static (double X, double Y) SnapToNeighbors(ScreenLayoutItem moving,
        IReadOnlyList<ScreenLayoutItem> all, double x, double y)
    {
        double bestX = x;
        double bestY = y;
        double deltaX = SnapInches;
        double deltaY = SnapInches;
        foreach (var other in all)
        {
            if (ReferenceEquals(other, moving))
            {
                continue;
            }

            foreach (double candidate in new[]
                     {
                         other.X, other.X + other.WidthInches,
                         other.X - moving.WidthInches, other.X + other.WidthInches - moving.WidthInches
                     })
            {
                double distance = Math.Abs(candidate - x);
                if (distance < deltaX)
                {
                    deltaX = distance;
                    bestX = candidate;
                }
            }

            foreach (double candidate in new[]
                     {
                         other.Y, other.Y + other.HeightInches,
                         other.Y - moving.HeightInches, other.Y + other.HeightInches - moving.HeightInches
                     })
            {
                double distance = Math.Abs(candidate - y);
                if (distance < deltaY)
                {
                    deltaY = distance;
                    bestY = candidate;
                }
            }
        }

        return (bestX, bestY);
    }

    /// <summary>松手时的处理结果。</summary>
    public enum DropOutcome
    {
        /// <summary>没有和其它屏幕重叠，落点即最终位置。</summary>
        Unchanged,

        /// <summary>覆盖了另一块屏幕，两者交换槽位。</summary>
        Swapped,

        /// <summary>只有部分重叠，挡路的屏幕沿拖动方向让开。</summary>
        Pushed
    }

    /// <summary>
    /// 松手前就能预判的结果：用来在拖动途中高亮目标、显示提示，
    /// 让用户知道松手后会发生什么（交换 / 挤开 / 原地放下）。
    /// </summary>
    public readonly record struct DropPreview(DropOutcome Outcome, ScreenLayoutItem? SwapTarget,
        IReadOnlyList<ScreenLayoutItem> PushedItems);

    /// <summary>只读地预判一次松手的结果，不修改任何屏幕的位置。</summary>
    public static DropPreview PreviewDrop(ScreenLayoutItem moving, IReadOnlyList<ScreenLayoutItem> all)
    {
        ScreenLayoutItem? covered = null;
        double best = 0;
        foreach (var other in all)
        {
            if (ReferenceEquals(other, moving))
            {
                continue;
            }

            double ratio = Coverage(moving, other);
            if (ratio > best)
            {
                best = ratio;
                covered = other;
            }
        }

        if (covered is not null && best >= 0.5)
        {
            return new DropPreview(DropOutcome.Swapped, covered, []);
        }

        List<ScreenLayoutItem>? pushed = null;
        foreach (var other in all)
        {
            if (ReferenceEquals(other, moving) || !Overlaps(moving, other))
            {
                continue;
            }

            (pushed ??= []).Add(other);
        }

        return pushed is null
            ? new DropPreview(DropOutcome.Unchanged, null, [])
            : new DropPreview(DropOutcome.Pushed, null, pushed);
    }

    /// <summary>
    /// 松手时按落点结算：
    /// 1. 如果拖过去的矩形基本盖住了另一块（覆盖度 ≥ 50%），说明用户是想和它换位；
    /// 2. 否则只把真正相交的那些屏幕沿拖动方向让开，落点本身保持不动。
    ///
    /// 这样「把鸿蒙拖到 Windows 右边缘再松手」就得到 Windows 左、鸿蒙右，
    /// 既不会整块弹回原位，也不会让两块叠在一起。
    /// </summary>
    public static DropOutcome ResolveDrop(ScreenLayoutItem moving, IReadOnlyList<ScreenLayoutItem> all,
        double startX, double startY, double deltaX, double deltaY)
    {
        var preview = PreviewDrop(moving, all);
        bool horizontal = Math.Abs(deltaX) >= Math.Abs(deltaY);

        if (preview.Outcome == DropOutcome.Swapped && preview.SwapTarget is ScreenLayoutItem target)
        {
            // 「换位」：让对方屏幕让到被拖屏幕的另一侧并贴住，被拖屏幕留在松手的位置。
            //
            // 不能直接把两者的原点互换：两块屏幕尺寸不同（鸿蒙 10.3×6.8"、Windows 26.7×15"），
            // 互换原点后对方会往回压到被拖屏幕上（重叠）；而且把被拖的小屏瞬移到对方大屏的
            // 原点，看起来就像被扔到了很远的地方。只沿拖动方向让位，垂直坐标保持不动。
            if (horizontal)
            {
                target.X = deltaX >= 0 ? moving.X - target.WidthInches : moving.X + moving.WidthInches;
            }
            else
            {
                target.Y = deltaY >= 0 ? moving.Y - target.HeightInches : moving.Y + moving.HeightInches;
            }

            ResolveCollisions(moving, all, horizontal, target);
            return DropOutcome.Swapped;
        }

        if (preview.Outcome != DropOutcome.Pushed)
        {
            return DropOutcome.Unchanged;
        }

        ResolveCollisions(moving, all, horizontal, null);
        return DropOutcome.Pushed;
    }

    /// <summary>
    /// 把与 moving（以及刚让位的 relocated）重叠的其它屏幕逐级推开，直到整个排列互不重叠。
    /// 被拖动的屏幕本身不动。
    /// </summary>
    private static void ResolveCollisions(ScreenLayoutItem moving, IReadOnlyList<ScreenLayoutItem> all,
        bool horizontal, ScreenLayoutItem? relocated)
    {
        // 级联：被挤开的屏幕如果又压到第三块，要继续把它往外挤，直到整排都让开。
        // 只检查「和正在拖的那块是否相交」会留下两块叠在一起的非法排列。
        var displaced = new List<ScreenLayoutItem> { moving };
        if (relocated is not null)
        {
            displaced.Add(relocated);
        }

        for (int pass = 0; pass < all.Count * all.Count + 1; pass++)
        {
            var pushers = displaced.ToArray();
            bool changed = false;
            foreach (var pusher in pushers)
            {
                foreach (var other in all)
                {
                    if (ReferenceEquals(other, moving) || displaced.Contains(other) || !Overlaps(pusher, other))
                    {
                        continue;
                    }

                    // 往哪边挤看的是「谁在谁的哪一侧」，而不是拖动方向：
                    // 往右拖过对方，对方要让到左边去，否则被拖的屏反而永远停在它左边。
                    PushAway(other, pusher, horizontal);
                    displaced.Add(other);
                    changed = true;
                }
            }

            if (!changed)
            {
                break;
            }
        }

        // 被挤的屏幕彼此之间可能又碰到一起，按加入顺序再让一遍。
        for (int pass = 0; pass < 8 && HasOverlap(displaced); pass++)
        {
            for (int first = 0; first < displaced.Count; first++)
            {
                for (int second = first + 1; second < displaced.Count; second++)
                {
                    if (Overlaps(displaced[first], displaced[second]))
                    {
                        PushAway(displaced[second], displaced[first], horizontal);
                    }
                }
            }
        }
    }

    private static void PushAway(ScreenLayoutItem other, ScreenLayoutItem pusher, bool horizontal)
    {
        if (horizontal)
        {
            bool pusherIsRight = pusher.X + pusher.WidthInches / 2 >= other.X + other.WidthInches / 2;
            other.X = pusherIsRight ? pusher.X - other.WidthInches : pusher.X + pusher.WidthInches;
        }
        else
        {
            bool pusherIsBelow = pusher.Y + pusher.HeightInches / 2 >= other.Y + other.HeightInches / 2;
            other.Y = pusherIsBelow ? pusher.Y - other.HeightInches : pusher.Y + pusher.HeightInches;
        }
    }

    /// <summary>两块矩形的重叠面积占「较小者」的比例，用来判断是不是「盖住了」。</summary>
    public static double Coverage(ScreenLayoutItem a, ScreenLayoutItem b)
    {
        double width = Math.Min(a.X + a.WidthInches, b.X + b.WidthInches) - Math.Max(a.X, b.X);
        double height = Math.Min(a.Y + a.HeightInches, b.Y + b.HeightInches) - Math.Max(a.Y, b.Y);
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        double smaller = Math.Min(a.WidthInches * a.HeightInches, b.WidthInches * b.HeightInches);
        if (smaller <= 0)
        {
            return 0;
        }

        return width * height / smaller;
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
