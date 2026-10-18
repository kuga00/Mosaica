using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

// Explicit CPU raster experiment. Caller owns frame/surface and must not use them concurrently.
// No borrowed images escape: gate covers retirement, the whole draw, and owner disposal.
internal sealed class TileLayerPresentationContext : IDisposable
{
    private readonly object _gate = new();
    private readonly SkiaTileLayerImages _images;
    private bool _active;
    private bool _disposed;
    private int _activeThreadId;
    private readonly SKColorType _colorType;
    private readonly long _maxRetainedPixelBytes;
    internal Action? ContentionForTesting { get; set; }
    internal Action? BeforeRetirementForTesting { get; set; }

    internal TileLayerPresentationContext(SkiaTileRenderer renderer, SKColorType colorType,
        long maxRetainedPixelBytes = 64L * 1024 * 1024)
    {
        _images = SkiaTileLayerImages.CreateForSerializedAccess(renderer, colorType, _gate, maxRetainedPixelBytes);
        _colorType = colorType;
        _maxRetainedPixelBytes = maxRetainedPixelBytes;
    }

    // Must run before session state changes and without acquiring the session or context gate.
    internal void ThrowIfPresentationReentry()
    {
        if (Volatile.Read(ref _activeThreadId) == Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Session disposal cannot reenter its active presentation.");
    }

    internal bool TryPresent(MultiSourceMapFrame frame, SkiaRenderSurface surface)
    {
        EnterGate();
        try
        {
            if (_active) throw new InvalidOperationException("Presentation cannot reenter this context.");
            if (_disposed || !IsEligible(frame, surface)) return false;
            Present(frame, surface);
            return true;
        }
        finally { Monitor.Exit(_gate); }
    }

    private bool IsEligible(MultiSourceMapFrame frame, SkiaRenderSurface surface)
    {
        var viewport = frame.Viewport;
        var camera = viewport.Camera;
        var size = viewport.Metrics.PhysicalSize;
        if (!frame.IsComplete || frame.Items.Count == 0
            || frame.Items.Count > _maxRetainedPixelBytes / SkiaTileLayerImages.ImagePixelBytes
            || !double.IsFinite(camera.Zoom) || camera.Zoom < 0 || camera.Zoom > 30
            || camera.Zoom != Math.Truncate(camera.Zoom) || camera.BearingDegrees != 0
            || camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1
            || surface.IsFaulted || surface.OwnedSurface is not { } owned
            || surface.ViewportOriginPhysical != new PhysicalPoint(0, 0)
            || surface.BackingSize != size || size.Width != Math.Truncate(size.Width)
            || size.Height != Math.Truncate(size.Height) || size.Width <= 0 || size.Height <= 0
            || surface.Canvas.TotalMatrix != SKMatrix.Identity || !surface.Canvas.IsClipRect
            || surface.Canvas.DeviceClipBounds != new SKRectI(0, 0, (int)size.Width, (int)size.Height)) return false;
        using var pixels = owned.PeekPixels();
        if (pixels is null || pixels.Info.ColorType != _colorType || pixels.Info.AlphaType != SKAlphaType.Premul
            || pixels.Info.ColorSpace is not null) return false;
        var projector = new ScreenProjector(viewport);
        foreach (var item in frame.Items)
        {
            if (item.Placement.Tile.Z != camera.Zoom) return false;
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512));
            var point = projector.Project(new RenderInputPoint.World(world));
            var x = (float)point.X; var y = (float)point.Y;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x != MathF.Truncate(x) || y != MathF.Truncate(y)) return false;
        }
        return true;
    }

    internal (int GeneratedImages, long RetainedBytes) DiagnosticsForTesting
    {
        get { lock (_gate) return (_images.GeneratedImageCount, _images.RetainedPixelBytes); }
    }

    internal void Present(MultiSourceMapFrame frame, SkiaRenderSurface surface)
    {
        EnterGate();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active) throw new InvalidOperationException("Presentation cannot reenter this context.");
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(surface);
            _active = true;
            Volatile.Write(ref _activeThreadId, Environment.CurrentManagedThreadId);
            try
            {
                var items = frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                    item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
                BeforeRetirementForTesting?.Invoke();
                _images.RetainOnly(items);
                frame.RenderWithRetainedTilesForTesting(surface, _images);
            }
            finally { Volatile.Write(ref _activeThreadId, 0); _active = false; }
        }
        finally { Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        EnterGate();
        try
        {
            if (_active) throw new InvalidOperationException("Disposal cannot reenter an active presentation.");
            if (_disposed) return;
            _disposed = true;
            _images.Dispose();
        }
        finally { Monitor.Exit(_gate); }
    }

    private void EnterGate()
    {
        if (Monitor.TryEnter(_gate)) return;
        ContentionForTesting?.Invoke();
        Monitor.Enter(_gate);
    }
}
