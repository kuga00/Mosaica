using System.Runtime.ExceptionServices;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Owns all geometry draw resources for exactly one DrawTile invocation.
/// Managed dash values are prepared before the canvas is touched; native paints,
/// effects, and the device-space scratch path are created only after preflight.
/// </summary>
internal sealed class SkiaGeometryDrawResourceScope : IDisposable
{
    private readonly SkiaGeometryDrawResourceDiagnostics? _diagnostics;
    private readonly Dictionary<DashMemoKey, float[]> _dashBuffers = [];
    private readonly Dictionary<PaintKey, SkiaTileRenderer.PaintLease> _paints = [];
    private readonly List<SkiaTileRenderer.PaintLease> _paintOrder = [];
    private SKPath? _scratchPath;
    private bool _nativePhase;
    private int _disposed;

    internal SkiaGeometryDrawResourceScope(SkiaGeometryDrawResourceDiagnostics? diagnostics)
    {
        _diagnostics = diagnostics;
    }

    internal void BeginNativePhase()
    {
        ThrowIfDisposed();
        _nativePhase = true;
    }

    internal float[]? PrepareDashIntervals(SkiaPaintDescriptor descriptor, float paintScale)
    {
        ThrowIfDisposed();
        if (descriptor.DashArray.Count == 0 || descriptor.Width <= 0)
        {
            return null;
        }

        var key = new DashMemoKey(descriptor.Width, paintScale, descriptor.DashArray);
        if (_dashBuffers.TryGetValue(key, out var existing))
        {
            _diagnostics?.DashBufferReuseHit();
            return existing;
        }

        var converted = SkiaTileRenderer.ToDashIntervals(
            descriptor.DashArray,
            descriptor.Width,
            paintScale);
        _dashBuffers.Add(key, converted);
        _diagnostics?.DashBufferCreate();
        return converted;
    }

    internal SkiaTileRenderer.PaintLease GetPaint(
        SkiaPaintDescriptor descriptor,
        float paintScale,
        SKPaintStyle style,
        float[]? dashIntervals,
        float miterLimit = 2)
    {
        ThrowIfDisposed();
        if (!_nativePhase)
        {
            throw new InvalidOperationException("Native draw resources cannot be created before preflight completes.");
        }

        _diagnostics?.PaintRequest();
        var finalColor = SkiaTileRenderer.ToColor(descriptor.Color, descriptor.Opacity);
        var strokeWidth = style == SKPaintStyle.Stroke
            ? SkiaTileRenderer.ToPaintStrokeWidth(descriptor.Width, paintScale)
            : 0;
        var key = new PaintKey(
            style,
            finalColor,
            paintScale,
            strokeWidth,
            SkiaTileRenderer.ToStrokeCap(descriptor.Cap),
            SkiaTileRenderer.ToStrokeJoin(descriptor.Join),
            miterLimit,
            style == SKPaintStyle.Stroke && dashIntervals is { Length: > 0 }
                ? new FloatSequenceKey(dashIntervals)
                : null, descriptor.Offset, descriptor.GapWidth);

        if (_paints.TryGetValue(key, out var existing))
        {
            _diagnostics?.PaintReuseHit();
            return existing;
        }

        var created = SkiaTileRenderer.CreatePaint(
            descriptor,
            paintScale,
            style,
            dashIntervals,
            _diagnostics,
            miterLimit);
        _paints.Add(key, created);
        _paintOrder.Add(created);
        return created;
    }

    internal SKPath GetDeviceSpacePath(SKPath preparedPath, float scale)
    {
        ArgumentNullException.ThrowIfNull(preparedPath);
        ThrowIfDisposed();
        if (!_nativePhase)
        {
            throw new InvalidOperationException("Native draw resources cannot be created before preflight completes.");
        }

        if (_scratchPath is null)
        {
            _scratchPath = new SKPath();
            _diagnostics?.ScratchPathCreate();
            SkiaPathBuilder.TransientPathCreatedForTesting?.Invoke(_scratchPath);
        }
        _scratchPath.Reset();
        _diagnostics?.ScratchPathResetUse();
        _scratchPath.AddPath(preparedPath);
        SkiaTileRenderer.ThrowGeometryResourceFaultForTesting(
            SkiaGeometryDrawResourceFaultPoint.ScratchCopy);
        _scratchPath.FillType = preparedPath.FillType;
        SkiaTileRenderer.ThrowGeometryResourceFaultForTesting(
            SkiaGeometryDrawResourceFaultPoint.ScratchTransform);
        _scratchPath.Transform(new SKMatrix
        {
            ScaleX = scale,
            ScaleY = scale,
            Persp2 = 1,
        });
        return _scratchPath;
    }

    internal void DrawSubmit()
    {
        _diagnostics?.DrawSubmit();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ExceptionDispatchInfo? firstFailure = null;
        foreach (var paint in _paintOrder)
        {
            try
            {
                paint.Dispose();
            }
            catch (Exception exception)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        if (_scratchPath is not null)
        {
            try
            {
                _scratchPath.Dispose();
                _diagnostics?.ScratchPathDispose();
                SkiaTileRenderer.ThrowGeometryResourceFaultForTesting(
                    SkiaGeometryDrawResourceFaultPoint.ScratchDispose);
            }
            catch (Exception exception)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        _paintOrder.Clear();
        _paints.Clear();
        _dashBuffers.Clear();
        _scratchPath = null;
        firstFailure?.Throw();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SkiaGeometryDrawResourceScope));
        }
    }

    private readonly struct PaintKey : IEquatable<PaintKey>
    {
        private readonly SKPaintStyle _style;
        private readonly byte _red;
        private readonly byte _green;
        private readonly byte _blue;
        private readonly byte _alpha;
        private readonly float _paintScale;
        private readonly float _strokeWidth;
        private readonly SKStrokeCap _cap;
        private readonly SKStrokeJoin _join;
        private readonly float _miterLimit;
        private readonly FloatSequenceKey? _dash;
        private readonly double _offset;
        private readonly double _gapWidth;
        private readonly int _hashCode;

        internal PaintKey(
            SKPaintStyle style,
            SKColor color,
            float paintScale,
            float strokeWidth,
            SKStrokeCap cap,
            SKStrokeJoin join,
            float miterLimit,
            FloatSequenceKey? dash, double offset, double gapWidth)
        {
            _style = style;
            _red = color.Red;
            _green = color.Green;
            _blue = color.Blue;
            _alpha = color.Alpha;
            _paintScale = paintScale;
            _strokeWidth = strokeWidth;
            _cap = cap;
            _join = join;
            _miterLimit = miterLimit;
            _dash = dash;
            _offset = offset;
            _gapWidth = gapWidth;
            var hash = new HashCode();
            hash.Add(_style);
            hash.Add(_red);
            hash.Add(_green);
            hash.Add(_blue);
            hash.Add(_alpha);
            hash.Add(BitConverter.SingleToInt32Bits(_paintScale));
            hash.Add(BitConverter.SingleToInt32Bits(_strokeWidth));
            hash.Add(_cap);
            hash.Add(_join);
            hash.Add(_miterLimit);
            hash.Add(_dash);
            hash.Add(_offset);
            hash.Add(_gapWidth);
            _hashCode = hash.ToHashCode();
        }

        public bool Equals(PaintKey other) =>
            _style == other._style
            && _red == other._red
            && _green == other._green
            && _blue == other._blue
            && _alpha == other._alpha
            && BitConverter.SingleToInt32Bits(_paintScale)
                == BitConverter.SingleToInt32Bits(other._paintScale)
            && BitConverter.SingleToInt32Bits(_strokeWidth)
                == BitConverter.SingleToInt32Bits(other._strokeWidth)
            && _cap == other._cap
            && _join == other._join
            && _miterLimit == other._miterLimit
            && Equals(_dash, other._dash)
            && _offset == other._offset && _gapWidth == other._gapWidth;

        public override bool Equals(object? obj) => obj is PaintKey other && Equals(other);
        public override int GetHashCode() => _hashCode;
    }

    private sealed class FloatSequenceKey : IEquatable<FloatSequenceKey>
    {
        private readonly int[] _bits;
        private readonly int _hashCode;

        internal FloatSequenceKey(IReadOnlyList<float> values)
        {
            _bits = new int[values.Count];
            var hash = new HashCode();
            hash.Add(_bits.Length);
            for (var index = 0; index < values.Count; index++)
            {
                _bits[index] = BitConverter.SingleToInt32Bits(values[index]);
                hash.Add(_bits[index]);
            }

            _hashCode = hash.ToHashCode();
        }

        public bool Equals(FloatSequenceKey? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if (other is null || _bits.Length != other._bits.Length)
            {
                return false;
            }

            return _bits.AsSpan().SequenceEqual(other._bits);
        }

        public override bool Equals(object? obj) => Equals(obj as FloatSequenceKey);
        public override int GetHashCode() => _hashCode;
    }

    private sealed class DashMemoKey : IEquatable<DashMemoKey>
    {
        private readonly long _widthBits;
        private readonly int _paintScaleBits;
        private readonly long[] _values;
        private readonly int _hashCode;

        internal DashMemoKey(double width, float paintScale, IReadOnlyList<double> values)
        {
            _widthBits = BitConverter.DoubleToInt64Bits(width);
            _paintScaleBits = BitConverter.SingleToInt32Bits(paintScale);
            _values = new long[values.Count];
            var hash = new HashCode();
            hash.Add(_widthBits);
            hash.Add(_paintScaleBits);
            hash.Add(_values.Length);
            for (var index = 0; index < values.Count; index++)
            {
                _values[index] = BitConverter.DoubleToInt64Bits(values[index]);
                hash.Add(_values[index]);
            }

            _hashCode = hash.ToHashCode();
        }

        public bool Equals(DashMemoKey? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if (other is null
                || _widthBits != other._widthBits
                || _paintScaleBits != other._paintScaleBits
                || _values.Length != other._values.Length)
            {
                return false;
            }

            return _values.AsSpan().SequenceEqual(other._values);
        }

        public override bool Equals(object? obj) => Equals(obj as DashMemoKey);
        public override int GetHashCode() => _hashCode;
    }
}
