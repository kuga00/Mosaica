using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia;

internal sealed record SkiaTileLayerAvailableSelection(
    IReadOnlyList<SkiaTileLayerPresentationItem> Items, IReadOnlyList<TilePlacement> MissingPlacements);

internal sealed record SkiaTileLayerLeaseAvailableSelection(
    IReadOnlyList<SkiaTileLayerLeasePresentationItem> Items, IReadOnlyList<TilePlacement> MissingPlacements);

/// <summary>Selection-only experiment for an already prepared, single-source matching integer zoom scene.</summary>
internal static class SkiaTileLayerSelection
{
    // Inputs must not change during this synchronous call. Returned leases remain caller-owned;
    // callers must keep them alive until presentation completes. No pin/raw reference escapes.
    internal static IReadOnlyList<SkiaTileLayerLeasePresentationItem> Select(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, PreparedTileLease<SkiaPreparedTile>> preparedTiles)
        => SelectLeases(viewport, documentLayerOrder, preparedTiles, allowMissing: false).Items;

    internal static SkiaTileLayerLeaseAvailableSelection SelectAvailable(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, PreparedTileLease<SkiaPreparedTile>> preparedTiles)
        => SelectLeases(viewport, documentLayerOrder, preparedTiles, allowMissing: true);

    private static SkiaTileLayerLeaseAvailableSelection SelectLeases(
        ViewportSnapshot viewport, IReadOnlyList<int> documentLayerOrder,
        IReadOnlyDictionary<TileId, PreparedTileLease<SkiaPreparedTile>> preparedTiles, bool allowMissing)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(documentLayerOrder);
        ArgumentNullException.ThrowIfNull(preparedTiles);
        var pins = new List<LeaseDrawPin<SkiaPreparedTile>>(preparedTiles.Count);
        try
        {
            var rawTiles = new Dictionary<TileId, SkiaPreparedTile>();
            foreach (var (tile, lease) in preparedTiles)
            {
                ArgumentNullException.ThrowIfNull(lease);
                var pin = lease.AcquireDrawPin();
                pins.Add(pin); // Register before key checks or dictionary operations can throw.
                if (lease.Key != pin.Raw.Key)
                    throw new ArgumentException("Lease and pinned prepared keys must match.", nameof(preparedTiles));
                rawTiles.Add(tile, pin.Raw);
            }
            var selected = SelectCore(viewport, documentLayerOrder, rawTiles, allowMissing);
            var items = selected.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                preparedTiles[item.Placement.Tile], item.Placement, item.DocumentLayerIndex)).ToArray();
            return new(Array.AsReadOnly(items), selected.MissingPlacements);
        }
        finally
        {
            for (var i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
        }
    }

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
        var zoom = viewport.Camera.Zoom;
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30 || zoom != Math.Truncate(zoom)
            || viewport.Camera.BearingDegrees != 0
            || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
            throw new ArgumentException("Only integer zoom / DPI 1 / north-up / zero padding is supported.", nameof(viewport));
        if (documentLayerOrder.Any(i => i < 0) || documentLayerOrder.Distinct().Count() != documentLayerOrder.Count)
            throw new ArgumentException("Layer indices must be nonnegative and unique.", nameof(documentLayerOrder));

        // Validate dictionary structure/lifetime even for offscreen entries; selection is a separate step.
        string? source = null;
        foreach (var (tile, prepared) in preparedTiles)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            prepared.ThrowIfDisposed();
            if (prepared.Key.Tile != tile || tile.Z != zoom)
                throw new ArgumentException("Prepared keys must match dictionary tiles and camera zoom.", nameof(preparedTiles));
            source ??= prepared.Key.SourceId;
            if (!StringComparer.Ordinal.Equals(source, prepared.Key.SourceId))
                throw new ArgumentException("Only one prepared source is supported.", nameof(preparedTiles));
        }

        var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld, viewport.Camera.Zoom,
            viewport.Metrics, new TilePyramidSpec((int)zoom, (int)zoom, false));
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
