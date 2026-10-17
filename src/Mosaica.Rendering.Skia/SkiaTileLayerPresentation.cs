using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaTileLayerPresentationItem(
    SkiaPreparedTile Prepared, TilePlacement Placement, int DocumentLayerIndex);

/// <summary>Fixed zoom 2 / DPI 1 presentation experiment; no scene selection or resource ownership.</summary>
internal static class SkiaTileLayerPresentation
{
    // Borrowed canvas must be identity-transformed, clipped to the viewport and have the owner's color type.
    // Items must already be in document order. No clear, save/restore, clipping or resource disposal here.
    internal static void Draw(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileLayerPresentationItem> items)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(items);
        if (viewport.Camera.Zoom != 2 || viewport.Camera.BearingDegrees != 0
            || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
            throw new ArgumentException("Only zoom 2 / DPI 1 / north-up / zero padding is supported.", nameof(viewport));
        var projector = new ScreenProjector(viewport);
        foreach (var item in items)
        {
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
                new TileGeometryContext(item.Placement, 512));
            var position = projector.Project(new RenderInputPoint.World(world));
            // Same conversion to Skia float coordinates as the established fixture, not a rounding tolerance.
            var x = (float)position.X;
            var y = (float)position.Y;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x != MathF.Truncate(x) || y != MathF.Truncate(y))
                throw new ArgumentException("Only integral Skia tile origins are supported.", nameof(viewport));
            var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
            canvas.DrawImage(image, x, y);
        }
    }
}
