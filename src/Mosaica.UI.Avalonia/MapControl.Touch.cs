using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private readonly MapTouchInteraction _touch = new();
    private readonly Dictionary<int, IPointer> _touchPointers = [];
    private long? _touchTimeOrigin;
    private object? _touchEpoch;
    private object? _touchReservation;
    private TouchCameraBasis? _touchBasis;
    private bool _touchSending;
    private readonly PanInertiaSamples _touchFlickSamples = new();
    private Point? _touchFlickPosition;
    private TouchGlide? _touchGlide;

    private sealed class TouchGlide(MapPanInertia motion, ScreenPoint anchor)
    {
        internal MapPanInertia Motion { get; } = motion;
        internal ScreenPoint Anchor { get; set; } = anchor;
        internal TimeSpan? Start { get; set; }
        internal ScreenPoint Applied { get; set; }
    }

    private TimeSpan TouchTime()
    {
        var now = _animationClock.GetTimestamp();
        return _animationClock.GetElapsedTime(_touchTimeOrigin ??= now, now);
    }

    private bool TouchOwnsInput => _touch.HasContacts || _touch.HasWork || _touchSending;
    private bool IsTouchAdapter(PointerEventArgs e) =>
        e.Pointer.Type == PointerType.Touch && _presentationMode == MapPresentationMode.AdapterLive;
    private MapViewport TouchViewport() => new(Bounds.Width, Bounds.Height, GetRenderScaling());
    private static ScreenPoint ToScreen(Point p) => new(p.X, p.Y);

    private static void ConsumeTouch(PointerEventArgs e) { e.PreventGestureRecognition(); e.Handled = true; }

    private bool HandleTouchPressed(PointerPressedEventArgs e)
    {
        if (!IsTouchAdapter(e)) return false;
        var p = e.GetPosition(this);
        bool stoppedGlide = _touchGlide is not null;
        bool stoppedPan = false;
        if (_disposed || !CanStartPointerInput()) return true;
        if (!_touch.HasContacts) StopTouchGlide();
        if (!_touch.HasContacts && TryActivateAttributionAt(p))
        {
            _touch.CancelTaps();
            ConsumeTouch(e);
            return true;
        }
        if (_presentationAdapter is not { } adapter) return true;
        if (!_touch.HasContacts)
        {
            ResetTouchFlick();
            var epoch = _touchEpoch = new();
            _touchReservation = null;
            ResetWheelInput();
            CancelDoubleClickCandidate();
            stoppedPan = EndPanInertia(commit: true, handToPress: true);
            if (!stoppedPan) RetirePanForTouch();
            if (!ReferenceEquals(_touchEpoch, epoch) || !ReferenceEquals(_presentationAdapter, adapter)
                || adapter.ReadTouchCameraBasis() is not { } basis || basis.Snapshot.Viewport != TouchViewport())
            { ConsumeTouch(e); return true; }
            _touchBasis = basis;
        }
        if (_touchBasis is { } current && !_touch.Contains(e.Pointer.Id)
            && _touch.Press(e.Pointer.Id, ToScreen(p), TouchTime(), current))
        {
            if (_touch.Count == 1 && !_touch.Suppressed && _touchPointers.Count == 0)
            {
                _touchFlickPosition = p;
                _touchClickPress = e.Pointer.IsPrimary && !stoppedGlide && !stoppedPan ? BeginMapClick(e.Pointer, p) : null;
            }
            else
            {
                _touchClickPress = null;
                _touchFlickPosition = null; // A pinch never becomes a flick on finger-up.
                _touchFlickSamples.Clear();
            }
            if (_touch.Count == 2)
            {
                _touchReservation = null;
                InvalidateTouchTopology();
            }
            _touchPointers[e.Pointer.Id] = e.Pointer;
            e.Pointer.Capture(this);
            if (_touch.Suppressed) { _touchReservation = null; RetireTouchPresentation(cancelGeneration: true); }
        }
        ConsumeTouch(e);
        return true;
    }

    private void RetirePanForTouch()
    {
        if (_activePointer is not { } old) return;
        _activePointer = null;
        _inputInteraction.AdvancePanEpoch();
        _inputInteraction.EndPan();
        _panInputCenter = null;
        _previousPointer = default;
        _panInertiaSamples.Clear();
        _interactiveRefresh.CancelWithoutRefresh();
        ClearPendingPanCenter();
        EndResumedDrag(keepPreview: true);
        ClearPanPreview(preserveSingle: true);
        ClearInertiaRelease();
        ClearPressPresentationHold();
        if (ReferenceEquals(old.Captured, this)) old.Capture(null);
    }

    private bool HandleTouchMoved(PointerEventArgs e)
    {
        if (!IsTouchAdapter(e)) return false;
        if (_touchPointers.TryGetValue(e.Pointer.Id, out var pointer) && ReferenceEquals(pointer, e.Pointer))
        {
            var point = e.GetPosition(this);
            RecordTouchFlick(point, TouchTime());
            _touch.Move(pointer.Id, ToScreen(point));
            ScheduleTouchMotion();
            ConsumeTouch(e);
        }
        return true;
    }

    private bool HandleTouchReleased(PointerReleasedEventArgs e)
    {
        if (!IsTouchAdapter(e)) return false;
        if (!_touchPointers.TryGetValue(e.Pointer.Id, out var pointer) || !ReferenceEquals(pointer, e.Pointer)) return true;
        _touchPointers.Remove(pointer.Id);
        var epoch = _touchEpoch;
        var point = e.GetPosition(this);
        var time = TouchTime();
        RecordTouchFlick(point, time);
        var flick = _touchFlickPosition is not null && !_touch.Suppressed && _touch.Count == 1
            ? _touchFlickSamples.AtRelease(time) : null;
        _touchFlickPosition = null;
        _touchFlickSamples.Clear();
        bool singleTap = false;
        var tap = _touchBasis is { } basis
            ? _touch.Release(pointer.Id, ToScreen(point), time, basis, out singleTap) : null;
        var click = _touchClickPress;
        _touchClickPress = null;
        var captured = ReferenceEquals(pointer.Captured, this);
        if (tap is null && epoch is not null && flick is { } motion
            && double.Hypot(motion.Displacement.X, motion.Displacement.Y) >= 4
            && (_touch.HasWork || _touchDisplay is { HasChanged: true }))
            _touchGlide = new(motion, ToScreen(point));
        if (ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
        if (ReferenceEquals(epoch, _touchEpoch))
        {
            if (tap is { } request && request.Expected.Snapshot.Camera.Zoom < request.Expected.Snapshot.ZoomRange.Maximum)
                SubmitTouchMotion(epoch!, request, null);
            else
                ScheduleTouchMotion();
            TryFinishTouchPresentation();
            if (singleTap && captured && click is not null && ReferenceEquals(click.Pointer, pointer))
                FinishMapClick(click, 12);
        }
        ConsumeTouch(e);
        return true;
    }

    private void RecordTouchFlick(Point point, TimeSpan time)
    {
        if (_touchFlickPosition is not { } previous) return;
        _touchFlickSamples.Record(time, new(point.X - previous.X, point.Y - previous.Y));
        _touchFlickPosition = point;
    }

    private void ResetTouchFlick()
    {
        _touchFlickPosition = null;
        _touchFlickSamples.Clear();
        _touchGlide = null;
    }

    private void StopTouchGlide()
    {
        if (_touchGlide is null) return;
        _touchGlide = null;
        if (!_touch.HasWork) _touchReservation = null;
        RequestAdapterInvalidateAfterRender();
        TryFinishTouchPresentation();
    }

    private void HandleTouchCaptureLost(IPointer pointer)
    {
        if (!_touchPointers.TryGetValue(pointer.Id, out var owned) || !ReferenceEquals(pointer, owned)
            || ReferenceEquals(pointer.Captured, this)) return;
        _touchClickPress = null;
        _touchPointers.Remove(pointer.Id);
        ResetTouchFlick();
        _touch.AbortContacts();
        if (_touchBasis is { } basis) _touch.Release(pointer.Id, default, TouchTime(), basis);
        _touchReservation = null;
        RetireTouchPresentation(cancelGeneration: true);
        ResetWheelInput();
    }

    private void CancelTouch(bool releaseContacts)
    {
        _touchClickPress = null;
        ResetTouchFlick();
        _touchEpoch = null;
        _touchReservation = null;
        if (releaseContacts)
        {
            _touchBasis = null;
            _touch.Clear();
            var pointers = _touchPointers.Values.ToArray();
            _touchPointers.Clear();
            foreach (var pointer in pointers)
                if (ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
        }
        else
        {
            _touch.AbortContacts();
        }
        RetireTouchPresentation(cancelGeneration: true);
    }

    private void ScheduleTouchMotion()
    {
        if (_touchSending || (!_touch.HasWork && _touchGlide is null) || _touchEpoch is not { } epoch
            || _touchReservation is not null) return;
        var reservation = _touchReservation = new();
        _animationScheduler.RequestFrame(_ =>
        {
            if (!ReferenceEquals(reservation, _touchReservation) || !ReferenceEquals(epoch, _touchEpoch)) return;
            _touchReservation = null;
            if (_touchBasis is not { } basis) return;
            if (_touch.TakeMotion() is { } motion)
                SubmitTouchMotion(epoch, new(basis, motion.From.Anchor, motion.To.Anchor, motion.ZoomDelta), motion);
            else if (_touchGlide is { } glide)
            {
                var now = TouchTime();
                var elapsed = now - (glide.Start ??= now);
                var displacement = glide.Motion.At(elapsed);
                var from = glide.Anchor;
                var to = new ScreenPoint(from.X + displacement.X - glide.Applied.X, from.Y + displacement.Y - glide.Applied.Y);
                glide.Applied = displacement;
                glide.Anchor = to;
                if (elapsed >= glide.Motion.Duration)
                {
                    _touchGlide = null;
                    RequestAdapterInvalidateAfterRender();
                }
                if (from != to) SubmitTouchMotion(epoch, new(basis, from, to, 0), null);
                else
                {
                    ScheduleTouchMotion();
                    TryFinishTouchPresentation();
                }
            }
        });
    }

    private void SubmitTouchMotion(object epoch, TouchCameraRequest request, MapTouchInteraction.Motion? motion)
    {
        if (_touchSending || _presentationAdapter is not { } adapter) return;
        _touchSending = true;
        try
        {
            bool Owns() => ReferenceEquals(epoch, _touchEpoch) && ReferenceEquals(adapter, _presentationAdapter)
                && !_disposed && adapter.IsInputEnabled && request.Expected.Snapshot.Viewport == TouchViewport()
                && !_touch.Suppressed && (motion is null || _touch.Owns(motion));
            if (!Owns() || adapter.ReadTouchCameraBasis() != request.Expected)
            { CancelTouch(releaseContacts: false); return; }
            BeginTouchPresentation(adapter, request.Expected.Snapshot);
            if (!Owns())
            {
                if (motion is not null) _touch.Settle(motion, applied: false);
                return;
            }
            var result = adapter.RequestTouchCamera(request, Owns);
            if (!ReferenceEquals(epoch, _touchEpoch) || _touch.Suppressed) return;
            if (result is { Outcome: ConditionalCameraOutcome.Applied or ConditionalCameraOutcome.NoOp } settled)
            {
                _touchBasis = settled.Basis;
                if (motion is not null) _touch.Settle(motion, applied: true);
                UpdateTouchPresentation(settled.Basis.Snapshot);
                if (settled.Outcome == ConditionalCameraOutcome.NoOp && _touchDisplay is { HasChanged: false })
                    RetireTouchPresentation();
            }
            else if (result is null && motion is not null && !_touch.Owns(motion))
                _touch.Settle(motion, applied: false); // a newer topology owns the unsent work
            else
                CancelTouch(releaseContacts: false);
        }
        finally
        {
            _touchSending = false;
            ScheduleTouchMotion();
            TryFinishTouchPresentation();
        }
    }
}
