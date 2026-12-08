using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.UI.Avalonia;

/// <summary>Reason a current tile placement is or is not visible to the draw plan.</summary>
internal enum TileVisibilityState
{
    /// <summary>The placement was included in a completed draw plan.</summary>
    IncludedInDrawPlan = 0,

    /// <summary>The coordinator reported Ready, but frame observation has not run yet.</summary>
    ReadyAwaitingDrawPlan,

    /// <summary>A frame observed Ready without acquiring a draw lease.</summary>
    ReadyButExcludedFromDrawPlan,

    /// <summary>The coordinator reported a terminal outcome other than Ready.</summary>
    UnavailableOutcome,

    /// <summary>The tile is desired but no coordinator work is registered.</summary>
    PendingNoWork,

    /// <summary>The tile has queued or active coordinator work.</summary>
    PendingInFlight,

    /// <summary>The coverage and coordinator handle disagree.</summary>
    Invariant,
}

/// <summary>Immutable visibility information for one world-copy placement.</summary>
internal sealed class TileVisibilityEntry
{
    internal TileVisibilityEntry(
        TilePlacement placement,
        TileVisibilityState state,
        TileLoadOutcome? outcome,
        DateTimeOffset firstObservedAt,
        string? detail)
    {
        Placement = placement;
        State = state;
        Outcome = outcome;
        FirstObservedAt = firstObservedAt;
        Detail = detail;
    }

    /// <summary>The canonical tile and world-copy wrap being reported.</summary>
    public TilePlacement Placement { get; }

    /// <summary>The current diagnostic classification.</summary>
    public TileVisibilityState State { get; }

    /// <summary>The complete coordinator outcome, when one has been observed.</summary>
    public TileLoadOutcome? Outcome { get; }

    /// <summary>Time at which the current structural state first appeared.</summary>
    public DateTimeOffset FirstObservedAt { get; }

    /// <summary>Additional human-readable context for the classification.</summary>
    public string? Detail { get; }
}

/// <summary>Immutable, current-only snapshot of tile visibility diagnostics.</summary>
internal sealed class TileVisibilitySnapshot
{
    internal TileVisibilitySnapshot(
        long snapshotId,
        long handleGeneration,
        DateTimeOffset capturedAt,
        CameraState? coverageCamera,
        IEnumerable<TileVisibilityEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        SnapshotId = snapshotId;
        HandleGeneration = handleGeneration;
        CapturedAt = capturedAt;
        CoverageCamera = coverageCamera;
        Entries = Array.AsReadOnly(entries.ToArray());
    }

    /// <summary>Monotonically increasing identity of the submitted coverage.</summary>
    public long SnapshotId { get; }

    /// <summary>Coordinator generation associated with this snapshot.</summary>
    public long HandleGeneration { get; }

    /// <summary>Time at which this structural snapshot was published.</summary>
    public DateTimeOffset CapturedAt { get; }

    /// <summary>
    /// Camera from which this snapshot's coverage was computed, or
    /// <see langword="null"/> when the coverage is empty. It is deliberately
    /// not the current camera.
    /// </summary>
    public CameraState? CoverageCamera { get; }

    /// <summary>All current coverage placements in deterministic order.</summary>
    public IReadOnlyList<TileVisibilityEntry> Entries { get; }
}

internal readonly record struct TileVisibilityFrameObservation(
    TilePlacement Placement,
    TileLoadOutcome Outcome,
    bool LeaseAcquired);

internal readonly record struct TileVisibilityNotification(
    long Epoch,
    long Revision,
    TileSnapshotHandle<SkiaPreparedTile>? Handle,
    TileVisibilitySnapshot? Snapshot);

/// <summary>
/// Single reducer for capture, monitor, and frame observations. It owns no
/// threads and is called by MapController while its gate is held.
/// </summary>
internal sealed class TileVisibilityReducer
{
    private readonly List<MutableEntry> _entries = new();
    private long _snapshotId;
    private long _handleGeneration;
    private CameraState? _coverageCamera;

    internal TileVisibilitySnapshot? Snapshot { get; private set; }

    internal void FreshInitialize(
        long snapshotId,
        long handleGeneration,
        IReadOnlyList<TilePlacement> placements,
        DateTimeOffset now,
        CameraState? coverageCamera)
    {
        ArgumentNullException.ThrowIfNull(placements);
        _snapshotId = snapshotId;
        _handleGeneration = handleGeneration;
        _coverageCamera = coverageCamera;
        _entries.Clear();
        foreach (var placement in placements)
        {
            _entries.Add(new MutableEntry(
                placement,
                TileVisibilityState.PendingInFlight,
                outcome: null,
                now,
                detail: null));
        }

        Snapshot = BuildSnapshot(now);
    }

    internal void ReconcileSameContext(
        long snapshotId,
        long handleGeneration,
        IReadOnlyList<TilePlacement> placements,
        TileWorkDiagnosticSnapshot capture,
        DateTimeOffset now,
        CameraState? coverageCamera)
    {
        ArgumentNullException.ThrowIfNull(placements);
        ArgumentNullException.ThrowIfNull(capture);
        _snapshotId = snapshotId;
        _handleGeneration = handleGeneration;
        _coverageCamera = coverageCamera;

        var previous = _entries.ToDictionary(static entry => entry.Placement);
        var reconciled = new List<MutableEntry>(placements.Count);
        foreach (var placement in placements)
        {
            previous.TryGetValue(placement, out var oldEntry);
            if (!capture.Items.TryGetValue(placement.Tile, out var item))
            {
                reconciled.Add(ReconcileEntry(
                    oldEntry,
                    placement,
                    TileVisibilityState.Invariant,
                    outcome: null,
                    detail: "The tile is absent from the coordinator snapshot.",
                    now));
                continue;
            }

            var classification = Classify(item);
            if (classification.Discard)
            {
                reconciled.Add(oldEntry ?? new MutableEntry(
                    placement,
                    TileVisibilityState.PendingInFlight,
                    outcome: null,
                    now,
                    detail: null));
                continue;
            }

            reconciled.Add(ReconcileEntry(
                oldEntry,
                placement,
                classification.State,
                item.Outcome,
                classification.Detail,
                now));
        }

        _entries.Clear();
        _entries.AddRange(reconciled);
        Snapshot = BuildSnapshot(now);
    }

    internal void Clear()
    {
        _entries.Clear();
        _coverageCamera = null;
        Snapshot = null;
    }

    internal bool HasPendingEntries() =>
        _entries.Any(static entry =>
            entry.State is TileVisibilityState.PendingInFlight
                or TileVisibilityState.PendingNoWork);

    internal TileVisibilitySnapshot? ApplyCapture(
        TileWorkDiagnosticSnapshot capture,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var changed = false;
        foreach (var entry in _entries)
        {
            if (!capture.Items.TryGetValue(entry.Placement.Tile, out var item))
            {
                changed |= Set(entry, TileVisibilityState.Invariant, null, "The tile is absent from the coordinator snapshot.", now);
                continue;
            }

            var classification = Classify(item);
            if (classification.Discard)
            {
                continue;
            }

            if (ShouldKeepNonFrameObservation(entry.State, classification.State))
            {
                continue;
            }

            changed |= Set(entry, classification.State, item.Outcome, classification.Detail, now);
        }

        return changed ? BuildSnapshot(now) : null;
    }

    internal TileVisibilitySnapshot? ApplyOutcome(
        TileId tile,
        TileLoadOutcome outcome,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var changed = false;
        foreach (var entry in _entries.Where(entry => entry.Placement.Tile == tile))
        {
            var classification = Classify(new TileWorkDiagnosticItem(outcome, PendingPhase: null));
            if (classification.Discard)
            {
                continue;
            }

            if (ShouldKeepNonFrameObservation(entry.State, classification.State))
            {
                continue;
            }

            changed |= Set(entry, classification.State, outcome, classification.Detail, now);
        }

        return changed ? BuildSnapshot(now) : null;
    }

    internal TileVisibilitySnapshot? ApplyFrame(
        IReadOnlyList<TileVisibilityFrameObservation> observations,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var changed = false;
        foreach (var observation in observations)
        {
            foreach (var entry in _entries.Where(entry => entry.Placement == observation.Placement))
            {
                if (observation.LeaseAcquired)
                {
                    changed |= Set(
                        entry,
                        TileVisibilityState.IncludedInDrawPlan,
                        observation.Outcome,
                        detail: null,
                        now);
                }
                else if (observation.Outcome.Kind == TileLoadOutcomeKind.Ready)
                {
                    changed |= Set(
                        entry,
                        TileVisibilityState.ReadyButExcludedFromDrawPlan,
                        observation.Outcome,
                        "The coordinator reported Ready but no draw lease was acquired.",
                        now);
                }
            }
        }

        return changed ? BuildSnapshot(now) : null;
    }

    private static MutableEntry ReconcileEntry(
        MutableEntry? oldEntry,
        TilePlacement placement,
        TileVisibilityState state,
        TileLoadOutcome? outcome,
        string? detail,
        DateTimeOffset now)
    {
        if (oldEntry is null)
        {
            return new MutableEntry(placement, state, outcome, now, detail);
        }

        if (state == TileVisibilityState.ReadyAwaitingDrawPlan
            && IsDrawRelatedState(oldEntry.State))
        {
            return new MutableEntry(
                placement,
                oldEntry.State,
                oldEntry.Outcome,
                oldEntry.FirstObservedAt,
                oldEntry.Detail);
        }

        if (oldEntry.State == state
            && OutcomeEquals(oldEntry.Outcome, outcome)
            && string.Equals(oldEntry.Detail, detail, StringComparison.Ordinal))
        {
            return new MutableEntry(
                placement,
                oldEntry.State,
                oldEntry.Outcome,
                oldEntry.FirstObservedAt,
                oldEntry.Detail);
        }

        return new MutableEntry(placement, state, outcome, now, detail);
    }

    private static bool IsDrawRelatedState(TileVisibilityState state) =>
        state is
            (TileVisibilityState.IncludedInDrawPlan
                or TileVisibilityState.ReadyButExcludedFromDrawPlan
                or TileVisibilityState.ReadyAwaitingDrawPlan);

    private static bool ShouldKeepNonFrameObservation(
        TileVisibilityState current,
        TileVisibilityState incoming)
    {
        var isPendingOrAwaiting = incoming is
            (TileVisibilityState.PendingInFlight
                or TileVisibilityState.PendingNoWork
                or TileVisibilityState.ReadyAwaitingDrawPlan);
        return isPendingOrAwaiting
            && current is
                (TileVisibilityState.IncludedInDrawPlan
                    or TileVisibilityState.ReadyButExcludedFromDrawPlan
                    or TileVisibilityState.ReadyAwaitingDrawPlan);
    }

    private static (TileVisibilityState State, string? Detail, bool Discard) Classify(
        TileWorkDiagnosticItem item)
    {
        if (item.Outcome is { } outcome)
        {
            return ClassifyOutcome(outcome);
        }

        if (item.PendingPhase is not null)
        {
            return (
                TileVisibilityState.PendingInFlight,
                Detail: null,
                Discard: false);
        }

        return (
            TileVisibilityState.PendingNoWork,
            "No coordinator work is registered for this desired tile.",
            Discard: false);
    }

    private static (TileVisibilityState State, string? Detail, bool Discard) ClassifyOutcome(
        TileLoadOutcome outcome)
    {
        return outcome.Kind switch
        {
            TileLoadOutcomeKind.Ready =>
                (TileVisibilityState.ReadyAwaitingDrawPlan, null, Discard: false),
            TileLoadOutcomeKind.Pending =>
                (TileVisibilityState.PendingInFlight, null, Discard: false),
            TileLoadOutcomeKind.NotRequested =>
                (TileVisibilityState.Invariant, "The coordinator marked the tile as not requested.", Discard: false),
            TileLoadOutcomeKind.Superseded or TileLoadOutcomeKind.Disposed =>
                (TileVisibilityState.Invariant, null, Discard: true),
            _ =>
                (TileVisibilityState.UnavailableOutcome, $"Coordinator outcome: {outcome.Kind}.", Discard: false),
        };
    }

    private static bool Set(
        MutableEntry entry,
        TileVisibilityState state,
        TileLoadOutcome? outcome,
        string? detail,
        DateTimeOffset now)
    {
        if (entry.State == state
            && OutcomeEquals(entry.Outcome, outcome)
            && string.Equals(entry.Detail, detail, StringComparison.Ordinal))
        {
            return false;
        }

        entry.State = state;
        entry.Outcome = outcome;
        entry.Detail = detail;
        entry.FirstObservedAt = now;
        return true;
    }

    private TileVisibilitySnapshot BuildSnapshot(DateTimeOffset capturedAt)
    {
        var entries = _entries
            .OrderBy(static entry => entry.Placement.Tile.Z)
            .ThenBy(static entry => entry.Placement.Tile.X)
            .ThenBy(static entry => entry.Placement.Tile.Y)
            .ThenBy(static entry => entry.Placement.Wrap)
            .Select(static entry => new TileVisibilityEntry(
                entry.Placement,
                entry.State,
                entry.Outcome,
                entry.FirstObservedAt,
                entry.Detail));
        Snapshot = new TileVisibilitySnapshot(
            _snapshotId,
            _handleGeneration,
            capturedAt,
            _coverageCamera,
            entries);
        return Snapshot;
    }

    private static bool OutcomeEquals(TileLoadOutcome? left, TileLoadOutcome? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null
            || left.Kind != right.Kind
            || left.NoDataReason != right.NoDataReason)
        {
            return false;
        }

        if (!FailureEquals(left.Failure, right.Failure)
            || !ExceptionEquals(left.Exception, right.Exception))
        {
            return false;
        }

        return RetryAfterEquals(left.RetryAfter, right.RetryAfter);
    }

    private static bool FailureEquals(FailureInfo? left, FailureInfo? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null
            && right is not null
            && string.Equals(left.Message, right.Message, StringComparison.Ordinal)
            && ExceptionEquals(left.Exception, right.Exception);
    }

    private static bool ExceptionEquals(Exception? left, Exception? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null
            && right is not null
            && left.GetType() == right.GetType()
            && string.Equals(left.Message, right.Message, StringComparison.Ordinal);
    }

    private static bool RetryAfterEquals(RetryAfterHint? left, RetryAfterHint? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null
            && right is not null
            && left.Delta == right.Delta
            && left.Date == right.Date;
    }

    private sealed class MutableEntry
    {
        internal MutableEntry(
            TilePlacement placement,
            TileVisibilityState state,
            TileLoadOutcome? outcome,
            DateTimeOffset firstObservedAt,
            string? detail)
        {
            Placement = placement;
            State = state;
            Outcome = outcome;
            FirstObservedAt = firstObservedAt;
            Detail = detail;
        }

        internal TilePlacement Placement { get; }
        internal TileVisibilityState State { get; set; }
        internal TileLoadOutcome? Outcome { get; set; }
        internal DateTimeOffset FirstObservedAt { get; set; }
        internal string? Detail { get; set; }
    }
}
