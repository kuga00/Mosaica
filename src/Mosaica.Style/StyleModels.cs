using System.Collections.ObjectModel;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;

namespace Mosaica.Style;

/// <summary>Source types supported by the validated minimal style subset.</summary>
public enum StyleSourceType
{
    Vector = 0,
}

/// <summary>Layer types supported by the validated minimal style subset.</summary>
public enum StyleLayerType
{
    Fill = 0,
    Line = 1,
}

/// <summary>Classifies an expression by the data on which it depends.</summary>
public enum ExpressionClass
{
    Constant = 0,
    Camera,
    Data,
    Composite,
}

/// <summary>Describes all runtime inputs read by an expression.</summary>
[Flags]
public enum StyleDependencies
{
    None = 0,
    FeatureProperties = 1 << 0,
    FeatureId = 1 << 1,
    GeometryType = 1 << 2,
    FeatureState = 1 << 3,
    GlobalState = 1 << 4,
    Zoom = 1 << 5,
}

/// <summary>A backend-neutral RGBA color.</summary>
public readonly struct StyleColor : IEquatable<StyleColor>
{
    internal StyleColor(byte r, byte g, byte b, byte a)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }

    public byte R { get; }
    public byte G { get; }
    public byte B { get; }
    public byte A { get; }

    public bool Equals(StyleColor other) =>
        R == other.R && G == other.G && B == other.B && A == other.A;

    public override bool Equals(object? obj) => obj is StyleColor other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(R, G, B, A);

    public static bool operator ==(StyleColor left, StyleColor right) => left.Equals(right);

    public static bool operator !=(StyleColor left, StyleColor right) => !left.Equals(right);
}

/// <summary>A validated vector source declaration, not connected to a transport.</summary>
public sealed class StyleSourceDeclaration
{
    internal StyleSourceDeclaration(
        string id,
        string? url,
        IReadOnlyList<string> tiles,
        double minZoom,
        double maxZoom,
        GeoBounds bounds,
        string? attribution)
    {
        Id = id;
        Type = StyleSourceType.Vector;
        Url = url;
        Tiles = tiles;
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        Bounds = bounds;
        Attribution = attribution;
    }

    public string Id { get; }
    public StyleSourceType Type { get; }
    public string? Url { get; }
    public IReadOnlyList<string> Tiles { get; }
    public double MinZoom { get; }
    public double MaxZoom { get; }
    public GeoBounds Bounds { get; }
    public string? Attribution { get; }
}

/// <summary>Constant fill paint in the validated minimal style subset.</summary>
public sealed class FillPaint
{
    internal FillPaint(StyleColor color, double opacity, StyleColor outlineColor)
    {
        Color = color;
        Opacity = opacity;
        OutlineColor = outlineColor;
    }

    public StyleColor Color { get; }
    public double Opacity { get; }
    public StyleColor OutlineColor { get; }
}

/// <summary>Constant line paint in the validated minimal style subset.</summary>
public sealed class LinePaint
{
    internal LinePaint(StyleColor color, double opacity, double width)
    {
        Color = color;
        Opacity = opacity;
        Width = width;
    }

    public StyleColor Color { get; }
    public double Opacity { get; }
    public double Width { get; }
}

/// <summary>A validated, immutable style layer.</summary>
public sealed class CompiledLayer
{
    private CompiledLayer(
        string id,
        StyleLayerType type,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        FillPaint? fill,
        LinePaint? line)
    {
        Id = id;
        Type = type;
        SourceId = sourceId;
        SourceLayer = sourceLayer;
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        Visible = visible;
        Filter = filter;
        PaintDependencies = StyleDependencies.None;
        PaintClass = DependencyClassifier.Classify(PaintDependencies);
        Fill = fill;
        Line = line;
    }

    internal static CompiledLayer CreateFill(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        FillPaint fill) =>
        new(id, StyleLayerType.Fill, sourceId, sourceLayer, minZoom, maxZoom, visible, filter, fill, null);

    internal static CompiledLayer CreateLine(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        LinePaint line) =>
        new(id, StyleLayerType.Line, sourceId, sourceLayer, minZoom, maxZoom, visible, filter, null, line);

    public string Id { get; }
    public StyleLayerType Type { get; }
    public string SourceId { get; }
    public string SourceLayer { get; }
    public double MinZoom { get; }
    public double MaxZoom { get; }
    public bool Visible { get; }
    public CompiledFilter Filter { get; }
    public ExpressionClass PaintClass { get; }
    public StyleDependencies PaintDependencies { get; }
    public FillPaint? Fill { get; }
    public LinePaint? Line { get; }

    public bool IsVisibleAt(double zoom) => Visible && zoom >= MinZoom && zoom < MaxZoom;

    /// <summary>Matches both the layer geometry type and its filter.</summary>
    public bool Matches(DecodedFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        var geometryMatches = Type switch
        {
            StyleLayerType.Fill => feature.Kind == MvtGeometryKind.Polygon,
            StyleLayerType.Line => feature.Kind == MvtGeometryKind.LineString,
            _ => false,
        };

        return geometryMatches && Filter.Matches(feature);
    }
}

/// <summary>An immutable style compiled from the validated minimal subset of MapLibre Style JSON.</summary>
public sealed class CompiledStyle
{
    private static long _nextRevision;

    internal CompiledStyle(
        IReadOnlyList<StyleSourceDeclaration> sources,
        IReadOnlyList<CompiledLayer> layers,
        IReadOnlyList<StyleDiagnostic> diagnostics,
        string? glyphs,
        string? sprite)
    {
        Revision = Interlocked.Increment(ref _nextRevision);
        Sources = sources;
        Layers = layers;
        Diagnostics = diagnostics;
        Glyphs = glyphs;
        Sprite = sprite;
    }

    /// <summary>
    /// Gets a process-lifetime generation token. Overflow is outside the supported process lifetime.
    /// </summary>
    public long Revision { get; }

    public IReadOnlyList<StyleSourceDeclaration> Sources { get; }
    public IReadOnlyList<CompiledLayer> Layers { get; }
    public IReadOnlyList<StyleDiagnostic> Diagnostics { get; }
    public string? Glyphs { get; }
    public string? Sprite { get; }

    public IReadOnlyList<CompiledLayer> GetLayersFor(
        string sourceId,
        string sourceLayer,
        double zoom)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(sourceLayer);

        var matches = Layers
            .Where(layer =>
                string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal)
                && string.Equals(layer.SourceLayer, sourceLayer, StringComparison.Ordinal)
                && layer.IsVisibleAt(zoom))
            .ToArray();

        return new ReadOnlyCollection<CompiledLayer>(matches);
    }
}

internal static class DependencyClassifier
{
    private const StyleDependencies FeatureDependencies =
        StyleDependencies.FeatureProperties
        | StyleDependencies.FeatureId
        | StyleDependencies.GeometryType
        | StyleDependencies.FeatureState
        | StyleDependencies.GlobalState;

    internal static ExpressionClass Classify(StyleDependencies dependencies)
    {
        var zoom = (dependencies & StyleDependencies.Zoom) != 0;
        var feature = (dependencies & FeatureDependencies) != 0;

        return (zoom, feature) switch
        {
            (true, true) => ExpressionClass.Composite,
            (true, false) => ExpressionClass.Camera,
            (false, true) => ExpressionClass.Data,
            _ => ExpressionClass.Constant,
        };
    }
}
