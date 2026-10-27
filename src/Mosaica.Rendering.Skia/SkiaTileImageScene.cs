using Mosaica.Core;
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
    TileSceneBudget.Reservation reservation) : IDisposable
{
    internal readonly record struct Item(SharedTileImage.Reference Reference, TilePlacement Placement, int Layer, TileRasterLayout Layout);
    private readonly object _gate = new();
    private bool _disposed;
    private bool _ownerReleased;
    private int _references = 1;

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
            var camera = viewport.Camera;
            if (!double.IsFinite(camera.Zoom) || camera.Zoom < 0 || camera.Zoom > 30
                || camera.BearingDegrees != 0 || camera.PaddingLogical != Insets.Zero
                || items.Any(item => item.Layout.Zoom != camera.Zoom || item.Layout.DeviceScale != viewport.Metrics.DeviceScale))
                throw new ArgumentException("Scene requires matching zoom, DPI and north-up.", nameof(viewport));
            var projector = new ScreenProjector(viewport);
            var positions = items.Select(item => projector.Project(new RenderInputPoint.World(
                TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512))))).ToArray();
            if (positions.Any(p => !float.IsFinite((float)p.X) || !float.IsFinite((float)p.Y)))
                throw new ArgumentException("Scene projection must be finite.", nameof(viewport));
            for (var index = 0; index < items.Length; index++)
                items[index].Layout.Draw(canvas, items[index].Reference.Image, projector, items[index].Placement);
        }
    }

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
            try { foreach (var item in items) item.Reference.Dispose(); }
            finally { reservation.Dispose(); }
        }
    }

    internal sealed class Reference(SkiaTileImageScene scene) : IDisposable
    {
        private readonly object _gate = new();
        private SkiaTileImageScene? _scene = scene;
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
