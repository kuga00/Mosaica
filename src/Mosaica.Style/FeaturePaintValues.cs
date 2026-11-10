using Mosaica.Core.Mvt;

namespace Mosaica.Style;

// Each feature owns Data results and at most one bucket's Composite endpoints.
// No native drawing resource or unbounded per-zoom dictionary is retained here.
internal sealed class BoundPaintValue<T>
{
    private readonly StyleValue<T> _source;
    private readonly DecodedFeature? _feature;
    private readonly Func<T, T, double, T> _interpolate;
    private readonly T _fallback;
    private readonly T _data;
    private readonly object _gate = new();
    private Endpoints? _cached;
    private sealed record Endpoints(double Zoom, T Lower, T Upper);

    internal BoundPaintValue(StyleValue<T> source, DecodedFeature feature, T fallback, Func<T, T, double, T> interpolate)
    {
        _source = source;
        _feature = source.Class == ExpressionClass.Composite ? feature : null;
        _fallback = fallback;
        _interpolate = interpolate;
        _data = source.Class == ExpressionClass.Data ? source.Evaluate(new(0, feature)).Value : fallback;
    }

    internal T Evaluate(double displayZoom, double bucketZoom)
    {
        if (_source.Class == ExpressionClass.Data) return _data;
        Endpoints endpoints;
        lock (_gate)
        {
            if (_cached is not { } cached || cached.Zoom != bucketZoom)
                _cached = new(bucketZoom, _source.Evaluate(new(bucketZoom, _feature)).Value,
                    _source.Evaluate(new(bucketZoom + 1, _feature)).Value);
            endpoints = _cached;
        }
        var factor = Math.Clamp(_source.InterpolationFactor(displayZoom, bucketZoom, bucketZoom + 1), 0, 1);
        if (!double.IsFinite(factor)) return _fallback;
        var value = _interpolate(endpoints.Lower, endpoints.Upper, factor);
        return value is double number && !double.IsFinite(number) ? _fallback : value;
    }
}

internal sealed class FeaturePaintValues
{
    private readonly BoundPaintValue<StyleColor>? _color;
    private readonly BoundPaintValue<StyleColor>? _outline;
    private readonly BoundPaintValue<double>? _opacity;
    private readonly BoundPaintValue<double>? _width;
    private readonly BoundPaintValue<double>? _offset;
    private readonly BoundPaintValue<double>? _gapWidth;

    internal FeaturePaintValues(DecodedFeature feature, StyleValue<StyleColor> color, StyleValue<double> opacity,
        StyleValue<double>? width = null, StyleValue<StyleColor>? outline = null,
        StyleValue<double>? offset = null, StyleValue<double>? gapWidth = null)
    {
        _color = Bind(color, feature, new StyleColor(0, 0, 0, 255), CompositeColor);
        _outline = ReferenceEquals(outline, color) ? _color
            : outline is null ? null : Bind(outline, feature, new StyleColor(0, 0, 0, 255), CompositeColor);
        _opacity = Bind(opacity, feature, 1d, StyleValueInterpolation.Number);
        _width = width is null ? null : Bind(width, feature, 1d, StyleValueInterpolation.Number);
        _offset = offset is null ? null : Bind(offset, feature, 0d, StyleValueInterpolation.Number);
        _gapWidth = gapWidth is null ? null : Bind(gapWidth, feature, 0d, StyleValueInterpolation.Number);
    }

    private static BoundPaintValue<T>? Bind<T>(StyleValue<T> value, DecodedFeature feature, T fallback, Func<T, T, double, T> interpolate) =>
        value.Class is ExpressionClass.Data or ExpressionClass.Composite ? new(value, feature, fallback, interpolate) : null;

    // GL's paint attributes store premultiplied RGBA, whereas StyleColor is
    // straight RGBA. Do not change the legacy camera-expression interpolation.
    internal static StyleColor CompositeColor(StyleColor lower, StyleColor upper, double t)
    {
        var alpha = lower.A + t * (upper.A - lower.A);
        if (alpha <= 0) return new(0, 0, 0, 0);
        byte Channel(byte low, byte high) => (byte)Math.Clamp(Math.Round(
            (low * lower.A * (1 - t) + high * upper.A * t) / alpha, MidpointRounding.AwayFromZero), 0, 255);
        return new(Channel(lower.R, upper.R), Channel(lower.G, upper.G), Channel(lower.B, upper.B),
            (byte)Math.Clamp(Math.Round(alpha, MidpointRounding.AwayFromZero), 0, 255));
    }

    internal StyleColor Color(StyleColor shared, double zoom, double bucket) => _color?.Evaluate(zoom, bucket) ?? shared;
    internal StyleColor Outline(StyleColor shared, double zoom, double bucket) => _outline?.Evaluate(zoom, bucket) ?? shared;
    internal double Opacity(double shared, double zoom, double bucket) => _opacity?.Evaluate(zoom, bucket) ?? shared;
    internal double Width(double shared, double zoom, double bucket) => _width?.Evaluate(zoom, bucket) ?? shared;
    internal double Offset(double shared, double zoom, double bucket) => _offset?.Evaluate(zoom, bucket) ?? shared;
    internal double GapWidth(double shared, double zoom, double bucket) => Math.Max(0, _gapWidth?.Evaluate(zoom, bucket) ?? shared);
}
