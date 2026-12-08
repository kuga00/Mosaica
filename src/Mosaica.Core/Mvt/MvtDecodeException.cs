namespace Mosaica.Core.Mvt;

/// <summary>Stage at which decoding failed.</summary>
internal enum MvtDecodeStage
{
    /// <summary>Protobuf parsing: corrupt bytes or missing required fields.</summary>
    Wire,

    /// <summary>Layer validation: version, name or extent.</summary>
    Layer,

    /// <summary>Feature validation, including geometry type.</summary>
    Feature,

    /// <summary>Attribute validation: tag pairs, indices or duplicate keys.</summary>
    Tags,

    /// <summary>Geometry validation: commands, rings or coordinates.</summary>
    Geometry,

    /// <summary>Resource limit exceeded.</summary>
    Limit,
}

/// <summary>
/// Indicates that a vector tile could not be decoded.
/// </summary>
/// <remarks>
/// <para>
/// The strict decoder fails explicitly instead of silently skipping invalid
/// input or returning a partial result that leaves gaps in the map.
/// Consistently reversed winding is accepted relative to each feature's first ring.
/// Invalid point counts, closure and area are still rejected.
/// </para>
/// <para>
/// Stage and position identify where the error occurred.
/// </para>
/// </remarks>
internal sealed class MvtDecodeException : Exception
{
    /// <summary>Stage that failed.</summary>
    public MvtDecodeStage Stage { get; }

    /// <summary>Layer index, or <c>null</c> if unknown.</summary>
    public int? LayerIndex { get; }

    /// <summary>Layer name, or <c>null</c> if not yet read.</summary>
    public string? LayerName { get; }

    /// <summary>Feature index within the layer, or <c>null</c> if unknown.</summary>
    public int? FeatureIndex { get; }

    /// <summary>Geometry command stream position, or <c>null</c> if unknown.</summary>
    public int? GeometryWordIndex { get; }

    /// <summary>Creates a decoding exception.</summary>
    public MvtDecodeException(
        MvtDecodeStage stage,
        string message,
        int? layerIndex = null,
        string? layerName = null,
        int? featureIndex = null,
        int? geometryWordIndex = null,
        Exception? innerException = null)
        : base(BuildMessage(stage, message, layerIndex, layerName, featureIndex, geometryWordIndex),
               innerException)
    {
        Stage = stage;
        LayerIndex = layerIndex;
        LayerName = layerName;
        FeatureIndex = featureIndex;
        GeometryWordIndex = geometryWordIndex;
    }

    private static string BuildMessage(
        MvtDecodeStage stage,
        string message,
        int? layerIndex,
        string? layerName,
        int? featureIndex,
        int? geometryWordIndex)
    {
        var location = new List<string>(3);

        if (layerIndex is { } li)
        {
            location.Add(layerName is null ? $"layer {li}" : $"layer {li} ('{layerName}')");
        }
        else if (layerName is not null)
        {
            location.Add($"layer '{layerName}'");
        }

        if (featureIndex is { } fi)
        {
            location.Add($"feature {fi}");
        }

        if (geometryWordIndex is { } gi)
        {
            location.Add($"geometry word {gi}");
        }

        return location.Count == 0
            ? $"[{stage}] {message}"
            : $"[{stage}] {message} (at {string.Join(", ", location)})";
    }
}
