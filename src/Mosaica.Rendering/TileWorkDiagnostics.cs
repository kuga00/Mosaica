using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>One immutable observation of the coordinator's current work.</summary>
internal sealed record TileWorkDiagnosticSnapshot(
    long HandleGeneration,
    IReadOnlyDictionary<TileId, TileWorkDiagnosticItem> Items);

/// <summary>Outcome and pending scheduler phase copied at one gate boundary.</summary>
internal readonly record struct TileWorkDiagnosticItem(
    TileLoadOutcome? Outcome,
    TileWorkPhase? PendingPhase);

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
