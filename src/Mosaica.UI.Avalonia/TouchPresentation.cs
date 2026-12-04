using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private sealed class TouchDisplay(AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot)
    {
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal MapSnapshot Snapshot = snapshot;
        internal PresentationPacket? Raster;
        internal PanPreviewDisplayEligibility Eligibility = new();
        internal ulong? Sending;
        internal bool HasChanged;
        internal bool LoanReleasedForCapacity;
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? Attempt;
        internal (long Generation, long Submission)? Retry;
        internal AdapterFrameCandidate? GenerationCandidate;
    }

    private TouchDisplay? _touchDisplay;
    private FrameAcquisition? _touchAcquisition;
    private PresentationPacket? _touchLastDrawn;

    private void BeginTouchPresentation(AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot)
    {
        if (_touchDisplay is not { } display || !ReferenceEquals(display.Adapter, adapter)
            || !ReferenceEquals(display.Snapshot, snapshot))
        {
            RetireTouchPresentation();
            _touchDisplay = display = new(adapter, snapshot);
        }
        if (display.Raster is not null || display.LoanReleasedForCapacity) return;
        if (_touchLastDrawn is { } drawn && ReferenceEquals(_compositionPacket, drawn)
            && BorrowTouchRaster(drawn, snapshot) is { } raster)
            display.Raster = raster;
        else if (_compositionHandler?.PressHold is { } held)
            display.Raster = held.BorrowForTouch(packet => BorrowTouchRaster(packet, snapshot));
    }

    private PresentationPacket? BorrowTouchRaster(PresentationPacket packet, MapSnapshot snapshot)
    {
        if (packet.VisualOnly || packet.Position.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || packet.Position.DeviceScale != GetRenderScaling()
            || (packet.InputSnapshot ?? packet.Overlay) is not { } basis || !SamePreviewInputs(basis, snapshot)
            || basis.Overlays.Count != 0 || packet.Viewport.Camera.PaddingLogical != Insets.Zero
            || packet.Viewport.Camera.BearingDegrees != 0 || packet.Images.TryAcquire() is not { } lease) return null;
        if (lease.Value.IsBackgroundOnly || lease.Value.Scene is not null
            || (lease.Value.SourcePreview is { } preview && !preview.TryAccountSharedPixels(_separatedImageBudget)))
        {
            lease.Dispose();
            return null;
        }
        var source = packet.Source;
        var image = lease.Value.Geometry;
        var full = new PresentationRect(0, 0, image.Width, image.Height);
        if (source != full)
        {
            // SendCompositionFrame normally crops the existing buffered
            // raster to the window. Recover its full extent from the same
            // source/destination mapping; no new image is made.
            if (lease.Value.SourcePreview is not null || source.X < 0 || source.Y < 0
                || source.Width <= 0 || source.Height <= 0 || source.X + source.Width > image.Width
                || source.Y + source.Height > image.Height)
            { lease.Dispose(); return null; }
            var x = packet.Destination.Width / source.Width;
            var y = packet.Destination.Height / source.Height;
            if (!(x > 0 && y > 0) || !double.IsFinite(x) || !double.IsFinite(y))
            { lease.Dispose(); return null; }
            packet = packet with
            {
                Source = full,
                Destination = new(packet.Destination.X - x * source.X, packet.Destination.Y - y * source.Y,
                    x * full.Width, y * full.Height),
            };
        }
        return packet with { Images = new(PresentationImages.Borrow(lease)), RecordInertiaDrawn = null };
    }

    private void OwnTouchPresentationInput(ulong sequence)
    {
        if (_touchDisplay is { } display) display.Sending = sequence;
    }

    private void InvalidateTouchTopology()
    {
        if (_touchDisplay is null) return;
        _touchAcquisition?.Invalidate(abandonBuffer: false);
        InvalidateSeparatedFrameGeneration();
    }

    private bool OwnsAppliedTouchSnapshot(TouchCameraBasis basis) => _touchBasis == basis
        || (_touchSending && _touchDisplay?.Sending is { } pending && basis.Snapshot.InputOriginSequence == pending);

    private void UpdateTouchPresentation(MapSnapshot snapshot)
    {
        if (_touchDisplay is not { } display) return;
        display.HasChanged |= !ReferenceEquals(display.Snapshot, snapshot);
        display.Snapshot = snapshot;
        display.Sending = null;
        if (display.Raster is { } raster && (raster.InputSnapshot ?? raster.Overlay) is { } origin
            && !SamePreviewInputs(origin, snapshot))
            ReleaseTouchRaster(display);
        RequestAdapterInvalidateAfterRender();
    }

    private static void ReleaseTouchRaster(TouchDisplay display)
    {
        display.Eligibility.Invalidate();
        var packet = display.Raster;
        display.Raster = null;
        display.Eligibility = new();
        packet?.Images.Close();
    }

    private void RetireTouchPresentation(bool cancelGeneration = false)
    {
        var display = _touchDisplay;
        _touchDisplay = null;
        if (display is null) return;
        if (cancelGeneration && display.GenerationCandidate is { } candidate)
            CancelTouchGeneration(display, candidate);
        ReleaseTouchRaster(display);
        if (_touchAcquisition is { } work)
        {
            Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
            work.Invalidate(abandonBuffer: false);
        }
        RequestAdapterInvalidateAfterRender();
    }

    private void ObserveTouchDrawn(PresentationDrawn drawn)
    {
        if (drawn.Packet is not { VisualOnly: false } packet
            || !ReferenceEquals(packet, _compositionPacket)) return;
        _touchLastDrawn = packet;
        if (_touchDisplay is { } display && ReferenceEquals(_adapterAcceptedSnapshot, display.Snapshot))
        {
            ReleaseTouchRaster(display);
            display.LoanReleasedForCapacity = false;
            TryFinishTouchPresentation();
        }
    }

    private bool HasCurrentCompleteTouchFrame(TouchDisplay display) =>
        ReferenceEquals(_adapterAcceptedSnapshot, display.Snapshot)
        && _adapterFrameIdentity is { IsComplete: true } identity
        && display.Adapter.IsSeparatedFrameCurrent(identity);

    private void TryFinishTouchPresentation()
    {
        if (!TouchOwnsInput && _touchDisplay is { } display && HasCurrentCompleteTouchFrame(display)
            && _compositionPacket is { VisualOnly: false } packet && ReferenceEquals(packet, _touchLastDrawn))
            RetireTouchPresentation();
    }

    private void CancelTouchGeneration(TouchDisplay display, AdapterFrameCandidate candidate)
    {
        if (ReferenceEquals(_readySingleWork?.Candidate, candidate) && _readySingleWork is { } held)
            FinishSeparatedFrame(held);
        if (_separatedFrameWork is { } work && ReferenceEquals(work.Candidate, candidate))
        {
            work.Invalid = true;
            if (work.Task?.IsCompleted == true) FinishSeparatedFrame(work);
            else if (work.Task is { } running)
            {
                var dispatcher = SeparatedDispatcher;
                _ = running.ContinueWith(_ =>
                {
                    FinishSeparatedFrame(work);
                    try
                    {
                        dispatcher.Post(() =>
                        {
                            if (!_pairDispatcherTerminal && !_disposed && ReferenceEquals(_presentationAdapter, work.Adapter)
                                && this.IsAttachedToVisualTree() && work.Adapter.IsInputEnabled)
                                RequestAdapterInvalidate();
                        });
                    }
                    catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
                }, TaskScheduler.Default);
            }
        }
        if (ReferenceEquals(Interlocked.CompareExchange(ref _pairCapacityCandidate, null, candidate), candidate))
        {
            _pairCapacityVersion = null;
            candidate.Frame.Dispose();
            lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
        }
        if (_pairAttempt == candidate.Identity) _pairAttempt = null;
        if (ReferenceEquals(_presentationAdapter, display.Adapter) && !HasCurrentCompleteTouchFrame(display)
            && candidate.Identity.IsComplete && display.Adapter.GetAcquisitionRequest() is { } request
            && ReferenceEquals(request.Snapshot, candidate.Snapshot)
            && request.Generation == candidate.Identity.SessionGeneration
            && request.Submission == candidate.Identity.SubmissionRevision
            && request.Sequence == candidate.Identity.InvalidationSequence)
            display.Adapter.RetryAcquisition(request);
    }

    private bool IsCurrentTouchRequest(TouchDisplay display, AvaloniaMapPresentationAdapter.AcquisitionRequest request) =>
        ReferenceEquals(display, _touchDisplay) && ReferenceEquals(display.Adapter, _presentationAdapter)
        && !_disposed && display.Adapter.IsInputEnabled && display.Snapshot.Viewport == TouchViewport()
        && ReferenceEquals(display.Adapter.ReadTouchCameraBasis()?.Snapshot, display.Snapshot)
        && ReferenceEquals(display.Snapshot, request.Snapshot) && display.Adapter.GetAcquisitionRequest() == request;

    private bool IsCurrentTouchCandidate(TouchDisplay display, AdapterFrameCandidate candidate) =>
        display.Adapter.GetAcquisitionRequest() is { } request && IsCurrentTouchRequest(display, request)
        && ReferenceEquals(candidate.Snapshot, request.Snapshot)
        && candidate.Identity.SessionGeneration == request.Generation
        && candidate.Identity.SubmissionRevision == request.Submission
        && candidate.Identity.InvalidationSequence == request.Sequence;

    private bool TryRenderTouchPresentation(DrawingContext context)
    {
        if (_touchAcquisition is { } prior && _touchDisplay is null)
        {
            if (prior.Task?.IsCompleted != true) { _adapterPendingRender = true; return true; }
            RetireTouchAcquisition(prior);
        }
        if (_touchDisplay is not { } display) return false;
        if (_adapterTransferInProgress || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active })
        { _adapterPendingRender = true; return true; }
        if (display.Snapshot.Viewport != TouchViewport())
        { CancelTouch(releaseContacts: false); return true; }
        if (_touchSending) { RenderTouchRaster(display); return true; }
        if (!ReferenceEquals(display.Adapter.ReadTouchCameraBasis()?.Snapshot, display.Snapshot))
        { CancelTouch(releaseContacts: false); return true; }

        // Only reclaim previous jobs. The ordinary Render branches after this
        // method must never race our worker or select an old pan/accepted packet.
        if (_panBufferWork is { } pan)
        {
            if (pan.Task?.IsCompleted != true) { RenderTouchRaster(display); return true; }
            ClearPendingProgress();
            DrainPanWork();
        }
        if (_frameAcquisition is { } panAcquisition)
        {
            if (panAcquisition.Task?.IsCompleted != true) { RenderTouchRaster(display); return true; }
            InvalidateFrameAcquisition();
            _frameAcquisition = null;
        }
        if (HoldRunningWheelAcquisition()) { RenderTouchRaster(display); return true; }
        if (_wheelFrameAcquisition is not null)
        {
            InvalidateWheelFrameAcquisition();
            if (_wheelFrameAcquisition is not null) { RenderTouchRaster(display); return true; }
        }
        if (_readySingleWork is { } held) FinishSeparatedFrame(held);
        if (_separatedFrameWork is { } work)
        {
            if (work.Task?.IsCompleted != true) { RenderTouchRaster(display); return true; }
            if (work.Ready && IsCurrentTouchCandidate(display, work.Candidate) && IsSeparatedWorkCurrent(work)
                && _singlePendingInput is null)
                return AdoptAdapterFrame(context, work.Candidate, CreateFrameTraceContext(work.Candidate.Identity), work, touchOnly: true);
            if (work.Ready && IsCurrentTouchCandidate(display, work.Candidate) && _singlePendingInput is not null)
            { RenderTouchRaster(display); return true; }
            FinishSeparatedFrame(work);
            RetryConsumedTouchRequest(display, work.Candidate.Identity);
        }
        if (_pairCapacityCandidate is not null && TryResumeCapacityCandidate(context, touchOnly: true))
        { RenderTouchRaster(display); return true; }
        if (HasCurrentCompleteTouchFrame(display))
        {
            TryFinishTouchPresentation();
            if (!ReferenceEquals(_touchDisplay, display)) return false;
            if (!TouchOwnsInput && _compositionPacket is null) RetireTouchPresentation();
            return true;
        }
        if (_touchAcquisition is { } acquisition)
        {
            if (acquisition.Task?.IsCompleted != true) { RenderTouchRaster(display); return true; }
            var candidate = acquisition.Take();
            var valid = acquisition.IsValid;
            RetireTouchAcquisition(acquisition);
            if (acquisition.Error is { } error && ReferenceEquals(acquisition.Epoch, display))
                display.Adapter.RecordRenderStageFault(error);
            if (candidate is not null)
            {
                if (valid && ReferenceEquals(acquisition.Epoch, display) && IsCurrentTouchCandidate(display, candidate))
                {
                    ReleaseTouchLoanForCapacity(display, candidate);
                    if (IsCurrentTouchCandidate(display, candidate))
                    {
                        display.GenerationCandidate = candidate;
                        if (!TryStartImageFrame(candidate, forceSingle: true)) candidate.Frame.Dispose();
                        RenderTouchRaster(display);
                        return true;
                    }
                }
                candidate.Frame.Dispose();
                RetryConsumedTouchRequest(display, candidate.Identity);
            }
            else if (acquisition.IssuedIdentity is { } issued)
                RetryConsumedTouchRequest(display, issued);
        }
        if (display.Adapter.GetAcquisitionRequest() is { } request && IsCurrentTouchRequest(display, request)
            && display.Attempt != request)
            StartTouchAcquisition(display, request);
        RenderTouchRaster(display);
        return true;
    }

    private void RetryConsumedTouchRequest(TouchDisplay display, AdapterFrameIdentity identity)
    {
        if (!identity.IsComplete || display.Adapter.GetAcquisitionRequest() is not { } request
            || !IsCurrentTouchRequest(display, request) || request.Generation != identity.SessionGeneration
            || request.Submission != identity.SubmissionRevision || request.Sequence != identity.InvalidationSequence
            || display.Retry == (request.Generation, request.Submission)) return;
        display.Retry = (request.Generation, request.Submission);
        display.Adapter.RetryAcquisition(request);
    }

    private void StartTouchAcquisition(TouchDisplay display, AvaloniaMapPresentationAdapter.AcquisitionRequest request)
    {
        if (display.Adapter.AllowFrameCandidateAcquisitionForTesting?.Invoke() == false
            || !IsCurrentTouchRequest(display, request)) return;
        display.Attempt = request;
        var work = new FrameAcquisition(display.Adapter, request, display, Bounds.Size, GetRenderScaling(), false, null);
        _touchAcquisition = work;
        Dispatcher.UIThread.ShutdownStarted += work.Shutdown;
        work.Task = Task.Run(() =>
        {
            try { if (work.IsValid) work.Store(work.Adapter.TryAcquireRequestedCandidate(request)); }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error)) { work.Error = error; }
        });
        _ = work.Task.ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_touchAcquisition, work)) RequestAdapterInvalidateAfterRender(); }); }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error)) { work.Invalidate(abandonBuffer: false); }
        }, TaskScheduler.Default);
    }

    private void RetireTouchAcquisition(FrameAcquisition work)
    {
        if (ReferenceEquals(_touchAcquisition, work)) _touchAcquisition = null;
        Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
        work.Invalidate(abandonBuffer: false);
    }

    private void ReleaseTouchLoanForCapacity(TouchDisplay display, AdapterFrameCandidate candidate)
    {
        var metrics = candidate.Frame.Viewport.Metrics;
        if (display.Raster is null || !RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
            metrics.LogicalSize.Height, metrics.DeviceScale, out var pixels)
            || pixels <= (_separatedImageBudget.Limit - _separatedImageBudget.Used) / 2) return;
        display.LoanReleasedForCapacity = true;
        ReleaseTouchRaster(display);
        if (_compositionPacket is { VisualOnly: true })
            SendEmptyCompositionSelection(PresentationInvalidation.Input);
    }

    private void RenderTouchRaster(TouchDisplay display)
    {
        if (!ReferenceEquals(_touchDisplay, display) || _adapterTransferInProgress
            || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || ReferenceEquals(_adapterAcceptedSnapshot, display.Snapshot) && _compositionPacket is { VisualOnly: false }) return;
        var target = MapInputInteraction.SnapshotViewport(display.Snapshot);
        if (display.Raster is { } raster && RetainedImageTransform.TryCreate(raster.Viewport, target, out var transform))
        {
            var scale = Math.Pow(2, target.Camera.Zoom - raster.Viewport.Camera.Zoom);
            var area = new Rect(transform.Destination.X + scale * raster.Destination.X,
                transform.Destination.Y + scale * raster.Destination.Y, scale * raster.Destination.Width, scale * raster.Destination.Height);
            if (PreviewIntersectsViewport(area, Bounds.Size) && raster.Images.TryAcquire() is { } lease)
            {
                SendCompositionPacket(PresentationImages.Borrow(lease), raster, raster.Source,
                    new(area.X, area.Y, area.Width, area.Height), target, null, display.Snapshot.Attribution,
                    new(target.Camera.CenterWorld, target.Camera.Zoom, target.Metrics.LogicalSize, target.Metrics.DeviceScale),
                    showLabels: raster.ShowLabels, inputSnapshot: display.Snapshot, drawEligibility: display.Eligibility, visualOnly: true);
                return;
            }
        }
        if (_compositionPacket is not null) SendEmptyCompositionSelection(PresentationInvalidation.Input);
    }
}
