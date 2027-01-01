using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private ClickPress? _clickPress;
    private ClickPress? _touchClickPress;
    private ViewportMetrics? _hitViewport;
    private TopLevel? _hitTopLevel;
    private sealed record ClickPress(IPointer Pointer, Point Point, PresentationHandler Handler,
        DisplayedMapHitEvidence Evidence, MapContent? Content);

    private IReadOnlyList<MapOverlay> HitTestDisplayedOverlays(double x, double y, double tolerance)
    {
        EnsureUiThread();
        return ReadHitEvidence()?.HitTest(x, y, tolerance) ?? Array.Empty<MapOverlay>();
    }

    private DisplayedMapHitEvidence? ReadHitEvidence()
    {
        if (_compositionHandler?.HitEvidence is not { } evidence || _disposed || DirectAdapterFramesForTesting
            || evidence.Viewport.Metrics.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || evidence.Viewport.Metrics.DeviceScale != GetRenderScaling()) return null;
        return evidence;
    }

    private ClickPress? BeginMapClick(IPointer pointer, Point point)
        => _styleEntryModel is { } model && _compositionHandler is { } handler
            && ReadHitEvidence() is { } evidence && evidence.Contains(point.X, point.Y)
            ? new(pointer, point, handler, evidence, model.Snapshot.Content) : null;

    private void FinishMapClick(ClickPress press, double tolerance)
    {
        if (_styleEntryModel is not { } model || !IsCurrent()) return;
        var x = press.Point.X;
        var y = press.Point.Y;
        var args = new MapClickedEventArgs(press.Evidence.Location(x, y), press.Evidence.HitTest(x, y, tolerance));
        PostNotification(() => model.PublishClick(args, IsCurrent, error => _notificationSubscriberFault ??= error));

        bool IsCurrent() => !_disposed && ReferenceEquals(press.Handler, _compositionHandler)
            && ReferenceEquals(press.Content, model.Snapshot.Content)
            && (press.Evidence.Epoch == press.Handler.HitEpoch || press.Handler.HitEvidence?.Stamp == press.Evidence.Stamp);
    }

    private void ObserveHitViewport(SizeD size, double scale)
    {
        var metrics = new ViewportMetrics(size, scale);
        if (_hitViewport == metrics) return;
        var hadViewport = _hitViewport is not null;
        _hitViewport = metrics;
        if (hadViewport) _compositionHandler?.InvalidateHitEvidence();
    }

    private void OnHitScalingChanged(object? sender, EventArgs e)
    {
        var metrics = new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
        RetireIncompatibleLateSingles(_presentationAdapter?.SnapshotForPanRelease, metrics);
        ObserveHitViewport(metrics.LogicalSize, metrics.DeviceScale);
    }

    private void DetachHitScaling()
    {
        if (_hitTopLevel is { } topLevel) topLevel.ScalingChanged -= OnHitScalingChanged;
        _hitTopLevel = null;
        _hitViewport = null;
    }
}
