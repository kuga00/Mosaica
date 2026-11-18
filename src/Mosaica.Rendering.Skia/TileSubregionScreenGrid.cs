using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia;

// The physical ownership lattice is independent of parent-local raster allocation.
// One instance belongs to one viewport/pass, not to an image or retained scene.
internal sealed class TileSubregionScreenGrid(ViewportSnapshot viewport)
{
    private readonly ScreenProjector _projector = new(viewport);
    private readonly double _step = 2 * WebMercator.WorldExtentMeters
        / (1L << (int)Math.Floor(viewport.Camera.Zoom));
    private readonly Dictionary<long, double> _columns = [];
    private readonly Dictionary<long, double> _rows = [];

    internal ViewportSnapshot Viewport { get; } = viewport;

    internal double X(TilePlacement parent, int divisions, int column)
        => Edge(_columns, checked(parent.UnwrappedX * divisions + column), x: true);

    internal double Y(TilePlacement parent, int divisions, int row)
        => Edge(_rows, checked((long)parent.Tile.Y * divisions + row), x: false);

    private double Edge(Dictionary<long, double> edges, long index, bool x)
    {
        if (edges.TryGetValue(index, out var edge)) return edge;
        var world = x ? new WorldXY(-WebMercator.WorldExtentMeters + index * _step, 0)
            : new WorldXY(0, WebMercator.WorldExtentMeters - index * _step);
        var p = _projector.Project(new RenderInputPoint.World(world));
        var physical = (x ? p.X : p.Y) * Viewport.Metrics.DeviceScale;
        edge = Math.Ceiling(physical - .5);
        if (!double.IsFinite(edge))
            throw new ArgumentException("Projected subregion edge must be finite.", "viewport");
        edges.Add(index, edge);
        return edge;
    }
}
