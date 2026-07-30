namespace Mosaica.Core.Sources;

/// <summary>
/// Computes tile edge coordinates in degrees from grid indices.
/// </summary>
/// <remarks>
/// <para>
/// Avoid <see cref="WebMercator.Unproject"/>.
/// It takes a <see cref="WorldXY"/> and clamps Y to the limits
/// defined by <see cref="WebMercator.WorldExtentMeters"/>.
/// Working directly from indices avoids an extra rounding step.
/// </para>
/// <para>
/// Anchor world edges to constants. Equivalent latitude formulas can
/// differ by one ULP depending on evaluation order. In measurements,
/// degrees(atan(sinh(π))) matched <see cref="WebMercator.MaxLatitudeDegrees"/>,
/// but atan(sinh(π)) * 180 / π did not.
/// Rounding at the edges would make half-open tests depend on operation order.
/// Use constants at the perimeter and formulas only for interior edges.
/// </para>
/// <para>
/// Longitude anchors document intent rather than fix rounding.
/// Longitude is linear: 0 / n * 360 - 180 is exactly -180 at every zoom,
/// and n / n * 360 - 180 is exactly 180, as verified numerically.
/// Keep these branches for symmetry with latitude.
/// Removing them produces identical results and is unobservable in tests.
/// </para>
/// <para>
/// Adjacent tiles use identical inputs and formulas for each shared interior edge.
/// （<c>LatitudeSouth(z, y) == LatitudeNorth(z, y + 1)</c>）。
/// </para>
/// </remarks>
internal static class TileEdges
{
    /// <summary>Western tile longitude in degrees.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is invalid or x is outside 0 through 2^z - 1.
    /// </exception>
    internal static double LongitudeWest(int z, int x)
    {
        var count = ValidateColumn(z, x);

        // Anchor the western world edge to a constant.
        return x == 0 ? -180.0 : LongitudeAt(count, x);
    }

    /// <summary>Eastern tile longitude in degrees.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is invalid or x is outside 0 through 2^z - 1.
    /// </exception>
    internal static double LongitudeEast(int z, int x)
    {
        var count = ValidateColumn(z, x);

        // Anchor the eastern world edge to a constant.
        return x + 1 == count ? 180.0 : LongitudeAt(count, x + 1);
    }

    /// <summary>Northern tile latitude in degrees.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is invalid or y is outside 0 through 2^z - 1.
    /// </exception>
    internal static double LatitudeNorth(int z, int y)
    {
        var count = ValidateRow(z, y);

        // Anchor the northern world edge to a constant.
        return y == 0 ? WebMercator.MaxLatitudeDegrees : LatitudeAt(count, y);
    }

    /// <summary>Southern tile latitude in degrees.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is invalid or y is outside 0 through 2^z - 1.
    /// </exception>
    internal static double LatitudeSouth(int z, int y)
    {
        var count = ValidateRow(z, y);

        // Anchor the southern world edge to a constant.
        return y + 1 == count ? -WebMercator.MaxLatitudeDegrees : LatitudeAt(count, y + 1);
    }

    /// <summary>
    /// Longitude of grid line <paramref name="line"/>. Linear, so no projection is needed.
    /// </summary>
    private static double LongitudeAt(int count, int line) =>
        (double)line / count * 360.0 - 180.0;

    /// <summary>
    /// Latitude of grid line <paramref name="line"/> from inverse Mercator projection.
    /// </summary>
    /// <remarks>
    /// Compute 2.0 * line in double precision.
    /// Doubling 2^30 as an int would overflow, but only the southernmost
    /// grid line reaches that value. The caller anchors that edge separately,
    /// so this is defensive in the current call path.
    /// </remarks>
    private static double LatitudeAt(int count, int line)
    {
        var t = Math.PI * (1.0 - 2.0 * line / count);
        return double.RadiansToDegrees(Math.Atan(Math.Sinh(t)));
    }

    private static int ValidateColumn(int z, int x)
    {
        var count = TileId.TileCount(z);

        if (x < 0 || x >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x), x, $"X must be in [0, {count - 1}] at Z={z}.");
        }

        return count;
    }

    private static int ValidateRow(int z, int y)
    {
        var count = TileId.TileCount(z);

        if (y < 0 || y >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(y), y, $"Y must be in [0, {count - 1}] at Z={z}.");
        }

        return count;
    }
}
