namespace Mosaica.Core;

/// <summary>
/// Insets that reduce the usable viewport on four sides.
/// </summary>
/// <remarks>
/// <para>
/// A side panel or toolbar can shift the apparent map center
/// away from the screen center. Insets describe that offset.
/// </para>
/// <para>
/// Each inset is finite and nonnegative. The all-zero default is valid.
/// </para>
/// </remarks>
internal readonly struct Insets : IEquatable<Insets>
{
    /// <summary>No padding.</summary>
    public static Insets Zero => default;

    /// <summary>Finite, nonnegative left inset.</summary>
    public double Left { get; }

    /// <summary>Finite, nonnegative top inset.</summary>
    public double Top { get; }

    /// <summary>Finite, nonnegative right inset.</summary>
    public double Right { get; }

    /// <summary>Finite, nonnegative bottom inset.</summary>
    public double Bottom { get; }

    /// <summary>
    /// Creates the insets.
    /// </summary>
    /// <remarks>
    /// Even finite inputs can overflow <see cref="Horizontal"/> or <see cref="Vertical"/>.
    /// Validate sums now so getters never unexpectedly return infinity.
    /// </remarks>
    /// <exception cref="ArgumentException">An inset is NaN or infinite.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An inset is negative or an opposing pair sums beyond the range of <see cref="double"/>.
    /// </exception>
    public Insets(double left, double top, double right, double bottom)
    {
        RequireFiniteNonNegative(left, nameof(left));
        RequireFiniteNonNegative(top, nameof(top));
        RequireFiniteNonNegative(right, nameof(right));
        RequireFiniteNonNegative(bottom, nameof(bottom));

        if (!double.IsFinite(left + right))
        {
            throw new ArgumentOutOfRangeException(
                nameof(left), left, "The sum of Left and Right overflows the range of double.");
        }

        if (!double.IsFinite(top + bottom))
        {
            throw new ArgumentOutOfRangeException(
                nameof(top), top, "The sum of Top and Bottom overflows the range of double.");
        }

        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }

    /// <summary>Sum of left and right insets, checked for finiteness at construction.</summary>
    public double Horizontal => Left + Right;

    /// <summary>Sum of top and bottom insets, checked for finiteness at construction.</summary>
    public double Vertical => Top + Bottom;

    private static void RequireFiniteNonNegative(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"Value must be finite, but was {value}.", paramName);
        }

        if (value < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must not be negative.");
        }
    }

    /// <inheritdoc />
    public bool Equals(Insets other) =>
        Left.Equals(other.Left) && Top.Equals(other.Top) &&
        Right.Equals(other.Right) && Bottom.Equals(other.Bottom);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Insets other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);

    /// <inheritdoc />
    public override string ToString() => $"[{Left}, {Top}, {Right}, {Bottom}]";

    public static bool operator ==(Insets left, Insets right) => left.Equals(right);

    public static bool operator !=(Insets left, Insets right) => !left.Equals(right);
}
