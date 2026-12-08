namespace Mosaica.Core;

/// <summary>
/// Tile grid operations.
/// </summary>
internal static class TileGrid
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
    /// Converts Web Mercator coordinates to local coordinates in the given tile.
    /// </summary>
    /// <param name="world">Source coordinates.</param>
    /// <param name="context">Tile placement and extent.</param>
    /// <remarks>
    /// Reverse the Y axis. <see cref="WorldXY.Y"/> increases northward,
    /// whereas <see cref="TileLocalPoint.Y"/> increases southward,
    /// so measure from the northern edge.
    /// Do not clamp to the extent; preserve geometry buffers.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    /// <exception cref="ArgumentException">A world coordinate is nonfinite.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The result exceeds the range of a double.
    /// Never silently return nonfinite coordinates for finite input.
    /// </exception>
    public static TileLocalPoint WorldToTileLocal(WorldXY world, TileGeometryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        RequireFinite(world.X, nameof(world), "X");
        RequireFinite(world.Y, nameof(world), "Y");

        var span = TileSpanMeters(context.Tile.Z);
        var extent = context.Extent;

        var west = WestEdgeMeters(context, span);
        var north = NorthEdgeMeters(context, span);

        var localX = (world.X - west) / span * extent;
        var localY = (north - world.Y) / span * extent;

        RequireFiniteResult(localX, nameof(world), "X");
        RequireFiniteResult(localY, nameof(world), "Y");

        return new TileLocalPoint(localX, localY);
    }

    /// <summary>
    /// Converts tile-local coordinates to Web Mercator coordinates.
    /// </summary>
    /// <param name="local">Source coordinates.</param>
    /// <param name="context">Tile placement and extent.</param>
    /// <remarks>
    /// Inverse of <see cref="WorldToTileLocal"/>. Reverse Y again.
    /// The world copy in <see cref="TileGeometryContext.Placement"/> maps identical
    /// local coordinates to distinct world positions for different wraps.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The result exceeds the range of a double.
    /// </exception>
    public static WorldXY TileLocalToWorld(TileLocalPoint local, TileGeometryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // TileLocalPoint already enforces finite values at construction.
        var span = TileSpanMeters(context.Tile.Z);
        var extent = context.Extent;

        var west = WestEdgeMeters(context, span);
        var north = NorthEdgeMeters(context, span);

        var worldX = west + local.X / extent * span;
        var worldY = north - local.Y / extent * span;

        RequireFiniteResult(worldX, nameof(local), "X");
        RequireFiniteResult(worldY, nameof(local), "Y");

        return new WorldXY(worldX, worldY);
    }

    /// <summary>Tile side length in meters at the specified zoom.</summary>
    private static double TileSpanMeters(int z) =>
        2.0 * WebMercator.WorldExtentMeters / TileId.TileCount(z);

    /// <summary>
    /// Western edge X in meters, including the world copy.
    /// </summary>
    /// <remarks>
    /// Wrap is an int and Z is at most 30, so multiplying
    /// <see cref="TilePlacement.UnwrappedX"/> by the span stays finite.
    /// </remarks>
    private static double WestEdgeMeters(TileGeometryContext context, double span) =>
        -WebMercator.WorldExtentMeters + context.Placement.UnwrappedX * span;

    /// <summary>Northern edge Y in meters. Only canonical Y matters because it never wraps.</summary>
    private static double NorthEdgeMeters(TileGeometryContext context, double span) =>
        WebMercator.WorldExtentMeters - context.Tile.Y * span;

    private static void RequireFinite(double value, string paramName, string component)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException(
                $"{component} must be finite, but was {value}.", paramName);
        }
    }

    private static void RequireFiniteResult(double value, string paramName, string component)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(
                paramName, value,
                $"The converted {component} overflows the range of double.");
        }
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
