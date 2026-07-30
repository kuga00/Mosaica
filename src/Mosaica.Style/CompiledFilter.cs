using Mosaica.Core.Mvt;

namespace Mosaica.Style;

/// <summary>A pure feature filter. Geometry suitability is handled by <see cref="CompiledLayer.Matches"/>.</summary>
public sealed class CompiledFilter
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

    public bool Matches(DecodedFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return _root.Evaluate(feature);
    }
}

internal abstract class FilterNode
{
    internal abstract StyleDependencies Dependencies { get; }
    internal abstract bool Evaluate(DecodedFeature feature);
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

internal readonly record struct ComparableLiteral(string? String, bool? Bool)
{
    internal bool IsString => String is not null;
}

internal sealed class ComparisonFilterNode(
    ComparableDataKind dataKind,
    string? propertyName,
    ComparableLiteral literal,
    bool notEqual) : FilterNode
{
    internal override StyleDependencies Dependencies => dataKind == ComparableDataKind.GeometryType
        ? StyleDependencies.GeometryType
        : StyleDependencies.FeatureProperties;

    internal override bool Evaluate(DecodedFeature feature)
    {
        var equal = dataKind == ComparableDataKind.GeometryType
            ? literal.IsString
                && string.Equals(
                    literal.String,
                    GeometryTypeName(feature.Kind),
                    StringComparison.Ordinal)
            : PropertyEquals(feature);

        return notEqual ? !equal : equal;
    }

    private static string GeometryTypeName(MvtGeometryKind kind) => kind switch
    {
        MvtGeometryKind.Point => "Point",
        MvtGeometryKind.LineString => "LineString",
        MvtGeometryKind.Polygon => "Polygon",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private bool PropertyEquals(DecodedFeature feature)
    {
        if (!feature.Properties.TryGetValue(propertyName!, out var value))
        {
            return false;
        }

        if (literal.IsString)
        {
            return value.Kind == MvtValueKind.String
                && string.Equals(value.StringValue, literal.String, StringComparison.Ordinal);
        }

        return value.Kind == MvtValueKind.Bool && value.BoolValue == literal.Bool;
    }
}
