namespace Mosaica.Core;

/// <summary>
/// Local coordinates in grid units, with Extent units along each tile edge.
/// </summary>
/// <remarks>
/// <para>
/// The Y axis runs opposite to that of <see cref="WorldXY"/>.
/// X increases eastward in both coordinate systems,
/// but local Y increases southward from the northwest corner.
/// <see cref="WorldXY.Y"/> increases northward, so conversion reverses Y.
/// </para>
/// <para>
/// MVT buffers allow features to extend beyond tile boundaries.
/// Preserve negative values and values above Extent without clamping.
/// </para>
/// <para>
/// Use doubles for both integer MVT coordinates
///  (exact through 2^53) and fractional values from
/// converting <see cref="WorldXY"/> coordinates.
/// </para>
/// <para>
/// The default (0, 0) is the valid northwest corner.
/// </para>
/// </remarks>
internal readonly struct TileLocalPoint : IEquatable<TileLocalPoint>
{
    /// <summary>Eastward coordinate, from zero at the west to Extent at the east.</summary>
    public double X { get; }

    /// <summary>Southward coordinate, from zero at the north to Extent at the south.</summary>
    public double Y { get; }

    /// <summary>
    /// Creates tile-local coordinates.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// X or Y is NaN or infinite.
    /// </exception>
    public TileLocalPoint(double x, double y)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentException($"X must be finite, but was {x}.", nameof(x));
        }

        if (!double.IsFinite(y))
        {
            throw new ArgumentException($"Y must be finite, but was {y}.", nameof(y));
        }

        X = x;
        Y = y;
    }

    /// <inheritdoc />
    public bool Equals(TileLocalPoint other) =>
        X.Equals(other.X) && Y.Equals(other.Y);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TileLocalPoint other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(X, Y);

    /// <inheritdoc />
    public override string ToString() =>
        $"({X.ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
        $"{Y.ToString(System.Globalization.CultureInfo.InvariantCulture)})";

    public static bool operator ==(TileLocalPoint left, TileLocalPoint right) => left.Equals(right);

    public static bool operator !=(TileLocalPoint left, TileLocalPoint right) => !left.Equals(right);
}
