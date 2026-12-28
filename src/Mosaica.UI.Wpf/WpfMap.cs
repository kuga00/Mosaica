using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Wpf;

internal sealed class WpfMap : Grid, IAsyncDisposable
{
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
    private readonly OwnedMapContent _content;
    private readonly WpfMapAdapter _adapter;
    private readonly MapModel _model;
    private MapSnapshot? _lastComplete;
    private ScreenPoint _previous;
    private bool _closing;

    private WpfMap(OwnedMapContent content, MapCamera camera, double width, double height)
    {
        _content = content;
        Background = Brushes.White;
        ClipToBounds = true;
        Children.Add(_bitmap);
        Children.Add(_attribution);
        var viewport = new MapViewport(width, height, 1);
        _adapter = new WpfMapAdapter(this, camera, viewport);
        _model = new MapModel(_adapter, camera, viewport);
        _model.PresentationFaulted += (_, args) => ReportFault(args.Exception);
        _model.SetContent(content.Content);
        SizeChanged += (_, _) => UpdateSize();
    }

    internal event Action<MapCamera, ulong, long, double, double, bool>? FramePresented;
    internal event Action<Exception>? Faulted;

    internal MapCamera Camera
    {
        get => _model.Camera;
        set => _model.SetCamera(value);
    }
    internal bool IsPanning => _input.IsPanning;
    internal bool IsDrawing => _adapter.IsDrawing;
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

    private void UpdateSize()
    {
        if (_closing || ActualWidth <= 0 || ActualHeight <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var viewport = new MapViewport(ActualWidth, ActualHeight, dpi.DpiScaleX);
        if (_model.Snapshot.IsRunning) _adapter.RequestViewport(viewport);
        else _model.SetViewport(viewport);
    }

    internal void MoveBitmap(Matrix transform) => _bitmap.RenderTransform = new MatrixTransform(transform);
    internal void PresentBitmap(BitmapSource bitmap, Matrix transform) => _bitmap.Present(bitmap, transform);

    internal void SetAttribution(string text)
    {
        if (text == _attribution.Text) return;
        _attribution.Text = text;
        MapBitmap.InvalidateAndTransform(_attribution, Matrix.Identity);
    }

    internal void ReportFrame(MapSnapshot snapshot, bool complete, long sequence)
    {
        if (complete) _lastComplete = snapshot;
        FramePresented?.Invoke(snapshot.Camera, snapshot.Revision, sequence,
            snapshot.Viewport.Width, snapshot.Viewport.Height, complete);
    }

    internal void ReportFault(Exception exception) => Faulted?.Invoke(exception);

    internal async Task<byte[]> RenderHeadlessAsync()
    {
        var snapshot = _lastComplete;
        if (snapshot is null || snapshot.Revision != _model.Snapshot.Revision)
            throw new InvalidOperationException("The current map frame is not complete.");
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

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_closing || !CaptureMouse()) return;
        var point = ToScreen(e.GetPosition(this));
        if (e.ClickCount == 2) _input.BeginDoubleClick(point);
        else BeginPan(point);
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
        if (_closing || (!_input.IsPanning && _input.DoubleClickOrigin is null)) return;
        var point = ToScreen(e.GetPosition(this));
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
        _previous = point;
        _adapter.RequestCamera(new MapCamera(center, snapshot.Camera.Zoom));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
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
        EndPan();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _input.CancelDoubleClick();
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
        if (_closing || _input.IsPanning) return;
        CancelDoubleClick();
        e.Handled = _input.HandleWheel(e.Delta / 120.0, ToScreen(e.GetPosition(this)),
            _adapter.WheelStepInput.ReadVersion, _adapter.SubmitWheel);
    }

    private static ScreenPoint ToScreen(Point point) => new(point.X, point.Y);

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        _input.CancelDoubleClick();
        if (IsMouseCaptured) ReleaseMouseCapture();
        try { await _model.DisposeAsync(); }
        finally { await _content.DisposeAsync(); }
    }
}
