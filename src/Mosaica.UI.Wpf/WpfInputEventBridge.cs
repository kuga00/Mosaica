using System.Windows;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Wpf;

/// <summary>
/// Converts normalized WPF event values into the pure reducer and adapter
/// requests.  Actual handlers and the runtime harness share this entry point.
/// </summary>
internal sealed class WpfInputEventBridge
{
    private readonly MapInputInteraction _interaction = new();
    private Point _lastPointer;
    private readonly Func<bool> _isAttached;
    private readonly Func<bool> _captureMouse;
    private readonly Action _releaseMouseCapture;
    private readonly Func<Point, bool> _tryAttribution;
    private readonly Func<MapSnapshot> _snapshot;
    private readonly Func<MapCamera, bool> _requestCamera;
    private readonly Func<MapViewport, bool> _requestViewport;
    private readonly Action<Exception> _recordFault;
    private readonly Func<WheelCameraVersion?>? _readWheelVersion;
    private readonly Func<WheelStepRequest, WheelStepResult?>? _requestWheel;
    private object? _ordinaryReleaseEpoch;
    private bool _disposed;

    internal WpfInputEventBridge(
        Func<bool> isAttached,
        Func<bool> captureMouse,
        Action releaseMouseCapture,
        Func<Point, bool> tryAttribution,
        Func<MapSnapshot> snapshot,
        Func<MapCamera, bool> requestCamera,
        Func<MapViewport, bool> requestViewport,
        Action<Exception> recordFault,
        Func<WheelCameraVersion?>? readWheelVersion = null,
        Func<WheelStepRequest, WheelStepResult?>? requestWheel = null)
    {
        _isAttached = isAttached ?? throw new ArgumentNullException(nameof(isAttached));
        _captureMouse = captureMouse ?? throw new ArgumentNullException(nameof(captureMouse));
        _releaseMouseCapture = releaseMouseCapture ?? throw new ArgumentNullException(nameof(releaseMouseCapture));
        _tryAttribution = tryAttribution ?? throw new ArgumentNullException(nameof(tryAttribution));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _requestCamera = requestCamera ?? throw new ArgumentNullException(nameof(requestCamera));
        _requestViewport = requestViewport ?? throw new ArgumentNullException(nameof(requestViewport));
        _recordFault = recordFault ?? throw new ArgumentNullException(nameof(recordFault));
        _readWheelVersion = readWheelVersion;
        _requestWheel = requestWheel;
    }

    internal bool IsDraggingForTesting => _interaction.IsPanning;

    internal bool OnMouseDown(Point point, bool allowCaptureFallback = false)
    {
        if (_disposed || !_isAttached()) return false;
        try
        {
            ResetWheel();
            if (_tryAttribution(point)) return true;
            _interaction.AdvancePanEpoch();
            _interaction.ActivatePan();
            _lastPointer = point;
            // A real WPF MouseDown supplies a capture-capable MouseDevice. The
            // automated proof invokes the same bridge entry outside that input
            // pipeline, so it may explicitly opt into a reducer-only fallback
            // while retaining the production handler's normal capture path.
            if (_captureMouse() || allowCaptureFallback) return true;
            _interaction.EndPan();
            return false;
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnMouseMove(Point point, bool leftButtonPressed)
    {
        if (_disposed || !_isAttached() || !leftButtonPressed) return false;
        try
        {
            var snapshot = _snapshot();
            if (!_interaction.IsPanning || point == _lastPointer) return false;
            var center = MapInputInteraction.DragCenter(
                MapInputInteraction.SnapshotViewport(snapshot),
                new ScreenPoint(_lastPointer.X, _lastPointer.Y), new ScreenPoint(point.X, point.Y),
                subtractBeforeAdding: true);
            var camera = new MapCamera(center, snapshot.Camera.Zoom);
            _lastPointer = point;
            return _requestCamera(camera);
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnMouseUp()
    {
        if (_disposed || !_interaction.IsPanning) return false;
        try
        {
            _interaction.EndPan();
            var previous = _ordinaryReleaseEpoch;
            _ordinaryReleaseEpoch = _interaction.Epoch;
            try { _releaseMouseCapture(); }
            finally { _ordinaryReleaseEpoch = previous; }
            return true;
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal void OnCaptureLost()
    {
        if (_disposed) return;
        if (!_interaction.IsPanning && ReferenceEquals(_ordinaryReleaseEpoch, _interaction.Epoch)) return;
        try
        {
            ResetWheel();
            _interaction.EndPan();
            _releaseMouseCapture();
        }
        catch (Exception exception) { _recordFault(exception); }
    }

    internal bool OnMouseWheel(Point point, int delta)
    {
        if (_disposed || !_isAttached()) return false;
        try
        {
            return _readWheelVersion is not null && _requestWheel is not null
                && _interaction.HandleWheel(delta / 120d, new ScreenPoint(point.X, point.Y),
                    _readWheelVersion, _requestWheel);
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnSizeChanged(double width, double height, double deviceScale)
    {
        if (_disposed || !double.IsFinite(width) || !double.IsFinite(height)
            || width < 0 || height < 0) return false;
        try { return _requestViewport(new MapViewport(width, height, deviceScale)); }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnDpiChanged(
        double oldScale,
        double newScale,
        double logicalWidth,
        double logicalHeight)
    {
        if (_disposed || !double.IsFinite(oldScale) || !double.IsFinite(newScale)
            || oldScale <= 0 || newScale <= 0 || oldScale == newScale)
            return false;
        return OnSizeChanged(logicalWidth, logicalHeight, newScale);
    }

    internal bool OnProgrammaticCamera(MapCamera camera) =>
        !_disposed && _requestCamera(camera);

    internal bool OnProgrammaticViewport(MapViewport viewport) =>
        !_disposed && _requestViewport(viewport);

    internal void Dispose()
    {
        _disposed = true;
        ResetWheel();
        _interaction.EndPan();
    }

    internal void ResetWheel() => _interaction.ResetWheel();
}
