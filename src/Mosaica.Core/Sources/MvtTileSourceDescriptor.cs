namespace Mosaica.Core.Sources;

/// <summary>
/// Immutable vector tile source descriptor.
/// </summary>
/// <remarks>
/// <para>
/// Identifies the source, tile ordering and available coverage,
/// independent of transport such as HTTP or files.
/// </para>
/// </remarks>
public sealed class MvtTileSourceDescriptor
{
    /// <summary>
    /// Creates a source descriptor.
    /// </summary>
    /// <param name="id">
    /// Stable identifier for cache keys and diagnostics.
    /// Must be nonempty with no surrounding whitespace.
    /// </param>
    /// <param name="template">The tile URL template.</param>
    /// <param name="scheme">The Y axis order.</param>
    /// <param name="pyramid">
    /// Available zoom range. The pyramid also defines horizontal wrapping
    /// via <see cref="TilePyramidSpec.WrapX"/>; do not duplicate that setting.
    /// </param>
    /// <param name="bounds">
    /// Geographic coverage, or null for worldwide coverage.
    /// </param>
    /// <remarks>
    /// Reject untrimmed identifiers rather than silently trimming them.
    /// Otherwise the stored identifier could differ from the caller's copy
    /// and produce mismatched cache keys.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="id"/> or <paramref name="template"/> is <c>null</c>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The identifier is empty, whitespace only or surrounded by whitespace.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The scheme is not a defined value.
    /// </exception>
    public MvtTileSourceDescriptor(
        string id,
        TileUriTemplate template,
        TileScheme scheme,
        TilePyramidSpec pyramid,
        GeoBounds? bounds = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(template);

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("The source id must not be empty.", nameof(id));
        }

        if (id != id.Trim())
        {
            throw new ArgumentException(
                "The source id must not have leading or trailing whitespace.", nameof(id));
        }

        if (!Enum.IsDefined(scheme))
        {
            throw new ArgumentOutOfRangeException(
                nameof(scheme), scheme, "The scheme is not a defined value.");
        }

        Id = id;
        Template = template;
        Scheme = scheme;
        Pyramid = pyramid;
        Bounds = bounds;
    }

    /// <summary>Stable identifier.</summary>
    public string Id { get; }

    /// <summary>The tile URL template.</summary>
    public TileUriTemplate Template { get; }

    /// <summary>The Y axis order.</summary>
    public TileScheme Scheme { get; }

    /// <summary>Available zoom range and world wrapping policy.</summary>
    public TilePyramidSpec Pyramid { get; }

    /// <summary>Geographic coverage, or null if unrestricted.</summary>
    public GeoBounds? Bounds { get; }

    /// <summary>
    /// Checks whether the source covers this tile.
    /// </summary>
    /// <remarks>
    /// <para>
    /// All implementations of <see cref="IMvtTileSource"/> should call
    /// this single coverage check so different sources do not interpret
    /// the same bounds differently.
    /// </para>
    /// <para>
    /// Do not use <see cref="TilePyramidSpec.SelectDataZoom"/> here.
    /// It chooses a tile level from continuous camera zoom and clamps
    /// out-of-range values. Clamping here would silently substitute another
    /// tile's data for the requested tile and corrupt the map.
    /// Fetch only the requested tile and report coverage misses explicitly.
    /// </para>
    /// <para>
    /// Check zoom first. A tile outside both zoom and geographic bounds
    /// returns <see cref="TileAvailability.OutOfZoomRange"/>.
    /// </para>
    /// <para>
    /// <see cref="TilePyramidSpec.WrapX"/> does not affect availability.
    /// World copies draw the same canonical tile in different positions.
    /// </para>
    /// </remarks>
    public TileAvailability GetAvailability(TileId tile)
    {
        if (tile.Z < Pyramid.MinZoom || tile.Z > Pyramid.MaxZoom)
        {
            return TileAvailability.OutOfZoomRange;
        }

        if (Bounds is { } bounds && !bounds.Intersects(tile))
        {
            return TileAvailability.OutOfBounds;
        }

        return TileAvailability.Available;
    }

    /// <summary>
    /// Builds the URI of a tile, applying <see cref="Scheme"/>.
    /// </summary>
    public Uri BuildUri(TileId tile) => Template.Expand(tile, Scheme);

    /// <inheritdoc />
    public override string ToString() => $"{Id} ({Pyramid})";
}
