using Mosaica.Core;

namespace Mosaica.Control;

internal enum MapOverlayKind { Marker = 0, Polyline = 1, Polygon = 2 }

public enum MapMarkerAnchor
{
    Center = 0, Top = 1, TopRight = 2, Right = 3, BottomRight = 4,
    Bottom = 5, BottomLeft = 6, Left = 7, TopLeft = 8,
}

public enum MapOverlayLineCap { Butt = 0, Round = 1, Square = 2 }
public enum MapOverlayLineJoin { Miter = 0, Round = 1, Bevel = 2 }

public readonly record struct MapOverlayColor(byte Red, byte Green, byte Blue, byte Alpha);

public abstract class MapOverlay
{
    private protected MapOverlay(string id, MapOverlayKind kind, bool isVisible, int zIndex)
    {
        Id = OverlayValidation.Id(id, nameof(id));
        Kind = kind;
        IsVisible = isVisible;
        ZIndex = zIndex;
    }

    public string Id { get; }
    internal MapOverlayKind Kind { get; }
    public bool IsVisible { get; }
    public int ZIndex { get; }
}

public sealed class MapMarker : MapOverlay
{
    public MapMarker(string id, LngLat position, MapOverlayColor fillColor,
        double diameter = 16, MapMarkerAnchor anchor = MapMarkerAnchor.Center,
        bool isVisible = true, int zIndex = 0,
        MapOverlayColor? strokeColor = null, double strokeWidth = 0)
        : this(id, position, fillColor, null, null, diameter, anchor, isVisible, zIndex, strokeColor, strokeWidth)
    { }

    public MapMarker(string id, LngLat position, MapOverlayColor fillColor,
        MapMarkerIcon? icon, MapMarkerText? text,
        double diameter = 16, MapMarkerAnchor anchor = MapMarkerAnchor.Center,
        bool isVisible = true, int zIndex = 0,
        MapOverlayColor? strokeColor = null, double strokeWidth = 0)
        : base(id, MapOverlayKind.Marker, isVisible, zIndex)
    {
        OverlayValidation.Position(position, nameof(position));
        OverlayValidation.Positive(diameter, 4096, nameof(diameter));
        OverlayValidation.Enum(anchor, nameof(anchor));
        OverlayValidation.OptionalStroke(strokeColor, strokeWidth, nameof(strokeColor), nameof(strokeWidth));
        Position = position;
        FillColor = fillColor;
        Diameter = diameter;
        Anchor = anchor;
        StrokeColor = strokeColor;
        StrokeWidth = strokeWidth;
        Icon = icon;
        Text = text;
    }

    public LngLat Position { get; }
    public MapMarkerAnchor Anchor { get; }
    public MapOverlayColor FillColor { get; }
    public MapOverlayColor? StrokeColor { get; }
    public double StrokeWidth { get; }
    public double Diameter { get; }
    public MapMarkerIcon? Icon { get; }
    public MapMarkerText? Text { get; }
}

public sealed class MapPolyline : MapOverlay
{
    public MapPolyline(string id, IReadOnlyList<LngLat> points,
        MapOverlayColor color, double width, double opacity = 1,
        MapOverlayLineJoin lineJoin = MapOverlayLineJoin.Round,
        MapOverlayLineCap lineCap = MapOverlayLineCap.Round,
        bool isVisible = true, int zIndex = 0)
        : base(id, MapOverlayKind.Polyline, isVisible, zIndex)
    {
        Points = OverlayValidation.Positions(points, 2, 65536, nameof(points));
        OverlayValidation.Positive(width, 512, nameof(width));
        OverlayValidation.Unit(opacity, nameof(opacity));
        OverlayValidation.Enum(lineJoin, nameof(lineJoin));
        OverlayValidation.Enum(lineCap, nameof(lineCap));
        Color = color;
        Width = width;
        Opacity = opacity;
        LineJoin = lineJoin;
        LineCap = lineCap;
    }

    public IReadOnlyList<LngLat> Points { get; }
    public MapOverlayColor Color { get; }
    public double Width { get; }
    public double Opacity { get; }
    public MapOverlayLineJoin LineJoin { get; }
    public MapOverlayLineCap LineCap { get; }
}

public sealed class MapPolygon : MapOverlay
{
    public MapPolygon(string id, IReadOnlyList<LngLat> exterior,
        IReadOnlyList<IReadOnlyList<LngLat>> holes,
        MapOverlayColor fillColor, double fillOpacity = 1,
        MapOverlayColor? outlineColor = null, double outlineWidth = 0,
        double outlineOpacity = 1,
        MapOverlayLineJoin outlineJoin = MapOverlayLineJoin.Round,
        bool isVisible = true, int zIndex = 0)
        : base(id, MapOverlayKind.Polygon, isVisible, zIndex)
    {
        Exterior = OverlayValidation.Positions(exterior, 3, 65536, nameof(exterior));
        ArgumentNullException.ThrowIfNull(holes);
        var holeCount = holes.Count;
        if (holeCount > 1024) throw new ArgumentOutOfRangeException(nameof(holes));
        var copied = new IReadOnlyList<LngLat>[holeCount];
        var total = Exterior.Count;
        for (var i = 0; i < copied.Length; i++)
        {
            var ring = holes[i] ?? throw new ArgumentException("A hole must not be null.", nameof(holes));
            copied[i] = OverlayValidation.Positions(ring, 3, 65536, nameof(holes));
            total = checked(total + copied[i].Count);
            if (total > 65536) throw new ArgumentOutOfRangeException(nameof(holes));
        }
        Holes = Array.AsReadOnly(copied);
        OverlayValidation.Unit(fillOpacity, nameof(fillOpacity));
        OverlayValidation.OptionalStroke(outlineColor, outlineWidth, nameof(outlineColor), nameof(outlineWidth));
        OverlayValidation.Unit(outlineOpacity, nameof(outlineOpacity));
        OverlayValidation.Enum(outlineJoin, nameof(outlineJoin));
        FillColor = fillColor;
        FillOpacity = fillOpacity;
        OutlineColor = outlineColor;
        OutlineWidth = outlineWidth;
        OutlineOpacity = outlineOpacity;
        OutlineJoin = outlineJoin;
    }

    public IReadOnlyList<LngLat> Exterior { get; }
    public IReadOnlyList<IReadOnlyList<LngLat>> Holes { get; }
    public MapOverlayColor FillColor { get; }
    public double FillOpacity { get; }
    public MapOverlayColor? OutlineColor { get; }
    public double OutlineWidth { get; }
    public double OutlineOpacity { get; }
    public MapOverlayLineJoin OutlineJoin { get; }
}

internal static class OverlayValidation
{
    internal const int MaximumOverlays = 4096;
    internal const int MaximumPositions = 65536;
    internal const int MaximumRings = 4096;

    internal static string Id(string? id, string paramName)
    {
        ArgumentNullException.ThrowIfNull(id, paramName);
        if (id.Length is < 1 or > 256 || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Overlay id must contain 1..256 UTF-16 code units and not be whitespace.", paramName);
        return id;
    }

    internal static void Position(LngLat value, string paramName)
    {
        if (!double.IsFinite(value.Longitude) || !double.IsFinite(value.Latitude)
            || value.Latitude < -WebMercator.MaxLatitudeDegrees || value.Latitude > WebMercator.MaxLatitudeDegrees)
            throw new ArgumentOutOfRangeException(paramName);
        try { _ = WebMercator.Project(value); }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException)
        { throw new ArgumentOutOfRangeException(paramName, ex.Message); }
    }

    internal static IReadOnlyList<LngLat> Positions(IReadOnlyList<LngLat>? values, int minimum, int maximum, string paramName)
    {
        ArgumentNullException.ThrowIfNull(values, paramName);
        var count = values.Count;
        if (count < minimum || count > maximum) throw new ArgumentOutOfRangeException(paramName);
        var copy = new LngLat[count];
        for (var i = 0; i < copy.Length; i++) { copy[i] = values[i]; Position(copy[i], paramName); }
        return Array.AsReadOnly(copy);
    }

    internal static void Positive(double value, double maximum, string paramName)
    {
        if (!double.IsFinite(value) || value <= 0 || value > maximum) throw new ArgumentOutOfRangeException(paramName);
    }

    internal static void Unit(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0 || value > 1) throw new ArgumentOutOfRangeException(paramName);
    }

    internal static void Enum<T>(T value, string paramName) where T : struct, Enum
    {
        if (!System.Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(paramName);
    }

    internal static void OptionalStroke(MapOverlayColor? color, double width, string colorName, string widthName)
    {
        if (color is null)
        {
            if (width != 0) throw new ArgumentException("A width requires a color.", colorName);
            return;
        }
        Positive(width, 512, widthName);
    }

    internal static IReadOnlyList<MapOverlay> Snapshot(IReadOnlyList<MapOverlay>? overlays, string paramName)
    {
        ArgumentNullException.ThrowIfNull(overlays, paramName);
        var count = overlays.Count;
        if (count > MaximumOverlays) throw new ArgumentOutOfRangeException(paramName);
        var copy = new MapOverlay[count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var points = 0;
        var rings = 0;
        for (var i = 0; i < copy.Length; i++)
        {
            var overlay = overlays[i] ?? throw new ArgumentException("An overlay must not be null.", paramName);
            if (!ids.Add(overlay.Id)) throw new ArgumentException("Overlay ids must be unique.", paramName);
            copy[i] = overlay;
            checked
            {
                points += overlay switch
                {
                    MapMarker => 1,
                    MapPolyline line => line.Points.Count,
                    MapPolygon polygon => polygon.Exterior.Count + polygon.Holes.Sum(ring => ring.Count),
                    _ => throw new ArgumentOutOfRangeException(paramName),
                };
                rings += overlay is MapPolygon polygonValue ? 1 + polygonValue.Holes.Count : 0;
            }
            if (points > MaximumPositions || rings > MaximumRings) throw new ArgumentOutOfRangeException(paramName);
        }
        return Array.AsReadOnly(copy);
    }
}
