using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// Renderer-local owner for one idle CPU-raster surface.  A rental is kept
/// call-local until its success terminal has actually been reserved.
/// </summary>
internal sealed class HeadlessOwnedSurfaceCache : IDisposable
{
    private readonly object _gate = new();
    private readonly SkiaRenderSurfaceDiagnostics? _diagnostics;
    private SkiaRenderSurface? _idle;
    private SurfaceKey _idleKey;
    private Rental? _active;
    private bool _disposed;

    internal HeadlessOwnedSurfaceCache(SkiaRenderSurfaceDiagnostics? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    internal int ActiveRentalCountForTesting
    {
        get { lock (_gate) return _active is null ? 0 : 1; }
    }

    internal bool HasIdleSurfaceForTesting
    {
        get { lock (_gate) return _idle is not null; }
    }

    internal Rental Rent(int width, int height)
    {
        var key = SurfaceKey.For(width, height);
        SkiaRenderSurface? retire = null;
        Rental rental;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_active is not null)
            {
                throw new InvalidOperationException("The headless surface owner already has an active rental.");
            }

            _diagnostics?.RecordSurfaceRent();
            SkiaRenderSurface surface;
            if (_idle is not null && _idleKey == key && !_idle.IsFaulted)
            {
                surface = _idle;
                _idle = null;
                _diagnostics?.RecordIdleReuseHit();
            }
            else
            {
                retire = _idle;
                if (retire is not null) _diagnostics?.RecordRetired();
                _idle = null;
                try
                {
                    surface = SkiaRenderSurface.CreateOwned(width, height, _diagnostics);
                }
                catch
                {
                    DisposeSurface(retire);
                    throw;
                }
            }

            rental = new Rental(this, surface, key);
            _active = rental;
        }

        // Native disposal is deliberately outside the owner lock.  This is
        // also what keeps a diagnostic callback from re-entering the owner.
        DisposeSurface(retire);
        return rental;
    }

    public void Dispose()
    {
        SkiaRenderSurface? idle;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            idle = _idle;
            _idle = null;
        }

        DisposeSurface(idle);
    }

    private void CompleteReturn(Rental rental, bool commit)
    {
        SkiaRenderSurface? dispose = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_active, rental)) return;
            // A rental can be returned by a caller while its frame is still
            // active.  Do not consume it in that case: disposing the owned
            // surface would throw and, more importantly, the rental reference
            // would be lost before the frame releases its native claim.  The
            // caller can retry Retire/CommitReturn after frame disposal.
            if (rental.Surface.IsFrameActive) return;

            _active = null;
            if (!commit || _disposed || rental.Surface.IsFaulted)
            {
                dispose = rental.Surface;
                _diagnostics?.RecordRetired();
            }
            else if (_idle is null)
            {
                _idle = rental.Surface;
                _idleKey = rental.Key;
                _diagnostics?.RecordCommittedReturn();
            }
            else
            {
                // The owner is intentionally a single slot.  A future
                // implementation must not silently grow this into a pool.
                dispose = rental.Surface;
                _diagnostics?.RecordRetired();
            }
        }

        DisposeSurface(dispose);
    }

    private static void DisposeSurface(SkiaRenderSurface? surface)
    {
        if (surface is null) return;
        try { surface.Dispose(); }
        catch (InvalidOperationException) { surface.MarkFaulted(new InvalidOperationException("Surface retirement failed.")); }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(HeadlessOwnedSurfaceCache));
    }

    internal sealed class Rental
    {
        private readonly HeadlessOwnedSurfaceCache _owner;

        internal Rental(HeadlessOwnedSurfaceCache owner, SkiaRenderSurface surface, SurfaceKey key)
        {
            _owner = owner;
            Surface = surface;
            Key = key;
        }

        internal SkiaRenderSurface Surface { get; }
        internal SurfaceKey Key { get; }

        internal void CommitReturn()
        {
            _owner.CompleteReturn(this, commit: true);
        }

        internal void Retire()
        {
            _owner.CompleteReturn(this, commit: false);
        }

    }

    internal readonly record struct SurfaceKey(
        int Width,
        int Height,
        SkiaSurfaceColorType ColorType,
        SkiaSurfaceAlphaType AlphaType,
        SkiaSurfaceBackend Backend,
        int OriginX,
        int OriginY,
        bool CanvasHasDeviceScale)
    {
        internal static SurfaceKey For(int width, int height) => new(
            width,
            height,
            SkiaSurfaceColorType.Rgba8888,
            SkiaSurfaceAlphaType.Premul,
            SkiaSurfaceBackend.CpuRaster,
            0,
            0,
            false);
    }

    // Keep the cache's identity explicit without leaking Skia enums into the
    // owner contract or adding a public API surface.
    internal enum SkiaSurfaceColorType { Rgba8888 }
    internal enum SkiaSurfaceAlphaType { Premul }
    internal enum SkiaSurfaceBackend { CpuRaster }
}
