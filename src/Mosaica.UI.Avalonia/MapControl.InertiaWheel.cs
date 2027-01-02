using Avalonia;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

// QUAL-08 (1): a wheel that stops inertia scales the stopped frame the same way
// a wheel without inertia scales its retained frame, inside the input hold that
// already keeps that frame on screen until the formal frame is drawn.
public sealed partial class MapControl
{
    // The UI's own borrow of the frame handed to the compositor for the hold:
    // the same images and reservation, never a new image.
    private sealed class InertiaWheelSource(long token, PresentationPacket packet)
    {
        private readonly object _gate = new();
        private readonly List<PanPreviewDisplayEligibility> _rights = [];
        private bool _closed;
        internal long Token { get; } = token;
        internal PresentationPacket Packet { get; } = packet;
        // The wheel input and hold generation this source currently serves.
        internal ulong? Input { get; set; }
        internal ulong? FirstInput { get; set; }
        internal long Generation { get; set; }
        internal PresentationStamp? SentStamp { get; set; }
        internal MapCamera? SentCamera { get; set; }
        // The last placement the compositor actually drew.
        internal MapCamera? DrawnCamera { get; set; }
        // The packet the last placement was computed from (always Packet).
        internal PresentationPacket? LastPlacementBase { get; set; }
        internal bool IsClosed { get { lock (_gate) return _closed; } }

        // Every right sent stays valid until the source closes: an older
        // generation's image may still be selected in the compositor until
        // the next generation's messages reach it. The compositor draws a
        // right only with its own generation, so it is never reused there.
        internal bool TryRegister(PanPreviewDisplayEligibility right)
        {
            lock (_gate)
            {
                if (_closed) return false;
                _rights.Add(right);
                return true;
            }
        }

        internal void Retire(PanPreviewDisplayEligibility right)
        {
            lock (_gate) _rights.Remove(right);
            right.Invalidate();
        }

        // Exclusive with TryRegister: no right registers after a close, and
        // every right registered before it is invalidated here.
        internal void Close()
        {
            PanPreviewDisplayEligibility[] rights;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                rights = [.. _rights];
                _rights.Clear();
            }
            foreach (var right in rights) right.Invalidate();
            Packet.Images.Close();
        }
    }

    private InertiaWheelSource? _inertiaWheelSource;

    internal bool HasInertiaWheelSourceForTesting => Volatile.Read(ref _inertiaWheelSource) is not null;
    internal PresentationPacket? InertiaWheelSourcePacketForTesting => Volatile.Read(ref _inertiaWheelSource)?.Packet;
    internal PresentationPacket? InertiaWheelPlacementBaseForTesting => Volatile.Read(ref _inertiaWheelSource)?.LastPlacementBase;
    // "before"/"after" the right of a placement registers with its source.
    internal Action<string>? InertiaWheelRegistrationForTesting { get; set; }
    internal MapCamera? InertiaWheelDrawnCameraForTesting => Volatile.Read(ref _inertiaWheelSource)?.DrawnCamera;

    // Under the inertia draw gate, beside ReserveWheelHandoff: borrow the frame
    // that actually painted. Only a whole-frame raster can be placed by the M3
    // transform; anything else keeps today's held frame.
    private void BorrowInertiaWheelSource(PresentationPacket drawn, long token)
    {
        ReleaseInertiaWheelSource();
        if (drawn.Images.TryAcquire() is not { } lease) return;
        if (!IsWholeViewportSource(drawn, lease.Value))
        {
            lease.Dispose();
            return;
        }
        var borrowed = drawn with
        {
            Images = new(PresentationImages.Borrow(lease)), DrawEligibility = null, RecordInertiaDrawn = null,
            LoadTicket = null, HitTicket = null, HoldReplacement = null, HoldProvisional = null,
            HoldProvisionalEligibility = null, HoldProvisionalStaysInGeneration = false,
        };
        Interlocked.Exchange(ref _inertiaWheelSource, new InertiaWheelSource(token, borrowed))?.Close();
    }

    // Only a raster whose displayed rectangle covers the whole viewport is a
    // source; a partly covering frame keeps today's held frame.
    internal static bool IsWholeViewportSource(PresentationPacket packet, PresentationImages images)
    {
        if (images.IsBackgroundOnly || images.Scene is not null) return false;
        const double tolerance = 1e-6;
        var size = packet.Position.LogicalSize;
        var rect = packet.Destination;
        return size.Width > 0 && size.Height > 0 && double.IsFinite(rect.X) && double.IsFinite(rect.Y)
            && double.IsFinite(rect.Width) && double.IsFinite(rect.Height)
            && rect.X <= tolerance && rect.Y <= tolerance
            && rect.X + rect.Width >= size.Width - tolerance && rect.Y + rect.Height >= size.Height - tolerance;
    }

    private void ReleaseInertiaWheelSource(InertiaWheelSource? expected = null)
    {
        if (expected is null) Interlocked.Exchange(ref _inertiaWheelSource, null)?.Close();
        else if (ReferenceEquals(Interlocked.CompareExchange(ref _inertiaWheelSource, null, expected), expected))
            expected.Close();
    }

    // Budget reclaim (any thread): stop drawing the selected provisional and
    // drop the borrow; the UI then replaces that selection so its box closes.
    // The retirement is posted even when the source was already taken away
    // (its hold ended first): it acts on the selection itself, only while that
    // selection is still a closed inertia wheel source, never a newer one.
    private void ReclaimInertiaWheelSource()
    {
        Interlocked.Exchange(ref _inertiaWheelSource, null)?.Close();
        global::Avalonia.Threading.Dispatcher.UIThread.Post(RetireReclaimedInertiaWheelSelection);
    }

    private void RetireReclaimedInertiaWheelSelection()
    {
        if (_disposed || _compositionResourceIdentity is not InertiaWheelSource { IsClosed: true }) return;
        try
        {
            SendEmptyCompositionSelection(PresentationInvalidation.Input,
                _compositionHold is { Input: var input } ? CurrentInputHoldTarget(input) : null);
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            _presentationAdapter?.RecordRenderStageFault(error);
        }
    }

    // A wheel hold starts: the wheel that stopped inertia takes the source by
    // its handoff token; a later wheel of the same gesture continues it only
    // from the hold that source served. Any other hold ends it.
    private void BindInertiaWheelSource(ulong sequence, long handoff, CompositionHold? previous, CompositionHold? hold,
        bool wheel)
    {
        if (Volatile.Read(ref _inertiaWheelSource) is not { } source) return;
        var continues = wheel && hold is not null && (source.Input is null
            ? handoff != 0 && handoff == source.Token
            : previous is not null && previous.Generation == source.Generation && previous.Input == source.Input);
        if (!continues)
        {
            ReleaseInertiaWheelSource(source);
            return;
        }
        // Keep the rights already sent (see InertiaWheelSource.TryRegister).
        source.FirstInput ??= sequence;
        source.Input = sequence;
        source.Generation = hold!.Generation;
    }

    // Send the new hold and its freshly authorized placement together. Even
    // one compositor draw between separate messages can show the unscaled
    // stand-in. No old provisional is promoted into the new hold.
    private bool TryContinueInertiaWheelPlacement(ulong sequence, PresentationHoldTarget hold, MapSnapshot? snapshot)
    {
        if (Volatile.Read(ref _inertiaWheelSource) is not { Input: { } input, SentCamera: { } sent } source
            || input != sequence || source.Generation != hold.Generation) return false;
        PrepareCompositionInvalidation(PresentationInvalidation.Input);
        return SendInertiaWheelPlacement(source, sent, sequence, snapshot, hold);
    }

    // A continuation at the zoom limit may resolve to an earlier wheel whose
    // snapshot arrived only after the continuation. The current hold has
    // confirmed that snapshot, even though the ordinary Apply origin differs.
    private void TrySendInheritedInertiaWheelPreview(CompositionHold hold, MapSnapshot snapshot)
    {
        if (Volatile.Read(ref _inertiaWheelSource) is { FirstInput: { } first }
            && hold.Adapter.ResolvedInputOf(snapshot) is { } origin && first <= origin && origin < hold.Input
            && !(_adapterAcceptedSnapshot is { } accepted && SameHoldSnapshot(accepted, snapshot)))
            TrySendInertiaWheelPreview(hold.Adapter, snapshot, hold.Input);
    }

    // Called by the adapter after a successful current Apply, beside the
    // wheel early image: place the stopped frame at the applied wheel camera.
    internal void TrySendInertiaWheelPreview(AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot, ulong sequence)
    {
        if (_disposed || Volatile.Read(ref _inertiaWheelSource) is not { Input: { } input } source || input != sequence
            || !ReferenceEquals(adapter, _presentationAdapter) || !snapshot.IsRunning
            || !ReferenceEquals(adapter.SnapshotForTesting, snapshot) || adapter.InputSequenceForTesting != sequence
            || _compositionHold is not { } hold || hold.Input != sequence || hold.Generation != source.Generation
            || !ReferenceEquals(hold.Session, _compositionSession)) return;
        if (_presentationRenderDepth != 0)
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() => TrySendInertiaWheelPreview(adapter, snapshot, sequence));
            return;
        }
        if (source.SentCamera == snapshot.Camera
            && ReferenceEquals(source.LastPlacementBase?.InputSnapshot?.Overlays, snapshot.Overlays)) return;
        // The accepted frame is not where inertia left the map: never let the
        // wheel early image place it in this hold.
        ClearWheelEarlyImage();
        try
        {
            if (SendInertiaWheelPlacement(source, snapshot.Camera, sequence, snapshot)) return;
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            adapter.RecordRenderStageFault(error);
        }
        // Cannot place: back to the held frame of this hold.
        ReleaseInertiaWheelSource(source);
        if (ReferenceEquals(_compositionResourceIdentity, source))
            SendEmptyCompositionSelection(PresentationInvalidation.Input, CurrentInputHoldTarget(sequence));
    }

    private bool SendInertiaWheelPlacement(InertiaWheelSource source, MapCamera camera, ulong sequence, MapSnapshot? current,
        PresentationHoldTarget? continuingHold = null)
    {
        if (source.IsClosed || _compositionRegistry is null || _compositionSelection is null
            || current is not { IsRunning: true } || _compositionHold is not { } hold
            || hold.Generation != source.Generation) return false;
        var packet = source.Packet;
        var size = new SizeD(Bounds.Width, Bounds.Height);
        var dpi = GetRenderScaling();
        if (packet.Position.LogicalSize != size || packet.Position.DeviceScale != dpi
            || (packet.InputSnapshot ?? packet.Overlay) is not { } basis
            || !basis.SameMapPreviewInputs(current)
            || size.Width <= 0 || size.Height <= 0) return false;
        var target = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(size, dpi));
        // The displayed rectangle (Viewport + Destination), not the whole
        // geometry, moved by the same transform as the wheel early image.
        if (!RetainedImageTransform.TryCreate(packet.Viewport, target, out var transform, allowExtendedZoom: true))
            return false;
        var scale = transform.Destination.Width / packet.Viewport.Metrics.LogicalSize.Width;
        var destination = new PresentationRect(transform.Destination.X + packet.Destination.X * scale,
            transform.Destination.Y + packet.Destination.Y * scale,
            packet.Destination.Width * scale, packet.Destination.Height * scale);
        if (!double.IsFinite(destination.X) || !double.IsFinite(destination.Y) || !double.IsFinite(destination.Width)
            || !double.IsFinite(destination.Height) || destination.Width <= 0 || destination.Height <= 0
            || !PreviewIntersectsViewport(new Rect(destination.X, destination.Y, destination.Width, destination.Height),
                new Size(size.Width, size.Height))) return false;
        // A changed marker list is projected at the stopped camera before applying the wheel transform.
        if (!ReferenceEquals(basis.Overlays, current.Overlays))
            packet = (packet with { InputSnapshot = current }).WithOverlay(current.Overlays.Count > 0 ? current : null);
        WheelOverlayTransform? wheelOverlay = null;
        if (packet.Overlay is not null)
        {
            if (packet.OverlayPlan is null
                || WheelOverlayTransform.TryCreate(packet, packet.Source, destination, sequence) is not { } placement)
                return false;
            wheelOverlay = placement;
        }
        if (packet.Images.TryAcquire() is not { } lease) return false;
        var images = PresentationImages.Borrow(lease);
        var right = new PanPreviewDisplayEligibility();
        InertiaWheelRegistrationForTesting?.Invoke("before");
        if (!source.TryRegister(right))
        {
            // Reclaimed first: return this borrow once and send nothing.
            images.Dispose();
            return false;
        }
        InertiaWheelRegistrationForTesting?.Invoke("after");
        source.LastPlacementBase = packet;
        var sent = false;
        try
        {
            sent = SendCompositionPacket(images, source, packet.Source, destination, target, packet.Overlay,
                packet.Attribution, new PresentationPosition(target.Camera.CenterWorld, camera.Zoom, size, dpi),
                showLabels: packet.ShowLabels, inputSnapshot: packet.InputSnapshot,
                inertiaBackground: packet.InertiaBackground, wheelOverlay: wheelOverlay,
                wheelOverlayBasis: wheelOverlay is null ? null : packet,
                provisionalEligibility: right, holdProvisionalStaysInGeneration: true,
                continuingInertiaWheelHold: continuingHold,
                transferred: selected =>
                {
                    source.SentStamp = selected.Stamp;
                    source.SentCamera = camera;
                });
        }
        finally
        {
            if (!sent) source.Retire(right);
        }
        return sent && source.SentCamera == camera;
    }

    // The compositor posts only draws that actually painted.
    private void ObserveInertiaWheelDrawn(PresentationDrawn drawn)
    {
        if (drawn.Packet is not { HoldProvisionalStaysInGeneration: true } packet
            || Volatile.Read(ref _inertiaWheelSource) is not { SentStamp: { } stamp, SentCamera: { } camera } source
            || packet.Stamp != stamp) return;
        source.DrawnCamera = camera;
    }

    // Only the still-selected, revocable placement of this exact input and
    // hold may veto an incomplete temporary fallback.
    private bool HasCurrentInertiaWheelPlacement() =>
        Volatile.Read(ref _inertiaWheelSource) is { Input: { } input, SentStamp: { } stamp, IsClosed: false } source
        && _compositionHold is { } hold && hold.Input == input && hold.Generation == source.Generation
        && IsCurrentHold(hold, hold.Adapter)
        && ReferenceEquals(_compositionResourceIdentity, source)
        && _compositionSelection?.Current.Stamp == stamp
        && _compositionPacket is { HoldProvisionalStaysInGeneration: true,
            HoldProvisionalEligibility.IsEligible: true } packet
        && packet.Stamp == stamp && packet.HoldProvisional == hold.Generation && !packet.Images.IsClosed;

    // While the source serves the current hold, the accepted frame is not where
    // inertia left the map (it predates the drag). The retained path would
    // otherwise resend it, transformed, over the placed stopped frame on every
    // redraw of the hold. Keep it out until the accepted frame is the one of
    // the camera this hold confirmed: that frame replaces the hold as usual.
    private bool KeepsInertiaWheelHold() =>
        Volatile.Read(ref _inertiaWheelSource) is { Input: { } input } source
        && _compositionHold is { } hold && hold.Input == input && hold.Generation == source.Generation
        && !(hold.Confirmed is { } confirmed && _adapterAcceptedSnapshot is { } accepted
            && SameHoldSnapshot(accepted, confirmed));
}
