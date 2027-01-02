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
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? Attempt;
        internal (long Generation, long Submission)? Retry;
        internal AdapterFrameCandidate? GenerationCandidate;
        internal MapViewport? CapacityResize;
        internal bool CarryingCapacityResize;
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
        if (display.Raster is not null) return;
        display.Raster = _compositionHandler?.BorrowLastTouchDraw(packet => BorrowTouchRaster(packet, snapshot));
        if (display.Raster is not null) return;
        if (_touchLastDrawn is { } drawn && ReferenceEquals(_compositionPacket, drawn)
            && BorrowTouchRaster(drawn, snapshot) is { } raster)
            display.Raster = raster;
        else if (_compositionHandler?.PressHold is { } held)
            display.Raster = held.BorrowForTouch(packet => BorrowTouchRaster(packet, snapshot));
    }

    private RetainedImageBudget.Reservation? TouchImageReservation()
    {
        using var loan = _touchDisplay?.Raster?.Images.TryAcquire();
        return loan?.Value.ImageReservation;
    }

    private bool CarryCapacityBlockedTouchAcrossResize(SizeD size, double scale)
    {
        if (_touchDisplay is not { Raster: { } raster } display
            || (!display.CarryingCapacityResize && _imageGenerationState != ImageGenerationState.CapacityRejected
                && !(_pairCapacityVersion is not null && _pairCapacityCandidate is { } waiting
                    && ReferenceEquals(display.GenerationCandidate, waiting)))
            || size.Width <= 0 || size.Height <= 0 || scale != raster.Position.DeviceScale
            || (display.Adapter.ReadTouchCameraBasis()?.Snapshot ?? display.Snapshot).Overlays.Count != 0) return false;
        using var loan = raster.Images.TryAcquire();
        if (loan is null || loan.Value.Scene is not null) return false;
        _touch.Clear();
        _touchFlick.Clear();
        _touchBasis = null;
        _touchEpoch = null;
        _touchReservation = null;
        var pointers = _touchPointers.Values.ToArray();
        _touchPointers.Clear();
        display.CapacityResize = new(size.Width, size.Height, scale);
        display.CarryingCapacityResize = true;
        _touchAcquisition?.Invalidate(abandonBuffer: false);
        InvalidateSeparatedFrameGeneration();
        foreach (var pointer in pointers)
            if (ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
        return true;
    }

    private bool OwnsCapacityResizeInput(MapViewport? viewport) =>
        viewport is not null && _touchDisplay?.CapacityResize == viewport;

    private bool OwnsCapacityResizeMetrics(SizeD size, double scale) =>
        _touchDisplay?.CapacityResize is { } resize
        && resize.Width == size.Width && resize.Height == size.Height && resize.DeviceScale == scale;

    private PresentationPacket? BorrowTouchRaster(PresentationPacket packet, MapSnapshot snapshot)
    {
        // The inertia wheel's provisional image belongs to its own hold
        // generation only: never a raster for touch.
        if (packet.VisualOnly || packet.WheelOverlay is not null || packet.HoldProvisionalStaysInGeneration
            || packet.Position.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || packet.Position.DeviceScale != GetRenderScaling()
            || (packet.InputSnapshot ?? packet.Overlay) is not { } basis || !basis.SameMapPreviewInputs(snapshot)
            || packet.Images.TryAcquire() is not { } lease) return null;
        if (!CanBorrowMapPixels(packet, lease.Value))
        {
            lease.Dispose();
            return null;
        }
        return packet with { Images = new(PresentationImages.Borrow(lease)), RecordInertiaDrawn = null };
    }

    private bool CanBorrowMapPixels(PresentationPacket packet, PresentationImages images) =>
        packet.CoversMap(images)
        && (images.SourcePreview is not { } preview || preview.TryAccountSharedPixels(_separatedImageBudget));

    private PressPresentationHold? BorrowVisiblePictureForPress(PresentationPacket packet,
        PresentationLifetime<PresentationImages>.Lease lease)
    {
        if (packet.HoldProvisionalStaysInGeneration
            || _presentationAdapter is not { } adapter || adapter.SnapshotForTesting is not { IsRunning: true } snapshot
            || snapshot.Viewport != TouchViewport()
            || packet.Position.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || packet.Position.DeviceScale != GetRenderScaling()
            || (packet.InputSnapshot ?? packet.Overlay) is not { } basis || !basis.SameMapPreviewInputs(snapshot))
            return null;
        var target = MapInputInteraction.SnapshotViewport(snapshot);
        if (lease.Value.IsBackgroundOnly || !TryGetTouchTransform(packet, lease.Value, target, out var source, out var area)
            || !CanBorrowMapPixels(packet, lease.Value)) return null;
        var reference = lease.Duplicate();
        try
        {
            var images = PresentationImages.Borrow(reference);
            // A new visual-only packet carries pixels and their drawing parameters.
            // The selection's tickets, eligibility, and wheel/hold state belong to its original draw.
            var held = new PresentationPacket(packet.Stamp, new(images), source,
                new(area.X, area.Y, area.Width, area.Height), target, packet.Overlay, packet.Attribution,
                new(target.Camera.CenterWorld, target.Camera.Zoom, target.Metrics.LogicalSize, target.Metrics.DeviceScale))
            {
                VisualOnly = true,
                InputSnapshot = snapshot,
                ShowLabels = packet.ShowLabels,
                MarkerImages = packet.MarkerImages,
                OverlayPlan = PresentationPacket.PrepareOverlay(packet.Overlay, target),
                InertiaBackground = packet.InertiaBackground,
            };
            var latest = snapshot.Overlays.Count > 0 ? snapshot : null;
            if (!ReferenceEquals(packet.Overlay?.Overlays, latest?.Overlays))
                held = held.WithOverlay(latest);
            return new(held, images, snapshot) { HoldsVisiblePicture = true };
        }
        catch { reference.Dispose(); throw; }
    }

    private static bool TryGetTouchTransform(PresentationPacket packet, PresentationImages images, ViewportSnapshot target,
        out PresentationRect source, out Rect area)
    {
        source = packet.Source;
        area = default;
        if (images.Scene is not null
            || !RetainedImageTransform.TryCreate(packet.Viewport, target, out var transform, allowExtendedZoom: true)) return false;
        var image = images.Geometry;
        var full = new PresentationRect(0, 0, image.Width, image.Height);
        var destination = packet.Destination;
        if (source != full)
        {
            // SendCompositionFrame normally crops the existing buffered
            // raster to the window. Recover its full extent from the same
            // source/destination mapping; no new image is made.
            if (source.X < 0 || source.Y < 0
                || source.Width <= 0 || source.Height <= 0 || source.X + source.Width > image.Width
                || source.Y + source.Height > image.Height)
                return false;
            if (images.SourcePreview is null)
            {
                var x = destination.Width / source.Width;
                var y = destination.Height / source.Height;
                if (!(x > 0 && y > 0) || !double.IsFinite(x) || !double.IsFinite(y))
                    return false;
                destination = new(destination.X - x * source.X, destination.Y - y * source.Y,
                    x * full.Width, y * full.Height);
                source = full;
            }
        }
        var scale = Math.Pow(2, target.Camera.Zoom - packet.Viewport.Camera.Zoom);
        area = new(transform.Destination.X + scale * destination.X, transform.Destination.Y + scale * destination.Y,
            scale * destination.Width, scale * destination.Height);
        return PreviewIntersectsViewport(area, new Size(target.Metrics.LogicalSize.Width, target.Metrics.LogicalSize.Height));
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

    private bool SyncTouchBasis(TouchCameraBasis live)
    {
        if (_touchBasis is { } previous && previous.Run == live.Run
            && previous.Snapshot.SameMapPosition(live.Snapshot))
        {
            _touchBasis = live;
            if (_touchDisplay is { } display && !ReferenceEquals(display.Snapshot, live.Snapshot)
                && display.Snapshot.SameMapPosition(live.Snapshot))
            {
                display.Snapshot = live.Snapshot;
                RequestAdapterInvalidateAfterRender();
            }
            return true;
        }
        return _touchSending && _touchDisplay?.Sending is { } pending && live.Snapshot.InputOriginSequence == pending;
    }

    private void UpdateTouchPresentation(MapSnapshot snapshot)
    {
        if (_touchDisplay is not { } display) return;
        display.HasChanged |= display.Snapshot.Camera != snapshot.Camera;
        display.Snapshot = snapshot;
        display.Sending = null;
        if (display.Raster is { } raster && (raster.InputSnapshot ?? raster.Overlay) is { } origin
            && !origin.SameMapPreviewInputs(snapshot))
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
        if (_touchDisplay is { } display && HasCurrentCompleteTouchFrame(display))
        {
            ReleaseTouchRaster(display);
            TryFinishTouchPresentation();
        }
    }

    private bool HasCurrentCompleteTouchFrame(TouchDisplay display) =>
        _adapterAcceptedSnapshot is { } accepted && accepted.SameMapPosition(display.Snapshot)
        && _adapterFrameIdentity is { IsComplete: true } identity
        && display.Adapter.IsSeparatedRasterCurrent(identity);

    private bool ShowsCurrentTouchFrame(TouchDisplay display) =>
        _compositionPacket is { IsFormalFrame: true, Overlay: { } shown }
        && shown.SameMapPosition(display.Snapshot) && ReferenceEquals(shown.Overlays, display.Snapshot.Overlays);

    private void TryFinishTouchPresentation()
    {
        if (!TouchOwnsInput && !_touchFlick.IsGliding && _touchDisplay is { } display && HasCurrentCompleteTouchFrame(display)
            && ShowsCurrentTouchFrame(display) && ReferenceEquals(_compositionPacket, _touchLastDrawn))
            RetireTouchPresentation();
    }

    private void CancelTouchGeneration(TouchDisplay display, AdapterFrameCandidate candidate)
    {
        if (ReferenceEquals(_readySingleWork?.Candidate, candidate) && _readySingleWork is { } held)
            FinishSeparatedFrame(held);
        if (_separatedFrameWork is { IsLateAssembly: false } work && ReferenceEquals(work.Candidate, candidate))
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
            && request.Snapshot.SameMapPosition(candidate.Snapshot)
            && request.Generation == candidate.Identity.SessionGeneration
            && request.Submission == candidate.Identity.SubmissionRevision
            && request.Sequence == candidate.Identity.InvalidationSequence)
            display.Adapter.RetryAcquisition(request);
    }

    private bool IsCurrentTouchRequest(TouchDisplay display, AvaloniaMapPresentationAdapter.AcquisitionRequest request) =>
        ReferenceEquals(display, _touchDisplay) && ReferenceEquals(display.Adapter, _presentationAdapter)
        && !_disposed && display.Adapter.IsInputEnabled && display.Snapshot.Viewport == TouchViewport()
        // A marker update can reach the model before it is applied. The map
        // pixels of the applied request are still the ones to show.
        && display.Adapter.ReadTouchCameraBasis()?.Snapshot.SameMapPosition(display.Snapshot) == true
        && display.Snapshot.SameMapPosition(request.Snapshot) && request.IsSameFrame(display.Adapter.GetAcquisitionRequest());

    private bool IsCurrentTouchCandidate(TouchDisplay display, AdapterFrameCandidate candidate) =>
        display.Adapter.GetAcquisitionRequest() is { } request && IsCurrentTouchRequest(display, request)
        && display.Adapter.IsRasterSnapshotCurrent(candidate.Snapshot)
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
        if (display.CapacityResize is { } resize && display.Adapter.ReadTouchCameraBasis() is { } live)
        {
            var snapshot = live.Snapshot;
            if (snapshot.Viewport == resize && snapshot.Camera == display.Snapshot.Camera
                && ReferenceEquals(snapshot.Content, display.Snapshot.Content)
                && snapshot.VisibleSourceIds.SequenceEqual(display.Snapshot.VisibleSourceIds))
            {
                display.Snapshot = snapshot;
                display.CapacityResize = null;
            }
            else if (ReferenceEquals(snapshot, display.Snapshot))
            { RenderTouchRaster(display); return true; }
            else
            { CancelTouch(releaseContacts: false); return false; }
        }
        if (display.Snapshot.Viewport != TouchViewport())
        { CancelTouch(releaseContacts: false); return true; }
        if (display.CarryingCapacityResize && display.Adapter.ReadTouchCameraBasis()?.Snapshot.Overlays.Count > 0)
        { CancelTouch(releaseContacts: false); return false; }
        if (_touchSending) { RenderTouchRaster(display); return true; }
        if (display.Adapter.ReadTouchCameraBasis() is not { } basis
            || !ReferenceEquals(basis.Snapshot, display.Snapshot) && !SyncTouchBasis(basis))
        { CancelTouch(releaseContacts: false); return true; }

        // The glide can replay the already-held image. Don't start a new
        // raster worker for each animation tick; render the final camera normally.
        if (_touchFlick.IsGliding && display.Raster is not null)
        { RenderTouchRaster(display); return true; }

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
        if (_separatedFrameWork is { IsLateAssembly: true } late)
        {
            late.Invalid = true;
            RenderTouchRaster(display);
            return true;
        }
        if (_separatedFrameWork is { } work)
        {
            if (work.Task?.IsCompleted != true) { RenderTouchRaster(display); return true; }
            if (work.Ready && IsCurrentTouchCandidate(display, work.Candidate) && IsSeparatedWorkCurrent(work)
                && _singlePendingInput is null)
                return AdoptAdapterFrame(context, work.Candidate, CreateFrameTraceContext(work.Candidate.Identity), work, touchOnly: true);
            if (work.Ready && IsCurrentTouchCandidate(display, work.Candidate) && _singlePendingInput is not null)
            { RenderTouchRaster(display); return true; }
            if (work.Ready && !IsSeparatedWorkCurrent(work)) RetireObsoleteReadyFrame(work);
            else FinishSeparatedFrame(work);
            RetryConsumedTouchRequest(display, work.Candidate.Identity);
        }
        if (_pairCapacityCandidate is not null && TryResumeCapacityCandidate(context, touchOnly: true))
        { RenderTouchRaster(display); return true; }
        if (HasCurrentCompleteTouchFrame(display))
        {
            if (!ShowsCurrentTouchFrame(display) && _adapterFrameOwner is { } owner)
                SendCompositionFrame(owner, display.Snapshot);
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
            if (acquisition.RejectedBeforeSession && acquisition.Request.IsSameFrame(display.Attempt)) display.Attempt = null;
            RetireTouchAcquisition(acquisition);
            if (acquisition.Error is { } error && ReferenceEquals(acquisition.Epoch, display))
                display.Adapter.RecordRenderStageFault(error);
            if (candidate is not null)
            {
                if (valid && candidate.Identity.IsComplete && ReferenceEquals(acquisition.Epoch, display)
                    && IsCurrentTouchCandidate(display, candidate))
                {
                    // Keep the already-accounted old image while Single waits
                    // for capacity. The normal budget release wakes the worker.
                    display.GenerationCandidate = candidate;
                    if (!TryStartImageFrame(candidate, forceSingle: true)) candidate.Frame.Dispose();
                    RenderTouchRaster(display);
                    return true;
                }
                candidate.Frame.Dispose();
                RetryConsumedTouchRequest(display, candidate.Identity);
            }
            else if (acquisition.IssuedIdentity is { } issued)
                RetryConsumedTouchRequest(display, issued);
        }
        if (display.Adapter.GetAcquisitionRequest() is { } request && IsCurrentTouchRequest(display, request)
            && !request.IsSameFrame(display.Attempt))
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
            try
            {
                if (!work.IsValid) return;
                var result = work.Adapter.TryAcquireRequestedCandidate(request, out var rejectedBeforeSession);
                work.RejectedBeforeSession = rejectedBeforeSession;
                work.Store(result);
            }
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

    private void RenderTouchRaster(TouchDisplay display)
    {
        if (!ReferenceEquals(_touchDisplay, display) || _adapterTransferInProgress
            || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || !display.CarryingCapacityResize && ShowsCurrentTouchFrame(display)) return;
        var target = MapInputInteraction.SnapshotViewport(display.Snapshot);
        if (display.Raster is { } raster && raster.Images.TryAcquire() is { } lease)
        {
            var overlay = display.Snapshot.Overlays.Count > 0
                && (raster.Overlay is not null || raster.InputSnapshot?.Overlays.Count == 0
                    || lease.Value.SourcePreview?.InputSnapshot is not null) ? display.Snapshot : null;
            if (!display.CarryingCapacityResize && TryGetTouchTransform(raster, lease.Value, target, out var source, out var area))
            {
                var placement = new PresentationRect(area.X, area.Y, area.Width, area.Height);
                // An accepted frame has a known raster projection and draws overlays separately.
                var location = raster.RasterViewport is { } rasterViewport
                    ? new DisplayedRasterLocation(rasterViewport, source.ToSkia(), placement.ToSkia()) : (DisplayedRasterLocation?)null;
                SendCompositionPacket(PresentationImages.Borrow(lease), raster, source, placement, target,
                    overlay, display.Snapshot.Attribution,
                    new(target.Camera.CenterWorld, target.Camera.Zoom, target.Metrics.LogicalSize, target.Metrics.DeviceScale),
                    showLabels: raster.ShowLabels, inputSnapshot: display.Snapshot, drawEligibility: display.Eligibility,
                    visualOnly: true, rasterLocation: location);
                return;
            }
            // If this raster cannot cover the next camera, keep its most
            // recent placement instead of jumping back to its native zoom.
            var previous = ReferenceEquals(_compositionResourceIdentity, raster)
                && _compositionPacket is { VisualOnly: true } shown
                && ReferenceEquals(shown.DrawEligibility, display.Eligibility) ? shown : raster;
            var position = previous.Position;
            var destination = previous.Destination;
            if (display.CarryingCapacityResize)
            {
                var size = new SizeD(Bounds.Width, Bounds.Height);
                var sx = size.Width / position.LogicalSize.Width;
                var sy = size.Height / position.LogicalSize.Height;
                destination = new(destination.X * sx, destination.Y * sy, destination.Width * sx, destination.Height * sy);
                position = position with { LogicalSize = size };
            }
            var previousLocation = display.CarryingCapacityResize ? null : previous.RasterLocation;
            SendCompositionPacket(PresentationImages.Borrow(lease), raster, previous.Source, destination,
                previous.Viewport, display.CarryingCapacityResize ? null : overlay, display.Snapshot.Attribution, position,
                showLabels: previous.ShowLabels, inputSnapshot: previous.InputSnapshot, drawEligibility: display.Eligibility,
                inertiaBackground: previous.InertiaBackground, inertiaSceneCoverage: previous.InertiaSceneCoverage, visualOnly: true,
                rasterLocation: previousLocation);
            return;
        }
        if (_compositionPacket is not null) SendEmptyCompositionSelection(PresentationInvalidation.Input);
    }
}
