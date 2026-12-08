namespace Mosaica.Core;

/// <summary>
/// Tile placement and extent needed to interpret local coordinates.
/// </summary>
/// <remarks>
/// <para>
/// Extent is an input, not an output. The same <see cref="TileLocalPoint"/>
/// denotes different positions for different values of <see cref="Extent"/>.
/// Carry the extent with every geometry conversion.
/// </para>
/// <para>
/// <see cref="TilePlacement"/> supplies the world copy for conversion to <see cref="WorldXY"/>.
/// A canonical <see cref="TileId"/> alone cannot distinguish copies east
/// or west of the original, leaving the conversion ambiguous.
/// Share geometry and cache entries by canonical <see cref="TileId"/>.
/// Use this lightweight placement context only for conversion.
/// </para>
/// <para>
/// A reference type prevents a default struct from violating
/// the positive extent invariant.
/// Allocate once per layer, not per point.
/// </para>
/// </remarks>
internal sealed record TileGeometryContext
{
    /// <summary>Canonical tile and world wrap count.</summary>
    public TilePlacement Placement { get; }

    /// <summary>
    /// Number of grid units along a tile edge.
    /// </summary>
    /// <remarks>
    /// MVT extent is optional per layer. The default is 4096, not a fixed value.
    /// The decoder resolves the default before passing it here.
    /// No additional cap beyond the uint32 wire format.
    /// </remarks>
    public uint Extent { get; }

    /// <summary>
    /// Creates a geometry context.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Extent is zero. A tile needs at least one subdivision.
    /// </exception>
    public TileGeometryContext(TilePlacement placement, uint extent)
    {
        if (extent == 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(extent), extent, "Extent must be greater than zero.");
        }

        Placement = placement;
        Extent = extent;
    }

    /// <summary>Canonical tile identifier.</summary>
    public TileId Tile => Placement.Tile;
}
