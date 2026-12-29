using Mosaica.Rendering;

namespace Mosaica.Control;

internal sealed class PanReleaseVelocity
{
    private static readonly TimeSpan History = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);
    private readonly (TimeSpan Time, ScreenPoint Point)[] _samples = new (TimeSpan, ScreenPoint)[5];
    private int _count;
    private TimeSpan? _lastMovement;

    internal void Clear()
    {
        _count = 0;
        _lastMovement = null;
    }

    internal void Record(TimeSpan time, ScreenPoint point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        if (_count != 0)
        {
            var previous = _samples[_count - 1];
            if (time < previous.Time) return;
            if (point != previous.Point) _lastMovement = time;
            if (time == previous.Time)
            {
                _samples[_count - 1] = (time, point);
                return;
            }
        }
        if (_count == _samples.Length)
        {
            Array.Copy(_samples, 1, _samples, 0, _samples.Length - 1);
            _count--;
        }
        _samples[_count++] = (time, point);
    }

    internal ScreenPoint AtRelease(TimeSpan time, ScreenPoint point)
    {
        Record(time, point);
        if (_lastMovement is not { } lastMovement || time - lastMovement >= Pause)
            return default;

        var first = 0;
        while (first < _count - 1 && time - _samples[first].Time > History) first++;
        var intervals = _count - first - 1;
        var totalWeight = 0;
        var movingIntervals = 0;
        var x = 0d;
        var y = 0d;
        // Weight the latest four interval velocities most heavily at the release.
        for (var i = _count - 1; i > first; i--)
        {
            var from = _samples[i - 1];
            var to = _samples[i];
            var weight = intervals - (_count - 1 - i);
            var seconds = (to.Time - from.Time).TotalSeconds;
            if (from.Point != to.Point) movingIntervals++;
            x += (to.Point.X - from.Point.X) / seconds * weight;
            y += (to.Point.Y - from.Point.Y) / seconds * weight;
            totalWeight += weight;
        }

        // A single pointer jump does not establish a release velocity.
        return movingIntervals >= 2 ? new(x / totalWeight, y / totalWeight) : default;
    }
}
