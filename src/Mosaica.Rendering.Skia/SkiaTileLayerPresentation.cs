using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal readonly record struct SkiaTileLayerPresentationItem(
    SkiaPreparedTile Prepared, TilePlacement Placement, int DocumentLayerIndex);

internal readonly record struct SkiaTileLayerLeasePresentationItem(
    PreparedTileLease<SkiaPreparedTile> Lease, TilePlacement Placement, int DocumentLayerIndex);

/// <summary>Camera-zoom raster presentation; no scene selection or resource ownership.</summary>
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
        if (items.Any(item => item.Prepared.Key.Tile != item.Placement.Tile))
            throw new ArgumentException("Placement must match prepared tile.", nameof(items));
        ValidatePlacements(items.Select(item => item.Placement), viewport);
        owner.SetRasterViewport(viewport.Camera.Zoom, viewport.Metrics.DeviceScale);
        var projector = new ScreenProjector(viewport);
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            if (!SkiaTileLayerRaster.HasDrawWork(item.Prepared, item.Placement, item.DocumentLayerIndex, viewport.Camera.Zoom)) continue;
            var (x, y) = ProjectOrigin(projector, item.Placement);
            var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
            checkCurrent?.Invoke();
            new TileRasterLayout(viewport.Camera.Zoom, item.Placement.Tile.Z, viewport.Metrics.DeviceScale)
                .Draw(canvas, image, projector, item.Placement);
        }
    }

    // Lease pins cover classification/acquisition only, never native presentation.
    // Failure on a later item does not roll back already drawn items.
    internal static void Draw(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileLayerLeasePresentationItem> items, Action? checkCurrent = null,
        bool bounded = false, Func<Exception, bool>? isInterruption = null,
        SkiaTilePresentationTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        DrawCore(canvas, viewport, owner, items.Select(i => new SkiaTileGroupLeaseItem(
            i.Lease, i.Placement, i.DocumentLayerIndex, i.DocumentLayerIndex)).ToArray(),
            checkCurrent, bounded, isInterruption, hooks, groups: false);
    }

    internal static void DrawGroups(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileGroupLeaseItem> items, Action? checkCurrent = null,
        bool bounded = true, Func<Exception, bool>? isInterruption = null,
        SkiaTilePresentationTestHooks? hooks = null)
        => DrawCore(canvas, viewport, owner, items, checkCurrent, bounded, isInterruption, hooks, groups: true);

    private static void DrawCore(SKCanvas canvas, ViewportSnapshot viewport, SkiaTileLayerImages owner,
        IReadOnlyList<SkiaTileGroupLeaseItem> items, Action? checkCurrent, bool bounded,
        Func<Exception, bool>? isInterruption, SkiaTilePresentationTestHooks? hooks, bool groups)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(items);
        ValidateViewport(viewport);
        if (items.Any(item => item.Lease.Key.Tile != item.Placement.Tile))
            throw new ArgumentException("Placement must match prepared tile.", nameof(items));
        ValidatePlacements(items.Select(item => item.Placement), viewport);
        owner.SetRasterViewport(viewport.Camera.Zoom, viewport.Metrics.DeviceScale);
        var projector = new ScreenProjector(viewport);
        foreach (var item in items)
        {
            checkCurrent?.Invoke();
            var (x, y) = ProjectOrigin(projector, item.Placement);
            SKImage? temporary = null;
            ExceptionDispatchInfo? fault = null;
            try
            {
                SKImage? image;
                if (groups)
                {
                    if (!owner.GroupHasDrawWork(item)) continue;
                    if (!bounded) image = owner.GetOrCreateGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer);
                    else if (!owner.TryGetOrCreateSelectedGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer, out image))
                        image = temporary = owner.CreateTemporaryGroup(item.Lease, item.Placement, item.FirstLayer, item.LastLayer);
                }
                else using (var pin = item.Lease.AcquireDrawPin())
                {
                    if (!SkiaTileLayerRaster.HasDrawWork(pin.Raw, item.Placement, item.FirstLayer, viewport.Camera.Zoom)) continue;
                    if (!bounded) image = owner.GetOrCreate(pin.Raw, item.Placement, item.FirstLayer);
                    else if (!owner.TryGetOrCreateSelected(item.Lease, item.Placement, item.FirstLayer, out image))
                        image = temporary = owner.CreateTemporary(item.Lease, item.Placement, item.FirstLayer);
                }
                if (temporary is not null) hooks?.AfterTemporaryCreated?.Invoke(temporary);
                checkCurrent?.Invoke();
                hooks?.BeforeDraw?.Invoke();
                new TileRasterLayout(viewport.Camera.Zoom, item.Placement.Tile.Z, viewport.Metrics.DeviceScale)
                    .Draw(canvas, image!, projector, item.Placement);
            }
            catch (Exception error) { fault = ExceptionDispatchInfo.Capture(error); }
            if (temporary is not null)
            {
                try
                {
                    temporary.Dispose();
                    hooks?.AfterTemporaryDisposed?.Invoke(temporary);
                }
                catch (Exception cleanupError)
                {
                    // Dispose first: even a faulty classifier cannot prevent native cleanup.
                    if (fault is null) fault = ExceptionDispatchInfo.Capture(cleanupError);
                    else
                    {
                        bool interrupted = false;
                        try { interrupted = isInterruption?.Invoke(fault.SourceException) == true; }
                        catch { /* Keep the already captured primary fault. */ }
                        if (interrupted) fault = ExceptionDispatchInfo.Capture(cleanupError);
                    }
                }
            }
            fault?.Throw();
        }
    }

    private static void ValidateViewport(ViewportSnapshot viewport)
    {
        var zoom = viewport.Camera.Zoom;
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30
            || viewport.Camera.BearingDegrees != 0
            || viewport.Camera.PaddingLogical != Insets.Zero
            || !double.IsFinite(viewport.Metrics.DeviceScale) || viewport.Metrics.DeviceScale <= 0)
            throw new ArgumentException("Only finite zoom / north-up / zero padding is supported.", nameof(viewport));
    }

    private static void ValidatePlacements(IEnumerable<TilePlacement> placements, ViewportSnapshot viewport)
    {
        foreach (var placement in placements)
            _ = new TileRasterLayout(viewport.Camera.Zoom, placement.Tile.Z, viewport.Metrics.DeviceScale);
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

internal sealed class SkiaTilePresentationTestHooks
{
    internal Action<SKImage>? AfterTemporaryCreated { get; init; }
    internal Action? BeforeDraw { get; init; }
    internal Action<SKImage>? AfterTemporaryDisposed { get; init; }
}
