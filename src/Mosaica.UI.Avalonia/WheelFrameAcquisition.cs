using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // UI-owned receipt for a successful, still-selected zoom presentation.
    // Worker code only owns a candidate; it never touches the composition box.
    private sealed class WheelAcquisitionTarget(AvaloniaMapPresentationAdapter adapter,
        object session, ulong input, MapSnapshot snapshot, PresentationPacket packet, bool retainsOverlay = false)
    {
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal object Session { get; } = session;
        internal ulong Input { get; } = input;
        internal MapSnapshot Snapshot { get; } = snapshot;
        internal PresentationPacket Packet { get; set; } = packet;
        internal bool RetainsOverlay { get; } = retainsOverlay;
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? LastRequest { get; set; }
        internal bool Retried { get; set; }
    }

    // The untransformed predecessor can still be displayed while a regular
    // frame is acquired. This is not evidence that a transformed overlay or
    // a new hit-test ticket can be published.
    private sealed record RetainedOverlayWheel(AvaloniaMapPresentationAdapter Adapter,
        object Session, ulong Input, MapSnapshot Before, PresentationPacket Packet);

    private RetainedOverlayWheel? _retainedOverlayWheel;
    private WheelAcquisitionTarget? _wheelAcquisitionTarget;
    private FrameAcquisition? _wheelFrameAcquisition;
    private FrameAcquisition? _discardedWheelRequest;
    private bool _wheelAcquisitionCleanup;
    internal Action<Mosaica.Hosting.Skia.MultiSourceMapFrame>? WheelCandidateBuiltForTesting { get; set; }

    internal void InvalidateWheelFrameAcquisition(bool terminal = false, bool keepRetainedOverlay = false)
    {
        if (!keepRetainedOverlay) _retainedOverlayWheel = null;
        _wheelAcquisitionTarget = null;
        if (terminal) _discardedWheelRequest = null;
        if (_wheelFrameAcquisition is not { } work) return;
        if (!_wheelAcquisitionCleanup && work.Task?.IsCompleted == true)
            DiscardWheelAcquisition(work, terminal: terminal);
        else
            ReleaseWheelCandidate(work);
        // Keep the slot until Task has actually ended, even across Detach or
        // replacement of the adapter. Invalidation is not cancellation of CPU work.
    }

    internal void InvalidateWheelFrameAcquisitionForSnapshot(MapSnapshot snapshot)
    {
        if (!ReferenceEquals(_wheelAcquisitionTarget?.Snapshot, snapshot))
            InvalidateWheelFrameAcquisition(keepRetainedOverlay: _retainedOverlayWheel is { } retained
                && AppliesRetainedOverlayWheel(retained, snapshot) && MatchesRetainedOverlaySnapshot(retained, snapshot));
    }

    private static bool MatchesRetainedOverlaySnapshot(RetainedOverlayWheel retained, MapSnapshot snapshot) =>
        snapshot.IsRunning && retained.Before.SameMapPreviewInputs(snapshot);

    private static bool AppliesRetainedOverlayWheel(RetainedOverlayWheel retained, MapSnapshot snapshot) =>
        retained.Adapter.InputSequenceForTesting == retained.Input && retained.Adapter.AppliesCurrentImageInput(snapshot);

    private bool TryGetRetainedOverlayWheel(out RetainedOverlayWheel retained, out MapSnapshot snapshot)
    {
        if (_retainedOverlayWheel is { } hold
            && hold.Adapter.SnapshotForTesting is { } current
            && (current.SameMapPosition(hold.Before) || AppliesRetainedOverlayWheel(hold, current))
            && MatchesRetainedOverlaySnapshot(hold, current)
            && !_disposed && this.IsAttachedToVisualTree() && !_isPanning && !_panFinalFramePending
            && _panPreviewImage is null && HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting
            && _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active }
            && IsCurrentWheelInput(hold.Session, hold.Adapter, current, hold.Input)
            && MatchesWheelPresentation(hold.Packet) && !hold.Packet.Images.IsClosed
            && hold.Packet.Position.LogicalSize == new SizeD(Bounds.Width, Bounds.Height)
            && hold.Packet.Position.DeviceScale == GetRenderScaling())
        {
            retained = hold;
            snapshot = current;
            return true;
        }
        retained = null!;
        snapshot = null!;
        return false;
    }

    private bool TryStartRetainedOverlayWheel()
    {
        if (!TryGetRetainedOverlayWheel(out var hold, out var snapshot)) return false;
        // Give the established S5 path the first opportunity during a render
        // retry, just as during Apply. If it cannot safely transform the image,
        // reuse the existing worker with the untransformed predecessor.
        RetryPendingWheelOverlayPreview();
        if (_wheelAcquisitionTarget is { } preview && IsCurrentWheelAcquisitionTarget(preview)) return true;
        if (!TryGetRetainedOverlayWheel(out hold, out snapshot)) return false;
        if (hold.Adapter.GetAcquisitionRequest() is { } request && ReferenceEquals(request.Snapshot, snapshot)
            && AppliesRetainedOverlayWheel(hold, snapshot))
        {
            _wheelAcquisitionTarget = new(hold.Adapter, hold.Session, hold.Input, snapshot, hold.Packet, retainsOverlay: true);
            return true;
        }
        return hold.Adapter.IsRetainedOverlayWheelApplyPending(hold.Input);
    }

    private bool IsCurrentWheelAcquisitionTarget(WheelAcquisitionTarget target) =>
        ReferenceEquals(_wheelAcquisitionTarget, target)
        && !_disposed && this.IsAttachedToVisualTree() && !_isPanning && !_panFinalFramePending
        && _panPreviewImage is null && HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting
        && IsCurrentWheelInput(target.Session, target.Adapter, target.Snapshot, target.Input)
        && target.Adapter.IsRasterSnapshotCurrent(target.Snapshot)
        && MatchesWheelPresentation(target.Packet) && !target.Packet.Images.IsClosed
        && target.Packet.Position.LogicalSize == new SizeD(Bounds.Width, Bounds.Height)
        && target.Packet.Position.DeviceScale == GetRenderScaling();

    private bool HoldRunningWheelAcquisition()
    {
        if (_wheelAcquisitionCleanup) return true;
        if (_wheelFrameAcquisition is not { } work || work.Task?.IsCompleted == true) return false;
        if (!IsCurrentWheelAcquisitionTarget((WheelAcquisitionTarget)work.Epoch))
            ReleaseWheelCandidate(work);
        return true;
    }

    // Called only after TryAcquirePanFrame declined. Never starts a second
    // job, even if input or lifecycle has already invalidated the first.
    private bool TryStartWheelFrame()
    {
        if (_wheelFrameAcquisition is not null || _frameAcquisition is not null || _heldFrameAcquisition is not null)
            return true;
        var retained = _retainedOverlayWheel;
        if ((_wheelAcquisitionTarget is not { } active || !IsCurrentWheelAcquisitionTarget(active))
            && !TryStartRetainedOverlayWheel())
        {
            // A composition transfer can reenter with a different input.
            if (_retainedOverlayWheel is { } newer && !ReferenceEquals(newer, retained)) return true;
            _retainedOverlayWheel = null;
            return false;
        }
        if (_wheelAcquisitionTarget is not { } target || !IsCurrentWheelAcquisitionTarget(target)) return true;
        using var lease = target.Packet.Images.TryAcquire();
        if (lease is null || lease.Value.Scene is not null || !IsCurrentWheelAcquisitionTarget(target)) return false;
        if (target.Adapter.GetAcquisitionRequest() is not { } request || !target.Adapter.IsRasterSnapshotCurrent(target.Snapshot))
        {
            if (!target.RetainsOverlay || target.Adapter.IsRetainedOverlayWheelApplyPending(target.Input)) return true;
            _retainedOverlayWheel = null;
            _wheelAcquisitionTarget = null;
            return false;
        }
        if (target.LastRequest == request)
            return true;
        if (target.Adapter.AllowFrameCandidateAcquisitionForTesting?.Invoke() == false) return true;
        if (!IsCurrentWheelAcquisitionTarget(target) || target.Adapter.GetAcquisitionRequest() != request) return true;

        var work = new FrameAcquisition(target.Adapter, request, target, Bounds.Size, GetRenderScaling(),
            panning: false, bufferGeneration: null);
        target.LastRequest = request;
        _wheelFrameAcquisition = work;
        Dispatcher.UIThread.ShutdownStarted += work.Shutdown;
        work.Task = Task.Run(() =>
        {
            try
            {
                if (work.IsValid)
                {
                    var result = work.Adapter.TryAcquireRequestedCandidate(work.Request);
                    try { if (result is not null) WheelCandidateBuiltForTesting?.Invoke(result.Frame); }
                    finally { work.Store(result); }
                }
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                work.Error = error;
            }
        });
        _ = work.Task.ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(() => OnWheelAcquisitionCompleted(work)); }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                try { work.Invalidate(abandonBuffer: false); }
                finally { work.Adapter.RecordRenderStageFault(error); }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return true;
    }

    private void OnWheelAcquisitionCompleted(FrameAcquisition work)
    {
        if (!ReferenceEquals(_wheelFrameAcquisition, work)) return;
        var target = (WheelAcquisitionTarget)work.Epoch;
        if (!work.IsValid || !IsCurrentWheelAcquisitionTarget(target))
            DiscardWheelAcquisition(work);
        else if (work.Adapter.GetAcquisitionRequest() is not null || FailedBeforeIssuingRetainedCandidate(work, target))
            RequestAdapterInvalidate();
    }

    private static bool FailedBeforeIssuingRetainedCandidate(FrameAcquisition work, WheelAcquisitionTarget target) =>
        target.RetainsOverlay && work.Error is not null && work.IssuedIdentity is null;

    private bool TryTakeWheelFrame(out AdapterFrameCandidate? candidate)
    {
        candidate = null;
        if (_wheelFrameAcquisition is not { } work) return false;
        if (work.Task?.IsCompleted != true) return true;

        var target = (WheelAcquisitionTarget)work.Epoch;
        var current = work.IsValid && IsCurrentWheelAcquisitionTarget(target);
        var request = work.Adapter.GetAcquisitionRequest();
        var preIssueFailure = FailedBeforeIssuingRetainedCandidate(work, target);
        if (current && request is null && (!preIssueFailure || work.Adapter.IsRetainedOverlayWheelApplyPending(target.Input)))
            return true;

        if (current && work.Error is { } error)
        {
            work.Adapter.RecordRenderStageFault(error);
            if (preIssueFailure && (request is null || request == work.Request))
            {
                RetryOrReleaseFailedRetainedWheel(work, target);
                return true;
            }
        }
        var result = work.Take();
        if (result is not null) result = work.Adapter.RefreshRasterSnapshot(result);
        if (current && work.Error is null && request is { } latest && result is not null
            && latest.Generation == work.Request.Generation && latest.Submission == work.Request.Submission
            && work.Adapter.IsRasterSnapshotCurrent(work.Request.Snapshot)
            && ReferenceEquals(latest.Snapshot, result.Snapshot)
            && latest.Sequence == result.Identity.InvalidationSequence
            && work.Adapter.IsSeparatedFrameCurrent(result.Identity)
            && MatchesWheelFrameViewport(result.Frame.Viewport, latest.Snapshot)
            && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale
            && IsCurrentWheelAcquisitionTarget(target))
        {
            ReleaseWheelAcquisitionSlot(work);
            if (target.RetainsOverlay && !result.Identity.IsComplete)
            {
                // Progress candidates consume this request normally. Preserve
                // the predecessor until the next frame-ready notification.
                result.Frame.Dispose();
                return true;
            }
            candidate = result;
            return true;
        }

        DiscardWheelAcquisition(work, result);
        return true;
    }

    private void RetryOrReleaseFailedRetainedWheel(FrameAcquisition work, WheelAcquisitionTarget target)
    {
        try { ReleaseWheelCandidate(work); }
        finally { ReleaseWheelAcquisitionSlot(work); }
        if (!IsCurrentWheelAcquisitionTarget(target)) return;

        // Unlike discarded issued candidates, a pre-issue fault has no
        // IssuedIdentity to drive WaitForWheelRetry. Renew this exact live
        // request at most once. If that fails again, release the suppression
        // and let the ordinary acquisition path have the next render.
        if (!target.Retried && target.Adapter.GetAcquisitionRequest() == work.Request)
        {
            target.Retried = true;
            if (target.Adapter.RetryAcquisition(work.Request))
            {
                target.LastRequest = null;
                return;
            }
        }
        if (target.Adapter.GetAcquisitionRequest() is { } live && live != work.Request)
        {
            RequestAdapterInvalidateAfterRender();
            return;
        }
        _retainedOverlayWheel = null;
        _wheelAcquisitionTarget = null;
        RequestAdapterInvalidateAfterRender();
    }

    private static bool MatchesWheelFrameViewport(ViewportSnapshot viewport, MapSnapshot snapshot) =>
        viewport.Camera == new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero)
        && viewport.Metrics.DeviceScale == snapshot.Viewport.DeviceScale
        && viewport.Metrics.LogicalSize.Width >= snapshot.Viewport.Width
        && viewport.Metrics.LogicalSize.Height >= snapshot.Viewport.Height;

    private void DiscardWheelAcquisition(FrameAcquisition work, AdapterFrameCandidate? taken = null, bool terminal = false)
    {
        // No fallback can acquire until the worker has finished and any
        // candidate still owned by it has been released.
        try { ReleaseWheelCandidate(work, taken); }
        finally { ReleaseWheelAcquisitionSlot(work); }
        var target = (WheelAcquisitionTarget)work.Epoch;
        if (!terminal && !_disposed && this.IsAttachedToVisualTree() && _presentationAdapter is { } adapter
            && adapter.IsInputEnabled)
        {
            if (ReferenceEquals(adapter, work.Adapter) && ReferenceEquals(_compositionSession, target.Session)
                && !target.Retried && work.IssuedIdentity is not null)
                _discardedWheelRequest = work;
            if (_compositionSession is not null && adapter.GetAcquisitionRequest() is { } live
                && (_discardedWheelRequest is not null || live != work.Request || !IsCurrentWheelAcquisitionTarget(target)))
                RequestAdapterInvalidateAfterRender();
        }
    }

    // A discarded candidate may already have consumed the host sequence. Wait
    // for a newer input to settle: a no-op can leave exactly that request live.
    private bool WaitForWheelRetry()
    {
        if (_discardedWheelRequest is not { IssuedIdentity: { } issued } work) return false;
        var target = (WheelAcquisitionTarget)work.Epoch;
        var adapter = work.Adapter;
        if (_disposed || !this.IsAttachedToVisualTree() || !ReferenceEquals(_presentationAdapter, adapter)
            || !ReferenceEquals(_compositionSession, target.Session) || !adapter.IsInputEnabled
            || Bounds.Size != work.Bounds || GetRenderScaling() != work.Scale
            || !adapter.IsRasterSnapshotCurrent(target.Snapshot))
        {
            _discardedWheelRequest = null;
            return false;
        }

        if (adapter.GetAcquisitionRequest() is not { } live) return true;
        if (issued.SessionGeneration != live.Generation || issued.SubmissionRevision != live.Submission
            || issued.InvalidationSequence != live.Sequence
            || (_adapterFrameIdentity is { } accepted && accepted.SnapshotRevision == issued.SnapshotRevision
                && accepted.SessionGeneration == issued.SessionGeneration && accepted.SubmissionRevision == issued.SubmissionRevision
                && accepted.InvalidationSequence >= issued.InvalidationSequence))
        {
            _discardedWheelRequest = null;
            return false;
        }

        if (adapter.HasUnappliedPresentationInput) return true;
        _discardedWheelRequest = null;
        target.Retried = true;
        return adapter.RetryAcquisition(live);
    }

    private void ReleaseWheelCandidate(FrameAcquisition work, AdapterFrameCandidate? taken = null)
    {
        var prior = _wheelAcquisitionCleanup;
        _wheelAcquisitionCleanup = true;
        try { taken?.Frame.Dispose(); }
        finally
        {
            try { work.Invalidate(abandonBuffer: false); }
            finally { _wheelAcquisitionCleanup = prior; }
        }
    }

    private void ReleaseWheelAcquisitionSlot(FrameAcquisition work)
    {
        Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
        if (ReferenceEquals(_wheelFrameAcquisition, work)) _wheelFrameAcquisition = null;
    }

    private void ResumeWheelFrameAcquisition()
    {
        if (_retainedOverlayWheel is not null
            || ((_wheelFrameAcquisition?.Task?.IsCompleted == true || _discardedWheelRequest is not null)
                && _presentationAdapter?.GetAcquisitionRequest() is not null))
            RequestAdapterInvalidateSafe();
    }
}
