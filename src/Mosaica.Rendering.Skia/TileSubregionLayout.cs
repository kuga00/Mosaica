using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// Generation coordinates are anchored at the parent tile, never at a camera phase.
// This is not a complete cache key or a fractional presentation/sampling contract.
internal sealed class TileSubregionLayout
{
    internal const int Gutter = 2;
    internal double Zoom { get; }
    internal int DataZoom { get; }
    internal double DeviceScale { get; }
    internal int Column { get; }
    internal int Row { get; }
    internal int Divisions { get; }
    internal double LogicalSide { get; }
    internal double PhysicalSide { get; }
    internal double ExactLeft => Column * PhysicalSide;
    internal double ExactTop => Row * PhysicalSide;
    internal long Left { get; }
    internal long Top { get; }
    internal long Right { get; }
    internal long Bottom { get; }
    internal int PixelWidth { get; }
    internal int PixelHeight { get; }
    internal long PixelBytes => (long)PixelWidth * PixelHeight * 4;
    internal SKRect SourceCore => new(Gutter, Gutter, PixelWidth - Gutter, PixelHeight - Gutter);
    internal TileLocalPoint CenterLocal { get; }
    internal SizeD LogicalBacking => new(LogicalExtent(PixelWidth), LogicalExtent(PixelHeight));

    internal double LogicalExtent(int pixels)
    {
        var logical = pixels / DeviceScale;
        // BeginFrame rounds logical * DPI upward. Division followed by multiplication
        // can land just above the known backing (900 / 1.75 * 1.75, for example).
        // Adjust only that representation, leaving physical ownership and gutters intact.
        while (logical * DeviceScale > pixels)
            logical = Math.BitDecrement(logical);
        return logical;
    }

    internal TileSubregionLayout(double zoom, int dataZoom, double deviceScale, int column, int row)
    {
        var (divisions, scale, logical, physical) = MeasureGrid(zoom, dataZoom, deviceScale);
        if (column < 0 || column >= divisions) throw new ArgumentOutOfRangeException(nameof(column));
        if (row < 0 || row >= divisions) throw new ArgumentOutOfRangeException(nameof(row));
        static long Edge(int id, double side) => checked((long)Math.Ceiling(id * side - .5));
        var left = Edge(column, physical);
        var right = Edge(column + 1, physical);
        var top = Edge(row, physical);
        var bottom = Edge(row + 1, physical);
        var width = checked((int)(right - left) + 2 * Gutter);
        var height = checked((int)(bottom - top) + 2 * Gutter);
        if (width <= 2 * Gutter || height <= 2 * Gutter || width > 4000 || height > 4000)
            throw new ArgumentOutOfRangeException(nameof(deviceScale), "Subregion backing exceeds supported pixel bounds.");
        Zoom = zoom; DataZoom = dataZoom; DeviceScale = deviceScale;
        Column = column; Row = row; Divisions = divisions;
        LogicalSide = logical; PhysicalSide = physical;
        Left = left; Right = right; Top = top; Bottom = bottom;
        PixelWidth = width; PixelHeight = height;
        CenterLocal = new TileLocalPoint(
            (left - Gutter + width / 2.0) / (scale * deviceScale),
            (top - Gutter + height / 2.0) / (scale * deviceScale));
    }

    // Grid validity is independent of whether any particular rounded backing fits.
    internal static (int Divisions, double Scale, double Logical, double Physical) MeasureGrid(
        double zoom, int dataZoom, double deviceScale)
    {
        if (!double.IsFinite(zoom) || zoom < 0 || zoom > 30 || dataZoom < 0 || dataZoom > 30 || zoom < dataZoom)
            throw new ArgumentOutOfRangeException(nameof(zoom));
        if (!double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(deviceScale));
        var divisions = 1 << ((int)Math.Floor(zoom) - dataZoom);
        var scale = Math.Pow(2, zoom - dataZoom);
        var logical = 512 * scale / divisions;
        var physical = logical * deviceScale;
        if (!double.IsFinite(physical) || physical < 1 || physical > 4000)
            throw new ArgumentOutOfRangeException(nameof(deviceScale));
        return (divisions, scale, logical, physical);
    }
}
