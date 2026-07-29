namespace Mosaica.Core;

/// <summary>
/// Geographic coordinates in degrees.
/// </summary>
/// <remarks>
/// <para>
/// As the name <c>LngLat</c> says, the order is <b>(longitude, latitude)</b>.
/// The name <c>LatLon</c> is not used because it reads as (latitude, longitude).
/// Use named arguments at call sites to avoid swapping positional arguments.
/// </para>
/// <para>
/// The longitude is not normalized to <c>[-180, 180)</c>; finite values beyond 180 degrees are kept.
/// Wrapping the longitude (across the antimeridian) and world copies are handled by
/// the tile coverage layer, not the projection layer.
/// </para>
/// </remarks>
/// <param name="Longitude">Longitude in degrees. Must be finite.</param>
/// <param name="Latitude">Latitude in degrees. Must be finite.</param>
public readonly record struct LngLat(double Longitude, double Latitude);
