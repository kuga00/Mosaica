using Mosaica.Core;

namespace Mosaica.Control;

internal enum MapOverlayKind { Marker = 0, Polyline = 1, Polygon = 2 }

/// <summary>Selects the point on a marker that coincides with its geographic position.</summary>
public enum MapMarkerAnchor
{
    /// <summary>Center of the marker.</summary>
    Center = 0,
    /// <summary>Midpoint of the top edge.</summary>
    Top = 1,
    /// <summary>Top right corner.</summary>
    TopRight = 2,
    /// <summary>Midpoint of the right edge.</summary>
    Right = 3,
    /// <summary>Bottom right corner.</summary>
    BottomRight = 4,
    /// <summary>Midpoint of the bottom edge.</summary>
    Bottom = 5,
    /// <summary>Bottom left corner.</summary>
    BottomLeft = 6,
    /// <summary>Midpoint of the left edge.</summary>
    Left = 7,
    /// <summary>Top left corner.</summary>
    TopLeft = 8,
}

/// <summary>Shape drawn at each end of an open line.</summary>
public enum MapOverlayLineCap
{
    /// <summary>Stop at the endpoint.</summary>
    Butt = 0,
    /// <summary>Add a semicircle beyond the endpoint.</summary>
    Round = 1,
    /// <summary>Extend the stroke by half its width.</summary>
    Square = 2,
}
/// <summary>How adjoining stroke segments meet.</summary>
public enum MapOverlayLineJoin
{
    /// <summary>Extend the edges toward their intersection.</summary>
    Miter = 0,
    /// <summary>Round the corner.</summary>
    Round = 1,
    /// <summary>Cut the corner with a straight edge.</summary>
    Bevel = 2,
}

/// <summary>An RGBA color with byte components from 0 to 255.</summary>
/// <param name="Red">Red intensity.</param>
/// <param name="Green">Green intensity.</param>
/// <param name="Blue">Blue intensity.</param>
/// <param name="Alpha">Opacity, from transparent (0) to opaque (255).</param>
public readonly record struct MapOverlayColor(byte Red, byte Green, byte Blue, byte Alpha);

/// <summary>A geographic shape identified by a unique ID within a map.</summary>
public abstract class MapOverlay
{
    private protected MapOverlay(string id, MapOverlayKind kind, bool isVisible, int zIndex)
    {
        Id = OverlayValidation.Id(id, nameof(id));
        Kind = kind;
        IsVisible = isVisible;
        ZIndex = zIndex;
    }

    /// <summary>The case-sensitive key used to update or remove this overlay.</summary>
    public string Id { get; }
    internal MapOverlayKind Kind { get; }
    /// <summary>Whether the overlay is visible on the map.</summary>
    public bool IsVisible { get; }
    /// <summary>Drawing order. Higher values appear above lower values.</summary>
    public int ZIndex { get; }
}

/// <summary>A marker anchored to a geographic position, optionally with an icon and text.</summary>
public sealed class MapMarker : MapOverlay
{
    /// <summary>Creates a circular marker. To add a border, supply both a stroke color and a positive width.</summary>
    /// <param name="id">A unique, case-sensitive ID for the overlay.</param>
    /// <param name="position">The geographic position of the marker.</param>
    /// <param name="fillColor">The color of the circle.</param>
    /// <param name="diameter">The diameter of the circle in logical pixels, greater than 0 and at most 4096.</param>
    /// <param name="anchor">The point of the marker placed at <paramref name="position"/>.</param>
    /// <param name="isVisible">Whether the marker is shown.</param>
    /// <param name="zIndex">The drawing order; higher values are drawn above lower ones.</param>
    /// <param name="strokeColor">The border color, or null for no border. When it is set, <paramref name="strokeWidth"/> must be greater than 0.</param>
    /// <param name="strokeWidth">The border width in logical pixels, greater than 0 and at most 512 when <paramref name="strokeColor"/> is set, and 0 when it is null.</param>
    public MapMarker(string id, LngLat position, MapOverlayColor fillColor,
        double diameter = 16, MapMarkerAnchor anchor = MapMarkerAnchor.Center,
        bool isVisible = true, int zIndex = 0,
        MapOverlayColor? strokeColor = null, double strokeWidth = 0)
        : this(id, position, fillColor, null, null, diameter, anchor, isVisible, zIndex, strokeColor, strokeWidth)
    { }

    /// <summary>Creates a marker with optional PNG artwork and a single-line label. Pass null to omit either.</summary>
    /// <param name="id">A unique, case-sensitive ID for the overlay.</param>
    /// <param name="position">The geographic position of the marker.</param>
    /// <param name="fillColor">The color of the circle.</param>
    /// <param name="icon">A PNG image to draw, or null for none.</param>
    /// <param name="text">A one-line label, or null for none.</param>
    /// <param name="diameter">The diameter of the circle in logical pixels, greater than 0 and at most 4096.</param>
    /// <param name="anchor">The point of the marker placed at <paramref name="position"/>.</param>
    /// <param name="isVisible">Whether the marker is shown.</param>
    /// <param name="zIndex">The drawing order; higher values are drawn above lower ones.</param>
    /// <param name="strokeColor">The border color, or null for no border. When it is set, <paramref name="strokeWidth"/> must be greater than 0.</param>
    /// <param name="strokeWidth">The border width in logical pixels, greater than 0 and at most 512 when <paramref name="strokeColor"/> is set, and 0 when it is null.</param>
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

    /// <summary>Geographic location of the anchor.</summary>
    public LngLat Position { get; }
    /// <summary>Point on the marker aligned with its position.</summary>
    public MapMarkerAnchor Anchor { get; }
    /// <summary>Color of the marker body.</summary>
    public MapOverlayColor FillColor { get; }
    /// <summary>Border color, or null for no border.</summary>
    public MapOverlayColor? StrokeColor { get; }
    /// <summary>Border width in logical pixels, or zero without a border.</summary>
    public double StrokeWidth { get; }
    /// <summary>Diameter of the marker body in logical pixels (greater than zero, at most 4096).</summary>
    public double Diameter { get; }
    /// <summary>Optional image for this marker.</summary>
    public MapMarkerIcon? Icon { get; }
    /// <summary>Optional label for this marker.</summary>
    public MapMarkerText? Text { get; }
}

/// <summary>An open path connecting geographic points in order.</summary>
public sealed class MapPolyline : MapOverlay
{
    /// <summary>Copies 2 to 65,536 points into a line. Supply a positive width up to 512 logical pixels.</summary>
    /// <param name="id">A unique, case-sensitive ID for the overlay.</param>
    /// <param name="points">The points of the line in order, 2 to 65,536 of them.</param>
    /// <param name="color">The line color.</param>
    /// <param name="width">The line width in logical pixels, greater than 0 and at most 512.</param>
    /// <param name="opacity">The line opacity, from 0 to 1.</param>
    /// <param name="lineJoin">How segments meet at each point.</param>
    /// <param name="lineCap">The shape at both ends of the line.</param>
    /// <param name="isVisible">Whether the line is shown.</param>
    /// <param name="zIndex">The drawing order; higher values are drawn above lower ones.</param>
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

    /// <summary>Vertices in drawing order.</summary>
    public IReadOnlyList<LngLat> Points { get; }
    /// <summary>Stroke color.</summary>
    public MapOverlayColor Color { get; }
    /// <summary>Stroke width in logical pixels.</summary>
    public double Width { get; }
    /// <summary>Stroke opacity from 0 to 1.</summary>
    public double Opacity { get; }
    /// <summary>Shape of the joins between segments.</summary>
    public MapOverlayLineJoin LineJoin { get; }
    /// <summary>Shape at the two ends of the path.</summary>
    public MapOverlayLineCap LineCap { get; }
}

/// <summary>A filled region with an outer ring and optional holes.</summary>
public sealed class MapPolygon : MapOverlay
{
    /// <summary>Copies rings of at least three points each. Pass an empty list for no holes and a positive width for a colored outline.</summary>
    /// <param name="id">A unique, case-sensitive ID for the overlay.</param>
    /// <param name="exterior">The outer boundary, at least three points.</param>
    /// <param name="holes">Inner boundaries cut out of the fill, each at least three points, or an empty list. At most 1024 holes, and at most 65,536 points in the outer boundary and holes together.</param>
    /// <param name="fillColor">The fill color.</param>
    /// <param name="fillOpacity">The fill opacity, from 0 to 1.</param>
    /// <param name="outlineColor">The outline color, or null for no outline. When it is set, <paramref name="outlineWidth"/> must be greater than 0.</param>
    /// <param name="outlineWidth">The outline width in logical pixels, greater than 0 and at most 512 when <paramref name="outlineColor"/> is set, and 0 when it is null.</param>
    /// <param name="outlineOpacity">The outline opacity, from 0 to 1.</param>
    /// <param name="outlineJoin">How outline segments meet at each point.</param>
    /// <param name="isVisible">Whether the polygon is shown.</param>
    /// <param name="zIndex">The drawing order; higher values are drawn above lower ones.</param>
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

    /// <summary>Vertices of the outer boundary.</summary>
    public IReadOnlyList<LngLat> Exterior { get; }
    /// <summary>Interior rings excluded from the fill.</summary>
    public IReadOnlyList<IReadOnlyList<LngLat>> Holes { get; }
    /// <summary>Color of the filled region.</summary>
    public MapOverlayColor FillColor { get; }
    /// <summary>Fill opacity from 0 to 1.</summary>
    public double FillOpacity { get; }
    /// <summary>Boundary color, or null for no outline.</summary>
    public MapOverlayColor? OutlineColor { get; }
    /// <summary>Boundary width in logical pixels, or zero for no outline.</summary>
    public double OutlineWidth { get; }
    /// <summary>Boundary opacity from 0 to 1.</summary>
    public double OutlineOpacity { get; }
    /// <summary>How boundary segments meet at a vertex.</summary>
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
