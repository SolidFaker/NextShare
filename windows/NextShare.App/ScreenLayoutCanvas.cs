using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using NextShare.Windows.Layout;

namespace NextShare.App;

/// <summary>
/// 虚拟屏幕排列画布：拖动、吸附、换位/挤开的预览与结算都在这里呈现。
///
/// 交互约定：
/// · 贴着别人的边拖到附近会自动吸附，并画出对齐参考线；
/// · 压住另一块屏幕时实时高亮它，并在提示行写明「松手会交换 / 会让开 / 放到这里」；
/// · 整块盖住另一块 → 松手交换槽位；只压到一部分 → 松手把挡路的让开；
/// · 拖动途中按 Esc 取消并恢复原位。
/// </summary>
public sealed class ScreenLayoutCanvas : Canvas
{
    private const double MaximumScale = 80;
    private const double CanvasPadding = 24;
    private const double DragThresholdPixels = 3;
    private const double SettleMilliseconds = 140;
    private const double GuideTolerance = 1e-6;

    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(255, 209, 102));
    private static readonly Brush DragBorderBrush = new SolidColorBrush(Color.FromRgb(255, 255, 255));
    private static readonly Brush GuideBrush = new SolidColorBrush(Color.FromArgb(160, 91, 141, 239));

    private readonly List<ScreenLayoutItem> items = [];
    private readonly Dictionary<ScreenLayoutItem, Border> visuals = [];
    private readonly List<ScreenLayoutItem> pushedHighlights = [];
    private readonly Dictionary<ScreenLayoutItem, (double X, double Y)> dragStart = [];

    private readonly Line guideX = new()
    {
        Stroke = GuideBrush,
        StrokeThickness = 1,
        StrokeDashArray = new DoubleCollection { 4, 4 },
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };

    private readonly Line guideY = new()
    {
        Stroke = GuideBrush,
        StrokeThickness = 1,
        StrokeDashArray = new DoubleCollection { 4, 4 },
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };

    private ScreenLayoutItem? draggedItem;
    private ScreenLayoutItem? hoverItem;
    private ScreenLayoutItem? swapHighlight;
    private bool dragActive;
    private bool movedDuringDrag;
    private Point lastMouse;
    private Point dragOriginMouse;
    private double dragScale = MaximumScale;
    private double rawX;
    private double rawY;
    private double dragStartX;
    private double dragStartY;
    private string? lastHint;

    /// <summary>拖动并落位后触发，宿主据此重新推导穿越方向。</summary>
    public event Action? LayoutChanged;

    /// <summary>拖动途中给出实时提示（高亮目标 / 将发生什么）；传 null 表示拖动结束、恢复默认提示。</summary>
    public event Action<string?>? DragHintChanged;

    private double originX = CanvasPadding;
    private double originY = CanvasPadding;
    private double scale = MaximumScale;

    // 松手后的归位动画：只影响绘制位置，不改模型坐标。
    private Dictionary<ScreenLayoutItem, (double X, double Y)>? displayOverride;
    private DispatcherTimer? settleTimer;

    public ScreenLayoutCanvas()
    {
        // 空白处也要能收到鼠标移动（悬停反馈用），且不能挡住画布自身的命中。
        Background = Brushes.Transparent;
    }

    public void SetItems(IEnumerable<ScreenLayoutItem> layoutItems)
    {
        StopSettleAnimation();
        items.Clear();
        items.AddRange(layoutItems);
        visuals.Clear();
        pushedHighlights.Clear();
        swapHighlight = null;
        hoverItem = null;
        draggedItem = null;
        dragActive = false;
        Children.Clear();
        Children.Add(guideX);
        Children.Add(guideY);
        guideX.Visibility = Visibility.Collapsed;
        guideY.Visibility = Visibility.Collapsed;

        foreach (var item in items)
        {
            var rectangle = new Border
            {
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(4),
                Cursor = Cursors.SizeAll,
                DataContext = item,
                Child = new TextBlock
                {
                    Text = $"{item.Name}\n{item.WidthPx} × {item.HeightPx}\n{item.DensityDpi} PPI",
                    Foreground = Brushes.White,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 13
                }
            };
            visuals[item] = rectangle;
            Children.Add(rectangle);
        }

        RefreshVisuals();
        FitItems();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        FitItems();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseLeftButtonDown(eventArgs);
        if (eventArgs.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var border = FindVisualParent(source);
        if (border?.DataContext is not ScreenLayoutItem item)
        {
            return;
        }

        // 打断上一次松手后还在跑的归位动画，直接回到模型里的真实位置。
        StopSettleAnimation();
        UpdatePositions();

        draggedItem = item;
        dragActive = false;
        movedDuringDrag = false;
        hoverItem = null;
        swapHighlight = null;
        pushedHighlights.Clear();
        lastHint = null;
        dragStartX = item.X;
        dragStartY = item.Y;
        dragStart.Clear();
        foreach (var candidate in items)
        {
            dragStart[candidate] = (candidate.X, candidate.Y);
        }

        // 拖动期间固定住缩放，并按「鼠标位移」而不是「绝对位置反算」来移动：
        // 一旦画布因为重排或滚动改变了 origin/scale，反算会让矩形瞬间跳到别处。
        dragScale = scale > 0 ? scale : MaximumScale;
        lastMouse = eventArgs.GetPosition(this);
        dragOriginMouse = lastMouse;
        rawX = item.X;
        rawY = item.Y;
        CaptureMouse();
        eventArgs.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs eventArgs)
    {
        base.OnMouseMove(eventArgs);
        Point position = eventArgs.GetPosition(this);

        if (draggedItem is null)
        {
            UpdateHover(position);
            return;
        }

        if (!dragActive)
        {
            // 抖动阈值：单纯点一下、手抖两三像素不该触发一次拖拽（更不该误触换位）。
            if (Math.Abs(position.X - dragOriginMouse.X) < DragThresholdPixels &&
                Math.Abs(position.Y - dragOriginMouse.Y) < DragThresholdPixels)
            {
                return;
            }

            dragActive = true;
        }

        double deltaXInches = (position.X - lastMouse.X) / dragScale;
        double deltaYInches = (position.Y - lastMouse.Y) / dragScale;
        lastMouse = position;

        // 累积在「未吸附」的位置上。若拿吸附后的位置当基准，每吸一次就丢掉一截位移，
        // 矩形会越拖越落后于鼠标——手感就是「拽不动、有阻力」。
        rawX += deltaXInches;
        rawY += deltaYInches;

        // 允许拖到现有排列的外侧（紧贴最左/最右/最上/最下放一块新的），
        // 但不要让它跑到无穷远。早先夹到画布可见范围，会让等宽屏幕正好停在「中间」。
        var (minX, maxX, minY, maxY) = DragLimits(draggedItem);
        rawX = Math.Clamp(rawX, minX, maxX);
        rawY = Math.Clamp(rawY, minY, maxY);

        var snappedX = SnapAxis(rawX, axisX: true);
        var snappedY = SnapAxis(rawY, axisX: false);
        draggedItem.X = snappedX.Value;
        draggedItem.Y = snappedY.Value;
        movedDuringDrag = true;

        UpdateGuides(snappedX.Snapped, snappedY.Snapped);
        UpdateDropPreview();
        RefreshVisuals();
        UpdatePositions();
        eventArgs.Handled = true;
    }

    /// <summary>鼠标停在某块屏幕上时给一点悬停反馈，提示它可以拖。</summary>
    private void UpdateHover(Point position)
    {
        ScreenLayoutItem? hovered = null;
        if (InputHitTest(position) is DependencyObject hit)
        {
            var border = FindVisualParent(hit);
            hovered = border?.DataContext as ScreenLayoutItem;
        }

        if (ReferenceEquals(hovered, hoverItem))
        {
            return;
        }

        hoverItem = hovered;
        RefreshVisuals();
    }

    protected override void OnMouseLeave(MouseEventArgs eventArgs)
    {
        base.OnMouseLeave(eventArgs);
        if (draggedItem is null && hoverItem is not null)
        {
            hoverItem = null;
            RefreshVisuals();
        }
    }

    /// <summary>
    /// 拖动范围：以其它屏幕的外接矩形为基准，允许把被拖的屏幕贴到它的外侧，
    /// 不允许拖到更远的地方（否则会跑出可视区域找不回来）。
    /// </summary>
    private (double MinX, double MaxX, double MinY, double MaxY) DragLimits(ScreenLayoutItem moving)
    {
        double left = double.MaxValue;
        double top = double.MaxValue;
        double right = double.MinValue;
        double bottom = double.MinValue;
        bool any = false;
        foreach (var item in items)
        {
            if (ReferenceEquals(item, moving))
            {
                continue;
            }

            any = true;
            left = Math.Min(left, item.X);
            top = Math.Min(top, item.Y);
            right = Math.Max(right, item.X + item.WidthInches);
            bottom = Math.Max(bottom, item.Y + item.HeightInches);
        }

        if (!any)
        {
            return (-20, 20, -20, 20);
        }

        return (left - moving.WidthInches, right, top - moving.HeightInches, bottom);
    }

    /// <summary>
    /// 单轴吸附：靠近别的屏幕的边就贴上去。这里不做滞回——
    /// 位置本身已经单独累积在 rawX/rawY 上，吸附只影响"显示在哪"，
    /// 加滞回反而会让矩形在阈值内黏住不动，手感发涩。
    /// </summary>
    private (double Value, bool Snapped) SnapAxis(double raw, bool axisX)
    {
        var snapped = ScreenLayoutConstraint.SnapToNeighbors(draggedItem!, items,
            axisX ? raw : draggedItem!.X, axisX ? draggedItem!.Y : raw);
        double candidate = axisX ? snapped.X : snapped.Y;
        double distance = Math.Abs(candidate - raw);
        if (distance > 1e-9 && distance <= ScreenLayoutConstraint.SnapInches)
        {
            return (candidate, true);
        }

        return (raw, false);
    }

    /// <summary>吸附成功时，在两条对齐边之间画一条贯穿画布的虚线参考线。</summary>
    private void UpdateGuides(bool snappedX, bool snappedY)
    {
        if (draggedItem is null)
        {
            HideGuides();
            return;
        }

        ShowGuide(guideX, snappedX ? FindSharedEdge(draggedItem, axisX: true) : null, vertical: true);
        ShowGuide(guideY, snappedY ? FindSharedEdge(draggedItem, axisX: false) : null, vertical: false);
    }

    /// <summary>找到被拖屏幕与其它屏幕重合的那条边在模型坐标里的位置（英寸）。</summary>
    private double? FindSharedEdge(ScreenLayoutItem moving, bool axisX)
    {
        double movingStart = axisX ? moving.X : moving.Y;
        double movingEnd = movingStart + (axisX ? moving.WidthInches : moving.HeightInches);
        foreach (var other in items)
        {
            if (ReferenceEquals(other, moving))
            {
                continue;
            }

            double otherStart = axisX ? other.X : other.Y;
            double otherEnd = otherStart + (axisX ? other.WidthInches : other.HeightInches);
            foreach (double edge in new[] { otherStart, otherEnd })
            {
                if (Math.Abs(edge - movingStart) < GuideTolerance || Math.Abs(edge - movingEnd) < GuideTolerance)
                {
                    return edge;
                }
            }
        }

        return null;
    }

    private void ShowGuide(Line line, double? coordinateInches, bool vertical)
    {
        if (coordinateInches is null)
        {
            line.Visibility = Visibility.Collapsed;
            return;
        }

        double pixels = (vertical ? originX : originY) + coordinateInches.Value * scale;
        if (vertical)
        {
            line.X1 = pixels;
            line.X2 = pixels;
            line.Y1 = 0;
            line.Y2 = ActualHeight;
        }
        else
        {
            line.Y1 = pixels;
            line.Y2 = pixels;
            line.X1 = 0;
            line.X2 = ActualWidth;
        }

        line.Visibility = Visibility.Visible;
    }

    private void HideGuides()
    {
        guideX.Visibility = Visibility.Collapsed;
        guideY.Visibility = Visibility.Collapsed;
    }

    /// <summary>预判松手结果 → 更新高亮目标与提示行文案。</summary>
    private void UpdateDropPreview()
    {
        if (draggedItem is null)
        {
            return;
        }

        var preview = ScreenLayoutConstraint.PreviewDrop(draggedItem, items);
        swapHighlight = preview.Outcome == ScreenLayoutConstraint.DropOutcome.Swapped
            ? preview.SwapTarget
            : null;
        pushedHighlights.Clear();
        if (preview.Outcome == ScreenLayoutConstraint.DropOutcome.Pushed)
        {
            pushedHighlights.AddRange(preview.PushedItems);
        }

        string hint;
        switch (preview.Outcome)
        {
            case ScreenLayoutConstraint.DropOutcome.Swapped when swapHighlight is not null:
                hint = $"松手后与「{swapHighlight.Name}」交换位置";
                break;
            case ScreenLayoutConstraint.DropOutcome.Pushed:
                hint = $"松手后「{string.Join("」「", pushedHighlights.Select(item => item.Name))}」会让开位置";
                break;
            default:
                hint = "松手后放到当前位置";
                break;
        }

        if (hint != lastHint)
        {
            lastHint = hint;
            DragHintChanged?.Invoke(hint);
        }
    }

    /// <summary>按照当前状态（拖动中 / 悬停 / 目标高亮）重绘各屏幕的边框、阴影与层级。</summary>
    private void RefreshVisuals()
    {
        foreach (var (item, border) in visuals)
        {
            bool dragging = dragActive && ReferenceEquals(item, draggedItem);
            bool swapTarget = swapHighlight is not null && ReferenceEquals(item, swapHighlight);
            bool pushTarget = pushedHighlights.Any(other => ReferenceEquals(other, item));
            bool hovered = !dragActive && ReferenceEquals(item, hoverItem);

            border.BorderThickness = new Thickness(swapTarget || pushTarget || hovered || dragging ? 3 : 2);
            border.BorderBrush = swapTarget || pushTarget
                ? AccentBrush
                : dragging ? DragBorderBrush : NormalBorderBrush(item);
            border.Background = NormalBackground(item);
            border.Opacity = dragging ? 0.97 : 1;
            border.Effect = dragging
                ? new DropShadowEffect
                {
                    BlurRadius = 18,
                    ShadowDepth = 4,
                    Direction = 270,
                    Color = Colors.Black,
                    Opacity = 0.35
                }
                : null;
            Panel.SetZIndex(border, dragging ? 10 : 0);
        }
    }

    private static Brush NormalBackground(ScreenLayoutItem item) => new SolidColorBrush(item.IsRemote
        ? Color.FromArgb(220, 32, 145, 112)
        : Color.FromArgb(220, 62, 126, 214));

    private static Brush NormalBorderBrush(ScreenLayoutItem item) => new SolidColorBrush(item.IsRemote
        ? Color.FromRgb(20, 99, 76)
        : Color.FromRgb(35, 77, 138));

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseLeftButtonUp(eventArgs);

        ScreenLayoutItem? dragged = draggedItem;
        bool wasActive = dragActive;
        bool changed = wasActive && movedDuringDrag && dragged is not null;

        draggedItem = null;
        dragActive = false;
        movedDuringDrag = false;
        swapHighlight = null;
        pushedHighlights.Clear();
        hoverItem = null;
        HideGuides();
        ReleaseMouseCapture();
        eventArgs.Handled = true;

        if (!changed || dragged is null)
        {
            RefreshVisuals();
            if (wasActive)
            {
                lastHint = null;
                DragHintChanged?.Invoke(null);
            }

            dragStart.Clear();
            return;
        }

        // 归位动画的起点：松手瞬间屏幕上看到的模型位置。
        var before = items.ToDictionary(item => item, item => (item.X, item.Y));

        // 落点说了算：盖住某块就换位，只是压到就把挡路的让开——绝不整块弹回原位。
        var outcome = ScreenLayoutConstraint.ResolveDrop(dragged, items, dragStartX, dragStartY,
            dragged.X - dragStartX, dragged.Y - dragStartY);

        RefreshVisuals();
        lastHint = null;
        DragHintChanged?.Invoke(null);

        if (outcome != ScreenLayoutConstraint.DropOutcome.Unchanged)
        {
            AnimateSettle(before);
        }

        // 只平移、不缩放：松手后整个画布如果重算比例，所有块会一起缩放位移，看着像在跳。
        EnsureVisible();
        dragStart.Clear();
        LayoutChanged?.Invoke();
    }

    protected override void OnLostMouseCapture(MouseEventArgs eventArgs)
    {
        base.OnLostMouseCapture(eventArgs);
        // 拖动途中被切走焦点 / Alt+Tab：按取消处理，把排列恢复成拖动前，不留半截状态。
        if (draggedItem is not null)
        {
            CancelDrag();
        }
    }

    /// <summary>
    /// 取消正在进行的拖动（Esc / 失去捕获）：回到拖动前的布局，不触发 LayoutChanged。
    /// 返回 false 表示当前没有在拖动。
    /// </summary>
    public bool CancelDrag()
    {
        if (draggedItem is null)
        {
            return false;
        }

        bool wasActive = dragActive;
        if (movedDuringDrag)
        {
            foreach (var (item, position) in dragStart)
            {
                item.X = position.X;
                item.Y = position.Y;
            }
        }

        draggedItem = null;
        dragActive = false;
        movedDuringDrag = false;
        swapHighlight = null;
        pushedHighlights.Clear();
        hoverItem = null;
        dragStart.Clear();
        lastHint = null;
        HideGuides();
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        RefreshVisuals();
        UpdatePositions();
        if (wasActive)
        {
            DragHintChanged?.Invoke(null);
        }

        return true;
    }

    /// <summary>松手后让被交换 / 被挤开的屏幕滑到新位置，而不是瞬间闪现。</summary>
    private void AnimateSettle(Dictionary<ScreenLayoutItem, (double X, double Y)> before)
    {
        StopSettleAnimation();
        bool anyMoved = false;
        foreach (var item in items)
        {
            if (before.TryGetValue(item, out var from) &&
                (Math.Abs(from.X - item.X) > 1e-6 || Math.Abs(from.Y - item.Y) > 1e-6))
            {
                anyMoved = true;
                break;
            }
        }

        if (!anyMoved)
        {
            return;
        }

        var targets = items.ToDictionary(item => item, item => (item.X, item.Y));
        displayOverride = new Dictionary<ScreenLayoutItem, (double X, double Y)>(before);
        var stopwatch = Stopwatch.StartNew();
        settleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render,
            (_, _) =>
            {
                double t = Math.Clamp(stopwatch.Elapsed.TotalMilliseconds / SettleMilliseconds, 0, 1);
                double k = t * t * (3 - 2 * t);
                foreach (var item in items)
                {
                    var from = before[item];
                    var to = targets[item];
                    displayOverride![item] = (from.X + (to.X - from.X) * k, from.Y + (to.Y - from.Y) * k);
                }

                if (t >= 1)
                {
                    StopSettleAnimation();
                }

                UpdatePositions();
            }, Dispatcher);
        settleTimer.Start();
        UpdatePositions();
    }

    private void StopSettleAnimation()
    {
        settleTimer?.Stop();
        settleTimer = null;
        displayOverride = null;
    }

    /// <summary>
    /// 保证所有屏幕都看得见。比例需要变化时做一段短过渡：
    /// 一次性跳变会让整个视野「唰」地缩放一下，看着像画面在抽搐。
    /// </summary>
    private void EnsureVisible()
    {
        if (items.Count == 0 || ActualWidth <= CanvasPadding * 2 || ActualHeight <= CanvasPadding * 2)
        {
            return;
        }

        double minX = items.Min(item => item.X);
        double minY = items.Min(item => item.Y);
        double width = items.Max(item => item.X + item.WidthInches) - minX;
        double height = items.Max(item => item.Y + item.HeightInches) - minY;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double fit = Math.Min(MaximumScale, Math.Min((ActualWidth - CanvasPadding * 2) / width,
            (ActualHeight - CanvasPadding * 2) / height));
        // 只缩不放：排列变窄时不趁机放大，用户会觉得画面莫名其妙变大。
        double targetScale = Math.Min(scale, fit);
        double targetOriginX = (ActualWidth - width * targetScale) / 2 - minX * targetScale;
        double targetOriginY = (ActualHeight - height * targetScale) / 2 - minY * targetScale;

        if (Math.Abs(targetScale - scale) < 0.5)
        {
            scale = targetScale;
            originX = targetOriginX;
            originY = targetOriginY;
            UpdatePositions();
            return;
        }

        AnimateView(targetScale, targetOriginX, targetOriginY);
    }

    /// <summary>把缩放与原点在 ~150ms 内平滑过渡到目标值（缓入缓出）。</summary>
    private void AnimateView(double targetScale, double targetOriginX, double targetOriginY)
    {
        double fromScale = scale;
        double fromX = originX;
        double fromY = originY;
        var stopwatch = Stopwatch.StartNew();
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) =>
            {
                double t = Math.Clamp(stopwatch.Elapsed.TotalMilliseconds / 150, 0, 1);
                double k = t * t * (3 - 2 * t);
                scale = fromScale + (targetScale - fromScale) * k;
                originX = fromX + (targetOriginX - fromX) * k;
                originY = fromY + (targetOriginY - fromY) * k;
                if (t >= 1)
                {
                    scale = targetScale;
                    originX = targetOriginX;
                    originY = targetOriginY;
                    timer?.Stop();
                }

                UpdatePositions();
            }, Dispatcher);
        timer.Start();
    }

    private void FitItems()
    {
        if (items.Count == 0 || ActualWidth <= CanvasPadding * 2 || ActualHeight <= CanvasPadding * 2)
        {
            return;
        }

        double minX = items.Min(item => item.X);
        double minY = items.Min(item => item.Y);
        double width = items.Max(item => item.X + item.WidthInches) - minX;
        double height = items.Max(item => item.Y + item.HeightInches) - minY;
        scale = Math.Min(MaximumScale, Math.Min((ActualWidth - CanvasPadding * 2) / width,
            (ActualHeight - CanvasPadding * 2) / height));
        originX = (ActualWidth - width * scale) / 2 - minX * scale;
        originY = (ActualHeight - height * scale) / 2 - minY * scale;
        UpdatePositions();
    }

    private void UpdatePositions()
    {
        foreach (var (item, child) in visuals)
        {
            double x = item.X;
            double y = item.Y;
            if (displayOverride is not null && displayOverride.TryGetValue(item, out var shown))
            {
                x = shown.X;
                y = shown.Y;
            }

            child.Width = Math.Max(32, item.WidthInches * scale);
            child.Height = Math.Max(32, item.HeightInches * scale);
            SetLeft(child, originX + x * scale);
            SetTop(child, originY + y * scale);
        }
    }

    private Border? FindVisualParent(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, this) && current is not Border)
        {
            current = VisualTreeHelper.GetParent(current);
        }

        // 走到画布本身（点在空白处）或外部容器（XAML 的外层 Border）都不算命中某块屏幕。
        return current is null || ReferenceEquals(current, this) ? null : visuals.ContainsValue((Border)current)
            ? (Border)current
            : null;
    }
}
