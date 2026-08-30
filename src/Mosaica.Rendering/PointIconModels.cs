using Mosaica.Core;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal enum IconCapability
{
    MissingSpriteRoot = 0,
    MissingName = 1,
    UnsupportedSdf = 2,
}

/// <summary>Frame-local immutable intent for one non-empty point icon name.</summary>
internal sealed record FrameIconIntent(PreparedLabelData Label, string Name);

/// <summary>Immutable backend-neutral raster icon geometry for one point label.</summary>
internal sealed class PointIconLayout
{
    internal PointIconLayout(
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        string groupId,
        string name,
        SpritePixelRatio pixelRatio,
        SpriteImageSlice slice,
        double widthLogical,
        double heightLogical,
        double rotationDegreesScreen,
        double opacity,
        PointLabelOrderMode orderMode,
        double? viewportYDrawOrder,
        double drawLeft = double.NaN,
        double drawTop = double.NaN)
    {
        LabelIdentity = labelIdentity;
        Placement = placement;
        GroupId = string.IsNullOrWhiteSpace(groupId)
            ? throw new ArgumentException("GroupId must not be empty.", nameof(groupId))
            : groupId;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        PixelRatio = pixelRatio;
        Slice = slice ?? throw new ArgumentNullException(nameof(slice));
        RequirePositiveFinite(widthLogical, nameof(widthLogical));
        RequirePositiveFinite(heightLogical, nameof(heightLogical));
        RequireFinite(rotationDegreesScreen, nameof(rotationDegreesScreen));
        if (!double.IsFinite(opacity) || opacity is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(opacity));
        }

        if (!Enum.IsDefined(orderMode))
        {
            throw new ArgumentOutOfRangeException(nameof(orderMode), orderMode, "Unknown order mode.");
        }

        if (viewportYDrawOrder is { } drawOrder && !double.IsFinite(drawOrder))
        {
            throw new ArgumentOutOfRangeException(nameof(viewportYDrawOrder));
        }

        WidthLogical = widthLogical;
        HeightLogical = heightLogical;
        DrawLeft = double.IsNaN(drawLeft) ? -widthLogical / 2.0 : drawLeft;
        DrawTop = double.IsNaN(drawTop) ? -heightLogical / 2.0 : drawTop;
        RequireFinite(DrawLeft, nameof(drawLeft));
        RequireFinite(DrawTop, nameof(drawTop));
        RotationDegreesScreen = rotationDegreesScreen;
        Opacity = opacity;
        OrderMode = orderMode;
        ViewportYDrawOrder = viewportYDrawOrder;
    }

    internal PreparedLabelIdentity LabelIdentity { get; }
    internal TilePlacement Placement { get; }
    internal string GroupId { get; }
    internal string Name { get; }
    internal SpritePixelRatio PixelRatio { get; }
    internal SpriteImageSlice Slice { get; }
    internal double WidthLogical { get; }
    internal double HeightLogical { get; }
    internal double DrawLeft { get; }
    internal double DrawTop { get; }
    internal double RotationDegreesScreen { get; }
    internal double Opacity { get; }
    internal PointLabelOrderMode OrderMode { get; }
    internal double? ViewportYDrawOrder { get; }

    internal PointIconLayout WithGroupId(string groupId) => new(
        LabelIdentity,
        Placement,
        groupId,
        Name,
        PixelRatio,
        Slice,
        WidthLogical,
        HeightLogical,
        RotationDegreesScreen,
        Opacity,
        OrderMode,
        ViewportYDrawOrder,
        DrawLeft,
        DrawTop);

    private static void RequirePositiveFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(name, value, "Icon geometry must be finite and positive.");
        }
    }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "Icon geometry must be finite.");
        }
    }
}

/// <summary>Internal icon payload joined into a public label placement.</summary>
internal sealed class LabelIconDrawCommand
{
    internal LabelIconDrawCommand(PointIconLayout layout)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
    }

    internal PointIconLayout Layout { get; }
    internal string Name => Layout.Name;
    internal SpritePixelRatio PixelRatio => Layout.PixelRatio;
    internal SpriteImageSlice Slice => Layout.Slice;
    internal double WidthLogical => Layout.WidthLogical;
    internal double HeightLogical => Layout.HeightLogical;
    internal double DrawLeft => Layout.DrawLeft;
    internal double DrawTop => Layout.DrawTop;
    internal double RotationDegreesScreen => Layout.RotationDegreesScreen;
    internal double Opacity => Layout.Opacity;
}
