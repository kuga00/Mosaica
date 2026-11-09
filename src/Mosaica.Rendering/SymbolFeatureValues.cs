using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering;

// Prepared layout values stay with the feature; only one bucket is retained.
internal sealed class SymbolFeatureValues
{
    private readonly CompiledSymbolStyle _symbol;
    private readonly DecodedFeature _feature;
    private readonly object _gate = new();
    private readonly Dictionary<object, object?> _data = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(object Property, double Zoom), object?> _bucket = new();
    private double _activeBucket = double.NaN;

    internal static bool IsFeatureExpression<T>(StyleValue<T> value) =>
        value is ExpressionStyleValue<T> && value.Class is ExpressionClass.Data or ExpressionClass.Composite;

    internal static SymbolFeatureValues? Create(CompiledSymbolStyle? symbol, DecodedFeature feature)
    {
        if (symbol is null || !(IsFeatureExpression(symbol.SortKey) || IsFeatureExpression(symbol.TextAnchor)
            || IsFeatureExpression(symbol.IconRotate) || IsFeatureExpression(symbol.TextSize)
            || IsFeatureExpression(symbol.IconSize) || IsFeatureExpression(symbol.TextColor)
            || IsFeatureExpression(symbol.TextHaloColor) || IsFeatureExpression(symbol.IconOpacity)
            || symbol.IconImage is ExpressionStyleValue<string> && symbol.IconImage.Class == ExpressionClass.Composite))
            return null;
        return new(symbol, feature);
    }

    private SymbolFeatureValues(CompiledSymbolStyle symbol, DecodedFeature feature)
    {
        _symbol = symbol;
        _feature = feature;
        void Prepare<T>(StyleValue<T> value)
        {
            if (value is ExpressionStyleValue<T> && value.Class == ExpressionClass.Data && !_data.ContainsKey(value))
                _data.Add(value, value.Evaluate(new(0, feature)).Value);
        }
        Prepare(symbol.SortKey); Prepare(symbol.TextAnchor); Prepare(symbol.IconRotate);
        Prepare(symbol.TextSize); Prepare(symbol.IconSize); Prepare(symbol.TextColor);
        Prepare(symbol.TextHaloColor); Prepare(symbol.IconOpacity);
    }

    internal string IconName(double bucket) => At(_symbol.IconImage, bucket, bucket);

    internal T At<T>(StyleValue<T> style, double bucket, double zoom)
    {
        if (_data.TryGetValue(style, out var data)) return (T)data!;
        lock (_gate)
        {
            if (bucket != _activeBucket)
            {
                _bucket.Clear();
                _activeBucket = bucket;
            }
            var key = ((object)style, zoom);
            if (!_bucket.TryGetValue(key, out var value))
            {
                value = style.Evaluate(new(zoom, _feature)).Value;
                _bucket.Add(key, value);
            }
            return (T)value!;
        }
    }
}
