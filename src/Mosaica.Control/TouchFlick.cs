using Mosaica.Rendering;

namespace Mosaica.Control;

internal sealed class TouchFlick
{
    private sealed class Glide(MapPanDecay motion, ScreenPoint anchor)
    {
        internal MapPanDecay Motion { get; } = motion;
        internal ScreenPoint Anchor { get; } = anchor;
        internal TimeSpan? Start { get; set; }
        internal ScreenPoint Applied { get; set; }
    }

    private readonly PanReleaseVelocity _samples = new();
    private Glide? _glide;

    internal bool IsSampling { get; private set; }
    internal bool IsGliding => _glide is not null;

    internal bool Press(ScreenPoint point, TimeSpan time, int contactCount, bool suppressed, bool otherPointerHeld,
        uint? inputTimestamp = null)
    {
        IsSampling = contactCount == 1 && !suppressed && !otherPointerHeld;
        if (IsSampling) _samples.Record(time, point, inputTimestamp);
        else _samples.Clear(); // A pinch never becomes a flick on finger-up.
        return IsSampling;
    }

    internal void Move(ScreenPoint point, TimeSpan time, uint? inputTimestamp = null)
    {
        if (IsSampling) _samples.Record(time, point, inputTimestamp);
    }

    // Sample before the contact is removed, then start using the post-release drag and work state.
    internal MapPanDecay? SampleRelease(ScreenPoint point, TimeSpan time, int contactCount, bool suppressed,
        uint? inputTimestamp = null)
    {
        var flick = IsSampling && !suppressed && contactCount == 1
            ? MapPanDecay.TryCreate(_samples.AtRelease(time, point, inputTimestamp)) : null;
        IsSampling = false;
        _samples.Clear();
        return flick;
    }

    internal void StartGlide(MapPanDecay? flick, ScreenPoint anchor, bool hasDoubleTapZoom,
        bool hasStartedDrag, bool hasWork, bool displayChanged)
    {
        if (!hasDoubleTapZoom && hasStartedDrag && (hasWork || displayChanged) && flick is { } motion
            && double.Hypot(motion.Displacement.X, motion.Displacement.Y) >= 4)
            _glide = new(motion, anchor);
    }

    internal (ScreenPoint From, ScreenPoint To, bool Running)? Advance(TimeSpan time)
    {
        if (_glide is not { } glide) return null;

        var elapsed = time - (glide.Start ??= time);
        var (displacement, running) = glide.Motion.At(elapsed);
        var anchor = glide.Anchor;
        var from = new ScreenPoint(anchor.X + glide.Applied.X, anchor.Y + glide.Applied.Y);
        var to = new ScreenPoint(anchor.X + displacement.X, anchor.Y + displacement.Y);
        glide.Applied = displacement;
        if (!running) _glide = null;
        return (from, to, running);
    }

    // The caller stops the glide if the map rejects a step.
    internal bool StopGlide()
    {
        if (_glide is null) return false;
        _glide = null;
        return true;
    }

    internal void Clear()
    {
        _samples.Clear();
        IsSampling = false;
        _glide = null;
    }
}
