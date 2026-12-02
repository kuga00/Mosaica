using Mosaica.Control;

namespace Mosaica.Hosting.Skia;

internal enum HostingInputOriginOutcome
{
    Changed,
    NoOp,
    Rejected,
    Superseded,
}

internal readonly record struct HostingInputOriginResult(
    ulong InputSequence,
    HostingInputOriginOutcome Outcome,
    ulong Revision,
    MapCamera Camera,
    MapViewport Viewport,
    InputRejectionReason RejectionReason = InputRejectionReason.Unspecified);

/// <summary>
/// Narrow bridge from Control's input-origin capability to Hosting-owned value callbacks.
/// Implementations must expose tracking state through a lock-free read.
/// </summary>
internal abstract class HostingInputOriginParticipant : IMapInputOriginCapability
{
    protected abstract bool IsInputOriginTrackingEnabled { get; }

    protected abstract void OnHostingInputOriginResult(HostingInputOriginResult result);

    protected abstract void OnHostingInputOriginCallbackFailure(ulong inputSequence);

    bool IMapInputOriginCapability.IsInputOriginTrackingEnabled => IsInputOriginTrackingEnabled;

    void IMapInputOriginCapability.OnInputOriginResult(MapInputOriginResult result)
    {
        var outcome = result.Outcome switch
        {
            MapInputOriginOutcome.Changed => HostingInputOriginOutcome.Changed,
            MapInputOriginOutcome.NoOp => HostingInputOriginOutcome.NoOp,
            MapInputOriginOutcome.Rejected => HostingInputOriginOutcome.Rejected,
            MapInputOriginOutcome.Superseded => HostingInputOriginOutcome.Superseded,
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };

        OnHostingInputOriginResult(new HostingInputOriginResult(
            result.InputSequence, outcome, result.Revision, result.Camera, result.Viewport, result.RejectionReason));
    }

    void IMapInputOriginCapability.OnInputOriginCallbackFailure(ulong inputSequence) =>
        OnHostingInputOriginCallbackFailure(inputSequence);

    internal static bool TryReadOrigin(MapSnapshot snapshot, out HostingInputOriginResult origin)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.InputOriginSequence is not ulong inputSequence)
        {
            origin = default;
            return false;
        }

        origin = new HostingInputOriginResult(
            inputSequence,
            HostingInputOriginOutcome.Changed,
            snapshot.Revision,
            snapshot.Camera,
            snapshot.Viewport);
        return true;
    }
}
