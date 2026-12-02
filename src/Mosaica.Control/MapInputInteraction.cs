using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

/// <summary>Logical pan state and camera math; capture and presentation belong to the caller.</summary>
internal sealed class MapInputInteraction
{
    internal object Epoch { get; private set; } = new();
    internal bool IsPanning { get; private set; }
    internal ScreenPoint? DoubleClickOrigin { get; private set; }
    private double _wheelRemainder;
    internal double WheelRemainderForTesting => _wheelRemainder;
    private WheelCameraVersion? _wheelVersion;
    private ulong _wheelEpoch;
    private bool _wheelProcessing;
    private Queue<(ulong Epoch, double Delta, ScreenPoint Anchor)>? _wheelPending;

    internal ulong WheelEpoch => _wheelEpoch;
    internal bool IsHandlingWheel => _wheelProcessing;
    internal bool HasQueuedWheel => _wheelPending is { Count: > 0 };

    internal void ResetWheel()
    {
        _wheelRemainder = 0;
        _wheelVersion = null;
        _wheelEpoch++;
        _wheelPending?.Clear();
    }

    internal bool HandleWheel(double delta, ScreenPoint anchor, Func<WheelCameraVersion?> read,
        Func<WheelStepRequest, WheelStepResult?> submit)
    {
        if (!double.IsFinite(delta) || delta == 0) return false;
        if (_wheelProcessing)
        {
            (_wheelPending ??= new()).Enqueue((_wheelEpoch, delta, anchor));
            return true;
        }
        _wheelProcessing = true;
        try
        {
            var handled = HandleOneWheel(_wheelEpoch, delta, anchor, read, submit);
            while (_wheelPending is { } pending && pending.TryDequeue(out var next))
            {
                if (next.Epoch == _wheelEpoch)
                    HandleOneWheel(next.Epoch, next.Delta, next.Anchor, read, submit);
            }
            return handled;
        }
        catch
        {
            ResetWheel();
            throw;
        }
        finally
        {
            _wheelPending?.Clear();
            _wheelProcessing = false;
        }
    }

    private bool HandleOneWheel(ulong epoch, double delta, ScreenPoint anchor,
        Func<WheelCameraVersion?> read, Func<WheelStepRequest, WheelStepResult?> submit)
    {
        var version = read();
        if (epoch != _wheelEpoch) return false;
        var previous = version == _wheelVersion && Math.Sign(_wheelRemainder) == Math.Sign(delta)
            ? _wheelRemainder : 0;
        var accumulated = SplitSteps(delta + previous);
        if (accumulated.Count == 0)
        {
            _wheelRemainder = accumulated.Remainder;
            _wheelVersion = version;
            return true;
        }
        var single = SplitSteps(delta);
        var result = submit(new WheelStepRequest(accumulated, single, version, anchor));
        if (epoch != _wheelEpoch) return result.HasValue;
        if (result is not { } settled)
        {
            _wheelRemainder = 0;
            _wheelVersion = null;
            return false;
        }
        _wheelRemainder = settled.UsedAccumulated ? accumulated.Remainder : single.Remainder;
        _wheelVersion = settled.Version;
        return true;
    }

    private static WheelSteps SplitSteps(double delta)
    {
        var magnitude = Math.Abs(delta);
        var whole = Math.Truncate(magnitude);
        var fraction = magnitude - whole;
        if (1 - fraction <= 1e-12) { whole++; fraction = 0; }
        var sign = Math.Sign(delta);
        return new(sign * (int)Math.Min(whole, 121), fraction == 0 ? 0 : sign * fraction);
    }

    internal void AdvancePanEpoch() => Epoch = new object();
    internal void ActivatePan() => IsPanning = true;
    internal void EndPan() => IsPanning = false;

    internal void BeginDoubleClick(ScreenPoint origin) => DoubleClickOrigin = origin;

    internal bool IsWithinDoubleClickDragTolerance(ScreenPoint point) =>
        DoubleClickOrigin is { } origin && double.Hypot(point.X - origin.X, point.Y - origin.Y) <= 3;

    internal void CancelDoubleClick() => DoubleClickOrigin = null;

    internal static LngLat DragCenter(
        ViewportSnapshot viewport, ScreenPoint previous, ScreenPoint current, bool subtractBeforeAdding)
    {
        var projector = new ScreenProjector(viewport);
        var before = projector.Unproject(previous);
        var after = projector.Unproject(current);
        var center = viewport.Camera.CenterWorld;
        // Keep the original floating-point evaluation order of both adapters.
        return WebMercator.Unproject(subtractBeforeAdding
            ? new WorldXY(center.X + (before.X - after.X), center.Y + (before.Y - after.Y))
            : new WorldXY(center.X + before.X - after.X, center.Y + before.Y - after.Y));
    }

    internal static ViewportSnapshot SnapshotViewport(MapSnapshot snapshot) => new(
        new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
        new ViewportMetrics(
            new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height), snapshot.Viewport.DeviceScale));
}
