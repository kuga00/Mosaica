namespace Mosaica.Core;

/// <summary>A geographic position in degrees, with longitude first. Longitude is not normalized.</summary>
/// <param name="Longitude">Degrees east of the prime meridian.</param>
/// <param name="Latitude">Degrees north of the equator.</param>
public readonly record struct LngLat(double Longitude, double Latitude);
