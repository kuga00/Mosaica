using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Composes the existing native fill/line preparation with one
/// backend-neutral symbol runtime for a bound style generation.
/// </summary>
internal sealed class SkiaSymbolTilePreparer : ITilePreparer<SkiaPreparedTile>
{
    private readonly SkiaTileRenderer _renderer;
    private readonly SymbolPreparationRuntime _runtime;
    private readonly SkiaPreparedTileTestHooks? _testHooks;

    internal SkiaSymbolTilePreparer(
        SkiaTileRenderer renderer,
        SymbolPreparationRuntime runtime,
        SkiaPreparedTileTestHooks? testHooks = null)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _testHooks = testHooks;
    }

    public RenderBackendKind BackendKind => RenderBackendKind.Skia;

    internal SymbolPreparationRuntime Runtime => _runtime;

    public SkiaPreparedTile PrepareTile(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        CompiledStyle style,
        TileContentRevision contentRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(decoded);
        ArgumentNullException.ThrowIfNull(style);
        if (!ReferenceEquals(style, _runtime.Context.Style))
        {
            throw new ArgumentException(
                "The style must be the style bound to this symbol runtime.",
                nameof(style));
        }

        var preparedSymbols = _runtime.PrepareTile(
            sourceId,
            tile,
            decoded,
            contentRevision);
        try
        {
            return _renderer.PrepareTileWithSymbols(
                sourceId,
                tile,
                decoded,
                style,
                contentRevision,
                preparedSymbols,
                _testHooks);
        }
        catch
        {
            // Ownership has not transferred to a tile when the renderer
            // throws. The runtime registration is therefore rolled back here.
            preparedSymbols.Dispose();
            throw;
        }
    }
}
