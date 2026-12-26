using Mosaica.Core;
using Mosaica.Core.Http;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Mosaica.Style.Http;

namespace Mosaica.Control.Http;

internal static class TileJsonMapSourceBinding
{
    public static TileJsonBoundSource Create(
        HttpClient tileClient,
        TileJsonDocument document,
        CompiledStyle style,
        string styleSourceId,
        HttpMvtTileSourceOptions? sourceOptions,
        IReadOnlyList<AttributionDeclarationInput> callerInputs) =>
        CreateCore(tileClient, document, style, styleSourceId, sourceOptions, callerInputs, null);

    internal static TileJsonBoundSource CreateResolved(HttpClient tileClient, TileJsonDocument document,
        CompiledStyle style, string styleSourceId, Uri expectedRequest) =>
        CreateCore(tileClient, document, style, styleSourceId, null, [], expectedRequest);

    private static TileJsonBoundSource CreateCore(HttpClient tileClient, TileJsonDocument document,
        CompiledStyle style, string styleSourceId, HttpMvtTileSourceOptions? sourceOptions,
        IReadOnlyList<AttributionDeclarationInput> callerInputs, Uri? expectedRequest)
    {
        ArgumentNullException.ThrowIfNull(tileClient);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(styleSourceId);
        ArgumentNullException.ThrowIfNull(callerInputs);
        if (string.IsNullOrWhiteSpace(styleSourceId) || styleSourceId != styleSourceId.Trim())
            throw new ArgumentException("The style source id must be non-blank with no edge whitespace.", nameof(styleSourceId));
        var callerSnapshot = callerInputs.ToArray();

        var declaration = style.Sources.SingleOrDefault(candidate =>
            string.Equals(candidate.Id, styleSourceId, StringComparison.Ordinal))
            ?? throw new ArgumentException("Style source id is not present in the style.", nameof(styleSourceId));
        if (declaration.Reference.TileTemplates.Count != 0)
            throw new NotSupportedException("A style source with inline tiles cannot be bound through TileJSON.");
        if (declaration.Reference.SingleReference is null ||
            (expectedRequest is not null ? !expectedRequest.Equals(document.RequestUri) :
            !string.Equals(
                declaration.Reference.SingleReference,
                document.RequestUri.OriginalString,
                StringComparison.Ordinal)))
            throw new ArgumentException("The style source URL does not match the TileJSON request URI.", nameof(document));
        if (document.Tiles.Count != 1)
            throw ResourceLoadExceptionInfo.Mark(
                new NotSupportedException("Exactly one TileJSON tile template is supported."),
                document.Tiles.Count > 1 ? ResourceLoadIssue.MultipleTileUrls : ResourceLoadIssue.Unspecified);
        if (!string.Equals(document.Scheme, "xyz", StringComparison.Ordinal))
            throw new NotSupportedException("Only the xyz TileJSON scheme is supported.");

        var minZoom = declaration.HasExplicitMinZoom
            ? ExactZoom(declaration.MinZoom, nameof(declaration.MinZoom))
            : document.MinZoom ?? ExactZoom(declaration.MinZoom, nameof(declaration.MinZoom));
        var maxZoom = declaration.HasExplicitMaxZoom
            ? ExactZoom(declaration.MaxZoom, nameof(declaration.MaxZoom))
            : document.MaxZoom ?? ExactZoom(declaration.MaxZoom, nameof(declaration.MaxZoom));
        if (minZoom > maxZoom)
            throw new ArgumentException("The merged source minimum zoom must not exceed its maximum zoom.", nameof(document));
        var bounds = declaration.HasExplicitBounds ? declaration.Bounds : document.Bounds ?? declaration.Bounds;

        var template = new TileUriTemplate(document.Tiles[0]);
        var endpoint = new HttpTileEndpoint(template, TileScheme.Xyz);
        var descriptor = new MvtTileSourceDescriptor(
            styleSourceId,
            new TilePyramidSpec(minZoom, maxZoom, wrapX: true),
            bounds);
        var source = new HttpMvtTileSource(
            tileClient,
            descriptor,
            endpoint,
            sourceOptions ?? HttpMvtTileSourceOptions.Default);
        var binding = MapSourceBinding.CreateContainerBridge(
            source,
            style,
            styleSourceId,
            document.ContentIdentity,
            document.Attribution,
            document.AttributionProfileId,
            document.IsAttributionNotRequired,
            callerSnapshot,
            AttributionResourceOriginKind.Uri);
        return new TileJsonBoundSource(source, binding);
    }

    internal static int ExactZoom(double value, string parameterName)
    {
        if (!double.IsFinite(value)
            || value != Math.Truncate(value)
            || value < 0.0
            || value > TileId.MaxZoomLevel)
            throw new ArgumentException("The source zoom must be an exact supported integer.", parameterName);
        return checked((int)value);
    }
}
