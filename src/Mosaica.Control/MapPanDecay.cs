using Mosaica.Rendering;

namespace Mosaica.Control;

internal readonly struct MapPanDecay
{
    private const double StopDistance = 0.5;
    private readonly ScreenPoint _direction;
    private readonly double _distance;
    private readonly double _rate;

    internal ScreenPoint Displacement => new(_direction.X * _distance, _direction.Y * _distance);

    private MapPanDecay(ScreenPoint direction, double distance, double speed)
    {
        _direction = direction;
        _distance = distance;
        _rate = speed / distance;
    }

    internal static MapPanDecay? TryCreate(ScreenPoint releaseVelocity)
    {
        var speed = double.Hypot(releaseVelocity.X, releaseVelocity.Y);
        if (!(speed > 0) || !double.IsFinite(speed)) return null;

        const double sampleSeconds = 0.16;
        var motion = MapPanInertia.TryCreate(new ScreenPoint(speed * sampleSeconds, 0), sampleSeconds);
        if (motion is not { Displacement.X: > StopDistance } range) return null;
        return new MapPanDecay(new(releaseVelocity.X / speed, releaseVelocity.Y / speed),
            range.Displacement.X, speed);
    }

    internal (ScreenPoint Offset, bool Running) At(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return (default, true);

        var left = Math.Exp(-_rate * elapsed.TotalSeconds);
        if (_distance * left <= StopDistance) return (Displacement, false);
        var reached = _distance * (1 - left);
        return (new(_direction.X * reached, _direction.Y * reached), true);
    }
}
