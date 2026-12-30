using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

internal sealed class PanResumeCapacityException : Exception;

public sealed partial class MapControl
{
    private sealed record ResumedDrag(object Epoch, AvaloniaMapPresentationAdapter Adapter,
        MapSnapshot Basis, ulong StopInput, MapCamera StopCamera, PanPreviewDisplayEligibility Eligibility)
    {
        internal LngLat? PendingCenter;
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? DiscardedRequest;
        internal bool Posted;
        internal bool WaitingForCapacity;
        internal bool NeedsFreshSubmission;
        internal long CapacityVersion;
    }

    private ResumedDrag? _resumedDrag;
    internal bool ResumedDragWaitingForCapacityForTesting => _resumedDrag?.WaitingForCapacity == true;
    internal RetainedImageBudget.Reservation? ReserveResumedCapacityForTesting(long remaining) =>
        _separatedImageBudget.TryReserve(_separatedImageBudget.Limit - _separatedImageBudget.Used - remaining);

    // False means a synchronous clear callback superseded this Move. An
    // ineligible preview, by contrast, leaves the ordinary drag path intact.
    private bool TryResumeDragPreview()
    {
        if (_resumedDrag is not null || _presentationAdapter is not { } adapter
            || _compositionHandler?.PressHold is not { HasMoved: false } hold
            || adapter.SnapshotForTesting is not { IsRunning: true } snapshot
            || !SamePreviewInputs(hold.Basis, snapshot)) return true;
        var borrowed = hold.BorrowDragPreview(_separatedImageBudget, (drawn, source) =>
        {
            var size = new SizeD(Bounds.Width, Bounds.Height);
            if ((source.InputSnapshot ?? drawn.InputSnapshot ?? drawn.Overlay) is not { } basis
                || !SamePreviewInputs(basis, snapshot)
                || drawn.Position.Zoom != Zoom || drawn.Position.LogicalSize != size
                || drawn.Position.DeviceScale != GetRenderScaling() || source.Viewport.Camera.Zoom != Zoom
                || source.Viewport.Metrics.DeviceScale != GetRenderScaling()
                || source.Viewport.Metrics.LogicalSize.Width < size.Width || source.Viewport.Metrics.LogicalSize.Height < size.Height
                || source.Viewport.Camera.BearingDegrees != 0 || source.Viewport.Camera.PaddingLogical != Insets.Zero
                || drawn.Source != new PresentationRect(0, 0, source.Image.Width, source.Image.Height)) return false;
            var center = WebMercator.Unproject(drawn.Position.Center);
            var rect = PanPreviewDrawOperation.ImageRect(source, PanPreviewOffset(source.Viewport, center), Bounds.Size);
            const double tolerance = 1e-5;
            return PreviewIntersectsViewport(rect, Bounds.Size)
                && Math.Abs(rect.X - drawn.Destination.X) < tolerance && Math.Abs(rect.Y - drawn.Destination.Y) < tolerance
                && Math.Abs(rect.Width - drawn.Destination.Width) < tolerance && Math.Abs(rect.Height - drawn.Destination.Height) < tolerance;
        });
        if (borrowed is not { } seed) return true;
        var epoch = _panInteractionEpoch;
        var pointer = _activePointer;
        var previous = _previousPointer;
        ClearPanPreview(preserveSingle: true);
        if (_disposed || !_isPanning || _previousPointer != previous
            || !ReferenceEquals(epoch, _panInteractionEpoch) || !ReferenceEquals(pointer, _activePointer)
            || !ReferenceEquals(adapter, _presentationAdapter) || !ReferenceEquals(hold, _compositionHandler?.PressHold))
        {
            seed.Preview.Dispose();
            return false;
        }
        var center = WebMercator.Unproject(seed.Drawn.Position.Center);
        _resumedDrag = new(epoch, adapter, snapshot, seed.StopInput, seed.StopCamera, new());
        SetPanPreviewImage(seed.Preview);
        _panPreviewMovementDisabled = false;
        _panPreviewVisualCenter = center;
        _panPreviewCenter = seed.StopCamera.Center;
        return true;
    }

    private void EndResumedDrag(bool keepPreview = false)
    {
        if (_resumedDrag is not { } drag) return;
        _resumedDrag = null;
        drag.Eligibility.Invalidate();
        if (drag.WaitingForCapacity) _separatedImageBudget.Released -= OnResumedCapacityReleased;
        if (!keepPreview) ClearPanPreview(preserveSingle: true);
    }

    private bool IsResumedDragCurrent(ResumedDrag drag) =>
        ReferenceEquals(drag, _resumedDrag) && ReferenceEquals(drag.Epoch, _panInteractionEpoch)
        && ReferenceEquals(drag.Adapter, _presentationAdapter) && drag.Adapter.IsInputEnabled
        && _isPanning && _activePointer is not null && !_disposed && Zoom == drag.StopCamera.Zoom
        && new MapViewport(Bounds.Width, Bounds.Height, GetRenderScaling()) == drag.Basis.Viewport;

    private bool MatchesResumedStop(ResumedDrag drag, MapSnapshot snapshot) =>
        snapshot.IsRunning && snapshot.InputOriginSequence == drag.StopInput && snapshot.Camera == drag.StopCamera
        && SamePreviewInputs(drag.Basis, snapshot);

    private void QueueResumedPanBuffer(ResumedDrag drag)
    {
        drag.PendingCenter = TryGetNeededPanCenter(out var center) ? center : null;
    }

    private void PostResumedPanBufferAfterRender()
    {
        if (_adapterTransferInProgress || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || _resumedDrag is not { PendingCenter: not null, Posted: false, WaitingForCapacity: false } drag
            || !IsResumedDragCurrent(drag) || drag.Adapter.GetAcquisitionRequest() is not { } live
            || !MatchesResumedStop(drag, live.Snapshot)) return;
        var pending = new PendingPanCenter(drag.PendingCenter.Value, drag.Epoch, drag.Adapter, live.Snapshot,
            live.Generation, live.Submission, drag.Adapter.InputSequenceForTesting, Bounds.Size, GetRenderScaling());
        if (!CanSubmitPendingPanCenter(pending)) return;
        drag.Posted = true;
        void Submit()
        {
            drag.Posted = false;
            if (!IsResumedDragCurrent(drag) || drag.PendingCenter is not { } center || !CanSubmitPendingPanCenter(pending)
                || drag.Adapter.GetAcquisitionRequest() is not { } current || !IsSamePanSubmission(pending, current)) return;
            drag.PendingCenter = null;
            if (drag.NeedsFreshSubmission || !drag.Adapter.IsCurrentPanBufferCenter(center))
            {
                var renew = drag.NeedsFreshSubmission;
                drag.NeedsFreshSubmission = false;
                drag.Adapter.RequestPanBuffer(center, () => IsResumedDragCurrent(drag)
                    && drag.Adapter.GetAcquisitionRequest() is { } rechecked && IsSamePanSubmission(pending, rechecked),
                    renewPresentation: renew);
            }
        }
        if (PanCenterPostForTesting is { } post) post(Submit);
        else Dispatcher.UIThread.Post(Submit);
    }

    private void WaitForResumedCapacity(ResumedDrag drag, long before)
    {
        drag.CapacityVersion = before;
        drag.NeedsFreshSubmission = true;
        if (!drag.WaitingForCapacity)
        {
            drag.WaitingForCapacity = true;
            _separatedImageBudget.Released += OnResumedCapacityReleased;
        }
        if (_separatedImageBudget.ReleaseVersion != before) OnResumedCapacityReleased();
    }

    private void OnResumedCapacityReleased() => Dispatcher.UIThread.Post(() =>
    {
        if (_resumedDrag is not { WaitingForCapacity: true } drag
            || _separatedImageBudget.ReleaseVersion == drag.CapacityVersion) return;
        drag.WaitingForCapacity = false;
        _separatedImageBudget.Released -= OnResumedCapacityReleased;
        QueueResumedPanBuffer(drag);
        RequestAdapterInvalidateSafe();
    });

    private bool IsResumedBufferCurrent(ResumedDrag drag, AdapterFrameCandidate candidate) =>
        IsResumedDragCurrent(drag) && candidate.Identity.IsComplete
        && drag.Adapter.IsPanBufferCandidate(candidate)
        && drag.Adapter.GetAcquisitionRequest() is { } live && MatchesResumedStop(drag, live.Snapshot)
        && ReferenceEquals(live.Snapshot, candidate.Snapshot)
        && live.Generation == candidate.Identity.SessionGeneration
        && live.Submission == candidate.Identity.SubmissionRevision
        && live.Sequence == candidate.Identity.InvalidationSequence
        && drag.Adapter.IsFrameCurrent(candidate.Identity);

    private void RenderResumedDrag(DrawingContext context, ResumedDrag drag)
    {
        if (!drag.WaitingForCapacity && _panBufferWork is null
            && MatchesResumedStop(drag, drag.Adapter.SnapshotForTesting ?? drag.Basis)
            && TryAcquirePanFrame(out var candidate, panBufferOnly: true, resumed: drag) && candidate is not null)
        {
            if (IsResumedBufferCurrent(drag, candidate))
                StartPanBufferGeneration(candidate, trace: null, resumed: drag);
            else
            {
                candidate.Frame.Dispose();
                if (candidate.Identity.IsComplete)
                {
                    drag.Adapter.AbandonPanBuffer(candidate.Identity.SessionGeneration);
                    QueueResumedPanBuffer(drag);
                }
            }
        }
        if (!TryRenderRetainedTilePreview(context) && !RenderPanPreview(context)
            && _compositionPacket is { } packet && ReferenceEquals(packet.DrawEligibility, drag.Eligibility))
            SendEmptyCompositionSelection(PresentationInvalidation.Input);
    }

    internal void RetireResumedDragAfterFailedApply(AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot)
    {
        if (_resumedDrag is { } drag && ReferenceEquals(adapter, drag.Adapter)
            && snapshot.InputOriginSequence == drag.StopInput)
        {
            EndResumedDrag();
            ClearPressPresentationHold();
        }
    }
}
