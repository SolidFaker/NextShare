using System.Runtime.InteropServices;
using System.Text.Json;
using NextShare.Core.Networking;
using NextShare.Windows.Input;

namespace NextShare.Windows.Layout;

public sealed class ScreenLayoutItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required int WidthPx { get; init; }
    public required int HeightPx { get; init; }
    public required int DensityDpi { get; init; }
    public required bool IsRemote { get; init; }
    public double X { get; set; }
    public double Y { get; set; }
    public double WidthInches => WidthPx / (double)DensityDpi;
    public double HeightInches => HeightPx / (double)DensityDpi;
}

/// <summary>
/// 一次穿越的解算结果：从哪条边进、对应哪块 Windows 屏幕、以及这条边上真正相邻的那一段。
/// </summary>
public sealed record ScreenTransition(HarmonyEdge Edge, System.Drawing.Rectangle Bounds, SpanRange Span);

public sealed class ScreenLayoutService
{
    private sealed record SavedPosition(string Id, double X, double Y);

    private readonly string layoutPath = Path.Combine(AppContext.BaseDirectory, "screen-layout.json");
    private RemoteDisplayInfo? remoteDisplay;

    public void SetRemoteDisplay(RemoteDisplayInfo info)
    {
        remoteDisplay = info;
    }

    public List<ScreenLayoutItem> GetItems(bool useSavedPositions = true)
    {
        var items = new List<ScreenLayoutItem>();
        var monitors = System.Windows.Forms.Screen.AllScreens;
        for (int index = 0; index < monitors.Length; index++)
        {
            var monitor = monitors[index];
            uint dpiX = 96;
            uint dpiY = 96;
            var monitorHandle = MonitorFromPoint(new System.Drawing.Point(
                monitor.Bounds.Left + monitor.Bounds.Width / 2,
                monitor.Bounds.Top + monitor.Bounds.Height / 2), 2);
            GetDpiForMonitor(monitorHandle, 0, out dpiX, out dpiY);
            items.Add(new ScreenLayoutItem
            {
                Id = $"windows-{monitor.DeviceName}",
                Name = $"Windows {index + 1}",
                WidthPx = monitor.Bounds.Width,
                HeightPx = monitor.Bounds.Height,
                DensityDpi = Math.Max(1, (int)dpiX),
                IsRemote = false
            });
        }

        if (remoteDisplay is not null)
        {
            items.Add(new ScreenLayoutItem
            {
                Id = "harmony",
                Name = "HarmonyOS",
                WidthPx = remoteDisplay.Width,
                HeightPx = remoteDisplay.Height,
                DensityDpi = Math.Max(1, remoteDisplay.DensityDpi),
                IsRemote = true
            });
        }

        if (useSavedPositions)
        {
            ApplyPositions(items);
            // 旧版本允许重叠，读到的布局若已经互相遮挡就退回默认排布。
            if (ScreenLayoutConstraint.HasOverlap(items))
            {
                PlaceDefault(items);
            }
        }
        else
        {
            PlaceDefault(items);
        }

        return items;
    }

    public void SaveItems(IEnumerable<ScreenLayoutItem> items)
    {
        var positions = items.Select(item => new SavedPosition(item.Id, item.X, item.Y)).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(layoutPath)!);
        File.WriteAllText(layoutPath, JsonSerializer.Serialize(positions, new JsonSerializerOptions { WriteIndented = true }));
    }

    public ScreenTransition GetTransition()
    {
        return GetTransition(GetItems());
    }

    /// <summary>
    /// 由给定的排列推导穿越方向。传入内存中的条目可以让拖动后立即生效，
    /// 不必等「保存排列」落盘。
    /// </summary>
    public ScreenTransition GetTransition(IList<ScreenLayoutItem> items)
    {
        var remote = items.FirstOrDefault(item => item.IsRemote);
        var primary = items.FirstOrDefault(item => !item.IsRemote);
        if (remote is null || primary is null)
        {
            var fallback = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1, 1);
            return new ScreenTransition(HarmonyEdge.Right, fallback, SpanRange.Whole(fallback));
        }

        var local = items.Where(item => !item.IsRemote).MinBy(item =>
        {
            double deltaX = item.X + item.WidthInches / 2 - remote.X - remote.WidthInches / 2;
            double deltaY = item.Y + item.HeightInches / 2 - remote.Y - remote.HeightInches / 2;
            return deltaX * deltaX + deltaY * deltaY;
        }) ?? primary;
        int monitorIndex = items.IndexOf(local);
        var monitors = System.Windows.Forms.Screen.AllScreens;
        var bounds = monitors[Math.Clamp(monitorIndex, 0, monitors.Length - 1)].Bounds;
        double remoteCenterX = remote.X + remote.WidthInches / 2;
        double remoteCenterY = remote.Y + remote.HeightInches / 2;
        double deltaX = remoteCenterX - local.X - local.WidthInches / 2;
        double deltaY = remoteCenterY - local.Y - local.HeightInches / 2;
        var edge = Math.Abs(deltaX) >= Math.Abs(deltaY)
            ? deltaX >= 0 ? HarmonyEdge.Right : HarmonyEdge.Left
            : deltaY >= 0 ? HarmonyEdge.Bottom : HarmonyEdge.Top;
        return new ScreenTransition(edge, bounds, ComputeSpan(edge, local, remote, bounds));
    }

    /// <summary>
    /// 两块屏幕在公共边上的实际重叠区段，换算成该 Windows 屏幕的像素坐标。
    /// 只在角上相接时退回整条边——否则用户会觉得"怎么推都过不去"。
    /// </summary>
    private static SpanRange ComputeSpan(HarmonyEdge edge, ScreenLayoutItem local, ScreenLayoutItem remote,
        System.Drawing.Rectangle bounds)
    {
        bool vertical = edge is HarmonyEdge.Right or HarmonyEdge.Left;
        double localSize = vertical ? local.HeightInches : local.WidthInches;
        double remoteSize = vertical ? remote.HeightInches : remote.WidthInches;
        double localStart = vertical ? local.Y : local.X;
        double remoteStart = vertical ? remote.Y : remote.X;
        int pixelCount = vertical ? bounds.Height : bounds.Width;
        int pixelStart = vertical ? bounds.Top : bounds.Left;

        if (localSize <= 0 || remoteSize <= 0 || pixelCount <= 0)
        {
            return vertical ? SpanRange.Whole(bounds) : SpanRange.WholeX(bounds);
        }

        double overlapStart = Math.Max(localStart, remoteStart);
        double overlapEnd = Math.Min(localStart + localSize, remoteStart + remoteSize);
        if (overlapEnd - overlapStart < 0.01)
        {
            return vertical ? SpanRange.Whole(bounds) : SpanRange.WholeX(bounds);
        }

        double factor = pixelCount / localSize;
        int start = pixelStart + (int)Math.Ceiling((overlapStart - localStart) * factor);
        int end = pixelStart + (int)Math.Floor((overlapEnd - localStart) * factor) - 1;
        start = Math.Clamp(start, pixelStart, pixelStart + pixelCount - 1);
        end = Math.Clamp(end, start, pixelStart + pixelCount - 1);
        return new SpanRange(start, end);
    }

    private static void PlaceDefault(IEnumerable<ScreenLayoutItem> items)
    {
        double nextX = 0;
        foreach (var item in items)
        {
            item.X = nextX;
            item.Y = 0;
            nextX += item.WidthInches + 0.25;
        }
    }

    private void ApplyPositions(List<ScreenLayoutItem> items)
    {
        var saved = LoadPositions();
        if (saved.Count > 0)
        {
            foreach (var item in items)
            {
                var position = saved.FirstOrDefault(candidate => candidate.Id == item.Id);
                if (position is not null)
                {
                    item.X = position.X;
                    item.Y = position.Y;
                }
            }

            if (items.All(item => saved.Any(candidate => candidate.Id == item.Id)))
            {
                return;
            }
        }

        // 没有保存位置的新屏幕（例如刚配对上的鸿蒙屏）接到最右侧，而不是压在
        // 第一块显示器上。
        foreach (var item in items.Where(item => !saved.Any(candidate => candidate.Id == item.Id)))
        {
            item.X = ScreenLayoutConstraint.NextFreeX(items, item);
            item.Y = 0;
        }
    }

    private List<SavedPosition> LoadPositions()
    {
        try
        {
            return File.Exists(layoutPath)
                ? JsonSerializer.Deserialize<List<SavedPosition>>(File.ReadAllText(layoutPath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    [DllImport("User32.dll")]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);

    [DllImport("Shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
