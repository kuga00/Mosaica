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

internal sealed record PresentationMessage(PresentationStamp Stamp, PresentationPacket? Packet, bool Ended = false);
internal sealed record PresentationDrawn(PresentationStamp Stamp, PresentationPosition Position, PresentationPacket? Packet = null);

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

    internal bool Draw(PanPreviewDisplayEligibility revoked, SKCanvas canvas)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(revoked.Handoff, this) || !revoked.RevokedForHandoff || _held is not { } packet
                || packet.Images.TryAcquire() is not { } lease) return false;
            using (lease)
            {
                if (packet.MoveInertiaImage(_center) is not { } moved) return false;
                PresentationRenderer.Render(moved, lease, canvas);
                return true;
            }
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

internal sealed class PressPresentationHold(PresentationPacket packet, PresentationImages images, MapSnapshot basis)
{
    private readonly object _gate = new();
    private PresentationImages? _images = images;
    private WorldXY _center = packet.Position.Center;
    private long _boundary = long.MaxValue;
    private MapCamera? _requestedCamera;
    private ulong? _latestInput;
    private ulong? _pressStopInput;
    private MapCamera? _pressStopCamera;
    private InertiaPresentationHandoff? _inertiaBridge;
    private WorldXY _inertiaCenter;
    private readonly HashSet<ulong> _ownedInputs = [];
    internal MapSnapshot Basis { get; } = basis;
    internal bool HasMoved { get { lock (_gate) return _requestedCamera is not null; } }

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
            if (sequence is not { } value || !_ownedInputs.Contains(value)) return false;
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
            : selected.Stamp.Revision > _boundary && (IsCompletion(selected) || IsAligned(selected, moved));

    private bool IsCompletion(PresentationPacket selected) =>
        selected.Stamp.Revision > _boundary && _latestInput is { } sequence && selected.CompleteFrameInput == sequence;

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

    internal bool Draw(SKCanvas canvas, PresentationPacket? selected = null)
    {
        lock (_gate)
        {
            if (_images is null || packet.MoveInertiaImage(_center) is not { } moved
                || (selected is not null && ShouldYieldTo(selected, moved))
                || !moved.CoversMap(_images) || moved.Images.TryAcquire() is not { } lease) return false;
            using (lease) PresentationRenderer.Render(moved, lease, canvas);
            return true;
        }
    }

    internal bool ReplacedAfterDraw(PresentationPacket replacement)
    {
        lock (_gate)
        {
            if (_inertiaBridge is { } inertia
                ? !ReferenceEquals(replacement.DrawEligibility?.Handoff, inertia)
                : !IsCompletion(replacement)) return false;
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
    private bool _ended;
    private long _postedRevision;
    private PressPresentationHold? _pressHold;
    private readonly object _touchDrawGate = new();
    private PresentationPacket? _lastTouchDraw;
    private bool _touchDrawEnded;
    private readonly object _hitGate = new();
    private long _hitEpoch;
    private long _clickDeliveryEpoch;
    private bool _wheelVisuallyDrawn;
    private volatile PresentationPacket? _wheelOverlayBasis;
    private PresentationStamp? _lastHitDraw;
    private DisplayedMapHitEvidence? _hitEvidence;

    internal long HitEpoch { get { lock (_hitGate) return _hitEpoch; } }
    internal long ClickDeliveryEpoch { get { lock (_hitGate) return _clickDeliveryEpoch; } }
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
            if (!keepDisplayed) { _wheelOverlayBasis = null; _wheelVisuallyDrawn = false; }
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
            if (drawnPacket?.IsWheelPreview == true)
            {
                if (!_wheelVisuallyDrawn) _clickDeliveryEpoch = checked(_clickDeliveryEpoch + 1);
                _wheelVisuallyDrawn = true;
            }
            else if (evidence is not null && drawnPacket is not null)
            {
                if (ReferenceEquals(drawnPacket, _selected)
                    && drawnPacket.Overlay is { Overlays.Count: > 0 } && drawnPacket.OverlayPlan is not null)
                {
                    Interlocked.Exchange(ref _wheelOverlayBasis, drawnPacket);
                    // Selection may have advanced between the check and store.
                    // Recheck after publishing so a late draw cannot re-root it.
                    DropIncompatibleWheelBasis(_selected);
                }
                _wheelVisuallyDrawn = false;
            }
            // A dirty redraw of the same immutable packet does not erase
            // already drawn pixels outside the new clip.
            if (_hitEvidence is { } previous && previous.Epoch == epoch && previous.Stamp == stamp
                && (retainSamePacket || (evidence is not null && previous.Clip.Contains(evidence.Clip))))
                return;
            _hitEvidence = evidence is null ? null : evidence with { DeliveryEpoch = _clickDeliveryEpoch };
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

    private void DropIncompatibleTouchDraw(PresentationPacket? replacement)
    {
        if (!keepLastDrawForTouch) return;
        PresentationPacket? old = null;
        lock (_touchDrawGate)
        {
            if (_lastTouchDraw is { } held && ((held.InputSnapshot ?? held.Overlay) is not { } before
                || (replacement?.InputSnapshot ?? replacement?.Overlay) is not { } after
                || !ReferenceEquals(before.Content, after.Content)
                || !ReferenceEquals(before.Overlays, after.Overlays)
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
        if (!keepLastDrawForTouch || packet.VisualOnly || packet.WheelOverlay is not null || !packet.CoversMap(lease.Value)) return;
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
        _ended = update.Ended;
        if (_ended) SetPressHold(null);
        var next = update.Ended ? null : candidate;
        // Pair atomic publication with the draw's publish/recheck only when
        // the old packet could publish a basis. Ordinary packets take no lock.
        if (old?.Overlay is { Overlays.Count: > 0 } && old.OverlayPlan is not null)
            Interlocked.Exchange(ref _selected, next);
        else _selected = next;
        if (_wheelOverlayBasis is not null) DropIncompatibleWheelBasis(next);
        if (_selected is null) ClearLastTouchDraw(end: update.Ended);
        else DropIncompatibleTouchDraw(_selected);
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
        && ReferenceEquals(basis.Overlay?.Overlays, next.Overlay?.Overlays)
        && ReferenceEquals(basis.OverlayPlan, next.OverlayPlan)
        && basis.Position.LogicalSize == next.Position.LogicalSize
        && basis.Position.DeviceScale == next.Position.DeviceScale
        && (next.WheelOverlay is not null || (basis.Position == next.Position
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

    // Same path as OnRender, callable without an Avalonia window.
    internal bool Render(SKCanvas canvas)
    {
        var packet = _selected;
        if (_ended) return false;
        var epoch = packet?.HitTicket?.Epoch ?? HitEpoch;
        var logicalSize = packet?.Position.LogicalSize ?? default;
        var hitClip = SKRect.Create(0, 0, (float)logicalSize.Width, (float)logicalSize.Height);
        var capture = packet is not null && packet.HitTicket?.Supports(packet) == true && epoch == HitEpoch;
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
        if (packet is null)
        {
            RecordHitDraw(epoch, null, null);
            return DrawPressHold();
        }
        // Neither a new stamp nor an old raster at a different center may
        // interrupt the drag. An aligned preview or completion can replace it.
        if (pressHold?.Draw(canvas, packet) == true) return WithoutEvidence(true);
        var eligibility = packet.DrawEligibility;
        bool DrawHandoff() => WithoutEvidence(eligibility?.Handoff?.Draw(eligibility, canvas) == true) || DrawPressHold();
        var drewMap = false;
        using (var lease = packet.Images.TryAcquire())
        {
            if (lease is null) return DrawHandoff();
            drewMap = pressHold is not null && packet.CoversMap(lease.Value);
            if (!drewMap && DrawPressHold()) return true;
            if (eligibility is not null)
            {
                if (!eligibility.TryDraw(() =>
                    {
                        DrawSelectedPacket(lease);
                        packet.RecordInertiaDrawn?.Invoke(packet, lease);
                    })) return DrawHandoff();
            }
            else DrawSelectedPacket(lease);
            KeepTouchDraw(packet, lease);
        }
        RecordHitDraw(epoch, packet.Stamp, capture
            ? known ?? new DisplayedMapHitEvidence(epoch, packet.Stamp, packet.Viewport, hitClip, drawnOverlays!.AsReadOnly())
            : null, retainSamePacket, drawnPacket: packet);
        if (drewMap && pressHold!.ReplacedAfterDraw(packet))
            Interlocked.CompareExchange(ref _pressHold, null, pressHold);
        if (!packet.VisualOnly && packet.Stamp.Revision > _postedRevision)
        {
            var drawn = new PresentationDrawn(packet.Stamp, packet.Position, packet);
            // Mark posted only after scheduling succeeds; a missed Post can retry.
            if (PostForTesting is { } post) post(() => _onDrawn(drawn));
            else Dispatcher.UIThread.Post(() => _onDrawn(drawn));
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
                    && packet.LoadTicket is { } ticket && ticket.Matches(packet)) ticket.DrawFailed();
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
