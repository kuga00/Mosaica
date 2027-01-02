using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal sealed record PresentationMessage(PresentationStamp Stamp, PresentationPacket? Packet, bool Ended = false)
{
    // An input invalidation (or the marked inertia-wheel continuation) carries
    // this. Keep the last drawn map until a qualified replacement is drawn.
    internal PresentationHoldTarget? Hold { get; init; }
    // The UI's hold generation when it sent this message; 0 when not holding.
    internal long HoldGeneration { get; init; }
}

// Immutable facts the compositor checks without reading UI state. Center and
// Zoom are the requested camera when the input names one (a drag).
internal sealed record PresentationHoldTarget(long Generation, MapSnapshot Basis, SizeD LogicalSize,
    double DeviceScale, WorldXY? Center = null, double? Zoom = null)
{
    // Nonzero only for the wheel that stopped inertia and reserved a handoff.
    internal long HandoffToken { get; init; }
    // Keep the drag placement until this hold is replaced, including on release.
    internal bool FollowsDrag { get; init; }
}

internal readonly record struct PresentationHoldReplacement(long Generation, WorldXY Center, double Zoom);
internal sealed record PresentationDrawn(PresentationStamp Stamp, PresentationPosition Position, PresentationPacket? Packet = null);
internal sealed record LateSingleFrame(PresentationPacket Packet, (long Submission, long Invalidation) Order,
    bool IsComplete = true);

internal sealed class LateSingleRedraw
{
    internal static LateSingleRedraw Instance { get; } = new();
    private LateSingleRedraw() { }
}

// The compositor may redraw between revocation and the next selection. This
// owns only borrowed pixels, never permission to publish a drawn position.
internal sealed class InertiaPresentationHandoff
{
    private readonly object _gate = new();
    private PanPreviewDisplayEligibility? _revoked;
    private PresentationPacket? _held;
    private WorldXY _center;
    private bool _ended;

    internal void Move(WorldXY center)
    {
        lock (_gate) _center = center;
    }

    internal void Hold(PanPreviewDisplayEligibility revoked, PresentationPacket? lastDrawn)
    {
        lock (_gate)
        {
            if (_ended || lastDrawn?.Images.TryAcquire() is not { } lease) return;
            var previous = _held;
            _held = lastDrawn with { Images = new(PresentationImages.Borrow(lease)),
                DrawEligibility = null, RecordInertiaDrawn = null };
            _revoked = revoked;
            previous?.Images.Close();
        }
    }

    internal double? ViewportCoverage(PanPreviewDisplayEligibility revoked)
    {
        lock (_gate)
        {
            if (GetMovedPicture(revoked) is not { } moved || moved.Images.TryAcquire() is not { } lease) return null;
            using (lease) return PresentationHandler.MapCoverage(moved, lease.Value);
        }
    }

    private PresentationPacket? GetMovedPicture(PanPreviewDisplayEligibility revoked) =>
        ReferenceEquals(revoked.Handoff, this) && revoked.RevokedForHandoff ? _held?.MoveInertiaImage(_center) : null;

    internal bool Draw(PanPreviewDisplayEligibility revoked, SKCanvas canvas)
    {
        lock (_gate)
        {
            if (GetMovedPicture(revoked) is not { } moved || moved.Images.TryAcquire() is not { } lease) return false;
            using (lease) PresentationRenderer.Render(moved, lease, canvas);
            return true;
        }
    }

    internal void Replaced(PanPreviewDisplayEligibility? revoked)
    {
        lock (_gate)
        {
            if (revoked is not null && ReferenceEquals(_revoked, revoked)) Clear();
        }
    }

    internal void End()
    {
        lock (_gate)
        {
            _ended = true;
            Clear();
        }
    }

    private void Clear()
    {
        var held = _held;
        _held = null;
        _revoked = null;
        held?.Images.Close();
    }
}

internal sealed class PressPresentationHold(PresentationPacket packet, PresentationImages images, MapSnapshot basis,
    ulong? naturalReleaseInput = null, PresentationStamp? selectedFinalStamp = null)
{
    private readonly object _gate = new();
    private PresentationImages? _images = images;
    private WorldXY _center = packet.Position.Center;
    private long _boundary = long.MaxValue;
    private MapCamera? _requestedCamera;
    private readonly ulong? _naturalReleaseInput = naturalReleaseInput;
    private ulong? _latestInput = naturalReleaseInput;
    private ulong? _pressStopInput;
    private MapCamera? _pressStopCamera;
    private InertiaPresentationHandoff? _inertiaBridge;
    private WorldXY _inertiaCenter;
    private readonly HashSet<ulong> _ownedInputs = [];
    internal MapSnapshot Basis { get; } = basis;
    internal bool HoldsNaturalRelease => _naturalReleaseInput.HasValue;
    internal bool HoldsVisiblePicture { get; init; }
    internal bool HasMoved { get { lock (_gate) return _requestedCamera is not null; } }
    internal MapCamera? VisiblePictureDragCamera { get { lock (_gate) return HoldsVisiblePicture ? _requestedCamera : null; } }

    internal PresentationPacket? BorrowForTouch(Func<PresentationPacket, PresentationPacket?> borrow)
    {
        lock (_gate)
            return _images is not null && _inertiaBridge is null ? borrow(packet.MoveInertiaImage(_center) ?? packet) : null;
    }

    internal (PanPreviewImage Preview, PresentationPacket Drawn, ulong StopInput, MapCamera StopCamera)? BorrowDragPreview(
        RetainedImageBudget budget, Func<PresentationPacket, PanPreviewImage, bool> compatible)
    {
        lock (_gate)
        {
            if (_requestedCamera is not null || _inertiaBridge is not null || _pressStopInput is not { } stopInput
                || _pressStopCamera is not { } stopCamera
                || _images?.SourcePreview is not { } source || !compatible(packet, source)
                || !source.TryAccountSharedPixels(budget)) return null;
            return (source.RetainPixels(new()), packet, stopInput, stopCamera);
        }
    }

    internal void UpdateOverlay(MapSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_images is not null && Basis.SameMapPreviewInputs(snapshot))
                packet = (packet with { InputSnapshot = snapshot }).WithOverlay(snapshot.Overlays.Count > 0 ? snapshot : null);
        }
    }

    internal void Activate(long revision) { lock (_gate) _boundary = revision; }
    internal void Move(ScreenPoint previous, ScreenPoint current, MapCamera requestedCamera)
    {
        lock (_gate)
        {
            if (_images is null || previous == current) return;
            if (_requestedCamera != requestedCamera)
            {
                _requestedCamera = requestedCamera;
                _latestInput = null;
            }
            // Follow pointer deltas from the pixels that actually drew, not
            // from the asynchronously updated model camera at the new press.
            var projector = new ScreenProjector(packet.Viewport);
            var before = projector.Unproject(previous);
            var after = projector.Unproject(current);
            _center = new(_center.X + (before.X - after.X), _center.Y + (before.Y - after.Y));
        }
    }

    internal void ExpectInput(ulong sequence, MapCamera? camera, bool isRelease)
    {
        lock (_gate)
        {
            if (_boundary == long.MaxValue && isRelease)
            {
                _pressStopInput = sequence;
                _pressStopCamera = camera;
                _ownedInputs.Add(sequence);
            }
            else if (_requestedCamera is { } requested && requested == camera)
            {
                _ownedInputs.Add(sequence);
                // Release at the same center often reports NoOp; keep the
                // first matching drag request, which can actually own a frame.
                _latestInput ??= sequence;
            }
        }
    }

    internal bool OwnsAppliedCamera(ulong? sequence)
    {
        lock (_gate)
        {
            if (sequence is not { } value || value != _naturalReleaseInput && !_ownedInputs.Contains(value)) return false;
            _ownedInputs.RemoveWhere(older => older < value);
            return true;
        }
    }

    internal bool RetireFailedInput(ulong sequence)
    {
        lock (_gate)
        {
            if (_inertiaBridge is not null
                || (sequence != _latestInput && (sequence != _pressStopInput || _requestedCamera is not null))) return false;
            End();
            return true;
        }
    }

    internal void BeginInertiaBridge(InertiaPresentationHandoff inertia, WorldXY center)
    {
        lock (_gate)
        {
            if (_images is null) return;
            _inertiaBridge = inertia;
            _inertiaCenter = center;
        }
    }

    internal void MoveInertiaBridge(InertiaPresentationHandoff inertia, WorldXY center)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_inertiaBridge, inertia)) return;
            _center = new(_center.X + (center.X - _inertiaCenter.X), _center.Y + (center.Y - _inertiaCenter.Y));
            _inertiaCenter = center;
        }
    }

    internal bool EndInertiaBridge(InertiaPresentationHandoff inertia)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_inertiaBridge, inertia)) return false;
            End();
            return true;
        }
    }

    private bool ShouldYieldTo(PresentationPacket selected, PresentationPacket moved) =>
        _inertiaBridge is { } inertia
            ? ReferenceEquals(selected.DrawEligibility?.Handoff, inertia)
            : IsCompletion(selected) || !HoldsVisiblePicture && CanReplace(selected) && IsAligned(selected, moved);

    // The exact final frame may already have been selected before the press.
    private bool CanReplace(PresentationPacket selected) =>
        selected.Stamp.Revision > _boundary || selected.Stamp == selectedFinalStamp;

    private bool IsCompletion(PresentationPacket selected) =>
        CanReplace(selected) && _latestInput is { } sequence && selected.CompleteFrameInput == sequence;

    private static bool IsAligned(PresentationPacket selected, PresentationPacket moved)
    {
        var actual = selected.Position;
        var expected = moved.Position;
        if (actual.Zoom != expected.Zoom || actual.LogicalSize != expected.LogicalSize
            || actual.DeviceScale != expected.DeviceScale) return false;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var dx = actual.Center.X - expected.Center.X;
        dx -= Math.Round(dx / worldWidth) * worldWidth;
        var halfPixel = worldWidth / (1024 * Math.Pow(2, expected.Zoom));
        return Math.Abs(dx) <= halfPixel && Math.Abs(actual.Center.Y - expected.Center.Y) <= halfPixel;
    }

    private PresentationPacket? MovedPicture(PresentationPacket? selected)
    {
        if (_images is null || packet.MoveInertiaImage(_center) is not { } moved
            || (selected is not null && ShouldYieldTo(selected, moved))
            || !moved.CoversMap(_images)) return null;
        return moved;
    }

    internal double? ViewportCoverage(PresentationPacket? selected)
    {
        lock (_gate)
        {
            return MovedPicture(selected) is { } moved
                ? PresentationHandler.MapCoverage(moved, _images!) : null;
        }
    }

    internal bool Draw(SKCanvas canvas, PresentationPacket? selected = null)
    {
        lock (_gate)
        {
            if (MovedPicture(selected) is not { } moved || moved.Images.TryAcquire() is not { } lease) return false;
            using (lease)
            {
                PresentationRenderer.Render(moved, lease, canvas);
            }
            return true;
        }
    }

    internal bool ReplacedAfterDraw(PresentationPacket replacement, bool wholeViewport)
    {
        lock (_gate)
        {
            if ((HoldsNaturalRelease || HoldsVisiblePicture) && !wholeViewport) return false;
            var replaced = _inertiaBridge is { } inertia
                ? ReferenceEquals(replacement.DrawEligibility?.Handoff, inertia)
                : IsCompletion(replacement)
                    || HoldsNaturalRelease && CanReplace(replacement) && !replacement.VisualOnly
                        && packet.MoveInertiaImage(_center) is { } moved && IsAligned(replacement, moved);
            if (!replaced) return false;
            End();
            return true;
        }
    }

    internal void End()
    {
        lock (_gate)
        {
            _images = null;
            packet.Images.Close();
        }
    }
}

internal sealed class PresentationHandler(Action<PresentationDrawn> onDrawn, bool keepLastDrawForTouch,
    Action<Exception>? onTouchDrawCleanupFault) : CompositionCustomVisualHandler
{
    public PresentationHandler(Action<PresentationDrawn> onDrawn) : this(onDrawn, false, null) { }

    private volatile PresentationPacket? _selected;
    private PresentationStamp _stamp;
    private volatile bool _ended;
    private long _postedRevision;
    private PressPresentationHold? _pressHold;
    private readonly object _touchDrawGate = new();
    private PresentationPacket? _lastTouchDraw;
    private bool _touchDrawEnded;
    private readonly object _hitGate = new();
    private long _hitEpoch;
    private volatile PresentationPacket? _wheelOverlayBasis;
    private PresentationStamp? _lastHitDraw;
    private DisplayedMapHitEvidence? _hitEvidence;
    // The last map actually drawn, borrowed from its existing image box. It is
    // drawn only as pixels: never hit, load or formal drawn evidence.
    private readonly object _standInGate = new();
    private PresentationPacket? _standIn;
    // Serializes late draws with replacement and invalidation. Coverage and
    // image disposal run outside this gate.
    private readonly object _lateSingleGate = new();
    private LateSingleFrame? _lateSingle;
    private ViewportSnapshot? _lateSingleTarget;
    private PresentationPacket? _lateSingleOverlay;
    private (PresentationStamp Stamp, bool StandIn)? _lastPictureDraw;
    private PresentationPacket? _reserved;
    private PanPreviewDisplayEligibility? _reservedGate;
    private long _reservedToken;
    private volatile bool _terminated;
    private long _appliedHoldGeneration;
    // The last hold generation whose empty selection was applied here, and
    // whether a map is actually held, published together under one lock. The UI
    // treats a newer generation as pending, never as "nothing is held".
    internal (long Generation, bool Held) HoldState
    {
        get { lock (_standInGate) return (_appliedHoldGeneration, _holdTarget is not null && _standIn is not null); }
    }
    internal long AppliedHoldGeneration => HoldState.Generation;
    // For the UI's pending-hold decision only: the stamp last drawn whole.
    internal PresentationStamp? LastWholeDrawStamp { get { lock (_standInGate) return _lastWholeDraw; } }
    private PresentationStamp? _lastWholeDraw;
    private PresentationHoldTarget? _holdTarget;
    private long _standInFloor;
    private volatile bool _hasStandIn;
    private long _appliedRevision;

    internal bool HasStandIn => _hasStandIn;
    internal PresentationHoldTarget? HoldTarget { get { lock (_standInGate) return _holdTarget; } }
    internal PresentationPacket? StandInForTesting { get { lock (_standInGate) return _standIn; } }

    internal (PresentationPacket? Packet, PresentationLifetime<PresentationImages>.Lease? Lease)
        BorrowVisiblePicture(PresentationPacket? pending)
    {
        lock (_standInGate)
        {
            if (_holdTarget is not null && _standIn is { } held && _lastPictureDraw == (held.Stamp, true)
                && held.Images.TryAcquire() is { } heldLease)
                return (held, heldLease);
            if (_selected is { } selected && _lastPictureDraw == (selected.Stamp, false)
                && selected.Images.TryAcquire() is { } selectedLease)
                return (selected, selectedLease);
        }
        return (pending, pending?.Images.TryAcquire());
    }
    // Posted on the UI thread when a hold generation ends in the compositor.
    internal Action<long>? OnHoldReleased { get; set; }

    internal long HitEpoch { get { lock (_hitGate) return _hitEpoch; } }
    internal PresentationPacket? WheelOverlayBasis
    {
        get
        {
            var basis = _wheelOverlayBasis;
            return basis is not null && CanKeepWheelBasis(basis, _selected) ? basis : null;
        }
    }
    internal PresentationPacket? RawWheelOverlayBasisForTesting => _wheelOverlayBasis;
    internal DisplayedMapHitEvidence? HitEvidence { get { lock (_hitGate) return _hitEvidence; } }
    internal void InvalidateHitEvidence(bool keepDisplayed = false)
    {
        lock (_hitGate)
        {
            _hitEpoch = checked(_hitEpoch + 1);
            _hitEvidence = keepDisplayed && _hitEvidence is { } previous ? previous with { Epoch = _hitEpoch } : null;
            _lastHitDraw = null;
            if (!keepDisplayed) _wheelOverlayBasis = null;
        }
    }

    private void RecordHitDraw(long epoch, PresentationStamp? stamp, DisplayedMapHitEvidence? evidence,
        bool retainSamePacket = false, PresentationPacket? drawnPacket = null)
    {
        lock (_hitGate)
        {
            if (epoch != _hitEpoch || (stamp is { } value && _lastHitDraw is { } latest && value.Revision < latest.Revision))
                return;
            if (stamp is not null) _lastHitDraw = stamp;
            if (evidence is not null && drawnPacket is { IsWheelPreview: false, WheelOverlay: null, VisualOnly: false }
                && ReferenceEquals(drawnPacket, _selected)
                && drawnPacket.Overlay is { Overlays.Count: > 0 } && drawnPacket.OverlayPlan is not null)
            {
                Interlocked.Exchange(ref _wheelOverlayBasis, drawnPacket);
                // Selection may have advanced between the check and store.
                DropIncompatibleWheelBasis(_selected);
            }
            // A dirty redraw of the same immutable packet does not erase
            // already drawn pixels outside the new clip.
            if (_hitEvidence is { } previous && previous.Epoch == epoch && previous.Stamp == stamp
                && (retainSamePacket || (evidence is not null && previous.Clip.Contains(evidence.Clip))))
                return;
            _hitEvidence = evidence;
        }
    }

    internal PresentationPacket? BorrowLastTouchDraw(Func<PresentationPacket, PresentationPacket?> borrow)
    {
        lock (_touchDrawGate)
            return _lastTouchDraw is { } last ? borrow(last) : null;
    }

    internal void ClearLastTouchDraw(bool end = false)
    {
        PresentationPacket? old;
        lock (_touchDrawGate)
        {
            _touchDrawEnded |= end;
            old = _lastTouchDraw;
            _lastTouchDraw = null;
        }
        RetireOptionalTouchDraw(old);
    }

    private void RetireOptionalTouchDraw(PresentationPacket? packet)
    {
        // This lease is only a fallback. Its last reference can run frame
        // cleanup; a fault there must not interrupt selection or budget retry.
        try { packet?.Images.Close(); }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        { onTouchDrawCleanupFault?.Invoke(exception); }
    }

    internal void UpdateRetainedOverlays(MapSnapshot snapshot)
    {
        PressHold?.UpdateOverlay(snapshot);
        lock (_standInGate)
        {
            _standIn = Refresh(_standIn);
            _reserved = Refresh(_reserved);
        }

        PresentationPacket? Refresh(PresentationPacket? packet) =>
            packet is not null && SourceOf(packet) is { } basis && basis.SameMapPreviewInputs(snapshot)
                && !ReferenceEquals(basis.Overlays, snapshot.Overlays)
                ? (packet with { InputSnapshot = snapshot }).WithOverlay(snapshot.Overlays.Count > 0 ? snapshot : null)
                : packet;
    }

    private static MapSnapshot? SourceOf(PresentationPacket packet) => packet.InputSnapshot ?? packet.Overlay;

    private static bool SameMapInputs(MapSnapshot? left, MapSnapshot? right) =>
        left is not null && right is not null && ReferenceEquals(left.Content, right.Content)
        && left.VisibleSourceIds.SequenceEqual(right.VisibleSourceIds);

    private static bool SameSurface(PresentationPacket packet, SizeD size, double scale) =>
        packet.Position.LogicalSize == size && packet.Position.DeviceScale == scale;

    // Runs inside Apply, before the replaced selection's box is closed. A hold
    // borrows the old selection only if it was actually drawn over the whole
    // viewport; otherwise it may adopt a wheel handoff reserved under the
    // inertia draw gate. Nothing is pinned outside a hold or a reservation.
    private void UpdateHold(PresentationMessage update, PresentationPacket? old)
    {
        var retire = new List<PresentationPacket>(2);
        long? released = null;
        lock (_standInGate)
        {
            if (_terminated)
            {
                // After a terminal close no late hold or borrow may restart it.
            }
            else if (update.Ended || update.Packet is null && update.Hold is null)
            {
                // A non-input invalidation, End or Stop: the old pixels must go.
                released = _holdTarget?.Generation;
                CloseStandInLocked(retire, update.Stamp.Revision);
            }
            else if (update.Packet is null
                || update is { Hold: { } continuation, Packet.HoldProvisionalStaysInGeneration: true }
                    && update.Packet.HoldProvisional == continuation.Generation
                    && update.HoldGeneration == continuation.Generation)
            {
                var hold = update.Hold!;
                if (_holdTarget is { } previous && previous.Generation != hold.Generation)
                    released = previous.Generation;
                _holdTarget = hold;
                if (old is not null && old.Stamp == _lastWholeDraw && old.Stamp.Revision > _standInFloor
                    && !old.HoldProvisionalStaysInGeneration
                    && (old.HoldProvisional != hold.Generation || old.HoldProvisionalEligibility is { IsEligible: true })
                    && TryBorrow(old) is { } drawn)
                    Replace(drawn);
                else if (_reserved is { } reserved && hold.HandoffToken != 0 && hold.HandoffToken == _reservedToken)
                {
                    // Only the wheel that stopped the inertia consumes its handoff.
                    Replace(reserved);
                    _reserved = null;
                }
                if (_standIn is { } held && !SuitsHold(held, hold)) Replace(null);
                if (_reserved is { } stale) retire.Add(stale);
                _reserved = null;
                _reservedGate = null;
                if (_standIn is null)
                {
                    // Nothing can be held for this generation: no hold at all,
                    // and tell the UI once so it resumes its ordinary path.
                    _holdTarget = null;
                    released = hold.Generation;
                }
                _appliedHoldGeneration = Math.Max(_appliedHoldGeneration, hold.Generation);
            }
            else if (_holdTarget is { } current && update.HoldGeneration != current.Generation)
            {
                // The UI no longer holds for this generation (another kind of
                // input took over): the held pixels go with the hold.
                released = current.Generation;
                _holdTarget = null;
                Replace(null);
            }
            else if (_holdTarget is { } holding && SourceOf(update.Packet) is { } next
                && (!SameMapInputs(holding.Basis, next)
                    || !SameSurface(update.Packet, holding.LogicalSize, holding.DeviceScale)))
            {
                released = holding.Generation;
                _holdTarget = null;
                Replace(null);
            }
            _hasStandIn = _standIn is not null;

            void Replace(PresentationPacket? next)
            {
                if (_standIn is { } previous) retire.Add(previous);
                _standIn = next;
            }
        }
        foreach (var packet in retire) RetireOptionalTouchDraw(packet);
        if (released is { } generation) PostHoldReleased(generation);
    }

    private void CloseStandInLocked(List<PresentationPacket> retire, long floor)
    {
        if (_standIn is { } held) retire.Add(held);
        if (_reserved is { } reserved) retire.Add(reserved);
        _standIn = null;
        _reserved = null;
        _reservedGate = null;
        _holdTarget = null;
        _standInFloor = Math.Max(_standInFloor, floor);
        _hasStandIn = false;
    }

    // The box is still open here (Apply closes the old selection afterwards).
    // Only a drawable map with checkable inputs is borrowed; never its rights.
    private static PresentationPacket? TryBorrow(PresentationPacket packet)
    {
        if (SourceOf(packet) is null || packet.Images.TryAcquire() is not { } lease) return null;
        if (lease.Value.IsBackgroundOnly || !packet.CoversMap(lease.Value)) { lease.Dispose(); return null; }
        return packet with
        {
            Images = new(PresentationImages.Borrow(lease)), DrawEligibility = null,
            RecordInertiaDrawn = null, LoadTicket = null, HitTicket = null,
            HoldReplacement = null, HoldProvisional = null,
        };
    }

    // Called on the UI thread from inside the inertia eligibility gate, so an
    // admitted inertia draw has finished and `drawn` is what actually painted.
    // A wheel that stops inertia hands exactly that frame to its coming hold.
    // `gate` is the inertia packet eligibility being revoked; `token` names the
    // wheel input chain that will consume this handoff in its hold.
    internal void ReserveWheelHandoff(PresentationPacket drawn, PanPreviewDisplayEligibility gate, long token)
    {
        if (TryBorrow(drawn) is not { } borrowed) return;
        PresentationPacket? retire;
        lock (_standInGate)
        {
            if (_ended || _terminated) retire = borrowed;
            else
            {
                retire = _reserved;
                _reserved = borrowed;
                _reservedGate = gate;
                _reservedToken = token;
            }
        }
        RetireOptionalTouchDraw(retire);
    }

    // End, Detach and Dispose: a latch, unlike budget reclaim. No later hold,
    // borrow or reservation is admitted on this handler.
    internal void CloseForTerminal()
    {
        SetLateSingle(null, terminal: true);
        ReleaseStandIn();
    }

    internal bool HasWheelHandoffForTesting { get { lock (_standInGate) return _reserved is not null; } }

    // Terminal, Detach, Dispose and budget reclaim: close admission now, not
    // when a later End message arrives. An already admitted draw keeps its own
    // temporary lease until its finally.
    internal void ReleaseStandIn()
    {
        var retire = new List<PresentationPacket>(2);
        long? released;
        lock (_standInGate)
        {
            released = _holdTarget?.Generation;
            CloseStandInLocked(retire, Volatile.Read(ref _appliedRevision) + 1);
        }
        foreach (var packet in retire) RetireOptionalTouchDraw(packet);
        if (released is { } generation) PostHoldReleased(generation);
    }

    private static bool SuitsHold(PresentationPacket standIn, PresentationHoldTarget hold) =>
        SameMapInputs(SourceOf(standIn), hold.Basis) && SameSurface(standIn, hold.LogicalSize, hold.DeviceScale);

    // A replacement must carry this hold generation's mark, be placed at the
    // confirmed camera and be for the same map inputs and surface.
    private static bool QualifiesForHold(PresentationPacket packet, PresentationHoldTarget hold) =>
        packet.HoldReplacement is { } mark && mark.Generation == hold.Generation
        && SameSurface(packet, hold.LogicalSize, hold.DeviceScale)
        && SameMapInputs(SourceOf(packet), hold.Basis)
        && IsAt(packet.Position, mark.Center, mark.Zoom);

    // A provisional image an existing wheel/pan/inertia path made for this
    // hold generation. It may show while its own draw rights hold; it never
    // releases the hold and never becomes hit evidence.
    private static bool IsProvisionalForHold(PresentationPacket packet, PresentationHoldTarget hold) =>
        packet.HoldProvisional == hold.Generation && packet.HoldProvisionalEligibility is { IsEligible: true }
        && SameSurface(packet, hold.LogicalSize, hold.DeviceScale)
        // A preview made before any accepted snapshot names no inputs; the UI
        // marked it for this generation after its own path's checks.
        && (SourceOf(packet) is not { } source || SameMapInputs(source, hold.Basis));

    private static bool IsAt(PresentationPosition actual, WorldXY center, double zoom)
    {
        if (actual.Zoom != zoom) return false;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var dx = actual.Center.X - center.X;
        dx -= Math.Round(dx / worldWidth) * worldWidth;
        var halfPixel = worldWidth / (1024 * Math.Pow(2, zoom));
        return Math.Abs(dx) <= halfPixel && Math.Abs(actual.Center.Y - center.Y) <= halfPixel;
    }

    private void ReleaseHold(PresentationHoldTarget hold)
    {
        PresentationPacket? retire;
        lock (_standInGate)
        {
            if (!ReferenceEquals(_holdTarget, hold)) return;
            _holdTarget = null;
            retire = _standIn;
            _standIn = null;
            _hasStandIn = false;
        }
        RetireOptionalTouchDraw(retire);
        PostHoldReleased(hold.Generation);
    }

    private void PostHoldReleased(long generation)
    {
        if (OnHoldReleased is not { } released) return;
        if (PostForTesting is { } post) post(() => released(generation));
        else Dispatcher.UIThread.Post(() => released(generation));
    }

    // Draws the held map (hold) or the wheel handoff reserved under the inertia
    // gate (no hold yet, selected inertia packet revoked).
    private bool DrawStandIn(SKCanvas canvas, PresentationHoldTarget? hold, PresentationPacket? revoked)
    {
        PresentationPacket? standIn;
        lock (_standInGate)
        {
            standIn = hold is not null ? _standIn
                : revoked is not null && _reservedGate is { } gate && ReferenceEquals(revoked.DrawEligibility, gate)
                    ? _reserved : null;
            if (standIn is null) return false;
        }
        if (hold is not null ? !SuitsHold(standIn, hold)
            : revoked is null || !SameMapInputs(SourceOf(standIn), SourceOf(revoked))
                || !SameSurface(standIn, revoked.Position.LogicalSize, revoked.Position.DeviceScale)) return false;
        using var lease = standIn.Images.TryAcquire();
        if (lease is null || lease.Value.IsBackgroundOnly || IsReleased(lease.Value)) return false;
        if (hold is { FollowsDrag: true, Center: { } dragCenter, Zoom: { } dragZoom })
        {
            if (!DrawDragStandIn(canvas, standIn, lease, dragCenter, dragZoom))
            {
                lock (_standInGate)
                {
                    if (ReferenceEquals(_holdTarget, hold) && _lastPictureDraw == (standIn.Stamp, true))
                        _lastPictureDraw = null;
                }
                return false;
            }
        }
        else
        {
            var moved = hold is { Center: { } center, Zoom: { } zoom }
                ? MoveMapOnlyCovering(standIn, lease.Value, center, zoom) : null;
            if (moved is not null && standIn.OverlayPlan is not null)
                moved = standIn.MoveInertiaImage(moved.Viewport.Camera.CenterWorld) is { } translated
                    ? moved with { Overlay = translated.Overlay, OverlayPlan = translated.OverlayPlan,
                        OverlayOffset = translated.OverlayOffset } : moved;
            PresentationRenderer.Render(moved ?? standIn, lease, canvas);
        }
        // Keep the source packet: the press places it at the current camera
        // and projects its separate overlays from there.
        lock (_standInGate) _lastPictureDraw = hold is not null ? (standIn.Stamp, true) : null;
        ClearHitForHeldDraw();
        return true;
    }

    private static (PresentationRect Source, PresentationRect Destination,
        (double Scale, double X, double Y) Transform, double Coverage)? PlaceDragStandIn(
        PresentationPacket packet, PresentationImages images, WorldXY center, double zoom)
    {
        var metrics = packet.Viewport.Metrics;
        var target = new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero), metrics);
        var (scale, x, y) = PanImagePlacement.Scaled(packet.Viewport, target);
        var size = packet.Position.LogicalSize;
        PresentationRect source = default;
        PresentationRect bounds;
        if (images.Scene is null)
        {
            if (WholeRaster(packet, images.Geometry) is not { } whole) return null;
            (source, bounds) = whole;
        }
        else
        {
            var viewport = SKRect.Create((float)size.Width, (float)size.Height);
            var visible = packet.InertiaSceneCoverage is { } coverage
                ? SKRect.Intersect(viewport, coverage.ToSkia()) : viewport;
            bounds = new(visible.Left, visible.Top, visible.Width, visible.Height);
        }
        var placed = new PresentationRect(x + bounds.X * scale, y + bounds.Y * scale,
            bounds.Width * scale, bounds.Height * scale);
        var overlap = PanImagePlacement.ViewportCoverage(placed.X, placed.Y, placed.Width, placed.Height, size);
        return overlap > 0 ? (source, placed, (scale, x, y), overlap) : null;
    }

    private static bool DrawDragStandIn(SKCanvas canvas, PresentationPacket packet,
        PresentationLifetime<PresentationImages>.Lease lease, WorldXY center, double zoom)
    {
        if (PlaceDragStandIn(packet, lease.Value, center, zoom) is not { } placement) return false;
        var (source, placed, (scale, x, y), _) = placement;
        if (lease.Value.Scene is not { } scene)
        {
            PresentationRenderer.Render(packet with
            {
                Source = source, Destination = placed, Overlay = null, OverlayPlan = null, WheelOverlay = null,
            }, lease, canvas);
        }
        else
        {
            // Subregions require an identity canvas at their raster zoom and DPI.
            // Record their draw commands in physical pixels, then place them as a unit.
            using var recorder = new SKPictureRecorder();
            var metrics = packet.Viewport.Metrics;
            var physical = metrics.PhysicalSize;
            scene.Draw(recorder.BeginRecording(SKRect.Create((float)physical.Width, (float)physical.Height)),
                packet.Viewport);
            using var picture = recorder.EndRecording();
            var save = canvas.Save();
            try
            {
                var size = packet.Position.LogicalSize;
                canvas.ClipRect(SKRect.Create((float)size.Width, (float)size.Height));
                canvas.ClipRect(placed.ToSkia());
                canvas.Translate((float)x, (float)y);
                canvas.Scale((float)(scale / metrics.DeviceScale));
                canvas.DrawPicture(picture);
            }
            finally { canvas.RestoreToCount(save); }
        }
        if (packet.OverlayPlan is { } plan && packet.Overlay is { } overlay)
        {
            var save = canvas.Save();
            try
            {
                var size = packet.Position.LogicalSize;
                canvas.ClipRect(SKRect.Create((float)size.Width, (float)size.Height));
                var offset = packet.OverlayOffset;
                var transform = new WheelOverlayTransform(0, (float)scale, (float)scale,
                    (float)(x + scale * offset.X), (float)(y + scale * offset.Y));
                PresentationRenderer.RenderOverlay(overlay, plan, packet.MarkerImages, canvas, transform);
            }
            finally { canvas.RestoreToCount(save); }
        }
        return true;
    }

    // A selected map drawn over the whole viewport supersedes a wheel handoff reservation.
    private void MarkSelectedDraw(PresentationPacket packet, bool wholeMap)
    {
        PresentationPacket? retire;
        lock (_standInGate)
        {
            _lastPictureDraw = (packet.Stamp, false);
            if (!wholeMap) return;
            _lastWholeDraw = packet.Stamp;
            retire = _reserved;
            _reserved = null;
        }
        RetireOptionalTouchDraw(retire);
    }

    // A held map is only ever optional: never touch pixels whose native image
    // was already released by their owner.
    private static bool IsReleased(PresentationImages images) =>
        images.Scene is null && (images.Geometry.Handle == IntPtr.Zero || images.Labels is { Handle: 0 });

    private void ClearHitForHeldDraw()
    {
        lock (_hitGate)
        {
            _hitEvidence = null;
            _wheelOverlayBasis = null;
        }
    }

    internal static PresentationPacket? MoveMapOnlyCovering(PresentationPacket packet, PresentationImages images,
        WorldXY center, double zoom)
    {
        if (images.Scene is not null || images.IsBackgroundOnly || packet.Position.Zoom != zoom
            || images.SourcePreview is not null && packet.OverlayPlan is null && SourceOf(packet)?.Overlays.Count != 0) return null;
        if (WholeRaster(packet, images.Geometry) is not { } raster) return null;
        var whole = packet with
        {
            Source = raster.Source,
            Destination = raster.Destination,
            InertiaSceneCoverage = null,
        };
        if (whole.MoveMapOnly(center) is not { } moved) return null;
        var rect = moved.Destination;
        var size = packet.Position.LogicalSize;
        return double.IsFinite(rect.X) && double.IsFinite(rect.Y) && rect.X <= 0 && rect.Y <= 0
            && rect.X + rect.Width >= size.Width && rect.Y + rect.Height >= size.Height ? moved : null;
    }

    private static (PresentationRect Source, PresentationRect Destination)? WholeRaster(
        PresentationPacket packet, SKImage geometry)
    {
        var source = packet.Source;
        if (source.Width <= 0 || source.Height <= 0) return null;
        var destination = packet.Destination;
        var sx = destination.Width / source.Width;
        var sy = destination.Height / source.Height;
        return (new(0, 0, geometry.Width, geometry.Height),
            new(destination.X - source.X * sx, destination.Y - source.Y * sy,
                geometry.Width * sx, geometry.Height * sy));
    }

    private void DropIncompatibleTouchDraw(PresentationPacket? replacement)
    {
        if (!keepLastDrawForTouch) return;
        PresentationPacket? old = null;
        lock (_touchDrawGate)
        {
            if (_lastTouchDraw is { } held && ((held.InputSnapshot ?? held.Overlay) is not { } before
                || (replacement?.InputSnapshot ?? replacement?.Overlay) is not { } after
                || !ReferenceEquals(before.Content, after.Content)
                || !before.VisibleSourceIds.SequenceEqual(after.VisibleSourceIds)))
            {
                old = held;
                _lastTouchDraw = null;
            }
        }
        RetireOptionalTouchDraw(old);
    }

    private void KeepTouchDraw(PresentationPacket packet, PresentationLifetime<PresentationImages>.Lease lease)
    {
        if (!keepLastDrawForTouch || packet.VisualOnly || packet.WheelOverlay is not null
            || packet.HoldProvisionalStaysInGeneration || !packet.CoversMap(lease.Value)) return;
        PresentationPacket? old;
        lock (_touchDrawGate)
        {
            if (_touchDrawEnded || _lastTouchDraw?.Stamp == packet.Stamp) return;
            old = _lastTouchDraw;
            // Pin only already budgeted frame images. A preview has its own
            // ownership policy and may still be borrowed from the live packet.
            _lastTouchDraw = lease.Value.ImageReservation is not null
                ? packet with { Images = new(PresentationImages.Borrow(lease.Duplicate())) }
                : null;
        }
        RetireOptionalTouchDraw(old);
    }
    internal PressPresentationHold? PressHold => Volatile.Read(ref _pressHold);
    internal void SetPressHold(PressPresentationHold? hold) => Interlocked.Exchange(ref _pressHold, hold)?.End();
    internal void RetireFailedPressInput(ulong sequence)
    {
        if (PressHold is { } hold && hold.RetireFailedInput(sequence))
            Interlocked.CompareExchange(ref _pressHold, null, hold);
    }

    internal void EndPressInertiaBridge(InertiaPresentationHandoff inertia)
    {
        if (PressHold is { } hold && hold.EndInertiaBridge(inertia))
            Interlocked.CompareExchange(ref _pressHold, null, hold);
    }
    internal Action? InvalidateForTesting { get; set; }
    internal Action<Action>? PostForTesting { get; set; }

    // Post only. No adapter code or UI gate is invoked on the composition thread.
    private readonly Action<PresentationDrawn> _onDrawn = onDrawn;

    public override void OnMessage(object message)
    {
        if (message is LateSingleRedraw)
        {
            RequestInvalidation();
            return;
        }
        var previous = _stamp;
        try { Apply(message); }
        finally
        {
            // Selection commits before retiring the old resources. Cleanup can
            // throw, but must not cancel the committed selection's draw request.
            if (_stamp != previous) RequestInvalidation();
        }
    }

    private void RequestInvalidation()
    {
        if (InvalidateForTesting is { } invalidate) invalidate();
        else Invalidate();
    }

    internal bool Apply(object message)
    {
        if (message is not PresentationMessage update) return false;
        var candidate = update.Packet;
        if (_ended || update.Stamp.Epoch < _stamp.Epoch || update.Stamp.Revision <= _stamp.Revision
            || candidate is not null && candidate.Stamp != update.Stamp)
        {
            if (!ReferenceEquals(candidate?.Images, _selected?.Images)) candidate?.Images.Close();
            return false;
        }
        var old = _selected;
        _stamp = update.Stamp;
        Volatile.Write(ref _appliedRevision, update.Stamp.Revision);
        _ended = update.Ended;
        if (_ended)
        {
            SetLateSingle(null);
            SetPressHold(null);
        }
        var next = update.Ended ? null : candidate;
        // Pair atomic publication with the draw's publish/recheck only when
        // the old packet could publish a basis. Ordinary packets take no lock.
        if (old?.Overlay is { Overlays.Count: > 0 } && old.OverlayPlan is not null)
            Interlocked.Exchange(ref _selected, next);
        else _selected = next;
        if (_wheelOverlayBasis is not null) DropIncompatibleWheelBasis(next);
        if (_selected is null) ClearLastTouchDraw(end: update.Ended);
        else DropIncompatibleTouchDraw(_selected);
        UpdateHold(update, old);
        if (!ReferenceEquals(old?.DrawEligibility, _selected?.DrawEligibility))
            old?.DrawEligibility?.Handoff?.Replaced(old.DrawEligibility);
        try
        {
            if (!ReferenceEquals(old?.Images, _selected?.Images)) old?.Images.Close();
        }
        finally
        {
            if (update.Ended && !ReferenceEquals(candidate?.Images, old?.Images)) candidate?.Images.Close();
        }
        return true;
    }

    private void DropIncompatibleWheelBasis(PresentationPacket? selected)
    {
        // Never clear a basis published by a newer draw while checking the old one.
        if (_wheelOverlayBasis is { } basis && !CanKeepWheelBasis(basis, selected))
            Interlocked.CompareExchange(ref _wheelOverlayBasis, null, basis);
    }

    private static bool CanKeepWheelBasis(PresentationPacket basis, PresentationPacket? selected) =>
        selected is { } next && ReferenceEquals(basis.Images, next.Images)
        && basis.Position.LogicalSize == next.Position.LogicalSize
        && basis.Position.DeviceScale == next.Position.DeviceScale
        && (next.WheelOverlay is not null || (ReferenceEquals(basis.Overlay?.Overlays, next.Overlay?.Overlays)
            && ReferenceEquals(basis.OverlayPlan, next.OverlayPlan) && basis.Position == next.Position
            && basis.Source == next.Source && basis.Destination == next.Destination));

    public override void OnRender(ImmediateDrawingContext context)
        => RenderWithFeature(context.TryGetFeature<ISkiaSharpApiLeaseFeature>());

    internal bool RenderWithFeature(ISkiaSharpApiLeaseFeature? feature)
    {
        if (feature is null) { MissingSkiaCount++; return false; }
        using var skia = feature.Lease();
        return Render(skia.SkCanvas);
    }

    internal int MissingSkiaCount { get; private set; }

    internal bool HasLateSingle { get { lock (_lateSingleGate) return _lateSingle is not null; } }

    internal bool SetLateSingle(LateSingleFrame? frame, ViewportSnapshot? target = null, bool terminal = false)
    {
        LateSingleFrame? retired;
        lock (_lateSingleGate)
        {
            if (terminal) _terminated = true;
            if (frame is not null && (_terminated || _ended
                || _lateSingle is { } current && (frame.Order.CompareTo(current.Order) < 0
                    || !frame.IsComplete && current.IsComplete && SameLateSingleInputs(frame.Packet, current.Packet))))
                retired = frame;
            else
            {
                retired = _lateSingle;
                _lateSingle = frame;
                _lateSingleTarget = target;
                PrepareLateSingleOverlay();
            }
        }
        RetireOptionalTouchDraw(retired?.Packet);
        return retired is not null;
    }

    private static bool SameLateSingleInputs(PresentationPacket left, PresentationPacket right) =>
        left.Viewport.Camera == right.Viewport.Camera && left.Overlay is { } basis && right.Overlay is { } current
        && basis.SameMapPreviewInputs(current);

    internal bool RetireIncompatibleLateSingle(MapSnapshot? snapshot, ViewportMetrics surface)
    {
        PresentationPacket retired;
        lock (_lateSingleGate)
        {
            if (_lateSingle?.Packet is not { } packet) return false;
            if (snapshot is { IsRunning: true } && SourceOf(packet) is { } basis && basis.SameMapPreviewInputs(snapshot)
                && packet.Position.LogicalSize == surface.LogicalSize && packet.Position.DeviceScale == surface.DeviceScale)
            {
                if (ReferenceEquals(basis.Overlays, snapshot.Overlays)) return false;
                _lateSingle = _lateSingle with { Packet = packet with { InputSnapshot = snapshot } };
                PrepareLateSingleOverlay();
                return true;
            }
            retired = packet;
            _lateSingle = null;
            _lateSingleTarget = null;
            _lateSingleOverlay = null;
        }
        RetireOptionalTouchDraw(retired);
        return true;
    }

    internal bool UpdateLateSingleTarget(ViewportSnapshot? target)
    {
        lock (_lateSingleGate)
        {
            if (_terminated || _lateSingle is null || _lateSingleTarget == target) return false;
            _lateSingleTarget = target;
            PrepareLateSingleOverlay();
            return true;
        }
    }

    private void PrepareLateSingleOverlay()
    {
        if (_lateSingle is not { Packet: var packet } || _lateSingleTarget is not { } target)
        { _lateSingleOverlay = null; return; }
        var snapshot = SourceOf(packet);
        _lateSingleOverlay = (packet with { Viewport = target, OverlayPlan = _lateSingleOverlay?.OverlayPlan })
            .WithOverlay(snapshot is { Overlays.Count: > 0 } ? snapshot : null);
    }

    internal static double MapCoverage(PresentationPacket packet, PresentationImages images)
    {
        if (images.IsBackgroundOnly) return 0;
        var coverage = images.Scene is null ? packet.Destination : packet.InertiaSceneCoverage;
        return coverage is { } rect
            ? PanImagePlacement.ViewportCoverage(rect.X, rect.Y, rect.Width, rect.Height, packet.Position.LogicalSize)
            : 1;
    }

    private double CurrentMapCoverage(PresentationPacket? selected)
    {
        var press = PressHold;
        if (press?.ViewportCoverage(selected) is { } pressed) return pressed;
        var hold = HoldTarget;
        if (selected is null || hold is not null && !QualifiesForHold(selected, hold) && !IsProvisionalForHold(selected, hold))
            return MovedStandInCoverage(hold);
        var eligibility = selected.DrawEligibility;
        if (eligibility is { IsEligible: false } || hold is null && selected.HoldProvisionalStaysInGeneration)
            return eligibility?.Handoff?.ViewportCoverage(eligibility)
                ?? press?.ViewportCoverage(null) ?? MovedStandInCoverage(hold);
        using var lease = selected.Images.TryAcquire();
        if (lease is null) return press?.ViewportCoverage(null) ?? MovedStandInCoverage(hold);
        if (!selected.CoversMap(lease.Value) && press?.ViewportCoverage(null) is { } fallback) return fallback;
        return MapCoverage(selected, lease.Value);
    }

    private double MovedStandInCoverage(PresentationHoldTarget? hold)
    {
        if (hold is not { Center: { } center, Zoom: { } zoom }) return 0;
        PresentationPacket? standIn;
        lock (_standInGate) standIn = _standIn;
        if (standIn is null || !SuitsHold(standIn, hold)) return 0;
        using var held = standIn.Images.TryAcquire();
        if (held is null || held.Value.IsBackgroundOnly || IsReleased(held.Value)) return 0;
        if (hold.FollowsDrag) return PlaceDragStandIn(standIn, held.Value, center, zoom)?.Coverage ?? 0;
        // Outside a drag only the whole-viewport move counts at the hold camera.
        return MoveMapOnlyCovering(standIn, held.Value, center, zoom) is not null ? 1 : 0;
    }

    internal Action? BeforeLateSingleDrawForTesting { get; set; }

    private bool DrawLateSingle(SKCanvas canvas, PresentationPacket? selected)
    {
        LateSingleFrame frame;
        ViewportSnapshot target;
        PresentationPacket overlay;
        lock (_lateSingleGate)
        {
            if (_terminated || _lateSingle is not { } current || _lateSingleTarget is not { } viewport
                || _lateSingleOverlay is not { } prepared) return false;
            frame = current;
            target = viewport;
            overlay = prepared;
        }
        if (frame.Packet.Images.TryAcquire() is not { } lease) return false;
        using (lease)
        {
            var packet = frame.Packet;
            var (scale, x, y) = PanImagePlacement.Scaled(packet.Viewport, target);
            var sourceSize = packet.Viewport.Metrics.LogicalSize;
            var size = target.Metrics.LogicalSize;
            var destination = new PresentationRect(x, y, scale * sourceSize.Width, scale * sourceSize.Height);
            var coverage = PanImagePlacement.ViewportCoverage(x, y, destination.Width, destination.Height, size);
            if (!(coverage > 0 && coverage > CurrentMapCoverage(selected))) return false;
            var draw = packet with
            {
                Destination = destination,
                Viewport = target,
                Position = new(target.Camera.CenterWorld, target.Camera.Zoom, size, target.Metrics.DeviceScale),
                Overlay = overlay.Overlay, OverlayPlan = overlay.OverlayPlan, MarkerImages = overlay.MarkerImages,
            };
            BeforeLateSingleDrawForTesting?.Invoke();
            lock (_lateSingleGate)
            {
                // Camera motion schedules another draw. Finish this one at its computed position.
                if (_terminated || _ended || !ReferenceEquals(_lateSingle, frame)
                    || _lateSingleTarget is null) return false;
                PresentationRenderer.Render(draw, lease, canvas);
            }
        }
        lock (_standInGate) _lastPictureDraw = null;
        ClearHitForHeldDraw();
        return true;
    }

    // Same path as OnRender, callable without an Avalonia window.
    internal bool Render(SKCanvas canvas)
    {
        var packet = _selected;
        if (_ended) return false;
        if (DrawLateSingle(canvas, packet)) return true;
        var epoch = packet?.HitTicket?.Epoch ?? HitEpoch;
        var logicalSize = packet?.Position.LogicalSize ?? default;
        var hitClip = SKRect.Create(0, 0, (float)logicalSize.Width, (float)logicalSize.Height);
        var capture = packet is not null && packet.HitTicket?.CanCapture(packet) == true && epoch == HitEpoch;
        var retainSamePacket = false;
        if (capture)
        {
            // LocalClipBounds can be larger than the painted region. Publish
            // new evidence only when the entire viewport fits in the device clip.
            capture = CoversHitViewport(canvas, hitClip);
            retainSamePacket = !capture;
        }
        List<DrawnOverlay>? drawnOverlays = null;
        var known = capture && HitEvidence is { } previous && previous.Stamp == packet!.Stamp && previous.Clip.Contains(hitClip)
            ? previous : null;
        var pressHold = PressHold;
        // Revoking a running inertia packet may install the hold while this
        // render waits for that packet's eligibility gate.
        bool WithoutEvidence(bool drawn)
        {
            if (drawn) RecordHitDraw(epoch, packet?.Stamp, null);
            return drawn;
        }
        bool DrawPressHold() => WithoutEvidence(PressHold?.Draw(canvas) == true);
        var hold = HoldTarget;
        if (packet is null)
        {
            RecordHitDraw(epoch, null, null);
            return DrawPressHold() || hold is not null && DrawStandIn(canvas, hold, null);
        }
        // Neither a new stamp nor an old raster at a different center may
        // interrupt the drag. An aligned preview or completion can replace it.
        if (pressHold?.Draw(canvas, packet) == true) return WithoutEvidence(true);
        // During an input hold: (1) a qualified replacement draws and releases
        // the hold; (2) a provisional image for this hold draws under its own
        // rights but is never evidence; (3) anything else must not overwrite
        // the screen: draw the held map, or nothing.
        var qualified = hold is not null && QualifiesForHold(packet, hold);
        var provisional = hold is not null && !qualified && IsProvisionalForHold(packet, hold);
        if (hold is not null && !qualified && !provisional)
        {
            if (DrawStandIn(canvas, hold, null)) return true;
            ClearHitForHeldDraw();
            return false;
        }
        if (provisional) capture = false;
        var eligibility = packet.DrawEligibility;
        bool DrawHandoff() => WithoutEvidence(eligibility?.Handoff?.Draw(eligibility, canvas) == true) || DrawPressHold()
            || (hold is not null ? DrawStandIn(canvas, hold, null)
                : eligibility is { IsEligible: false } && DrawStandIn(canvas, null, packet));
        // The inertia wheel's provisional image draws only as a provisional
        // image of its own live hold generation (above); with no hold it is
        // never an ordinary packet: take the existing fallback instead.
        if (hold is null && packet.HoldProvisionalStaysInGeneration) return DrawHandoff();
        var drewMap = false;
        bool wholeViewport;
        bool replacedMap;
        using (var lease = packet.Images.TryAcquire())
        {
            if (lease is null) return DrawHandoff();
            drewMap = pressHold is not null && packet.CoversMap(lease.Value);
            if (!drewMap && DrawPressHold()) return true;
            if (provisional && eligibility is null)
            {
                // A provisional image draws only while its proving right holds.
                if (!packet.HoldProvisionalEligibility!.TryDraw(() => DrawSelectedPacket(lease)))
                    return DrawStandIn(canvas, hold, null);
            }
            else if (eligibility is not null)
            {
                if (!eligibility.TryDraw(() =>
                    {
                        DrawSelectedPacket(lease);
                        packet.RecordInertiaDrawn?.Invoke(packet, lease);
                    })) return DrawHandoff();
            }
            else DrawSelectedPacket(lease);
            KeepTouchDraw(packet, lease);
            // A dirty-clip redraw is not a whole replacement of the held map.
            wholeViewport = CoversHitViewport(canvas, hitClip) && !lease.Value.IsBackgroundOnly;
            replacedMap = wholeViewport && lease.Value.Scene is null;
            MarkSelectedDraw(packet, wholeViewport && packet.CoversMap(lease.Value));
        }
        if (qualified && replacedMap) ReleaseHold(hold!);
        RecordHitDraw(epoch, packet.Stamp, capture
            ? known ?? new DisplayedMapHitEvidence(epoch, packet.Stamp, packet.Viewport, hitClip, drawnOverlays!.AsReadOnly())
                { OverlayTransform = packet.WheelOverlay, RasterLocation = packet.RasterLocation }
            : null, retainSamePacket, drawnPacket: packet);
        if (drewMap && pressHold!.ReplacedAfterDraw(packet, wholeViewport))
            Interlocked.CompareExchange(ref _pressHold, null, pressHold);
        if (!packet.VisualOnly && packet.Stamp.Revision > _postedRevision)
        {
            var drawn = new PresentationDrawn(packet.Stamp, packet.Position, packet);
            // Mark posted only after scheduling succeeds; a missed Post can retry.
            var reportDraw = packet.LoadTicket?.CaptureSuccessfulDraw();
            void Notify()
            {
                reportDraw?.Invoke();
                _onDrawn(drawn);
            }
            if (PostForTesting is { } post) post(Notify);
            else Dispatcher.UIThread.Post(Notify);
            _postedRevision = packet.Stamp.Revision;
        }
        return true;

        void DrawSelectedPacket(PresentationLifetime<PresentationImages>.Lease lease)
        {
            try
            {
                if (lease.Value.IsBackgroundOnly || lease.Value.Scene is not null)
                {
                    capture = false;
                    retainSamePacket = false;
                }
                if (capture && known is null) drawnOverlays = [];
                PresentationRenderer.Render(packet, lease, canvas, drawnOverlays);
            }
            catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
            {
                RecordHitDraw(epoch, packet.Stamp, null);
                if (exception is not (OperationCanceledException or ObsoleteFrameRenderException)
                    && packet.LoadTicket is { } ticket) ticket.DrawFailed();
                throw;
            }
        }
    }

    private static bool CoversHitViewport(SKCanvas canvas, SKRect logicalViewport)
    {
        if (logicalViewport.IsEmpty || !canvas.IsClipRect) return false;
        var matrix = canvas.TotalMatrix;
        if (!SkiaTileRenderer.IsDeviceScaledStartMatrix(matrix)) return false;
        var viewport = matrix.MapRect(logicalViewport);
        var clip = canvas.DeviceClipBounds;
        // PresentationRenderer uses a non-antialiased ClipRect for this
        // viewport. Skia rounds each transformed hard-clip edge to the
        // nearest device pixel, with ties toward positive infinity.
        return clip.Left <= RasterEdge(viewport.Left) && clip.Top <= RasterEdge(viewport.Top)
            && clip.Right >= RasterEdge(viewport.Right) && clip.Bottom >= RasterEdge(viewport.Bottom);

        static double RasterEdge(float value) => Math.Floor((double)value + 0.5);
    }
}

// UI-thread ownership registry. Only the small box's lock is shared with the
// composition thread. Adding a box sweeps closed entries during normal use.
internal sealed class PresentationRegistry(Action<PresentationMessage> send)
{
    private List<PresentationLifetime<PresentationImages>>? _boxes = [];
    private bool _ended;
    internal int Count => _boxes?.Count ?? 0;

    internal bool Send(PresentationMessage message)
    {
        var box = message.Packet?.Images;
        if (_ended) { box?.Close(); return false; }
        _boxes!.RemoveAll(static item => item.IsClosed);
        var added = box is not null && !_boxes.Contains(box);
        if (added) _boxes.Add(box!);
        try { send(message); return true; }
        catch
        {
            // A throwing SendHandlerMessage has not accepted ownership. A transform
            // message sharing the already-owned box must not close the active image.
            if (added)
            {
                _boxes?.Remove(box!); // a synchronous End may already have emptied the registry
                box!.Close();
            }
            throw;
        }
    }

    internal void End(PresentationStamp stamp)
    {
        if (_ended) return;
        _ended = true;
        Exception? first = null;
        try { send(new(stamp, null, Ended: true)); }
        catch (Exception exception) { first = exception; }
        finally
        {
            var boxes = _boxes;
            _boxes = null;
            if (boxes is not null)
                foreach (var box in boxes)
                    try { box.Close(); }
                    catch (Exception exception) { first ??= exception; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
