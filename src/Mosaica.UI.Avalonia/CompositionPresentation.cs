using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using AvaloniaControl = Avalonia.Controls.Control;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // Siblings: the map's custom child is below the normal UI attribution.
    // Neither host takes pointer hits; the existing MapControl input/link handling
    // continues to receive coordinates in the original control's space.
    private AvaloniaControl? _compositionMapHost;
    private AttributionHost? _compositionAttributionHost;
    private CompositionCustomVisual? _compositionMapVisual;
    private PresentationHandler? _compositionHandler;
    private PresentationRegistry? _compositionRegistry;
    private PresentationSelectionState? _compositionSelection;
    private bool _compositionAttributionInvalidationPending;
    private object? _compositionSession;
    private PresentationPacket? _compositionPacket;
    private AttributionSnapshot? _compositionDisplayedAttribution;
    private object? _compositionResourceIdentity;
    private long _compositionResourceId;
    private ulong? _wheelEarlyInput;
    private PresentationPacket? _wheelRetainedInputPacket;
    private MapSnapshot? _wheelBeforeInput;
    private Action? _deferredWheelInvalidation;
    internal Action? BeforeWheelEarlyImageSendForTesting { get; set; }
    internal Action<PresentationMessage>? PresentationMessageSinkForTesting { get; set; }

    internal PresentationHandler? CompositionHandlerForTesting => _compositionHandler;
    internal bool HasCompositionPresentationForTesting => _compositionMapVisual is not null;
    internal PresentationPacket? CompositionPacketForTesting => _compositionPacket;
    internal PresentationPosition? CompositionDrawnPositionForTesting => _compositionSelection?.DrawnPosition;
    internal long CompositionDrawnRevisionForTesting => _compositionSelection?.DrawnRevision ?? 0;
    internal int CompositionRegistryCountForTesting => _compositionRegistry?.Count ?? 0;

    internal void OnCompositionAdapterAttachmentChanged(bool attached)
    {
        if (attached) EnsureCompositionPresentation();
        else EndCompositionPresentation(PresentationInvalidation.Detach);
    }

    private void EnsureCompositionPresentation()
    {
        if (_compositionMapVisual is not null || _disposed
            || _presentationMode != MapPresentationMode.AdapterLive || !this.IsAttachedToVisualTree()) return;
        var element = ElementComposition.GetElementVisual(this);
        if (element is null) return;
        var selection = new PresentationSelectionState();
        var session = _compositionSession = new object();
        _compositionSelection = selection;
        _compositionMapHost = new AvaloniaControl { IsHitTestVisible = false };
        _compositionAttributionHost = new AttributionHost(this, session) { IsHitTestVisible = false };
        VisualChildren.Add(_compositionMapHost);
        VisualChildren.Add(_compositionAttributionHost);
        _compositionHandler = new PresentationHandler(drawn =>
        {
            // A Post from an old detached handler must not touch the new session.
            if (!ReferenceEquals(session, _compositionSession) || _disposed
                || drawn.Packet?.DrawEligibility is { IsEligible: false }) return;
            if (_compositionSelection?.AcceptDrawn(drawn.Stamp, drawn.Position) == true) OnCompositionPositionDrawn(drawn);
        }, keepLastDrawForTouch: true, onTouchDrawCleanupFault: exception =>
        {
            if (ReferenceEquals(session, _compositionSession))
                _presentationAdapter?.RecordRenderStageFault(exception);
        });
        _compositionHandler.OnHoldReleased = generation =>
        {
            if (ReferenceEquals(session, _compositionSession)) OnCompositionHoldReleased(generation);
        };
        _compositionMapVisual = element.Compositor.CreateCustomVisual(_compositionHandler);
        _compositionMapVisual.ClipToBounds = true;
        ElementComposition.SetElementChildVisual(_compositionMapHost, _compositionMapVisual);
        _compositionRegistry = new PresentationRegistry(message =>
            (PresentationMessageSinkForTesting ?? _compositionMapVisual.SendHandlerMessage)(message));
        ArrangeCompositionPresentation(Bounds.Size);
        InvalidateMeasure();
    }

    private void ArrangeCompositionPresentation(Size size)
    {
        if (_compositionMapHost is null || _compositionAttributionHost is null) return;
        ObserveHitViewport(new SizeD(size.Width, size.Height), GetRenderScaling());
        _compositionMapHost.Measure(size);
        _compositionAttributionHost.Measure(size);
        _compositionMapHost.Arrange(new Rect(size));
        _compositionAttributionHost.Arrange(new Rect(size));
        if (_compositionMapVisual is { } visual)
            visual.Size = new Vector2((float)Math.Max(0, size.Width), (float)Math.Max(0, size.Height));
    }

    private void EndCompositionPresentation(PresentationInvalidation reason)
    {
        // Close the held-map admission synchronously, before End is delivered.
        _wheelHandoffToken = 0;
        _compositionHandler?.CloseForTerminal();
        _compositionHandler?.InvalidateHitEvidence();
        CancelTouch(releaseContacts: true);
        _compositionHandler?.ClearLastTouchDraw(end: true);
        EndResumedDrag();
        ClearPressPresentationHold();
        CancelInertiaHandoff();
        ClearInertiaRelease();
        ReleaseInertiaWheelSource();
        var registry = _compositionRegistry;
        var selection = _compositionSelection;
        // Make late Posts inert before trying the End send or releasing resources.
        _compositionRegistry = null;
        _compositionSession = null;
        InvalidateWheelFrameAcquisition(terminal: true);
        InvalidateHeldFrameAcquisition();
        ClearWheelEarlyImage();
        _compositionHold = null;
        _compositionPacket = null;
        _compositionDisplayedAttribution = null;
        _compositionResourceIdentity = null;
        _compositionSelection = null;
        _compositionHandler = null;
        try
        {
            if (registry is not null && selection is not null)
                registry.End(selection.Invalidate(reason).Stamp);
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        {
            _presentationAdapter?.RecordRenderStageFault(exception);
        }
        finally
        {
            var map = _compositionMapHost;
            var attribution = _compositionAttributionHost;
            _compositionMapVisual = null;
            _compositionMapHost = null;
            _compositionAttributionHost = null;
            // A send hook can detach during this control's UI Render. Resource
            // End above is immediate; visual-tree mutation must wait until that
            // render pass ends. Captured old hosts cannot remove a reattached one.
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (map is not null)
                {
                    ElementComposition.SetElementChildVisual(map, null);
                    VisualChildren.Remove(map);
                }
                if (attribution is not null) VisualChildren.Remove(attribution);
            });
        }
    }

    private void OnCompositionPositionDrawn(PresentationDrawn drawn)
    {
        ObserveTouchDrawn(drawn);
        if (_wheelEarlyInput is not null && drawn.Packet is { } shown && ReferenceEquals(shown, _wheelRetainedInputPacket))
            RequestAdapterInvalidateSafe();
        ObserveInertiaWheelDrawn(drawn);
        if (drawn.Packet is { IsFormalFrame: true, Overlay: { } snapshot }
            && Volatile.Read(ref _inertiaRelease) is { } release && IsInertiaFinalFrame(release, snapshot))
            ClearInertiaRelease(release);
        if (drawn.Packet is { } displayed) _compositionDisplayedAttribution = displayed.Attribution;
        if ((drawn.Packet ?? _compositionPacket) is { } packet && _compositionResourceIdentity is { } source)
        {
            if (source is SkiaTileImageScene)
            {
                RetainedTilePreviewDrawsForTesting++;
                RetainedTilePreviewViewportForTesting = packet.Viewport;
            }
            _presentationAdapter?.RecordCompositionDrawn(source, packet.InputSnapshot ?? packet.Overlay ?? _adapterAcceptedSnapshot, packet, drawn,
                packet.InputVisualCenter);
        }
        _compositionAttributionHost?.InvalidateVisual();
    }

    internal void ClearWheelEarlyImage()
    {
        _wheelEarlyInput = null;
        _wheelRetainedInputPacket = null;
        _wheelBeforeInput = null;
    }

    // keepHoldOfInput: the input emitting itself retires its temporary preview;
    // if that same input still holds, resend the hold's own empty instead of
    // ending it with a hold-less empty.
    internal void InvalidateCompositionSelection(PresentationInvalidation reason, ulong? keepHoldOfInput = null)
    {
        if (reason != PresentationInvalidation.Input) CancelTouch(releaseContacts: reason is PresentationInvalidation.Stop
            or PresentationInvalidation.Dispose or PresentationInvalidation.Detach);
        if (reason != PresentationInvalidation.Input) EndResumedDrag();
        if (reason != PresentationInvalidation.Input) ClearPressPresentationHold();
        if (reason == PresentationInvalidation.Input && CompatibleInertiaRelease() is { } release)
        {
            ShowCompositionInertiaRelease(release);
            return;
        }
        ClearInertiaRelease();
        SendEmptyCompositionSelection(reason,
            keepHoldOfInput is { } input && reason == PresentationInvalidation.Input ? CurrentInputHoldTarget(input) : null);
    }

    private bool SendEmptyCompositionSelection(PresentationInvalidation reason, PresentationHoldTarget? hold = null)
    {
        // Only an input invalidation may ask the compositor to keep its last
        // drawn map; every other empty selection ends the hold.
        if (hold is null)
        {
            _compositionHold = null;
            _compositionHandler?.ReleaseStandIn();
            ReleaseInertiaWheelSource();
        }
        PrepareCompositionInvalidation(reason);
        if (_compositionRegistry is null || _compositionSelection is null) return false;
        var next = _compositionSelection.Fork();
        var state = next.Invalidate(reason);
        var before = _compositionSelection;
        var packet = _compositionPacket;
        var identity = _compositionResourceIdentity;
        _compositionSelection = next;
        _compositionPacket = null;
        _compositionResourceIdentity = null;
        try
        {
            if (_compositionRegistry.Send(new(state.Stamp, null) { Hold = hold, HoldGeneration = hold?.Generation ?? 0 }))
            {
                _compositionDisplayedAttribution = null;
                QueueCompositionAttributionInvalidation();
                return ReferenceEquals(_compositionSelection, next);
            }
            return false;
        }
        catch
        {
            if (ReferenceEquals(_compositionSelection, next))
            {
                _compositionHandler?.InvalidateHitEvidence();
                _compositionSelection = before; _compositionPacket = packet; _compositionResourceIdentity = identity;
            }
            throw;
        }
    }

    private void PrepareCompositionInvalidation(PresentationInvalidation reason)
    {
        // A camera request alone has not changed the pixels.
        _compositionHandler?.InvalidateHitEvidence(keepDisplayed: reason == PresentationInvalidation.Input);
        _compositionHandler?.ClearLastTouchDraw();
        CancelInertiaHandoff();
        ClearWheelEarlyImage();
    }

    internal void RequestCompositionInputInvalidation(ulong sequence, MapViewport? viewport,
        MapCamera? camera, MapCamera? releaseCamera = null, bool relativeZoom = false, bool touch = false,
        bool appCamera = false)
    {
        var session = _compositionSession;
        if (!global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && ReferenceEquals(session, _compositionSession)
                    && _presentationAdapter?.InputSequenceForTesting == sequence)
                    InvalidateInput();
            });
            return;
        }
        InvalidateInput();
        // Any input other than the wheel this source now serves ends it.
        if (Volatile.Read(ref _inertiaWheelSource) is { Input: { } bound } source && bound != sequence)
            ReleaseInertiaWheelSource(source);

        void InvalidateInput()
        {
            // An app camera reuses the wheel's early image; only a wheel continues inertia.
            // Hold a picture outside the new view instead, so partial images can replace it.
            var movesPicture = relativeZoom || appCamera && !_isPanning
                && camera is { } target && AcceptedPictureReaches(target);
            InvalidateWheelFrameAcquisition();
            if (!ReferenceEquals(session, _compositionSession)
                || _presentationAdapter?.InputSequenceForTesting != sequence) return;
            if (touch || OwnsCapacityResizeInput(viewport))
            {
                OwnTouchPresentationInput(sequence);
                _compositionHold = null;
                ClearWheelEarlyImage();
                ClearPressPresentationHold();
                ClearInertiaRelease();
                CancelInertiaHandoff();
                return;
            }
            if (_touch.HasContacts || _touchDisplay is not null)
                CancelTouch(releaseContacts: false);
            else
                _touch.CancelTaps();
            if (_resumedDrag is { } resumed && sequence != resumed.StopInput) EndResumedDrag();
            if (movesPicture || viewport is not null) ClearPressPresentationHold();
            else
            {
                CheckPressPresentationCompatibility(_presentationAdapter?.SnapshotForTesting);
                if (_isPanning || releaseCamera is not null)
                    _compositionHandler?.PressHold?.ExpectInput(sequence, camera ?? releaseCamera, releaseCamera is not null);
            }
            ClearWheelEarlyImage();
            if (Volatile.Read(ref _inertiaRelease) is { } hold)
            {
                if (hold.Sequence == sequence && releaseCamera == hold.Camera)
                {
                    ShowCompositionInertiaRelease(hold);
                    return;
                }
                ClearInertiaRelease(hold);
            }
            CancelInertiaHandoff();
            if (releaseCamera is { } released && TryReframeCompositionRelease(released)) return;
            // The UI metrics path has already selected a compatible new-epoch
            // packet atomically. Do not erase it with a second empty message.
            if (viewport is { } metrics && _compositionPacket is { } packet
                && packet.Position.LogicalSize == new SizeD(metrics.Width, metrics.Height)
                && packet.Position.DeviceScale == metrics.DeviceScale) return;
            var adapter = _presentationAdapter;
            var snapshot = adapter?.SnapshotForTesting;
            var deferFallback = false;
            if (movesPicture && TryKeepCompositionWheel(session, adapter, snapshot, sequence,
                out var retained, out deferFallback))
            {
                if (retained is not null && MatchesWheelPresentation(retained)
                    && IsCurrentWheelInput(session, adapter, snapshot, sequence))
                {
                    _wheelEarlyInput = sequence;
                    _wheelRetainedInputPacket = retained;
                    _wheelBeforeInput = snapshot;
                    if (retained.WheelOverlay is not null || (retained.Overlay ?? retained.InputSnapshot)?.Overlays.Count > 0)
                        _retainedOverlayWheel = new(adapter!, session!, sequence, snapshot!, retained);
                }
                return;
            }
            if (deferFallback)
            {
                // Leave the same raster available while the queued wheel is
                // resolved. A newer numbered input takes over its selection.
                var original = _compositionSelection;
                _deferredWheelInvalidation = () =>
                {
                    if (ReferenceEquals(original, _compositionSelection)
                        && IsCurrentWheelInput(session, adapter, snapshot, sequence))
                        SendEmpty();
                };
                return;
            }
            SendEmpty();

            void SendEmpty()
            {
                var hold = BeginCompositionHold(sequence, camera ?? releaseCamera, relativeZoom, releaseCamera is not null);
                if (relativeZoom && hold is not null && IsCurrentWheelInput(session, adapter, snapshot, sequence)
                    && TryContinueInertiaWheelPlacement(sequence, hold, snapshot)) return;
                if (SendEmptyCompositionSelection(PresentationInvalidation.Input, hold) && movesPicture
                    && IsCurrentWheelInput(session, adapter, snapshot, sequence))
                {
                    _wheelEarlyInput = sequence;
                }
            }
        }
    }

    private bool ShowCompositionInertiaRelease(InertiaRelease release)
    {
        // Once the final packet has been sent, leave it selected for the next
        // native draw; don't replace it with another copy of the fallback.
        if (!ReferenceEquals(_compositionResourceIdentity, release)
            && _compositionPacket is { IsFormalFrame: true, Overlay: { } formal }
            && IsInertiaFinalFrame(release, formal)) return true;
        if (release.DisplayPacket() is not { } packet || packet.Images.TryAcquire() is not { } lease) return false;
        var snapshot = CurrentPreviewOverlay(release.Before);
        var overlay = snapshot is { Overlays.Count: > 0 } ? snapshot : null;
        return SendCompositionPacket(PresentationImages.Borrow(lease), release, packet.Source, packet.Destination,
            packet.Viewport, overlay, overlay?.Attribution ?? packet.Attribution, packet.Position,
            showLabels: packet.ShowLabels, inputSnapshot: snapshot, inputVisualCenter: release.Drawn.Center,
            drawEligibility: release.Eligibility, inertiaBackground: packet.InertiaBackground,
            inertiaSceneCoverage: packet.InertiaSceneCoverage, visualOnly: release.NaturalEnd,
            provisionalEligibility: release.Eligibility);
    }

    private bool AcceptedPictureReaches(MapCamera camera) =>
        _adapterFrameOwner is { } owner && RetainedImageTransform.TryCreate(owner.Frame.Viewport,
            new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling())),
            out var placement, allowExtendedZoom: true) && placement.Intersects(Bounds.Size);

    private void FinishDeferredWheelInvalidation()
    {
        var pending = _deferredWheelInvalidation;
        _deferredWheelInvalidation = null;
        pending?.Invoke();
    }

    private bool IsCurrentWheelInput(object? session, AvaloniaMapPresentationAdapter? adapter,
        MapSnapshot? snapshot, ulong sequence) =>
        session is not null && ReferenceEquals(session, _compositionSession)
        && ReferenceEquals(adapter, _presentationAdapter)
        && adapter is { IsInputEnabled: true } && adapter.InputSequenceForTesting == sequence
        && adapter.SnapshotForTesting is { } current
        && ReferenceEquals(snapshot?.Content, current.Content) && snapshot?.Viewport == current.Viewport;

    private bool MatchesWheelPresentation(PresentationPacket? expected) =>
        ReferenceEquals(_compositionPacket, expected)
        && (expected is null || _compositionSelection?.Current.Stamp == expected.Stamp);

    private bool TryKeepCompositionWheel(object? session, AvaloniaMapPresentationAdapter? adapter,
        MapSnapshot? snapshot, ulong sequence, out PresentationPacket? sent, out bool deferFallback)
    {
        sent = null;
        deferFallback = false;
        if (_disposed || _compositionPacket is not { } packet || _compositionSelection is not { } before
            || _compositionRegistry is null || snapshot is not { IsRunning: true }
            || !IsCurrentWheelInput(session, adapter, snapshot, sequence)
            || _isPanning || _panPreviewImage is not null
            // During an input hold a new input starts a new hold generation instead.
            || _compositionHold is not null
            || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || (packet.Overlay ?? packet.InputSnapshot) is not { } source
            || !ReferenceEquals(source.Content, snapshot.Content)
            // Other markers are fine only when they are simply older ones.
            || !ReferenceEquals(source.Overlays, snapshot.Overlays) && packet.WheelOverlay is null
                && source.Revision >= snapshot.Revision
            || packet.Position.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || packet.Position.DeviceScale != GetRenderScaling())
            return false;
        using var lease = packet.Images.TryAcquire();
        if (lease is null || lease.Value.Scene is not null) return false;

        var wheelEpoch = _inputInteraction.WheelEpoch;
        var next = before.Fork();
        var decision = next.Select(new(checked(++_compositionResourceId), 0, packet.Position), ready: true);
        // Retain the displayed placement, including its drawing snapshot; only
        // the model can resolve the next wheel anchor/camera.
        // The keep checks above prove this placement for the current wheel.
        var hitTicket = packet.HitTicket?.CanCapture(packet) == true
            ? new DisplayedHitTicket(packet.HitTicket.Epoch, false, supportsVisualPlacement: true) : null;
        var retained = packet with
        {
            Stamp = decision.Stamp, HitTicket = hitTicket ?? packet.HitTicket,
            HoldReplacement = null, HoldProvisional = null, HoldProvisionalEligibility = null,
        };
        hitTicket?.Bind(retained);
        _compositionSelection = next;
        _compositionPacket = retained;
        try
        {
            if (TransferCompositionMessage(Message(retained.Stamp, retained)))
            {
                sent = retained;
                return true;
            }
        }
        catch (Exception exception)
        {
            if (AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
            {
                TryRollback();
                throw;
            }
            adapter!.RecordRenderStageFault(exception);
            if (!OwnsAttempt()) return true;
            // The sink may have delivered before throwing. Keep the attempted
            // stamp for both the immediate empty and any queued successor.
            deferFallback = _inputInteraction.HasQueuedWheel && _inputInteraction.WheelEpoch == wheelEpoch;
            return false;
        }
        // Fall back to the empty invalidation only if this attempt still owns
        // the input and selection. A reentrant input owns its own invalidation.
        return !TryRollback();

        bool TryRollback()
        {
            if (!OwnsAttempt()) return false;
            _compositionSelection = before;
            _compositionPacket = packet;
            return true;
        }

        bool OwnsAttempt() => ReferenceEquals(_compositionSelection, next)
            && MatchesWheelPresentation(retained)
            && IsCurrentWheelInput(session, adapter, snapshot, sequence);
    }

    internal void TrySendWheelEarlyImageAfterApply(
        AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot, ulong sequence, bool retryOverlayDuringRender = false)
    {
        var retained = _wheelRetainedInputPacket;
        if (_disposed || _wheelEarlyInput != sequence || (_presentationRenderDepth != 0 && !retryOverlayDuringRender)
            || _compositionSession is not { } session || _compositionSelection is not { } selection
            || !ReferenceEquals(adapter, _presentationAdapter) || adapter.InputSequenceForTesting != sequence
            || !MatchesWheelPresentation(retained) || !HasCompositionPresentationForTesting || DirectAdapterFramesForTesting
            || _isPanning || _panPreviewImage is not null
            || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || _adapterFrameOwner is not { } owner || _adapterAcceptedSnapshot is not { } accepted)
            return;

        var desired = _styleEntryModel?.Snapshot ?? snapshot;
        var hasOverlay = retained?.WheelOverlay is not null || accepted.Overlays.Count != 0 || desired.Overlays.Count != 0;
        var overlayBasis = hasOverlay ? FindWheelOverlayBasis(retained, owner, accepted, snapshot) : null;
        if ((hasOverlay || retryOverlayDuringRender) && overlayBasis is null) return;
        if (overlayBasis is not null && !desired.SameMapPosition(snapshot)) return;
        using var reference = owner.TryAcquirePresentationReference();
        if (reference is null || adapter.TryGetReadyImageDisplay(reference, accepted, Bounds.Size,
                compositionWheel: overlayBasis is not null) is not { } display
            || !ReferenceEquals(session, _compositionSession) || !ReferenceEquals(selection, _compositionSelection)
            || !ReferenceEquals(adapter, _presentationAdapter) || adapter.InputSequenceForTesting != sequence
            || _wheelEarlyInput != sequence || !MatchesWheelPresentation(retained))
            return;

        var beforeInput = _wheelBeforeInput;
        // Only consume this input's qualification, before transfer can reenter.
        ClearWheelEarlyImage();
        BeforeWheelEarlyImageSendForTesting?.Invoke();
        try
        {
            if (overlayBasis is not null && (!IsCurrentWheelInput(session, adapter, snapshot, sequence)
                || _styleEntryModel?.Snapshot.SameMapPosition(snapshot) != true || !MatchesWheelPresentation(retained)
                || !adapter.IsReadyImageDisplayCurrent(display)
                || FindWheelOverlayBasis(retained, owner, accepted, snapshot) is null))
                return;
            if (overlayBasis is not null && !ReferenceEquals(_styleEntryModel?.Snapshot.Overlays, desired.Overlays))
            {
                // Only the markers changed during preparation. This attempt must not publish, so
                // leave the change time to be applied and then try the same input again.
                global::Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                {
                    if (!IsCurrentWheelInput(session, adapter, snapshot, sequence) || !MatchesWheelPresentation(retained)) return;
                    _wheelEarlyInput = sequence;
                    _wheelRetainedInputPacket = retained;
                    _wheelBeforeInput = beforeInput;
                    RetryPendingWheelOverlayPreview();
                }, TimeSpan.FromMilliseconds(50));
                return;
            }
            if (overlayBasis is not null && (overlayBasis.OverlayPlan is null
                || !ReferenceEquals(overlayBasis.Overlay?.Overlays, desired.Overlays)))
                overlayBasis = overlayBasis.WithOverlay(desired);
            SendCompositionFrame(owner, accepted, display.Transform, wheelOverlayBasis: overlayBasis, wheelInput: sequence,
                wheelTarget: display.Snapshot, wheelEligibility: display.Eligibility,
                provisionalEligibility: display.Eligibility,
                transferred: packet =>
            {
                // An empty selection also sets _wheelEarlyInput, but did not
                // preserve a drawable predecessor.
                if (retained is not null && IsCurrentWheelInput(session, adapter, snapshot, sequence)
                    && adapter.IsReadyImageDisplayCurrent(display) && MatchesWheelPresentation(packet))
                {
                    if (_wheelAcquisitionTarget is { } target && target.Input == sequence
                        && target.Adapter == adapter && target.Session == session)
                        target.Packet = packet;
                    else _wheelAcquisitionTarget = new(adapter, session, sequence, display.Snapshot, packet);
                }
            });
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            adapter.RecordRenderStageFault(error);
        }
    }

    private PresentationPacket? FindWheelOverlayBasis(PresentationPacket? retained, AcceptedFrameLifetime owner,
        MapSnapshot accepted, MapSnapshot target)
    {
        // Changing markers can keep any packet from being drawn and recorded as the basis.
        // Every send replaces the markers, so the accepted image's own placement is enough.
        var basis = _compositionHandler?.WheelOverlayBasis ?? (retained is null ? null : UnscaledPlacement(retained, owner, accepted));
        if (retained is null || !ReferenceEquals(_compositionResourceIdentity, owner)
            || basis is null || _styleEntryModel?.Snapshot is not { } desired
            || !desired.SameMapPreviewInputs(target)
            || !ReferenceEquals(basis.Images, retained.Images) || basis.Images.IsClosed
            || !ReferenceEquals(basis.Overlay?.Content, accepted.Content)
            || basis.Position.LogicalSize != new SizeD(Bounds.Width, Bounds.Height)
            || basis.Position.DeviceScale != GetRenderScaling())
            return null;
        return basis;
    }

    // The plan is left out because the sender projects the latest markers anyway.
    private PresentationPacket UnscaledPlacement(PresentationPacket packet, AcceptedFrameLifetime owner, MapSnapshot accepted)
    {
        var visible = new SizeD(Bounds.Width, Bounds.Height);
        var viewport = new ViewportSnapshot(new CameraState(WebMercator.Project(accepted.Camera.Center),
            accepted.Camera.Zoom, 0, Insets.Zero), new ViewportMetrics(visible, packet.Position.DeviceScale));
        return packet with
        {
            Source = VisibleCrop(owner.Frame.Viewport, visible), Destination = new(0, 0, visible.Width, visible.Height),
            Viewport = viewport, WheelOverlay = null, IsWheelPreview = false, OverlayPlan = null,
            Position = new(viewport.Camera.CenterWorld, viewport.Camera.Zoom, visible, packet.Position.DeviceScale),
        };
    }

    private static PresentationRect VisibleCrop(ViewportSnapshot source, SizeD visible)
    {
        var dpi = source.Metrics.DeviceScale;
        return new((source.Metrics.LogicalSize.Width - visible.Width) * dpi / 2,
            (source.Metrics.LogicalSize.Height - visible.Height) * dpi / 2, visible.Width * dpi, visible.Height * dpi);
    }

    internal void RefreshWheelOverlayAfterApply()
    {
        RetryPendingWheelOverlayPreview();
        if (_adapterFrameOwner is { } owner) RefreshCurrentWheelOverlayPreview(owner);
    }

    private bool KeepCurrentWheelOverlayPreview(AcceptedFrameLifetime owner) =>
        RefreshCurrentWheelOverlayPreview(owner) || IsCurrentWheelOverlayPreview(owner);

    private bool RefreshCurrentWheelOverlayPreview(AcceptedFrameLifetime owner)
    {
        // A scaled image sent while there were no markers has no WheelOverlay yet.
        if (_compositionPacket is { } packet
            && (packet.WheelOverlay is not null || packet.Position.Zoom != owner.Frame.Viewport.Camera.Zoom)
            && _presentationAdapter is { SnapshotForTesting: { } current } adapter
            && (packet.WheelOverlay is not { } wheel || wheel is { Target: { } origin, Eligibility: { } eligibility }
                && adapter.IsImageTargetCurrent(origin, eligibility)
                && IsCurrentWheelInput(_compositionSession, adapter, origin, wheel.Input))
            && _styleEntryModel?.Snapshot is { } desired && desired.SameMapPosition(current)
            && _adapterAcceptedSnapshot is { } accepted
            && !ReferenceEquals(packet.Overlay?.Overlays, desired.Overlays)
            && FindWheelOverlayBasis(packet, owner, accepted, desired) is { } basis)
        {
            using var reference = owner.TryAcquirePresentationReference();
            if (reference is not null && adapter.TryGetReadyImageDisplay(reference, accepted, Bounds.Size, compositionWheel: true) is { } display)
                return SendCompositionFrame(owner, accepted, display.Transform, wheelOverlayBasis: basis.WithOverlay(desired),
                    wheelInput: adapter.InputSequenceForTesting, wheelTarget: display.Snapshot,
                    wheelEligibility: display.Eligibility, provisionalEligibility: display.Eligibility,
                    transferred: next =>
                    {
                        if (_wheelAcquisitionTarget is { } acquisition && ReferenceEquals(acquisition.Packet, packet))
                            acquisition.Packet = next;
                    });
        }
        return false;
    }

    private bool IsCurrentWheelOverlayPreview(AcceptedFrameLifetime owner) =>
        _compositionPacket is { } packet
        && _presentationAdapter is { } adapter
        && _adapterAcceptedSnapshot is { } accepted
        && (packet.WheelOverlay is not null || accepted.Overlays.Count > 0)
        && _styleEntryModel?.Snapshot is { } desired
        && adapter.SnapshotForTesting is { } target
        && ((packet.WheelOverlay is { Target: { } wheelTarget, Eligibility: { } eligibility } wheel
                && desired.SameMapPosition(wheelTarget)
                && IsCurrentWheelInput(_compositionSession, adapter, target, wheel.Input)
                && adapter.IsImageTargetCurrent(wheelTarget, eligibility))
            // The next wheel in the same gesture may be queued or applied
            // before its hosting result arrives. A programmatic camera has
            // neither the predecessor identity nor the incoming wheel origin.
            || (_wheelEarlyInput is { } next && _wheelBeforeInput is { } before
                && MatchesWheelPresentation(_wheelRetainedInputPacket)
                && IsCurrentWheelInput(_compositionSession, adapter, target, next)
                && (desired.SameMapPosition(before) || adapter.AppliesCurrentImageInput(desired))
                && (target.SameMapPosition(before) || adapter.AppliesCurrentImageInput(target))))
        && accepted.Viewport == target.Viewport && ReferenceEquals(accepted.Content, target.Content)
        && accepted.VisibleSourceIds.SequenceEqual(target.VisibleSourceIds)
        && FindWheelOverlayBasis(packet, owner, accepted, target) is not null;

    // Close inputs (an app sets Center, then Zoom) can apply an older one's snapshot in
    // between. It can place nothing for the latest input, so keep the picture until that applies.
    // Without markers, resending the picture where it is would also use up the early image.
    private bool KeepsPictureForNextInput() =>
        _wheelEarlyInput is { } input && _wheelBeforeInput is { } before
        && _wheelRetainedInputPacket is { } retained && MatchesWheelPresentation(retained)
        && _presentationAdapter is { SnapshotForTesting: { } applied } adapter
        && (!applied.SameMapPosition(before) || applied.Overlays.Count == 0 && retained.WheelOverlay is null)
        && !adapter.AppliesCurrentImageInput(applied)
        && adapter.IsRetainedOverlayWheelApplyPending(input);

    private void RetryPendingWheelOverlayPreview()
    {
        // Hosting input results can arrive after Apply. The UI render path
        // then gets the same scoped chance to issue the ready transform.
        if (_wheelEarlyInput is { } sequence && _presentationAdapter is { } adapter
            && adapter.SnapshotForTesting is { } target)
            TrySendWheelEarlyImageAfterApply(adapter, target, sequence, retryOverlayDuringRender: true);
    }

    private bool TryReframeCompositionRelease(MapCamera camera)
    {
        var packet = _compositionPacket;
        var snapshot = _presentationAdapter?.SnapshotForPanRelease;
        var sourceSnapshot = packet?.Overlay ?? packet?.InputSnapshot;
        var size = new SizeD(Bounds.Width, Bounds.Height);
        var dpi = GetRenderScaling();
        if (_disposed || packet is null || packet.WheelOverlay is not null
            || _compositionSelection is null || _compositionRegistry is null
            || snapshot is not { IsRunning: true } || sourceSnapshot is null
            || !sourceSnapshot.SameMapPreviewInputs(snapshot)
            || snapshot.Viewport != new MapViewport(size.Width, size.Height, dpi)
            || size.Width <= 0 || size.Height <= 0 || !double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || packet.Position.LogicalSize != size || packet.Position.DeviceScale != dpi
            || packet.Position.Zoom != camera.Zoom || packet.Viewport.Camera.BearingDegrees != 0
            || packet.Viewport.Camera.PaddingLogical != Insets.Zero) return false;
        using var lease = packet.Images.TryAcquire();
        if (lease is null || lease.Value.IsBackgroundOnly) return false;
        var target = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(size, dpi));
        if (!RetainedImageTransform.TryCreate(packet.Viewport, target, out var transform)) return false;
        var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, camera.Zoom));
        // Equal-size/equal-zoom viewports make the retained transform's origin
        // the logical translation. It already chooses the nearest world copy.
        var dx = transform.Destination.X;
        var dy = transform.Destination.Y;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return false;
        // Keep scene projection and overlay planning on that same world copy,
        // rather than moving the pixels locally but projecting their companions
        // against a camera one whole world away.
        var alignedCenter = new WorldXY(packet.Viewport.Camera.CenterWorld.X - dx * resolution,
            packet.Viewport.Camera.CenterWorld.Y + dy * resolution);
        target = new ViewportSnapshot(new CameraState(alignedCenter, camera.Zoom, 0, Insets.Zero), target.Metrics);
        var destination = packet.Destination with { X = packet.Destination.X + dx, Y = packet.Destination.Y + dy };
        var source = packet.Source;
        if (lease.Value.Scene is null)
        {
            if (source.Width <= 0 || source.Height <= 0) return false;
            var sx = packet.Destination.Width / source.Width;
            var sy = packet.Destination.Height / source.Height;
            destination = new(destination.X - source.X * sx, destination.Y - source.Y * sy,
                lease.Value.Geometry.Width * sx, lease.Value.Geometry.Height * sy);
            source = new(0, 0, lease.Value.Geometry.Width, lease.Value.Geometry.Height);
            if (!PreviewIntersectsViewport(new Rect(destination.X, destination.Y, destination.Width, destination.Height),
                    new Size(size.Width, size.Height))) return false;
        }
        var position = new PresentationPosition(target.Camera.CenterWorld, camera.Zoom, size, dpi);
        var next = _compositionSelection.Fork();
        var selected = next.Select(new(checked(++_compositionResourceId), 0, position), ready: true);
        var reframed = (packet with { Stamp = selected.Stamp, Position = position, Viewport = target,
            Source = source, Destination = destination,
            DrawEligibility = GetInertiaReleaseEligibility(), RecordInertiaDrawn = null, VisualOnly = false,
            CompleteFrameInput = null, HoldReplacement = null,
            HoldProvisional = GetInertiaReleaseEligibility() is not null ? _compositionHold?.Generation : null,
            HoldProvisionalEligibility = _compositionHold is not null ? GetInertiaReleaseEligibility() : null,
            InputVisualCenter = _compositionResourceIdentity is PanPreviewImage ? WebMercator.Unproject(alignedCenter) : packet.InputVisualCenter
        }).WithOverlay(snapshot.Overlays.Count > 0 ? snapshot : null);
        var before = _compositionSelection;
        _compositionSelection = next;
        _compositionPacket = reframed;
        try { _compositionRegistry.Send(Message(reframed.Stamp, reframed)); }
        catch
        {
            if (ReferenceEquals(_compositionSelection, next))
            { _compositionSelection = before; _compositionPacket = packet; }
            throw;
        }
        return true;
    }

    // The same positive-area intersection used by RenderPanPreview. A partial
    // preview remains visible on ordinary release; a disjoint/touching one does not.
    private static bool PreviewIntersectsViewport(Rect rect, Size size) =>
        PanImagePlacement.OverlapsViewport(rect.X, rect.Y, rect.Width, rect.Height, new SizeD(size.Width, size.Height));

    private void ReframeCompositionMetrics(SizeD size, double dpi)
    {
        if (_compositionPacket is not { } packet || _compositionSelection is null || _compositionRegistry is null
            || packet.Position.LogicalSize == size && packet.Position.DeviceScale == dpi) return;
        var reason = packet.Position.DeviceScale != dpi ? PresentationInvalidation.DeviceScale : PresentationInvalidation.Resize;
        if (packet.WheelOverlay is not null)
        {
            InvalidateCompositionSelection(reason);
            return;
        }
        // Only a complete, north-up CPU image with a finite nonempty logical
        // raster can survive this shape change. A scene requires exact source DPI.
        using var lease = packet.Images.TryAcquire();
        if (lease is null || lease.Value.Scene is not null || size.Width <= 0 || size.Height <= 0
            || !double.IsFinite(size.Width) || !double.IsFinite(size.Height) || !double.IsFinite(dpi) || dpi <= 0
            || packet.Viewport.Camera.BearingDegrees != 0 || packet.Viewport.Camera.PaddingLogical != Insets.Zero
            || packet.Source.Width <= 0 || packet.Source.Height <= 0)
        { InvalidateCompositionSelection(reason); return; }
        var sx = packet.Destination.Width / packet.Source.Width;
        var sy = packet.Destination.Height / packet.Source.Height;
        var destination = new PresentationRect(
            packet.Destination.X - packet.Source.X * sx + (size.Width - packet.Position.LogicalSize.Width) / 2,
            packet.Destination.Y - packet.Source.Y * sy + (size.Height - packet.Position.LogicalSize.Height) / 2,
            lease.Value.Geometry.Width * sx, lease.Value.Geometry.Height * sy);
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0 || sy <= 0
            || destination.X > 0 || destination.Y > 0
            || destination.X + destination.Width < size.Width || destination.Y + destination.Height < size.Height)
        { InvalidateCompositionSelection(reason); return; }
        // A surface change is not an input hold: end it so the reframed image
        // (or the following invalidation) is drawn normally.
        _compositionHold = null;
        var position = packet.Position with { LogicalSize = size, DeviceScale = dpi };
        var viewport = new ViewportSnapshot(packet.Viewport.Camera, new ViewportMetrics(size, dpi));
        var overlayPlan = PresentationPacket.PrepareOverlay(packet.Overlay, viewport);
        var hitTicket = _compositionHandler is { } handler
            ? new DisplayedHitTicket(handler.HitEpoch, packet.HitTicket?.Supports(packet) == true)
            : null;
        var next = _compositionSelection.Fork();
        var state = next.Select(new(checked(++_compositionResourceId), 0, position), ready: true);
        var reframed = packet with
        {
            Stamp = state.Stamp,
            Source = new(0, 0, lease.Value.Geometry.Width, lease.Value.Geometry.Height),
            Destination = destination,
            Position = position,
            Viewport = viewport,
            OverlayPlan = overlayPlan,
            HitTicket = hitTicket,
            RasterLocation = null,
            HoldReplacement = null, HoldProvisional = null, HoldProvisionalEligibility = null,
        };
        hitTicket?.Bind(reframed);
        // One atomic replacement message: no intermediate empty selection and no
        // pixel copy. The shared box must not be closed by this epoch transition.
        var before = _compositionSelection;
        _compositionSelection = next;
        _compositionPacket = reframed;
        try
        {
            _compositionRegistry.Send(Message(reframed.Stamp, reframed));
        }
        catch
        {
            if (ReferenceEquals(_compositionSelection, next))
            { _compositionSelection = before; _compositionPacket = packet; }
            throw;
        }
    }

    private bool SendCompositionScene(SkiaTileImageScene scene, ViewportSnapshot target, MapSnapshot snapshot,
        PresentationRect? inertiaCoverage = null)
    {
        var size = new SizeD(Bounds.Width, Bounds.Height);
        var latest = CurrentPreviewOverlay(snapshot) ?? snapshot;
        return SendCompositionPacket(PresentationImages.Create(scene), scene, default, default, target,
            latest.Overlays.Count > 0 ? latest : null, latest.Attribution,
            new(target.Camera.CenterWorld, target.Camera.Zoom, size, target.Metrics.DeviceScale),
            inputSnapshot: latest, drawEligibility: GetInertiaPacketEligibility(), recordInertiaDrawn: GetInertiaDrawRecorder(),
            inertiaBackground: _panInertia?.Background, inertiaSceneCoverage: inertiaCoverage,
            provisionalEligibility: GetInertiaPacketEligibility());
    }

    private bool SendCompositionFrame(AcceptedFrameLifetime lifetime, MapSnapshot snapshot,
        RetainedImageTransform? transform = null, Action<PresentationPacket>? transferred = null,
        bool newCandidate = false, PresentationPacket? wheelOverlayBasis = null, ulong wheelInput = 0,
        MapSnapshot? wheelTarget = null, PanPreviewDisplayEligibility? wheelEligibility = null,
        bool reuseCurrentWheelPreview = false, PanPreviewDisplayEligibility? provisionalEligibility = null,
        ulong? frameOrigin = null)
    {
        if (_compositionRegistry is null || _compositionSelection is null) return false;
        var images = PresentationImages.TryCreate(lifetime);
        if (images is null) return false;
        var source = lifetime.Frame.Viewport;
        var visible = new SizeD(Bounds.Width, Bounds.Height);
        var dpi = source.Metrics.DeviceScale;
        var target = new ViewportSnapshot(new CameraState(WebMercator.Project(snapshot.Camera.Center),
            snapshot.Camera.Zoom, 0, Insets.Zero), new ViewportMetrics(visible, GetRenderScaling()));
        // Render can revisit a pending replacement before the compositor draws it.
        // Use its formal crop only for the exact same centred, unscaled raster;
        // the normal packet checks still decide whether the send is redundant.
        if (reuseCurrentWheelPreview && transform is { } retained
            && _compositionPacket is { HoldReplacement: { } replacement } previous
            && ReferenceEquals(_compositionResourceIdentity, lifetime)
            && ReferenceEquals(previous.Overlay, snapshot) && previous.Viewport == target
            && HoldReplacementFor(snapshot, previous.Position) == replacement
            && retained.TargetZoom == source.Camera.Zoom
            && retained.Destination == new Rect((visible.Width - source.Metrics.LogicalSize.Width) / 2,
                (visible.Height - source.Metrics.LogicalSize.Height) / 2,
                source.Metrics.LogicalSize.Width, source.Metrics.LogicalSize.Height))
            transform = null;
        PresentationRect crop, destination;
        if (transform is { } scaled)
        {
            crop = new(0, 0, images.Geometry.Width, images.Geometry.Height);
            var rect = scaled.Destination;
            destination = new(rect.X, rect.Y, rect.Width, rect.Height);
            target = CompositionTargetFromImage(source, destination, new(0, 0,
                source.Metrics.LogicalSize.Width, source.Metrics.LogicalSize.Height), visible, scaled.TargetZoom);
        }
        else
        {
            crop = VisibleCrop(source, visible);
            destination = new(0, 0, visible.Width, visible.Height);
        }
        var position = new PresentationPosition(target.Camera.CenterWorld, target.Camera.Zoom, visible, target.Metrics.DeviceScale);
        WheelOverlayTransform? wheelOverlay = null;
        if (wheelOverlayBasis is { } basis)
        {
            if (WheelOverlayTransform.TryCreate(basis, crop, destination, wheelInput) is not { } placement)
            { images.Dispose(); return false; }
            wheelOverlay = placement with { Target = wheelTarget, Eligibility = wheelEligibility };
        }
        var inputMatchesRaster = transform is null && source.Camera.CenterWorld == target.Camera.CenterWorld
            && source.Camera.Zoom == target.Camera.Zoom && dpi == position.DeviceScale
            && crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0
            && crop.X + crop.Width <= images.Geometry.Width + 0.5
            && crop.Y + crop.Height <= images.Geometry.Height + 0.5;
        var holdReplacement = inputMatchesRaster && wheelInput == 0 && wheelOverlayBasis is null
            ? HoldReplacementFor(snapshot, position) : null;
        var scaledHits = transform is not null && (wheelOverlay is not null
            || snapshot.Overlays.Count == 0 && (wheelInput != 0 || target.Camera.Zoom != source.Camera.Zoom));
        return SendCompositionPacket(images, lifetime, crop, destination, target, wheelOverlayBasis?.Overlay ?? snapshot,
            snapshot.Attribution, position,
            showLabels: transform is null || Math.Abs(target.Camera.Zoom - source.Camera.Zoom) <= 1,
            holdReplacement: holdReplacement,
            transferred: transferred, completeFrameInput: newCandidate && lifetime.Frame.IsComplete
                ? snapshot.InputOriginSequence ?? frameOrigin : null,
            loadTicket: newCandidate || inputMatchesRaster && wheelInput == 0 && wheelOverlayBasis is null
                ? lifetime.LoadTicket : null,
            supportsHits: inputMatchesRaster,
            isWheelPreview: wheelInput != 0, wheelOverlay: wheelOverlay,
            rasterLocation: scaledHits ? new(source, crop.ToSkia(), destination.ToSkia()) : null,
            rasterViewport: source,
            // Provisional only with the revocable right its path proved (the
            // ready display or held mapping eligibility); never evidence.
            provisionalEligibility: transform is not null ? provisionalEligibility : null,
            wheelOverlayBasis: wheelOverlayBasis, reuseCurrentWheelPreview: reuseCurrentWheelPreview && !newCandidate);
    }

    private ViewportSnapshot CompositionTargetFromImage(ViewportSnapshot source, PresentationRect destination,
        PresentationRect rasterBounds, SizeD visible, double? targetZoom = null)
    {
        var scale = destination.Width / rasterBounds.Width;
        var recoveredZoom = source.Camera.Zoom + Math.Log2(scale);
        // A preview rectangle may not carry a camera. Snap only round-off
        // outside the canonical limits; do not hide a genuinely invalid zoom.
        const double roundingTolerance = 8 * 2.2204460492503131e-16;
        var upperTolerance = roundingTolerance * TileId.MaxZoomLevel;
        var zoom = targetZoom ?? (recoveredZoom < 0 && recoveredZoom >= -roundingTolerance ? 0
            : recoveredZoom > TileId.MaxZoomLevel && recoveredZoom <= TileId.MaxZoomLevel + upperTolerance
                ? TileId.MaxZoomLevel : recoveredZoom);
        // Preserve the rectangle's original world-copy placement.
        var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, recoveredZoom));
        var anchorX = destination.X + (source.Metrics.LogicalSize.Width / 2 - rasterBounds.X) * scale;
        var anchorY = destination.Y + (source.Metrics.LogicalSize.Height / 2 - rasterBounds.Y) * scale;
        var center = new WorldXY(source.Camera.CenterWorld.X + (visible.Width / 2 - anchorX) * resolution,
            source.Camera.CenterWorld.Y - (visible.Height / 2 - anchorY) * resolution);
        return new(new CameraState(center, zoom, 0, Insets.Zero), new ViewportMetrics(visible, GetRenderScaling()));
    }

    private MapSnapshot? CurrentPreviewOverlay(MapSnapshot? basis) =>
        basis is not null && _presentationAdapter?.SnapshotForTesting is { IsRunning: true } current
            && basis.SameMapPreviewInputs(current) ? current : basis;

    private bool SendCompositionPreview(PanPreviewImage preview, Rect rect)
    {
        var images = PresentationImages.TryCreate(preview);
        if (images is null) return false;
        var destination = new PresentationRect(rect.X, rect.Y, rect.Width, rect.Height);
        var raster = preview.RasterBounds;
        var visible = new SizeD(Bounds.Width, Bounds.Height);
        var target = CompositionTargetFromImage(preview.Viewport, destination,
            new(raster.X, raster.Y, raster.Width, raster.Height), visible);
        var snapshot = CurrentPreviewOverlay(preview.InputSnapshot ?? _adapterAcceptedSnapshot);
        var overlay = snapshot is { Overlays.Count: > 0 } ? snapshot : null;
        var attribution = snapshot?.Attribution ?? _currentAttribution;
        if (attribution is null) { images.Dispose(); return false; }
        return SendCompositionPacket(images, preview, new(0, 0, images.Geometry.Width, images.Geometry.Height),
            destination, target, overlay, attribution,
            new(target.Camera.CenterWorld, target.Camera.Zoom, visible, target.Metrics.DeviceScale),
            inputSnapshot: snapshot, inputVisualCenter: _panPreviewVisualCenter,
            drawEligibility: GetInertiaPacketEligibility() ?? _resumedDrag?.Eligibility,
            recordInertiaDrawn: GetInertiaDrawRecorder(), inertiaBackground: _panInertia?.Background,
            provisionalEligibility: preview.DisplayEligibility ?? GetInertiaPacketEligibility() ?? _resumedDrag?.Eligibility
                ?? (ReferenceEquals(preview, _panPreviewImage) ? PreviewHoldRight(preview) : null));
    }

    private bool SendCompositionPacket(PresentationImages images, object resourceIdentity,
        PresentationRect source, PresentationRect destination, ViewportSnapshot viewport,
        MapSnapshot? overlay, AttributionSnapshot attribution, PresentationPosition position,
        bool showLabels = true, MapSnapshot? inputSnapshot = null, LngLat? inputVisualCenter = null,
        Action<PresentationPacket>? transferred = null, PanPreviewDisplayEligibility? drawEligibility = null,
        Action<PresentationPacket, PresentationLifetime<PresentationImages>.Lease>? recordInertiaDrawn = null,
        Action<SKCanvas, SizeD>? inertiaBackground = null,
        PresentationRect? inertiaSceneCoverage = null, bool visualOnly = false, ulong? completeFrameInput = null,
        MapLoadDrawTicket? loadTicket = null, bool supportsHits = false, bool isWheelPreview = false,
        WheelOverlayTransform? wheelOverlay = null, PresentationPacket? wheelOverlayBasis = null,
        bool reuseCurrentWheelPreview = false, PresentationHoldReplacement? holdReplacement = null,
        PanPreviewDisplayEligibility? provisionalEligibility = null, bool holdProvisionalStaysInGeneration = false,
        PresentationHoldTarget? continuingInertiaWheelHold = null, DisplayedRasterLocation? rasterLocation = null,
        ViewportSnapshot? rasterViewport = null)
    {
        var holdProvisional = provisionalEligibility is not null ? _compositionHold?.Generation : null;
        if (holdProvisional is null) provisionalEligibility = null;
        if (holdProvisional is null) holdProvisionalStaysInGeneration = false;
        if (_compositionRegistry is null || _compositionSelection is null) { images.Dispose(); return false; }
        var previous = _compositionPacket;
        var hitTicket = _compositionHandler is { } handler
            ? new DisplayedHitTicket(handler.HitEpoch, supportsHits && _styleEntryModel is not null,
                supportsVisualPlacement: rasterLocation is not null && _styleEntryModel is not null)
            : null;
        var sameResource = ReferenceEquals(resourceIdentity, _compositionResourceIdentity)
            && previous is not null && !previous.Images.IsClosed;
        PresentationLifetime<PresentationImages> box;
        if (sameResource) { images.Dispose(); box = previous!.Images; }
        else box = new(images);
        try
        {
            var samePlacement = sameResource && previous!.Source == source && previous.Destination == destination
                && previous.Viewport == viewport && ReferenceEquals(previous.Overlay, overlay)
                && ReferenceEquals(previous.Attribution, attribution) && previous.ShowLabels == showLabels
                && ReferenceEquals(previous.InputSnapshot, inputSnapshot) && previous.InputVisualCenter == inputVisualCenter
                && ReferenceEquals(previous.DrawEligibility, drawEligibility) && previous.VisualOnly == visualOnly
                && previous.HitTicket?.Epoch == hitTicket?.Epoch
                && (previous.HitTicket?.Supports(previous) == true) == (supportsHits && _styleEntryModel is not null)
                && previous.WheelOverlay == wheelOverlay
                && ReferenceEquals(previous.InertiaBackground, inertiaBackground)
                && previous.InertiaSceneCoverage == inertiaSceneCoverage
                && previous.HoldReplacement == holdReplacement && previous.HoldProvisional == holdProvisional
                && ReferenceEquals(previous.HoldProvisionalEligibility, provisionalEligibility)
                && previous.HoldProvisionalStaysInGeneration == holdProvisionalStaysInGeneration;
            if (samePlacement && previous!.IsWheelPreview == isWheelPreview) return true;
            // A retained resend of the very same wheel image must not replace
            // the packet that qualifies the worker. Do not reuse it for a new accepted frame.
            if (samePlacement && reuseCurrentWheelPreview && !isWheelPreview && !visualOnly
                && transferred is null && loadTicket is null && completeFrameInput is null
                && wheelOverlay is null && wheelOverlayBasis is null && overlay is { Overlays.Count: 0 }
                && previous is { IsWheelPreview: true, LoadTicket: null, CompleteFrameInput: null }
                && previous.Position == position
                && _wheelAcquisitionTarget is { } wheel && ReferenceEquals(wheel.Packet, previous)
                && IsCurrentWheelAcquisitionTarget(wheel)) return true;
            var sameOverlays = ReferenceEquals(previous?.Overlay?.Overlays, overlay?.Overlays);
            var overlayPlan = wheelOverlayBasis is { } basis ? basis.OverlayPlan
                : sameOverlays && previous?.Viewport == viewport && previous.WheelOverlay is null ? previous.OverlayPlan
                : PresentationPacket.PrepareOverlay(overlay, viewport, previous?.OverlayPlan);
            var next = _compositionSelection.Fork();
            if (continuingInertiaWheelHold is not null) next.Invalidate(PresentationInvalidation.Input);
            var sameSelection = continuingInertiaWheelHold is null && sameResource && ReferenceEquals(previous!.Overlay, overlay)
                && ReferenceEquals(previous.Attribution, attribution);
            var decision = sameSelection
                ? next.Move(position)
                : next.Select(new(checked(++_compositionResourceId), 0, position), ready: true);
            var packet = new PresentationPacket(decision.Stamp, box, source, destination, viewport, overlay, attribution, position)
            { ShowLabels = showLabels, InputSnapshot = inputSnapshot, InputVisualCenter = inputVisualCenter, OverlayPlan = overlayPlan,
                DrawEligibility = drawEligibility, RecordInertiaDrawn = recordInertiaDrawn, VisualOnly = visualOnly,
                CompleteFrameInput = completeFrameInput,
                InertiaBackground = inertiaBackground, InertiaSceneCoverage = inertiaSceneCoverage, LoadTicket = loadTicket,
                HitTicket = hitTicket, IsWheelPreview = isWheelPreview, WheelOverlay = wheelOverlay,
                RasterLocation = rasterLocation, RasterViewport = rasterViewport,
                HoldReplacement = holdReplacement, HoldProvisional = holdProvisional,
                HoldProvisionalEligibility = provisionalEligibility,
                HoldProvisionalStaysInGeneration = holdProvisionalStaysInGeneration,
                MarkerImages = wheelOverlayBasis is { } drawnBasis ? drawnBasis.MarkerImages
                    : sameOverlays ? previous?.MarkerImages : SkiaMarkerAdornments.CaptureImages(overlay?.Overlays) };
            hitTicket?.Bind(packet);
            var before = _compositionSelection;
            var previousIdentity = _compositionResourceIdentity;
            // Reserve the stamp before the external send boundary so a reentrant
            // Stop/input receives a strictly newer stamp and cannot be overwritten.
            _compositionSelection = next;
            _compositionPacket = packet;
            _compositionResourceIdentity = resourceIdentity;
            try
            {
                if (!TransferCompositionMessage(Message(packet.Stamp, packet) with { Hold = continuingInertiaWheelHold })) return false;
                if (ReferenceEquals(_compositionSelection, next))
                {
                    ClearWheelEarlyImage();
                    _retainedOverlayWheel = null;
                    transferred?.Invoke(packet);
                }
            }
            catch
            {
                if (ReferenceEquals(_compositionSelection, next))
                {
                    _compositionSelection = before;
                    _compositionPacket = previous;
                    _compositionResourceIdentity = previousIdentity;
                }
                throw;
            }
            return true;
        }
        catch
        {
            if (!sameResource) box.Close();
            throw;
        }
    }

    private bool TransferCompositionMessage(PresentationMessage message)
    {
        // Preserve the accepted-tuple transaction's reentry boundary. The sink
        // can request another render, but that render must not admit C while B
        // is still in its handoff (or recurse into B's sink).
        var previous = _adapterTransferInProgress;
        _adapterTransferInProgress = true;
        try { return _compositionRegistry?.Send(message) == true; }
        finally
        {
            _adapterTransferInProgress = previous;
            if (!previous && _adapterPendingRender
                && _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active })
            {
                _adapterPendingRender = false;
                RequestAdapterInvalidateAfterRender();
            }
        }
    }

    private void QueueCompositionAttributionInvalidation()
    {
        if (_compositionAttributionInvalidationPending || _compositionAttributionHost is not { } host) return;
        _compositionAttributionInvalidationPending = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _compositionAttributionInvalidationPending = false;
            if (!_disposed && ReferenceEquals(host, _compositionAttributionHost)) host.InvalidateVisual();
        });
    }

    private sealed class AttributionHost(MapControl owner, object session) : AvaloniaControl
    {
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (!owner._disposed && ReferenceEquals(session, owner._compositionSession))
                owner.RenderAttributionOverlay(context);
        }
    }
}
