using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaTileLayerPresentationItem(
    SkiaPreparedTile Prepared, TilePlacement Placement, int DocumentLayerIndex);

internal readonly record struct SkiaTileLayerLeasePresentationItem(
    PreparedTileLease<SkiaPreparedTile> Lease, TilePlacement Placement, int DocumentLayerIndex);

/// <summary>Matching integer zoom / DPI 1 experiment; no scene selection or resource ownership.</summary>
internal static class SkiaTileLayerPresentation
{
    // Borrowed canvas must be identity-transformed, clipped to the viewport and have the owner's color type.
    // Items must already be in document order. No clear, save/restore, clipping or resource disposal here.
    internal static void Draw(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileLayerPresentationItem> items, Action? checkCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(items);
        ValidateViewport(viewport);
        ValidatePlacements(items.Select(item => item.Placement), viewport.Camera.Zoom);
        var projector = new ScreenProjector(viewport);
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            var (x, y) = ProjectOrigin(projector, item.Placement);
            var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
            checkCurrent?.Invoke();
            canvas.DrawImage(image, x, y);
        }
    }

    // Lease pins are held only by GetOrCreate; the returned independent image belongs to owner.
    // Failure on a later item does not roll back already drawn items.
    internal static void Draw(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileLayerLeasePresentationItem> items, Action? checkCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(items);
        ValidateViewport(viewport);
        ValidatePlacements(items.Select(item => item.Placement), viewport.Camera.Zoom);
        var projector = new ScreenProjector(viewport);
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            var (x, y) = ProjectOrigin(projector, item.Placement);
            var image = owner.GetOrCreate(item.Lease, item.Placement, item.DocumentLayerIndex);
            checkCurrent?.Invoke();
            canvas.DrawImage(image, x, y);
        }
    }

    private static void ValidateViewport(ViewportSnapshot viewport)
    {
        var zoom = viewport.Camera.Zoom;
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30 || zoom != Math.Truncate(zoom)
            || viewport.Camera.BearingDegrees != 0
            || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
            throw new ArgumentException("Only integer zoom / DPI 1 / north-up / zero padding is supported.", nameof(viewport));
    }

    private static void ValidatePlacements(IEnumerable<TilePlacement> placements, double zoom)
    {
        if (placements.Any(placement => placement.Tile.Z != zoom))
            throw new ArgumentException("Every tile must match the camera zoom.", "items");
    }

    private static (float X, float Y) ProjectOrigin(ScreenProjector projector, TilePlacement placement)
    {
        var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
            new TileGeometryContext(placement, 512));
        var position = projector.Project(new RenderInputPoint.World(world));
        // Same conversion to Skia float coordinates as the established fixture, not a rounding tolerance.
        var x = (float)position.X;
        var y = (float)position.Y;
        if (!float.IsFinite(x) || !float.IsFinite(y))
            throw new ArgumentException("Skia tile origins must be finite.", "viewport");
        return (x, y);
    }
}
