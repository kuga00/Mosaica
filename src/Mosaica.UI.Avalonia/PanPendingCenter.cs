using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // Only the UI owns this request. Generation alone is not a free worker slot.
    private sealed record PendingPanCenter(
        LngLat Center, object Epoch, AvaloniaMapPresentationAdapter Adapter,
        MapSnapshot Snapshot, long? Generation, long? Submission, ulong Input, Size Bounds, double Scale,
        PanInertiaRun? Inertia = null);

    private PendingPanCenter? _pendingPanCenter;
    private PendingPanCenter? _postedPanCenter;
    internal Action<Action>? PanCenterPostForTesting { get; set; }

    internal void ClearPendingPanCenter()
    {
        _pendingPanCenter = null;
        _postedPanCenter = null;
    }

    private void MaybeRequestPanBuffer()
    {
        if (!TryGetNeededPanCenter(out var center) || _presentationAdapter is not { } adapter
            || !_isPanning || _activePointer is null
            || adapter.IsCurrentPanBufferCenter(center))
        {
            ClearPendingPanCenter();
            return;
        }

        if (adapter.GetAcquisitionRequest() is { } request
            && (adapter.PanBufferGeneration == request.Generation
                || _pendingPanCenter is { } pending && IsSamePanSubmission(pending, request)
                    && IsCurrentPanCenterContext(pending)))
        {
            var next = new PendingPanCenter(center, _panInteractionEpoch, adapter, request.Snapshot,
                request.Generation, request.Submission, adapter.InputSequenceForTesting, Bounds.Size, GetRenderScaling());
            if (_pendingPanCenter != next) _pendingPanCenter = next;
            return;
        }

        ClearPendingPanCenter();
        adapter.RequestPanBuffer(center);
    }

    private void QueueInertiaPanCenter(PanInertiaRun run)
    {
        if (!CanUseInertiaPanBuffer(run) || !NeedsInertiaPanBuffer(run)) return;
        var request = run.Adapter.GetAcquisitionRequest();
        if (_pendingPanCenter is { Inertia: var existing } && ReferenceEquals(existing, run))
            return; // An intent, not a saved center: evaluate it when the slot opens.
        _pendingPanCenter = new(run.Center, run.Epoch, run.Adapter, run.Snapshot,
            request?.Generation, request?.Submission, run.Input, Bounds.Size, GetRenderScaling(), run);
    }

    private bool NeedsInertiaPanBuffer(PanInertiaRun run)
    {
        if (run.TileBasis is { } basis)
            return !PanPreviewViewportIntersects(basis.Source, run.Center) || ReachedPanBufferThreshold(basis.Source, run.Center);
        return _panPreviewImage is not { IsDisplayEligible: true, HasImage: true } preview
            || !PanPreviewIntersects(preview, run.Center) || ReachedPanBufferThreshold(preview.Viewport, run.Center);
    }

    private LngLat PredictInertiaPanCenter(PanInertiaRun run)
    {
        var elapsed = _animationClock.GetElapsedTime(run.Started, _animationClock.GetTimestamp());
        var lookAhead = run.BufferDuration ?? TimeSpan.FromMilliseconds(200);
        var (displacement, _) = run.Motion.At(elapsed + lookAhead);
        return MapInputInteraction.DragCenter(run.Basis, default, displacement, subtractBeforeAdding: false);
    }

    private bool TryGetNeededPanCenter(out LngLat center)
    {
        center = default;
        if (_panPreviewImage is not { } preview || _panPreviewVisualCenter is not { } visualCenter
            || _panPreviewCenter is not { } requested || preview.Viewport.Camera.Zoom != Zoom)
            return false;
        var marginX = (preview.Viewport.Metrics.LogicalSize.Width - Bounds.Width) / 2;
        var marginY = (preview.Viewport.Metrics.LogicalSize.Height - Bounds.Height) / 2;
        if (marginX <= 0 || marginY <= 0) return false;
        if (!ReachedPanBufferThreshold(preview.Viewport, visualCenter) && PanPreviewIntersects(preview, visualCenter))
            return false;
        center = requested;
        return true;
    }

    private bool ReachedPanBufferThreshold(ViewportSnapshot viewport, LngLat center)
    {
        var image = viewport.Metrics.LogicalSize;
        if (image.Width <= Bounds.Width || image.Height <= Bounds.Height) return false;
        var offset = PanPreviewOffset(viewport, center);
        return PanBufferViewport.ReachedThreshold(image, new SizeD(Bounds.Width, Bounds.Height), offset.X, offset.Y);
    }

    private bool IsCurrentPanCenterContext(PendingPanCenter pending) =>
        !_disposed && _isPanning && !_panFinalFramePending && !_panReleaseRequestInProgress
        && !_panPreviewMovementDisabled && this.IsAttachedToVisualTree()
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(_panInteractionEpoch, pending.Epoch)
        && (pending.Inertia is { } run ? CanUseInertiaPanBuffer(run) : _activePointer is not null)
        && ReferenceEquals(_presentationAdapter, pending.Adapter) && pending.Adapter.IsInputEnabled
        && ReferenceEquals(pending.Adapter.SnapshotForTesting, pending.Snapshot)
        && pending.Adapter.InputSequenceForTesting == pending.Input
        && Bounds.Size == pending.Bounds && GetRenderScaling() == pending.Scale;

    private static bool IsSamePanSubmission(PendingPanCenter pending,
        AvaloniaMapPresentationAdapter.AcquisitionRequest request) =>
        ReferenceEquals(pending.Snapshot, request.Snapshot)
        && pending.Generation == request.Generation && pending.Submission == request.Submission;

    private bool CanSubmitPendingPanCenter(PendingPanCenter pending) =>
        _presentationRenderDepth == 0 && !_adapterTransferInProgress && HasFreePanCenterSlots(pending);

    // The slot conditions alone: whether the post at the end of this Render
    // could submit the intent (render depth and transfer are not yet released).
    private bool HasFreePanCenterSlots(PendingPanCenter pending) =>
        _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active }
        && _frameAcquisition is null && _panBufferWork is null
        && _wheelFrameAcquisition is null && _heldFrameAcquisition is null
        && _discardedWheelRequest is null && !_wheelAcquisitionCleanup
        && _separatedFrameWork is not { IsLateAssembly: false } && _readySingleWork is null && _pairCapacityCandidate is null
        && pending.Adapter.PanBufferGeneration is null;

    // Existing worker completion invalidations drive Render and reclaim the
    // slots. Reserve a post at its tail; never submit inside Render or poll.
    private void PostPendingPanCenterAfterRender()
    {
        if (_pendingPanCenter is not { } pending || ReferenceEquals(_postedPanCenter, pending)
            || !CanSubmitPendingPanCenter(pending)) return;
        _postedPanCenter = pending;
        void Submit() => SubmitPendingPanCenter(pending);
        if (PanCenterPostForTesting is { } post) post(Submit);
        else Dispatcher.UIThread.Post(Submit);
    }

    private void SubmitPendingPanCenter(PendingPanCenter pending)
    {
        if (!ReferenceEquals(_postedPanCenter, pending)) return;
        var submitted = SubmitPendingPanCenterCore(pending);
        AfterPendingPanCenterPost(pending, submitted);
    }

    // True only when a pan buffer request was actually submitted.
    private bool SubmitPendingPanCenterCore(PendingPanCenter pending)
    {
        _postedPanCenter = null;
        if (!ReferenceEquals(_pendingPanCenter, pending)) return false;
        if (pending.Inertia is { } run)
        {
            if (!IsCurrentPanCenterContext(pending)) { _pendingPanCenter = null; return false; }
            if (!CanSubmitPendingPanCenter(pending) || pending.Adapter.GetAcquisitionRequest() is not { } request) return false;
            _pendingPanCenter = null;
            if (!NeedsInertiaPanBuffer(run)) return false;
            var predicted = PredictInertiaPanCenter(run);
            if (pending.Adapter.IsCurrentPanBufferCenter(predicted)) return false;
            var started = _animationClock.GetTimestamp();
            if (pending.Adapter.RequestPanBuffer(predicted, () =>
                    IsCurrentPanCenterContext(pending) && CanSubmitPendingPanCenter(pending)
                    && pending.Adapter.GetAcquisitionRequest() is { } live
                    && live.Generation == request.Generation && live.Submission == request.Submission
                    && ReferenceEquals(live.Snapshot, request.Snapshot))
                && CanUseInertiaPanBuffer(run))
            {
                run.BufferGeneration = pending.Adapter.PanBufferGeneration;
                run.BufferStarted = started;
                return true;
            }
            return false;
        }
        if (!IsCurrentPanCenterContext(pending) || _panInputCenter != pending.Center)
        {
            _pendingPanCenter = null;
            return false;
        }
        if (!CanSubmitPendingPanCenter(pending) || pending.Adapter.GetAcquisitionRequest() is not { } live) return false;
        _pendingPanCenter = null; // Consume once, before a call that can reenter.
        if (!IsSamePanSubmission(pending, live)
            || _panPreviewImage is not { IsDisplayEligible: true, HasImage: true } basis
            || basis.Viewport.Metrics.DeviceScale != pending.Scale
            || basis.Viewport.Camera.BearingDegrees != 0 || basis.Viewport.Camera.PaddingLogical != Insets.Zero
            || !TryGetNeededPanCenter(out var center)
            || center != pending.Center || pending.Adapter.IsCurrentPanBufferCenter(center)) return false;
        return pending.Adapter.RequestPanBuffer(center, () =>
            IsCurrentPanCenterContext(pending) && _panInputCenter == center && CanSubmitPendingPanCenter(pending)
            && pending.Adapter.GetAcquisitionRequest() is { } current && IsSamePanSubmission(pending, current));
    }
}
