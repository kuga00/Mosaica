namespace Mosaica.Style;

/// <summary>Validated, immutable numeric input retained for a flat fill-extrusion fallback.</summary>
internal readonly struct FillExtrusionNumericDescriptor : IEquatable<FillExtrusionNumericDescriptor>
{
    private FillExtrusionNumericDescriptor(double constant, string? property)
    {
        Constant = constant;
        Property = property;
    }

    internal double Constant { get; }
    internal string? Property { get; }
    internal bool IsIdentity => Property is not null;
    internal StyleDependencies Dependencies => IsIdentity ? StyleDependencies.FeatureProperties : StyleDependencies.None;

    internal static FillExtrusionNumericDescriptor FromConstant(double value) =>
        new(value, null);

    internal static FillExtrusionNumericDescriptor FromIdentity(string property)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        return new(0.0, new string(property.ToCharArray()));
    }

    internal bool TryGetConstant(out double value)
    {
        value = Constant;
        return !IsIdentity;
    }

    public bool Equals(FillExtrusionNumericDescriptor other) =>
        Constant == other.Constant
        && string.Equals(Property, other.Property, StringComparison.Ordinal);

    public override bool Equals(object? obj) =>
        obj is FillExtrusionNumericDescriptor other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Constant, Property);
}

/// <summary>Internal constant flat paint produced by a fill-extrusion layer.</summary>
internal readonly record struct FillExtrusionPaint(StyleColor Color, double Opacity);

/// <summary>Internal compiled representation of a fill-extrusion layer.</summary>
internal sealed class CompiledFillExtrusionStyle
{
    internal CompiledFillExtrusionStyle(
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        FillExtrusionNumericDescriptor @base,
        FillExtrusionNumericDescriptor height)
    {
        Color = color ?? throw new ArgumentNullException(nameof(color));
        Opacity = opacity ?? throw new ArgumentNullException(nameof(opacity));
        Base = @base;
        Height = height;
    }

    internal StyleValue<StyleColor> Color { get; }
    internal StyleValue<double> Opacity { get; }
    internal FillExtrusionNumericDescriptor Base { get; }
    internal FillExtrusionNumericDescriptor Height { get; }
}
