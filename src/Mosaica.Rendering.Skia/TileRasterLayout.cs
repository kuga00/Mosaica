using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// Pixel allocation and exact core are different; never stretch ceil(P) to P.
internal readonly record struct TileRasterLayout
{
    internal double Zoom { get; }
    internal int DataZoom { get; }
    internal double DeviceScale { get; }
    internal double LogicalCore { get; }
    internal double PhysicalCore { get; }
    internal int PixelSide { get; }
    internal long PixelBytes => checked((long)PixelSide * PixelSide * 4);
    internal SKRect SourceCore => new(0, 0, (float)PhysicalCore, (float)PhysicalCore);
    internal int LastCoreCenter => Math.Min(PixelSide - 1, (int)Math.Ceiling(PhysicalCore - .5) - 1);
    internal long ScratchPixelBytes => LastCoreCenter == PixelSide - 1 ? 0 : checked(4L * (2 * (LastCoreCenter + 1) + 1));

    internal TileRasterLayout(double zoom, int dataZoom, double deviceScale)
    {
        var logical = 512 * Math.Pow(2, zoom - dataZoom);
        var physical = logical * deviceScale;
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30 || dataZoom < 0 || dataZoom > 30
            || !double.IsFinite(deviceScale) || deviceScale <= 0
            || !double.IsFinite(logical) || logical <= 0 || !float.IsFinite((float)logical)
            || !double.IsFinite(physical) || physical < 1 || physical > 4000)
            throw new ArgumentOutOfRangeException(nameof(deviceScale), "Tile raster exceeds supported pixel bounds.");
        Zoom = zoom; DataZoom = dataZoom; DeviceScale = deviceScale;
        LogicalCore = logical; PhysicalCore = physical; PixelSide = checked((int)Math.Ceiling(physical));
    }

    // Caller supplies an identity canvas in physical pixels (UI removes DPI once).
    internal void Draw(SKCanvas canvas, SKImage image, ScreenProjector projector, TilePlacement placement)
    {
        var point = projector.Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(placement, 512))));
        Draw(canvas, image, Destination(point));
    }

    internal SKRect Destination(ScreenPoint point)
    {
        var x = point.X * DeviceScale; var y = point.Y * DeviceScale;
        var right = x + PhysicalCore; var bottom = y + PhysicalCore;
        if (!float.IsFinite((float)x) || !float.IsFinite((float)y)
            || !float.IsFinite((float)right) || !float.IsFinite((float)bottom))
            throw new ArgumentException("Tile projection must be finite.", "projector");
        return new SKRect((float)x, (float)y, (float)right, (float)bottom);
    }

    internal void Draw(SKCanvas canvas, SKImage image, SKRect destination) =>
        canvas.DrawImage(image, SourceCore, destination);
}
