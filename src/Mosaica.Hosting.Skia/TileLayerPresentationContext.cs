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
    internal Action? ContentionForTesting { get; set; }
    internal Action? BeforeRetirementForTesting { get; set; }

    internal TileLayerPresentationContext(SkiaTileRenderer renderer, SKColorType colorType,
        long maxRetainedPixelBytes = 64L * 1024 * 1024)
        => _images = SkiaTileLayerImages.CreateForSerializedAccess(renderer, colorType, _gate, maxRetainedPixelBytes);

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
            try
            {
                var items = frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                    item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
                BeforeRetirementForTesting?.Invoke();
                _images.RetainOnly(items);
                frame.RenderWithRetainedTilesForTesting(surface, _images);
            }
            finally { _active = false; }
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
