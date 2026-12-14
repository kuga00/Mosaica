using System.Collections.ObjectModel;

namespace Mosaica.Style;

internal enum SymbolPlacement
{
    Point = 0,
    Line,
    LineCenter,
}

internal enum SymbolRotationAlignment
{
    Auto = 0,
    Map,
    Viewport,
}

internal enum SymbolJustify
{
    Auto = 0,
    Left,
    Center,
    Right,
}

internal enum SymbolAnchor
{
    Center = 0,
    Top,
    Bottom,
    Left,
    Right,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

internal enum SymbolTransform
{
    None = 0,
    Uppercase,
    Lowercase,
}

internal enum SymbolZOrder
{
    Auto = 0,
    ViewportY,
    Source,
}

/// <summary>Immutable typed layout and paint values for a symbol layer.</summary>
internal sealed class CompiledSymbolStyle
{
    internal CompiledSymbolStyle(
        StyleValue<SymbolPlacement> placement,
        StyleValue<double> spacing,
        StyleValue<bool> avoidEdges,
        StyleValue<double?> sortKey,
        StyleValue<SymbolZOrder> zOrder,
        StyleValue<string> textField,
        StyleValue<IReadOnlyList<string>> textFont,
        StyleValue<double> textSize,
        StyleValue<double> textMaxWidth,
        StyleValue<double> textLineHeight,
        StyleValue<double> textLetterSpacing,
        StyleValue<SymbolJustify> textJustify,
        StyleValue<SymbolAnchor> textAnchor,
        StyleValue<IReadOnlyList<double>> textOffset,
        StyleValue<double> textRotate,
        StyleValue<double> textMaxAngle,
        StyleValue<bool> textKeepUpright,
        StyleValue<double> textPadding,
        StyleValue<SymbolRotationAlignment> textRotationAlignment,
        StyleValue<SymbolTransform> textTransform,
        StyleValue<bool> textAllowOverlap,
        StyleValue<bool> textIgnorePlacement,
        StyleValue<bool> textOptional,
        StyleValue<string> iconImage,
        StyleValue<double> iconSize,
        StyleValue<double> iconRotate,
        StyleValue<bool> iconKeepUpright,
        StyleValue<SymbolAnchor> iconAnchor,
        StyleValue<IReadOnlyList<double>> iconOffset,
        StyleValue<double> iconPadding,
        StyleValue<SymbolRotationAlignment> iconRotationAlignment,
        StyleValue<bool> iconAllowOverlap,
        StyleValue<bool> iconIgnorePlacement,
        StyleValue<bool> iconOptional,
        StyleValue<StyleColor> textColor,
        StyleValue<double> textOpacity,
        StyleValue<StyleColor> textHaloColor,
        StyleValue<double> textHaloWidth,
        StyleValue<double> textHaloBlur,
        StyleValue<double> iconOpacity,
        IReadOnlyList<SymbolAnchor>? textVariableAnchors = null,
        double textRadialOffset = 0,
        bool verticalPointText = false,
        bool verticalLineText = false,
        bool hasRadialOffset = false,
        IReadOnlyList<(double Zoom, IReadOnlyList<SymbolAnchor> Anchors)>? anchorStops = null)
    {
        Placement = placement;
        Spacing = spacing;
        AvoidEdges = avoidEdges;
        SortKey = sortKey;
        ZOrder = zOrder;
        TextField = textField;
        TextFont = SnapshotStyleValue(textFont);
        TextSize = textSize;
        TextMaxWidth = textMaxWidth;
        TextLineHeight = textLineHeight;
        TextLetterSpacing = textLetterSpacing;
        TextJustify = textJustify;
        TextAnchor = textAnchor;
        TextVariableAnchors = Array.AsReadOnly((textVariableAnchors ?? []).ToArray());
        TextRadialOffset = textRadialOffset;
        HasRadialOffset = hasRadialOffset || textRadialOffset != 0;
        _anchorStops = (anchorStops ?? []).Select(stop =>
            (stop.Zoom, (IReadOnlyList<SymbolAnchor>)Array.AsReadOnly(stop.Anchors.ToArray()))).ToArray();
        VerticalPointText = verticalPointText;
        VerticalLineText = verticalLineText;
        TextOffset = SnapshotStyleValue(textOffset);
        TextRotate = textRotate;
        TextMaxAngle = textMaxAngle;
        TextKeepUpright = textKeepUpright;
        TextPadding = textPadding;
        TextRotationAlignment = textRotationAlignment;
        TextTransform = textTransform;
        TextAllowOverlap = textAllowOverlap;
        TextIgnorePlacement = textIgnorePlacement;
        TextOptional = textOptional;
        IconImage = iconImage;
        IconSize = iconSize;
        IconRotate = iconRotate;
        IconKeepUpright = iconKeepUpright;
        IconAnchor = iconAnchor;
        IconOffset = SnapshotStyleValue(iconOffset);
        IconPadding = iconPadding;
        IconRotationAlignment = iconRotationAlignment;
        IconAllowOverlap = iconAllowOverlap;
        IconIgnorePlacement = iconIgnorePlacement;
        IconOptional = iconOptional;
        TextColor = textColor;
        TextOpacity = textOpacity;
        TextHaloColor = textHaloColor;
        TextHaloWidth = textHaloWidth;
        TextHaloBlur = textHaloBlur;
        IconOpacity = iconOpacity;

        var dependencies = StyleDependencies.None;
        dependencies |= placement.Dependencies;
        dependencies |= spacing.Dependencies;
        dependencies |= avoidEdges.Dependencies;
        dependencies |= sortKey.Dependencies;
        dependencies |= zOrder.Dependencies;
        dependencies |= textField.Dependencies;
        dependencies |= textFont.Dependencies;
        dependencies |= textSize.Dependencies;
        dependencies |= textMaxWidth.Dependencies;
        dependencies |= textLineHeight.Dependencies;
        dependencies |= textLetterSpacing.Dependencies;
        dependencies |= textJustify.Dependencies;
        dependencies |= textAnchor.Dependencies;
        dependencies |= textOffset.Dependencies;
        dependencies |= textRotate.Dependencies;
        dependencies |= textMaxAngle.Dependencies;
        dependencies |= textKeepUpright.Dependencies;
        dependencies |= textPadding.Dependencies;
        dependencies |= textRotationAlignment.Dependencies;
        dependencies |= textTransform.Dependencies;
        dependencies |= textAllowOverlap.Dependencies;
        dependencies |= textIgnorePlacement.Dependencies;
        dependencies |= textOptional.Dependencies;
        dependencies |= iconImage.Dependencies;
        dependencies |= iconSize.Dependencies;
        dependencies |= iconRotate.Dependencies;
        dependencies |= iconKeepUpright.Dependencies;
        dependencies |= iconAnchor.Dependencies;
        dependencies |= iconOffset.Dependencies;
        dependencies |= iconPadding.Dependencies;
        dependencies |= iconRotationAlignment.Dependencies;
        dependencies |= iconAllowOverlap.Dependencies;
        dependencies |= iconIgnorePlacement.Dependencies;
        dependencies |= iconOptional.Dependencies;
        Dependencies = dependencies;
        Class = DependencyClassifier.Classify(dependencies);
    }

    internal StyleValue<SymbolPlacement> Placement { get; }
    internal StyleValue<double> Spacing { get; }
    internal StyleValue<bool> AvoidEdges { get; }
    internal StyleValue<double?> SortKey { get; }
    internal StyleValue<SymbolZOrder> ZOrder { get; }
    internal StyleValue<string> TextField { get; }
    internal StyleValue<IReadOnlyList<string>> TextFont { get; }
    internal StyleValue<double> TextSize { get; }
    internal StyleValue<double> TextMaxWidth { get; }
    internal StyleValue<double> TextLineHeight { get; }
    internal StyleValue<double> TextLetterSpacing { get; }
    internal StyleValue<SymbolJustify> TextJustify { get; }
    internal StyleValue<SymbolAnchor> TextAnchor { get; }
    internal IReadOnlyList<SymbolAnchor> TextVariableAnchors { get; }
    internal double TextRadialOffset { get; }
    internal bool HasRadialOffset { get; }
    private readonly (double Zoom, IReadOnlyList<SymbolAnchor> Anchors)[] _anchorStops;
    internal IReadOnlyList<SymbolAnchor> AnchorsAt(double zoom)
    {
        for (var i = _anchorStops.Length - 1; i >= 0; i--)
            if (Math.Floor(zoom) >= _anchorStops[i].Zoom) return _anchorStops[i].Anchors;
        return TextVariableAnchors;
    }
    internal bool VerticalPointText { get; }
    internal bool VerticalLineText { get; }
    internal StyleValue<IReadOnlyList<double>> TextOffset { get; }
    internal StyleValue<double> TextRotate { get; }
    internal StyleValue<double> TextMaxAngle { get; }
    internal StyleValue<bool> TextKeepUpright { get; }
    internal StyleValue<double> TextPadding { get; }
    internal StyleValue<SymbolRotationAlignment> TextRotationAlignment { get; }
    internal StyleValue<SymbolTransform> TextTransform { get; }
    internal StyleValue<bool> TextAllowOverlap { get; }
    internal StyleValue<bool> TextIgnorePlacement { get; }
    internal StyleValue<bool> TextOptional { get; }
    internal StyleValue<string> IconImage { get; }
    internal StyleValue<double> IconSize { get; }
    internal StyleValue<double> IconRotate { get; }
    internal StyleValue<bool> IconKeepUpright { get; }
    internal StyleValue<SymbolAnchor> IconAnchor { get; }
    internal StyleValue<IReadOnlyList<double>> IconOffset { get; }
    internal StyleValue<double> IconPadding { get; }
    internal StyleValue<SymbolRotationAlignment> IconRotationAlignment { get; }
    internal StyleValue<bool> IconAllowOverlap { get; }
    internal StyleValue<bool> IconIgnorePlacement { get; }
    internal StyleValue<bool> IconOptional { get; }
    internal StyleValue<StyleColor> TextColor { get; }
    internal StyleValue<double> TextOpacity { get; }
    internal StyleValue<StyleColor> TextHaloColor { get; }
    internal StyleValue<double> TextHaloWidth { get; }
    internal StyleValue<double> TextHaloBlur { get; }
    internal StyleValue<double> IconOpacity { get; }

    internal StyleDependencies Dependencies { get; }
    internal ExpressionClass Class { get; }

    internal EvaluatedSymbolStyle Evaluate(StyleEvaluationContext context)
    {
        return new EvaluatedSymbolStyle(
            Placement.Evaluate(context).Value,
            Spacing.Evaluate(context).Value,
            AvoidEdges.Evaluate(context).Value,
            SortKey.Evaluate(context).Value,
            ZOrder.Evaluate(context).Value,
            TextField.Evaluate(context),
            Snapshot(TextFont.Evaluate(context).Value),
            TextSize.Evaluate(context).Value,
            TextMaxWidth.Evaluate(context).Value,
            TextLineHeight.Evaluate(context).Value,
            TextLetterSpacing.Evaluate(context).Value,
            TextJustify.Evaluate(context).Value,
            TextAnchor.Evaluate(context).Value,
            Snapshot(TextOffset.Evaluate(context).Value),
            TextRotate.Evaluate(context).Value,
            TextMaxAngle.Evaluate(context).Value,
            TextKeepUpright.Evaluate(context).Value,
            TextPadding.Evaluate(context).Value,
            TextRotationAlignment.Evaluate(context).Value,
            TextTransform.Evaluate(context).Value,
            TextAllowOverlap.Evaluate(context).Value,
            TextIgnorePlacement.Evaluate(context).Value,
            TextOptional.Evaluate(context).Value,
            IconImage.Evaluate(context),
            IconSize.Evaluate(context).Value,
            IconRotate.Evaluate(context).Value,
            IconKeepUpright.Evaluate(context).Value,
            IconAnchor.Evaluate(context).Value,
            Snapshot(IconOffset.Evaluate(context).Value),
            IconPadding.Evaluate(context).Value,
            IconRotationAlignment.Evaluate(context).Value,
            IconAllowOverlap.Evaluate(context).Value,
            IconIgnorePlacement.Evaluate(context).Value,
            IconOptional.Evaluate(context).Value,
            TextColor.Evaluate(context).Value,
            TextOpacity.Evaluate(context).Value,
            TextHaloColor.Evaluate(context).Value,
            TextHaloWidth.Evaluate(context).Value,
            TextHaloBlur.Evaluate(context).Value,
            IconOpacity.Evaluate(context).Value);
    }

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values) =>
        Array.AsReadOnly(values.ToArray());

    private static StyleValue<IReadOnlyList<T>> SnapshotStyleValue<T>(StyleValue<IReadOnlyList<T>> value)
    {
        return value.TryGetConstant(out var values)
            ? StyleValue<IReadOnlyList<T>>.Constant(Snapshot(values))
            : value;
    }
}

internal sealed class EvaluatedSymbolStyle
{
    internal EvaluatedSymbolStyle(
        SymbolPlacement placement,
        double spacing,
        bool avoidEdges,
        double? sortKey,
        SymbolZOrder zOrder,
        EvaluationResult<string> textField,
        IReadOnlyList<string> textFont,
        double textSize,
        double textMaxWidth,
        double textLineHeight,
        double textLetterSpacing,
        SymbolJustify textJustify,
        SymbolAnchor textAnchor,
        IReadOnlyList<double> textOffset,
        double textRotate,
        double textMaxAngle,
        bool textKeepUpright,
        double textPadding,
        SymbolRotationAlignment textRotationAlignment,
        SymbolTransform textTransform,
        bool textAllowOverlap,
        bool textIgnorePlacement,
        bool textOptional,
        EvaluationResult<string> iconImage,
        double iconSize,
        double iconRotate,
        bool iconKeepUpright,
        SymbolAnchor iconAnchor,
        IReadOnlyList<double> iconOffset,
        double iconPadding,
        SymbolRotationAlignment iconRotationAlignment,
        bool iconAllowOverlap,
        bool iconIgnorePlacement,
        bool iconOptional,
        StyleColor textColor,
        double textOpacity,
        StyleColor textHaloColor,
        double textHaloWidth,
        double textHaloBlur,
        double iconOpacity)
    {
        Placement = placement;
        Spacing = spacing;
        AvoidEdges = avoidEdges;
        SortKey = sortKey;
        ZOrder = zOrder;
        TextField = textField;
        TextFont = Snapshot(textFont);
        TextSize = textSize;
        TextMaxWidth = textMaxWidth;
        TextLineHeight = textLineHeight;
        TextLetterSpacing = textLetterSpacing;
        TextJustify = textJustify;
        TextAnchor = textAnchor;
        TextOffset = Snapshot(textOffset);
        TextRotate = textRotate;
        TextMaxAngle = textMaxAngle;
        TextKeepUpright = textKeepUpright;
        TextPadding = textPadding;
        TextRotationAlignment = textRotationAlignment;
        TextTransform = textTransform;
        TextAllowOverlap = textAllowOverlap;
        TextIgnorePlacement = textIgnorePlacement;
        TextOptional = textOptional;
        IconImage = iconImage;
        IconSize = iconSize;
        IconRotate = iconRotate;
        IconKeepUpright = iconKeepUpright;
        IconAnchor = iconAnchor;
        IconOffset = Snapshot(iconOffset);
        IconPadding = iconPadding;
        IconRotationAlignment = iconRotationAlignment;
        IconAllowOverlap = iconAllowOverlap;
        IconIgnorePlacement = iconIgnorePlacement;
        IconOptional = iconOptional;
        TextColor = textColor;
        TextOpacity = textOpacity;
        TextHaloColor = textHaloColor;
        TextHaloWidth = textHaloWidth;
        TextHaloBlur = textHaloBlur;
        IconOpacity = iconOpacity;

        Text = new EvaluatedSymbolText(
            textField,
            textFont,
            textSize,
            textMaxWidth,
            textLineHeight,
            textLetterSpacing,
            textJustify,
            textAnchor,
            textOffset,
            textRotate,
            textMaxAngle,
            textKeepUpright,
            textPadding,
            textRotationAlignment,
            textTransform,
            textAllowOverlap,
            textIgnorePlacement,
            textOptional);
        Icon = new EvaluatedSymbolIcon(
            iconImage,
            iconSize,
            iconRotate,
            iconKeepUpright,
            iconAnchor,
            iconOffset,
            iconPadding,
            iconRotationAlignment,
            iconAllowOverlap,
            iconIgnorePlacement,
            iconOptional);
    }

    internal SymbolPlacement Placement { get; }
    internal double Spacing { get; }
    internal bool AvoidEdges { get; }
    internal double? SortKey { get; }
    internal SymbolZOrder ZOrder { get; }
    internal EvaluationResult<string> TextField { get; }
    internal IReadOnlyList<string> TextFont { get; }
    internal double TextSize { get; }
    internal double TextMaxWidth { get; }
    internal double TextLineHeight { get; }
    internal double TextLetterSpacing { get; }
    internal SymbolJustify TextJustify { get; }
    internal SymbolAnchor TextAnchor { get; }
    internal IReadOnlyList<double> TextOffset { get; }
    internal double TextRotate { get; }
    internal double TextMaxAngle { get; }
    internal bool TextKeepUpright { get; }
    internal double TextPadding { get; }
    internal SymbolRotationAlignment TextRotationAlignment { get; }
    internal SymbolTransform TextTransform { get; }
    internal bool TextAllowOverlap { get; }
    internal bool TextIgnorePlacement { get; }
    internal bool TextOptional { get; }
    internal EvaluationResult<string> IconImage { get; }
    internal double IconSize { get; }
    internal double IconRotate { get; }
    internal bool IconKeepUpright { get; }
    internal SymbolAnchor IconAnchor { get; }
    internal IReadOnlyList<double> IconOffset { get; }
    internal double IconPadding { get; }
    internal SymbolRotationAlignment IconRotationAlignment { get; }
    internal bool IconAllowOverlap { get; }
    internal bool IconIgnorePlacement { get; }
    internal bool IconOptional { get; }
    internal StyleColor TextColor { get; }
    internal double TextOpacity { get; }
    internal StyleColor TextHaloColor { get; }
    internal double TextHaloWidth { get; }
    internal double TextHaloBlur { get; }
    internal double IconOpacity { get; }
    internal EvaluatedSymbolText Text { get; }
    internal EvaluatedSymbolIcon Icon { get; }

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values) =>
        Array.AsReadOnly(values.ToArray());
}

internal sealed class EvaluatedSymbolText
{
    internal EvaluatedSymbolText(
        EvaluationResult<string> field,
        IReadOnlyList<string> font,
        double size,
        double maxWidth,
        double lineHeight,
        double letterSpacing,
        SymbolJustify justify,
        SymbolAnchor anchor,
        IReadOnlyList<double> offset,
        double rotate,
        double maxAngle,
        bool keepUpright,
        double padding,
        SymbolRotationAlignment rotationAlignment,
        SymbolTransform transform,
        bool allowOverlap,
        bool ignorePlacement,
        bool optional)
    {
        Field = field;
        Font = Array.AsReadOnly(font.ToArray());
        Size = size;
        MaxWidth = maxWidth;
        LineHeight = lineHeight;
        LetterSpacing = letterSpacing;
        Justify = justify;
        Anchor = anchor;
        Offset = Array.AsReadOnly(offset.ToArray());
        Rotate = rotate;
        MaxAngle = maxAngle;
        KeepUpright = keepUpright;
        Padding = padding;
        RotationAlignment = rotationAlignment;
        Transform = transform;
        AllowOverlap = allowOverlap;
        IgnorePlacement = ignorePlacement;
        Optional = optional;
    }

    internal EvaluationResult<string> Field { get; }
    internal IReadOnlyList<string> Font { get; }
    internal double Size { get; }
    internal double MaxWidth { get; }
    internal double LineHeight { get; }
    internal double LetterSpacing { get; }
    internal SymbolJustify Justify { get; }
    internal SymbolAnchor Anchor { get; }
    internal IReadOnlyList<double> Offset { get; }
    internal double Rotate { get; }
    internal double MaxAngle { get; }
    internal bool KeepUpright { get; }
    internal double Padding { get; }
    internal SymbolRotationAlignment RotationAlignment { get; }
    internal SymbolTransform Transform { get; }
    internal bool AllowOverlap { get; }
    internal bool IgnorePlacement { get; }
    internal bool Optional { get; }
}

internal sealed class EvaluatedSymbolIcon
{
    internal EvaluatedSymbolIcon(
        EvaluationResult<string> image,
        double size,
        double rotate,
        bool keepUpright,
        SymbolAnchor anchor,
        IReadOnlyList<double> offset,
        double padding,
        SymbolRotationAlignment rotationAlignment,
        bool allowOverlap,
        bool ignorePlacement,
        bool optional)
    {
        Image = image;
        Size = size;
        Rotate = rotate;
        KeepUpright = keepUpright;
        Anchor = anchor;
        Offset = Array.AsReadOnly(offset.ToArray());
        Padding = padding;
        RotationAlignment = rotationAlignment;
        AllowOverlap = allowOverlap;
        IgnorePlacement = ignorePlacement;
        Optional = optional;
    }

    internal EvaluationResult<string> Image { get; }
    internal double Size { get; }
    internal double Rotate { get; }
    internal bool KeepUpright { get; }
    internal SymbolAnchor Anchor { get; }
    internal IReadOnlyList<double> Offset { get; }
    internal double Padding { get; }
    internal SymbolRotationAlignment RotationAlignment { get; }
    internal bool AllowOverlap { get; }
    internal bool IgnorePlacement { get; }
    internal bool Optional { get; }
}
