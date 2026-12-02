using Mosaica.Core;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal sealed class TileSceneBudget(long limit = 64L * 1024 * 1024, int maxScenes = 2)
{
    private readonly object _gate = new();
    private long _bytes;
    private int _scenes;
    internal (long Bytes, int Scenes) Used { get { lock (_gate) return (_bytes, _scenes); } }
    internal Reservation? TryReserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        lock (_gate)
        {
            if (_scenes >= maxScenes || bytes > limit - _bytes) return null;
            var reservation = new Reservation(this, bytes);
            _bytes += bytes;
            _scenes++;
            return reservation;
        }
    }
    internal sealed class Reservation(TileSceneBudget budget, long bytes) : IDisposable
    {
        private TileSceneBudget? _budget = budget;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _budget, null);
            if (owner is null) return;
            lock (owner._gate) { owner._bytes -= bytes; owner._scenes--; }
        }
    }
}

// Owns references, not copied pixels. Drawing and final release are serialized.
internal sealed class SkiaTileImageScene(SkiaTileImageScene.Item[] items,
    TileSceneBudget.Reservation reservation, IReadOnlyList<BackgroundPaint>? backgrounds) : IDisposable
{
    internal SkiaTileImageScene(Item[] items, TileSceneBudget.Reservation reservation)
        : this(items, reservation, null)
    {
    }

    // The frame supplies evaluated values; no Style or raster cache is retained.
    private readonly BackgroundPaint[] _backgrounds = backgrounds is { Count: > 0 } ? backgrounds.ToArray() : [];
    internal readonly record struct Item(SharedTileImage.Reference Reference, TilePlacement Placement, int Layer, TileRasterLayout Layout);
    internal readonly record struct SubregionItem(SharedTileImage.Reference Reference,
        TilePlacement Placement, TileSubregionLayout Layout);
    private SubregionItem[]? _subregions;
    private SkiaTileSubregionItem[]? _subregionDraws;
    private readonly object _gate = new();
    private bool _disposed;
    private bool _ownerReleased;
    private int _references = 1;

    // Caller keeps the references on failure; successful construction transfers all of them.
    // No concurrent disposal of the supplied references is allowed during this handoff.
    internal static SkiaTileImageScene? TryCreateSubregions(IReadOnlyList<SubregionItem> source,
        TileSceneBudget budget, IReadOnlyList<BackgroundPaint>? backgrounds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        var snapshot = source.ToArray();
        if (snapshot.Length == 0) throw new ArgumentException("A scene requires images.", nameof(source));
        var references = new HashSet<SharedTileImage.Reference>(ReferenceEqualityComparer.Instance);
        var images = new HashSet<SKImage>(ReferenceEqualityComparer.Instance);
        var draws = new SkiaTileSubregionItem[snapshot.Length];
        long bytes = 0;
        double? zoom = null, dpi = null;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            ArgumentNullException.ThrowIfNull(item.Reference);
            ArgumentNullException.ThrowIfNull(item.Layout);
            if (!references.Add(item.Reference))
                throw new ArgumentException("Each reference may be transferred only once.", nameof(source));
            var image = item.Reference.Image;
            var layout = item.Layout;
            if (image.Handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(image));
            if (image.Width != layout.PixelWidth || image.Height != layout.PixelHeight
                || image.AlphaType != SKAlphaType.Premul
                || image.ColorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888)
                || layout.DataZoom != item.Placement.Tile.Z
                || (zoom is not null && zoom != layout.Zoom) || (dpi is not null && dpi != layout.DeviceScale))
                throw new ArgumentException("Scene images and layouts must match at one zoom and DPI.", nameof(source));
            zoom = layout.Zoom; dpi = layout.DeviceScale;
            if (images.Add(image)) bytes = checked(bytes + layout.PixelBytes);
            draws[i] = new(image, item.Placement, layout);
        }
        var reserved = budget.TryReserve(bytes);
        if (reserved is null) return null;
        try
        {
            return new SkiaTileImageScene([], reserved, backgrounds) { _subregions = snapshot, _subregionDraws = draws };
        }
        catch { reserved.Dispose(); throw; }
    }

    internal Reference AcquireReference()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _ownerReleased, this);
            var reference = new Reference(this);
            checked { _references++; }
            return reference;
        }
    }

    internal void Draw(SKCanvas canvas, ViewportSnapshot viewport)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_subregionDraws is { } draws)
            {
                SkiaTileSubregionPresentation.Draw(canvas, viewport, draws,
                    afterPreflight: _backgrounds.Length == 0 ? null : () => DrawBackground(canvas, viewport));
                return;
            }
            var camera = viewport.Camera;
            if (!double.IsFinite(camera.Zoom) || camera.Zoom < 0 || camera.Zoom > 30
                || camera.BearingDegrees != 0 || camera.PaddingLogical != Insets.Zero
                || items.Any(item => item.Layout.Zoom != camera.Zoom || item.Layout.DeviceScale != viewport.Metrics.DeviceScale))
                throw new ArgumentException("Scene requires matching zoom, DPI and north-up.", nameof(viewport));
            var projector = new ScreenProjector(viewport);
            var destinations = new SKRect[items.Length];
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                var position = projector.Project(new RenderInputPoint.World(
                    TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512))));
                if (!float.IsFinite((float)position.X) || !float.IsFinite((float)position.Y))
                    throw new ArgumentException("Scene projection must be finite.", nameof(viewport));
                destinations[index] = item.Layout.Destination(position);
            }
            DrawBackground(canvas, viewport);
            for (var index = 0; index < items.Length; index++)
                items[index].Layout.Draw(canvas, items[index].Reference.Image, destinations[index]);
        }
    }

    private void DrawBackground(SKCanvas canvas, ViewportSnapshot viewport) =>
        SkiaBackgroundRenderer.Draw(canvas, viewport.Metrics.PhysicalSize, _backgrounds);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_ownerReleased) return;
            _ownerReleased = true;
            Release();
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_references != 0) return;
            _disposed = true;
            try
            {
                foreach (var item in items) item.Reference.Dispose();
                if (_subregions is { } regions)
                    foreach (var item in regions) item.Reference.Dispose();
            }
            finally { reservation.Dispose(); }
        }
    }

    internal sealed class Reference(SkiaTileImageScene scene) : IDisposable
    {
        private readonly object _gate = new();
        private SkiaTileImageScene? _scene = scene;
        internal Reference Duplicate()
        {
            lock (_gate)
            {
                var owner = _scene ?? throw new ObjectDisposedException(nameof(Reference));
                lock (owner._gate)
                {
                    checked { owner._references++; }
                    return new(owner);
                }
            }
        }
        internal void Draw(SKCanvas canvas, ViewportSnapshot viewport)
        {
            lock (_gate) (_scene ?? throw new ObjectDisposedException(nameof(Reference))).Draw(canvas, viewport);
        }
        public void Dispose()
        {
            lock (_gate)
            {
                var owner = _scene;
                _scene = null;
                owner?.Release();
            }
        }
    }
}
