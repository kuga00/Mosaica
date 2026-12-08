namespace Mosaica.Core;

/// <summary>
/// A displayed tile identified by <see cref="TileId"/> and world wrap count.
/// </summary>
/// <remarks>
/// <para>
/// Longitudinal repetition can show the same tile repeatedly across the antimeridian.
/// <see cref="Wrap"/> identifies the copy: -1 one world west, +1 one world east.
/// </para>
/// <para>
/// Equality includes <see cref="Wrap"/> to distinguish placements.
/// Canonical <see cref="TileId"/> equality ignores world copies.
/// Use <see cref="Tile"/> for fetch and cache keys so even three
/// visible copies require only one download.
/// </para>
/// <para>
/// Keying by placement would fetch the same data once per copy.
/// That distinction is why this type's name omits Id.
/// </para>
/// </remarks>
/// <param name="Tile">Canonical tile identifier.</param>
/// <param name="Wrap">World wrap count. Zero denotes the original world.</param>
internal readonly record struct TilePlacement(TileId Tile, int Wrap)
{
    /// <summary>
    /// Unwrapped X coordinate (X + Wrap * 2^Z).
    /// </summary>
    /// <remarks>
    /// Compute in long because large wraps can overflow an int.
    /// Checked arithmetic throws if even a long overflows.
    /// </remarks>
    /// <exception cref="OverflowException">
    /// Unwrapped X exceeds the range of a long.
    /// </exception>
    public long UnwrappedX
    {
        get
        {
            checked
            {
                return Tile.X + (long)Wrap * TileId.TileCount(Tile.Z);
            }
        }
    }

    /// <summary>
    /// Parent placement retaining <see cref="Wrap"/>, or null at zoom zero.
    /// </summary>
    /// <remarks>
    /// The parent belongs to the same world copy regardless of zoom.
    /// </remarks>
    public TilePlacement? Parent =>
        Tile.Parent is { } parent ? new TilePlacement(parent, Wrap) : null;

    /// <inheritdoc />
    public override string ToString() => Wrap == 0 ? Tile.ToString() : $"{Tile}@{Wrap:+#;-#;0}";
}
