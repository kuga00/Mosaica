using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Mosaica.Core.Mvt;

namespace Mosaica.Style;

/// <summary>A pure feature filter. Geometry suitability is handled by <see cref="CompiledLayer.Matches"/>.</summary>
internal sealed class CompiledFilter
{
    private readonly FilterNode _root;

    internal CompiledFilter(FilterNode root)
    {
        _root = root;
        Dependencies = root.Dependencies;
        Class = DependencyClassifier.Classify(Dependencies);
    }

    public static CompiledFilter AlwaysTrue { get; } = new(new ConstantFilterNode(true));

    public ExpressionClass Class { get; }
    public StyleDependencies Dependencies { get; }

    /// <summary>Evaluates a filter that does not depend on zoom. Check <see cref="Dependencies"/> for <see cref="StyleDependencies.Zoom"/> before using this overload.</summary>
    /// <exception cref="InvalidOperationException">The filter depends on zoom; this feature-only overload has no bucket zoom context.</exception>
    public bool Matches(DecodedFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        if (Dependencies.HasFlag(StyleDependencies.Zoom))
            throw new InvalidOperationException("A zoom-dependent filter requires the internal bucket evaluation context.");
        return _root.Evaluate(feature);
    }

    internal bool Matches(DecodedFeature feature, double bucketZoom) =>
        _root.Evaluate(new StyleEvaluationContext(bucketZoom, feature));
}

internal abstract class FilterNode
{
    internal abstract StyleDependencies Dependencies { get; }
    internal abstract bool Evaluate(DecodedFeature feature);
    internal virtual bool Evaluate(StyleEvaluationContext context) => Evaluate(context.Feature!);
}

internal sealed class ExpressionFilterNode(StyleExpression expression) : FilterNode
{
    internal override StyleDependencies Dependencies => expression.Dependencies;
    internal override bool Evaluate(DecodedFeature feature) => Evaluate(new StyleEvaluationContext(0, feature));
    internal override bool Evaluate(StyleEvaluationContext context)
    {
        try { return expression.Evaluate(context) is true; }
        catch (ExpressionEvaluationException) { return false; }
    }
}

internal sealed class ConstantFilterNode(bool value) : FilterNode
{
    internal override StyleDependencies Dependencies => StyleDependencies.None;
    internal override bool Evaluate(DecodedFeature feature) => value;
}

internal sealed class HasFilterNode(string propertyName) : FilterNode
{
    internal override StyleDependencies Dependencies => StyleDependencies.FeatureProperties;
    internal override bool Evaluate(DecodedFeature feature) =>
        feature.Properties.ContainsKey(propertyName);
}

internal sealed class NotFilterNode(FilterNode operand) : FilterNode
{
    internal override StyleDependencies Dependencies => operand.Dependencies;
    internal override bool Evaluate(DecodedFeature feature) => !operand.Evaluate(feature);
}

internal sealed class AggregateFilterNode(
    bool all,
    IReadOnlyList<FilterNode> operands,
    StyleDependencies dependencies) : FilterNode
{
    internal override StyleDependencies Dependencies => dependencies;

    internal override bool Evaluate(DecodedFeature feature)
    {
        if (all)
        {
            foreach (var operand in operands)
            {
                if (!operand.Evaluate(feature))
                {
                    return false;
                }
            }

            return true;
        }

        foreach (var operand in operands)
        {
            if (operand.Evaluate(feature))
            {
                return true;
            }
        }

        return false;
    }
}

internal enum ComparableDataKind
{
    Property,
    GeometryType,
}

internal enum ComparableLiteralKind
{
    String,
    Boolean,
    Number,
}

internal enum ComparisonOperator
{
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
}

internal readonly struct ComparableLiteral
{
    private ComparableLiteral(
        ComparableLiteralKind kind,
        string? stringValue,
        bool boolValue,
        NumericValue numericValue)
    {
        Kind = kind;
        String = stringValue;
        Bool = boolValue;
        Number = numericValue;
    }

    internal ComparableLiteralKind Kind { get; }
    internal string? String { get; }
    internal bool Bool { get; }
    internal NumericValue Number { get; }

    internal bool IsString => Kind == ComparableLiteralKind.String;

    internal static ComparableLiteral FromString(string value) =>
        new(ComparableLiteralKind.String, value, false, default);

    internal static ComparableLiteral FromBoolean(bool value) =>
        new(ComparableLiteralKind.Boolean, null, value, default);

    internal static ComparableLiteral FromNumber(NumericValue value) =>
        new(ComparableLiteralKind.Number, null, false, value);
}

internal sealed class ComparisonFilterNode(
    ComparableDataKind dataKind,
    string? propertyName,
    ComparableLiteral literal,
    ComparisonOperator operation) : FilterNode
{
    internal override StyleDependencies Dependencies => dataKind == ComparableDataKind.GeometryType
        ? StyleDependencies.GeometryType
        : StyleDependencies.FeatureProperties;

    internal override bool Evaluate(DecodedFeature feature)
    {
        if (dataKind == ComparableDataKind.GeometryType)
        {
            var equal = literal.Kind == ComparableLiteralKind.String
                && string.Equals(
                    literal.String,
                    FilterValueHelpers.GeometryTypeName(feature.Kind),
                    StringComparison.Ordinal);
            return ApplyEquality(operation, equal);
        }

        if (!feature.Properties.TryGetValue(propertyName!, out var value))
        {
            return operation == ComparisonOperator.NotEqual;
        }

        return FilterValueHelpers.Apply(value, literal, operation);
    }

    private static bool ApplyEquality(ComparisonOperator operation, bool equal) => operation switch
    {
        ComparisonOperator.Equal => equal,
        ComparisonOperator.NotEqual => !equal,
        _ => false,
    };
}

internal sealed class MembershipFilterNode(
    ComparableDataKind dataKind,
    string? propertyName,
    IReadOnlyList<ComparableLiteral> literals,
    bool notIn) : FilterNode
{
    internal override StyleDependencies Dependencies => dataKind == ComparableDataKind.GeometryType
        ? StyleDependencies.GeometryType
        : StyleDependencies.FeatureProperties;

    internal override bool Evaluate(DecodedFeature feature)
    {
        var found = dataKind == ComparableDataKind.GeometryType
            ? literals.Any(literal => literal.Kind == ComparableLiteralKind.String
                && string.Equals(
                    literal.String,
                    FilterValueHelpers.GeometryTypeName(feature.Kind),
                    StringComparison.Ordinal))
            : feature.Properties.TryGetValue(propertyName!, out var value)
                && literals.Any(literal => FilterValueHelpers.EqualsValue(value, literal));

        return notIn ? !found : found;
    }
}

internal static class FilterValueHelpers
{
    internal static string GeometryTypeName(MvtGeometryKind kind) => kind switch
    {
        MvtGeometryKind.Point => "Point",
        MvtGeometryKind.LineString => "LineString",
        MvtGeometryKind.Polygon => "Polygon",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal static bool Apply(
        MvtValue value,
        ComparableLiteral literal,
        ComparisonOperator operation)
    {
        if (literal.Kind == ComparableLiteralKind.String)
        {
            var equal = value.Kind == MvtValueKind.String
                && string.Equals(value.StringValue, literal.String, StringComparison.Ordinal);
            return ApplyEquality(operation, equal);
        }

        if (literal.Kind == ComparableLiteralKind.Boolean)
        {
            var equal = value.Kind == MvtValueKind.Bool && value.BoolValue == literal.Bool;
            return ApplyEquality(operation, equal);
        }

        if (!NumericValue.TryFromMvt(value, out var actual))
        {
            return operation == ComparisonOperator.NotEqual;
        }

        if (actual.IsNaN || literal.Number.IsNaN)
        {
            return operation == ComparisonOperator.NotEqual;
        }

        var comparison = NumericValue.Compare(actual, literal.Number);
        return operation switch
        {
            ComparisonOperator.Equal => comparison == 0,
            ComparisonOperator.NotEqual => comparison != 0,
            ComparisonOperator.Less => comparison < 0,
            ComparisonOperator.LessOrEqual => comparison <= 0,
            ComparisonOperator.Greater => comparison > 0,
            ComparisonOperator.GreaterOrEqual => comparison >= 0,
            _ => false,
        };
    }

    internal static bool EqualsValue(MvtValue value, ComparableLiteral literal)
    {
        if (literal.Kind == ComparableLiteralKind.String)
        {
            return value.Kind == MvtValueKind.String
                && string.Equals(value.StringValue, literal.String, StringComparison.Ordinal);
        }

        if (literal.Kind == ComparableLiteralKind.Boolean)
        {
            return value.Kind == MvtValueKind.Bool && value.BoolValue == literal.Bool;
        }

        return NumericValue.TryFromMvt(value, out var actual)
            && NumericValue.Compare(actual, literal.Number) == 0;
    }

    private static bool ApplyEquality(ComparisonOperator operation, bool equal) => operation switch
    {
        ComparisonOperator.Equal => equal,
        ComparisonOperator.NotEqual => !equal,
        _ => false,
    };
}

internal enum NumericSpecial
{
    Finite,
    NegativeInfinity,
    PositiveInfinity,
    NaN,
}

/// <summary>
/// Exact rational representation for filter comparison.  Integers, decimal JSON
/// literals, and binary floating-point values are compared without converting to
/// double, so values around 2^53 and UInt64.MaxValue remain distinguishable.
/// </summary>
internal readonly struct NumericValue
{
    // Style JSON is external input.  Refuse exponents that would require
    // materializing an unbounded BigInteger rather than allowing a short token
    // such as 1e1000000000 to consume process-wide resources.
    private const long MaxDecimalScale = 100_000;

    private NumericValue(NumericSpecial special, BigInteger numerator, BigInteger denominator)
    {
        Special = special;
        Numerator = numerator;
        Denominator = denominator;
    }

    internal NumericSpecial Special { get; }
    internal BigInteger Numerator { get; }
    internal BigInteger Denominator { get; }
    internal bool IsNaN => Special == NumericSpecial.NaN;

    internal static bool TryParseJson(JsonElement element, out NumericValue value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        var text = element.GetRawText();
        var exponentIndex = text.IndexOfAny(['e', 'E']);
        var mantissa = exponentIndex >= 0 ? text[..exponentIndex] : text;
        long exponent = 0;
        if (exponentIndex >= 0
            && !long.TryParse(
                text[(exponentIndex + 1)..],
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out exponent))
        {
            return false;
        }

        if (exponent > MaxDecimalScale || exponent < -MaxDecimalScale)
        {
            return false;
        }

        var negative = mantissa.Length > 0 && mantissa[0] == '-';
        var digits = negative ? mantissa[1..] : mantissa;
        var decimalIndex = digits.IndexOf('.');
        var fractionalDigits = decimalIndex < 0 ? 0 : digits.Length - decimalIndex - 1;
        var integerDigits = decimalIndex < 0
            ? digits
            : string.Concat(digits.AsSpan(0, decimalIndex), digits.AsSpan(decimalIndex + 1));
        if (integerDigits.Length == 0
            || integerDigits.Any(static character => character is < '0' or > '9'))
        {
            return false;
        }

        var numerator = BigInteger.Parse(
            (negative ? "-" : string.Empty) + integerDigits,
            CultureInfo.InvariantCulture);
        if (exponent < long.MinValue + fractionalDigits)
        {
            return false;
        }

        var scale = exponent - fractionalDigits;
        if (scale > MaxDecimalScale || scale < -MaxDecimalScale)
        {
            return false;
        }

        if (scale >= 0)
        {
            if (scale > int.MaxValue)
            {
                return false;
            }

            numerator *= BigInteger.Pow(10, (int)scale);
            value = Finite(numerator, BigInteger.One);
        }
        else
        {
            if (scale <= int.MinValue)
            {
                return false;
            }

            value = Finite(numerator, BigInteger.Pow(10, (int)-scale));
        }

        return true;
    }

    internal static bool TryFromMvt(MvtValue value, out NumericValue numeric)
    {
        switch (value.Kind)
        {
            case MvtValueKind.Int64:
                numeric = Finite(value.Int64Value, BigInteger.One);
                return true;
            case MvtValueKind.SInt64:
                numeric = Finite(value.SInt64Value, BigInteger.One);
                return true;
            case MvtValueKind.UInt64:
                numeric = Finite(new BigInteger(value.UInt64Value), BigInteger.One);
                return true;
            case MvtValueKind.Float:
                numeric = FromFloat(value.FloatValue);
                return true;
            case MvtValueKind.Double:
                numeric = FromDouble(value.DoubleValue);
                return true;
            default:
                numeric = default;
                return false;
        }
    }

    internal static int Compare(NumericValue left, NumericValue right)
    {
        if (left.Special == NumericSpecial.NaN || right.Special == NumericSpecial.NaN)
        {
            return int.MinValue;
        }

        if (left.Special != NumericSpecial.Finite || right.Special != NumericSpecial.Finite)
        {
            return CompareSpecial(left.Special, right.Special);
        }

        return (left.Numerator * right.Denominator).CompareTo(right.Numerator * left.Denominator);
    }

    private static NumericValue FromFloat(float value)
    {
        var bits = BitConverter.SingleToInt32Bits(value);
        var negative = (bits & int.MinValue) != 0;
        var exponent = (bits >> 23) & 0xff;
        var mantissa = bits & 0x7fffff;
        if (exponent == 0xff)
        {
            return mantissa == 0
                ? new NumericValue(
                    negative ? NumericSpecial.NegativeInfinity : NumericSpecial.PositiveInfinity,
                    default,
                    default)
                : new NumericValue(NumericSpecial.NaN, default, default);
        }

        var significand = exponent == 0 ? mantissa : (1 << 23) | mantissa;
        if (negative)
        {
            significand = -significand;
        }

        var binaryExponent = exponent == 0 ? -149 : exponent - 127 - 23;
        return FromBinary(significand, binaryExponent);
    }

    private static NumericValue FromDouble(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        var negative = (bits & long.MinValue) != 0;
        var exponent = (int)((bits >> 52) & 0x7ff);
        var mantissa = bits & 0x000f_ffff_ffff_ffffL;
        if (exponent == 0x7ff)
        {
            return mantissa == 0
                ? new NumericValue(
                    negative ? NumericSpecial.NegativeInfinity : NumericSpecial.PositiveInfinity,
                    default,
                    default)
                : new NumericValue(NumericSpecial.NaN, default, default);
        }

        var significand = exponent == 0
            ? new BigInteger(mantissa)
            : new BigInteger((1L << 52) | mantissa);
        if (negative)
        {
            significand = -significand;
        }

        var binaryExponent = exponent == 0 ? -1074 : exponent - 1023 - 52;
        return FromBinary(significand, binaryExponent);
    }

    private static NumericValue FromBinary(BigInteger significand, int exponent)
    {
        if (exponent >= 0)
        {
            return Finite(significand << exponent, BigInteger.One);
        }

        return Finite(significand, BigInteger.One << -exponent);
    }

    private static NumericValue Finite(BigInteger numerator, BigInteger denominator)
    {
        if (numerator.IsZero)
        {
            return new NumericValue(NumericSpecial.Finite, BigInteger.Zero, BigInteger.One);
        }

        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        var gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator);
        return new NumericValue(NumericSpecial.Finite, numerator / gcd, denominator / gcd);
    }

    private static int CompareSpecial(NumericSpecial left, NumericSpecial right)
    {
        if (left == right)
        {
            return 0;
        }

        if (left == NumericSpecial.NegativeInfinity || right == NumericSpecial.PositiveInfinity)
        {
            return -1;
        }

        if (left == NumericSpecial.PositiveInfinity || right == NumericSpecial.NegativeInfinity)
        {
            return 1;
        }

        if (left == NumericSpecial.NegativeInfinity)
        {
            return -1;
        }

        if (left == NumericSpecial.PositiveInfinity)
        {
            return 1;
        }

        if (right == NumericSpecial.NegativeInfinity)
        {
            return 1;
        }

        if (right == NumericSpecial.PositiveInfinity)
        {
            return -1;
        }

        return int.MinValue;
    }
}
