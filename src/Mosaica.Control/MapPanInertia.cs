using Mosaica.Rendering;

namespace Mosaica.Control;

internal readonly record struct MapPanInertia(TimeSpan Duration, ScreenPoint Displacement)
{
    // MapLibre GL JS v5.6.2 pan inertia, in logical pixels and seconds.
    internal static MapPanInertia? TryCreate(ScreenPoint move, double seconds)
    {
        const double linearity = 0.3, deceleration = 2500, maxSpeed = 1400;
        var length = double.Hypot(move.X, move.Y);
        if (!(seconds > 0) || !(length > 0) || !double.IsFinite(length)) return null;
        var speed = Math.Min(maxSpeed, length * linearity / seconds);
        var duration = TimeSpan.FromSeconds(speed / (deceleration * linearity));
        var distance = speed * duration.TotalSeconds / 2;
        return new(duration, new(move.X / length * distance, move.Y / length * distance));
    }

    internal ScreenPoint At(TimeSpan elapsed)
    {
        if (elapsed >= Duration) return Displacement;
        if (elapsed <= TimeSpan.Zero) return default;
        // Invert x(s) for cubic Bezier (0, 0, .3, 1), then evaluate y(s).
        var time = elapsed.TotalSeconds / Duration.TotalSeconds;
        var low = 0d;
        var high = 1d;
        for (var i = 0; i < 32; i++)
        {
            var s = (low + high) * 0.5;
            var x = 0.9 * (1 - s) * s * s + s * s * s;
            if (x < time) low = s; else high = s;
        }
        var t = (low + high) * 0.5;
        var progress = (3 - 2 * t) * t * t;
        return new(Displacement.X * progress, Displacement.Y * progress);
    }
}
