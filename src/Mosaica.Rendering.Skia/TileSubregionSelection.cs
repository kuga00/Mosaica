using Mosaica.Core;

namespace Mosaica.Rendering.Skia;

// Selects owned cores, not filter gutters. No images, leases or cache mutation.
internal static class TileSubregionSelection
{
    internal static IReadOnlyList<TileSubregionLayout> Select(ViewportSnapshot viewport,
        TilePlacement placement, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCount);
        if (viewport.Camera.BearingDegrees != 0 || viewport.Camera.PaddingLogical != Insets.Zero)
            throw new ArgumentException("Selection requires north-up and zero padding.", nameof(viewport));
        var size = viewport.Metrics.PhysicalSize;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width <= 0 || size.Height <= 0
            || Math.Ceiling(size.Width) > int.MaxValue || Math.Ceiling(size.Height) > int.MaxValue)
            throw new ArgumentException("A finite positive physical viewport is required.", nameof(viewport));
        var grid = TileSubregionLayout.MeasureGrid(viewport.Camera.Zoom, placement.Tile.Z,
            viewport.Metrics.DeviceScale);
        var point = new ScreenProjector(viewport).Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(placement, 512))));
        var qx = point.X * viewport.Metrics.DeviceScale;
        var qy = point.Y * viewport.Metrics.DeviceScale;
        if (!double.IsFinite(qx) || !double.IsFinite(qy))
            throw new ArgumentException("Projected parent origin must be finite.", nameof(viewport));
        var n = grid.Divisions;
        double Edge(double q, int id) => Math.Ceiling(q + Math.Ceiling(id * grid.Physical - .5) - .5);
        // Half-open interval [left,right) intersects [0,extent) iff right>0 && left<extent.
        (int First, int End) Axis(double q, double extent)
        {
            var first = LowerBound(n, id => Edge(q, id + 1) > 0);
            var end = LowerBound(n, id => Edge(q, id) >= extent);
            return (first, Math.Max(first, end));
        }
        var x = Axis(qx, Math.Ceiling(size.Width));
        var y = Axis(qy, Math.Ceiling(size.Height));
        var count = checked((long)(x.End - x.First) * (y.End - y.First));
        if (count > maxCount)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Visible subregions exceed the selection limit.");
        if (count == 0) return Array.Empty<TileSubregionLayout>();
        var selected = new TileSubregionLayout[(int)count];
        var index = 0;
        for (var row = y.First; row < y.End; row++)
        for (var column = x.First; column < x.End; column++)
            // Validate every selected backing, including alternating rounded ownership sizes.
            selected[index++] = new TileSubregionLayout(viewport.Camera.Zoom, placement.Tile.Z,
                viewport.Metrics.DeviceScale, column, row);
        return selected;
    }

    private static int LowerBound(int count, Func<int, bool> predicate)
    {
        var low = 0;
        var high = count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (predicate(middle)) high = middle;
            else low = middle + 1;
        }
        return low;
    }
}
