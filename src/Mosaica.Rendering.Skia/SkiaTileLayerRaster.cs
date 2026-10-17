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
    internal static SKImage Create(
        SkiaTileRenderer renderer, PreparedTileLease<SkiaPreparedTile> lease, TilePlacement placement,
        int documentLayerIndex, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        using var pin = lease.AcquireDrawPin();
        return Create(renderer, pin.Raw, placement, documentLayerIndex, zoom, deviceScale, colorType,
            diagnostics, frameObserverForTesting);
    }

    // The caller owns the returned image and must keep prepared alive throughout this call.
    internal static SKImage Create(
        SkiaTileRenderer renderer, SkiaPreparedTile prepared, TilePlacement placement,
        int documentLayerIndex, double zoom, double deviceScale, SKColorType colorType,
        SkiaRenderSurfaceDiagnostics? diagnostics = null,
        Action<SkiaRenderFrame>? frameObserverForTesting = null)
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
        diagnostics?.RecordOwnedSurfaceCreate();
        try
        {
            using var surface = SkiaRenderSurface.Borrow(raster.Canvas, new SizeD(512, 512), new PhysicalPoint(0, 0));
            surface.Canvas.Clear(SKColors.Transparent);
            var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                new TileGeometryContext(placement, 512));
            var viewport = new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(512, 512), deviceScale));
            using (var frame = renderer.BeginFrame(surface, viewport))
            {
                frameObserverForTesting?.Invoke(frame);
                renderer.DrawTileLayerSlice(frame, prepared, placement, documentLayerIndex);
            }
            var image = raster.Snapshot();
            diagnostics?.RecordSnapshot();
            return image;
        }
        finally
        {
            raster.Dispose();
            diagnostics?.RecordNativeSurfaceDispose();
        }
    }
}
