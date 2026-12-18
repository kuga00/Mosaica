using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

public class CachingMvtTileSourceTests
{
    private static readonly TileId Tile = new(2, 1, 1);

    [Fact]
    public async Task Data_IsCachedAndReturnsSameInstance()
    {
        var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner);
        var first = await cache.FetchAsync(Tile, default);
        var second = await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
        Assert.Same(first, second);
        Assert.Same(inner.Descriptor, cache.Descriptor);
    }

    [Theory]
    [InlineData(NoDataReason.NotFound, true)]
    [InlineData(NoDataReason.Empty, true)]
    [InlineData(NoDataReason.OutOfBounds, false)]
    [InlineData(NoDataReason.OutOfZoomRange, false)]
    public async Task NoData_IsCachedOnlyWhenItCameFromTheServer(object reasonValue, bool cached)
    {
        var reason = (NoDataReason)reasonValue;
        var inner = new FakeSource(_ => MvtFetchResult.FromNoData(Tile, reason));
        var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(Tile, default);
        await cache.FetchAsync(Tile, default);
        Assert.Equal(cached ? 1 : 2, inner.Calls);
    }

    [Fact]
    public async Task Failure_IsNotCached()
    {
        var inner = new FakeSource(_ => MvtFetchResult.FromTransientFailure(Tile, new FailureInfo("x")));
        var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(Tile, default);
        await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task PermanentFailure_IsNotCached()
    {
        var inner = new FakeSource(_ => MvtFetchResult.FromPermanentFailure(Tile, new FailureInfo("x")));
        var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(Tile, default); await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task DifferentTiles_AreCachedIndependently()
    {
        var inner = new FakeSource(t => MvtFetchResult.FromData(t, [1]));
        var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(new TileId(2, 0, 0), default);
        await cache.FetchAsync(new TileId(2, 1, 0), default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public void Constructor_RejectsNullAndDoesNotImplementDisposable()
    {
        Assert.Throws<ArgumentNullException>(() => new CachingMvtTileSource(null!));
        Assert.Throws<ArgumentNullException>(() => new CachingMvtTileSource(new FakeSource(_ => Data()), null!));
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(CachingMvtTileSource)));
    }

    [Fact]
    public async Task ExpiredEntry_IsRemovedAndFetchedAgain()
    {
        var clock = new FakeTimeProvider();
        var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner, new(dataTtl: TimeSpan.FromSeconds(1), timeProvider: clock));
        await cache.FetchAsync(Tile, default);
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task NoDataTtl_BoundaryExpires()
    {
        var clock = new FakeTimeProvider();
        var inner = new FakeSource(_ => MvtFetchResult.FromNoData(Tile, NoDataReason.NotFound));
        var cache = new CachingMvtTileSource(inner, new(noDataTtl: TimeSpan.FromSeconds(1), timeProvider: clock));
        await cache.FetchAsync(Tile, default);
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task NoDataAfterTtl_Expires()
    {
        var clock = new FakeTimeProvider();
        var inner = new FakeSource(_ => MvtFetchResult.FromNoData(Tile, NoDataReason.NotFound));
        var cache = new CachingMvtTileSource(inner, new(noDataTtl: TimeSpan.FromSeconds(1), timeProvider: clock));
        await cache.FetchAsync(Tile, default); clock.Advance(TimeSpan.FromSeconds(2)); await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task DataBeforeTtl_IsCached()
    {
        var clock = new FakeTimeProvider(); var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner, new(dataTtl: TimeSpan.FromSeconds(2), timeProvider: clock));
        await cache.FetchAsync(Tile, default); clock.Advance(TimeSpan.FromSeconds(1)); await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task NoDataBeforeTtl_IsCached()
    {
        var clock = new FakeTimeProvider(); var inner = new FakeSource(_ => MvtFetchResult.FromNoData(Tile, NoDataReason.Empty));
        var cache = new CachingMvtTileSource(inner, new(noDataTtl: TimeSpan.FromSeconds(2), timeProvider: clock));
        await cache.FetchAsync(Tile, default); clock.Advance(TimeSpan.FromSeconds(1)); await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task InfiniteTtl_NeverExpires()
    {
        var clock = new FakeTimeProvider();
        var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner, new(dataTtl: Timeout.InfiniteTimeSpan, timeProvider: clock));
        await cache.FetchAsync(Tile, default);
        clock.Advance(TimeSpan.FromDays(365));
        await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task WallClockChanges_DoNotExpireTimestampBasedEntries()
    {
        var clock = new FakeTimeProvider();
        var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner, new(dataTtl: TimeSpan.FromSeconds(1), timeProvider: clock));
        await cache.FetchAsync(Tile, default);
        clock.UtcNow += TimeSpan.FromSeconds(2);
        await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task LruHit_IsRetainedDuringEviction()
    {
        var inner = new FakeSource(t => MvtFetchResult.FromData(t, [1]));
        var cache = new CachingMvtTileSource(inner, new(maxEntries: 2));
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0); var c = new TileId(2, 2, 0);
        await cache.FetchAsync(a, default); await cache.FetchAsync(b, default); await cache.FetchAsync(a, default); await cache.FetchAsync(c, default);
        await cache.FetchAsync(a, default); await cache.FetchAsync(b, default);
        Assert.Equal(4, inner.Calls);
    }

    [Fact]
    public async Task OversizedPayload_DoesNotEvictExistingEntries()
    {
        var inner = new FakeSource(t => MvtFetchResult.FromData(t, t.X == 0 ? [1, 2] : [1, 2, 3]));
        var cache = new CachingMvtTileSource(inner, new(maxPayloadBytes: 2));
        var small = new TileId(2, 0, 0); var big = new TileId(2, 1, 0);
        await cache.FetchAsync(small, default); await cache.FetchAsync(big, default); await cache.FetchAsync(small, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task ByteCapacity_EvictsLeastRecentlyUsedEntry()
    {
        var inner = new FakeSource(t => MvtFetchResult.FromData(t, [1, 2]));
        var cache = new CachingMvtTileSource(inner, new(maxPayloadBytes: 3));
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0);
        await cache.FetchAsync(a, default); await cache.FetchAsync(b, default); await cache.FetchAsync(a, default);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task EntryCapacity_EvictsNoDataEntries()
    {
        var inner = new FakeSource(t => MvtFetchResult.FromNoData(t, NoDataReason.NotFound));
        var cache = new CachingMvtTileSource(inner, new(maxEntries: 1));
        var a = new TileId(2, 0, 0); var b = new TileId(2, 1, 0);
        await cache.FetchAsync(a, default); await cache.FetchAsync(b, default); await cache.FetchAsync(a, default);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task CapacityAtExactLimit_DoesNotEvict()
    {
        var inner = new FakeSource(_ => Data());
        var cache = new CachingMvtTileSource(inner, new(maxPayloadBytes: 2));
        await cache.FetchAsync(Tile, default); await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task DifferentKeys_HaveIndependentFlights()
    {
        var gate = new TaskCompletionSource<MvtFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new FakeSource(_ => gate.Task); var cache = new CachingMvtTileSource(inner);
        var first = cache.FetchAsync(new TileId(2, 0, 0), default).AsTask();
        var second = cache.FetchAsync(new TileId(2, 1, 0), default).AsTask();
        await Task.Yield(); Assert.Equal(2, inner.Calls);
        gate.SetResult(Data()); await Task.WhenAll(first, second);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConcurrentRequests_ShareOneFlight()
    {
        var gate = new TaskCompletionSource<MvtFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new FakeSource(_ => gate.Task);
        var cache = new CachingMvtTileSource(inner);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 64)
            .Select(async _ =>
            {
                await start.Task.ConfigureAwait(false);
                return cache.FetchAsync(Tile, default).AsTask();
            })
            .ToArray();
        start.SetResult();
        // All callers must have entered FetchAsync before the shared fetch can finish.
        var pending = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, inner.Calls);
        gate.SetResult(Data());
        var results = await Task.WhenAll(pending);
        Assert.Equal(1, inner.Calls);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task WaiterCancellation_DoesNotCancelSharedFetch()
    {
        var inner = new TokenSensitiveSource(); var cache = new CachingMvtTileSource(inner);
        using var cts = new CancellationTokenSource();
        var canceled = cache.FetchAsync(Tile, cts.Token).AsTask();
        var survivor = cache.FetchAsync(Tile, default).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        inner.Complete(Data());
        await survivor;
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task AllCanceledWaiters_StillPopulateCache()
    {
        var inner = new TokenSensitiveSource(); var cache = new CachingMvtTileSource(inner);
        using var cts = new CancellationTokenSource();
        var wait = cache.FetchAsync(Tile, cts.Token).AsTask(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        inner.Complete(Data()); await Task.Yield();
        await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InnerException_RemovesFlightForRetry()
    {
        var first = true;
        var inner = new FakeSource(_ => first ? (first = false, (object)new InvalidOperationException("boom")).Item2 : Data());
        var cache = new CachingMvtTileSource(inner);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.FetchAsync(Tile, default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task InnerCancellation_IsObservedAndFlightCanRetry()
    {
        var first = true;
        var inner = new FakeSource(_ => first ? (first = false, (object)new OperationCanceledException()).Item2 : Data());
        var cache = new CachingMvtTileSource(inner);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.FetchAsync(Tile, default).AsTask());
        await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task PreCanceledToken_DoesNotStartFetch()
    {
        var inner = new FakeSource(_ => Data()); var cache = new CachingMvtTileSource(inner);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.FetchAsync(Tile, cts.Token).AsTask());
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public void Options_RejectInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CachingMvtTileSourceOptions(maxPayloadBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CachingMvtTileSourceOptions(maxEntries: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CachingMvtTileSourceOptions(dataTtl: TimeSpan.Zero));
        _ = new CachingMvtTileSourceOptions(dataTtl: Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public void Options_DefaultsAreExposed()
    {
        var options = new CachingMvtTileSourceOptions();
        Assert.Equal(CachingMvtTileSourceOptions.DefaultMaxPayloadBytes, options.MaxPayloadBytes);
        Assert.Equal(CachingMvtTileSourceOptions.DefaultMaxEntries, options.MaxEntries);
        Assert.Equal(CachingMvtTileSourceOptions.DefaultDataTtl, options.DataTtl);
        Assert.Equal(CachingMvtTileSourceOptions.DefaultNoDataTtl, options.NoDataTtl);
    }

    [Fact]
    public async Task OneArgumentConstructor_UsesDefaults()
    {
        var inner = new FakeSource(_ => Data()); var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(Tile, default); await cache.FetchAsync(Tile, default);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task CompletedFlight_IsRemovedBeforeTheNextRequest()
    {
        var inner = new FakeSource(_ => MvtFetchResult.FromTransientFailure(Tile, new FailureInfo("retry")));
        var cache = new CachingMvtTileSource(inner);
        await cache.FetchAsync(Tile, default); await cache.FetchAsync(Tile, default);
        Assert.Equal(2, inner.Calls);
    }

    private static MvtFetchResult Data() => MvtFetchResult.FromData(Tile, [1, 2]);

    private sealed class FakeSource(Func<TileId, object> handler) : IMvtTileSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public MvtTileSourceDescriptor Descriptor { get; } = new("test", new TilePyramidSpec(0, TileId.MaxZoomLevel, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var value = handler(tile);
            return value switch { MvtFetchResult r => new(r), Task<MvtFetchResult> t => new(t), Exception e => throw e, _ => throw new InvalidOperationException() };
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _timestamp;
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private sealed class TokenSensitiveSource : IMvtTileSource
    {
        private readonly TaskCompletionSource<MvtFetchResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public MvtTileSourceDescriptor Descriptor { get; } = new(
            "token-sensitive",
            new TilePyramidSpec(0, TileId.MaxZoomLevel, true));

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return new(_completion.Task.WaitAsync(cancellationToken));
        }

        public void Complete(MvtFetchResult result) => _completion.TrySetResult(result);
    }
}
