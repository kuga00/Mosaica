using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

// Only commutes distinct, same-zoom tile cores. Never merges overlapping sources.
internal static class TileGeometryGroups
{
    internal static SkiaTileGroupLeaseItem[]? TryCreate(IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> items,
        double? cameraZoom = null)
    {
        if (items.Count == 0) return [];
        var source = items[0].Key.Source;
        var zoom = items[0].Placement.Tile.Z;
        var byLayer = new List<(int Index, List<SourceLayerFrameItem<SkiaPreparedTile>> Items)>();
        var preparedByPlacement = new Dictionary<TilePlacement, SkiaPreparedTile>();
        var previous = -1;
        foreach (var item in items)
        {
            if (item.Key.Source != source || item.Placement.Tile.Z != zoom
                || item.DocumentLayerIndex < 0 || item.DocumentLayerIndex < previous) return null;
            using var pin = item.Lease.AcquireDrawPin();
            var raw = pin.Raw;
            raw.ThrowIfDisposed();
            if (raw.Key != item.Key.Prepared || raw.Key.Tile != item.Placement.Tile
                || !StringComparer.Ordinal.Equals(raw.Key.SourceId, source.SourceId)) return null;
            if (preparedByPlacement.TryGetValue(item.Placement, out var known) && !ReferenceEquals(known, raw)) return null;
            preparedByPlacement[item.Placement] = raw;
            var matching = raw.TypedDrawables.Where(d => d.Layer.DocumentLayerIndex == item.DocumentLayerIndex).ToArray();
            if (matching.Length == 0 || matching.Any(d => d.Layer.Type == StyleLayerType.Symbol)) return null;
            // Validate even empty/no-op layers; they still define document boundaries.
            _ = SkiaTileLayerRaster.HasDrawWork(raw, item.Placement, item.DocumentLayerIndex, cameraZoom ?? zoom);
            if (item.DocumentLayerIndex != previous)
                byLayer.Add((item.DocumentLayerIndex, []));
            var layerItems = byLayer[^1].Items;
            if (layerItems.Any(existing => existing.Placement == item.Placement)) return null;
            layerItems.Add(item);
            previous = item.DocumentLayerIndex;
        }

        var result = new List<SkiaTileGroupLeaseItem>();
        for (var start = 0; start < byLayer.Count;)
        {
            var end = start;
            var placements = byLayer[start].Items.Select(i => i.Placement).ToHashSet();
            while (end + 1 < byLayer.Count && (long)byLayer[end].Index + 1 == byLayer[end + 1].Index
                && placements.SetEquals(byLayer[end + 1].Items.Select(i => i.Placement))) end++;
            // Keep the first layer's canonical placement order, not hash-set order.
            foreach (var item in byLayer[start].Items)
                result.Add(new(item.Lease, item.Placement, byLayer[start].Index, byLayer[end].Index));
            start = end + 1;
        }
        return result.ToArray();
    }
}
