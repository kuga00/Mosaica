using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>Tile-local line anchors on the normalized 8192 grid.</summary>
internal static class TileLineAnchors
{
    internal const double Extent = 8192;
    internal readonly record struct Anchor(TileLocalPoint Point, double Distance, double Angle);
    internal sealed record Part(IReadOnlyList<TileLocalPoint> Points, IReadOnlyList<Anchor> Anchors, bool HasMore, int Scanned);

    internal static double Round(double value) => Math.Floor(value + 0.5);
    private static TileLocalPoint Rounded(double x, double y) => new(Round(x), Round(y));
    private static double Distance(TileLocalPoint a, TileLocalPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    internal static IReadOnlyList<IReadOnlyList<TileLocalPoint>> Clip(
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> lines, uint sourceExtent)
    {
        var result = new List<IReadOnlyList<TileLocalPoint>>();
        foreach (var line in lines)
        {
            List<TileLocalPoint>? active = null;
            for (var i = 1; i < line.Count; i++)
            {
                var a = Rounded(line[i - 1].X * Extent / sourceExtent, line[i - 1].Y * Extent / sourceExtent);
                var b = Rounded(line[i].X * Extent / sourceExtent, line[i].Y * Extent / sourceExtent);
                var rejected = false;
                // Clip left, top, right, bottom in that order, rounding intersections.
                for (var edge = 0; edge < 4; edge++)
                {
                    var xAxis = edge % 2 == 0;
                    var upper = edge >= 2;
                    var boundary = upper ? Extent : 0;
                    var av = xAxis ? a.X : a.Y;
                    var bv = xAxis ? b.X : b.Y;
                    var aOut = upper ? av >= boundary : av < boundary;
                    var bOut = upper ? bv >= boundary : bv < boundary;
                    if (aOut && bOut) { rejected = true; break; }
                    if (aOut != bOut)
                    {
                        var t = (boundary - av) / (bv - av);
                        var p = xAxis ? Rounded(boundary, a.Y + (b.Y - a.Y) * t) : Rounded(a.X + (b.X - a.X) * t, boundary);
                        if (aOut) a = p; else b = p;
                    }
                }
                if (rejected) continue;
                if (active is null || active[^1] != a)
                {
                    active = [a];
                    result.Add(active);
                }
                active.Add(b);
            }
        }
        return result;
    }

    internal static Part Build(IReadOnlyList<TileLocalPoint> points, double symbolSpacing,
        double shapedWidth, double maxTextSize, double overscaling, bool hasText, double maxAngleDegrees, int scanLimit)
    {
        var ratio = Extent / (512 * overscaling);
        var boxScale = ratio * maxTextSize / 24;
        var spacing = ratio * symbolSpacing;
        var length = shapedWidth * boxScale;
        if (spacing - length < spacing / 4) spacing = length + spacing / 4;
        var start = points[0];
        var continued = start.X == 0 || start.Y == 0 || start.X == Extent || start.Y == Extent;
        var offset = (continued ? spacing / 2 * overscaling : (shapedWidth / 2 + 48) * boxScale * overscaling) % spacing;
        var total = 0.0;
        for (var i = 1; i < points.Count; i++) total += Distance(points[i - 1], points[i]);
        var anchors = new List<Anchor>();
        var scanned = 0;
        var more = false;
        Sample(offset);
        if (anchors.Count == 0 && !continued && !more) Sample(total / 2);
        return new Part(points, anchors, more, Math.Min(scanned, scanLimit));

        void Sample(double first)
        {
            var next = first;
            var distance = 0.0;
            for (var segment = 0; segment < points.Count - 1; segment++)
            {
                var a = points[segment]; var b = points[segment + 1];
                var segmentLength = Distance(a, b);
                if (segmentLength == 0) continue;
                while (next < distance + segmentLength)
                {
                    if (scanned++ >= scanLimit) { more = true; return; }
                    var at = next; next += spacing;
                    var t = (at - distance) / segmentLength;
                    var x = a.X + (b.X - a.X) * t; var y = a.Y + (b.Y - a.Y) * t;
                    if (x < 0 || x >= Extent || y < 0 || y >= Extent || at - length / 2 < 0 || at + length / 2 > total) continue;
                    var rounded = Rounded(x, y);
                    if (hasText && !CheckAngle(points, rounded, segment, length, 14.4 * boxScale, maxAngleDegrees * Math.PI / 180)) continue;
                    anchors.Add(new Anchor(rounded, at, Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI));
                }
                distance += segmentLength;
            }
        }
    }

    private static bool CheckAngle(IReadOnlyList<TileLocalPoint> points, TileLocalPoint anchor,
        int segment, double length, double window, double maximum)
    {
        if (length == 0) return true;
        var p = anchor; var index = segment + 1; var distance = 0.0;
        while (distance > -length / 2)
        {
            if (--index < 0) return false;
            distance -= Distance(points[index], p); p = points[index];
        }
        distance += Distance(points[index], points[index + 1]); index++;
        var corners = new Queue<(double Distance, double Angle)>();
        var sum = 0.0;
        while (distance < length / 2)
        {
            if (index + 1 >= points.Count) return false;
            var a = points[index - 1]; var b = points[index]; var c = points[index + 1];
            var delta = Math.Atan2(a.Y - b.Y, a.X - b.X) - Math.Atan2(b.Y - c.Y, b.X - c.X);
            delta = Math.Abs(((delta + 3 * Math.PI) % (2 * Math.PI)) - Math.PI);
            corners.Enqueue((distance, delta)); sum += delta;
            while (distance - corners.Peek().Distance > window) sum -= corners.Dequeue().Angle;
            if (sum > maximum) return false;
            index++; distance += Distance(b, c);
        }
        return true;
    }
}
