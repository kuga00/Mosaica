using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Rendering;

namespace Mosaica.UI.Wpf;

internal sealed partial class WpfMap
{
    private readonly MapTouchInteraction _touch = new();
    private readonly TouchFlick _touchFlick = new();
    private readonly Dictionary<int, TouchDevice> _touchDevices = [];
    private readonly long _touchClockOrigin = Stopwatch.GetTimestamp();
    private TouchCameraBasis? _touchBasis;
    private ulong _touchEpoch;
    private bool _touchChanged;
    private bool _touchSending;
    private bool _touchRendering;
    private TimeSpan? _lastTouchFrame;

    private bool HasTouchInput => _touch.HasContacts || _touch.HasWork;
    private bool TouchOwnsInput => HasTouchInput || _touchSending;
    internal bool IsTouchSuppressed => _touch.Suppressed;

    private TimeSpan TouchTime() => Stopwatch.GetElapsedTime(_touchClockOrigin);

    private bool BlockMouseForTouch(MouseEventArgs e)
    {
        if (!TouchOwnsInput && e.StylusDevice?.TabletDevice.Type != TabletDeviceType.Touch) return false;
        e.Handled = true;
        return true;
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        if (LeaveTouchToLink(e.TouchDevice.Id, e.OriginalSource)) return;
        e.Handled = true;
        var device = e.TouchDevice;
        if (_closing || _touchDevices.ContainsKey(device.Id)) return;

        var canClick = !_touch.HasContacts && !_touchFlick.IsGliding && _glide is null && !_input.IsPanning;
        _touchClick = null;
        if (!_touch.HasContacts)
        {
            var epoch = ++_touchEpoch;
            StopTouchGlide();
            if (!IsCurrentTouchEpoch(epoch)) return;
            StopGlide();
            if (!IsCurrentTouchEpoch(epoch)) return;
            CancelDoubleClick();
            if (!IsCurrentTouchEpoch(epoch)) return;
            if (_input.IsPanning)
            {
                EndPan();
                if (!IsCurrentTouchEpoch(epoch)) return;
                if (IsMouseCaptured) ReleaseMouseCapture();
            }
            if (!IsCurrentTouchEpoch(epoch)) return;

            _input.ResetWheel();
            _touchFlick.Clear();
            _touchChanged = false;
            _touchBasis = _adapter.TouchCameraInput.Read();
        }

        var point = ToScreen(e.GetTouchPoint(this).Position);
        var time = TouchTime();
        if (_touchBasis is not { } basis || !_touch.Press(device.Id, point, time, basis)) return;
        _touchFlick.Press(point, time, _touch.Count, _touch.Suppressed, _touchDevices.Count != 0, unchecked((uint)e.Timestamp));
        if (canClick) _touchClick = BeginClick(point, 12);
        _touchDevices.Add(device.Id, device);
        device.Deactivated += OnTouchDeactivated;
        if (!CaptureTouch(device) || _touch.Suppressed) CancelTouch();
        else UpdateTouchRendering();
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (_linkTouches.Contains(e.TouchDevice.Id)) return;
        e.Handled = true;
        if (_closing || !OwnsTouch(e.TouchDevice)) return;

        var point = ToScreen(e.GetTouchPoint(this).Position);
        if (_touchFlick.IsSampling) _touchFlick.Move(point, TouchTime(), unchecked((uint)e.Timestamp));
        _touch.Move(e.TouchDevice.Id, point);
        UpdateTouchRendering();
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        if (_linkTouches.Remove(e.TouchDevice.Id)) return;
        e.Handled = true;
        var device = e.TouchDevice;
        if (_closing || !OwnsTouch(device) || _touchBasis is not { } basis) return;

        var epoch = _touchEpoch;
        var point = ToScreen(e.GetTouchPoint(this).Position);
        var time = TouchTime();
        var flick = _touchFlick.SampleRelease(point, time, _touch.Count, _touch.Suppressed, unchecked((uint)e.Timestamp));
        var tap = _touch.Release(device.Id, point, time, basis, out var singleTap);
        var press = _touchClick;
        _touchClick = null;
        var captured = ReferenceEquals(device.Captured, this);
        _touchFlick.StartGlide(flick, point, tap is not null, _touch.HasStartedDrag, _touch.HasWork, _touchChanged);
        ForgetTouch(device);
        if (captured) ReleaseTouchCapture(device);
        if (!IsCurrentTouchEpoch(epoch)) return;
        if (tap is { } request && basis.Snapshot.Camera.Zoom < basis.Snapshot.ZoomRange.Maximum)
            SendTouch(epoch, request);
        else
        {
            FinishTouchFrame();
            if (singleTap && captured) QueueClick(press);
        }
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        if (!_closing && OwnsTouch(e.TouchDevice) && !ReferenceEquals(e.TouchDevice.Captured, this))
            CancelTouch();
    }

    private void OnTouchDeactivated(object? sender, EventArgs e)
    {
        // An uncaptured finger can lift outside this map's routed input.
        if (_closing || sender is not TouchDevice device || !OwnsTouch(device)) return;
        CancelTouch();
        if (!OwnsTouch(device)) return;
        ForgetTouch(device);
        if (_touchBasis is { } basis) _touch.Release(device.Id, default, TouchTime(), basis);
        FinishTouchFrame();
    }

    private bool OwnsTouch(TouchDevice device) =>
        _touchDevices.TryGetValue(device.Id, out var tracked) && ReferenceEquals(tracked, device);

    private bool IsCurrentTouchEpoch(ulong epoch) => !_closing && epoch == _touchEpoch;

    private void ForgetTouch(TouchDevice device)
    {
        _touchDevices.Remove(device.Id);
        device.Deactivated -= OnTouchDeactivated;
    }

    private void UpdateTouchRendering()
    {
        var pending = !_closing && (_touch.HasWork || _touchFlick.IsGliding);
        if (pending == _touchRendering) return;
        _touchRendering = pending;
        if (pending) CompositionTarget.Rendering += TickTouch;
        else CompositionTarget.Rendering -= TickTouch;
    }

    private void TickTouch(object? sender, EventArgs e)
    {
        if (_closing || !_touchRendering || _touchSending || _touchBasis is not { } basis
            || e is not RenderingEventArgs frame || _lastTouchFrame == frame.RenderingTime)
            return;
        _lastTouchFrame = frame.RenderingTime;

        var motion = _touch.TakeMotion();
        if (motion is not null)
            SendTouch(_touchEpoch, new(basis, motion.From.Anchor, motion.To.Anchor, motion.ZoomDelta), motion);
        else if (_touchFlick.Advance(TouchTime()) is { } step && step.From != step.To)
            SendTouch(_touchEpoch, new(basis, step.From, step.To, 0));
        else
            FinishTouchFrame();
    }

    private void SendTouch(ulong epoch, TouchCameraRequest request, MapTouchInteraction.Motion? motion = null)
    {
        var wasSending = _touchSending;
        _touchSending = true;
        try
        {
            var result = _adapter.SubmitTouch(request);
            if (!IsCurrentTouchEpoch(epoch)) return;
            if (result is { Outcome: ConditionalCameraOutcome.Applied or ConditionalCameraOutcome.NoOp } accepted)
            {
                _touchBasis = accepted.Basis;
                _touchChanged |= accepted.Outcome == ConditionalCameraOutcome.Applied;
                if (motion is not null) _touch.Settle(motion, applied: true);
            }
            else
                CancelTouch();
        }
        catch (Exception error)
        {
            if (IsCurrentTouchEpoch(epoch)) CancelTouch();
            ReportFault(error);
        }
        finally
        {
            _touchSending = wasSending;
            if (IsCurrentTouchEpoch(epoch)) FinishTouchFrame();
        }
    }

    private void FinishTouchFrame()
    {
        UpdateTouchRendering();
        if (!_closing && !IsPanning) _adapter.EndPan();
    }

    private void StopTouchGlide()
    {
        if (!_touchFlick.StopGlide()) return;
        FinishTouchFrame();
    }

    private void CancelTouch(bool releaseCaptures = false)
    {
        var wasActive = TouchOwnsInput || _touchFlick.IsGliding;
        _touchEpoch++;
        _touchClick = null;
        _touchFlick.Clear();
        _touchChanged = false;
        if (releaseCaptures)
        {
            var devices = _touchDevices.Values.ToArray();
            _touch.Clear();
            _touchDevices.Clear();
            _touchBasis = null;
            foreach (var device in devices)
            {
                device.Deactivated -= OnTouchDeactivated;
                if (ReferenceEquals(device.Captured, this)) ReleaseTouchCapture(device);
            }
        }
        else
            _touch.AbortContacts();

        UpdateTouchRendering();
        if (wasActive && !_closing) _adapter.EndPan();
    }
}
