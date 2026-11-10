using Mosaica.Core.Mvt;
using System.Text;
using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Mosaica.Style.Tests")]

namespace Mosaica.Style;

/// <summary>Inputs supplied when a typed style value is resolved.</summary>
public readonly struct StyleEvaluationContext
{
    public StyleEvaluationContext(double zoom, DecodedFeature? feature)
    {
        if (!double.IsFinite(zoom))
        {
            throw new ArgumentOutOfRangeException(nameof(zoom), zoom, "Zoom must be finite.");
        }

        Zoom = zoom;
        Feature = feature;
    }

    public double Zoom { get; }
    public DecodedFeature? Feature { get; }
}

/// <summary>Classifies a typed style-value evaluation failure.</summary>
public enum FailureKind
{
    FeatureRequiredButNull = 0,
    PropertyMissing,
    PropertyTypeMismatch,
}

/// <summary>Represents either a resolved value or a recoverable evaluation failure.</summary>
public readonly struct EvaluationResult<T>
{
    internal EvaluationResult(bool isSuccess, T value, FailureKind failure)
    {
        IsSuccess = isSuccess;
        Value = value;
        Failure = failure;
    }

    public bool IsSuccess { get; }
    public T Value { get; }
    public FailureKind Failure { get; }

    internal static EvaluationResult<T> Success(T value) => new(true, value, default);

    internal static EvaluationResult<T> Failed(FailureKind failure) => new(false, default!, failure);
}

internal readonly record struct CameraStop<T>(double Zoom, T Value);

internal abstract class StyleValue<T>
{
    internal abstract StyleDependencies Dependencies { get; }

    internal ExpressionClass Class => DependencyClassifier.Classify(Dependencies);

    internal abstract bool IsConstant { get; }

    internal abstract bool TryGetConstant(out T value);

    internal abstract EvaluationResult<T> Evaluate(StyleEvaluationContext context);
    internal virtual double InterpolationFactor(double zoom, double lower, double upper) => 0;
    internal virtual IReadOnlyList<double> ZoomStops => [];

    internal static StyleValue<T> Constant(T value) => new ConstantStyleValue<T>(value);

    internal static StyleValue<T> CameraStops(
        IReadOnlyList<CameraStop<T>> stops,
        double @base,
        Func<T, T, double, T> interpolate) =>
        new CameraStopsStyleValue<T>(stops, @base, interpolate);

    internal static StyleValue<T> DiscreteStops(IReadOnlyList<CameraStop<T>> stops) =>
        new DiscreteStopsStyleValue<T>(stops);

    internal static StyleValue<string> FeatureToken(IReadOnlyList<FeatureTokenSegment> segments) =>
        new FeatureTokenStyleValue(segments);
}

internal sealed class ConstantStyleValue<T>(T value) : StyleValue<T>
{
    internal override StyleDependencies Dependencies => StyleDependencies.None;

    internal override bool IsConstant => true;

    internal override bool TryGetConstant(out T constant)
    {
        constant = value;
        return true;
    }

    internal override EvaluationResult<T> Evaluate(StyleEvaluationContext context) =>
        EvaluationResult<T>.Success(value);
}

internal sealed class CameraStopsStyleValue<T> : StyleValue<T>
{
    private readonly IReadOnlyList<CameraStop<T>> _stops;
    private readonly double _base;
    private readonly Func<T, T, double, T> _interpolate;

    internal CameraStopsStyleValue(
        IReadOnlyList<CameraStop<T>> stops,
        double @base,
        Func<T, T, double, T> interpolate)
    {
        _stops = stops;
        _base = @base;
        _interpolate = interpolate;
    }

    internal override StyleDependencies Dependencies => StyleDependencies.Zoom;

    internal override bool IsConstant => false;

    internal override bool TryGetConstant(out T constant)
    {
        constant = default!;
        return false;
    }

    internal override EvaluationResult<T> Evaluate(StyleEvaluationContext context)
    {
        var zoom = context.Zoom;
        if (_stops.Count == 1 || zoom <= _stops[0].Zoom)
        {
            return EvaluationResult<T>.Success(_stops[0].Value);
        }

        var last = _stops.Count - 1;
        if (zoom >= _stops[last].Zoom)
        {
            return EvaluationResult<T>.Success(_stops[last].Value);
        }

        for (var index = 1; index < _stops.Count; index++)
        {
            var upper = _stops[index];
            if (zoom > upper.Zoom)
            {
                continue;
            }

            var lower = _stops[index - 1];
            if (zoom == upper.Zoom)
            {
                return EvaluationResult<T>.Success(upper.Value);
            }

            var t = _base == 1.0
                ? (zoom - lower.Zoom) / (upper.Zoom - lower.Zoom)
                : CurvedInterpolationFactor(zoom, lower.Zoom, upper.Zoom);
            return EvaluationResult<T>.Success(_interpolate(lower.Value, upper.Value, t));
        }

        return EvaluationResult<T>.Success(_stops[last].Value);
    }

    private double CurvedInterpolationFactor(double zoom, double lower, double upper)
    {
        var lowerScale = Math.Pow(_base, zoom - lower);
        var upperScale = Math.Pow(_base, upper - lower);
        var denominator = upperScale - 1.0;
        var factor = (lowerScale - 1.0) / denominator;
        return double.IsFinite(factor)
            ? factor
            : (zoom - lower) / (upper - lower);
    }
}

internal sealed class DiscreteStopsStyleValue<T> : StyleValue<T>
{
    private readonly IReadOnlyList<CameraStop<T>> _stops;

    internal DiscreteStopsStyleValue(IReadOnlyList<CameraStop<T>> stops)
    {
        ArgumentNullException.ThrowIfNull(stops);
        if (stops.Count == 0)
        {
            throw new ArgumentException("At least one stop is required.", nameof(stops));
        }

        _stops = stops.ToArray();
    }

    internal override StyleDependencies Dependencies => StyleDependencies.Zoom;

    internal override bool IsConstant => false;

    internal override bool TryGetConstant(out T constant)
    {
        constant = default!;
        return false;
    }

    internal bool AnyReachableValue(Predicate<T> matches)
    {
        // The first declaration also applies below the first zoom.
        if (matches(_stops[0].Value)) return true;
        for (var i = 1; i < _stops.Count; i++)
        {
            // At a duplicate zoom only the last declaration can be selected.
            if (i + 1 < _stops.Count && _stops[i].Zoom == _stops[i + 1].Zoom) continue;
            if (matches(_stops[i].Value)) return true;
        }
        return false;
    }

    internal override EvaluationResult<T> Evaluate(StyleEvaluationContext context)
    {
        var value = _stops[0].Value;
        for (var i = 1; i < _stops.Count; i++)
        {
            if (context.Zoom < _stops[i].Zoom)
            {
                break;
            }

            // Deliberately overwrite on equal zoom: discrete duplicate stops
            // use the last declaration (Mapbox style semantics).
            value = _stops[i].Value;
        }

        return EvaluationResult<T>.Success(value);
    }
}

internal readonly record struct FeatureTokenSegment(bool IsToken, string Text);

internal sealed class FeatureTokenStyleValue : StyleValue<string>
{
    private readonly FeatureTokenSegment[] _segments;

    internal FeatureTokenStyleValue(IReadOnlyList<FeatureTokenSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        _segments = segments.ToArray();
    }

    internal override StyleDependencies Dependencies => StyleDependencies.FeatureProperties;

    internal override bool IsConstant => false;

    internal override bool TryGetConstant(out string value)
    {
        value = string.Empty;
        return false;
    }

    internal override EvaluationResult<string> Evaluate(StyleEvaluationContext context)
    {
        var feature = context.Feature;
        var builder = new StringBuilder();

        foreach (var segment in _segments)
        {
            if (!segment.IsToken)
            {
                builder.Append(segment.Text);
                continue;
            }

            if (feature is null)
            {
                return EvaluationResult<string>.Failed(FailureKind.FeatureRequiredButNull);
            }

            if (!feature.Properties.TryGetValue(segment.Text, out var property))
            {
                continue;
            }

            var text = property.Kind switch
            {
                MvtValueKind.String => property.StringValue,
                MvtValueKind.Double => FormatNumber(property.DoubleValue),
                MvtValueKind.Float => FormatNumber((double)property.FloatValue),
                MvtValueKind.Int64 => FormatNumber((double)property.Int64Value),
                MvtValueKind.UInt64 => FormatNumber((double)property.UInt64Value),
                MvtValueKind.SInt64 => FormatNumber((double)property.SInt64Value),
                MvtValueKind.Bool => property.BoolValue ? "true" : "false",
                _ => null,
            };
            if (text is null)
            {
                return EvaluationResult<string>.Failed(FailureKind.PropertyTypeMismatch);
            }

            builder.Append(text);
        }

        return EvaluationResult<string>.Success(builder.ToString());
    }

    // Normalize the invariant shortest round-trip digits to Number::toString's
    // decimal/exponential thresholds. Float and integer inputs are widened first.
    internal static string FormatNumber(double value)
    {
        if (value == 0) return "0";
        if (!double.IsFinite(value)) return value.ToString(CultureInfo.InvariantCulture);
        var sign = value < 0 ? "-" : "";
        var raw = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var e = raw.IndexOf('E');
        var exponent = e < 0 ? 0 : int.Parse(raw.AsSpan(e + 1), CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? raw : raw[..e];
        var dot = mantissa.IndexOf('.');
        var decimalPosition = (dot < 0 ? mantissa.Length : dot) + exponent;
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        var leading = digits.Length - digits.TrimStart('0').Length;
        decimalPosition -= leading;
        digits = digits[leading..].TrimEnd('0');
        if (decimalPosition > 0 && decimalPosition <= 21)
            return sign + (decimalPosition >= digits.Length
                ? digits + new string('0', decimalPosition - digits.Length)
                : digits.Insert(decimalPosition, "."));
        if (decimalPosition <= 0 && decimalPosition > -6)
            return sign + "0." + new string('0', -decimalPosition) + digits;
        var power = decimalPosition - 1;
        return sign + digits[0] + (digits.Length > 1 ? "." + digits[1..] : "")
            + "e" + (power >= 0 ? "+" : "") + power.ToString(CultureInfo.InvariantCulture);
    }
}

internal static class StyleValueInterpolation
{
    internal static double Number(double lower, double upper, double t) =>
        lower + t * (upper - lower);

    internal static StyleColor Color(StyleColor lower, StyleColor upper, double t) =>
        new(
            RoundChannel(lower.R, upper.R, t),
            RoundChannel(lower.G, upper.G, t),
            RoundChannel(lower.B, upper.B, t),
            RoundChannel(lower.A, upper.A, t));

    private static byte RoundChannel(byte lower, byte upper, double t) =>
        (byte)Math.Clamp(
            Math.Round(lower + t * (upper - lower), MidpointRounding.AwayFromZero),
            byte.MinValue,
            byte.MaxValue);
}
