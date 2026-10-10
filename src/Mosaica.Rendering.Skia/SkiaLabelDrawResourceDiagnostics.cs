namespace Mosaica.Rendering.Skia;

/// <summary>
/// Scalar, call-local observations for label draw-resource reuse.  The value
/// intentionally contains no references to Skia objects, keys, or plans.
/// Glyph paint/filter requests count actual resource acquisitions (one per nonempty,
/// visible glyph pass in the product path); reuse counts successful shared acquisitions.
/// GlyphDrawSubmitCount counts successful glyph draw calls, not distinct characters or
/// planned draws. Direct scope acquisitions retain the same request semantics.
/// </summary>
internal readonly record struct SkiaLabelDrawResourceDiagnosticsSnapshot(
    long GlyphPaintRequestCount,
    long GlyphPaintCreateCount,
    long GlyphPaintReuseHitCount,
    long GlyphPaintDisposeCount,
    long GlyphFilterRequestCount,
    long GlyphFilterCreateCount,
    long GlyphFilterReuseHitCount,
    long GlyphFilterDisposeCount,
    long IconPaintRequestCount,
    long IconPaintCreateCount,
    long IconPaintReuseHitCount,
    long IconPaintDisposeCount,
    long GlyphDrawSubmitCount,
    long IconDrawSubmitCount);

/// <summary>Managed-only saturating counters owned by one admitted draw call.</summary>
internal sealed class SkiaLabelDrawResourceDiagnosticsAccumulator
{
    private long _glyphPaintRequestCount;
    private long _glyphPaintCreateCount;
    private long _glyphPaintReuseHitCount;
    private long _glyphPaintDisposeCount;
    private long _glyphFilterRequestCount;
    private long _glyphFilterCreateCount;
    private long _glyphFilterReuseHitCount;
    private long _glyphFilterDisposeCount;
    private long _iconPaintRequestCount;
    private long _iconPaintCreateCount;
    private long _iconPaintReuseHitCount;
    private long _iconPaintDisposeCount;
    private long _glyphDrawSubmitCount;
    private long _iconDrawSubmitCount;

    internal void GlyphPaintRequest() => Increment(ref _glyphPaintRequestCount);
    internal void GlyphPaintCreate() => Increment(ref _glyphPaintCreateCount);
    internal void GlyphPaintReuseHit() => Increment(ref _glyphPaintReuseHitCount);
    internal void GlyphPaintDispose() => Increment(ref _glyphPaintDisposeCount);
    internal void GlyphFilterRequest() => Increment(ref _glyphFilterRequestCount);
    internal void GlyphFilterCreate() => Increment(ref _glyphFilterCreateCount);
    internal void GlyphFilterReuseHit() => Increment(ref _glyphFilterReuseHitCount);
    internal void GlyphFilterDispose() => Increment(ref _glyphFilterDisposeCount);
    internal void IconPaintRequest() => Increment(ref _iconPaintRequestCount);
    internal void IconPaintCreate() => Increment(ref _iconPaintCreateCount);
    internal void IconPaintReuseHit() => Increment(ref _iconPaintReuseHitCount);
    internal void IconPaintDispose() => Increment(ref _iconPaintDisposeCount);
    internal void GlyphDrawSubmit() => Increment(ref _glyphDrawSubmitCount);
    internal void IconDrawSubmit() => Increment(ref _iconDrawSubmitCount);

    internal SkiaLabelDrawResourceDiagnosticsSnapshot Snapshot() => new(
        Volatile.Read(ref _glyphPaintRequestCount),
        Volatile.Read(ref _glyphPaintCreateCount),
        Volatile.Read(ref _glyphPaintReuseHitCount),
        Volatile.Read(ref _glyphPaintDisposeCount),
        Volatile.Read(ref _glyphFilterRequestCount),
        Volatile.Read(ref _glyphFilterCreateCount),
        Volatile.Read(ref _glyphFilterReuseHitCount),
        Volatile.Read(ref _glyphFilterDisposeCount),
        Volatile.Read(ref _iconPaintRequestCount),
        Volatile.Read(ref _iconPaintCreateCount),
        Volatile.Read(ref _iconPaintReuseHitCount),
        Volatile.Read(ref _iconPaintDisposeCount),
        Volatile.Read(ref _glyphDrawSubmitCount),
        Volatile.Read(ref _iconDrawSubmitCount));

    private static void Increment(ref long value)
    {
        while (true)
        {
            var current = Volatile.Read(ref value);
            if (current == long.MaxValue) return;
            var next = current == long.MaxValue - 1 ? long.MaxValue : current + 1;
            if (Interlocked.CompareExchange(ref value, next, current) == current) return;
        }
    }
}
