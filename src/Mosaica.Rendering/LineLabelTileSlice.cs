using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>Geometry-only slice before line merging; intersections stay fractional.</summary>
internal static class LineLabelTileSlice
{
    internal static int LayoutZoom(double cameraZoom, int sourceMaxZoom) =>
        Math.Min((int)Math.Floor(cameraZoom), Math.Max(sourceMaxZoom, 18));

    internal static IReadOnlyList<IReadOnlyList<TileLocalPoint>> Slice(
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> lines, uint extent, TileId parent, TileId child)
    {
        var scale = Math.Pow(2, child.Z - parent.Z);
        var offsetX = (child.X - parent.X * scale) * extent;
        var offsetY = (child.Y - parent.Y * scale) * extent;
        var buffer = Math.Max(128, Math.Floor(128d * extent / 4096 + 0.5));
        var transformed = lines.Select(line => (IReadOnlyList<TileLocalPoint>)line.Select(p =>
            new TileLocalPoint(p.X * scale - offsetX, p.Y * scale - offsetY)).ToArray()).ToArray();
        // clipGeometry clips X first, then Y. Do not normalize/round between axes:
        // the fractional intersection is input to the next axis and merge stage.
        return ClipAxis(ClipAxis(transformed, -buffer, extent + buffer, true),
            -buffer, extent + buffer, false);
    }

    private static IReadOnlyList<IReadOnlyList<TileLocalPoint>> ClipAxis(
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> lines, double low, double high, bool xAxis)
    {
        var result = new List<IReadOnlyList<TileLocalPoint>>();
        foreach (var line in lines)
        {
            List<TileLocalPoint>? active = null;
            for (var i = 1; i < line.Count; i++)
            {
                var a = line[i - 1];
                var b = line[i];
                var av = xAxis ? a.X : a.Y;
                var bv = xAxis ? b.X : b.Y;
                var from = 0d;
                var to = 1d;
                if (av == bv)
                {
                    if (av < low || av > high) { active = null; continue; }
                }
                else
                {
                    var first = (low - av) / (bv - av);
                    var last = (high - av) / (bv - av);
                    from = Math.Max(0, Math.Min(first, last));
                    to = Math.Min(1, Math.Max(first, last));
                    if (from > to) { active = null; continue; }
                }
                var start = At(from);
                var end = At(to);
                if (active is null || active[^1] != start)
                {
                    active = [start];
                    result.Add(active);
                }
                if (active[^1] != end) active.Add(end);
                if (to < 1) active = null;

                TileLocalPoint At(double t) => t == 0 ? a : t == 1 ? b :
                    new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            }
        }
        return result.Where(static part => part.Count >= 2).ToArray();
    }
}
