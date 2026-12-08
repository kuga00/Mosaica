using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Control.PmTiles;

/// <summary>Binds one opened PMTiles source to its style and attribution metadata.</summary>
internal static class PmTilesMapSourceBinding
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

    /// <summary>
    /// Creates an archive-owned binding after proving that structured caller
    /// attribution replaces the selected style source's exact raw value.
    /// </summary>
    public static MapSourceBinding CreateWithVerifiedStyleAttributionReplacement(
        PmTilesTileSource source,
        CompiledStyle style,
        string styleSourceId,
        IReadOnlyList<AttributionDeclarationInput> callerInputs,
        string expectedStyleAttribution)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(styleSourceId);
        ArgumentNullException.ThrowIfNull(callerInputs);
        ArgumentNullException.ThrowIfNull(expectedStyleAttribution);
        if (string.IsNullOrWhiteSpace(expectedStyleAttribution))
            throw new ArgumentException("Expected style attribution must not be blank.", nameof(expectedStyleAttribution));

        var declaration = style.Sources.SingleOrDefault(candidate =>
            string.Equals(candidate.Id, styleSourceId, StringComparison.Ordinal))
            ?? throw new ArgumentException("Style source id is not present in the style.", nameof(styleSourceId));
        if (declaration.Attribution is null
            || !string.Equals(declaration.Attribution, expectedStyleAttribution, StringComparison.Ordinal))
            throw new ArgumentException("Expected style attribution does not ordinally match the selected style source.", nameof(expectedStyleAttribution));

        var replacement = callerInputs.ToArray();
        if (replacement.Length == 0)
            throw new ArgumentException("Replacement inputs must not be empty.", nameof(callerInputs));
        long previous = -1;
        foreach (var input in replacement)
        {
            if (input is null
                || input.InputKind != AttributionInputKind.Caller
                || input.InputSequence <= previous
                || input.Declaration.Kind != AttributionDeclarationKind.Declared
                || input.Declaration.Entries.Count == 0)
                throw new ArgumentException("Replacement inputs must be non-empty, ordered Caller Declared inputs.", nameof(callerInputs));
            previous = input.InputSequence;
        }

        var metadata = source.Metadata;
        return MapSourceBinding.CreateContainerBridge(
            source,
            style,
            styleSourceId,
            metadata.ContentIdentity,
            metadata.Attribution,
            metadata.AttributionProfileId,
            metadata.IsAttributionNotRequired,
            replacement,
            replaceStyleAttribution: true);
    }
}
