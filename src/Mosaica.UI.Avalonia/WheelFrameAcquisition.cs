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
        object session, ulong input, MapSnapshot snapshot, PresentationPacket packet)
    {
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal object Session { get; } = session;
        internal ulong Input { get; } = input;
        internal MapSnapshot Snapshot { get; } = snapshot;
        internal PresentationPacket Packet { get; } = packet;
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? LastRequest { get; set; }
        internal bool Retried { get; set; }
    }

    private WheelAcquisitionTarget? _wheelAcquisitionTarget;
    private FrameAcquisition? _wheelFrameAcquisition;
    private FrameAcquisition? _discardedWheelRequest;
    private bool _wheelAcquisitionCleanup;
    internal Action<Mosaica.Hosting.Skia.MultiSourceMapFrame>? WheelCandidateBuiltForTesting { get; set; }

    internal void InvalidateWheelFrameAcquisition(bool terminal = false)
    {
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
            InvalidateWheelFrameAcquisition();
    }

    private bool IsCurrentWheelAcquisitionTarget(WheelAcquisitionTarget target) =>
        ReferenceEquals(_wheelAcquisitionTarget, target)
        && !_disposed && this.IsAttachedToVisualTree() && !_isPanning && !_panFinalFramePending
        && _panPreviewImage is null && HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting
        && IsCurrentWheelInput(target.Session, target.Adapter, target.Snapshot, target.Input)
        && ReferenceEquals(target.Adapter.SnapshotForTesting, target.Snapshot)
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
        if (_wheelFrameAcquisition is not null || _frameAcquisition is not null) return true;
        if (_wheelAcquisitionTarget is not { } target || !IsCurrentWheelAcquisitionTarget(target)) return false;
        using var lease = target.Packet.Images.TryAcquire();
        if (lease is null || lease.Value.Scene is not null || !IsCurrentWheelAcquisitionTarget(target)) return false;
        if (target.Adapter.GetAcquisitionRequest() is not { } request
            || !ReferenceEquals(request.Snapshot, target.Snapshot) || target.LastRequest == request)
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
        if (!work.IsValid || !IsCurrentWheelAcquisitionTarget((WheelAcquisitionTarget)work.Epoch))
            DiscardWheelAcquisition(work);
        else if (work.Adapter.GetAcquisitionRequest() is not null)
            RequestAdapterInvalidate();
    }

    private bool TryTakeWheelFrame(out AdapterFrameCandidate? candidate)
    {
        candidate = null;
        if (_wheelFrameAcquisition is not { } work) return false;
        if (work.Task?.IsCompleted != true) return true;

        var target = (WheelAcquisitionTarget)work.Epoch;
        var current = work.IsValid && IsCurrentWheelAcquisitionTarget(target);
        var request = work.Adapter.GetAcquisitionRequest();
        if (current && request is null) return true; // a coherent Apply has not completed

        if (current && work.Error is { } error) work.Adapter.RecordRenderStageFault(error);
        var result = work.Take();
        if (current && work.Error is null && request is { } latest && result is not null
            && latest.Generation == work.Request.Generation && latest.Submission == work.Request.Submission
            && ReferenceEquals(latest.Snapshot, work.Request.Snapshot)
            && ReferenceEquals(latest.Snapshot, result.Snapshot)
            && latest.Sequence == result.Identity.InvalidationSequence
            && work.Adapter.IsSeparatedFrameCurrent(result.Identity)
            && MatchesWheelFrameViewport(result.Frame.Viewport, latest.Snapshot)
            && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale
            && IsCurrentWheelAcquisitionTarget(target))
        {
            ReleaseWheelAcquisitionSlot(work);
            candidate = result;
            return true;
        }

        DiscardWheelAcquisition(work, result);
        return true;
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
            || !ReferenceEquals(adapter.SnapshotForTesting, target.Snapshot))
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
        if ((_wheelFrameAcquisition?.Task?.IsCompleted == true || _discardedWheelRequest is not null)
            && _presentationAdapter?.GetAcquisitionRequest() is not null)
            RequestAdapterInvalidateSafe();
    }
}
