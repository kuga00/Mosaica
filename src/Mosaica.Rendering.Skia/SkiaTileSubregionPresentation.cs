using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaTileSubregionItem(
    SKImage Image, TilePlacement Placement, TileSubregionLayout Layout);

// Borrowed images, in document order. The caller owns their lifetime for the whole call.
// Borrowed canvas is identity-transformed in physical pixels and already viewport-clipped.
internal static class SkiaTileSubregionPresentation
{
    internal static void Draw(SKCanvas canvas, ViewportSnapshot viewport,
        IReadOnlyList<SkiaTileSubregionItem> items, Action? beforeDraw = null,
        TileSubregionScreenGrid? screenGrid = null, Action? afterPreflight = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(items);
        if (canvas.Handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(canvas));
        if (canvas.TotalMatrix != SKMatrix.Identity)
            throw new ArgumentException("An identity physical-pixel canvas is required.", nameof(canvas));
        if (!double.IsFinite(viewport.Camera.Zoom) || viewport.Camera.Zoom < 0 || viewport.Camera.Zoom > 30
            || viewport.Camera.BearingDegrees != 0 || viewport.Camera.PaddingLogical != Insets.Zero
            || !double.IsFinite(viewport.Metrics.DeviceScale) || viewport.Metrics.DeviceScale <= 0)
            throw new ArgumentException("Only finite zoom, north-up and zero padding are supported.", nameof(viewport));

        // Preflight every item before mutating the canvas, including failures on later items.
        var snapshot = items.ToArray();
        var draws = new (SKImage Image, float X, float Y, SKRect Clip)[snapshot.Length];
        var projector = new ScreenProjector(viewport);
        screenGrid ??= new(viewport);
        if (screenGrid.Viewport != viewport) throw new ArgumentException("Grid must match viewport.", nameof(screenGrid));
        for (var i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            ArgumentNullException.ThrowIfNull(item.Image);
            ArgumentNullException.ThrowIfNull(item.Layout);
            if (item.Image.Handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(item.Image));
            var layout = item.Layout;
            if (layout.Zoom != viewport.Camera.Zoom || layout.DeviceScale != viewport.Metrics.DeviceScale
                || layout.DataZoom != item.Placement.Tile.Z
                || item.Image.Width != layout.PixelWidth || item.Image.Height != layout.PixelHeight
                || item.Image.AlphaType != SKAlphaType.Premul
                || (item.Image.ColorType != SKColorType.Rgba8888 && item.Image.ColorType != SKColorType.Bgra8888))
                throw new ArgumentException("Image, layout and viewport must describe the same raster.", nameof(items));
            var origin = projector.Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
                new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512))));
            var x = origin.X * layout.DeviceScale;
            var y = origin.Y * layout.DeviceScale;
            // Add long parent-grid offsets in double before conversion, including large overzoom IDs.
            var drawX = Native(x + layout.Left - TileSubregionLayout.Gutter);
            var drawY = Native(y + layout.Top - TileSubregionLayout.Gutter);
            _ = Native(x + layout.Right + TileSubregionLayout.Gutter);
            _ = Native(y + layout.Bottom + TileSubregionLayout.Gutter);
            var clip = new SKRect(
                Native(screenGrid.X(item.Placement, layout.Divisions, layout.Column)),
                Native(screenGrid.Y(item.Placement, layout.Divisions, layout.Row)),
                Native(screenGrid.X(item.Placement, layout.Divisions, layout.Column + 1)),
                Native(screenGrid.Y(item.Placement, layout.Divisions, layout.Row + 1)));
            draws[i] = (item.Image, drawX, drawY, clip);
        }
        afterPreflight?.Invoke();
        // Without AA, CPU sprite fast paths can round a 1:1 fractional translation
        // despite Linear sampling. The backing edge stays outside the hard owned clip.
        using var paint = new SKPaint { IsAntialias = true };
        foreach (var draw in draws)
        {
            canvas.Save();
            try
            {
                canvas.ClipRect(draw.Clip, SKClipOperation.Intersect, antialias: false);
                beforeDraw?.Invoke();
                // Whole backing at 1:1: genuine gutter participates in linear filtering.
                canvas.DrawImage(draw.Image, draw.X, draw.Y,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), paint);
            }
            finally { canvas.Restore(); }
        }
    }

    private static float Native(double value)
    {
        if (!double.IsFinite(value) || !float.IsFinite((float)value))
            throw new ArgumentException("Projected subregion coordinates must be finite.", "viewport");
        return (float)value;
    }
}
