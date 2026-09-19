using Mosaica.Style;

namespace Mosaica.Rendering.Skia;

internal enum SkiaGeometryDrawResourceFaultPoint
{
    PaintCreate,
    PathEffectCreate,
    ScratchCopy,
    ScratchTransform,
    ScratchDispose,
}

internal static class SkiaGeometryDrawResourceTestFactory
{
    internal static StyleColor Color(byte red, byte green, byte blue, byte alpha = byte.MaxValue) =>
        new(red, green, blue, alpha);

    internal static SkiaPaintDescriptor Descriptor(
        StyleColor color,
        double opacity,
        double width,
        int cap,
        int join,
        IReadOnlyList<double> dashArray) =>
        new(color, opacity, width, (LineCap)cap, (LineJoin)join, dashArray);
}

/// <summary>
/// Internal, allocation-free counters for the geometry draw-resource scope.
/// The counters intentionally do not retain native resources or cache keys.
/// </summary>
internal sealed class SkiaGeometryDrawResourceDiagnostics
{
    private long _paintRequestCount;
    private long _paintCreateCount;
    private long _paintReuseHitCount;
    private long _pathEffectCreateCount;
    private long _pathEffectDisposeCount;
    private long _dashBufferCreateCount;
    private long _dashBufferReuseHitCount;
    private long _scratchPathCreateCount;
    private long _scratchPathResetUseCount;
    private long _scratchPathDisposeCount;
    private long _drawSubmitCount;

    internal long PaintRequestCount => Volatile.Read(ref _paintRequestCount);
    internal long PaintCreateCount => Volatile.Read(ref _paintCreateCount);
    internal long PaintReuseHitCount => Volatile.Read(ref _paintReuseHitCount);
    internal long PathEffectCreateCount => Volatile.Read(ref _pathEffectCreateCount);
    internal long PathEffectDisposeCount => Volatile.Read(ref _pathEffectDisposeCount);
    internal long DashBufferCreateCount => Volatile.Read(ref _dashBufferCreateCount);
    internal long DashBufferReuseHitCount => Volatile.Read(ref _dashBufferReuseHitCount);
    internal long ScratchPathCreateCount => Volatile.Read(ref _scratchPathCreateCount);
    internal long ScratchPathResetUseCount => Volatile.Read(ref _scratchPathResetUseCount);
    internal long ScratchPathDisposeCount => Volatile.Read(ref _scratchPathDisposeCount);
    internal long DrawSubmitCount => Volatile.Read(ref _drawSubmitCount);

    internal void PaintRequest() => Increment(ref _paintRequestCount);
    internal void PaintCreate() => Increment(ref _paintCreateCount);
    internal void PaintReuseHit() => Increment(ref _paintReuseHitCount);
    internal void PathEffectCreate() => Increment(ref _pathEffectCreateCount);
    internal void PathEffectDispose() => Increment(ref _pathEffectDisposeCount);
    internal void DashBufferCreate() => Increment(ref _dashBufferCreateCount);
    internal void DashBufferReuseHit() => Increment(ref _dashBufferReuseHitCount);
    internal void ScratchPathCreate() => Increment(ref _scratchPathCreateCount);
    internal void ScratchPathResetUse() => Increment(ref _scratchPathResetUseCount);
    internal void ScratchPathDispose() => Increment(ref _scratchPathDisposeCount);
    internal void DrawSubmit() => Increment(ref _drawSubmitCount);

    private static void Increment(ref long location)
    {
        while (true)
        {
            var current = Volatile.Read(ref location);
            if (current == long.MaxValue)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref location, current + 1, current) == current)
            {
                return;
            }
        }
    }
}
