using System.Windows.Media;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Wpf;

internal sealed partial class WpfMap
{
    private ClickPress? _mouseClick;
    private ClickPress? _touchClick;
    private ulong _clickEpoch;

    private sealed record ClickPress(ScreenPoint Point, MapClickedEventArgs Args, ulong Epoch);

    internal void InvalidateClicks()
    {
        _clickEpoch++;
        _mouseClick = _touchClick = null;
    }

    private ViewportSnapshot? ReadClickViewport(MapSnapshot snapshot)
    {
        if (_closing || !snapshot.IsRunning || _adapter.DisplayedViewport(snapshot) is not { } viewport
            || viewport.Metrics.LogicalSize.Width != ActualWidth || viewport.Metrics.LogicalSize.Height != ActualHeight
            || viewport.Metrics.DeviceScale != VisualTreeHelper.GetDpi(this).DpiScaleX)
            return null;
        return viewport;
    }

    private bool ContainsClickPoint(double x, double y) =>
        x >= 0 && y >= 0 && x < ActualWidth && y < ActualHeight;

    private IReadOnlyList<MapOverlay> HitTestDisplayedOverlays(double x, double y, double tolerance)
    {
        Dispatcher.VerifyAccess();
        return ReadClickViewport(Snapshot) is not null && ContainsClickPoint(x, y)
            ? HitOverlays(x, y, tolerance) : Array.Empty<MapOverlay>();
    }

    private IReadOnlyList<MapOverlay> HitOverlays(double x, double y, double tolerance) =>
        _adapter.HitTestOverlays(SKRect.Create((float)ActualWidth, (float)ActualHeight), x, y, tolerance);

    private ClickPress? BeginClick(ScreenPoint point, double tolerance)
    {
        if (ReadClickViewport(Snapshot) is not { } viewport || !ContainsClickPoint(point.X, point.Y))
            return null;
        var args = new MapClickedEventArgs(MapHitGeometry.Location(viewport, point.X, point.Y),
            HitOverlays(point.X, point.Y, tolerance));
        return new(point, args, _clickEpoch);
    }

    private void QueueClick(ClickPress? press)
    {
        if (press is null || !IsCurrent()) return;
        _ = Dispatcher.InvokeAsync(() => _model.PublishClick(press.Args, IsCurrent, ReportFault),
            DispatcherPriority.Normal);

        bool IsCurrent() => press.Epoch == _clickEpoch && ReadClickViewport(Snapshot) is not null;
    }
}
