using System.Diagnostics;

namespace Mosaica.Rendering.Skia;

internal enum GeometryTimingStage { Prepare, Draw, Cleanup }

internal readonly record struct GeometryTimingSnapshot(
    bool Valid, long? PrepareTicks, long? DrawTicks, long? CleanupTicks,
    int PrepareCount, int DrawCount, int CleanupCount);

/// <summary>One explicitly passed Render-local accumulator. No resources or per-slice records.</summary>
internal sealed class GeometryTimingCapture(Action<Exception> recordFailure, Func<long>? timestamp = null)
{
    private bool _valid = true;
    private int _prepareCount, _drawCount, _cleanupCount;
    private long? _prepareTicks, _drawTicks, _cleanupTicks;

    internal long? Begin(GeometryTimingStage stage)
    {
        if (!_valid) return null;
        try
        {
            switch (stage)
            {
                case GeometryTimingStage.Prepare: _prepareCount = checked(_prepareCount + 1); break;
                case GeometryTimingStage.Draw: _drawCount = checked(_drawCount + 1); break;
                case GeometryTimingStage.Cleanup: _cleanupCount = checked(_cleanupCount + 1); break;
                default: throw new ArgumentOutOfRangeException(nameof(stage));
            }
            return Read();
        }
        catch (Exception exception) { Invalidate(exception); return null; }
    }

    internal void End(GeometryTimingStage stage, long? start)
    {
        if (!_valid || start is null) return;
        try
        {
            var end = Read();
            if (end < start.Value) throw new InvalidOperationException("Reversed geometry timestamp.");
            var elapsed = checked(end - start.Value);
            switch (stage)
            {
                case GeometryTimingStage.Prepare: _prepareTicks = checked(_prepareTicks.GetValueOrDefault() + elapsed); break;
                case GeometryTimingStage.Draw: _drawTicks = checked(_drawTicks.GetValueOrDefault() + elapsed); break;
                case GeometryTimingStage.Cleanup: _cleanupTicks = checked(_cleanupTicks.GetValueOrDefault() + elapsed); break;
                default: throw new ArgumentOutOfRangeException(nameof(stage));
            }
        }
        catch (Exception exception) { Invalidate(exception); }
    }

    internal GeometryTimingSnapshot Snapshot(long? outerGeometryTicks, int plannedSlices)
    {
        if (_valid)
        {
            try
            {
                if (_drawCount > _prepareCount || _cleanupCount != _prepareCount || _prepareCount > plannedSlices
                    || (_prepareCount == 0) != (_prepareTicks is null)
                    || (_drawCount == 0) != (_drawTicks is null)
                    || (_cleanupCount == 0) != (_cleanupTicks is null))
                    throw new InvalidOperationException("Geometry timing counts do not match reached stages.");
                var sum = checked(_prepareTicks.GetValueOrDefault() + _drawTicks.GetValueOrDefault() + _cleanupTicks.GetValueOrDefault());
                if ((_prepareCount > 0 && outerGeometryTicks is null) || outerGeometryTicks < sum)
                    throw new InvalidOperationException("Geometry timing exceeds its enclosing interval.");
            }
            catch (Exception exception) { Invalidate(exception); }
        }
        return _valid
            ? new(true, _prepareTicks, _drawTicks, _cleanupTicks, _prepareCount, _drawCount, _cleanupCount)
            : new(false, null, null, null, 0, 0, 0);
    }

    private long Read()
    {
        var tick = timestamp?.Invoke() ?? Stopwatch.GetTimestamp();
        if (tick < 0) throw new InvalidOperationException("Negative geometry timestamp.");
        return tick;
    }

    private void Invalidate(Exception exception)
    {
        if (!_valid) return;
        _valid = false;
        try { recordFailure(exception); } catch (Exception) { }
    }
}
