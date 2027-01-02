using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Wpf;

internal sealed class WpfOverlayLayer(WpfMap view)
{
    private readonly OverlayVisual _visual = new() { IsHitTestVisible = false };
    private IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? _preparedImages;
    private Request? _desired;
    private Request? _pending;
    private Image? _displayed;
    private ViewportSnapshot? _destination;
    private Task _worker = Task.CompletedTask;
    private ulong _requestSequence;
    private ulong _lastPresented;

    internal FrameworkElement Visual => _visual;

    internal IReadOnlyList<MapOverlay> HitTest(SKRect screenClip, double x, double y, double tolerance)
    {
        if (_displayed is not { } image) return Array.Empty<MapOverlay>();
        var transform = _visual.RenderTransform.Value;
        return MapHitGeometry.HitTestTransformed(image.Raster.Drawn, image.Raster.Clip, screenClip,
            transform.M11, transform.OffsetX, transform.OffsetY, x, y, tolerance);
    }

    internal void Prepare(IReadOnlyList<MapOverlay> overlays)
    {
        view.Dispatcher.VerifyAccess();
        _preparedImages = SkiaMarkerAdornments.Prepare(overlays);
    }

    internal void Update(MapSnapshot snapshot, ViewportSnapshot visible, bool moving, CancellationToken token)
    {
        if (snapshot.Content is null || visible.Metrics.LogicalSize.IsEmpty
            || !snapshot.Overlays.Any(overlay => overlay.IsVisible))
        {
            Reset();
            return;
        }

        _destination = visible;
        Place(visible);

        var last = _desired;
        if (last is not null && MatchesInputs(last, snapshot)
            && (last.Visible == visible || (moving
                && !PanBufferViewport.ShouldRequestWhileMoving(last.Visible, visible, last.Draw.Metrics.LogicalSize))))
            return;

        _desired = _pending = new Request(++_requestSequence, snapshot, visible, PanBufferViewport.Create(snapshot),
            last is not null && ReferenceEquals(last.Snapshot.Overlays, snapshot.Overlays)
                ? last.Images : SkiaMarkerAdornments.CaptureImages(snapshot.Overlays), token);
        if (_worker.IsCompleted) _worker = RenderAsync();
    }

    internal void Place(ViewportSnapshot visible)
    {
        if (_displayed is not { } displayed) return;
        if (displayed.Request.Visible.Metrics != visible.Metrics)
            Clear();
        else
            _visual.RenderTransform = new MatrixTransform(Placement(displayed.Request.Draw, visible));
    }

    internal void EndPan(MapSnapshot snapshot)
    {
        if (_desired is { } request && !view.IsClosing && !request.Token.IsCancellationRequested)
            Update(snapshot, MapInputInteraction.SnapshotViewport(snapshot), moving: false, request.Token);
    }

    // The displayed image stays for a map that returns to the screen.
    internal Task Stop()
    {
        DropRequests();
        return _worker;
    }

    private void Reset()
    {
        DropRequests();
        Clear();
    }

    private void DropRequests()
    {
        _pending = _desired = null;
        _destination = null;
        _lastPresented = _requestSequence;
    }

    internal void Clear()
    {
        if (_displayed is null) return;
        _displayed = null;
        _visual.Present(null, Matrix.Identity);
    }

    private async Task RenderAsync()
    {
        while (_pending is { } request)
        {
            _pending = null;
            try
            {
                var raster = await Task.Run(() => Draw(request));
                if (_destination is not { } destination || !CanPresent(request)) continue;
                _lastPresented = request.Sequence;
                if (raster is null)
                    Clear();
                else
                {
                    _displayed = new Image(request, raster);
                    _visual.Present(raster.Bitmap, Placement(request.Draw, destination));
                }
            }
            catch (Exception error)
            {
                if (CanPresent(request))
                {
                    if (ReferenceEquals(_desired, request)) _desired = null;
                    view.ReportFault(error);
                }
            }
        }
    }

    private bool CanPresent(Request request)
    {
        var snapshot = view.Snapshot;
        return request.Sequence > _lastPresented && !view.IsClosing && !request.Token.IsCancellationRequested
            && snapshot.IsRunning && MatchesViewport(request, snapshot)
            && snapshot.Overlays.Any(overlay => overlay.IsVisible);
    }

    private static bool MatchesInputs(Request request, MapSnapshot snapshot) =>
        MatchesViewport(request, snapshot) && request.Snapshot.Camera.Zoom == snapshot.Camera.Zoom
        && ReferenceEquals(request.Snapshot.Overlays, snapshot.Overlays);

    private static bool MatchesViewport(Request request, MapSnapshot snapshot) =>
        ReferenceEquals(request.Snapshot.Content, snapshot.Content)
        && request.Snapshot.Viewport == snapshot.Viewport;

    private static Raster? Draw(Request request)
    {
        var snapshot = request.Snapshot;
        var metrics = request.Draw.Metrics;
        var size = metrics.LogicalSize;
        if (request.Draw != request.Visible)
            snapshot = MapSnapshot.Create(snapshot.Revision, snapshot.IsRunning, snapshot.Camera,
                new MapViewport(size.Width, size.Height, metrics.DeviceScale), snapshot.Content,
                snapshot.VisibleSourceIds, snapshot.Attribution, snapshot.Overlays);

        var plan = SkiaOverlayRenderer.CreatePlan(snapshot);
        if (plan.Items.Count == 0) return null;
        using var target = SkiaRenderSurface.CreateOwned(metrics);
        target.Canvas.Clear(SKColors.Transparent);
        var drawn = new List<DrawnOverlay>();
        SkiaOverlayRenderer.RenderCapturingDrawn(target, request.Draw, plan, snapshot.Overlays, drawn, request.Images);
        using var pixels = target.OwnedSurface!.PeekPixels();
        // Avoid retaining a bitmap when clipping or transparent paint leaves the surface empty.
        foreach (var pixel in MemoryMarshal.Cast<byte, uint>(pixels.GetPixelSpan()))
        {
            if (pixel == 0) continue;
            var bitmap = MapBitmap.Freeze(pixels, metrics.DeviceScale * 96, metrics.DeviceScale * 96);
            var clip = SKRect.Create((float)Math.Min(size.Width, bitmap.Width), (float)Math.Min(size.Height, bitmap.Height));
            return new Raster(bitmap, clip, drawn.AsReadOnly());
        }
        return null;
    }

    private static Matrix Placement(ViewportSnapshot draw, ViewportSnapshot visible)
    {
        var (scale, x, y) = PanImagePlacement.Scaled(draw, visible);
        return new Matrix(scale, 0, 0, scale, x, y);
    }

    private sealed record Request(ulong Sequence, MapSnapshot Snapshot, ViewportSnapshot Visible, ViewportSnapshot Draw,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? Images, CancellationToken Token);

    private sealed record Raster(BitmapSource Bitmap, SKRect Clip, IReadOnlyList<DrawnOverlay> Drawn);

    private sealed record Image(Request Request, Raster Raster);

    private sealed class OverlayVisual : FrameworkElement
    {
        private BitmapSource? _bitmap;

        internal void Present(BitmapSource? bitmap, Matrix transform)
        {
            _bitmap = bitmap;
            MapBitmap.InvalidateAndTransform(this, transform);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (_bitmap is { } bitmap)
                drawingContext.DrawImage(bitmap, new Rect(0, 0, bitmap.Width, bitmap.Height));
        }
    }
}
