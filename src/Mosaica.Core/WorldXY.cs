namespace Mosaica.Core;

/// <summary>
/// Planar Web Mercator coordinates in meters (EPSG:3857).
/// </summary>
/// <remarks>
/// <para>
/// The origin is at zero longitude and latitude. X increases eastward and Y northward.
/// </para>
/// <para>
/// X can exceed the standard range of ±<see cref="WebMercator.WorldExtentMeters"/>.
/// Projection leaves longitude unwrapped: 540 degrees gives X ≈ 3πR.
/// Tile coverage handles normalization.
/// </para>
/// <para>
/// The constructor does not restrict Y.
/// The projection functions enforce the following bounds:
/// <see cref="WebMercator.Project"/> clamps latitude, keeping Y within
/// ±<see cref="WebMercator.WorldExtentMeters"/>.
/// <see cref="WebMercator.Unproject"/> clamps Y to that range before inversion.
/// </para>
/// </remarks>
/// <param name="X">Easting in meters.</param>
/// <param name="Y">Northing in meters.</param>
internal readonly record struct WorldXY(double X, double Y);
