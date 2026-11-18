using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// Used only under the existing region owner's serialization. Returned images
// copy their pixels and never retain this mutable work surface.
internal sealed class TileSubregionScratch : IDisposable
{
    internal const int MaxSide = 4000;
    internal const long MaxPixels = 16_000_000;
    internal const long MaxBytes = 64_000_000;
    private SKSurface? _surface;
    private SKImageInfo _info;
    private bool _active, _disposed;

    internal static int MeasurePadding(double logicalReach, double deviceScale)
    {
        if (!double.IsFinite(logicalReach) || logicalReach < 0 || !double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new InvalidOperationException("Subregion scratch padding cannot be estimated.");
        var value = Math.Max(32, Math.Ceiling(4 + deviceScale * logicalReach));
        if (!double.IsFinite(value) || value > MaxSide / 2)
            throw new InvalidOperationException("Subregion scratch padding exceeds supported bounds.");
        return checked((int)value);
    }

    internal static SKImageInfo Measure(int width, int height, int padding, SKColorType colorType)
    {
        var w = checked((long)width + 2L * padding);
        var h = checked((long)height + 2L * padding);
        if (width <= 0 || height <= 0 || padding < 0 || w > MaxSide || h > MaxSide
            || checked(w * h) > MaxPixels || checked(w * h * 4) > MaxBytes)
            throw new InvalidOperationException("Subregion scratch exceeds supported bounds.");
        return new((int)w, (int)h, colorType, SKAlphaType.Premul);
    }

    internal SKSurface Acquire(SKImageInfo info, Func<SKImageInfo, SKSurface?>? factory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_active) throw new InvalidOperationException("Subregion scratch cannot be reentered.");
        if (_surface is null || _info.Width < info.Width || _info.Height < info.Height || _info.ColorType != info.ColorType)
        {
            _surface?.Dispose();
            _surface = null;
            _surface = (factory is null ? SKSurface.Create(info) : factory(info))
                ?? throw new InvalidOperationException("Could not allocate subregion scratch.");
            _info = info;
        }
        _active = true;
        return _surface;
    }

    internal void Release(bool reusable)
    {
        _active = false;
        if (!reusable || _disposed)
        {
            _surface?.Dispose();
            _surface = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (!_active) Release(false);
    }
}
