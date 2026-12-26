using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;

namespace Mosaica.Rendering;

/// <summary>Non-owning status values returned by the coordinator.</summary>
internal enum TileLoadOutcomeKind
{
    Pending = 0,
    Ready,
    NoData,
    TransientFailure,
    PermanentFailure,
    DecodeFailure,
    PrepareFailure,
    Superseded,
    Faulted,
    Disposed,
    NotRequested,
}

/// <summary>A typed, non-owning result for one requested tile.</summary>
internal sealed class TileLoadOutcome
{
    private TileLoadOutcome(
        TileLoadOutcomeKind kind,
        NoDataReason? noDataReason = null,
        FailureInfo? failure = null,
        Exception? exception = null,
        RetryAfterHint? retryAfter = null,
        int? httpStatusCode = null)
    {
        Kind = kind;
        NoDataReason = noDataReason;
        Failure = failure;
        Exception = exception;
        RetryAfter = retryAfter;
        HttpStatusCode = httpStatusCode;
    }

    public TileLoadOutcomeKind Kind { get; }
    public NoDataReason? NoDataReason { get; }
    public FailureInfo? Failure { get; }
    public Exception? Exception { get; }
    public RetryAfterHint? RetryAfter { get; }
    internal int? HttpStatusCode { get; }

    public bool IsTerminal => Kind is not TileLoadOutcomeKind.Pending;

    internal static TileLoadOutcome Pending { get; } = new(TileLoadOutcomeKind.Pending);
    internal static TileLoadOutcome Ready { get; } = new(TileLoadOutcomeKind.Ready);
    internal static TileLoadOutcome Superseded { get; } = new(TileLoadOutcomeKind.Superseded);
    internal static TileLoadOutcome Disposed { get; } = new(TileLoadOutcomeKind.Disposed);
    internal static TileLoadOutcome NotRequested { get; } = new(TileLoadOutcomeKind.NotRequested);

    internal static TileLoadOutcome Faulted(Exception cause) =>
        new(TileLoadOutcomeKind.Faulted, exception: cause);

    internal static TileLoadOutcome NoData(NoDataReason reason) =>
        new(TileLoadOutcomeKind.NoData, noDataReason: reason);

    internal static TileLoadOutcome Transient(FailureInfo failure, RetryAfterHint? retryAfter, int? httpStatusCode = null) =>
        new(TileLoadOutcomeKind.TransientFailure, failure: failure, retryAfter: retryAfter, httpStatusCode: httpStatusCode);

    internal static TileLoadOutcome Permanent(FailureInfo failure, int? httpStatusCode = null) =>
        new(TileLoadOutcomeKind.PermanentFailure, failure: failure, httpStatusCode: httpStatusCode);

    internal static TileLoadOutcome DecodeFailure(Exception exception) =>
        new(
            TileLoadOutcomeKind.DecodeFailure,
            failure: FailureWithoutCancellation("MVT decode failed.", exception),
            exception: exception);

    internal static TileLoadOutcome PrepareFailure(Exception exception) =>
        new(
            TileLoadOutcomeKind.PrepareFailure,
            failure: FailureWithoutCancellation("Tile preparation failed.", exception),
            exception: exception);

    private static FailureInfo FailureWithoutCancellation(string message, Exception exception) =>
        exception is OperationCanceledException
            ? new FailureInfo(message)
            : new FailureInfo(message, exception);
}

/// <summary>Result of the sole lease-issuing path, <c>TryAcquire</c>.</summary>
internal sealed class TileAcquireResult<TPrepared>
    where TPrepared : IPreparedTile
{
    internal TileAcquireResult(TileLoadOutcome outcome, PreparedTileLease<TPrepared>? lease)
    {
        Outcome = outcome;
        Lease = lease;
    }

    public TileLoadOutcome Outcome { get; }
    public TileLoadOutcomeKind Status => Outcome.Kind;
    public PreparedTileLease<TPrepared>? Lease { get; }
    public bool IsReady => Lease is not null;
}

/// <summary>A canonical tile and caller-supplied scheduling rank for a snapshot.</summary>
internal readonly record struct TileSnapshotItem(TilePlacement Placement, int Priority)
{
    public TileSnapshotItem(TileId tile, int priority = 0)
        : this(new TilePlacement(tile, 0), priority)
    {
    }

    public TileId Tile => Placement.Tile;
}

/// <summary>Alias-shaped request type for callers that prefer a load-oriented name.</summary>
internal readonly record struct TileLoadRequest(TilePlacement Placement, int Priority)
{
    public TileLoadRequest(TileId tile, int priority = 0)
        : this(new TilePlacement(tile, 0), priority)
    {
    }

    public TileId Tile => Placement.Tile;

    internal TileSnapshotItem ToSnapshotItem() => new(Placement, Priority);
}

/// <summary>Options for a tile load coordinator.</summary>
internal sealed class TileLoadCoordinatorOptions
{
    public const int DefaultMaxConcurrentFetches = 4;
    public const int DefaultMaxConcurrentDecodePreparesCap = 4;

    public TileLoadCoordinatorOptions(
        int? maxConcurrentFetches = null,
        int? maxConcurrentDecodePrepares = null,
        int? workerCount = null)
    {
        MaxConcurrentFetches = ValidatePositive(
            maxConcurrentFetches ?? DefaultMaxConcurrentFetches,
            nameof(maxConcurrentFetches));

        MaxConcurrentDecodePrepares = maxConcurrentDecodePrepares ??
            Math.Clamp((Environment.ProcessorCount + 1) / 2, 1, DefaultMaxConcurrentDecodePreparesCap);
        if (MaxConcurrentDecodePrepares <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentDecodePrepares),
                MaxConcurrentDecodePrepares,
                "The decode/prepare concurrency must be positive.");
        }

        WorkerCount = ValidatePositive(
            workerCount ?? Math.Max(2, MaxConcurrentFetches + MaxConcurrentDecodePrepares),
            nameof(workerCount));
    }

    public int MaxConcurrentFetches { get; }
    public int MaxConcurrentDecodePrepares { get; }
    public int WorkerCount { get; }

    internal DecodeTileDelegate? Decoder { get; set; }
    // Experimental residency only. Current tiles and retired lease/pin-protected tiles are not counted.
    internal int MaxOffscreenReadyTiles { get; init; }

    private static int ValidatePositive(int value, string parameterName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "The value must be positive.");
        }

        return value;
    }
}

/// <summary>A generation-tagged pull handle returned by <c>SubmitSnapshot</c>.</summary>
internal sealed class TileSnapshotHandle<TPrepared>
    where TPrepared : IPreparedTile
{
    internal TileSnapshotHandle(
        TileLoadCoordinator<TPrepared> owner,
        long generation,
        HandleState<TPrepared> state)
    {
        Owner = owner;
        Generation = generation;
        State = state;
    }

    internal TileLoadCoordinator<TPrepared> Owner { get; }
    internal HandleState<TPrepared> State { get; }

    public long Generation { get; }

    public TileAcquireResult<TPrepared> TryAcquire(TileId tile) => Owner.TryAcquire(this, tile);

    public ValueTask<TileLoadOutcome> WaitForOutcomeAsync(
        TileId tile,
        CancellationToken cancellationToken = default) =>
        Owner.WaitForOutcomeAsync(this, tile, cancellationToken);
}

internal sealed class HandleState<TPrepared>
    where TPrepared : IPreparedTile
{
    internal readonly HashSet<TileId> Desired = new();
    internal readonly Dictionary<TileId, TileLoadOutcome> Outcomes = new();
    internal readonly Dictionary<TileId, TaskCompletionSource<TileLoadOutcome>> Waiters = new();
    internal bool Superseded;
    internal TileLoadOutcome? TerminalState;
}

/// <summary>Custom decoder seam; it is internal so production API stays unchanged.</summary>
internal delegate DecodedVectorTile DecodeTileDelegate(ReadOnlySpan<byte> payload);
