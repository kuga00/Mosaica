using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.UI.Wpf;

internal sealed partial class WpfMap : Grid, IAsyncDisposable
{
    private readonly Border _mapBackground = new() { IsHitTestVisible = false, Background = Brushes.Transparent };
    private readonly MapBitmap _bitmap = new();
    private readonly TextBlock _attribution = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(4),
        Background = Brushes.White,
        Foreground = Brushes.Black,
    };
    private readonly MapInputInteraction _input = new();
    private readonly PanReleaseVelocity _releaseVelocity = new();
    private readonly OwnedMapContent _content;
    private readonly WpfMapAdapter _adapter;
    private readonly MapModel _model;
    private MapSnapshot? _lastComplete;
    private ScreenPoint _previous;
    private long _pressedAt;
    private GlideRun? _glide;
    private bool _closing;

    private WpfMap(OwnedMapContent content, MapCamera camera, double width, double height)
    {
        _content = content;
        // Keep uncovered areas hit-testable before the first bitmap arrives.
        Background = Brushes.Transparent;
        ClipToBounds = true;
        Children.Add(_mapBackground);
        Children.Add(_bitmap);
        var viewport = new MapViewport(width, height, 1);
        _adapter = new WpfMapAdapter(this, camera, viewport);
        Children.Add(_adapter.OverlayVisual);
        Children.Add(_attribution);
        _model = new MapModel(_adapter, camera, viewport);
        _model.BindOwnedOverlays(_adapter.PrepareOverlays, HitTestDisplayedOverlays);
        _model.PresentationFaulted += (_, args) => ReportFault(args.Exception);
        _model.SetContent(content.Content);
        SizeChanged += (_, _) => UpdateSize();
    }

    internal event Action<MapCamera, ulong, long, double, double, bool>? FramePresented;
    internal event Action<Exception>? Faulted;

    internal MapCamera Camera
    {
        get => _model.Camera;
        set
        {
            var wasClosing = _closing;
            StopGlide();
            CancelTouch();
            if (!wasClosing && _closing) return;
            _model.SetCamera(value);
        }
    }
    internal bool IsPanning => _input.IsPanning || _glide is not null || HasTouchInput || _touchFlick.IsGliding;
    internal bool IsClosing => _closing;
    internal bool IsDrawing => _adapter.IsDrawing;
    internal ulong Revision => _model.Snapshot.Revision;
    internal MapSnapshot Snapshot => _model.Snapshot;
    internal MapModel Map => _model;
    internal string Attribution => _attribution.Text;

    internal static async Task<WpfMap> CreateAsync(MapStyle style, MapCamera camera, double width, double height,
        CancellationToken cancellationToken)
    {
        var content = await style.BuildContentAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new WpfMap(content, camera, width, height);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

    internal ValueTask StartAsync(CancellationToken cancellationToken)
    {
        UpdateSize();
        return _model.StartAsync(cancellationToken);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateSize(newDpi);
    }

    private void UpdateSize(DpiScale? dpi = null)
    {
        if (_closing || _model is null) return;
        var current = _model.Snapshot.Viewport;
        var visualScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var scale = dpi?.DpiScaleX ?? visualScale;
        if (current.Width == ActualWidth && current.Height == ActualHeight && current.DeviceScale == scale) return;

        InvalidateClicks();
        StopGlide();
        CancelTouch();
        if (_closing || ActualWidth <= 0 || ActualHeight <= 0) return;
        // EndPan can notify app code that changes layout before returning.
        var updatedVisualScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (updatedVisualScale != visualScale) scale = updatedVisualScale;
        var viewport = new MapViewport(ActualWidth, ActualHeight, scale);
        if (_model.Snapshot.IsRunning) _adapter.RequestViewport(viewport);
        else _model.SetViewport(viewport);
    }

    internal void MoveBitmap(Matrix transform) => _bitmap.RenderTransform = new MatrixTransform(transform);
    internal void FillBlank(BitmapSource bitmap, Rect bounds, Matrix transform) =>
        _bitmap.FillBlank(bitmap, bounds, transform);
    internal void ClearFill() => _bitmap.ClearFill();
    internal void PresentBitmap(BitmapSource bitmap, Matrix transform, StyleColor? opaqueBackground)
    {
        if (opaqueBackground is { } paint)
        {
            var color = Color.FromRgb(paint.R, paint.G, paint.B);
            if (_mapBackground.Background is not SolidColorBrush brush || brush.Color != color)
            {
                var replacement = new SolidColorBrush(color);
                replacement.Freeze();
                SetMapBackground(replacement);
            }
        }
        else if (!ReferenceEquals(_mapBackground.Background, Brushes.Transparent))
        {
            SetMapBackground(Brushes.Transparent);
        }
        _bitmap.Present(bitmap, transform);
    }

    private void SetMapBackground(Brush brush)
    {
        _mapBackground.Background = brush;
        MapBitmap.InvalidateAndTransform(_mapBackground, Matrix.Identity);
    }

    internal void SetAttribution(string text)
    {
        if (text == _attribution.Text) return;
        _attribution.Text = text;
        MapBitmap.InvalidateAndTransform(_attribution, Matrix.Identity);
    }

    internal void ReportFrame(MapSnapshot snapshot, bool complete, long sequence)
    {
        if (_closing) return;
        if (complete) _lastComplete = snapshot;
        FramePresented?.Invoke(snapshot.Camera, snapshot.Revision, sequence,
            snapshot.Viewport.Width, snapshot.Viewport.Height, complete);
    }

    internal void ReportFault(Exception exception)
    {
        if (!_closing) Faulted?.Invoke(exception);
    }

    internal async Task<byte[]> RenderHeadlessAsync()
    {
        var snapshot = _model.Snapshot;
        if (_lastComplete is not { } complete || !WpfMapAdapter.SameMapInputs(complete, snapshot))
            throw new InvalidOperationException("The current map frame is not complete.");
        // Overlay edits advance the map revision without rebuilding the credits.
        if (snapshot.Attribution.Revision != snapshot.Revision)
            snapshot = MapSnapshot.Create(snapshot.Attribution.Revision, snapshot.IsRunning, snapshot.Camera,
                snapshot.Viewport, snapshot.Content, snapshot.VisibleSourceIds, snapshot.Attribution, snapshot.Overlays);
        await using var renderer = new HeadlessMapRenderer();
        var result = await renderer.RenderAsync(snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(15)));
        if (!result.IsComplete) throw new InvalidOperationException("The headless frame is not complete.");
        return result.ImageBytes.ToArray();
    }

    internal (double X, double Y) WorldAt(Point point)
    {
        var world = new ScreenProjector(MapInputInteraction.SnapshotViewport(_model.Snapshot)).Unproject(ToScreen(point));
        return (world.X, world.Y);
    }

    internal LngLat LocationAt(Point point)
    {
        var (x, y) = WorldAt(point);
        return WebMercator.Unproject(new WorldXY(x, y));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (BlockMouseForTouch(e) || _closing) return;
        var canClick = _glide is null && !_touchFlick.IsGliding && e.ClickCount != 2;
        _mouseClick = null;
        StopTouchGlide();
        StopGlide();
        if (BlockMouseForTouch(e) || _closing || !CaptureMouse()) return;
        var point = ToScreen(e.GetPosition(this));
        _pressedAt = Stopwatch.GetTimestamp();
        _releaseVelocity.Clear();
        _releaseVelocity.Record(TimeSpan.Zero, point, unchecked((uint)e.Timestamp));
        if (e.ClickCount == 2) _input.BeginDoubleClick(point);
        else
        {
            BeginPan(point);
            if (canClick && IsMouseCaptured) _mouseClick = BeginClick(point, 4);
        }
        e.Handled = true;
    }

    private void BeginPan(ScreenPoint origin)
    {
        _input.ResetWheel();
        _input.ActivatePan();
        _previous = origin;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (BlockMouseForTouch(e) || _closing || (!_input.IsPanning && _input.DoubleClickOrigin is null)) return;
        var point = ToScreen(e.GetPosition(this));
        if (_mouseClick is { } click && click.Point != point) _mouseClick = null;
        if (_input.DoubleClickOrigin is { } origin)
        {
            e.Handled = true;
            if (_input.IsWithinDoubleClickDragTolerance(point)) return;
            _input.CancelDoubleClick();
            BeginPan(origin);
        }
        var snapshot = _model.Snapshot;
        var center = MapInputInteraction.DragCenter(MapInputInteraction.SnapshotViewport(snapshot),
            _previous, point, subtractBeforeAdding: true);
        _releaseVelocity.Record(Stopwatch.GetElapsedTime(_pressedAt), point, unchecked((uint)e.Timestamp));
        _previous = point;
        _adapter.RequestCamera(new MapCamera(center, snapshot.Camera.Zoom));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (BlockMouseForTouch(e)) return;
        if (_input.DoubleClickOrigin is not null)
        {
            var anchor = ToScreen(e.GetPosition(this));
            bool zoom = !_closing && IsMouseCaptured && _input.IsWithinDoubleClickDragTolerance(anchor);
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            CancelDoubleClick();
            if (zoom && !_closing)
            {
                _input.ResetWheel();
                _adapter.SubmitWheel(WheelStepRequest.ForDoubleClick(shift, anchor));
            }
            e.Handled = true;
            return;
        }
        if (!_input.IsPanning) return;
        var point = ToScreen(e.GetPosition(this));
        var press = _mouseClick;
        _mouseClick = null;
        var clicked = !_closing && IsMouseCaptured && press?.Point == point;
        _input.EndPan();
        var gliding = !_closing && IsMouseCaptured && StartGlide(point, unchecked((uint)e.Timestamp));
        if (!gliding) EndPan();
        ReleaseMouseCapture();
        if (clicked && !gliding) QueueClick(press);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _mouseClick = null;
        _input.CancelDoubleClick();
        _releaseVelocity.Clear();
        if (_input.IsPanning) EndPan();
    }

    private void CancelDoubleClick()
    {
        if (_input.DoubleClickOrigin is null) return;
        _input.CancelDoubleClick();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void EndPan()
    {
        _input.EndPan();
        if (!_closing) _adapter.EndPan();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (BlockMouseForTouch(e) || _closing || _input.IsPanning) return;
        StopTouchGlide();
        StopGlide();
        if (BlockMouseForTouch(e) || _closing) return;
        CancelDoubleClick();
        if (BlockMouseForTouch(e) || _closing) return;
        e.Handled = _input.HandleWheel(e.Delta / 120.0, ToScreen(e.GetPosition(this)),
            _adapter.WheelStepInput.ReadVersion, _adapter.SubmitWheel);
    }

    private static ScreenPoint ToScreen(Point point) => new(point.X, point.Y);

    private bool StartGlide(ScreenPoint point, uint inputTimestamp)
    {
        var velocity = _releaseVelocity.AtRelease(Stopwatch.GetElapsedTime(_pressedAt), point, inputTimestamp);
        if (MapPanDecay.TryCreate(velocity) is not { } decay) return false;

        _glide = new GlideRun(decay, MapInputInteraction.SnapshotViewport(_model.Snapshot), Stopwatch.GetTimestamp());
        CompositionTarget.Rendering += TickGlide;
        return true;
    }

    private void TickGlide(object? sender, EventArgs args)
    {
        if (_glide is not { } run || _closing || args is not RenderingEventArgs frame
            || run.LastFrame == frame.RenderingTime)
            return;
        run.LastFrame = frame.RenderingTime;
        var (offset, running) = run.Decay.At(Stopwatch.GetElapsedTime(run.Started));
        var center = MapInputInteraction.DragCenter(run.Basis, default, offset, subtractBeforeAdding: false);
        _adapter.RequestCamera(new MapCamera(center, run.Basis.Camera.Zoom));
        if (!running && ReferenceEquals(_glide, run)) StopGlide();
    }

    private void StopGlide()
    {
        if (_glide is null) return;
        _glide = null;
        CompositionTarget.Rendering -= TickGlide;
        if (!_closing) _adapter.EndPan();
    }

    private sealed class GlideRun(MapPanDecay decay, ViewportSnapshot basis, long started)
    {
        internal MapPanDecay Decay { get; } = decay;
        internal ViewportSnapshot Basis { get; } = basis;
        internal long Started { get; } = started;
        internal TimeSpan? LastFrame { get; set; }
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        InvalidateClicks();
        StopGlide();
        CancelTouch(releaseCaptures: true);
        _input.CancelDoubleClick();
        if (IsMouseCaptured) ReleaseMouseCapture();
        try { await _model.DisposeAsync(); }
        finally { await _content.DisposeAsync(); }
    }
}
