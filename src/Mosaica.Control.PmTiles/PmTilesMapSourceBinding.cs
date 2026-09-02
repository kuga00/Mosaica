using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Control.PmTiles;

/// <summary>Binds one opened PMTiles source to its style and attribution metadata.</summary>
public static class PmTilesMapSourceBinding
{
    /// <summary>Creates a binding whose archive identity cannot be replaced by the caller.</summary>
    public static MapSourceBinding Create(
        PmTilesTileSource source,
        CompiledStyle style,
        string styleSourceId,
        IReadOnlyList<AttributionDeclarationInput> callerInputs)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(callerInputs);
        var metadata = source.Metadata;
        return MapSourceBinding.CreateContainerBridge(
            source,
            style,
            styleSourceId,
            metadata.ContentIdentity,
            metadata.Attribution,
            metadata.AttributionProfileId,
            metadata.IsAttributionNotRequired,
            callerInputs);
    }
}
