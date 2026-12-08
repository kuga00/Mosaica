namespace Mosaica.Core;

/// <summary>
/// Web Mercator projection (EPSG:3857).
/// </summary>
/// <remarks>
/// <para>
/// Converts between <see cref="LngLat"/> in degrees and <see cref="WorldXY"/> in meters.
/// Independent of tiles: neither tile identifiers nor extents are required.
/// </para>
/// <para>
/// Longitude is never wrapped. Projecting 540 degrees and
/// unprojecting the result returns 540 degrees. Longitude wrapping,
/// canonical tile identifiers and world copies belong to tile coverage.
/// </para>
/// <para>
/// Clamp latitude to ±<see cref="MaxLatitudeDegrees"/>. Mercator diverges
/// at the poles, so Web Mercator cuts off latitude to form a square world.
/// </para>
/// </remarks>
internal static class WebMercator
{
    /// <summary>
    /// The logical pixel width of one tile at its native zoom level.
    /// </summary>
    public const double BaseTileSizeLogicalPx = 512.0;

    /// <summary>
    /// Spherical Earth radius in meters used by EPSG:3857.
    /// </summary>
    public const double EarthRadiusMeters = 6378137.0;

    /// <summary>
    /// Latitude cutoff in degrees.
    /// </summary>
    /// <remarks>
    /// At the cutoff, Y reaches ±<see cref="WorldExtentMeters"/>, giving a square world.
    /// Equivalent to atan(sinh(π)) converted from radians to degrees.
    /// </remarks>
    public const double MaxLatitudeDegrees = 85.0511287798066;

    /// <summary>
    /// World half-width in meters: πR, corresponding to 180° longitude or the latitude cutoff.
    /// </summary>
    public const double WorldExtentMeters = Math.PI * EarthRadiusMeters;

    private const double DegreesToRadians = Math.PI / 180.0;
    private const double RadiansToDegrees = 180.0 / Math.PI;

    /// <summary>
    /// Meters per degree of longitude at the equator.
    /// </summary>
    /// <remarks>
    /// Multiplying R by longitude first can overflow unnecessarily.
    /// Precompute the coefficient and multiply longitude by MetersPerDegree.
    /// </remarks>
    private const double MetersPerDegree = EarthRadiusMeters * Math.PI / 180.0;

    /// <summary>
    /// Projects geographic coordinates into Web Mercator.
    /// </summary>
    /// <param name="lngLat">Source coordinates. Both components must be finite.</param>
    /// <returns>
    /// Latitude clamping keeps Y within ±<see cref="WorldExtentMeters"/>.
    /// X may lie outside that range because longitude is not wrapped.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// A geographic coordinate is NaN or infinite.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// X exceeds the range of a double even though longitude is finite.
    /// Never silently return nonfinite coordinates for finite inputs.
    /// </exception>
    public static WorldXY Project(LngLat lngLat)
    {
        RequireFinite(lngLat.Longitude, nameof(lngLat), "Longitude");
        RequireFinite(lngLat.Latitude, nameof(lngLat), "Latitude");

        // Map longitude directly to X even beyond 180 degrees.
        // Use the precomputed coefficient to avoid intermediate overflow.
        var x = lngLat.Longitude * MetersPerDegree;

        // Longitudes near double.MaxValue may still overflow.
        // An API requiring finite inputs must not return nonfinite results.
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(
                nameof(lngLat),
                lngLat.Longitude,
                "Longitude is finite but its projected X overflows the range of double.");
        }

        var latitude = Math.Clamp(lngLat.Latitude, -MaxLatitudeDegrees, MaxLatitudeDegrees);

        // y = R * atanh(sin φ), the scaled isometric latitude.
        // Clamped latitude keeps Y within ±WorldExtentMeters and prevents overflow.
        var y = EarthRadiusMeters * Math.Atanh(Math.Sin(latitude * DegreesToRadians));

        return new WorldXY(x, y);
    }

    /// <summary>
    /// Converts Web Mercator coordinates to geographic coordinates.
    /// </summary>
    /// <param name="world">Source coordinates. Both components must be finite.</param>
    /// <returns>
    /// Unwrapped longitude can exceed ±180 degrees.
    /// Latitude stays within ±<see cref="MaxLatitudeDegrees"/>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// A world coordinate is NaN or infinite.
    /// </exception>
    public static LngLat Unproject(WorldXY world)
    {
        RequireFinite(world.X, nameof(world), "X");
        RequireFinite(world.Y, nameof(world), "Y");

        // Invert Project directly without wrapping longitude.
        var longitude = world.X / EarthRadiusMeters * RadiansToDegrees;

        // Clamp Y to keep latitude within MaxLatitudeDegrees.
        var y = Math.Clamp(world.Y, -WorldExtentMeters, WorldExtentMeters);

        // φ = asin(tanh(y / R)), the inverse of y = R * atanh(sin φ).
        var latitude = Math.Clamp(Math.Asin(Math.Tanh(y / EarthRadiusMeters)) * RadiansToDegrees,
            -MaxLatitudeDegrees, MaxLatitudeDegrees);

        return new LngLat(longitude, latitude);
    }

    private static void RequireFinite(double value, string paramName, string component)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException(
                $"{component} must be finite, but was {value}.", paramName);
        }
    }
}
