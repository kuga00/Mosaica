namespace Mosaica.Core.Sources;

/// <summary>
/// Whether a tile falls within source coverage.
/// </summary>
/// <remarks>
/// <para>
/// Viewport coverage normally includes edge tiles outside the source.
/// Report such misses as values rather than exceptions.
/// </para>
/// </remarks>
internal enum TileAvailability
{
    /// <summary>Within coverage. A fetch may proceed.</summary>
    Available = 0,

    /// <summary>Zoom outside the <see cref="TilePyramidSpec"/> range.</summary>
    OutOfZoomRange = 1,

    /// <summary>Zoom in range but outside <see cref="GeoBounds"/>.</summary>
    OutOfBounds = 2,
}
