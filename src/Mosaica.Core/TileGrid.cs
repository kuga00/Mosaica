namespace Mosaica.Core;

/// <summary>
/// Tile grid operations.
/// </summary>
public static class TileGrid
{
    /// <summary>
    /// Splits an unwrapped X into a canonical tile and world wrap count.
    /// </summary>
    /// <param name="z">Zoom level.</param>
    /// <param name="x">
    /// X including world copies. May lie outside 0 through 2^z - 1.
    /// Accepts a long to round-trip <see cref="TilePlacement.UnwrappedX"/>.
    /// </param>
    /// <param name="y">Y must lie between 0 and 2^z - 1 inclusive.</param>
    /// <remarks>
    /// <para>
    /// Only longitude repeats. X = -1 is the easternmost tile one world west;
    /// X = 2^z is the westernmost tile one world east.
    /// </para>
    /// <para>
    /// C# remainder takes the sign of its left operand,
    /// so -1 % 4 produces -1 instead of 3.
    /// Use Euclidean modulo based on floor division.
    /// </para>
    /// <para>
    /// Y never wraps. There are no tiles beyond the poles.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is invalid, Y lies outside 0 through 2^z - 1,
    /// or the wrap count exceeds the range of an int.
    /// </exception>
    public static TilePlacement Canonicalize(int z, long x, int y)
    {
        var count = TileId.TileCount(z);

        if (y < 0 || y >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(y), y,
                $"Y must be in [0, {count - 1}] at Z={z}; the world does not wrap vertically.");
        }

        // Euclidean modulo uses a floored quotient and nonnegative remainder.
        // Use integers because double loses precision for large X values.
        var wrap = FloorDiv(x, count);
        var canonicalX = x - wrap * count;

        if (wrap < int.MinValue || wrap > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x), x,
                $"World copy index {wrap} is outside the range of Int32.");
        }

        return new TilePlacement(new TileId(z, (int)canonicalX, y), (int)wrap);
    }

    /// <summary>
    /// Floor division differs from C# truncation toward zero for negative dividends.
    /// </summary>
    private static long FloorDiv(long a, long b)
    {
        var q = a / b;

        // Subtract one for opposite signs with a remainder to round toward negative infinity.
        if (a % b != 0 && (a < 0) != (b < 0))
        {
            q--;
        }

        return q;
    }
}
