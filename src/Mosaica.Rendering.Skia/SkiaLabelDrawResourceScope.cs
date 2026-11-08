using System.Runtime.ExceptionServices;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Owns the native label paints and filters for one admitted DrawLabels call.
/// The scope is deliberately call-local: no resource or key escapes it.
/// </summary>
internal sealed class SkiaLabelDrawResourceScope : IDisposable
{
    private readonly SkiaLabelDrawResourceDiagnosticsAccumulator _diagnostics;
    private readonly Dictionary<GlyphPaintKey, LabelPaintLease> _glyphPaints = new();
    private readonly Dictionary<IconPaintKey, LabelPaintLease> _iconPaints = new();
    private readonly List<CreatedEntry> _creationOrder = new();
    private readonly bool _glyphFastPathEnabled;
    private GlyphPaintKey _recentGlyphKey;
    private LabelPaintLease? _recentGlyphLease;
    private int _disposed;

    internal SkiaLabelDrawResourceScope(SkiaLabelDrawResourceDiagnosticsAccumulator diagnostics)
        : this(diagnostics, glyphFastPathEnabled: true)
    {
    }

    internal SkiaLabelDrawResourceScope(
        SkiaLabelDrawResourceDiagnosticsAccumulator diagnostics,
        bool glyphFastPathEnabled)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _glyphFastPathEnabled = glyphFastPathEnabled;
    }

    internal SKPaint GetGlyphPaint(StyleColor color, IReadOnlyList<byte> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (lookup.Count != 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lookup),
                lookup.Count,
                "An SDF alpha lookup must contain exactly 256 values.");
        }

        EnsureNotDisposed();
        _diagnostics.GlyphPaintRequest();
        _diagnostics.GlyphFilterRequest();
        if (_glyphFastPathEnabled && _recentGlyphLease is not null
            && _recentGlyphKey.Matches(color, lookup))
        {
            _diagnostics.GlyphPaintReuseHit();
            _diagnostics.GlyphFilterReuseHit();
            return _recentGlyphLease.Paint;
        }

        var key = GlyphPaintKey.Create(color, lookup);
        if (_glyphPaints.TryGetValue(key, out var cached))
        {
            _diagnostics.GlyphPaintReuseHit();
            _diagnostics.GlyphFilterReuseHit();
            RememberGlyph(key, cached);
            return cached.Paint;
        }

        LabelColorFilterLease? filter = null;
        LabelPaintLease? lease = null;
        ExceptionDispatchInfo? primary = null;
        ExceptionDispatchInfo? cleanupFailure = null;
        ExceptionDispatchInfo? fatalCleanup = null;
        try
        {
            filter = new LabelColorFilterLease(lookup, color);
            _diagnostics.GlyphFilterCreate();
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.PaintCreate);
            var paint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(color.R, color.G, color.B, 255),
                ColorFilter = filter.Filter,
            };
            lease = new LabelPaintLease(paint, filter);
            _diagnostics.GlyphPaintCreate();
            var published = false;
            try
            {
                // Publish the cache entry only after the dictionary accepts it,
                // and roll it back if recording creation order fails.  This
                // keeps a partially-created lease from being returned on a
                // later lookup or disposed a second time at scope teardown.
                _glyphPaints.Add(key, lease);
                published = true;
                _creationOrder.Add(new CreatedEntry(lease, IsGlyph: true));
            }
            catch
            {
                if (published)
                {
                    _glyphPaints.Remove(key);
                }

                throw;
            }

            RememberGlyph(key, lease);
            return paint;
        }
        catch (Exception exception)
        {
            primary = ExceptionDispatchInfo.Capture(exception);
            if (lease is not null)
            {
                try
                {
                    _diagnostics.GlyphPaintDispose();
                    _diagnostics.GlyphFilterDispose();
                    lease.Dispose();
                }
                catch (Exception cleanup)
                {
                    SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }
            else if (filter is not null)
            {
                try
                {
                    _diagnostics.GlyphFilterDispose();
                    filter.Dispose();
                }
                catch (Exception cleanup)
                {
                    SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }
        }

        if (fatalCleanup is not null) fatalCleanup.Throw();
        if (primary is not null)
        {
            if (cleanupFailure is not null)
            {
                SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanupFailure.SourceException);
            }

            primary.Throw();
        }

        cleanupFailure?.Throw();
        throw new InvalidOperationException("Unreachable.");
    }

    internal SKPaint GetIconPaint(double opacity)
    {
        EnsureNotDisposed();
        _diagnostics.IconPaintRequest();
        var color = SKColors.White.WithAlpha(SkiaTileRenderer.ToAlpha(opacity));
        var key = IconPaintKey.Create(color);
        if (_iconPaints.TryGetValue(key, out var cached))
        {
            _diagnostics.IconPaintReuseHit();
            return cached.Paint;
        }

        LabelPaintLease? lease = null;
        ExceptionDispatchInfo? primary = null;
        ExceptionDispatchInfo? cleanupFailure = null;
        ExceptionDispatchInfo? fatalCleanup = null;
        try
        {
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpritePaintCreate);
            var paint = new SKPaint
            {
                IsAntialias = true,
                Color = color,
            };
            lease = new LabelPaintLease(paint);
            _diagnostics.IconPaintCreate();
            var published = false;
            try
            {
                _iconPaints.Add(key, lease);
                published = true;
                _creationOrder.Add(new CreatedEntry(lease, IsGlyph: false));
            }
            catch
            {
                if (published)
                {
                    _iconPaints.Remove(key);
                }

                throw;
            }

            return paint;
        }
        catch (Exception exception)
        {
            primary = ExceptionDispatchInfo.Capture(exception);
            if (lease is not null)
            {
                try
                {
                    _diagnostics.IconPaintDispose();
                    lease.Dispose();
                }
                catch (Exception cleanup)
                {
                    SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }
        }

        if (fatalCleanup is not null) fatalCleanup.Throw();
        if (primary is not null)
        {
            if (cleanupFailure is not null)
            {
                SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanupFailure.SourceException);
            }

            primary.Throw();
        }

        cleanupFailure?.Throw();
        throw new InvalidOperationException("Unreachable.");
    }

    internal void GlyphDrawSubmit() => _diagnostics.GlyphDrawSubmit();

    internal void IconDrawSubmit() => _diagnostics.IconDrawSubmit();

    private void RememberGlyph(GlyphPaintKey key, LabelPaintLease lease)
    {
        if (!_glyphFastPathEnabled) return;
        _recentGlyphKey = key;
        _recentGlyphLease = lease;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // The slot is non-owning and must not retain snapshots/leases during cleanup.
        _recentGlyphLease = null;
        _recentGlyphKey = default;

        ExceptionDispatchInfo? cleanupFailure = null;
        ExceptionDispatchInfo? fatalCleanup = null;
        foreach (var entry in _creationOrder)
        {
            try
            {
                if (entry.IsGlyph)
                {
                    _diagnostics.GlyphPaintDispose();
                    _diagnostics.GlyphFilterDispose();
                }
                else
                {
                    _diagnostics.IconPaintDispose();
                }

                entry.Lease.Dispose();
            }
            catch (Exception exception)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, exception);
            }
        }

        _glyphPaints.Clear();
        _iconPaints.Clear();
        _creationOrder.Clear();
        SkiaTileRenderer.ThrowCapturedLabelFailures(cleanupFailure, fatalCleanup);
    }

    private void EnsureNotDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SkiaLabelDrawResourceScope));
        }
    }

    private readonly record struct CreatedEntry(LabelPaintLease Lease, bool IsGlyph);

    private readonly struct GlyphPaintKey : IEquatable<GlyphPaintKey>
    {
        private readonly byte _red;
        private readonly byte _green;
        private readonly byte _blue;
        private readonly byte[] _lookup;

        private GlyphPaintKey(byte red, byte green, byte blue, byte[] lookup)
        {
            _red = red;
            _green = green;
            _blue = blue;
            _lookup = lookup;
        }

        internal static GlyphPaintKey Create(StyleColor color, IReadOnlyList<byte> lookup)
        {
            var snapshot = new byte[lookup.Count];
            for (var index = 0; index < lookup.Count; index++) snapshot[index] = lookup[index];
            return new GlyphPaintKey(color.R, color.G, color.B, snapshot);
        }

        internal bool Matches(StyleColor color, IReadOnlyList<byte> lookup)
        {
            if (_lookup is null || _red != color.R || _green != color.G || _blue != color.B)
                return false;
            for (var index = 0; index < 256; index++)
                if (_lookup[index] != lookup[index]) return false;
            return true;
        }

        public bool Equals(GlyphPaintKey other) =>
            _red == other._red
            && _green == other._green
            && _blue == other._blue
            && _lookup.AsSpan().SequenceEqual(other._lookup);

        public override bool Equals(object? obj) => obj is GlyphPaintKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_red);
            hash.Add(_green);
            hash.Add(_blue);
            foreach (var value in _lookup) hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private readonly struct IconPaintKey : IEquatable<IconPaintKey>
    {
        private readonly byte _red;
        private readonly byte _green;
        private readonly byte _blue;
        private readonly byte _alpha;

        private IconPaintKey(byte red, byte green, byte blue, byte alpha)
        {
            _red = red;
            _green = green;
            _blue = blue;
            _alpha = alpha;
        }

        internal static IconPaintKey Create(SKColor color) => new(color.Red, color.Green, color.Blue, color.Alpha);

        public bool Equals(IconPaintKey other) =>
            _red == other._red
            && _green == other._green
            && _blue == other._blue
            && _alpha == other._alpha;

        public override bool Equals(object? obj) => obj is IconPaintKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_red, _green, _blue, _alpha);
    }
}
