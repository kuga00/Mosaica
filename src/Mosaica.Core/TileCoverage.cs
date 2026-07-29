namespace Mosaica.Core;

/// <summary>
/// Determines the tiles needed to render a viewport.
/// </summary>
public static class TileCoverage
{
    /// <summary>
    /// Maximum tile count for one coverage calculation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A typical viewport with camera zoom inside the source range
    /// needs far fewer tiles.
    /// Underzoom scales down the lowest available level and covers more tiles.
    /// Very large logical viewports can also require many tiles.
    /// </para>
    /// <para>
    /// Leave ample room for ordinary views while preventing excessive allocations.
    /// Exceeding the cap throws rather than returning partial coverage.
    /// </para>
    /// </remarks>
    public const int MaxTileCount = 16384;

    /// <summary>
    /// Finds tiles covering an unrotated, north-up viewport.
    /// </summary>
    /// <param name="centerWorld">Viewport center in world coordinates.</param>
    /// <param name="cameraZoom">Continuous camera zoom.</param>
    /// <param name="metrics">Screen metrics. Only <see cref="ViewportMetrics.LogicalSize"/> is used.</param>
    /// <param name="spec">Zoom range offered by the source.</param>
    /// <returns>
    /// Deterministic order by ascending Y, then ascending <see cref="TilePlacement.UnwrappedX"/>.
    /// Read-only; callers cannot modify the backing array.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The signature excludes bearing and padding because only unrotated views
    /// are supported. Coverage with rotation requires a separate calculation.
    /// </para>
    /// <para>
    /// <see cref="ViewportMetrics.DeviceScale"/> does not affect coverage.
    /// A higher DPI must not cause the same map to render different source data.
    /// </para>
    /// <para>
    /// Half-open bounds exclude neighbors touching the viewport with zero overlap area.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The metrics are null.</exception>
    /// <exception cref="ArgumentException">
    /// Camera zoom or center is nonfinite,
    /// or the result exceeds <see cref="MaxTileCount"/>
    /// due to a combination of inputs rather than one argument.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An intermediate result cannot be represented as a double or long
    /// even though the inputs are finite.
    /// </exception>
    public static IReadOnlyList<TilePlacement> ComputeNorthUp(
        WorldXY centerWorld,
        double cameraZoom,
        ViewportMetrics metrics,
        TilePyramidSpec spec)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        RequireFinite(centerWorld.X, nameof(centerWorld), "X");
        RequireFinite(centerWorld.Y, nameof(centerWorld), "Y");
        RequireFinite(cameraZoom, nameof(cameraZoom), null);

        // An empty viewport needs no tiles. Handle it first or a zero
        // half-extent could still select one tile.
        if (metrics.LogicalSize.IsEmpty)
        {
            return Array.Empty<TilePlacement>();
        }

        var dataZ = spec.SelectDataZoom(cameraZoom);
        var tileCount = TileId.TileCount(dataZ);
        var tileSpanMeters = 2.0 * WebMercator.WorldExtentMeters / tileCount;

        // The transform scales by the difference between camera and data zoom.
        // Account for this in coverage for both overzoom (above MaxZoom)
        // and underzoom (below MinZoom).
        var scale = Math.Pow(2.0, cameraZoom - dataZ);

        if (!double.IsFinite(scale) || scale <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cameraZoom), cameraZoom,
                "The zoom scale relative to the data zoom is not representable.");
        }

        // Work in tile units. Normalizing via world meters introduces
        // rounding at exact tile boundaries and may include neighbors
        // that only touch the viewport.
        var centerTileX = centerWorld.X / tileSpanMeters + tileCount / 2.0;
        var centerTileY = tileCount / 2.0 - centerWorld.Y / tileSpanMeters;

        // Division order matters: if BaseTileSizeLogicalPx * scale overflows,
        // the quotient becomes zero and coverage disappears.
        var halfWidthTiles = metrics.LogicalSize.Width / BaseTileSizeLogicalPx / 2.0 / scale;
        var halfHeightTiles = metrics.LogicalSize.Height / BaseTileSizeLogicalPx / 2.0 / scale;

        RequirePositiveFinite(halfWidthTiles, nameof(metrics), metrics);
        RequirePositiveFinite(halfHeightTiles, nameof(metrics), metrics);
        RequireRepresentable(centerTileX, nameof(centerWorld), centerWorld);
        RequireRepresentable(centerTileY, nameof(centerWorld), centerWorld);

        // Half-open bounds: floor the lower edge and use ceil minus one for the upper.
        // Exclude adjacent tiles when the viewport ends exactly on a tile edge.
        var minX = ToTileIndex(
            Math.Floor(LowerEdge(centerTileX, halfWidthTiles)), nameof(centerWorld), centerWorld);
        var maxX = ToTileIndex(
            Math.Ceiling(UpperEdge(centerTileX, halfWidthTiles)) - 1, nameof(centerWorld), centerWorld);
        var minY = ToTileIndex(
            Math.Floor(LowerEdge(centerTileY, halfHeightTiles)), nameof(centerWorld), centerWorld);
        var maxY = ToTileIndex(
            Math.Ceiling(UpperEdge(centerTileY, halfHeightTiles)) - 1, nameof(centerWorld), centerWorld);

        // Y never wraps. Clip to the world.
        minY = Math.Max(minY, 0);
        maxY = Math.Min(maxY, tileCount - 1);

        // Clip X here if the source does not wrap.
        // Filtering inside the loop would disagree with the precomputed count.
        if (!spec.WrapX)
        {
            minX = Math.Max(minX, 0);
            maxX = Math.Min(maxX, tileCount - 1);
        }

        if (minX > maxX || minY > maxY)
        {
            return Array.Empty<TilePlacement>();
        }

        var countX = SpanLength(minX, maxX);
        var countY = SpanLength(minY, maxY);

        // Check the limit before multiplying: countX * countY can overflow even a long.
        if (countX > MaxTileCount || countY > MaxTileCount || countX > MaxTileCount / countY)
        {
            throw new ArgumentException(
                $"The requested coverage needs more than {MaxTileCount} tiles " +
                $"({countX}x{countY}). This results from the combination of camera zoom, " +
                "center and viewport size rather than from any single argument.");
        }

        if (spec.WrapX)
        {
            RequireWrapWithinInt32(minX, tileCount, nameof(centerWorld));
            RequireWrapWithinInt32(maxX, tileCount, nameof(centerWorld));
        }

        var result = new TilePlacement[countX * countY];
        var index = 0;

        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                result[index++] = spec.WrapX
                    ? TileGrid.Canonicalize(dataZ, x, (int)y)
                    : new TilePlacement(new TileId(dataZ, (int)x, (int)y), 0);
            }
        }

        return Array.AsReadOnly(result);
    }

    /// <summary>
    /// Reference tile size for camera zoom in logical pixels.
    /// </summary>
    /// <remarks>
    /// Defines the zoom scale independently of source tile pixel dimensions.
    /// </remarks>
    private const double BaseTileSizeLogicalPx = 512.0;

    private static long SpanLength(long min, long max)
    {
        // The caller guarantees max >= min. Check that the difference fits in long.
        var span = (decimal)max - min + 1m;

        return span > MaxTileCount ? MaxTileCount + 1L : (long)span;
    }

    /// <summary>
    /// Lower bound. Expand outward by one ULP if rounding collapses it to the center.
    /// </summary>
    /// <remarks>
    /// Any positive half-width spans both sides of the center.
    /// If center - half equals center, double precision lost the difference;
    /// the width is not zero. At a tile boundary, using that rounded value
    /// would omit an overlapping neighbor.
    /// </remarks>
    private static double LowerEdge(double center, double half)
    {
        var lower = center - half;

        return lower == center && half > 0.0 ? Math.BitDecrement(center) : lower;
    }

    /// <summary>
    /// Upper bound. Expand outward symmetrically with <see cref="LowerEdge"/>.
    /// </summary>
    private static double UpperEdge(double center, double half)
    {
        var upper = center + half;

        return upper == center && half > 0.0 ? Math.BitIncrement(center) : upper;
    }

    /// <summary>2^63, one beyond the largest signed 64-bit integer.</summary>
    private const double TwoPow63 = 9223372036854775808.0;

    private static long ToTileIndex(double value, string paramName, object actualValue)
    {
        // Casting to long silently maps NaN to zero and saturates out-of-range values.
        // Validate before casting.
        //
        // Do not compare the upper bound against long.MaxValue. Conversion to
        // double rounds it up to 2^63, so a strict greater-than check would
        // accept 2^63 itself. Reject that boundary explicitly.
        if (!double.IsFinite(value) || value >= TwoPow63 || value < -TwoPow63)
        {
            throw new ArgumentOutOfRangeException(
                paramName, actualValue,
                "The computed tile index is not representable as a 64-bit integer.");
        }

        return (long)value;
    }

    /// <summary>
    /// Check that the wrap count fits in an int before enumeration.
    /// </summary>
    private static void RequireWrapWithinInt32(long unwrappedX, int tileCount, string paramName)
    {
        var wrap = Math.Floor((decimal)unwrappedX / tileCount);

        if (wrap < int.MinValue || wrap > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                paramName, unwrappedX,
                "The world copy index is outside the range of Int32.");
        }
    }

    private static void RequireFinite(double value, string paramName, string? component)
    {
        if (!double.IsFinite(value))
        {
            var label = component ?? "Value";
            throw new ArgumentException($"{label} must be finite, but was {value}.", paramName);
        }
    }

    private static void RequireRepresentable(double value, string paramName, object actualValue)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(
                paramName, actualValue,
                "A derived value overflows the range of double.");
        }
    }

    /// <summary>
    /// Requires a finite positive derived value.
    /// </summary>
    /// <remarks>
    /// Zero indicates underflow. A nonempty screen cannot cover zero width;
    /// continuing would silently lose coverage.
    /// </remarks>
    private static void RequirePositiveFinite(double value, string paramName, object actualValue)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                paramName, actualValue,
                "A derived extent is not representable as a positive finite value.");
        }
    }
}
