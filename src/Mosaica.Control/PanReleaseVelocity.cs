using Mosaica.Rendering;

namespace Mosaica.Control;

internal sealed class PanReleaseVelocity
{
    private static readonly TimeSpan History = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxBatchGap = TimeSpan.FromMilliseconds(1);
    // Keep producing samples even when a device delivers a continuous stream below MaxBatchGap.
    private static readonly TimeSpan MaxBatchSpan = TimeSpan.FromMilliseconds(4);
    private static readonly TimeSpan ReceiptStall = TimeSpan.FromMilliseconds(40);
    private const uint MinimumInputSpanMs = 32;
    // Keep a full history of millisecond timestamps, with room for the release sample.
    private const int InputSampleLimit = 256;
    private readonly (TimeSpan Time, ScreenPoint Point)[] _samples = new (TimeSpan, ScreenPoint)[5];
    private readonly List<InputSample> _inputSamples = new();
    private ScreenPoint _lastInputPoint;
    private int _count;
    private TimeSpan? _lastMovement;
    private TimeSpan _lastReceived;
    private TimeSpan? _lastReceiptStall;

    private readonly record struct InputSample(
        TimeSpan Receipt, double FirstPathDistance, double LastPathDistance, uint Timestamp);

    internal void Clear()
    {
        _count = 0;
        _lastMovement = null;
        _lastReceived = default;
        _lastReceiptStall = null;
        _inputSamples.Clear();
    }

    internal void Record(TimeSpan time, ScreenPoint point, uint? inputTimestamp = null)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        var previousReceipt = _lastReceived;
        if (_count != 0 && time < previousReceipt) return;
        if (inputTimestamp is { } stamp)
        {
            if (_count != 0 && time - previousReceipt >= ReceiptStall) _lastReceiptStall = time;
            RecordInputSample(time, point, stamp);
        }
        _lastReceived = time;
        if (_count != 0)
        {
            var previous = _samples[_count - 1];
            if (point != previous.Point) _lastMovement = time;
            if (time - previousReceipt < MaxBatchGap && time - previous.Time < MaxBatchSpan)
            {
                // Keep the start time of a batch of points delivered together.
                _samples[_count - 1] = (previous.Time, point);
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

    private void RecordInputSample(TimeSpan time, ScreenPoint point, uint stamp)
    {
        var expired = 0;
        while (expired < _inputSamples.Count && time - _inputSamples[expired].Receipt > History)
            expired++;
        if (expired != 0) _inputSamples.RemoveRange(0, expired);

        var pathDistance = 0d;
        var sameTimestamp = false;
        if (_inputSamples.Count != 0)
        {
            var previous = _inputSamples[^1];
            pathDistance = previous.LastPathDistance + double.Hypot(point.X - _lastInputPoint.X, point.Y - _lastInputPoint.Y);
            sameTimestamp = stamp == previous.Timestamp;
        }
        _lastInputPoint = point;

        if (sameTimestamp)
        {
            _inputSamples[^1] = _inputSamples[^1] with { Receipt = time, LastPathDistance = pathDistance };
            return;
        }
        if (_inputSamples.Count == InputSampleLimit) _inputSamples.RemoveAt(0);
        _inputSamples.Add(new(time, pathDistance, pathDistance, stamp));
    }

    internal ScreenPoint AtRelease(TimeSpan time, ScreenPoint point, uint? inputTimestamp = null)
    {
        Record(time, point, inputTimestamp);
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
        if (movingIntervals < 2) return default;
        var velocity = new ScreenPoint(x / totalWeight, y / totalWeight);
        return inputTimestamp.HasValue && _lastReceiptStall is { } stall && time - stall <= History
            ? LimitAfterReceiptStall(velocity) : velocity;
    }

    private ScreenPoint LimitAfterReceiptStall(ScreenPoint velocity)
    {
        var maximumSpeed = 0d;
        for (var start = 0; start < _inputSamples.Count - 1; start++)
        {
            var first = _inputSamples[start];
            for (var end = start + 1; end < _inputSamples.Count; end++)
            {
                var current = _inputSamples[end];
                // Unsigned subtraction handles counter wrap. Do not cross a backward step.
                var step = unchecked(current.Timestamp - _inputSamples[end - 1].Timestamp);
                if (step > int.MaxValue) break;

                var elapsed = unchecked(current.Timestamp - first.Timestamp);
                if (elapsed >= MinimumInputSpanMs && elapsed <= int.MaxValue)
                    maximumSpeed = Math.Max(maximumSpeed, (current.LastPathDistance - first.FirstPathDistance) * 1000 / elapsed);
            }
        }
        var speed = double.Hypot(velocity.X, velocity.Y);
        if (maximumSpeed == 0 || !double.IsFinite(speed)) return default;
        if (speed <= maximumSpeed) return velocity;
        var scale = maximumSpeed / speed;
        return new(velocity.X * scale, velocity.Y * scale);
    }
}
