using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NextShare.Windows.Layout;

namespace NextShare.App;

public sealed class ScreenLayoutCanvas : Canvas
{
    private const double MaximumScale = 80;
    private const double CanvasPadding = 24;
    private readonly List<ScreenLayoutItem> items = [];
    private ScreenLayoutItem? draggedItem;
    private Point dragOffset;
    private bool movedDuringDrag;
    private double lastValidX;
    private double lastValidY;
    private double scale = MaximumScale;
    private double originX = CanvasPadding;
    private double originY = CanvasPadding;

    /// <summary>拖动结束后触发，宿主据此重新推导穿越方向。</summary>
    public event Action? LayoutChanged;

    public void SetItems(IEnumerable<ScreenLayoutItem> layoutItems)
    {
        items.Clear();
        items.AddRange(layoutItems);
        Children.Clear();
        draggedItem = null;
        foreach (var item in items)
        {
            var rectangle = new Border
            {
                Background = new SolidColorBrush(item.IsRemote
                    ? Color.FromArgb(220, 32, 145, 112)
                    : Color.FromArgb(220, 62, 126, 214)),
                BorderBrush = new SolidColorBrush(item.IsRemote
                    ? Color.FromRgb(20, 99, 76)
                    : Color.FromRgb(35, 77, 138)),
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
            Children.Add(rectangle);
        }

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

        draggedItem = item;
        movedDuringDrag = false;
        lastValidX = item.X;
        lastValidY = item.Y;
        Point position = eventArgs.GetPosition(this);
        dragOffset = new Point(position.X - (originX + item.X * scale),
            position.Y - (originY + item.Y * scale));
        CaptureMouse();
        eventArgs.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs eventArgs)
    {
        base.OnMouseMove(eventArgs);
        if (draggedItem is null)
        {
            return;
        }

        Point position = eventArgs.GetPosition(this);
        double pixelX = position.X - dragOffset.X;
        double pixelY = position.Y - dragOffset.Y;
        double maxX = Math.Max(CanvasPadding, ActualWidth - CanvasPadding - draggedItem.WidthInches * scale);
        double maxY = Math.Max(CanvasPadding, ActualHeight - CanvasPadding - draggedItem.HeightInches * scale);
        double proposedX = (Math.Clamp(pixelX, CanvasPadding, maxX) - originX) / scale;
        double proposedY = (Math.Clamp(pixelY, CanvasPadding, maxY) - originY) / scale;

        // 不允许屏幕互相遮挡：贴到相邻屏幕就沿着它滑动，而不是压上去。
        var resolved = ScreenLayoutConstraint.ResolveMove(draggedItem, items, proposedX, proposedY,
            lastValidX, lastValidY);
        draggedItem.X = resolved.X;
        draggedItem.Y = resolved.Y;
        lastValidX = resolved.X;
        lastValidY = resolved.Y;
        movedDuringDrag = true;
        UpdatePositions();
        eventArgs.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseLeftButtonUp(eventArgs);
        bool changed = movedDuringDrag;
        draggedItem = null;
        movedDuringDrag = false;
        ReleaseMouseCapture();
        eventArgs.Handled = true;
        if (changed)
        {
            LayoutChanged?.Invoke();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs eventArgs)
    {
        base.OnLostMouseCapture(eventArgs);
        draggedItem = null;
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
        foreach (var child in Children.OfType<Border>())
        {
            if (child.DataContext is ScreenLayoutItem item)
            {
                child.Width = Math.Max(32, item.WidthInches * scale);
                child.Height = Math.Max(32, item.HeightInches * scale);
                SetLeft(child, originX + item.X * scale);
                SetTop(child, originY + item.Y * scale);
            }
        }
    }

    private static Border? FindVisualParent(DependencyObject source)
    {
        DependencyObject current = source;
        while (current is not null && current is not Border)
        {
            current = VisualTreeHelper.GetParent(current);
        }

        return current as Border;
    }
}
