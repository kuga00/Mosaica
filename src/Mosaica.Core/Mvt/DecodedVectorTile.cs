namespace Mosaica.Core.Mvt;

/// <summary>
/// A decoded vector tile.
/// </summary>
/// <remarks>
/// This object graph uses Mosaica types rather than wire types,
/// so changing protobuf implementations does not affect consumers.
/// </remarks>
internal sealed class DecodedVectorTile
{
    internal DecodedVectorTile(IReadOnlyList<DecodedLayer> layers)
    {
        Layers = layers;
    }

    /// <summary>Layers in this tile. Empty for an empty tile.</summary>
    public IReadOnlyList<DecodedLayer> Layers { get; }
}

/// <summary>
/// A layer within a tile.
/// </summary>
internal sealed class DecodedLayer
{
    internal DecodedLayer(
        string name,
        uint version,
        uint extent,
        IReadOnlyList<DecodedFeature> features)
    {
        Name = name;
        Version = version;
        Extent = extent;
        Features = features;
    }

    /// <summary>Layer name matched by the style's <c>source-layer</c>.</summary>
    public string Name { get; }

    /// <summary>Major version of the MVT specification used by the layer.</summary>
    public uint Version { get; }

    /// <summary>
    /// Number of grid units along a tile edge.
    /// </summary>
    /// <remarks>
    /// Defined per layer; 4096 is the default, not a constant.
    /// Always use this value to interpret geometry.
    /// </remarks>
    public uint Extent { get; }

    /// <summary>Features in the layer.</summary>
    public IReadOnlyList<DecodedFeature> Features { get; }
}

/// <summary>
/// A feature within a layer.
/// </summary>
internal sealed class DecodedFeature
{
    internal DecodedFeature(
        ulong? id,
        MvtGeometry geometry,
        IReadOnlyDictionary<string, MvtValue> properties)
    {
        Id = id;
        Geometry = geometry;
        Properties = properties;
    }

    /// <summary>
    /// Feature ID, or <c>null</c> if omitted.
    /// </summary>
    /// <remarks>
    /// MVT distinguishes a missing ID from an explicit zero.
    /// The specification recommends but does not require unique IDs,
    /// and only within a layer. The decoder neither checks nor guarantees uniqueness.
    /// An ID alone cannot identify a label across tiles.
    /// </remarks>
    public ulong? Id { get; }

    /// <summary>Whether <see cref="Id"/> was supplied.</summary>
    public bool HasId => Id.HasValue;

    /// <summary>Feature geometry.</summary>
    public MvtGeometry Geometry { get; }

    /// <summary>Geometry type.</summary>
    public MvtGeometryKind Kind => Geometry.Kind;

    /// <summary>Attributes with keys resolved against the layer's key table.</summary>
    public IReadOnlyDictionary<string, MvtValue> Properties { get; }
}
