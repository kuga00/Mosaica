using System.Windows;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Wpf;

/// <summary>
/// Converts normalized WPF event values into the pure reducer and adapter
/// requests.  Actual handlers and the runtime harness share this entry point.
/// </summary>
internal sealed class WpfInputEventBridge
{
    private readonly WpfInputReducer _reducer = new();
    private readonly Func<bool> _isAttached;
    private readonly Func<bool> _captureMouse;
    private readonly Action _releaseMouseCapture;
    private readonly Func<Point, bool> _tryAttribution;
    private readonly Func<MapSnapshot> _snapshot;
    private readonly Func<MapCamera, bool> _requestCamera;
    private readonly Func<MapViewport, bool> _requestViewport;
    private readonly Action<Exception> _recordFault;
    private bool _disposed;

    internal WpfInputEventBridge(
        Func<bool> isAttached,
        Func<bool> captureMouse,
        Action releaseMouseCapture,
        Func<Point, bool> tryAttribution,
        Func<MapSnapshot> snapshot,
        Func<MapCamera, bool> requestCamera,
        Func<MapViewport, bool> requestViewport,
        Action<Exception> recordFault)
    {
        _isAttached = isAttached ?? throw new ArgumentNullException(nameof(isAttached));
        _captureMouse = captureMouse ?? throw new ArgumentNullException(nameof(captureMouse));
        _releaseMouseCapture = releaseMouseCapture ?? throw new ArgumentNullException(nameof(releaseMouseCapture));
        _tryAttribution = tryAttribution ?? throw new ArgumentNullException(nameof(tryAttribution));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _requestCamera = requestCamera ?? throw new ArgumentNullException(nameof(requestCamera));
        _requestViewport = requestViewport ?? throw new ArgumentNullException(nameof(requestViewport));
        _recordFault = recordFault ?? throw new ArgumentNullException(nameof(recordFault));
    }

    internal bool IsDraggingForTesting => _reducer.IsDragging;

    internal bool OnMouseDown(Point point, bool allowCaptureFallback = false)
    {
        if (_disposed || !_isAttached()) return false;
        try
        {
            if (_tryAttribution(point)) return true;
            _reducer.BeginDrag(point);
            // A real WPF MouseDown supplies a capture-capable MouseDevice. The
            // automated proof invokes the same bridge entry outside that input
            // pipeline, so it may explicitly opt into a reducer-only fallback
            // while retaining the production handler's normal capture path.
            if (_captureMouse() || allowCaptureFallback) return true;
            _reducer.EndDrag();
            return false;
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnMouseMove(Point point, bool leftButtonPressed)
    {
        if (_disposed || !_isAttached() || !leftButtonPressed) return false;
        try
        {
            if (!_reducer.TryReduceDrag(_snapshot(), point, out var camera)) return false;
            return _requestCamera(camera);
        }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal bool OnMouseUp()
    {
        if (_disposed || !_reducer.IsDragging) return false;
        try { _reducer.EndDrag(); _releaseMouseCapture(); return true; }
        catch (Exception exception) { _recordFault(exception); return false; }
    }

    internal void OnCaptureLost()
    {
        if (_disposed) return;
        try
        {
            _reducer.EndDrag();
            _releaseMouseCapture();
        }
        catch (Exception exception) { _recordFault(exception); }
    }

    internal bool OnMouseWheel(Point point, int delta)
    {
        if (_disposed || !_isAttached()) return false;
        try
        {
            if (!_reducer.TryReduceWheel(_snapshot(), point, delta, out var camera)) return false;
            return _requestCamera(camera);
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
        _reducer.EndDrag();
    }
}
