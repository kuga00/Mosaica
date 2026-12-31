using System.Collections.ObjectModel;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;

namespace Mosaica.Style;

/// <summary>Source types supported by the validated minimal style subset.</summary>
internal enum StyleSourceType
{
    Vector = 0,
}

/// <summary>Layer types supported by the validated minimal style subset.</summary>
internal enum StyleLayerType
{
    Fill = 0,
    Line = 1,
    Symbol = 2,
    FillExtrusion = 3,
}

// These are deliberately internal: the public style surface keeps the
// original LinePaint shape, while render backends consume the validated
// values through the existing friend assembly boundary.
internal enum LineCap
{
    Butt = 0,
    Round,
    Square,
}

internal enum LineJoin
{
    Miter = 0,
    Bevel,
    Round,
}

/// <summary>Classifies an expression by the data on which it depends.</summary>
internal enum ExpressionClass
{
    Constant = 0,
    Camera,
    Data,
    Composite,
}

/// <summary>Describes all runtime inputs read by an expression.</summary>
[Flags]
internal enum StyleDependencies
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
internal readonly struct StyleColor : IEquatable<StyleColor>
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
internal sealed class StyleSourceDeclaration
{
    internal StyleSourceDeclaration(
        string id,
        SourceReferenceDescriptor reference,
        double minZoom,
        double maxZoom,
        GeoBounds bounds,
        string? attribution,
        bool hasExplicitMinZoom,
        bool hasExplicitMaxZoom,
        bool hasExplicitBounds)
    {
        Id = id;
        Type = StyleSourceType.Vector;
        Reference = reference;
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        Bounds = bounds;
        Attribution = attribution;
        HasExplicitMinZoom = hasExplicitMinZoom;
        HasExplicitMaxZoom = hasExplicitMaxZoom;
        HasExplicitBounds = hasExplicitBounds;
    }

    public string Id { get; }
    public StyleSourceType Type { get; }
    public SourceReferenceDescriptor Reference { get; }
    public double MinZoom { get; }
    public double MaxZoom { get; }
    public GeoBounds Bounds { get; }
    public string? Attribution { get; }
    public bool HasExplicitMinZoom { get; }
    public bool HasExplicitMaxZoom { get; }
    public bool HasExplicitBounds { get; }
}

/// <summary>Constant fill paint in the validated minimal style subset.</summary>
internal sealed class FillPaint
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
internal sealed class LinePaint
{
    internal LinePaint(
        StyleColor color,
        double opacity,
        double width,
        LineCap cap = LineCap.Butt,
        LineJoin join = LineJoin.Miter,
        IReadOnlyList<double>? dashArray = null,
        double offset = 0,
        double gapWidth = 0)
    {
        Color = color;
        Opacity = opacity;
        Width = width;
        Cap = cap;
        Join = join;
        DashArray = dashArray ?? Array.Empty<double>();
        Offset = offset;
        GapWidth = Math.Max(0, gapWidth);
    }

    public StyleColor Color { get; }
    public double Opacity { get; }
    public double Width { get; }

    internal LineCap Cap { get; }
    internal LineJoin Join { get; }
    internal IReadOnlyList<double> DashArray { get; }
    internal double Offset { get; }
    internal double GapWidth { get; }
}

/// <summary>A validated, immutable style layer.</summary>
internal sealed class CompiledLayer
{
    private readonly StyleValue<StyleColor>? _fillColor;
    private readonly StyleValue<double>? _fillOpacity;
    private readonly StyleValue<StyleColor>? _fillOutlineColor;
    private readonly StyleValue<StyleColor>? _lineColor;
    private readonly StyleValue<double>? _lineOpacity;
    private readonly StyleValue<double>? _lineWidth;
    private readonly StyleValue<double> _lineOffset;
    private readonly StyleValue<double> _lineGapWidth;
    private readonly StyleValue<LineCap>? _lineCap;
    private readonly StyleValue<LineJoin>? _lineJoin;
    private readonly StyleValue<IReadOnlyList<double>>? _lineDashArray;
    private readonly CompiledSymbolStyle? _symbol;
    private readonly CompiledFillExtrusionStyle? _fillExtrusion;
    private readonly double _displayMaxZoom;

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
        LinePaint? line,
        StyleValue<StyleColor>? fillColor,
        StyleValue<double>? fillOpacity,
        StyleValue<StyleColor>? fillOutlineColor,
        StyleValue<StyleColor>? lineColor,
        StyleValue<double>? lineOpacity,
        StyleValue<double>? lineWidth,
        StyleValue<LineCap>? lineCap,
        StyleValue<LineJoin>? lineJoin,
        StyleValue<IReadOnlyList<double>>? lineDashArray,
        CompiledSymbolStyle? symbol = null,
        int documentLayerIndex = -1,
        CompiledFillExtrusionStyle? fillExtrusion = null,
        StyleValue<double>? lineSortKey = null,
        double lineRoundLimit = 1.05,
        StyleValue<double>? lineOffset = null,
        StyleValue<double>? lineGapWidth = null)
    {
        Id = id;
        Type = type;
        SourceId = sourceId;
        SourceLayer = sourceLayer;
        MinZoom = minZoom;
        _displayMaxZoom = maxZoom;
        MaxZoom = double.IsPositiveInfinity(maxZoom) ? 24.0 : maxZoom;
        Visible = visible;
        Filter = filter;
        _fillColor = fillColor;
        _fillOpacity = fillOpacity;
        _fillOutlineColor = fillOutlineColor;
        _lineColor = lineColor;
        _lineOpacity = lineOpacity;
        _lineWidth = lineWidth;
        _lineOffset = lineOffset ?? StyleValue<double>.Constant(0);
        _lineGapWidth = lineGapWidth ?? StyleValue<double>.Constant(0);
        _lineCap = lineCap;
        _lineJoin = lineJoin;
        _lineDashArray = lineDashArray;
        LineSortKey = lineSortKey;
        LineRoundLimit = lineRoundLimit;
        _symbol = symbol;
        _fillExtrusion = fillExtrusion;
        DocumentLayerIndex = documentLayerIndex;
        var paintDependencies = StyleDependencies.None;
        paintDependencies |= fillColor?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillOpacity?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillOutlineColor?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= lineColor?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= lineOpacity?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= lineWidth?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= _lineOffset.Dependencies | _lineGapWidth.Dependencies;
        paintDependencies |= _lineCap?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= _lineJoin?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= _lineDashArray?.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillExtrusion?.Color.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillExtrusion?.Opacity.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillExtrusion?.Base.Dependencies ?? StyleDependencies.None;
        paintDependencies |= fillExtrusion?.Height.Dependencies ?? StyleDependencies.None;
        PaintDependencies = paintDependencies;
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
        FillPaint fill,
        int documentLayerIndex = -1) =>
        CreateFill(
            id,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            StyleValue<StyleColor>.Constant(fill.Color),
            StyleValue<double>.Constant(fill.Opacity),
            StyleValue<StyleColor>.Constant(fill.OutlineColor),
            documentLayerIndex);

    internal static CompiledLayer CreateFill(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        StyleValue<StyleColor> outlineColor,
        int documentLayerIndex = -1,
        string? fillPattern = null)
    {
        var fill = TryCreateConstantFill(color, opacity, outlineColor);
        return new CompiledLayer(
            id,
            StyleLayerType.Fill,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            fill,
            null,
            color,
            opacity,
            outlineColor,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            documentLayerIndex) { FillPattern = fillPattern };
    }

    internal string? FillPattern { get; private init; }

    internal static CompiledLayer CreateLine(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        LinePaint line,
        int documentLayerIndex = -1) =>
        CreateLine(
            id,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            StyleValue<StyleColor>.Constant(line.Color),
            StyleValue<double>.Constant(line.Opacity),
            StyleValue<double>.Constant(line.Width),
            line.Cap,
            line.Join,
            StyleValue<IReadOnlyList<double>>.Constant(line.DashArray),
            documentLayerIndex);

    internal static CompiledLayer CreateLine(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        StyleValue<double> width,
        int documentLayerIndex = -1) =>
        CreateLine(
            id,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            color,
            opacity,
            width,
            LineCap.Butt,
            LineJoin.Miter,
            StyleValue<IReadOnlyList<double>>.Constant(Array.Empty<double>()),
            documentLayerIndex);

    internal static CompiledLayer CreateLine(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        StyleValue<double> width,
        LineCap cap,
        LineJoin join,
        StyleValue<IReadOnlyList<double>> dashArray,
        int documentLayerIndex = -1,
        StyleValue<double>? sortKey = null,
        double roundLimit = 1.05,
        StyleValue<double>? offset = null,
        StyleValue<double>? gapWidth = null)
    {
        offset ??= StyleValue<double>.Constant(0);
        gapWidth ??= StyleValue<double>.Constant(0);
        var line = TryCreateConstantLine(color, opacity, width, cap, join, dashArray, offset, gapWidth);
        return new CompiledLayer(
            id,
            StyleLayerType.Line,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            null,
            line,
            null,
            null,
            null,
            color,
            opacity,
            width,
            StyleValue<LineCap>.Constant(cap),
            StyleValue<LineJoin>.Constant(join),
            dashArray,
            documentLayerIndex: documentLayerIndex,
            lineSortKey: sortKey,
            lineRoundLimit: roundLimit,
            lineOffset: offset,
            lineGapWidth: gapWidth);
    }

    internal static CompiledLayer CreateSymbol(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        CompiledSymbolStyle symbol,
        int documentLayerIndex = -1) =>
        new(
            id,
            StyleLayerType.Symbol,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            symbol,
            documentLayerIndex);

    internal static CompiledLayer CreateFillExtrusion(
        string id,
        string sourceId,
        string sourceLayer,
        double minZoom,
        double maxZoom,
        bool visible,
        CompiledFilter filter,
        CompiledFillExtrusionStyle extrusion,
        int documentLayerIndex = -1) =>
        new(
            id,
            StyleLayerType.FillExtrusion,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            fillExtrusion: extrusion,
            documentLayerIndex: documentLayerIndex);

    public string Id { get; }
    public StyleLayerType Type { get; }
    public string SourceId { get; }
    public string SourceLayer { get; }
    internal int DocumentLayerIndex { get; }
    public double MinZoom { get; }

    /// <summary>The declared maximum zoom, or the legacy value 24 when omitted. Use <see cref="IsVisibleAt"/> to check visibility.</summary>
    public double MaxZoom { get; }
    public bool Visible { get; }
    public CompiledFilter Filter { get; }
    public ExpressionClass PaintClass { get; }
    public StyleDependencies PaintDependencies { get; }
    public FillPaint? Fill { get; }
    public LinePaint? Line { get; }

    internal CompiledSymbolStyle? Symbol => _symbol;

    internal CompiledFillExtrusionStyle? FillExtrusion => _fillExtrusion;

    internal StyleDependencies SymbolDependencies => _symbol?.Dependencies ?? StyleDependencies.None;

    internal ExpressionClass SymbolClass => _symbol?.Class ?? ExpressionClass.Constant;

    internal bool ReferencesTextAsset => ReferencesAsset(_symbol?.TextField);

    internal bool ReferencesIconAsset => ReferencesAsset(_symbol?.IconImage);

    public bool IsVisibleAt(double zoom) => Visible && zoom >= MinZoom && zoom < _displayMaxZoom;

    /// <summary>Resolves a fill paint, including camera-dependent legacy stops.</summary>
    public EvaluationResult<FillPaint> EvaluateFill(StyleEvaluationContext context)
    {
        if (Type != StyleLayerType.Fill)
        {
            throw new InvalidOperationException("EvaluateFill can only be called for fill layers.");
        }

        var color = _fillColor!.Evaluate(context);
        if (!color.IsSuccess)
        {
            return EvaluationResult<FillPaint>.Failed(color.Failure);
        }

        var opacity = _fillOpacity!.Evaluate(context);
        if (!opacity.IsSuccess)
        {
            return EvaluationResult<FillPaint>.Failed(opacity.Failure);
        }

        var outline = _fillOutlineColor!.Evaluate(context);
        if (!outline.IsSuccess)
        {
            return EvaluationResult<FillPaint>.Failed(outline.Failure);
        }

        return EvaluationResult<FillPaint>.Success(new FillPaint(color.Value, opacity.Value, outline.Value));
    }

    /// <summary>Resolves a line paint, including camera-dependent legacy stops.</summary>
    public EvaluationResult<LinePaint> EvaluateLine(StyleEvaluationContext context)
    {
        if (Type != StyleLayerType.Line)
        {
            throw new InvalidOperationException("EvaluateLine can only be called for line layers.");
        }

        var color = _lineColor!.Evaluate(context);
        if (!color.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(color.Failure);
        }

        var opacity = _lineOpacity!.Evaluate(context);
        if (!opacity.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(opacity.Failure);
        }

        var width = _lineWidth!.Evaluate(context);
        if (!width.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(width.Failure);
        }

        var cap = _lineCap!.Evaluate(context);
        if (!cap.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(cap.Failure);
        }

        var join = _lineJoin!.Evaluate(context);
        if (!join.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(join.Failure);
        }

        var dashArray = _lineDashArray!.Evaluate(context);
        if (!dashArray.IsSuccess)
        {
            return EvaluationResult<LinePaint>.Failed(dashArray.Failure);
        }

        var offset = _lineOffset.Evaluate(context);
        var gap = _lineGapWidth.Evaluate(context);
        if (!offset.IsSuccess) return EvaluationResult<LinePaint>.Failed(offset.Failure);
        if (!gap.IsSuccess) return EvaluationResult<LinePaint>.Failed(gap.Failure);
        return EvaluationResult<LinePaint>.Success(
            new LinePaint(color.Value, opacity.Value, width.Value, cap.Value, join.Value, dashArray.Value, offset.Value, gap.Value));
    }

    internal EvaluatedSymbolStyle EvaluateSymbol(StyleEvaluationContext context)
    {
        if (Type != StyleLayerType.Symbol || _symbol is null)
        {
            throw new InvalidOperationException("EvaluateSymbol can only be called for symbol layers.");
        }

        return _symbol.Evaluate(context);
    }

    internal EvaluationResult<FillExtrusionPaint> EvaluateFillExtrusion(StyleEvaluationContext context)
    {
        if (Type != StyleLayerType.FillExtrusion || _fillExtrusion is null)
        {
            throw new InvalidOperationException("EvaluateFillExtrusion can only be called for fill-extrusion layers.");
        }

        var color = _fillExtrusion.Color.Evaluate(context);
        if (!color.IsSuccess)
        {
            return EvaluationResult<FillExtrusionPaint>.Failed(color.Failure);
        }

        var opacity = _fillExtrusion.Opacity.Evaluate(context);
        if (!opacity.IsSuccess)
        {
            return EvaluationResult<FillExtrusionPaint>.Failed(opacity.Failure);
        }

        return EvaluationResult<FillExtrusionPaint>.Success(new FillExtrusionPaint(color.Value, opacity.Value));
    }

    internal bool TryGetConstantFillColor(out StyleColor value) => TryGetConstant(_fillColor, out value);

    internal bool TryGetConstantFillOpacity(out double value) => TryGetConstant(_fillOpacity, out value);

    internal bool TryGetConstantFillOutlineColor(out StyleColor value) =>
        TryGetConstant(_fillOutlineColor, out value);

    internal bool TryGetConstantLineColor(out StyleColor value) => TryGetConstant(_lineColor, out value);

    internal bool TryGetConstantLineOpacity(out double value) => TryGetConstant(_lineOpacity, out value);

    internal bool TryGetConstantLineWidth(out double value) => TryGetConstant(_lineWidth, out value);
    internal bool TryGetConstantLineOffset(out double value) => TryGetConstant(_lineOffset, out value);
    internal bool TryGetConstantLineGapWidth(out double value) => TryGetConstant(_lineGapWidth, out value);

    internal StyleValue<double>? LineSortKey { get; }
    internal double LineRoundLimit { get; }

    internal bool TryGetConstantLineCap(out LineCap value) => TryGetConstant(_lineCap, out value);

    internal bool TryGetConstantLineJoin(out LineJoin value) => TryGetConstant(_lineJoin, out value);

    internal bool TryGetConstantLineDashArray(out IReadOnlyList<double> value) =>
        TryGetConstant(_lineDashArray, out value);

    internal bool TryGetConstantFillExtrusionColor(out StyleColor value) =>
        TryGetConstant(_fillExtrusion?.Color, out value);

    internal bool TryGetConstantFillExtrusionOpacity(out double value) =>
        TryGetConstant(_fillExtrusion?.Opacity, out value);

    /// <summary>Matches geometry plus filter for fill/line/fill-extrusion layers, and filter only for symbol layers.</summary>
    /// <remarks>Check <see cref="CompiledFilter.Dependencies"/> on <see cref="Filter"/> for <see cref="StyleDependencies.Zoom"/> before using this feature-only overload.</remarks>
    /// <exception cref="InvalidOperationException">The filter depends on zoom; this overload has no bucket zoom context.</exception>
    public bool Matches(DecodedFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return (Type == StyleLayerType.Symbol || MatchesGeometry(feature.Kind)) && Filter.Matches(feature);
    }

    // Preserve every geometry-compatible feature until a bucket zoom is known.
    internal bool MatchesForPreparation(DecodedFeature feature) =>
        (Type == StyleLayerType.Symbol || MatchesGeometry(feature.Kind))
        && (Filter.Dependencies.HasFlag(StyleDependencies.Zoom) || Filter.Matches(feature));

    private bool MatchesGeometry(MvtGeometryKind kind) => Type switch
    {
        StyleLayerType.Line => kind is MvtGeometryKind.LineString or MvtGeometryKind.Polygon,
        StyleLayerType.Fill or StyleLayerType.FillExtrusion => kind == MvtGeometryKind.Polygon,
        _ => false,
    };

    internal bool MatchesAtBucketZoom(DecodedFeature feature, double bucketZoom) => Filter.Matches(feature, bucketZoom);

    internal FeaturePaintValues? BindFeaturePaint(DecodedFeature feature) => PaintClass is not (ExpressionClass.Data or ExpressionClass.Composite)
        ? null : Type == StyleLayerType.Fill ? new(feature, _fillColor!, _fillOpacity!, outline: _fillOutlineColor)
        : Type == StyleLayerType.Line ? new(feature, _lineColor!, _lineOpacity!, _lineWidth,
            offset: _lineOffset, gapWidth: _lineGapWidth) : null;

    internal FillPaint EvaluateSharedFill(StyleEvaluationContext context) => new(
        Shared(_fillColor!, context, new StyleColor(0, 0, 0, 255)), Shared(_fillOpacity!, context, 1d),
        Shared(_fillOutlineColor!, context, new StyleColor(0, 0, 0, 255)));

    internal LinePaint EvaluateSharedLine(StyleEvaluationContext context) => new(
        Shared(_lineColor!, context, new StyleColor(0, 0, 0, 255)), Shared(_lineOpacity!, context, 1d),
        Shared(_lineWidth!, context, 1d), _lineCap!.Evaluate(context).Value, _lineJoin!.Evaluate(context).Value,
        _lineDashArray!.Evaluate(context).Value, Shared(_lineOffset, context, 0d), Shared(_lineGapWidth, context, 0d));

    private static T Shared<T>(StyleValue<T> value, StyleEvaluationContext context, T fallback) =>
        value.Class is ExpressionClass.Data or ExpressionClass.Composite ? fallback : value.Evaluate(context).Value;

    private static bool TryGetConstant<T>(StyleValue<T>? value, out T constant)
    {
        if (value is not null)
        {
            return value.TryGetConstant(out constant);
        }

        constant = default!;
        return false;
    }

    private static bool ReferencesAsset(StyleValue<string>? value) =>
        value is not null && (!value.TryGetConstant(out var constant) || !string.IsNullOrEmpty(constant));

    private static FillPaint? TryCreateConstantFill(
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        StyleValue<StyleColor> outline)
    {
        return color.TryGetConstant(out var colorValue)
            && opacity.TryGetConstant(out var opacityValue)
            && outline.TryGetConstant(out var outlineValue)
            ? new FillPaint(colorValue, opacityValue, outlineValue)
            : null;
    }

    private static LinePaint? TryCreateConstantLine(
        StyleValue<StyleColor> color,
        StyleValue<double> opacity,
        StyleValue<double> width,
        LineCap cap,
        LineJoin join,
        StyleValue<IReadOnlyList<double>> dashArray,
        StyleValue<double>? offset = null,
        StyleValue<double>? gapWidth = null)
    {
        offset ??= StyleValue<double>.Constant(0);
        gapWidth ??= StyleValue<double>.Constant(0);
        return color.TryGetConstant(out var colorValue)
            && opacity.TryGetConstant(out var opacityValue)
            && width.TryGetConstant(out var widthValue)
            && dashArray.TryGetConstant(out var dashValue)
            && offset.TryGetConstant(out var offsetValue) && gapWidth.TryGetConstant(out var gapValue)
            ? new LinePaint(colorValue, opacityValue, widthValue, cap, join, dashValue, offsetValue, gapValue)
            : null;
    }
}

/// <summary>An immutable style compiled from the validated minimal subset of MapLibre Style JSON.</summary>
internal sealed record CompiledBackground(string Id, int DocumentLayerIndex, double MinZoom, double MaxZoom,
    bool Visible, StyleValue<StyleColor> Color, StyleValue<double> Opacity)
{
    internal bool IsVisibleAt(double zoom) => Visible && zoom >= MinZoom && zoom < MaxZoom;
    internal BackgroundPaint Evaluate(double zoom)
    {
        var context = new StyleEvaluationContext(zoom, null);
        return new BackgroundPaint(Color.Evaluate(context).Value, Opacity.Evaluate(context).Value);
    }
}

internal readonly record struct BackgroundPaint(StyleColor Color, double Opacity)
{
    internal static StyleColor? GetOpaqueFill(IReadOnlyList<BackgroundPaint>? backgrounds)
    {
        if (backgrounds is null) return null;
        // The topmost visible paint must cover all lower layers by itself.
        for (var i = backgrounds.Count - 1; i >= 0; i--)
        {
            var background = backgrounds[i];
            var color = background.Color;
            // Match the effective alpha in SkiaBackgroundRenderer.Draw.
            var alpha = (byte)Math.Clamp(Math.Round(color.A * background.Opacity), 0, 255);
            if (alpha == 0) continue;
            return alpha == 255 ? new StyleColor(color.R, color.G, color.B, 255) : null;
        }
        return null;
    }
}

/// <summary>An immutable style compiled from the validated minimal subset of MapLibre Style JSON.</summary>
internal sealed class CompiledStyle
{
    private static long _nextRevision;

    internal CompiledStyle(
        IReadOnlyList<StyleSourceDeclaration> sources,
        IReadOnlyList<CompiledLayer> layers,
        IReadOnlyList<StyleDiagnostic> diagnostics,
        string? glyphs,
        string? sprite,
        IReadOnlyList<CompiledBackground>? backgrounds = null)
    {
        Revision = Interlocked.Increment(ref _nextRevision);
        Sources = sources;
        Layers = layers;
        Diagnostics = diagnostics;
        UnsupportedSources = Array.AsReadOnly(diagnostics.Where(d => d.UnsupportedSourceId is not null).ToArray());
        Glyphs = glyphs;
        Sprite = sprite;
        Backgrounds = backgrounds ?? Array.Empty<CompiledBackground>();
    }

    /// <summary>
    /// Gets a process-lifetime generation token. Overflow is outside the supported process lifetime.
    /// </summary>
    public long Revision { get; }

    public IReadOnlyList<StyleSourceDeclaration> Sources { get; }
    /// <summary>Gets supported source-backed layers; source-free backgrounds are stored separately internally.</summary>
    public IReadOnlyList<CompiledLayer> Layers { get; }
    internal IReadOnlyList<CompiledBackground> Backgrounds { get; }
    internal BackgroundPaint[] EvaluateBackgrounds(double zoom) => Backgrounds
        .Where(background => background.IsVisibleAt(zoom)).Select(background => background.Evaluate(zoom)).ToArray();
    public IReadOnlyList<StyleDiagnostic> Diagnostics { get; }
    internal IReadOnlyList<StyleDiagnostic> UnsupportedSources { get; }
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
