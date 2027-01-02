using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private sealed class PanInertiaRun(AvaloniaMapPresentationAdapter adapter, object epoch,
        ConditionalCameraStart initial, MapSnapshot snapshot, ViewportSnapshot basis, MapPanDecay motion, long started,
        LngLat center, LngLat dragEnd)
    {
        internal readonly AvaloniaMapPresentationAdapter Adapter = adapter;
        internal readonly object Epoch = epoch;
        internal readonly ConditionalCameraStart Initial = initial;
        internal readonly MapSnapshot Snapshot = snapshot;
        internal readonly ViewportSnapshot Basis = basis;
        internal readonly MapPanDecay Motion = motion;
        internal readonly long Started = started;
        internal LngLat Center = center;
        internal readonly LngLat DragEnd = dragEnd;
        internal readonly ulong Input = adapter.InputSequenceForTesting;
        internal readonly InertiaPresentationHandoff Handoff = new();
        internal long? BufferGeneration;
        internal long? BufferStarted;
        internal TimeSpan? BufferDuration;
        internal readonly object BackgroundIdentity = new();
        internal readonly Action<SKCanvas, SizeD>? Background =
            SkiaBackgroundRenderer.Prepare(snapshot.Content?.Style.Style, basis.Camera.Zoom);
        internal (SkiaTileImageScene Scene, ViewportSnapshot Source)? TileBasis;
        private InertiaDrawn? _drawn;
        internal InertiaDrawn? Drawn => Volatile.Read(ref _drawn);
        internal InertiaDrawn? TakeDrawn() => Interlocked.Exchange(ref _drawn, null);
        internal void RecordDrawn(PresentationPacket packet, PresentationLifetime<PresentationImages>.Lease lease)
        {
            var center = packet.InputVisualCenter ?? WebMercator.Unproject(packet.Position.Center);
            RecordDrawn(center, packet with
            {
                Images = new(PresentationImages.Borrow(lease.Duplicate())),
                DrawEligibility = null,
                RecordInertiaDrawn = null,
            });
        }

        internal void RecordDrawn(LngLat center, PresentationPacket packet) =>
            Interlocked.Exchange(ref _drawn, new InertiaDrawn(center, packet))?.Dispose();

        internal void RecordDirect(LngLat center, ViewportSnapshot target, PresentationImages images,
            PresentationRect source = default, PresentationRect destination = default, PresentationRect? sceneCoverage = null,
            MapSnapshot? overlay = null, ProjectedOverlayPlan? plan = null,
            IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? markers = null)
        {
            var size = target.Metrics.LogicalSize;
            RecordDrawn(center, new(default, new(images), source, destination, target, overlay,
                Snapshot.Attribution, new(target.Camera.CenterWorld, target.Camera.Zoom, size, target.Metrics.DeviceScale))
            {
                InputSnapshot = Snapshot, InputVisualCenter = center, InertiaBackground = Background,
                InertiaSceneCoverage = sceneCoverage, OverlayPlan = plan, MarkerImages = markers,
            });
        }
        internal object? Reservation;
        internal bool Ending;
    }

    private sealed record InertiaDrawn(LngLat Center, PresentationPacket Packet) : IDisposable
    {
        public void Dispose() => Packet.Images.Close();
    }

    private sealed record InertiaRelease(InertiaDrawn Drawn, MapSnapshot Before, MapCamera Camera,
        ulong Sequence, AvaloniaMapPresentationAdapter Adapter, bool NaturalEnd)
    {
        internal readonly PanPreviewDisplayEligibility Eligibility = new();
        internal bool Applied;
        internal PresentationPacket? DisplayPacket() => NaturalEnd
            ? Drawn.Packet.MoveInertiaImage(WebMercator.Project(Camera.Center))
            : Drawn.Packet;
        internal bool Matches(MapSnapshot? snapshot) =>
            snapshot is { IsRunning: true } && Before.SameMapPreviewInputs(snapshot)
            && (Before.SameMapPosition(snapshot)
                || (Applied || Adapter.ResolvedInputOf(snapshot) == Sequence) && snapshot.Camera == Camera);
    }

    private static bool IsInertiaFinalFrame(InertiaRelease release, MapSnapshot snapshot) =>
        !release.Before.SameMapPosition(snapshot) && release.Matches(snapshot);

    private readonly TimeProvider _animationClock;
    private readonly IAnimationFrameScheduler _animationScheduler;
    private readonly PanReleaseVelocity _panInertiaSamples = new();
    private long _panSampleStart;
    private PanInertiaRun? _panInertia;
    private PanPreviewDisplayEligibility? _inertiaPacketEligibility;
    private InertiaPresentationHandoff? _inertiaHandoff;
    private InertiaRelease? _inertiaRelease;

    private void HoldInertiaForPress(PanInertiaRun run, InertiaDrawn? drawn)
    {
        if (drawn is not null && CanShowInertiaPreview(run))
            HoldInertiaPacketForPress(drawn.Packet, run.Snapshot);
    }

    private void HoldNaturalReleaseForPress()
    {
        if (_compositionHandler is not { } handler || CompatibleInertiaRelease() is not { NaturalEnd: true } release
            || release.Camera.Zoom != Zoom || release.Adapter.SnapshotForTesting?.Camera.Zoom != release.Camera.Zoom) return;
        // An admitted final frame may have drawn before its UI notification.
        PresentationStamp? selectedFinalStamp = null;
        if (_compositionPacket is { IsFormalFrame: true, Overlay: { } snapshot } selected && IsInertiaFinalFrame(release, snapshot))
        {
            if (handler.LastWholeDrawStamp == selected.Stamp) return;
            if (selected.CompleteFrameInput == release.Sequence) selectedFinalStamp = selected.Stamp;
        }
        HoldInertiaPacketForPress(release.DisplayPacket(), release.Before, release.Sequence, selectedFinalStamp);
    }

    private void HoldInertiaPacketForPress(PresentationPacket? packet, MapSnapshot basis,
        ulong? naturalReleaseInput = null, PresentationStamp? selectedFinalStamp = null)
    {
        if (_compositionHandler is not { } handler || DirectAdapterFramesForTesting
            || packet?.Images.TryAcquire() is not { } lease) return;
        if (!packet.CoversMap(lease.Value)) { lease.Dispose(); return; }
        var images = PresentationImages.Borrow(lease);
        var snapshot = CurrentPreviewOverlay(basis);
        var overlay = snapshot is { Overlays.Count: > 0 } ? snapshot : null;
        if (!ReferenceEquals(packet.Overlay?.Overlays, overlay?.Overlays))
            packet = packet.WithOverlay(overlay);
        handler.SetPressHold(new(packet with { Images = new(images) }, images, basis, naturalReleaseInput, selectedFinalStamp));
    }

    private void ClearPressPresentationHold() => _compositionHandler?.SetPressHold(null);

    // Inside the inertia draw gate: an admitted inertia draw has finished, so
    // run.Drawn is what actually painted. Hand exactly that frame, display-only,
    // to the hold the stopping wheel is about to start.
    private void ReserveInertiaForWheel(PanInertiaRun run, InertiaDrawn? drawn, PanPreviewDisplayEligibility gate)
    {
        _wheelHandoffToken = 0;
        if (_compositionHandler is not { } handler || DirectAdapterFramesForTesting
            || drawn is null || !CanShowInertiaPreview(run)) return;
        handler.ReserveWheelHandoff(drawn.Packet, gate, NextWheelHandoffToken());
        BorrowInertiaWheelSource(drawn.Packet, _wheelHandoffToken);
    }

    private void CheckPressPresentationCompatibility(MapSnapshot? snapshot)
    {
        if (_compositionHandler?.PressHold is { Basis: var basis } && (snapshot is not { IsRunning: true }
            || snapshot.Camera.Zoom != basis.Camera.Zoom || !basis.SameMapPreviewInputs(snapshot)))
            ClearPressPresentationHold();
    }

    private void ClearInertiaRelease(InertiaRelease? expected = null)
    {
        var release = Volatile.Read(ref _inertiaRelease);
        if (release is null || expected is not null && !ReferenceEquals(expected, release)
            || !ReferenceEquals(Interlocked.CompareExchange(ref _inertiaRelease, null, release), release)) return;
        release.Eligibility.Invalidate();
        release.Drawn.Dispose();
    }

    private InertiaRelease? CompatibleInertiaRelease()
    {
        var release = Volatile.Read(ref _inertiaRelease);
        if (release is null) return null;
        if (ReferenceEquals(release.Adapter, _presentationAdapter) && release.Matches(release.Adapter.SnapshotForTesting)
            && release.Before.Viewport == new MapViewport(Bounds.Width, Bounds.Height, GetRenderScaling()))
            return release;
        ClearInertiaRelease(release);
        return null;
    }

    private bool RenderInertiaRelease(DrawingContext context)
    {
        if (CompatibleInertiaRelease() is not { } release) return false;
        if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            return ShowCompositionInertiaRelease(release);
        if (release.DisplayPacket() is not { } packet || packet.Images.TryAcquire() is not { } lease) return false;
        var operation = new InertiaReleaseDraw(packet.WithOverlay(CurrentPreviewOverlay(release.Before)),
            release.Eligibility, lease);
        try { context.Custom(operation); }
        catch { operation.Dispose(); throw; }
        return true;
    }

    private sealed class InertiaReleaseDraw(PresentationPacket packet, PanPreviewDisplayEligibility eligibility,
        PresentationLifetime<PresentationImages>.Lease lease) : ICustomDrawOperation
    {
        private readonly object _gate = new();
        private bool _disposed;
        public Rect Bounds => new(0, 0, packet.Position.LogicalSize.Width, packet.Position.LogicalSize.Height);
        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Render(ImmediateDrawingContext context)
        {
            lock (_gate)
            {
                if (_disposed || context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
                eligibility.TryDraw(() =>
                {
                    using var skia = feature.Lease();
                    PresentationRenderer.Render(packet, lease, skia.SkCanvas);
                });
            }
        }
        public void Dispose() { lock (_gate) { if (!_disposed) { _disposed = true; lease.Dispose(); } } }
    }

    private void BeginPanInertiaSamples(Point origin, uint inputTimestamp)
    {
        _panInertiaSamples.Clear();
        _panSampleStart = _animationClock.GetTimestamp();
        _panInertiaSamples.Record(TimeSpan.Zero, ToScreen(origin), inputTimestamp);
    }

    private void RecordPanInertiaSample(IPointer pointer, Point current, uint inputTimestamp)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive || pointer.Type != PointerType.Mouse) return;
        var now = _animationClock.GetElapsedTime(_panSampleStart, _animationClock.GetTimestamp());
        _panInertiaSamples.Record(now, ToScreen(current), inputTimestamp);
    }

    private bool TryBeginPanInertia(IPointer pointer, Point point, uint inputTimestamp)
    {
        if (pointer.Type != PointerType.Mouse || !ReferenceEquals(pointer.Captured, this)
            || _presentationMode != MapPresentationMode.AdapterLive || TopLevel.GetTopLevel(this) is null
            || _presentationAdapter is not { IsInputEnabled: true } adapter
            || _adapterFrameOwner is null || _adapterAcceptedSnapshot is not { } accepted
            || _panPreviewMovementDisabled || _panInputCenter is not { } dragEnd
            || _panPreviewImage is not { IsDisplayEligible: true, HasImage: true } preview
            || _panPreviewVisualCenter is not { } visualCenter
            || preview.Viewport.Camera.Zoom != Zoom || preview.Viewport.Metrics.DeviceScale != GetRenderScaling()
            || preview.Viewport.Metrics.LogicalSize.Width < Bounds.Width
            || preview.Viewport.Metrics.LogicalSize.Height < Bounds.Height
            || !PanPreviewIntersects(preview, visualCenter)
            || (_panPreviewCandidateIdentity is { } identity && !CanRenderCandidatePreview(identity, preview.Viewport.Camera))
            || adapter.SnapshotForTesting is not { IsRunning: true } snapshot || !accepted.SameMapPreviewInputs(snapshot)
            || adapter.ReadConditionalCameraStart() is not { } initial || initial.Viewport != snapshot.Viewport)
            return false;

        var now = _animationClock.GetTimestamp();
        var velocity = _panInertiaSamples.AtRelease(_animationClock.GetElapsedTime(_panSampleStart, now),
            ToScreen(point), inputTimestamp);
        if (MapPanDecay.TryCreate(velocity) is not { } motion)
            return false;
        var basis = new ViewportSnapshot(CreateCamera(visualCenter, preview.Viewport.Camera.Zoom), preview.Viewport.Metrics);
        var run = new PanInertiaRun(adapter, _panInteractionEpoch, initial, snapshot, basis, motion, now, visualCenter, dragEnd);
        EndResumedDrag(keepPreview: true);
        CancelInertiaHandoff();
        run.Handoff.Move(WebMercator.Project(visualCenter));
        Volatile.Write(ref _inertiaHandoff, run.Handoff);
        _panInertia = run;
        if (_separatedFrameWork is { IsLateAssembly: true } late) late.Invalid = true;
        RefreshLateSingleTarget();
        // Carry the last pixels across an empty selection until the new run
        // actually draws. The new run owns their motion from this point on.
        _compositionHandler?.PressHold?.BeginInertiaBridge(run.Handoff, basis.Camera.CenterWorld);
        _panInputCenter = visualCenter;
        _panPreviewCenter = visualCenter;
        _panInertiaSamples.Clear();
        _activePointer = null; // intentional release is not loss of an active drag
        _previousPointer = default;
        try
        {
            pointer.Capture(null);
            if (!IsCurrentInertia(run)) return true;
            ResetWheelInput();
            KeepInertiaTileBasis(run);
            ClearPendingPanCenter(); // A drag request must not become an inertia request.
            QueueInertiaPanCenter(run);
            ReserveInertiaFrame(run);
            RequestInvalidate();
        }
        catch
        {
            if (IsCurrentInertia(run)) EndPanInertia(commit: false);
            throw;
        }
        return true;
    }

    private bool IsCurrentInertia(PanInertiaRun run) =>
        ReferenceEquals(_panInertia, run) && ReferenceEquals(_panInteractionEpoch, run.Epoch)
        && ReferenceEquals(_presentationAdapter, run.Adapter);

    private bool CanShowInertiaPreview(PanInertiaRun run) =>
        run.Adapter.SnapshotForTesting is { IsRunning: true } snapshot && run.Snapshot.SameMapPreviewInputs(snapshot)
        && snapshot.Viewport == new MapViewport(Bounds.Width, Bounds.Height, GetRenderScaling());

    private bool CanUseInertiaPanBuffer(PanInertiaRun run) =>
        IsCurrentInertia(run) && !run.Ending && run.Adapter.IsInputEnabled
        && run.Adapter.SnapshotForTesting is { } current && run.Snapshot.SameMapPosition(current)
        && run.Adapter.InputSequenceForTesting == run.Input && CanShowInertiaPreview(run);

    private void ReserveInertiaFrame(PanInertiaRun run)
    {
        if (!IsCurrentInertia(run) || run.Ending || run.Reservation is not null) return;
        var token = new object();
        run.Reservation = token;
        _animationScheduler.RequestFrame(_ => RunInertiaFrame(run, token));
    }

    private bool RenderInertiaBackground(DrawingContext context, PanInertiaRun run)
    {
        if (!IsCurrentInertia(run) || run.Ending || !CanShowInertiaPreview(run)
            || GetInertiaPacketEligibility() is not { } eligibility) return false;
        var center = run.Center;
        var target = GetInputViewport();
        if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
        {
            var size = new SizeD(Bounds.Width, Bounds.Height);
            var snapshot = CurrentPreviewOverlay(run.Snapshot) ?? run.Snapshot;
            return SendCompositionPacket(PresentationImages.CreateBackground(), run.BackgroundIdentity,
                default, default, target, snapshot.Overlays.Count > 0 ? snapshot : null, snapshot.Attribution,
                new(target.Camera.CenterWorld, target.Camera.Zoom, size, target.Metrics.DeviceScale),
                inputSnapshot: snapshot, inputVisualCenter: center,
                drawEligibility: eligibility, recordInertiaDrawn: run.RecordDrawn,
                inertiaBackground: run.Background);
        }
        context.Custom(new InertiaBackgroundDraw(new Rect(Bounds.Size), eligibility,
            () => run.RecordDirect(center, target, PresentationImages.CreateBackground()),
            run.Background));
        return true;
    }

    private sealed class InertiaBackgroundDraw(Rect bounds, PanPreviewDisplayEligibility eligibility, Action drawn,
        Action<SKCanvas, SizeD>? background)
        : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            eligibility.TryDraw(() =>
            {
                using var lease = feature.Lease();
                SkiaBackgroundRenderer.DrawOutside(lease.SkCanvas, new(Bounds.Width, Bounds.Height), null, background);
                drawn();
            });
        }
    }

    private void RunInertiaFrame(PanInertiaRun run, object token)
    {
        EnsureUiThread();
        if (!IsCurrentInertia(run) || run.Ending || !ReferenceEquals(run.Reservation, token)) return;
        run.Reservation = null;
        try
        {
            var elapsed = _animationClock.GetElapsedTime(run.Started, _animationClock.GetTimestamp());
            var (displacement, running) = run.Motion.At(elapsed);
            var center = MapInputInteraction.DragCenter(run.Basis, default, displacement, subtractBeforeAdding: false);
            if (!IsCurrentInertia(run) || run.Ending) return;
            if (center != run.Center)
            {
                run.Center = center;
                var worldCenter = WebMercator.Project(center);
                run.Handoff.Move(worldCenter);
                _compositionHandler?.PressHold?.MoveInertiaBridge(run.Handoff, worldCenter);
                _panInputCenter = center;
                _panPreviewVisualCenter = center;
                _panPreviewCenter = center;
                run.Adapter.ClearPreviewDrawnMapping();
                UpdateTilePreviewPosition();
                if (!IsCurrentInertia(run) || run.Ending) return;
                RequestInvalidate();
            }
            if (!running) EndPanInertia(commit: true, naturalEnd: true);
            else
            {
                QueueInertiaPanCenter(run);
                ReserveInertiaFrame(run);
            }
        }
        catch
        {
            if (IsCurrentInertia(run)) EndPanInertia(commit: false);
            throw;
        }
    }

    internal bool EndPanInertia(bool commit, bool naturalEnd = false, bool handToPress = false, bool handToWheel = false,
        bool allowPanViewportRestore = true)
    {
        EnsureUiThread();
        if (_panInertia is not { } run)
        {
            if (!naturalEnd) CancelInertiaHandoff();
            return false;
        }
        var canCommit = commit && !run.Ending && !_disposed && run.Adapter.IsInputEnabled;
        var canRestoreCanceledPan = allowPanViewportRestore && !canCommit && !run.Ending && !_disposed;
        _compositionHandler?.EndPressInertiaBridge(run.Handoff);
        run.Ending = true;
        run.Reservation = null;
        // Revoking the last draw gate waits for an admitted asynchronous draw.
        // Read only afterward so a frame that actually painted can win, but
        // an animation tick or a packet merely sent cannot win.
        var revokedGate = _inertiaPacketEligibility;
        RevokeInertiaPacketEligibility(canCommit && naturalEnd ? run : null,
            canCommit && handToPress ? () => HoldInertiaForPress(run, run.Drawn)
            : canCommit && handToWheel && revokedGate is not null ? () => ReserveInertiaForWheel(run, run.Drawn, revokedGate)
            : null);
        // Before the first inertia draw, keep the same end point as an ordinary release.
        var target = naturalEnd ? run.Center : run.Drawn?.Center ?? run.DragEnd;
        var camera = new MapCamera(target, run.Basis.Camera.Zoom);
        var drawn = run.TakeDrawn();
        InertiaRelease? release = null;
        var applied = false;
        var noOp = false;
        var canceledAtCommittedCamera = canRestoreCanceledPan && run.Adapter.IsInputEnabled
            && run.Adapter.InputSequenceForTesting == run.Input
            && run.Adapter.SnapshotForTesting is { } current && run.Snapshot.SameMapPosition(current)
            && run.Adapter.HasOutstandingPanBufferSubmission;
        try
        {
            ClearPendingPanCenter();
            if (canceledAtCommittedCamera)
            {
                InvalidatePanBufferGeneration(preserveSingle: true, preserveReleasePresentation: true);
                HoldVisiblePreviewForPanRelease(run.Snapshot.Camera, holdOrdinaryPreview: CanShowInertiaPreview(run));
            }
            if (canCommit)
            {
                _panPreviewVisualCenter = camera.Center;
                InvalidatePanBufferGeneration(preserveSingle: true, preserveReleasePresentation: true);
                HoldVisiblePreviewForPanRelease(camera, holdOrdinaryPreview: CanShowInertiaPreview(run));
                _panReleaseRequestInProgress = true;
                if (IsCurrentInertia(run))
                {
                    if (drawn is not null && CanShowInertiaPreview(run) && run.Adapter.InputSequenceForTesting < ulong.MaxValue
                        && run.Adapter.SnapshotForTesting is { } before)
                    {
                        ClearInertiaRelease();
                        release = new(drawn, before, camera, run.Adapter.InputSequenceForTesting + 1, run.Adapter, naturalEnd);
                        Volatile.Write(ref _inertiaRelease, release);
                        drawn = null;
                    }
                    var result = run.Adapter.RequestConditionalPanRelease(new(run.Initial.Version, camera),
                        () => IsCurrentInertia(run) && run.Ending);
                    applied = result is { Outcome: ConditionalCameraOutcome.Applied };
                    if (release is not null) release.Applied = applied;
                    noOp = result is { Outcome: ConditionalCameraOutcome.NoOp };
                }
            }
        }
        finally
        {
            drawn?.Dispose();
            if (!applied && release is not null) ClearInertiaRelease(release);
            // A synchronous input can end this run before it reaches the model.
            // The outer completion cannot overwrite state owned by that input.
            if (IsCurrentInertia(run))
            {
                _panInertia = null;
                ReleaseInertiaTileBasis(run);
                _panReleaseRequestInProgress = false;
                _inputInteraction.EndPan();
                _panInputCenter = null;
                _panFinalCamera = canceledAtCommittedCamera ? run.Snapshot.Camera : camera;
                _panFinalFramePending = applied && _panPreviewImage is not null;
                _panPreviewMovementDisabled = false;
                var restored = allowPanViewportRestore
                    && (noOp || canceledAtCommittedCamera && run.Adapter.InputSequenceForTesting == run.Input)
                    && RestoreCommittedPanViewport(run.Adapter, run.Adapter.InputSequenceForTesting);
                if (restored)
                    _panFinalFramePending = _panPreviewImage is not null;
                else if (!applied)
                {
                    ClearPanPreview(suppressAcceptedFrame: !noOp, preserveSingle: true);
                    run.Adapter.ClearDrawnMappingForPan();
                    InvalidateCompositionSelection(PresentationInvalidation.Input);
                }
                ResetWheelInput();
                RequestInvalidate();
            }
        }
        return true;
    }

    private PanPreviewDisplayEligibility? GetInertiaPacketEligibility() =>
        _panInertia is { Ending: false } run
            ? _inertiaPacketEligibility ??= new PanPreviewDisplayEligibility(run.Handoff)
            : null;

    private Action<PresentationPacket, PresentationLifetime<PresentationImages>.Lease>? GetInertiaDrawRecorder() =>
        _panInertia is { Ending: false } run ? run.RecordDrawn : null;

    private PanPreviewDisplayEligibility? GetInertiaReleaseEligibility() =>
        _panInertia is { Ending: true }
            ? _inertiaPacketEligibility ??= new PanPreviewDisplayEligibility()
            : null;

    private void CancelInertiaHandoff() => Interlocked.Exchange(ref _inertiaHandoff, null)?.End();

    private void RevokeInertiaPacketEligibility(PanInertiaRun? handoffRun = null, Action? beforePressRevocation = null)
    {
        var revoked = Interlocked.Exchange(ref _inertiaPacketEligibility, null);
        if (handoffRun is null)
        {
            if (beforePressRevocation is null)
            {
                CancelInertiaHandoff();
                revoked?.Invalidate();
            }
            else
            {
                if (revoked is null) beforePressRevocation();
                else revoked.Invalidate(beforePressRevocation);
                CancelInertiaHandoff();
            }
        }
        else
        {
            revoked?.InvalidateForHandoff(() => handoffRun.Drawn?.Packet);
        }
    }
}
