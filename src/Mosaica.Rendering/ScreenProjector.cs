using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>Numerically stable helpers shared by coordinate and backend code.</summary>
internal static class RenderMath
{
    public static double Scale2Pow(double baseValue, double exponent)
    {
        RequirePositiveFinite(baseValue, nameof(baseValue));
        if (!double.IsFinite(exponent))
        {
            throw new ArgumentOutOfRangeException(nameof(exponent), exponent, "Exponent must be finite.");
        }

        // Normalize the base before applying the fractional exponent. This
        // keeps the intermediate product in a small range, so a finite result
        // such as Scale2Pow(double.MaxValue, -0.5) cannot overflow early.
        var baseExponent = Math.ILogB(baseValue);
        var normalizedBase = Math.ScaleB(baseValue, -baseExponent);
        var totalExponent = baseExponent + exponent;
        var integerPart = Math.Floor(totalExponent);
        if (integerPart < int.MinValue || integerPart > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(exponent), exponent, "Exponent is outside the supported range.");
        }

        var fractionalPart = totalExponent - integerPart;
        var mantissa = normalizedBase * Math.Pow(2.0, fractionalPart);
        var result = Math.ScaleB(mantissa, (int)integerPart);
        RequirePositiveFinite(result, nameof(exponent), "The scaled value is not representable as a positive finite number.");
        return result;
    }

    public static double ComputeWorldPixelsPerMeter(double zoom) =>
        Scale2Pow(WebMercator.BaseTileSizeLogicalPx / (2.0 * WebMercator.WorldExtentMeters), zoom);

    public static double ComputeLocalScale(uint extent, int tileZoom, double cameraZoom)
    {
        if (extent == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extent), extent, "Extent must be greater than zero.");
        }

        var result = Scale2Pow(WebMercator.BaseTileSizeLogicalPx / extent, cameraZoom - tileZoom);
        RequirePositiveFinite(result, nameof(cameraZoom));
        return result;
    }

    public static void RequirePositiveFinite(double value, string paramName, string? message = null)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                message ?? "Value must be finite and greater than zero.");
        }
    }

    internal static float RequirePositiveFiniteFloat(double value, string paramName)
    {
        var converted = (float)value;
        if (!float.IsFinite(converted) || converted <= 0.0f)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                "Value is not representable as a positive finite float.");
        }

        return converted;
    }
}

/// <summary>Projects tile-local and unwrapped world points into logical screen pixels.</summary>
internal sealed class ScreenProjector : IScreenProjector
{
    private readonly double _worldPixelsPerMeter;
    private readonly double _anchorX;
    private readonly double _anchorY;
    private readonly double _cos;
    private readonly double _sin;

    public ScreenProjector(ViewportSnapshot viewport)
    {
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));

        var metrics = viewport.Metrics;
        var padding = viewport.Camera.PaddingLogical;
        if (padding.Horizontal > metrics.LogicalSize.Width || padding.Vertical > metrics.LogicalSize.Height)
        {
            throw new ArgumentException("Padding must not exceed the viewport size.", nameof(viewport));
        }

        _anchorX = (metrics.LogicalSize.Width + padding.Left - padding.Right) / 2.0;
        _anchorY = (metrics.LogicalSize.Height + padding.Top - padding.Bottom) / 2.0;
        _worldPixelsPerMeter = RenderMath.ComputeWorldPixelsPerMeter(viewport.Camera.Zoom);

        var radians = viewport.Camera.BearingDegrees * Math.PI / 180.0;
        _cos = Math.Cos(radians);
        _sin = Math.Sin(radians);
        RequireFinite(_anchorX, nameof(viewport));
        RequireFinite(_anchorY, nameof(viewport));
    }

    public ViewportSnapshot Viewport { get; }

    public ScreenPoint Project(RenderInputPoint input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var world = input switch
        {
            RenderInputPoint.World value => value.Position,
            RenderInputPoint.TileLocal value => TileGrid.TileLocalToWorld(value.Point, value.Context),
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };

        var dx = (world.X - Viewport.Camera.CenterWorld.X) * _worldPixelsPerMeter;
        var dy = (Viewport.Camera.CenterWorld.Y - world.Y) * _worldPixelsPerMeter;
        RequireFinite(dx, nameof(input));
        RequireFinite(dy, nameof(input));

        // R(-bearing): x' = cos*x + sin*y, y' = -sin*x + cos*y.
        var x = _anchorX + _cos * dx + _sin * dy;
        var y = _anchorY - _sin * dx + _cos * dy;
        RequireFinite(x, nameof(input));
        RequireFinite(y, nameof(input));
        return new ScreenPoint(x, y);
    }

    public WorldXY Unproject(ScreenPoint screen)
    {
        RequireFinite(screen.X, nameof(screen));
        RequireFinite(screen.Y, nameof(screen));

        var screenX = screen.X - _anchorX;
        var screenY = screen.Y - _anchorY;
        var dx = _cos * screenX - _sin * screenY;
        var dy = _sin * screenX + _cos * screenY;
        var world = new WorldXY(
            Viewport.Camera.CenterWorld.X + dx / _worldPixelsPerMeter,
            Viewport.Camera.CenterWorld.Y - dy / _worldPixelsPerMeter);
        RequireFinite(world.X, nameof(screen));
        RequireFinite(world.Y, nameof(screen));
        return world;
    }

    private static void RequireFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Projected coordinate is not finite.");
        }
    }
}
