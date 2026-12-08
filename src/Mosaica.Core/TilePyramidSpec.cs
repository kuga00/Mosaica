namespace Mosaica.Core;

/// <summary>
/// Zoom range offered by a tile source.
/// </summary>
/// <remarks>
/// <para>
/// The tile count quadruples at each level of a pyramid,
/// but providers may supply only a subset of those levels.
/// </para>
/// <para>
/// Above the maximum native zoom, fetch the highest available level
/// and enlarge it with the rendering transform. Overzoom is normal:
/// providers may include finer detail in these highest-level tiles.
/// Below the minimum, use the lowest available level.
/// </para>
/// <para>
/// <see cref="SelectDataZoom"/> selects data, not display scale.
/// Rendering continues to use continuous camera zoom,
/// allowing smooth magnification beyond the native limit.
/// </para>
/// <para>
/// Style camera expressions determine feature visibility.
/// This type controls only the range of tiles to fetch.
/// </para>
/// </remarks>
internal readonly struct TilePyramidSpec : IEquatable<TilePyramidSpec>
{
    /// <summary>Lowest available zoom.</summary>
    public int MinZoom { get; }

    /// <summary>Highest native zoom. Higher camera zooms use overzoom.</summary>
    public int MaxZoom { get; }

    /// <summary>Whether to repeat world copies horizontally.</summary>
    public bool WrapX { get; }

    /// <summary>
    /// Creates a zoom range.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The range violates 0 &lt;= MinZoom &lt;= MaxZoom &lt;= <see cref="TileId.MaxZoomLevel"/>.
    /// </exception>
    public TilePyramidSpec(int minZoom, int maxZoom, bool wrapX)
    {
        if (minZoom < 0 || minZoom > TileId.MaxZoomLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minZoom), minZoom, $"MinZoom must be in [0, {TileId.MaxZoomLevel}].");
        }

        if (maxZoom < 0 || maxZoom > TileId.MaxZoomLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxZoom), maxZoom, $"MaxZoom must be in [0, {TileId.MaxZoomLevel}].");
        }

        if (minZoom > maxZoom)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minZoom), minZoom, $"MinZoom must not exceed MaxZoom ({maxZoom}).");
        }

        MinZoom = minZoom;
        MaxZoom = maxZoom;
        WrapX = wrapX;
    }

    /// <summary>
    /// Selects the tile level for a continuous camera zoom.
    /// </summary>
    /// <param name="cameraZoom">Finite continuous camera zoom.</param>
    /// <returns>A zoom level from <see cref="MinZoom"/> through <see cref="MaxZoom"/>.</returns>
    /// <remarks>
    /// <para>
    /// Floor before clamping. Unlike rounding to nearest, flooring
    /// enlarges the coarser tiles. Vector outlines stay sharp,
    /// so this avoids requesting extra tiles unnecessarily.
    /// </para>
    /// <para>
    /// Use no epsilon at integer boundaries. Zoom 14.0 selects 14,
    /// while values just below it select 13. A fuzzy boundary
    /// would make selection sensitive to rounding error.
    /// </para>
    /// <para>
    /// Device scale must not affect selection. Otherwise high-DPI screens
    /// could display different data for the same view.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Camera zoom is NaN or infinite.
    /// </exception>
    public int SelectDataZoom(double cameraZoom)
    {
        if (!double.IsFinite(cameraZoom))
        {
            throw new ArgumentException(
                $"Camera zoom must be finite, but was {cameraZoom}.", nameof(cameraZoom));
        }

        var floored = Math.Floor(cameraZoom);

        // Clamp in double precision before casting to int.
        // Reversing the order would overflow for floor(double.MaxValue).
        var clamped = Math.Clamp(floored, MinZoom, MaxZoom);

        return (int)clamped;
    }

    /// <inheritdoc />
    public bool Equals(TilePyramidSpec other) =>
        MinZoom == other.MinZoom && MaxZoom == other.MaxZoom && WrapX == other.WrapX;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TilePyramidSpec other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(MinZoom, MaxZoom, WrapX);

    /// <inheritdoc />
    public override string ToString() => $"z{MinZoom}..{MaxZoom}{(WrapX ? " wrapX" : string.Empty)}";

    public static bool operator ==(TilePyramidSpec left, TilePyramidSpec right) => left.Equals(right);

    public static bool operator !=(TilePyramidSpec left, TilePyramidSpec right) => !left.Equals(right);
}
