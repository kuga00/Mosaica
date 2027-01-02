using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

// An input hold keeps the compositor's last drawn map visible while an input
// has emptied the selection. The UI owns the generation and decides which
// frame may replace the held pixels; the compositor only compares immutable
// facts carried by its messages and reports when it actually replaced them.
public sealed partial class MapControl
{
    private sealed class CompositionHold(long generation, ulong input, object session,
        AvaloniaMapPresentationAdapter adapter)
    {
        internal long Generation { get; } = generation;
        internal ulong Input { get; } = input;
        internal object Session { get; } = session;
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        // The model state this input resolved to. NoOp/Rejected inherit the
        // last valid model change; revision is only a lower bound.
        internal ulong? RequiredRevision { get; set; }
        internal ulong? InheritedOrigin { get; set; }
        internal MapCamera? InheritedCamera { get; set; }
        internal MapViewport? InheritedViewport { get; set; }
        internal MapSnapshot? Confirmed { get; set; }
        // A marker update applied before this input's result arrived.
        internal MapSnapshot? AwaitingResult { get; set; }
        internal bool ResultUnavailable { get; set; }
        internal bool Resent { get; set; }
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest? Retried { get; set; }
        // Whether the compositor can hold anything for this generation once it
        // applies the empty selection (a whole-drawn selection, a held map, or
        // this wheel's inertia handoff).
        internal bool ExpectsHeldMap { get; init; }
        // The target this generation's empty selection carried.
        internal PresentationHoldTarget? Target { get; set; }
    }

    private CompositionHold? _compositionHold;
    private long _compositionHoldGeneration;

    internal long CompositionHoldGenerationForTesting => _compositionHold?.Generation ?? 0;
    internal MapSnapshot? CompositionHoldConfirmedForTesting => _compositionHold?.Confirmed;

    private PresentationMessage Message(PresentationStamp stamp, PresentationPacket? packet) =>
        new(stamp, packet) { HoldGeneration = _compositionHold?.Generation ?? 0 };

    // The wheel that stopped inertia; consumed by that wheel's hold only.
    private long _wheelHandoffToken;
    private long _wheelHandoffTokens;

    private PresentationHoldTarget? BeginCompositionHold(ulong sequence, MapCamera? camera, bool wheel, bool release)
    {
        var handoff = wheel ? _wheelHandoffToken : 0;
        _wheelHandoffToken = 0;
        var previous = _compositionHold;
        _compositionHold = null;
        if (_compositionSession is not { } session || _presentationAdapter is not { } adapter
            || adapter.SnapshotForTesting is not { IsRunning: true } basis)
        {
            BindInertiaWheelSource(sequence, handoff, previous, null, wheel);
            return null;
        }
        var handler = _compositionHandler;
        var expects = handler is not null && (handler.HasStandIn || handoff != 0
            || _compositionPacket is { } selected && handler.LastWholeDrawStamp == selected.Stamp);
        var hold = new CompositionHold(checked(++_compositionHoldGeneration), sequence, session, adapter)
        { ExpectsHeldMap = expects };
        _compositionHold = hold;
        BindInertiaWheelSource(sequence, handoff, previous, hold, wheel);
        // A release can start a new generation before the drag's replacement draws.
        var followsDrag = camera is not null && !wheel
            && (release ? previous?.Target?.FollowsDrag == true : _isPanning);
        return hold.Target = new(hold.Generation, basis, new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling(),
            camera is { } requested ? WebMercator.Project(requested.Center) : null, camera?.Zoom)
        { HandoffToken = handoff, FollowsDrag = followsDrag };
    }

    // The hold of the named input, if it is that input's live current hold.
    private PresentationHoldTarget? CurrentInputHoldTarget(ulong input) =>
        _compositionHold is { Target: { } target } hold && hold.Input == input
        && _presentationAdapter is { } adapter && IsCurrentHold(hold, adapter) ? target : null;

    // A frame rendered for the confirmed camera of the current hold, with the
    // same map inputs and surface, may replace the held pixels.
    private PresentationHoldReplacement? HoldReplacementFor(MapSnapshot snapshot, PresentationPosition position) =>
        _compositionHold is { Confirmed: { } confirmed } hold && ReferenceEquals(hold.Session, _compositionSession)
        && SameHoldSnapshot(snapshot, confirmed)
        && position.LogicalSize == new SizeD(confirmed.Viewport.Width, confirmed.Viewport.Height)
        && position.DeviceScale == confirmed.Viewport.DeviceScale
            ? new(hold.Generation, position.Center, position.Zoom)
            : null;

    private static bool SameHoldSnapshot(MapSnapshot snapshot, MapSnapshot confirmed) =>
        ReferenceEquals(snapshot, confirmed)
        || snapshot.IsRunning && snapshot.Camera == confirmed.Camera && snapshot.Viewport == confirmed.Viewport
        && ReferenceEquals(snapshot.Content, confirmed.Content) && ReferenceEquals(snapshot.Overlays, confirmed.Overlays)
        && snapshot.VisibleSourceIds.SequenceEqual(confirmed.VisibleSourceIds);

    // Posted by the compositor when a generation ends there: replaced, dropped,
    // or never held. Resume the ordinary path once the held slot drains.
    private void OnCompositionHoldReleased(long generation)
    {
        if (_compositionHold?.Generation != generation) return;
        if (Volatile.Read(ref _inertiaWheelSource) is { } source && source.Generation == generation)
            ReleaseInertiaWheelSource(source);
        _compositionHold = null;
        if (this.IsAttachedToVisualTree()) RequestAdapterInvalidateSafe();
    }

    // Posted by the adapter on the UI thread for the current input only.
    internal void OnHoldInputResolved(AvaloniaMapPresentationAdapter adapter, ulong sequence, ulong requiredRevision,
        ulong? inheritedOrigin, MapCamera? camera, MapViewport? viewport)
    {
        if (_compositionHold is not { } hold || !IsCurrentHold(hold, adapter) || hold.Input != sequence
            || hold.RequiredRevision is not null) return;
        hold.RequiredRevision = requiredRevision;
        hold.InheritedOrigin = inheritedOrigin;
        hold.InheritedCamera = camera;
        hold.InheritedViewport = viewport;
        // Already applied (the ordinary case): confirm now. Otherwise wait for
        // the successful Apply that reaches this revision.
        if (adapter.LastSuccessfullyAppliedSnapshot is { } applied && applied.Revision >= requiredRevision
            && ReferenceEquals(applied, adapter.SnapshotForTesting))
            ConfirmCompositionHold(hold, applied);
    }

    // No usable result will arrive. A result that already resolved the input wins.
    internal void OnHoldInputUnresolved(AvaloniaMapPresentationAdapter adapter, ulong sequence)
    {
        if (_compositionHold is not { RequiredRevision: null } hold || !IsCurrentHold(hold, adapter)
            || hold.Input != sequence) return;
        hold.ResultUnavailable = true;
        if (hold.AwaitingResult is not null) EndCompositionHold();
    }

    // Called at the end of every successful current Apply, with or without an
    // input origin, so a hold never waits for a snapshot that was merged away.
    internal void OnHoldApplyCompleted(AvaloniaMapPresentationAdapter adapter, MapSnapshot snapshot)
    {
        if (_compositionHold is not { } hold || !IsCurrentHold(hold, adapter)) return;
        // A successful Apply without an input origin (SetCamera and other app
        // changes) ends the hold like any non-input invalidation, so the app's
        // state always reaches the screen. It may briefly show no map.
        if (snapshot.InputOriginSequence is null)
        {
            if (hold.Confirmed is { } confirmed && confirmed.SameMapPosition(snapshot)
                && !ReferenceEquals(confirmed.Overlays, snapshot.Overlays))
            {
                hold.Confirmed = snapshot;
                hold.Resent = false;
                TrySendInertiaWheelPreview(adapter, snapshot, hold.Input);
                TryAdvanceCompositionHold(hold);
                return;
            }
            if (hold.RequiredRevision is { } revision && snapshot.Revision >= revision
                && snapshot.Camera == hold.InheritedCamera && snapshot.Viewport == hold.InheritedViewport
                && hold.Target is { } target && target.Basis.SameMapPreviewInputs(snapshot)
                && !ReferenceEquals(target.Basis.Overlays, snapshot.Overlays))
            {
                ConfirmCompositionHold(hold, snapshot);
                return;
            }
            // The result says whether this is still the input's map. Keep the
            // picture until then; it confirms or ends the hold.
            if (hold.RequiredRevision is null && !hold.ResultUnavailable
                && (hold.AwaitingResult is { } awaiting ? awaiting.SameMapPosition(snapshot)
                    : hold.Target is { } held && held.Basis.SameMapPreviewInputs(snapshot)
                        && !ReferenceEquals(held.Basis.Overlays, snapshot.Overlays)))
            {
                hold.AwaitingResult = snapshot;
                return;
            }
            EndCompositionHold();
            return;
        }
        if (hold.RequiredRevision is not { } required || snapshot.Revision < required
            || ReferenceEquals(hold.Confirmed, snapshot)) return;
        ConfirmCompositionHold(hold, snapshot);
    }

    private void EndCompositionHold()
    {
        _compositionHold = null;
        ReleaseInertiaWheelSource();
        try { SendEmptyCompositionSelection(PresentationInvalidation.Input); }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            _presentationAdapter?.RecordRenderStageFault(error);
        }
        if (this.IsAttachedToVisualTree()) RequestAdapterInvalidateSafe();
    }

    private bool IsCurrentHold(CompositionHold hold, AvaloniaMapPresentationAdapter adapter) =>
        !_disposed && ReferenceEquals(hold, _compositionHold) && ReferenceEquals(hold.Session, _compositionSession)
        && ReferenceEquals(adapter, hold.Adapter) && ReferenceEquals(adapter, _presentationAdapter)
        && adapter.InputSequenceForTesting == hold.Input;

    private void ConfirmCompositionHold(CompositionHold hold, MapSnapshot snapshot)
    {
        if (!snapshot.IsRunning) return;
        var inherited = hold.Confirmed is null
            && (snapshot.InputOriginSequence is { } origin && (origin == hold.Input || origin == hold.InheritedOrigin)
                || snapshot.Camera == hold.InheritedCamera && snapshot.Viewport == hold.InheritedViewport);
        if (!inherited)
        {
            // Not the state this input resolved to: end the hold like a
            // non-input invalidation rather than guess a replacement.
            EndCompositionHold();
            return;
        }
        hold.Confirmed = snapshot;
        TrySendInheritedInertiaWheelPreview(hold, snapshot);
        TryAdvanceCompositionHold(hold);
    }

    // A resolution that does not move the camera may already have its frame
    // accepted and drawn. Resend that existing image once as the replacement;
    // otherwise let the running acquisition finish, or renew a consumed request
    // once. Never rebuild images.
    private void TryAdvanceCompositionHold(CompositionHold hold)
    {
        if (!ReferenceEquals(hold, _compositionHold) || hold.Confirmed is not { } confirmed) return;
        if (!hold.Resent && _presentationRenderDepth == 0 && !_isPanning && !DirectAdapterFramesForTesting
            && HasCompositionPresentationForTesting
            && _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active }
            && _adapterFrameOwner is { } owner && _adapterAcceptedSnapshot is { } accepted
            && SameHoldSnapshot(accepted, confirmed))
        {
            hold.Resent = true;
            try
            {
                if (SendCompositionFrame(owner, accepted)) return;
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                hold.Adapter.RecordRenderStageFault(error);
            }
        }
        if (_frameAcquisition is null && _wheelFrameAcquisition is null && _heldFrameAcquisition is null
            && hold.Adapter.GetAcquisitionRequest() is { } request && request.IsSameFrame(_heldLastRequest)
            && !request.IsSameFrame(hold.Retried))
        {
            hold.Retried = request;
            hold.Adapter.RetryAcquisition(request);
        }
        if (this.IsAttachedToVisualTree()) RequestAdapterInvalidateSafe();
    }

    // The UI must not fall back to a synchronous UI-thread acquisition while a
    // held map is on screen; nothing is held when the compositor has no image.
    // Until the compositor has applied this generation's empty selection, the
    // hold counts as displayed: an unapplied message is not "nothing held".
    private bool IsCompositionHoldDisplayed =>
        _compositionHold is { } hold && ReferenceEquals(hold.Session, _compositionSession)
        && _compositionHandler is { } handler && handler.HoldState is var (applied, held)
        && (applied < hold.Generation ? hold.ExpectsHeldMap : applied == hold.Generation && held);

    internal bool CompositionHoldDisplayedForTesting => IsCompositionHoldDisplayed;

    // A revocable right for an ordinary pan preview: valid while it is the
    // control's current preview (SetPanPreviewImage revokes it).
    private PanPreviewImage? _previewRightOwner;
    private PanPreviewDisplayEligibility? _previewRight;

    private PanPreviewDisplayEligibility PreviewHoldRight(PanPreviewImage preview)
    {
        if (!ReferenceEquals(_previewRightOwner, preview) || _previewRight is null)
        {
            _previewRight?.Invalidate();
            _previewRightOwner = preview;
            _previewRight = new PanPreviewDisplayEligibility();
        }
        return _previewRight;
    }

    private void RevokePreviewHoldRight(PanPreviewImage? next)
    {
        if (ReferenceEquals(next, _previewRightOwner)) return;
        _previewRight?.Invalidate();
        _previewRight = null;
        _previewRightOwner = null;
    }

    private long NextWheelHandoffToken() => _wheelHandoffToken = checked(++_wheelHandoffTokens);
}
