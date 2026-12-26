using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

internal readonly record struct MultiSourceBranchBinding(
    CompositeSourceIdentity Identity,
    IMvtTileSource Source)
{
    /// <summary>
    /// Constructs a hosting binding while keeping the Rendering identity type
    /// behind the Hosting friend boundary.
    /// </summary>
    internal static MultiSourceBranchBinding Create(
        Guid bindingId,
        string sourceId,
        IMvtTileSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new MultiSourceBranchBinding(
            new CompositeSourceIdentity(bindingId, sourceId),
            source);
    }
}

internal sealed record MultiSourceBranchSnapshot(
    CompositeSourceIdentity Identity,
    IMvtTileSource OriginalSource,
    IMvtTileSource StableSource,
    MvtTileSourceDescriptor Descriptor);

internal sealed class CapturedDescriptorTileSource(
    IMvtTileSource inner,
    MvtTileSourceDescriptor descriptor) : IMvtTileSource
{
    internal IMvtTileSource Inner { get; } = inner;
    public MvtTileSourceDescriptor Descriptor { get; } = descriptor;
    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
        Inner.FetchAsync(tile, cancellationToken);
}

internal sealed class SourceTileBranch : IAsyncDisposable
{
    private readonly TileLoadCoordinator<SkiaPreparedTile> _coordinator;
    private readonly SkiaSymbolTilePreparer _preparer;
    private SubmissionSnapshot _submission;
    private int _disposed;

    internal SourceTileBranch(
        MultiSourceBranchSnapshot binding,
        SkiaSymbolTilePreparer preparer,
        TileLoadCoordinatorOptions? options = null, MapRetry? retry = null, Action? recovered = null)
    {
        Binding = binding;
        _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
        _coordinator = new TileLoadCoordinator<SkiaPreparedTile>(binding.StableSource, preparer, options, retry, recovered);
        _submission = new SubmissionSnapshot(this, null, []);
    }

    internal MultiSourceBranchSnapshot Binding { get; }
    internal TileLoadCoordinator<SkiaPreparedTile> Coordinator => _coordinator;
    internal SkiaSymbolTilePreparer Preparer => _preparer;
    internal SubmissionSnapshot CurrentSubmission => Volatile.Read(ref _submission);
    // Read CurrentSubmission when both values must belong to the same submission.
    internal TileSnapshotHandle<SkiaPreparedTile>? Handle => CurrentSubmission.Handle;
    internal IReadOnlyList<TilePlacement> Targets => CurrentSubmission.Targets;

    internal void Submit(ViewportSnapshot viewport, CompiledStyle style)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var targets = TileCoverage.ComputeNorthUp(
                viewport.Camera.CenterWorld,
                viewport.Camera.Zoom,
                viewport.Metrics,
                Binding.Descriptor.Pyramid)
            .ToArray();
        var handle = _coordinator.SubmitSnapshot(targets, style);
        Volatile.Write(ref _submission, new SubmissionSnapshot(this, handle, targets));
    }

    internal BranchCapture Capture()
        => Capture(CurrentSubmission);

    internal BranchCapture Capture(SubmissionSnapshot submission)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateSubmission(submission);
        if (submission.Handle is not { } handle) return new BranchCapture([], [], [], false, true);

        var leases = new List<PreparedTileLease<SkiaPreparedTile>>();
        var items = new List<BranchReadyItem>();
        var outcomes = new List<BranchTileOutcome>();
        var complete = true;
        var hasDrawable = false;
        try
        {
            foreach (var placement in submission.Targets)
            {
                var acquired = _coordinator.TryAcquire(handle, placement.Tile, out var retryRemaining);
                outcomes.Add(new BranchTileOutcome(
                    placement,
                    acquired.Outcome.Kind,
                    acquired.Lease?.Key.ContentRevision,
                    retryRemaining,
                    acquired.Outcome.HttpStatusCode,
                    acquired.Outcome.Failure?.Exception ?? acquired.Outcome.Exception));
                if (!acquired.Outcome.IsTerminal) complete = false;
                if (!acquired.IsReady || acquired.Lease is null) continue;
                using var pin = acquired.Lease.AcquireDrawPin();
                var hasLabels = pin.Raw.PreparedSymbols is { } symbols
                    && (symbols.Labels.Count != 0 || symbols.DeferredSymbols.Count != 0);
                hasDrawable |= pin.Raw.TypedDrawables.Count != 0 || hasLabels;
                leases.Add(acquired.Lease);
                items.Add(new BranchReadyItem(placement, acquired.Lease));
            }

            return new BranchCapture(
                items.ToArray(),
                leases.ToArray(),
                outcomes.ToArray(),
                hasDrawable,
                complete);
        }
        catch
        {
            using var category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                PreparedTileLeaseReleaseCategory.CaptureFailureCleanup);
            for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose();
            throw;
        }
    }

    internal Task<bool> WaitForProgressAsync(CancellationToken cancellationToken)
        => WaitForProgressAsync(CurrentSubmission, cancellationToken);

    internal async Task<bool> WaitForProgressAsync(SubmissionSnapshot submission, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateSubmission(submission);
        var handle = submission.Handle;
        if (handle is null) return false;
        var waits = new List<Task<TileLoadOutcome>>();
        foreach (var tile in submission.Targets.Select(static item => item.Tile).Distinct())
        {
            var acquired = handle.TryAcquire(tile);
            if (acquired.Lease is { } lease)
            {
                using var category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                    PreparedTileLeaseReleaseCategory.BranchProgressProbe);
                lease.Dispose();
            }
            if (!acquired.Outcome.IsTerminal)
            {
                waits.Add(handle.WaitForOutcomeAsync(tile, cancellationToken).AsTask());
            }
        }

        if (waits.Count == 0) return false;
        await Task.WhenAny(waits).ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _coordinator.DisposeAsync().ConfigureAwait(false);
    }

    private void ValidateSubmission(SubmissionSnapshot submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (!ReferenceEquals(submission.Owner, this))
            throw new ArgumentException("The submission belongs to a different branch.", nameof(submission));
    }

    internal sealed class SubmissionSnapshot
    {
        internal SubmissionSnapshot(SourceTileBranch owner, TileSnapshotHandle<SkiaPreparedTile>? handle,
            IEnumerable<TilePlacement> targets)
        {
            Owner = owner;
            Handle = handle;
            Targets = Array.AsReadOnly(targets.ToArray());
        }

        internal SourceTileBranch Owner { get; }
        internal TileSnapshotHandle<SkiaPreparedTile>? Handle { get; }
        internal IReadOnlyList<TilePlacement> Targets { get; }
    }

    internal readonly record struct BranchReadyItem(
        TilePlacement Placement,
        PreparedTileLease<SkiaPreparedTile> Lease);

    internal readonly record struct BranchTileOutcome(
        TilePlacement Placement,
        TileLoadOutcomeKind Outcome,
        TileContentRevision? ContentRevision,
        bool RetryRemaining,
        int? HttpStatusCode,
        Exception? Exception);

    internal sealed record BranchCapture(
        IReadOnlyList<BranchReadyItem> Items,
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> Leases,
        IReadOnlyList<BranchTileOutcome> Outcomes,
        bool HasDrawable,
        bool IsComplete);
}
