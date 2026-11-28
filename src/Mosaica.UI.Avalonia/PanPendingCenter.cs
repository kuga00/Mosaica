using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // Only the UI owns this request. Generation alone is not a free worker slot.
    private sealed record PendingPanCenter(
        LngLat Center, object Epoch, IPointer Pointer, AvaloniaMapPresentationAdapter Adapter,
        MapSnapshot Snapshot, long Generation, long Submission, ulong Input, Size Bounds, double Scale);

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
            || _activePointer is not { } pointer || adapter.IsCurrentPanBufferCenter(center))
        {
            ClearPendingPanCenter();
            return;
        }

        if (adapter.GetAcquisitionRequest() is { } request
            && (adapter.PanBufferGeneration == request.Generation
                || _pendingPanCenter is { } pending && IsSamePanSubmission(pending, request)
                    && IsCurrentPanCenterContext(pending)))
        {
            var next = new PendingPanCenter(center, _panInteractionEpoch, pointer, adapter, request.Snapshot,
                request.Generation, request.Submission, adapter.InputSequenceForTesting, Bounds.Size, GetRenderScaling());
            if (_pendingPanCenter != next) _pendingPanCenter = next;
            return;
        }

        ClearPendingPanCenter();
        adapter.RequestPanBuffer(center);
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
        var offset = PanPreviewOffset(preview.Viewport, visualCenter);
        if (Math.Abs(offset.X) < marginX / 2 && Math.Abs(offset.Y) < marginY / 2
            && PanPreviewIntersects(preview, visualCenter)) return false;
        center = requested;
        return true;
    }

    private bool IsCurrentPanCenterContext(PendingPanCenter pending) =>
        !_disposed && _isPanning && !_panFinalFramePending && !_panReleaseRequestInProgress
        && !_panPreviewMovementDisabled && this.IsAttachedToVisualTree()
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(_panInteractionEpoch, pending.Epoch) && ReferenceEquals(_activePointer, pending.Pointer)
        && ReferenceEquals(_presentationAdapter, pending.Adapter) && pending.Adapter.IsInputEnabled
        && ReferenceEquals(pending.Adapter.SnapshotForTesting, pending.Snapshot)
        && pending.Adapter.InputSequenceForTesting == pending.Input
        && Bounds.Size == pending.Bounds && GetRenderScaling() == pending.Scale;

    private static bool IsSamePanSubmission(PendingPanCenter pending,
        AvaloniaMapPresentationAdapter.AcquisitionRequest request) =>
        ReferenceEquals(pending.Snapshot, request.Snapshot)
        && pending.Generation == request.Generation && pending.Submission == request.Submission;

    private bool CanSubmitPendingPanCenter(PendingPanCenter pending) =>
        _presentationRenderDepth == 0 && !_adapterTransferInProgress
        && _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active }
        && _frameAcquisition is null && _panBufferWork is null
        && _wheelFrameAcquisition is null && _discardedWheelRequest is null && !_wheelAcquisitionCleanup
        && _separatedFrameWork is null && _readySingleWork is null && _pairCapacityCandidate is null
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
        _postedPanCenter = null;
        if (!ReferenceEquals(_pendingPanCenter, pending)) return;
        if (!IsCurrentPanCenterContext(pending) || _panInputCenter != pending.Center)
        {
            _pendingPanCenter = null;
            return;
        }
        if (!CanSubmitPendingPanCenter(pending) || pending.Adapter.GetAcquisitionRequest() is not { } live) return;
        _pendingPanCenter = null; // Consume once, before a call that can reenter.
        if (!IsSamePanSubmission(pending, live)
            || _panPreviewImage is not { IsDisplayEligible: true, HasImage: true } basis
            || basis.Viewport.Metrics.DeviceScale != pending.Scale
            || basis.Viewport.Camera.BearingDegrees != 0 || basis.Viewport.Camera.PaddingLogical != Insets.Zero
            || !TryGetNeededPanCenter(out var center)
            || center != pending.Center || pending.Adapter.IsCurrentPanBufferCenter(center)) return;
        pending.Adapter.RequestPanBuffer(center, () =>
            IsCurrentPanCenterContext(pending) && _panInputCenter == center && CanSubmitPendingPanCenter(pending)
            && pending.Adapter.GetAcquisitionRequest() is { } current && IsSamePanSubmission(pending, current));
    }
}
