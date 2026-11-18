using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Rasterizes a tile/layer at the camera zoom and requested DPI, north-up.
/// Does not cache, retain prepared data, or change the supplied style.
/// </summary>
internal static class SkiaTileLayerRaster
{
    // Only provable no-ops. This never scans pixels or guesses from bounds/opacity.
    // Keep validation for visible empty batches: the normal renderer still
    // validates their extent even when there are no features to submit.
    internal static bool HasDrawWork(SkiaPreparedTile prepared, TilePlacement placement, int layerIndex)
        => HasDrawWork(prepared, placement, layerIndex, placement.Tile.Z);

    internal static bool HasDrawWork(SkiaPreparedTile prepared, TilePlacement placement, int layerIndex, double zoom)
    {
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30)
            throw new ArgumentOutOfRangeException(nameof(zoom));
        prepared.ThrowIfDisposed();
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match prepared tile.", nameof(placement));
        var found = false;
        var work = false;
        foreach (var drawable in prepared.TypedDrawables)
        {
            if (drawable.Layer.DocumentLayerIndex != layerIndex) continue;
            found = true;
            if (!drawable.Layer.IsVisibleAt(zoom)) continue;
            foreach (var batch in drawable.Batches)
            {
                if (batch.Features.Count > 0) { work = true; continue; }
                var scale = RenderMath.ComputeLocalScale(batch.Extent, placement.Tile.Z, zoom);
                _ = RenderMath.RequirePositiveFiniteFloat(scale, nameof(batch));
                _ = RenderMath.RequirePositiveFiniteFloat(batch.Extent, nameof(batch));
            }
        }
        if (!found) throw new ArgumentException("The required layer must have a drawable.", nameof(layerIndex));
        return work;
    }

    internal static SKImage Create(
        SkiaTileRenderer renderer, PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement,
        int documentLayerIndex, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null,
        SkiaTileRasterTestHooks? hooks = null)
    {
        return CreatePinned(lease, prepared => Create(renderer, prepared, placement, documentLayerIndex,
            zoom, deviceScale, colorType, diagnostics, frameObserverForTesting, hooks));
    }

    // A sorted subset is allowed here; deciding which consecutive geometry layers
    // can be cached together without changing scene order belongs to the caller.
    internal static SKImage CreateGroup(
        SkiaTileRenderer renderer, PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement,
        IReadOnlyList<int> documentLayers, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null,
        SkiaTileRasterTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(documentLayers);
        var layers = documentLayers.ToArray();
        return CreatePinned(lease, prepared => CreateCore(renderer, prepared, placement, layers,
            zoom, deviceScale, colorType, diagnostics, frameObserverForTesting, hooks, group: true));
    }

    internal static SKImage CreateGroup(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        IReadOnlyList<int> documentLayers, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null,
        SkiaTileRasterTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(documentLayers);
        var layers = documentLayers.ToArray();
        return CreateCore(renderer, prepared, placement, layers, zoom, deviceScale, colorType,
            diagnostics, frameObserverForTesting, hooks, group: true);
    }

    private static SKImage CreatePinned(PreparedTileLease<SkiaPreparedTile> lease,
        Func<SkiaPreparedTile, SKImage> create)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var pin = lease.AcquireDrawPin();
        SKImage? candidate = null;
        ExceptionDispatchInfo? fault = null;
        try
        {
            candidate = create(pin.Raw);
        }
        catch (Exception error) { fault = ExceptionDispatchInfo.Capture(error); }
        Cleanup(ref fault, pin.Dispose);
        if (fault is not null)
        {
            if (candidate is not null) Cleanup(ref fault, candidate.Dispose);
            fault!.Throw();
        }
        var result = candidate!;
        candidate = null;
        return result;
    }

    // The caller owns the image; the supplied parent prepared data is only borrowed/pinned.
    internal static SKImage CreateSubregionGroup(
        SkiaTileRenderer renderer, PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement,
        IReadOnlyList<int> documentLayers, TileSubregionLayout layout, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null, SkiaTileRasterTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(documentLayers);
        var layers = documentLayers.ToArray();
        return CreatePinned(lease, prepared => CreateCore(renderer, prepared, placement, layers,
            layout.Zoom, layout.DeviceScale, colorType, diagnostics, frameObserverForTesting, hooks, group: true, layout));
    }

    internal static SKImage CreateSubregionGroup(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        IReadOnlyList<int> documentLayers, TileSubregionLayout layout, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null, SkiaTileRasterTestHooks? hooks = null,
        TileSubregionScratch? scratch = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(documentLayers);
        return CreateCore(renderer, prepared, placement, documentLayers.ToArray(), layout.Zoom,
            layout.DeviceScale, colorType, diagnostics, frameObserverForTesting, hooks, group: true, layout, scratch);
    }

    // The caller owns the returned image and must keep prepared alive throughout this call.
    internal static SKImage Create(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        int documentLayerIndex, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null,
        SkiaTileRasterTestHooks? hooks = null)
    {
        return CreateCore(renderer, prepared, placement, [documentLayerIndex], zoom, deviceScale, colorType,
            diagnostics, frameObserverForTesting, hooks, group: false);
    }

    private static SKImage CreateCore(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        int[] layers, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics, Action<SkiaRenderFrame>? frameObserverForTesting,
        SkiaTileRasterTestHooks? hooks, bool group, TileSubregionLayout? region = null,
        TileSubregionScratch? scratch = null)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(prepared);
        if (region is not null && region.DataZoom != placement.Tile.Z)
            throw new ArgumentException("Subregion data zoom must match the parent tile.", nameof(region));
        var layout = region is null ? new TileRasterLayout(zoom, placement.Tile.Z, deviceScale) : default;
        var pixelWidth = region?.PixelWidth ?? layout.PixelSide;
        var pixelHeight = region?.PixelHeight ?? layout.PixelSide;
        if (colorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match the prepared tile.", nameof(placement));
        prepared.ThrowIfDisposed();
        if (layers.Length == 0) throw new ArgumentException("At least one layer is required.", nameof(layers));
        var drawWork = new bool[layers.Length];
        for (var i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            if (group && (layer < 0 || (i > 0 && layer <= layers[i - 1])))
                throw new ArgumentException("Layers must be nonnegative and strictly increasing.", nameof(layers));
            var matching = prepared.TypedDrawables.Where(d => d.Layer.DocumentLayerIndex == layer).ToArray();
            if (matching.Length == 0) throw new ArgumentOutOfRangeException("documentLayerIndex");
            if (group && matching.Any(d => d.Layer.Type == StyleLayerType.Symbol))
                throw new ArgumentException("Symbol layers cannot be rasterized as geometry groups.", nameof(layers));
            drawWork[i] = !group || HasDrawWork(prepared, placement, layer, zoom);
        }

        var paints = region is null ? null : new SkiaTileRenderer.SubregionPaints(prepared, layers, region);
        var padding = paints?.Padding ?? 0;
        var info = region is null ? new SKImageInfo(pixelWidth, pixelHeight, colorType, SKAlphaType.Premul)
            : TileSubregionScratch.Measure(pixelWidth, pixelHeight, padding, colorType);
        var raster = (scratch is null ? (hooks?.CreateSurface is { } create ? create(info) : SKSurface.Create(info))
            : scratch.Acquire(info, hooks?.CreateSurface))
            ?? throw new InvalidOperationException("Could not create the tile-layer raster.");
        SKImage? candidate = null;
        SkiaRenderSurface? surface = null;
        SkiaRenderFrame? frame = null;
        ExceptionDispatchInfo? fault = null;
        try
        {
            diagnostics?.RecordOwnedSurfaceCreate();
            surface = SkiaRenderSurface.Borrow(raster.Canvas, new SizeD(info.Width, info.Height), new PhysicalPoint(0, 0));
            surface.Canvas.Clear(SKColors.Transparent);
            var center = TileGrid.TileLocalToWorld(region?.CenterLocal ?? new TileLocalPoint(256, 256),
                new TileGeometryContext(placement, 512));
            var viewport = new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero),
                new ViewportMetrics(region is null ? new SizeD(layout.LogicalCore, layout.LogicalCore)
                    : new SizeD(region.LogicalExtent(info.Width), region.LogicalExtent(info.Height)), deviceScale));
            frame = renderer.BeginFrame(surface, viewport);
            frameObserverForTesting?.Invoke(frame);
            for (var i = 0; i < layers.Length; i++)
                if (drawWork[i]) renderer.DrawTileLayerSlice(frame, prepared, placement, layers[i],
                    rasterBacking: region, rasterPadding: padding, paints: paints);
            var completedFrame = frame;
            frame = null;
            completedFrame.Dispose();
            if (region is null) TileRasterEdge.Extend(raster, layout, hooks?.Edge);
            if (region is null) candidate = raster.Snapshot();
            else
            {
                using var pixels = raster.PeekPixels() ?? throw new InvalidOperationException("Cannot read subregion scratch.");
                using var subset = pixels.ExtractSubset(new SKRectI(padding, padding, padding + pixelWidth, padding + pixelHeight))
                    ?? throw new InvalidOperationException("Cannot crop subregion scratch.");
                candidate = SKImage.FromPixelCopy(subset) ?? throw new InvalidOperationException("Cannot copy subregion backing.");
            }
            hooks?.AfterSnapshot?.Invoke(candidate);
            diagnostics?.RecordSnapshot();
        }
        catch (Exception error) { fault = ExceptionDispatchInfo.Capture(error); }
        if (frame is not null) Cleanup(ref fault, frame.Dispose);
        if (surface is not null) Cleanup(ref fault, surface.Dispose);
        if (scratch is null) Cleanup(ref fault, raster.Dispose);
        else Cleanup(ref fault, () => scratch.Release(fault is null));
        Cleanup(ref fault, () => hooks?.AfterSurfaceDisposed?.Invoke());
        Cleanup(ref fault, () => diagnostics?.RecordNativeSurfaceDispose());
        Cleanup(ref fault, () => hooks?.AfterDiagnostics?.Invoke());
        if (fault is not null)
        {
            if (candidate is not null) Cleanup(ref fault, candidate.Dispose);
            fault!.Throw();
        }
        var result = candidate!;
        candidate = null;
        return result;
    }

    private static void Cleanup(ref ExceptionDispatchInfo? fault, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { fault ??= ExceptionDispatchInfo.Capture(error); }
    }
}

internal sealed class SkiaTileRasterTestHooks
{
    internal Func<SKImageInfo, SKSurface?>? CreateSurface { get; init; }
    internal TileRasterEdgeHooks? Edge { get; init; }
    internal Action<SKImage>? AfterSnapshot { get; init; }
    internal Action? AfterSurfaceDisposed { get; init; }
    internal Action? AfterDiagnostics { get; init; }
}
