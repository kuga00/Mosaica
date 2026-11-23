using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed class TileLoadCoordinatorAcceptanceTests
{
    [Fact]
    public async Task OffscreenReadyPublicationClockFaultReclaimsUnpublishedRawAndResidents()
    {
        var fault = new InvalidOperationException("publication clock");
        var clock = new PublicationFaultClock(fault);
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(source, preparer,
            ResidencyOptions(clock));
        var style = CoordinatorTestSupport.Style();
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0); var c = new TileId(2, 2, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(a), new(b)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, a); await CoordinatorTestSupport.AwaitReadyAsync(first, b);
        var lease = first.TryAcquire(a).Lease!;
        var pin = lease.AcquireDrawPin(); var protectedRaw = pin.Raw;
        try
        {
            coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);
            // Submit's clock succeeds. Only the post-Prepare publication clock throws.
            preparer.PrepareHandler = (sourceId, tile, _, compiled, revision) =>
            {
                clock.Fail = true;
                return new CoordinatorFakePreparedTile(new PreparedTileKey(sourceId, tile, revision,
                    compiled.Revision, RenderBackendKind.Skia));
            };
            var next = coordinator.SubmitSnapshot([new TileSnapshotItem(c)], style);
            var outcome = await next.WaitForOutcomeAsync(c).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TileLoadOutcomeKind.Faulted, outcome.Kind);
            Assert.Same(fault, outcome.Exception);
            Assert.Same(fault, next.TryAcquire(c).Outcome.Exception);
            var unpublished = Assert.Single(preparer.Prepared, raw => raw.Key.Tile == c);
            Assert.Equal(1, unpublished.DisposeCount);
            Assert.Equal(1, Assert.Single(preparer.Prepared, raw => raw.Key.Tile == b).DisposeCount);
            Assert.Equal(0, protectedRaw.DisposeCount);
            lease.Dispose();
            Assert.Equal(0, protectedRaw.DisposeCount);
        }
        finally { lease.Dispose(); pin.Dispose(); }
        Assert.Equal(1, protectedRaw.DisposeCount);
        await coordinator.DisposeAsync();
        Assert.All(preparer.Prepared, raw => Assert.Equal(1, raw.DisposeCount));
    }

    private sealed class PublicationFaultClock(Exception fault) : TimeProvider
    {
        internal volatile bool Fail;
        public override long GetTimestamp() => Fail ? throw fault : 0;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OffscreenReadyReturnsSameRawWithinAbsoluteLifetime(bool holdLease)
    {
        var clock = new ResidencyClock();
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(source, preparer,
            ResidencyOptions(clock));
        var style = CoordinatorTestSupport.Style();
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0); var c = new TileId(2, 2, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(a), new(b)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, a); await CoordinatorTestSupport.AwaitReadyAsync(first, b);
        var oldLease = first.TryAcquire(a).Lease!;
        CoordinatorFakePreparedTile original;
        using (var pin = oldLease.AcquireDrawPin()) original = pin.Raw;
        if (!holdLease) oldLease.Dispose();
        try
        {
            var middle = coordinator.SubmitSnapshot([new TileSnapshotItem(b), new(c)], style);
            await CoordinatorTestSupport.AwaitReadyAsync(middle, c);
            clock.Advance(TimeSpan.FromSeconds(4));
            var returned = coordinator.SubmitSnapshot([new TileSnapshotItem(a), new(b)], style);
            await CoordinatorTestSupport.AwaitReadyAsync(returned, a);
            using var lease = returned.TryAcquire(a).Lease!;
            using var pin = lease.AcquireDrawPin();
            Assert.Same(original, pin.Raw);
            Assert.Equal(original.Key, lease.Key);
            Assert.Equal(3, source.FetchCount); Assert.Equal(3, preparer.PrepareCount);
            Assert.Equal(TileLoadOutcomeKind.Superseded, first.TryAcquire(a).Status);
            Assert.Equal(TileLoadOutcomeKind.NotRequested, returned.TryAcquire(c).Status);
            Assert.Equal(0, original.DisposeCount);
        }
        finally { oldLease.Dispose(); }
        await coordinator.DisposeAsync();
        Assert.All(preparer.Prepared, raw => Assert.Equal(1, raw.DisposeCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OffscreenReadyExpiresAtBoundaryWithoutExtendingOnHit(bool holdPin)
    {
        var clock = new ResidencyClock();
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(source, preparer,
            ResidencyOptions(clock));
        var style = CoordinatorTestSupport.Style(); var a = new TileId(2, 0, 0);
        TileSnapshotHandle<CoordinatorFakePreparedTile> Submit(bool include) => coordinator.SubmitSnapshot(
            include ? [new TileSnapshotItem(a)] : Array.Empty<TileSnapshotItem>(), style);
        var first = Submit(true);
        await CoordinatorTestSupport.AwaitReadyAsync(first, a);
        var oldLease = first.TryAcquire(a).Lease!;
        var oldPin = oldLease.AcquireDrawPin();
        var raw = oldPin.Raw;
        var rawDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        raw.DisposeAction = () => rawDisposed.TrySetResult();
        if (!holdPin) { oldPin.Dispose(); oldLease.Dispose(); }
        try
        {
            Submit(false);
            clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
            var hit = Submit(true);
            await CoordinatorTestSupport.AwaitReadyAsync(hit, a);
            using (var lease = hit.TryAcquire(a).Lease!)
            using (var pin = lease.AcquireDrawPin()) Assert.Same(raw, pin.Raw);
            Assert.Equal(1, source.FetchCount);
            Submit(false);
            clock.Advance(TimeSpan.FromTicks(1));
            var miss = Submit(true);
            await CoordinatorTestSupport.AwaitReadyAsync(miss, a);
            using var newLease = miss.TryAcquire(a).Lease!;
            using var newPin = newLease.AcquireDrawPin();
            Assert.NotSame(raw, newPin.Raw);
            Assert.NotEqual(raw.Key.ContentRevision, newPin.Raw.Key.ContentRevision);
            Assert.Equal(2, source.FetchCount); Assert.Equal(2, preparer.PrepareCount);
            if (!holdPin) await rawDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(holdPin ? 0 : 1, raw.DisposeCount);
            Assert.Equal(TileLoadOutcomeKind.Superseded, first.TryAcquire(a).Status);
        }
        finally { oldLease.Dispose(); oldPin.Dispose(); }
        Assert.Equal(1, raw.DisposeCount);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task OffscreenReadyCapacityAndStyleChangeRetireDeterministically(int capacity, bool styleChange)
    {
        var clock = new ResidencyClock();
        var source = new CoordinatorFakeSource(); var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(source, preparer,
            ResidencyOptions(clock, capacity));
        var style = CoordinatorTestSupport.Style();
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(a), new(b)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, a); await CoordinatorTestSupport.AwaitReadyAsync(first, b);
        CoordinatorFakePreparedTile Raw(TileId tile)
        {
            using var lease = first.TryAcquire(tile).Lease!; using var pin = lease.AcquireDrawPin(); return pin.Raw;
        }
        var oldA = Raw(a); var oldB = Raw(b);
        var aDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldA.DisposeAction = () => aDisposed.TrySetResult();
        oldB.DisposeAction = () => bDisposed.TrySetResult();
        coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);
        if (capacity < 2) await aDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (capacity == 0) await bDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(capacity < 2 ? 1 : 0, oldA.DisposeCount);
        Assert.Equal(capacity == 0 ? 1 : 0, oldB.DisposeCount);
        if (styleChange)
        {
            // Style replacement must retire offscreen entries even when no tiles are current.
            coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), CoordinatorTestSupport.Style());
            await Task.WhenAll(aDisposed.Task, bDisposed.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, oldA.DisposeCount); Assert.Equal(1, oldB.DisposeCount);
        }
        await coordinator.DisposeAsync();
        Assert.Equal(1, oldA.DisposeCount); Assert.Equal(1, oldB.DisposeCount);
    }

    private static TileLoadCoordinatorOptions ResidencyOptions(TimeProvider clock, int capacity = 2) => new(1, 1, 2)
    {
        Decoder = static _ => new DecodedVectorTile([]),
        MaxOffscreenReadyTiles = capacity, OffscreenReadyLifetime = TimeSpan.FromSeconds(5), ReadyTimeProvider = clock
    };

    [Fact]
    public async Task OffscreenReadyFaultRetiresResidentsButProtectsLivePin()
    {
        var source = new CoordinatorFakeSource(); var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(source, preparer,
            ResidencyOptions(new ResidencyClock()));
        var style = CoordinatorTestSupport.Style(); var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(a)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, a);
        var lease = first.TryAcquire(a).Lease!;
        var pin = lease.AcquireDrawPin(); var raw = pin.Raw;
        try
        {
            coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);
            // A preparer exception is a per-tile PrepareFailure, not a coordinator fault.
            // Returning an invalid key exercises the actual existing FaultLocked path.
            preparer.PrepareHandler = (sourceId, tile, _, compiled, revision) =>
                new CoordinatorFakePreparedTile(new PreparedTileKey(sourceId, tile, revision,
                    compiled.Revision + 1, RenderBackendKind.Skia));
            var next = coordinator.SubmitSnapshot([new TileSnapshotItem(b)], style);
            Assert.Equal(TileLoadOutcomeKind.Faulted,
                (await next.WaitForOutcomeAsync(b).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Kind);
            Assert.Equal(0, raw.DisposeCount);
            lease.Dispose();
            Assert.Equal(0, raw.DisposeCount);
        }
        finally { lease.Dispose(); pin.Dispose(); }
        Assert.Equal(1, raw.DisposeCount);
    }

    private sealed class ResidencyClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
    }

    [Theory]
    [InlineData(false, TileLoadOutcomeKind.TransientFailure)]
    [InlineData(true, TileLoadOutcomeKind.PermanentFailure)]
    public async Task FetchFailureKindsBecomeTypedOutcomes(
        bool permanent,
        TileLoadOutcomeKind expected)
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                permanent
                    ? MvtFetchResult.FromPermanentFailure(tile, new FailureInfo("permanent"))
                    : MvtFetchResult.FromTransientFailure(tile, new FailureInfo("transient"))),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        Assert.Equal(expected, (await handle.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task SameContentResubmitPromotesReadyWithoutRepeatingWork()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(2, 1, 1);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);

        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.PrepareCount);
    }

    [Fact]
    public async Task StyleChangeAfterReadyFetchesAndDecodesAgain()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(2, 1, 1);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        Assert.Equal(2, source.FetchCount);
        Assert.Equal(2, preparer.PrepareCount);
    }

    [Fact]
    public async Task StyleChangeDuringPrepareReusesDecodedAndStartsNewPrepare()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstEntered.SetResult();
                releaseFirst.Task.GetAwaiter().GetResult();
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(cpu: 2));
        var tile = new TileId(2, 1, 1);
        var firstStyle = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], firstStyle);
        await firstEntered.Task;

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        releaseFirst.SetResult();

        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.MaxActivePrepare);
        Assert.Equal(2, preparer.PrepareCount);
    }

    [Fact]
    public async Task WrappedPlacementsCollapseToOneCanonicalWork()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            preparer, source, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(3, 2, 3);
        var handle = coordinator.SubmitSnapshot(
            [
                new TileSnapshotItem(new TilePlacement(tile, -1), 2),
                new TileSnapshotItem(new TilePlacement(tile, 0), 1),
                new TileSnapshotItem(new TilePlacement(tile, 1), 4),
            ],
            CoordinatorTestSupport.Style());

        await CoordinatorTestSupport.AwaitReadyAsync(handle, tile);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.PrepareCount);
    }

    [Fact]
    public async Task FailureOutcomeDoesNotStopOtherTiles()
    {
        var source = new CoordinatorFakeSource();
        source.FetchHandler = (tile, _) =>
            tile.X == 0
                ? new ValueTask<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound))
                : new ValueTask<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var missing = new TileId(2, 0, 0);
        var present = new TileId(2, 1, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(missing), new TileSnapshotItem(present)],
            CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.NoData, (await handle.WaitForOutcomeAsync(missing)).Kind);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(present)).Kind);
    }

    [Fact]
    public async Task DecodeFailureIsTileLocal()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var options = CoordinatorTestSupport.DecoderOptions();
        options.Decoder = static _ => throw new MvtDecodeException(
            MvtDecodeStage.Wire,
            "bad test tile");
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, options);
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.DecodeFailure, (await handle.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(0, preparer.PrepareCount);
    }

    [Fact]
    public async Task PrepareFailureIsPublishedAndCanBeRetriedByNextSnapshot()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var fail = true;
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (fail) throw new InvalidOperationException("first prepare");
            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.PrepareFailure, (await first.WaitForOutcomeAsync(tile)).Kind);

        fail = false;
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(2, source.FetchCount);
    }

    [Fact]
    public async Task KeyMismatchFaultsCoordinatorAndDisposesMismatchedRaw()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var mismatched = new CoordinatorFakePreparedTile(default);
        preparer.PrepareHandler = (_, tile, _, style, revision) =>
        {
            mismatched = new CoordinatorFakePreparedTile(new PreparedTileKey(
                "wrong", tile, revision, style.Revision, RenderBackendKind.Skia));
            return mismatched;
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.Faulted, (await handle.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(1, mismatched.DisposeCount);
    }

    [Fact]
    public async Task SupersededHandleCannotAcquireButExistingLeaseSurvives()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var lease = first.TryAcquire(tile).Lease!;

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.Superseded, first.TryAcquire(tile).Status);
        Assert.NotNull(lease);
        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        lease.Dispose();
    }

    [Fact]
    public async Task RetiredResidentWaitsForLeaseBeforeDispose()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var oldLease = first.TryAcquire(tile).Lease!;
        var oldPrepared = preparer.Prepared[0];

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        Assert.Equal(0, oldPrepared.DisposeCount);
        oldLease.Dispose();
        Assert.Equal(1, oldPrepared.DisposeCount);
    }

    [Fact]
    public async Task NonMembershipReturnsNotRequested()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var requested = new TileId(1, 0, 0);
        var other = new TileId(1, 1, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(requested)], CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.NotRequested, handle.TryAcquire(other).Status);
        Assert.Equal(TileLoadOutcomeKind.NotRequested, (await handle.WaitForOutcomeAsync(other)).Kind);
    }

    [Fact]
    public async Task WaitForOutcomeDoesNotIssueLease()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        var status = await handle.WaitForOutcomeAsync(tile);

        Assert.Equal(TileLoadOutcomeKind.Ready, status.Kind);
        Assert.True(handle.TryAcquire(tile).IsReady);
    }

    [Fact]
    public async Task DisposeAsyncIsIdempotentAndTryAcquireThenThrows()
    {
        var source = new CoordinatorFakeSource();
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(handle, tile);

        await Task.WhenAll(coordinator.DisposeAsync().AsTask(), coordinator.DisposeAsync().AsTask());

        Assert.Throws<ObjectDisposedException>(() => handle.TryAcquire(tile));
    }

    [Fact]
    public async Task HungFetchDoesNotBlockShutdown()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<MvtFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (_, _) =>
            {
                entered.SetResult();
                return await never.Task;
            },
        };
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        _ = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;

        var shutdown = coordinator.DisposeAsync().AsTask();
        var completed = await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(shutdown, completed);
        await shutdown;
    }

    [Fact]
    public async Task CompletedFetchesReleaseLifetimeCancellationRegistrations()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            CoordinatorTestSupport.DecoderOptions(fetch: 4, cpu: 2, workers: 6));
        await Task.Delay(10);
        var baselineRegistrations = CountLifetimeCancellationRegistrations(coordinator);

        var items = Enumerable.Range(0, 128)
            .Select(index => new TileSnapshotItem(new TileId(8, index, 0)))
            .ToArray();
        var handle = coordinator.SubmitSnapshot(items, CoordinatorTestSupport.Style());
        var outcomes = await Task.WhenAll(items.Select(item => handle.WaitForOutcomeAsync(item.Tile).AsTask()));

        Assert.All(outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind));
        Assert.Equal(128, source.FetchCount);
        await WaitForLifetimeCancellationRegistrationsAsync(coordinator, baselineRegistrations);
    }

    [Fact]
    public async Task PriorityOrdersQueuedWorkDeterministically()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, new TileLoadCoordinatorOptions(1, 1, 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var low = new TileId(1, 1, 0);
        var high = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(low, 20), new TileSnapshotItem(high, 1)],
            CoordinatorTestSupport.Style());

        await handle.WaitForOutcomeAsync(low);
        await handle.WaitForOutcomeAsync(high);
        Assert.Equal(high, source.FetchedTiles[0]);
    }

    [Fact]
    public async Task CpuConcurrencyNeverExceedsConfiguredPermit()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, new TileLoadCoordinatorOptions(4, 2, 8)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var tiles = Enumerable.Range(0, 6).Select(i => new TileSnapshotItem(new TileId(3, i, 0))).ToArray();
        var handle = coordinator.SubmitSnapshot(tiles, CoordinatorTestSupport.Style());
        await entered.Task;
        await Task.Delay(20);
        Assert.InRange(preparer.MaxActivePrepare, 1, 2);
        release.SetResult();
        foreach (var item in tiles)
        {
            await handle.WaitForOutcomeAsync(item.Tile);
        }
    }

    [Fact]
    public async Task StableGenerationCompletesEveryDesiredTile()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(fetch: 2, cpu: 2, workers: 6));
        var tiles = Enumerable.Range(0, 10).Select(i => new TileSnapshotItem(new TileId(4, i, 0))).ToArray();
        var handle = coordinator.SubmitSnapshot(tiles, CoordinatorTestSupport.Style());

        var outcomes = await Task.WhenAll(tiles.Select(item => handle.WaitForOutcomeAsync(item.Tile).AsTask()));

        Assert.All(outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind));
    }

    [Fact]
    public async Task FetchPermitIsReleasedBeforeCpuPrepareCompletes()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (tile.X == 0)
            {
                firstEntered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var first = new TileId(2, 0, 0);
        var second = new TileId(2, 1, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(first), new TileSnapshotItem(second)],
            CoordinatorTestSupport.Style());
        await firstEntered.Task;
        await Task.Delay(30);
        Assert.Equal(2, source.FetchCount);
        release.SetResult();
        await handle.WaitForOutcomeAsync(first);
        await handle.WaitForOutcomeAsync(second);
    }

    [Fact]
    public async Task StaleAfterDecodeDoesNotStartPrepare()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var decodedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDecoderReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CoordinatorTestSupport.DecoderOptions(cpu: 1, workers: 2);
        options.Decoder = _ =>
        {
            var decoded = new DecodedVectorTile([]);
            // The decoded value is complete; hold the delegate return so the
            // replacement snapshot linearizes before the CPU stage can prepare.
            decodedReady.SetResult();
            allowDecoderReturn.Task.GetAwaiter().GetResult();
            return decoded;
        };

        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            options);
        var tile = new TileId(2, 1, 1);
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            CoordinatorTestSupport.Style());
        await decodedReady.Task;

        _ = coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(),
            CoordinatorTestSupport.Style());
        allowDecoderReturn.SetResult();

        Assert.Equal(TileLoadOutcomeKind.Superseded, (await first.WaitForOutcomeAsync(tile)).Kind);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (coordinator.SourceWorkCount != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(0, preparer.PrepareCount);
        Assert.Equal(0, coordinator.SourceWorkCount);
    }

    [Fact]
    public async Task StalePrepareExceptionDoesNotFailNewStyle()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("stale");
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(cpu: 2));
        var tile = new TileId(1, 0, 0);
        _ = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        release.SetResult();

        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task QueuedTileRemovedByNewSnapshotIsNeverFetched()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.FetchHandler = async (tile, _) =>
        {
            if (tile.X == 0)
            {
                firstEntered.SetResult();
                await release.Task;
            }

            return MvtFetchResult.FromData(tile, [1]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var old = new TileId(2, 0, 0);
        var dropped = new TileId(2, 1, 0);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(old)],
            style);
        await firstEntered.Task;

        var withDropped = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(old), new TileSnapshotItem(dropped)],
            style);

        var waitingDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        TileWorkPhase? observedPhase = null;
        while (true)
        {
            var capture = coordinator.CaptureWorkDiagnostics(withDropped);
            if (capture?.Items.TryGetValue(dropped, out var droppedItem) == true)
            {
                observedPhase = droppedItem.PendingPhase;
                if (observedPhase == TileWorkPhase.WaitingFetchPermit)
                {
                    break;
                }
            }

            if (DateTime.UtcNow >= waitingDeadline)
            {
                Assert.Fail($"The dropped tile never reached WaitingFetchPermit before replacement (phase: {observedPhase}).");
            }

            await Task.Delay(10);
        }

        var current = coordinator.SubmitSnapshot([new TileSnapshotItem(old)], style);
        release.SetResult();
        await current.WaitForOutcomeAsync(old);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (coordinator.SourceWorkCount != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(0, coordinator.SourceWorkCount);
        Assert.DoesNotContain(dropped, source.FetchedTiles);
    }

    [Fact]
    public async Task TerminalCleanupLeavesCoordinationDictionariesEmpty()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        await coordinator.DisposeAsync();

        Assert.Equal(0, coordinator.SourceWorkCount);
        Assert.Equal(0, coordinator.PrepareWorkCount);
    }

    [Fact]
    public async Task CallerCancellationDoesNotRetainSharedWaiter()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (tile, _) =>
            {
                entered.SetResult();
                await release.Task;
                return MvtFetchResult.FromData(tile, [1]);
            },
        };
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        using var thirdCancellation = new CancellationTokenSource();
        var firstWait = handle.WaitForOutcomeAsync(tile, firstCancellation.Token).AsTask();
        var secondWait = handle.WaitForOutcomeAsync(tile, secondCancellation.Token).AsTask();
        var thirdWait = handle.WaitForOutcomeAsync(tile, thirdCancellation.Token).AsTask();
        Assert.Single(handle.State.Waiters);

        firstCancellation.Cancel();
        secondCancellation.Cancel();
        thirdCancellation.Cancel();
        await Task.Delay(10);
        Assert.True(firstWait.IsCanceled);
        Assert.True(secondWait.IsCanceled);
        Assert.True(thirdWait.IsCanceled);
        Assert.Single(handle.State.Waiters);

        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await firstWait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await secondWait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await thirdWait);

        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        Assert.Empty(handle.State.Waiters);
    }

    [Fact]
    public async Task ConcurrentSubmitsProduceUniqueMonotonicGenerations()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();
        var handles = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
            coordinator.SubmitSnapshot([new TileSnapshotItem(new TileId(1, 0, 0))], style))));
        var generations = handles.Select(handle => handle.Generation).OrderBy(value => value).ToArray();

        Assert.Equal(32, generations.Distinct().Count());
        Assert.Equal(generations, Enumerable.Range(1, 32).Select(value => (long)value));
    }

    [Fact]
    public async Task SixtyFourDuplicateRequestsStillDecodeAndPrepareOnce()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(fetch: 4, cpu: 4, workers: 16));
        var tile = new TileId(3, 1, 2);
        var items = Enumerable.Range(0, 64)
            .Select(index => new TileSnapshotItem(new TilePlacement(tile, index - 32), index))
            .ToArray();
        var handle = coordinator.SubmitSnapshot(items, CoordinatorTestSupport.Style());

        await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.PrepareCount);
    }

    [Fact]
    public async Task ManyNoDataItemsDoNotKillWorkerPool()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                MvtFetchResult.FromNoData(tile, NoDataReason.Empty)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions(fetch: 2, cpu: 1, workers: 2));
        var items = Enumerable.Range(0, 12).Select(index => new TileSnapshotItem(new TileId(4, index, 0))).ToArray();
        var handle = coordinator.SubmitSnapshot(items, CoordinatorTestSupport.Style());

        var outcomes = await Task.WhenAll(items.Select(item => handle.WaitForOutcomeAsync(item.Tile).AsTask()));

        Assert.All(outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.NoData, outcome.Kind));
    }

    [Fact]
    public async Task DisposeAndFaultKeepNativeDisposeOutsideGate()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        var prepared = preparer.Prepared.Single();
        prepared.DisposeAction = () => _ = coordinator.SourceWorkCount;
        await coordinator.DisposeAsync();

        Assert.Equal(1, prepared.DisposeCount);
    }

    [Fact]
    public async Task HandleWaitReportsSupersededAndDisposed()
    {
        var source = new CoordinatorFakeSource();
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        var second = coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(),
            CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.Superseded, (await first.WaitForOutcomeAsync(tile)).Kind);
        await coordinator.DisposeAsync();
        Assert.Equal(TileLoadOutcomeKind.Disposed, (await second.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task FaultedHandleWaitCompletesWithCause()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer
        {
            PrepareHandler = (sourceId, tile, _, style, revision) =>
                new CoordinatorFakePreparedTile(new PreparedTileKey(
                    "wrong", tile, revision, style.Revision, RenderBackendKind.Skia)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        var outcome = await handle.WaitForOutcomeAsync(tile);

        Assert.Equal(TileLoadOutcomeKind.Faulted, outcome.Kind);
        Assert.NotNull(outcome.Exception);
    }

    [Fact]
    public async Task WorkerFaultDuringDisposeStillCleansReadyAndTransitionsDisposed()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var decoderCalls = 0;
        var workerFaulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CoordinatorTestSupport.DecoderOptions();
        options.Decoder = _ =>
        {
            if (Interlocked.Increment(ref decoderCalls) == 2)
            {
                workerFaulted.SetResult();
                throw new OutOfMemoryException("intentional worker fault");
            }

            return new DecodedVectorTile([]);
        };

        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            options);
        var firstTile = new TileId(2, 0, 0);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(firstTile)],
            style);
        await first.WaitForOutcomeAsync(firstTile);
        var prepared = preparer.Prepared.Single();

        var secondTile = new TileId(2, 1, 0);
        var second = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(firstTile), new TileSnapshotItem(secondTile)],
            style);
        await workerFaulted.Task;

        await Assert.ThrowsAsync<OutOfMemoryException>(
            () => coordinator.DisposeAsync().AsTask());

        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(0, coordinator.SourceWorkCount);
        Assert.Equal(0, coordinator.PrepareWorkCount);
        Assert.Equal(1, coordinator.ShutdownCoreStarts);
        Assert.Equal(
            TileLoadOutcomeKind.Disposed,
            (await second.WaitForOutcomeAsync(secondTile)).Kind);
        Assert.Throws<ObjectDisposedException>(() => second.TryAcquire(secondTile));
    }

    [Fact]
    public async Task DisposeCoreStartsExactlyOnceForSixtyFourCallers()
    {
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());

        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => coordinator.DisposeAsync().AsTask()));

        Assert.Equal(1, coordinator.ShutdownCoreStarts);
    }

    [Fact]
    public void LeasePublicSurfaceDoesNotExposeRawPreparedTile()
    {
        var members = typeof(PreparedTileLease<CoordinatorFakePreparedTile>)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .OfType<System.Reflection.PropertyInfo>()
            .Select(property => property.PropertyType)
            .ToArray();

        Assert.DoesNotContain(members, type => type == typeof(CoordinatorFakePreparedTile));
    }

    [Fact]
    public async Task A8_DiagnosticSurfaceRemainsInternalAndSnapshotItemsAreReadOnly()
    {
        Assert.False(typeof(TileWorkDiagnosticSnapshot).IsPublic);
        Assert.False(typeof(TileWorkDiagnosticItem).IsPublic);
        Assert.False(typeof(TileWorkPhase).IsPublic);
        Assert.False(typeof(TileWorkCoordinatorState).IsPublic);

        var publicMembers = typeof(TileLoadCoordinator<CoordinatorFakePreparedTile>)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(static member => member.Name)
            .ToArray();
        Assert.DoesNotContain("CaptureWorkDiagnostics", publicMembers);
        Assert.DoesNotContain(publicMembers, static name => name.Contains("Diagnostic", StringComparison.Ordinal));
        Assert.NotNull(typeof(TileWorkDiagnosticSnapshot).GetProperty(nameof(TileWorkDiagnosticSnapshot.Items)));

        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(),
            new CoordinatorFakePreparer(),
            CoordinatorTestSupport.DecoderOptions());
        var handle = coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(),
            CoordinatorTestSupport.Style());
        var snapshot = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(snapshot);
        var dictionary = Assert.IsAssignableFrom<
            System.Collections.Generic.IDictionary<TileId, TileWorkDiagnosticItem>>(snapshot!.Items);
        Assert.Throws<NotSupportedException>(() => dictionary.Add(
            new TileId(1, 0, 0),
            new TileWorkDiagnosticItem(null, null)));
    }

    [Fact]
    public async Task ReadyLeaseCanBeAcquiredTwiceAndDisposedIndependently()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        var first = handle.TryAcquire(tile).Lease!;
        var second = handle.TryAcquire(tile).Lease!;
        var prepared = preparer.Prepared.Single();
        first.Dispose();
        Assert.Equal(0, prepared.DisposeCount);
        var third = handle.TryAcquire(tile).Lease!;
        Assert.Equal(TileLoadOutcomeKind.Ready, third.Key == prepared.Key
            ? TileLoadOutcomeKind.Ready
            : TileLoadOutcomeKind.Pending);
        third.Dispose();
        second.Dispose();
        await coordinator.DisposeAsync();
        Assert.Equal(1, prepared.DisposeCount);
    }

    [Fact]
    public async Task PendingTryAcquireHasNoLeaseUntilReady()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (tile, _) =>
            {
                entered.SetResult();
                await release.Task;
                return MvtFetchResult.FromData(tile, [1]);
            },
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;
        Assert.False(handle.TryAcquire(tile).IsReady);
        release.SetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task PreparedKeyContainsSourceTileContentStyleAndBackend()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(2, 1, 1);
        var style = CoordinatorTestSupport.Style();
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await handle.WaitForOutcomeAsync(tile);
        var key = handle.TryAcquire(tile).Lease!.Key;
        Assert.Equal("s", key.SourceId);
        Assert.Equal(tile, key.Tile);
        Assert.Equal(style.Revision, key.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, key.BackendKind);
        Assert.Equal(1, key.ContentRevision.Value);
    }

    [Fact]
    public async Task GenerationStartsAtOne()
    {
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var handle = coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(),
            CoordinatorTestSupport.Style());
        Assert.Equal(1, handle.Generation);
    }

    [Fact]
    public async Task NoDataDoesNotCallDecoderOrPreparer()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                MvtFetchResult.FromNoData(tile, NoDataReason.OutOfZoomRange)),
        };
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.NoData, (await handle.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(0, preparer.PrepareCount);
    }

    [Fact]
    public async Task SourceExceptionIsTransientFailure()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (_, _) => throw new InvalidOperationException("network"),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        var outcome = await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(TileLoadOutcomeKind.TransientFailure, outcome.Kind);
        Assert.NotNull(outcome.Failure);
    }

    [Fact]
    public async Task MismatchedSourceResultFaultsInsteadOfPublishingWrongTile()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                MvtFetchResult.FromData(new TileId(tile.Z, tile.X + 1, tile.Y), [1])),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.Faulted, (await handle.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task StalePreparedRawIsDisposedExactlyOnce()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CoordinatorFakePreparedTile? stale = null;
        var count = 0;
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (Interlocked.Increment(ref count) == 1)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
                stale = new CoordinatorFakePreparedTile(new PreparedTileKey(
                    sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
                return stale;
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(cpu: 2));
        var tile = new TileId(1, 0, 0);
        _ = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        release.SetResult();
        await second.WaitForOutcomeAsync(tile);
        Assert.Equal(1, stale!.DisposeCount);
    }

    [Fact]
    public async Task RetiredOldIndexCannotEraseNewCurrentIndex()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var old = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await old.WaitForOutcomeAsync(tile);
        var oldLease = old.TryAcquire(tile).Lease!;
        var newer = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await newer.WaitForOutcomeAsync(tile);
        oldLease.Dispose();
        var newLease = newer.TryAcquire(tile).Lease;
        Assert.NotNull(newLease);
        newLease!.Dispose();
    }

    [Fact]
    public async Task ReadyOutcomeIsStatusOnlyUntilTryAcquire()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        var outcome = await handle.WaitForOutcomeAsync(tile);
        var lease = handle.TryAcquire(tile).Lease!;
        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        Assert.NotNull(lease);
        lease.Dispose();
    }

    [Fact]
    public async Task DisposedHandleWaitCompletesWithoutThrowing()
    {
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await coordinator.DisposeAsync();
        Assert.Equal(TileLoadOutcomeKind.Disposed, (await handle.WaitForOutcomeAsync(tile)).Kind);
    }

    [Fact]
    public async Task SubmitAfterDisposeThrowsObjectDisposed()
    {
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        await coordinator.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(), CoordinatorTestSupport.Style()));
    }

    [Fact]
    public async Task SubmitAfterFaultThrowsWithCause()
    {
        var preparer = new CoordinatorFakePreparer
        {
            PrepareHandler = (sourceId, tile, _, style, revision) =>
                new CoordinatorFakePreparedTile(new PreparedTileKey(
                    "bad", tile, revision, style.Revision, RenderBackendKind.Skia)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        var exception = Assert.Throws<InvalidOperationException>(() => coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(), CoordinatorTestSupport.Style()));
        Assert.NotNull(exception.InnerException);
    }

    [Fact]
    public void OptionsRejectNonPositiveLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileLoadCoordinatorOptions(0, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileLoadCoordinatorOptions(1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileLoadCoordinatorOptions(1, 1, 0));
    }

    [Fact]
    public async Task SameTileWithLowerPriorityWinsDuplicateAggregation()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, new TileLoadCoordinatorOptions(1, 1, 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var first = new TileId(1, 1, 0);
        var second = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(first, 10), new TileSnapshotItem(second, 20), new TileSnapshotItem(first, 1)],
            CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(first);
        await handle.WaitForOutcomeAsync(second);
        Assert.Equal(first, source.FetchedTiles[0]);
    }

    [Fact]
    public async Task ContentRevisionIncrementsOnlyForAcceptedData()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                tile.X == 0
                    ? MvtFetchResult.FromNoData(tile, NoDataReason.Empty)
                    : MvtFetchResult.FromData(tile, [1])),
        };
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var missing = new TileId(1, 0, 0);
        var present = new TileId(1, 1, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(missing), new TileSnapshotItem(present)],
            CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(missing);
        await handle.WaitForOutcomeAsync(present);
        Assert.Equal(1, preparer.Prepared.Single().Key.ContentRevision.Value);
    }

    [Fact]
    public async Task FetchCancellationDuringShutdownIsCleanupNotFailure()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new OperationCanceledException(token);
            },
        };
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        _ = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await coordinator.DisposeAsync();
        Assert.Equal(0, coordinator.SourceWorkCount);
    }

    [Fact]
    public async Task DecoderSeamReceivesPayloadWithoutPublicMvtApiChange()
    {
        ReadOnlyMemory<byte> observed = default;
        var options = CoordinatorTestSupport.DecoderOptions();
        options.Decoder = payload =>
        {
            observed = payload.ToArray();
            return new Mosaica.Core.Mvt.DecodedVectorTile([]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), new CoordinatorFakePreparer(), options);
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(new byte[] { 1 }, observed.ToArray());
    }

    [Fact]
    public async Task OldHandleWaiterCompletesWhenSuperseded()
    {
        var source = new CoordinatorFakeSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.FetchHandler = async (tile, _) =>
        {
            entered.SetResult();
            await release.Task;
            return MvtFetchResult.FromData(tile, [1]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await entered.Task;
        var waiting = first.WaitForOutcomeAsync(tile).AsTask();
        _ = coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), CoordinatorTestSupport.Style());
        Assert.Equal(TileLoadOutcomeKind.Superseded, (await waiting).Kind);
        release.SetResult();
    }

    [Fact]
    public async Task LeaseDisposeIsIdempotent()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        var lease = handle.TryAcquire(tile).Lease!;
        var prepared = preparer.Prepared.Single();
        lease.Dispose();
        lease.Dispose();
        await coordinator.DisposeAsync();
        Assert.Equal(1, prepared.DisposeCount);
    }

    [Fact]
    public async Task CoordinatorUsesSourceDescriptorIdInKey()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(source.Descriptor.Id, handle.TryAcquire(tile).Lease!.Key.SourceId);
    }

    [Fact]
    public async Task ActivePrepareIsSingleFlightPerCoordinate()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions(cpu: 4, workers: 8));
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            Enumerable.Range(0, 12).Select(index =>
                new TileSnapshotItem(new TilePlacement(tile, index), index)),
            CoordinatorTestSupport.Style());
        await entered.Task;
        await Task.Delay(30);
        Assert.Equal(1, preparer.PrepareCount);
        release.SetResult();
        await handle.WaitForOutcomeAsync(tile);
    }

    [Fact]
    public async Task FaultedTryAcquireReturnsFaultStatus()
    {
        var preparer = new CoordinatorFakePreparer
        {
            PrepareHandler = (sourceId, tile, _, style, revision) =>
                new CoordinatorFakePreparedTile(new PreparedTileKey(
                    "wrong", tile, revision, style.Revision, RenderBackendKind.Skia)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(), preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);

        Assert.Equal(TileLoadOutcomeKind.Faulted, handle.TryAcquire(tile).Status);
    }

    [Fact]
    public async Task ShutdownRetiresUnleasedResidentAndDisposesItOnce()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await handle.WaitForOutcomeAsync(tile);
        var prepared = preparer.Prepared.Single();

        await coordinator.DisposeAsync();

        Assert.Equal(1, prepared.DisposeCount);
    }

    private static async Task WaitForLifetimeCancellationRegistrationsAsync(
        TileLoadCoordinator<CoordinatorFakePreparedTile> coordinator,
        int expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (CountLifetimeCancellationRegistrations(coordinator) == expected)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Equal(expected, CountLifetimeCancellationRegistrations(coordinator));
    }

    private static int CountLifetimeCancellationRegistrations(
        TileLoadCoordinator<CoordinatorFakePreparedTile> coordinator)
    {
        // CancellationTokenSource has no public registration count. This test-only
        // diagnostic reads its live callback slots to detect retained fetch waits.
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic;
        var coordinatorField = typeof(TileLoadCoordinator<CoordinatorFakePreparedTile>)
            .GetField("_lifetimeCts", flags);
        var lifetimeCts = Assert.IsType<CancellationTokenSource>(
            coordinatorField?.GetValue(coordinator));

        // .NET Framework stores callback slots in fragments.
        var callbackListsField = typeof(CancellationTokenSource)
            .GetField("m_registeredCallbacksLists", flags);
        if (callbackListsField?.GetValue(lifetimeCts) is Array callbackLists)
        {
            var count = 0;
            foreach (var callbackList in callbackLists)
            {
                if (callbackList is null)
                {
                    continue;
                }

                var fragment = callbackList.GetType().GetField("m_head", flags)?.GetValue(callbackList);
                while (fragment is not null)
                {
                    var elements = fragment.GetType().GetField("m_elements", flags)?.GetValue(fragment);
                    if (elements is not Array callbackElements)
                    {
                        throw new InvalidOperationException("Cancellation callback fragment layout was not recognized.");
                    }

                    foreach (var element in callbackElements)
                    {
                        if (element is not null)
                        {
                            count++;
                        }
                    }

                    fragment = fragment.GetType().GetField("m_next", flags)?.GetValue(fragment);
                }
            }

            return count;
        }

        // .NET 8+ stores active callbacks in a linked CallbackNode list.
        var registrationsField = typeof(CancellationTokenSource)
            .GetField("_registrations", flags)
            ?? throw new InvalidOperationException("CancellationTokenSource registration layout was not recognized.");
        var registrations = registrationsField.GetValue(lifetimeCts);
        if (registrations is null)
        {
            return 0;
        }

        var callbacks = registrations.GetType().GetField("Callbacks", flags)?.GetValue(registrations)
            ?? throw new InvalidOperationException("Cancellation registration layout was not recognized.");
        var linkedCount = 0;
        while (callbacks is not null)
        {
            linkedCount++;
            var nextField = callbacks.GetType().GetField("Next", flags)
                ?? throw new InvalidOperationException("Cancellation callback node layout was not recognized.");
            callbacks = nextField.GetValue(callbacks);
        }

        return linkedCount;
    }
}
