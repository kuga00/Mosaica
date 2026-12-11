using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia;

// While the compositor shows a held map, the current request is acquired on
// the existing worker instead of synchronously inside UI Render. There is one
// acquisition at a time across the pan, wheel and held slots. A request key
// that has been acquired is not acquired again; a readiness notification
// advances the session's sequence and therefore the key.
public sealed partial class MapControl
{
    private sealed record HeldAcquisitionEpoch(object Session);

    private FrameAcquisition? _heldFrameAcquisition;
    private AvaloniaMapPresentationAdapter.AcquisitionRequest? _heldLastRequest;
    // The pending-center intent this hold yielded its acquisition to, with the
    // hold generation at that time. If its post ends without a submission, the
    // same generation's acquisition is resumed once.
    private (object Intent, long Generation)? _heldYield;
    internal int HeldYieldResumesForTesting { get; private set; }
    internal int HeldAcquisitionStartsForTesting { get; private set; }
    internal bool HeldAcquisitionRunningForTesting => _heldFrameAcquisition is not null;

    private void InvalidateHeldFrameAcquisition()
    {
        _heldLastRequest = null;
        _heldYield = null;
        // Invalidation is not cancellation: keep the slot until the task ends.
        _heldFrameAcquisition?.Invalidate(abandonBuffer: false);
    }

    private bool TryStartHeldFrame()
    {
        // A running held job owns the only slot even after its hold ended.
        if (_heldFrameAcquisition is not null) return true;
        if (!IsCompositionHoldDisplayed || _presentationAdapter is not { } adapter
            || _compositionSession is not { } session) return false;
        // A live drag pending-center intent that the post at the end of this
        // Render can submit owns its request: wait for that post. Otherwise (a
        // stale intent, or one blocked on an outstanding pan buffer) acquire on
        // the worker as usual; never fall back to a synchronous acquisition.
        if (_pendingPanCenter is { } pending && IsCurrentPanCenterContext(pending) && HasFreePanCenterSlots(pending))
        {
            _heldYield = (pending, _compositionHold?.Generation ?? 0);
            return true;
        }
        if (_frameAcquisition is not null || _wheelFrameAcquisition is not null) return true;
        if (adapter.GetAcquisitionRequest() is not { } request) return true;
        // The session issues a frame once per sequence (MultiSourceMapSession
        // AcquireFrame), so acquiring the same key again yields nothing.
        if (request == _heldLastRequest) return true;
        if (adapter.AllowFrameCandidateAcquisitionForTesting?.Invoke() == false) return true;

        var work = new FrameAcquisition(adapter, request, new HeldAcquisitionEpoch(session), Bounds.Size,
            GetRenderScaling(), panning: false, bufferGeneration: null);
        _heldLastRequest = request;
        _heldFrameAcquisition = work;
        HeldAcquisitionStartsForTesting++;
        Dispatcher.UIThread.ShutdownStarted += work.Shutdown;
        work.Task = Task.Run(() =>
        {
            try
            {
                if (work.IsValid) work.Store(work.Adapter.TryAcquireRequestedCandidate(work.Request));
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                work.Error = error;
            }
        });
        _ = work.Task.ContinueWith(_ =>
        {
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && ReferenceEquals(_heldFrameAcquisition, work)) RequestAdapterInvalidateSafe();
                });
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                try { work.Invalidate(abandonBuffer: false); }
                finally { work.Adapter.RecordRenderStageFault(error); }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return true;
    }

    // Called after a pending-center post ran. A post that consumed the intent
    // this hold yielded to, but submitted nothing, must not leave the hold
    // waiting: resume this generation's acquisition once. A stale intent or a
    // later generation does nothing.
    private void AfterPendingPanCenterPost(object intent, bool submitted)
    {
        if (_heldYield is not { } yield || !ReferenceEquals(yield.Intent, intent)
            || ReferenceEquals(_pendingPanCenter, intent)) return;
        _heldYield = null;
        if (submitted || _compositionHold?.Generation != yield.Generation || _disposed
            || !this.IsAttachedToVisualTree()) return;
        HeldYieldResumesForTesting++;
        RequestAdapterInvalidateSafe();
    }

    // True with null: the held job is still running, render nothing new.
    // False: no held job (or it ended without a usable candidate).
    private bool TryTakeHeldFrame(out AdapterFrameCandidate? candidate)
    {
        candidate = null;
        if (_heldFrameAcquisition is not { } work) return false;
        if (work.Task?.IsCompleted != true) return true;
        _heldFrameAcquisition = null;
        Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
        var result = work.Take();
        if (work.Error is { } error) work.Adapter.RecordRenderStageFault(error);
        var adapter = _presentationAdapter;
        if (result is not null && work.IsValid && ReferenceEquals(adapter, work.Adapter)
            && work.Epoch is HeldAcquisitionEpoch epoch && ReferenceEquals(epoch.Session, _compositionSession)
            && adapter.GetAcquisitionRequest() is { } latest && latest == work.Request
            && ReferenceEquals(result.Snapshot, latest.Snapshot)
            && latest.Sequence == result.Identity.InvalidationSequence
            && adapter.IsFrameCurrent(result.Identity)
            // A pan buffer frame is centered on the buffer, not the camera: hand
            // it to the ordinary adoption, as the synchronous path did.
            && (MatchesWheelFrameViewport(result.Frame.Viewport, latest.Snapshot) || adapter.IsPanBufferCandidate(result))
            && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale)
        {
            candidate = result;
            return true;
        }
        result?.Frame.Dispose();
        return false;
    }
}
