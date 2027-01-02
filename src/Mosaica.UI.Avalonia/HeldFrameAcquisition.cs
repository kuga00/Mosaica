using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia;

// Held and ordinary frames (including startup without a compositor) share
// one worker slot instead of building synchronously inside UI Render. There is one
// acquisition at a time across the pan, wheel and held slots. A request key
// that has been acquired is not acquired again; a readiness notification
// advances the session's sequence and therefore the key.
public sealed partial class MapControl
{
    private sealed record HeldAcquisitionEpoch(object? Session, bool Held);
    private (AvaloniaMapPresentationAdapter Adapter, long Generation, long Submission, MapSnapshot Snapshot)? _heldRetry;
    private EventHandler? _heldShutdown;
    internal bool HeldShutdownSubscribedForTesting => _heldShutdown is not null;
    internal Task? HeldTaskForTesting => _heldFrameAcquisition?.Task;

    private FrameAcquisition? _heldFrameAcquisition;
    private AvaloniaMapPresentationAdapter.AcquisitionRequest? _lastWorkerRequest;
    // Only a held acquisition participates in CompositionHold's no-op renewal.
    // An ordinary frame may already be waiting for raster capacity.
    private AvaloniaMapPresentationAdapter.AcquisitionRequest? _heldLastRequest;
    internal Action<AvaloniaMapPresentationAdapter.AcquisitionRequest>? BeforeHeldWorkerAcquisitionForTesting { get; set; }
    internal Action<AdapterFrameCandidate>? OrdinaryCandidateBuiltForTesting { get; set; }
    // The pending-center intent this hold yielded its acquisition to, with the
    // hold generation at that time. If its post ends without a submission, the
    // same generation's acquisition is resumed once.
    private (object Intent, long Generation)? _heldYield;
    internal int HeldYieldResumesForTesting { get; private set; }
    internal int HeldAcquisitionStartsForTesting { get; private set; }
    internal bool HeldAcquisitionRunningForTesting => _heldFrameAcquisition is not null;

    private void UnsubscribeHeldShutdown()
    {
        if (_heldShutdown is null) return;
        Dispatcher.UIThread.ShutdownStarted -= _heldShutdown;
        _heldShutdown = null;
    }

    private void InvalidateHeldFrameAcquisition()
    {
        UnsubscribeHeldShutdown();
        _heldRetry = null;
        _lastWorkerRequest = null;
        _heldLastRequest = null;
        _heldYield = null;
        // Invalidate disposes both stored and late results without a Render.
        // Keep the slot and issued identity for a possible reattach.
        _heldFrameAcquisition?.Invalidate(abandonBuffer: false);
    }

    private void StartHeldOrOrdinaryFrame()
    {
        if (_heldFrameAcquisition is not null || _frameAcquisition is not null
            || _wheelFrameAcquisition is not null || _presentationAdapter is not { } adapter) return;
        var held = IsCompositionHoldDisplayed;
        // A live drag pending-center intent that the post at the end of this
        // Render can submit owns its request: wait for that post. Otherwise (a
        // stale intent, or one blocked on an outstanding pan buffer) acquire on
        // the worker as usual; never fall back to a synchronous acquisition.
        if (_pendingPanCenter is { } pending && IsCurrentPanCenterContext(pending) && HasFreePanCenterSlots(pending))
        {
            if (held) _heldYield = (pending, _compositionHold?.Generation ?? 0);
            return;
        }
        if (adapter.GetAcquisitionRequest() is not { } request) return;
        // The session issues a frame once per sequence (MultiSourceMapSession
        // AcquireFrame), so acquiring the same key again yields nothing.
        if (request.IsSameFrame(_lastWorkerRequest)) return;
        if (adapter.AllowFrameCandidateAcquisitionForTesting?.Invoke() == false) return;

        var work = new FrameAcquisition(adapter, request, new HeldAcquisitionEpoch(_compositionSession, held), Bounds.Size,
            GetRenderScaling(), panning: false, bufferGeneration: null);
        _lastWorkerRequest = request;
        _heldLastRequest = null;
        _heldFrameAcquisition = work;
        if (held) HeldAcquisitionStartsForTesting++;
        _heldShutdown = work.Shutdown;
        Dispatcher.UIThread.ShutdownStarted += _heldShutdown;
        work.Task = Task.Run(() =>
        {
            try
            {
                if (!work.IsValid) return;
                BeforeHeldWorkerAcquisitionForTesting?.Invoke(work.Request);
                var result = work.Adapter.TryAcquireRequestedCandidate(work.Request, out var rejectedBeforeSession,
                    held || DirectAdapterFramesForTesting ? null : (frame, snapshot) => OfferLateFrame(work, frame, snapshot));
                work.RejectedBeforeSession = rejectedBeforeSession;
                work.Store(result);
                if (!held && result is not null) OrdinaryCandidateBuiltForTesting?.Invoke(result);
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
        if (_isPanning && work.IssuedIdentity is not null && _separatedFrameWork is { IsLateAssembly: true })
            return true;
        var adapter = _presentationAdapter;
        var request = adapter?.GetAcquisitionRequest();
        if (request is null && ReferenceEquals(adapter, work.Adapter) && work.Adapter.IsInputEnabled)
            return true; // Apply is still publishing the snapshot.
        _heldFrameAcquisition = null;
        UnsubscribeHeldShutdown();
        var result = work.Take();
        if (result is not null && adapter is not null) result = adapter.RefreshRasterSnapshot(result);
        if (work.Error is { } error) work.Adapter.RecordRenderStageFault(error);
        // Apply may have blocked this request before the session saw it. The
        // same key can be tried again without reissuing a session request.
        if (work.RejectedBeforeSession && work.Request.IsSameFrame(_lastWorkerRequest))
            _lastWorkerRequest = null;
        // A notification between adapter validation and session capture can
        // advance N to N+1. Match the issued sequence, not the one at launch.
        var issuedCurrent = request is { } live && ReferenceEquals(adapter, work.Adapter)
            && work.IssuedIdentity is { } issued && issued.SessionGeneration == live.Generation
            && issued.SubmissionRevision == live.Submission && issued.InvalidationSequence == live.Sequence;
        if (issuedCurrent)
        {
            _lastWorkerRequest = request;
            if (work.Epoch is HeldAcquisitionEpoch { Held: true }) _heldLastRequest = request;
        }
        if (result is not null && work.IsValid && ReferenceEquals(adapter, work.Adapter)
            && work.Epoch is HeldAcquisitionEpoch epoch && ReferenceEquals(epoch.Session, _compositionSession)
            && request is { } latest && adapter.IsRasterSnapshotCurrent(work.Request.Snapshot)
            && ReferenceEquals(result.Snapshot, latest.Snapshot)
            && (issuedCurrent && latest.Sequence == result.Identity.InvalidationSequence && adapter.IsFrameCurrent(result.Identity)
                || CanPresentOlderIncompleteFrame(adapter, result))
            // A pan buffer frame is centered on the buffer, not the camera: hand
            // it to the ordinary adoption, as the synchronous path did.
            && (!epoch.Held || MatchesWheelFrameViewport(result.Frame.Viewport, latest.Snapshot) || adapter.IsPanBufferCandidate(result))
            && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale)
        {
            // The newer request's invalidation may already have rendered while the worker was busy.
            if (!issuedCurrent) RequestAdapterInvalidateAfterRender();
            candidate = result;
            return true;
        }
        result?.Frame.Dispose();
        // Overlay-only changes publish a new snapshot without a new submission.
        // A retry notification itself advances only the sequence, not this key.
        if (issuedCurrent && request is { } retry
            && _heldRetry != (work.Adapter, retry.Generation, retry.Submission, retry.Snapshot))
        {
            _heldRetry = (work.Adapter, retry.Generation, retry.Submission, retry.Snapshot);
            work.Adapter.RetryAcquisition(retry);
        }
        return false;
    }
}
