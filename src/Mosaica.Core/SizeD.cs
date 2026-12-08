namespace Mosaica.Core;

/// <summary>
/// Width and height in context-specific units, such as logical pixels for <see cref="ViewportMetrics.LogicalSize"/>.
/// </summary>
/// <remarks>
/// <para>
/// Both dimensions must be finite and nonnegative. The default (0, 0)
/// is valid before layout completes.
/// </para>
/// </remarks>
internal readonly struct SizeD : IEquatable<SizeD>
{
    /// <summary>Finite, nonnegative width.</summary>
    public double Width { get; }

    /// <summary>Finite, nonnegative height.</summary>
    public double Height { get; }

    /// <summary>
    /// Creates a size.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Width or height is NaN or infinite.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Width or height is negative.
    /// </exception>
    public SizeD(double width, double height)
    {
        RequireFinite(width, nameof(width));
        RequireFinite(height, nameof(height));
        RequireNonNegative(width, nameof(width));
        RequireNonNegative(height, nameof(height));

        Width = width;
        Height = height;
    }

    /// <summary>Whether either dimension is zero, as can happen before layout completes.</summary>
    public bool IsEmpty => Width == 0.0 || Height == 0.0;

    private static void RequireFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"Value must be finite, but was {value}.", paramName);
        }
    }

    private static void RequireNonNegative(double value, string paramName)
    {
        if (value < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must not be negative.");
        }
    }

    /// <inheritdoc />
    public bool Equals(SizeD other) => Width.Equals(other.Width) && Height.Equals(other.Height);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SizeD other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Width, Height);

    /// <inheritdoc />
    public override string ToString() =>
        $"{Width.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
        $"x{Height.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public static bool operator ==(SizeD left, SizeD right) => left.Equals(right);

    public static bool operator !=(SizeD left, SizeD right) => !left.Equals(right);
}
