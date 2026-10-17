using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia;

internal sealed record SkiaTileLayerAvailableSelection(
    IReadOnlyList<SkiaTileLayerPresentationItem> Items, IReadOnlyList<TilePlacement> MissingPlacements);

/// <summary>Selection-only experiment for an already prepared, single-source zoom 2 scene.</summary>
internal static class SkiaTileLayerSelection
{
    // Returned items borrow prepared references until presentation completes. No resource ownership or generation.
    internal static IReadOnlyList<SkiaTileLayerPresentationItem> Select(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, SkiaPreparedTile> preparedTiles)
        => SelectCore(viewport, documentLayerOrder, preparedTiles, allowMissing: false).Items;

    internal static SkiaTileLayerAvailableSelection SelectAvailable(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, SkiaPreparedTile> preparedTiles)
        => SelectCore(viewport, documentLayerOrder, preparedTiles, allowMissing: true);

    private static SkiaTileLayerAvailableSelection SelectCore(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, SkiaPreparedTile> preparedTiles, bool allowMissing)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(documentLayerOrder);
        ArgumentNullException.ThrowIfNull(preparedTiles);
        if (viewport.Camera.Zoom != 2 || viewport.Camera.BearingDegrees != 0
            || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
            throw new ArgumentException("Only zoom 2 / DPI 1 / north-up / zero padding is supported.", nameof(viewport));
        if (documentLayerOrder.Any(i => i < 0) || documentLayerOrder.Distinct().Count() != documentLayerOrder.Count)
            throw new ArgumentException("Layer indices must be nonnegative and unique.", nameof(documentLayerOrder));

        // Validate dictionary structure/lifetime even for offscreen entries; selection is a separate step.
        string? source = null;
        foreach (var (tile, prepared) in preparedTiles)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            prepared.ThrowIfDisposed();
            if (prepared.Key.Tile != tile || tile.Z != 2)
                throw new ArgumentException("Prepared keys must match zoom 2 dictionary tiles.", nameof(preparedTiles));
            source ??= prepared.Key.SourceId;
            if (!StringComparer.Ordinal.Equals(source, prepared.Key.SourceId))
                throw new ArgumentException("Only one prepared source is supported.", nameof(preparedTiles));
        }

        var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld, viewport.Camera.Zoom,
            viewport.Metrics, new TilePyramidSpec(2, 2, false));
        var items = new List<SkiaTileLayerPresentationItem>();
        var missing = placements.Where(p => !preparedTiles.ContainsKey(p.Tile)).ToArray();
        foreach (var layer in documentLayerOrder)
        foreach (var placement in placements)
        {
            if (!preparedTiles.TryGetValue(placement.Tile, out var prepared))
            {
                if (allowMissing) continue;
                throw new ArgumentException($"Required prepared tile is missing: {placement.Tile}.", nameof(preparedTiles));
            }
            if (!prepared.TypedDrawables.Any(d => d.Layer.DocumentLayerIndex == layer))
                throw new ArgumentException($"Required drawable layer is missing: {layer}.", nameof(documentLayerOrder));
            items.Add(new(prepared, placement, layer));
        }
        return new(items.AsReadOnly(), Array.AsReadOnly(missing));
    }
}
