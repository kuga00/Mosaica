using Mosaica.Rendering;

namespace Mosaica.Control;

// Values only: physical capture, frame callbacks and image ownership stay in the UI.
internal sealed class MapTouchInteraction
{
    internal readonly record struct Sample(ScreenPoint Anchor, double Distance = 0);
    internal sealed class Segment(Sample initial)
    {
        internal Sample Settled = initial;
        internal Sample Latest = initial;
        internal bool Closed;
    }
    internal sealed record Motion(Segment Segment, Sample From, Sample To)
    {
        internal double ZoomDelta => From.Distance == 0 ? 0 : Math.Log2(To.Distance) - Math.Log2(From.Distance);
    }
    private sealed record Tap(ScreenPoint Position, TimeSpan Time, TouchCameraBasis Basis);
    private readonly Dictionary<int, ScreenPoint> _points = [];
    private readonly Queue<Segment> _segments = [];
    private Tap? _firstTap;
    private Tap? _recentTap;
    private ScreenPoint _down;
    private TimeSpan _downTime;
    private TouchCameraBasis _downBasis;
    private bool _tapCandidate;
    private bool _suppressed;
    private Motion? _inFlight;
    internal int Count => _points.Count;
    internal bool Suppressed => _suppressed;
    internal bool HasStartedDrag { get; private set; }
    internal bool HasContacts => Count != 0;
    internal bool HasWork => _segments.TryPeek(out var segment) && segment.Settled != segment.Latest;
    internal bool Contains(int id) => _points.ContainsKey(id);
    internal int[] Contacts() => _points.Keys.ToArray();

    internal bool Press(int id, ScreenPoint point, TimeSpan time, TouchCameraBasis basis)
    {
        if (!IsFinite(point) || !_points.TryAdd(id, point)) return false;
        switch (Count)
        {
            case 1:
                _suppressed = false;
                _segments.Clear();
                _inFlight = null;
                _down = point;
                _downTime = time;
                _downBasis = basis;
                _tapCandidate = true;
                HasStartedDrag = false;
                if (_firstTap is { } tap && (tap.Basis != basis || time - tap.Time > TimeSpan.FromMilliseconds(350)))
                    _firstTap = null;
                break;
            case 2 when !_suppressed:
                CancelTaps();
                _segments.Clear();
                UpdatePair();
                break;
            default:
                AbortContacts();
                break;
        }
        return true;
    }

    internal void Move(int id, ScreenPoint point)
    {
        if (!_points.ContainsKey(id) || !IsFinite(point)) return;
        _points[id] = point;
        if (_suppressed) return;
        if (Count == 2) { UpdatePair(); return; }
        if (_tapCandidate && Distance(point, _down) <= 3) return;
        if (_tapCandidate)
        {
            CancelTaps();
            HasStartedDrag = true;
            _segments.Enqueue(new(new(_down)));
        }
        if (_segments.Count != 0) _segments.Last().Latest = new(point);
    }

    internal TouchCameraRequest? Release(int id, ScreenPoint point, TimeSpan time, TouchCameraBasis basis)
        => Release(id, point, time, basis, out _);

    internal TouchCameraRequest? Release(int id, ScreenPoint point, TimeSpan time, TouchCameraBasis basis, out bool singleTap)
    {
        singleTap = false;
        if (!_points.ContainsKey(id)) return null;
        Move(id, point);
        point = _points[id];
        var count = Count;
        _points.Remove(id);
        if (_suppressed)
        {
            if (Count == 0) _suppressed = false;
            return null;
        }
        if (count == 2)
        {
            if (_segments.Count != 0) _segments.Last().Closed = true;
            _segments.Enqueue(new(new(_points.Values.Single())));
            Prune();
            return null;
        }
        if (_segments.Count != 0) _segments.Last().Closed = true;
        Prune();
        if (!_tapCandidate) return null;
        _tapCandidate = false;
        if (basis != _downBasis || time - _downTime > TimeSpan.FromMilliseconds(250))
        {
            _firstTap = null;
            return null;
        }
        var previous = _firstTap;
        _recentTap = new(point, time, basis);
        if (previous is not null && previous.Basis == basis && _downTime - previous.Time <= TimeSpan.FromMilliseconds(350)
            && Distance(point, previous.Position) <= 12)
        {
            _firstTap = null; // before entering any external callback
            return new(basis, point, point, 1);
        }
        _firstTap = _recentTap;
        singleTap = true;
        return null;
    }

    internal bool BlocksMouseDoubleClick(ScreenPoint point, TimeSpan time) =>
        _recentTap is { } tap && time - tap.Time <= TimeSpan.FromMilliseconds(350) && Distance(tap.Position, point) <= 12;

    internal void CancelTaps() { _tapCandidate = false; _firstTap = null; _recentTap = null; }

    internal void AbortContacts()
    {
        _suppressed = HasContacts;
        HasStartedDrag = false;
        _segments.Clear();
        _inFlight = null;
        CancelTaps();
    }

    internal void Clear()
    {
        _points.Clear();
        AbortContacts();
    }

    internal Motion? TakeMotion()
    {
        Prune();
        if (_inFlight is not null || !_segments.TryPeek(out var segment) || segment.Settled == segment.Latest) return null;
        return _inFlight = new(segment, segment.Settled, segment.Latest);
    }

    internal bool Owns(Motion motion) => ReferenceEquals(_inFlight, motion)
        && _segments.TryPeek(out var segment) && ReferenceEquals(segment, motion.Segment);

    internal void Settle(Motion motion, bool applied)
    {
        if (!ReferenceEquals(_inFlight, motion)) return;
        if (applied) motion.Segment.Settled = motion.To;
        _inFlight = null;
        Prune();
    }

    private void UpdatePair()
    {
        using var points = _points.Values.GetEnumerator();
        points.MoveNext();
        var a = points.Current;
        points.MoveNext();
        var b = points.Current;
        var distance = Distance(a, b);
        if (!double.IsFinite(distance) || distance < 1) { _segments.Clear(); return; }
        var sample = new Sample(new(a.X / 2 + b.X / 2, a.Y / 2 + b.Y / 2), distance);
        if (_segments.Count == 0) _segments.Enqueue(new(sample));
        else _segments.Last().Latest = sample;
    }

    private void Prune()
    {
        while (_segments.TryPeek(out var segment) && segment.Closed && segment.Settled == segment.Latest
            && !ReferenceEquals(_inFlight?.Segment, segment))
            _segments.Dequeue();
    }

    private static bool IsFinite(ScreenPoint point) => double.IsFinite(point.X) && double.IsFinite(point.Y);
    private static double Distance(ScreenPoint a, ScreenPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
}
