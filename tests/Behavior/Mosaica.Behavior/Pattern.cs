namespace Mosaica.Behavior;

/// <summary>
/// A synthetic map whose place, zoom and tile level can be read from its pixels. The world is divided into
/// square cells, 128 pixels wide at zoom 10. Each cell holds one colored square: red and green number the
/// cell's column and row (repeating every 32 cells), and blue tells the zoom level of the tile that drew it
/// and which of two styles it belongs to.
/// </summary>
internal static class Pattern
{
    internal const int MinimumLevel = 7, MaximumLevel = 12;
    internal const int Repeat = 32;
    private const double CellsPerWorld = 1 << MaximumLevel;
    private const double Inset = 1.0 / 8; // The gap between a cell's border and its square.
    internal const string CreditLink = "https://credits.invalid/synthetic";

    internal static string Style(string tiles, int style) => $$"""
        {
          "version": 8,
          "sources": { "cells": { "type": "vector", "tiles": ["{{tiles}}"], "minzoom": {{MinimumLevel}}, "maxzoom": {{MaximumLevel}},
            "attribution": "<a href=\"{{CreditLink}}\">Synthetic map</a>" } },
          "layers": [
            { "id": "background", "type": "background", "paint": { "background-color": "{{(style == 0 ? "#f0ece0" : "#e0ecf0")}}" } },
            { "id": "cells", "type": "fill", "source": "cells", "source-layer": "cells", "paint": { "fill-color": ["get", "color"] } }
          ]
        }
        """;

    /// <summary>A position in cells from the world's top left corner.</summary>
    internal static Cell FromLocation(double longitude, double latitude) => new(
        (longitude + 180) / 360 * CellsPerWorld,
        (1 - Math.Asinh(Math.Tan(latitude * Math.PI / 180)) / Math.PI) / 2 * CellsPerWorld);

    internal static (double Longitude, double Latitude) ToLocation(Cell cell) => (
        cell.X / CellsPerWorld * 360 - 180,
        Math.Atan(Math.Sinh(Math.PI * (1 - 2 * cell.Y / CellsPerWorld))) * 180 / Math.PI);

    /// <summary>Screen pixels per cell.</summary>
    internal static double Scale(double zoom) => 512 * Math.Pow(2, zoom) / CellsPerWorld;

    /// <summary>A vector tile with the cells it covers.</summary>
    internal static byte[] Tile(int style, int level, int x, int y)
    {
        int count = 1 << (MaximumLevel - level), size = 4096 / count, inset = (int)(size * Inset);
        var layer = new ProtoWriter();
        layer.Bytes(1, "cells"u8);
        var values = new ProtoWriter();
        for (var index = 0; index < count * count; index++)
        {
            int column = index % count, row = index / count;
            int left = column * size + inset, top = row * size + inset, side = size - 2 * inset;
            var tags = new ProtoWriter();
            tags.Varint(0);
            tags.Varint(index);
            var geometry = new ProtoWriter();
            foreach (var value in (int[])[9, ZigZag(left), ZigZag(top), 26, ZigZag(side), 0, 0, ZigZag(side), ZigZag(-side), 0, 15])
                geometry.Varint(value);
            var feature = new ProtoWriter();
            feature.Bytes(2, tags.Written);
            feature.Number(3, 3);
            feature.Bytes(4, geometry.Written);
            layer.Bytes(2, feature.Written);
            var color = $"#{(x * count + column) % Repeat * 8:x2}{(y * count + row) % Repeat * 8:x2}{32 + 16 * (level - MinimumLevel) + 8 * style:x2}";
            var text = new ProtoWriter();
            text.Bytes(1, System.Text.Encoding.ASCII.GetBytes(color));
            values.Bytes(4, text.Written);
        }
        layer.Bytes(3, "color"u8);
        layer.Raw(values.Written);
        layer.Number(5, 4096);
        layer.Number(15, 2);
        var tile = new ProtoWriter();
        tile.Bytes(3, layer.Written);
        return tile.Written.ToArray();

        static int ZigZag(int value) => (value << 1) ^ (value >> 31);
    }

    private enum Kind : byte { Other, Background, Cell }

    private readonly record struct Ink(Kind Kind, int Column = 0, int Row = 0, int Level = 0, int Style = 0);

    private static Ink Decode(int pixel)
    {
        int red = pixel >> 16 & 255, green = pixel >> 8 & 255, blue = pixel & 255;
        if (Near(red, 240) && Near(green, 236) && Near(blue, 224) || Near(red, 224) && Near(green, 236) && Near(blue, 240))
            return new(Kind.Background);
        int kind = (blue - 32 + 4) >> 3, column = (red + 4) >> 3, row = (green + 4) >> 3;
        return kind >= 0 && kind < 2 * (MaximumLevel - MinimumLevel + 1) && column < Repeat && row < Repeat
            && Near(blue, 32 + 8 * kind) && Near(red, column * 8) && Near(green, row * 8)
            ? new(Kind.Cell, column, row, kind / 2 + MinimumLevel, kind % 2) : default;

        static bool Near(int value, int expected) => Math.Abs(value - expected) <= 2;
    }

    private sealed class Box
    {
        internal int Left = int.MaxValue, Top = int.MaxValue, Right, Bottom, Pixels;
    }

    /// <summary>Reads the map in an area of the screen, or returns null when no place can be read from it.</summary>
    /// <param name="pointer">Where the pointer is. It is part of the image and hides the map there.</param>
    internal static Picture? Read(Frame frame, Area area, (int X, int Y) pointer)
    {
        const int margin = 2; // Skips the blended pixels along the borders of a square.
        var boxes = new Dictionary<(int Column, int Row), Box>();
        for (var y = area.Top + margin; y < area.Bottom - margin; y++)
        {
            for (var x = area.Left + margin; x < area.Right - margin; x++)
            {
                var pixel = frame[x, y];
                if (pixel != frame[x - margin, y] || pixel != frame[x + margin, y]
                    || pixel != frame[x, y - margin] || pixel != frame[x, y + margin]) continue;
                var ink = Decode(pixel);
                if (ink.Kind != Kind.Cell) continue;
                if (!boxes.TryGetValue((ink.Column, ink.Row), out var box)) boxes.Add((ink.Column, ink.Row), box = new());
                box.Left = Math.Min(box.Left, x - margin);
                box.Right = Math.Max(box.Right, x + margin + 1);
                box.Top = Math.Min(box.Top, y - margin);
                box.Bottom = Math.Max(box.Bottom, y + margin + 1);
                box.Pixels++;
            }
        }
        foreach (var speck in boxes.Where(box => box.Value.Pixels < 16).Select(box => box.Key).ToArray()) boxes.Remove(speck);
        if (boxes.Count == 0) return null;

        // Count columns and rows from the first visible one, because their numbers repeat.
        var firstColumn = boxes.MinBy(box => box.Value.Left).Key.Column;
        var firstRow = boxes.MinBy(box => box.Value.Top).Key.Row;
        var horizontal = new Axis();
        var vertical = new Axis();
        foreach (var ((column, row), box) in boxes)
        {
            var (u, v) = (firstColumn + Wrap(column - firstColumn), firstRow + Wrap(row - firstRow));
            // A border at the edge of the area is where the view ends, not where the square ends.
            if (box.Left > area.Left + 1) horizontal.Add(u + Inset, box.Left);
            if (box.Right < area.Right - 1) horizontal.Add(u + 1 - Inset, box.Right);
            if (box.Top > area.Top + 1) vertical.Add(v + Inset, box.Top);
            if (box.Bottom < area.Bottom - 1) vertical.Add(v + 1 - Inset, box.Bottom);
        }
        // The edge of an old picture can cut squares, so take the scale and place that most borders agree with.
        double scale = 0, left = 0, top = 0;
        var most = 0;
        foreach (var candidate in horizontal.Scales().Concat(vertical.Scales()).Where(value => value >= 8).Distinct())
        {
            var (x, countX) = horizontal.Place(candidate);
            var (y, countY) = vertical.Place(candidate);
            if (countX + countY <= most) continue;
            (most, scale, left, top) = (countX + countY, candidate, x, y);
        }
        if (most == 0) return null;
        (scale, left, top) = Refine(horizontal, vertical, scale, left, top);

        // Look for every square that this place and zoom should show.
        int expected = 0, background = 0;
        var missing = new List<Cell>();
        var drawn = 0;
        var levels = new SortedSet<int>();
        var styles = new SortedSet<int>();
        for (var v = Math.Floor((area.Top - top) / scale); v * scale + top < area.Bottom; v++)
        {
            for (var u = Math.Floor((area.Left - left) / scale); u * scale + left < area.Right; u++)
            {
                foreach (var (du, dv) in ((double, double)[])[(.3, .3), (.7, .3), (.3, .7), (.7, .7)])
                {
                    int x = (int)((u + du) * scale + left), y = (int)((v + dv) * scale + top);
                    if (x < area.Left || x >= area.Right || y < area.Top || y >= area.Bottom) continue;
                    if (Math.Abs(x - pointer.X) < 24 && Math.Abs(y - pointer.Y) < 24) continue;
                    expected++;
                    var ink = Decode(frame[x, y]);
                    if (ink.Kind == Kind.Background) background++;
                    else if (ink.Kind == Kind.Cell && ink.Column == Wrap(u) && ink.Row == Wrap(v))
                    {
                        drawn++;
                        levels.Add(ink.Level);
                        styles.Add(ink.Style);
                        continue;
                    }
                    missing.Add(new(u + du, v + dv));
                }
            }
        }
        return new(left, top, scale, most / (double)(horizontal.Count + vertical.Count), drawn / (double)expected,
            background / (double)expected, [.. levels], [.. styles], [.. missing], area);
    }

    internal const int MarkerInk = 0xFF00FF, LineInk = 0x00FFFF, TextInk = 0xFF0000;

    /// <summary>Finds what is drawn in one exact color, or returns null.</summary>
    internal static Shape? Find(Frame frame, Area area, int ink)
    {
        var box = new Box();
        for (var y = area.Top; y < area.Bottom; y++)
        {
            for (var x = area.Left; x < area.Right; x++)
            {
                if (frame[x, y] != ink) continue;
                (box.Left, box.Right) = (Math.Min(box.Left, x), Math.Max(box.Right, x + 1));
                (box.Top, box.Bottom) = (Math.Min(box.Top, y), Math.Max(box.Bottom, y + 1));
            }
        }
        return box.Right == 0 ? null : new((box.Left + box.Right) / 2.0, (box.Top + box.Bottom) / 2.0, box.Right - box.Left, box.Bottom - box.Top);
    }

    /// <summary>The share of an area that shows neither the background nor a square.</summary>
    internal static double Covered(Frame frame, Area area)
    {
        var other = 0;
        for (var y = area.Top; y < area.Bottom; y++)
            for (var x = area.Left; x < area.Right; x++)
                if (Decode(frame[x, y]).Kind == Kind.Other) other++;
        return other / (double)((area.Right - area.Left) * (area.Bottom - area.Top));
    }

    private static int Wrap(double value) => (int)(((value % Repeat) + Repeat) % Repeat);

    /// <summary>Least squares for one scale and two origins, over the borders that agree with the first guess.</summary>
    private static (double Scale, double Left, double Top) Refine(Axis horizontal, Axis vertical, double scale, double left, double top)
    {
        var (x, y) = (horizontal.Near(scale, left), vertical.Near(scale, top));
        if (x.Length == 0 || y.Length == 0) return (scale, left, top);
        double cellX = x.Average(point => point.Cell), pixelX = x.Average(point => point.Pixel);
        double cellY = y.Average(point => point.Cell), pixelY = y.Average(point => point.Pixel);
        var spread = x.Sum(point => Math.Pow(point.Cell - cellX, 2)) + y.Sum(point => Math.Pow(point.Cell - cellY, 2));
        var slope = (x.Sum(point => (point.Cell - cellX) * (point.Pixel - pixelX))
            + y.Sum(point => (point.Cell - cellY) * (point.Pixel - pixelY))) / spread;
        return (slope, pixelX - slope * cellX, pixelY - slope * cellY);
    }

    /// <summary>The borders of squares along one direction: where each is in cells, and where it is drawn.</summary>
    private sealed class Axis
    {
        private const double Tolerance = 2.5;
        private readonly Dictionary<(double Cell, int Pixel), int> _points = [];

        internal int Count => _points.Values.Sum();

        internal void Add(double cell, int pixel) => _points[(cell, pixel)] = _points.GetValueOrDefault((cell, pixel)) + 1;

        internal IEnumerable<double> Scales() =>
            from first in _points.Keys
            from second in _points.Keys
            where second.Cell > first.Cell
            select (second.Pixel - first.Pixel) / (second.Cell - first.Cell);

        /// <summary>The origin that most borders agree with, and how many do.</summary>
        internal (double Origin, int Count) Place(double scale) => _points.Keys
            .Select(point => point.Pixel - scale * point.Cell)
            .Select(origin => (origin, _points.Where(point => Agrees(point.Key, scale, origin)).Sum(point => point.Value)))
            .DefaultIfEmpty().MaxBy(place => place.Item2);

        internal (double Cell, int Pixel)[] Near(double scale, double origin) =>
            [.. _points.Keys.Where(point => Agrees(point, scale, origin))];

        private static bool Agrees((double Cell, int Pixel) point, double scale, double origin) =>
            Math.Abs(scale * point.Cell + origin - point.Pixel) <= Tolerance;
    }

    private sealed class ProtoWriter
    {
        private readonly MemoryStream _stream = new();

        internal ReadOnlySpan<byte> Written => _stream.GetBuffer().AsSpan(0, (int)_stream.Length);

        internal void Varint(int value)
        {
            var rest = (uint)value;
            for (; rest >= 128; rest >>= 7) _stream.WriteByte((byte)(rest | 128));
            _stream.WriteByte((byte)rest);
        }

        internal void Number(int field, int value)
        {
            Varint(field << 3);
            Varint(value);
        }

        internal void Bytes(int field, ReadOnlySpan<byte> value)
        {
            Varint(field << 3 | 2);
            Varint(value.Length);
            _stream.Write(value);
        }

        internal void Raw(ReadOnlySpan<byte> value) => _stream.Write(value);
    }
}

internal readonly record struct Cell(double X, double Y);

/// <summary>The middle and the size of something on the screen.</summary>
internal sealed record Shape(double X, double Y, int Width, int Height);

internal readonly record struct Area(int Left, int Top, int Right, int Bottom);

/// <summary>What one screen image shows of the map.</summary>
/// <param name="Left">Where the left border of the world is on the screen, give or take whole repeats of the pattern.</param>
/// <param name="Top">The same for the top border.</param>
/// <param name="Scale">Pixels per cell.</param>
/// <param name="Agreement">The share of the visible square borders that fit this place and zoom.</param>
/// <param name="Coverage">The share of the squares in view that are drawn.</param>
/// <param name="Background">The share of the squares in view that show the background color instead.</param>
/// <param name="Levels">The zoom levels of the tiles that are visible.</param>
/// <param name="Styles">The styles that are visible, 0 or 1.</param>
/// <param name="Missing">Where squares should be in view and are not.</param>
/// <param name="Area">The part of the screen that was read.</param>
internal sealed record Picture(double Left, double Top, double Scale, double Agreement, double Coverage, double Background,
    int[] Levels, int[] Styles, Cell[] Missing, Area Area)
{
    internal double Zoom => Math.Log2(Scale / Pattern.Scale(0));

    /// <summary>The map position drawn at a point on the screen, give or take whole repeats of the pattern.</summary>
    internal Cell CellAt(double x, double y) => new((x - Left) / Scale, (y - Top) / Scale);

    /// <summary>How many pixels further right than in an earlier picture of the same zoom the map is drawn.</summary>
    internal double MovedRightSince(Picture earlier) => Math.IEEERemainder((Left - earlier.Left) / Scale, Pattern.Repeat) * Scale;

    /// <summary>The distance in pixels between where a map position is drawn and a point on the screen.</summary>
    internal double Distance(Cell cell, double x, double y) => Math.Max(
        Math.Abs(Math.IEEERemainder(cell.X - (x - Left) / Scale, Pattern.Repeat)),
        Math.Abs(Math.IEEERemainder(cell.Y - (y - Top) / Scale, Pattern.Repeat))) * Scale;

    /// <summary>Whether a map position is drawn at a point on the screen at this zoom, whatever tiles the picture is made of.</summary>
    internal bool Shows(Cell cell, double x, double y, double zoom, double tolerance = 2) =>
        Agreement >= .7 && Math.Abs(Zoom - zoom) < .02 && Distance(cell, x, y) <= tolerance;

    /// <summary>Whether every square that an earlier picture showed and that is still in view is drawn, wherever and however large.</summary>
    internal bool Keeps(Picture earlier)
    {
        var (from, to) = (earlier.CellAt(earlier.Area.Left, earlier.Area.Top), earlier.CellAt(earlier.Area.Right, earlier.Area.Bottom));
        var (middle, width, height) = (new Cell((from.X + to.X) / 2, (from.Y + to.Y) / 2), to.X - from.X, to.Y - from.Y);
        return !Missing.Any(cell => Apart(cell, middle) is var (x, y) && x < width / 2 - .05 && y < height / 2 - .05
            && !earlier.Missing.Any(hole => Apart(cell, hole) is { X: < .5, Y: < .5 }));

        static Cell Apart(Cell one, Cell other) => new(
            Math.Abs(Math.IEEERemainder(one.X - other.X, Pattern.Repeat)), Math.Abs(Math.IEEERemainder(one.Y - other.Y, Pattern.Repeat)));
    }

    public override string ToString() => FormattableString.Invariant(
        $"zoom {Zoom:F2}, cell ({-Left / Scale:F2}, {-Top / Scale:F2}) at the screen origin, {Coverage:P0} drawn, {Background:P0} background, tile levels [{string.Join(',', Levels)}], {Agreement:P0} agreement");
}
