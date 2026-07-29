namespace Mosaica.Core.Mvt;

/// <summary>Location details for exceptions.</summary>
internal readonly struct MvtErrorContext
{
    public MvtErrorContext(int layerIndex, string? layerName, int featureIndex)
    {
        LayerIndex = layerIndex;
        LayerName = layerName;
        FeatureIndex = featureIndex;
    }

    public int LayerIndex { get; }

    public string? LayerName { get; }

    public int FeatureIndex { get; }

    public MvtDecodeException Geometry(string message, int? wordIndex) =>
        new(MvtDecodeStage.Geometry, message, LayerIndex, LayerName, FeatureIndex, wordIndex);

    public MvtDecodeException Limit(string message) =>
        new(MvtDecodeStage.Limit, message, LayerIndex, LayerName, FeatureIndex);
}

/// <summary>
/// Receives commands decoded by <see cref="MvtGeometryWalker"/>.
/// </summary>
/// <remarks>
/// The walker traverses the stream. A validation sink counts points,
/// while a materializing sink builds the model. Both share one traversal
/// so construction cannot misinterpret a previously validated stream.
/// </remarks>
internal interface IMvtGeometrySink
{
    /// <summary>Begins a point collection, polyline or ring.</summary>
    void BeginPart(MvtGeometryKind kind, in MvtErrorContext context, int wordIndex);

    /// <summary>Adds one point.</summary>
    void AddPoint(long x, long y, in MvtErrorContext context, int wordIndex);

    /// <summary>Closes a polygon ring.</summary>
    void CloseRing(in MvtErrorContext context, int wordIndex);

    /// <summary>Checks overall consistency at the end of the command stream.</summary>
    void Complete(in MvtErrorContext context);
}
