namespace Mosaica.Core.Sources;

/// <summary>
/// Geographic rectangle covered by a source.
/// </summary>
/// <remarks>
/// <para>
/// Coordinates use degrees (EPSG:4326) to accept TileJSON bounds
/// directly in [west, south, east, north] order.
/// Storing Web Mercator meters would introduce projection rounding at edges.
/// </para>
/// <para>
/// Use a null nullable GeoBounds for unrestricted coverage.
/// A sentinel such as (-180, -85, 180, 85) would conflate unrestricted
/// coverage with a specific polar cutoff.
/// </para>
/// <para>
/// Zero width or height intersects no tiles, not the whole world
///  (see <see cref="Intersects"/>).
/// </para>
/// </remarks>
internal readonly struct GeoBounds : IEquatable<GeoBounds>
{
    /// <summary>Western longitude in degrees. A value above <see cref="East"/> crosses the antimeridian.</summary>
    public double West { get; }

    /// <summary>Southern latitude in degrees.</summary>
    public double South { get; }

    /// <summary>Eastern longitude in degrees.</summary>
    public double East { get; }

    /// <summary>Northern latitude in degrees.</summary>
    public double North { get; }

    /// <summary>
    /// Creates geographic bounds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Do not clamp latitude to <see cref="WebMercator.MaxLatitudeDegrees"/>.
    /// Keep source values from -90 to 90 without rejection or alteration.
    /// Tile latitudes never exceed the Mercator limits, so bounds from
    /// −90 to 90 include every tile latitude (see <see cref="Intersects"/>).
    /// </para>
    /// <para>
    /// A west longitude greater than the east longitude is valid.
    /// TileJSON uses this ordering for antimeridian crossings.
    /// South cannot exceed north because
    /// latitude does not wrap.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">A value is not finite.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Longitude is outside [-180, 180], latitude is outside [-90, 90],
    /// or <paramref name="south"/> exceeds <paramref name="north"/>.
    /// </exception>
    public GeoBounds(double west, double south, double east, double north)
    {
        ThrowIfNotFinite(west, nameof(west));
        ThrowIfNotFinite(south, nameof(south));
        ThrowIfNotFinite(east, nameof(east));
        ThrowIfNotFinite(north, nameof(north));

        if (west < -180.0 || west > 180.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(west), west, "West must be in [-180, 180] degrees.");
        }

        if (east < -180.0 || east > 180.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(east), east, "East must be in [-180, 180] degrees.");
        }

        if (south < -90.0 || south > 90.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(south), south, "South must be in [-90, 90] degrees.");
        }

        if (north < -90.0 || north > 90.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(north), north, "North must be in [-90, 90] degrees.");
        }

        // Unlike longitude, reversed latitude has no valid wraparound interpretation.
        if (south > north)
        {
            throw new ArgumentOutOfRangeException(
                nameof(south), south,
                $"South must not exceed North ({north}); latitude does not wrap.");
        }

        West = west;
        South = south;
        East = east;
        North = north;
    }

    /// <summary>
    /// Whether the bounds cross the antimeridian (west greater than east).
    /// </summary>
    public bool CrossesAntimeridian => West > East;

    /// <summary>
    /// Whether the tile overlaps these bounds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Tile intervals are half-open. If the eastern edge only touches
    /// the western bound, the intersection has zero area and returns false:
    /// no feature contributes to the rendering.
    /// </para>
    /// <para>
    /// Do not add an epsilon. Half-open intervals determine boundary behavior
    /// without a tolerance that would make results depend on rounding.
    /// </para>
    /// <para>
    /// Ignore world copies. Longitude wrapping draws the same canonical tile
    /// at different positions, so check the canonical tile only.
    /// </para>
    /// </remarks>
    public bool Intersects(TileId tile)
    {
        // Zero width or height means no overlap, not global coverage.
        if (West == East || South == North)
        {
            return false;
        }

        var tileSouth = TileEdges.LatitudeSouth(tile.Z, tile.Y);
        var tileNorth = TileEdges.LatitudeNorth(tile.Z, tile.Y);

        if (!(tileNorth > South && tileSouth < North))
        {
            return false;
        }

        var tileWest = TileEdges.LongitudeWest(tile.Z, tile.X);
        var tileEast = TileEdges.LongitudeEast(tile.Z, tile.X);

        if (CrossesAntimeridian)
        {
            // Split crossings into [West, 180) and [-180, East).
            return (tileEast > West && tileWest < 180.0)
                || (tileEast > -180.0 && tileWest < East);
        }

        return tileEast > West && tileWest < East;
    }

    private static void ThrowIfNotFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException(
                $"Bounds must be finite, but {paramName} was {value}.", paramName);
        }
    }

    /// <inheritdoc />
    public bool Equals(GeoBounds other) =>
        West.Equals(other.West)
        && South.Equals(other.South)
        && East.Equals(other.East)
        && North.Equals(other.North);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is GeoBounds other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(West, South, East, North);

    /// <inheritdoc />
    public override string ToString() => $"[{West}, {South}, {East}, {North}]";

    public static bool operator ==(GeoBounds left, GeoBounds right) => left.Equals(right);

    public static bool operator !=(GeoBounds left, GeoBounds right) => !left.Equals(right);
}
