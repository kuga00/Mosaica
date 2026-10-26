using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// Internal extraction experiment: one tile/layer at its data zoom, DPI 1, north-up.
/// Does not cache, retain prepared data, or change the supplied style.
/// </summary>
internal static class SkiaTileLayerRaster
{
    // Only provable no-ops. This never scans pixels or guesses from bounds/opacity.
    // Keep validation for visible empty batches: the normal renderer still
    // validates their extent even when there are no features to submit.
    internal static bool HasDrawWork(SkiaPreparedTile prepared, TilePlacement placement, int layerIndex)
    {
        prepared.ThrowIfDisposed();
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match prepared tile.", nameof(placement));
        var found = false;
        var work = false;
        foreach (var drawable in prepared.TypedDrawables)
        {
            if (drawable.Layer.DocumentLayerIndex != layerIndex) continue;
            found = true;
            if (!drawable.Layer.IsVisibleAt(placement.Tile.Z)) continue;
            foreach (var batch in drawable.Batches)
            {
                if (batch.Features.Count > 0) { work = true; continue; }
                var scale = RenderMath.ComputeLocalScale(batch.Extent, placement.Tile.Z, placement.Tile.Z);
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
        ArgumentNullException.ThrowIfNull(lease);
        var pin = lease.AcquireDrawPin();
        SKImage? candidate = null;
        ExceptionDispatchInfo? fault = null;
        try
        {
            candidate = Create(renderer, pin.Raw, placement, documentLayerIndex, zoom, deviceScale, colorType,
                diagnostics, frameObserverForTesting, hooks);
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

    // The caller owns the returned image and must keep prepared alive throughout this call.
    internal static SKImage Create(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        int documentLayerIndex, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null,
        SkiaTileRasterTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(prepared);
        if (zoom != placement.Tile.Z || deviceScale != 1)
            throw new ArgumentOutOfRangeException(nameof(zoom), "Only tiles at their data zoom / DPI 1 are supported.");
        if (colorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentOutOfRangeException(nameof(colorType));
        if (placement.Tile != prepared.Key.Tile)
            throw new ArgumentException("Placement must match the prepared tile.", nameof(placement));
        prepared.ThrowIfDisposed();
        if (!prepared.TypedDrawables.Any(d => d.Layer.DocumentLayerIndex == documentLayerIndex))
            throw new ArgumentOutOfRangeException(nameof(documentLayerIndex));

        var raster = SKSurface.Create(new SKImageInfo(512, 512, colorType, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Could not create the tile-layer raster.");
        SKImage? candidate = null;
        SkiaRenderSurface? surface = null;
        SkiaRenderFrame? frame = null;
        ExceptionDispatchInfo? fault = null;
        try
        {
            diagnostics?.RecordOwnedSurfaceCreate();
            surface = SkiaRenderSurface.Borrow(raster.Canvas, new SizeD(512, 512), new PhysicalPoint(0, 0));
            surface.Canvas.Clear(SKColors.Transparent);
            var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                new TileGeometryContext(placement, 512));
            var viewport = new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(512, 512), deviceScale));
            frame = renderer.BeginFrame(surface, viewport);
            frameObserverForTesting?.Invoke(frame);
            renderer.DrawTileLayerSlice(frame, prepared, placement, documentLayerIndex);
            var completedFrame = frame;
            frame = null;
            completedFrame.Dispose();
            candidate = raster.Snapshot();
            hooks?.AfterSnapshot?.Invoke(candidate);
            diagnostics?.RecordSnapshot();
        }
        catch (Exception error) { fault = ExceptionDispatchInfo.Capture(error); }
        if (frame is not null) Cleanup(ref fault, frame.Dispose);
        if (surface is not null) Cleanup(ref fault, surface.Dispose);
        Cleanup(ref fault, raster.Dispose);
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
    internal Action<SKImage>? AfterSnapshot { get; init; }
    internal Action? AfterSurfaceDisposed { get; init; }
    internal Action? AfterDiagnostics { get; init; }
}
