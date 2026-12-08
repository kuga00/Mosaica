namespace Mosaica.Core.Sources;

/// <summary>
/// Y-axis ordering in tile URLs.
/// </summary>
/// <remarks>
/// <para>
/// Affects URL construction only.
/// <see cref="TileId"/> always uses canonical XYZ coordinates.
/// Only <see cref="TileUriTemplate.Expand"/> converts to TMS.
/// Fetch results, cache keys and diagnostics keep the original XYZ.
/// </para>
/// </remarks>
internal enum TileScheme
{
    /// <summary>Y increases southward, as on most web maps.</summary>
    Xyz = 0,

    /// <summary>Y increases northward. Convert from XYZ with y = 2^z - 1 - Y.</summary>
    Tms = 1,
}
