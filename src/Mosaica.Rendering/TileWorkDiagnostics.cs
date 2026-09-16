using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>One immutable observation of the coordinator's current work.</summary>
internal sealed record TileWorkDiagnosticSnapshot(
    long HandleGeneration,
    IReadOnlyDictionary<TileId, TileWorkDiagnosticItem> Items)
{
    /// <summary>Number of fetch operations that crossed the Fetching boundary.</summary>
    public long FetchStartCount { get; init; }

    /// <summary>Number of decoder operations that crossed the Decoding boundary.</summary>
    public long DecodeStartCount { get; init; }

    /// <summary>Number of preparer operations that crossed the Preparing boundary.</summary>
    public long PrepareStartCount { get; init; }

    /// <summary>Duplicate canonical coordinates collapsed within submitted inputs.</summary>
    public long InputDuplicateCollapseCount { get; init; }

    /// <summary>Distinct coordinates joined to queued source work at submit linearization.</summary>
    public long QueuedJoinCount { get; init; }

    /// <summary>Distinct coordinates joined to in-flight source work at submit linearization.</summary>
    public long InFlightJoinCount { get; init; }

    /// <summary>Decoded source content requeued for a different preparation identity.</summary>
    public long DecodedReuseCount { get; init; }

    /// <summary>Ready residents inherited by a newly submitted generation.</summary>
    public long ReadyCurrentReuseCount { get; init; }

    /// <summary>Retired residents held by one or more leases or draw pins.</summary>
    public int RetiredProtectedCount { get; init; }

    /// <summary>Current source-work owner count.</summary>
    public int SourceWorkCount { get; init; }

    /// <summary>Current active preparation-claim count.</summary>
    public int PrepareWorkCount { get; init; }

    /// <summary>Current resident prepared-tile count, including protected retired entries.</summary>
    public int ReadyCount { get; init; }

    /// <summary>Current coordinate-to-resident index count.</summary>
    public int ReadyCurrentCount { get; init; }

    /// <summary>Latest coordinator generation at this capture boundary.</summary>
    public long LatestGeneration { get; init; }

    /// <summary>Coordinator lifecycle state at this capture boundary.</summary>
    public TileWorkCoordinatorState CoordinatorState { get; init; }

    // Short aliases keep the snapshot convenient for internal diagnostic consumers
    // without adding another mutable representation of the counters.
    internal long FetchStarts => FetchStartCount;
    internal long DecodeStarts => DecodeStartCount;
    internal long PrepareStarts => PrepareStartCount;
}

/// <summary>Outcome and pending scheduler phase copied at one gate boundary.</summary>
internal readonly record struct TileWorkDiagnosticItem(
    TileLoadOutcome? Outcome,
    TileWorkPhase? PendingPhase)
{
    /// <summary>Prepared identity observed for a Ready resident, when present.</summary>
    public PreparedTileKey? PreparedKey { get; init; }
}

/// <summary>Internal scheduler phase exposed only to the UI diagnostic seam.</summary>
internal enum TileWorkPhase
{
    FetchQueued = 0,
    WaitingFetchPermit,
    Fetching,
    CpuQueued,
    WaitingCpuPermit,
    Decoding,
    Preparing,
    Decoded,
}

/// <summary>Lifecycle state copied from a coordinator at the diagnostic gate.</summary>
internal enum TileWorkCoordinatorState
{
    Running = 0,
    Faulted,
    Disposing,
    Disposed,
}
