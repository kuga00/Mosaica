using System.Collections.Concurrent;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class TileLoadCoordinatorDeferredCleanupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T1T2_SubmitReturnsWhileDisposeIsBlockedAndEachTileIsDisposedOnce()
    {
        await using var fixture = new Fixture();
        await fixture.Prepare();
        using var first = new DisposalBlock(fixture.Raws[0]);
        var lastDisposed = Signal();
        fixture.Raws[^1].DisposeAction = () => lastDisposed.TrySetResult();
        var submit = Task.Run(() => fixture.RetireAll());
        try
        {
            await first.Entered.Task.WaitAsync(Timeout);
            // The prepared tile cannot leave Dispose until this test releases it.
            await submit.WaitAsync(Timeout);
            Assert.Equal(0, fixture.Raws[^1].DisposeCount);
        }
        finally
        {
            first.Release.TrySetResult();
            await submit.WaitAsync(Timeout);
        }
        await lastDisposed.Task.WaitAsync(Timeout);
        await fixture.Stop();
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T3i_StopWaitsForActiveDisposalThenDisposesQueue()
    {
        await using var fixture = new Fixture();
        await fixture.Prepare();
        using var first = new DisposalBlock(fixture.Raws[0]);
        fixture.RetireAll();
        await first.Entered.Task.WaitAsync(Timeout);

        // Complete only the load workers, leaving the deferred disposal blocked.
        // DisposeAsync must then cross its final gate before returning, so a
        // pending stop cannot be explained by waiting on the load workers.
        var coordinator = fixture.Coordinator;
        var type = coordinator.GetType();
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var lifetime = (CancellationTokenSource)type.GetField("_lifetimeCts", fields)!.GetValue(coordinator)!;
        var workers = (Task[])type.GetField("_workers", fields)!.GetValue(coordinator)!;
        lifetime.Cancel();
        await Task.WhenAll(workers).WaitAsync(Timeout);

        var stop = coordinator.DisposeAsync().AsTask();
        try
        {
            Assert.Equal("Disposed", type.GetField("_state", fields)!.GetValue(coordinator)!.ToString());
            Assert.All(fixture.Raws.Skip(1), raw => Assert.Equal(0, raw.DisposeCount));
            Assert.False(stop.IsCompleted);
        }
        finally { first.Release.TrySetResult(); }
        await stop.WaitAsync(Timeout);
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T3ii_StopTakesRegisteredTilesBeforeSubmitStartsWorker()
    {
        await using var fixture = new Fixture();
        await fixture.Prepare();
        var betweenGateAndStart = Signal();
        var releaseSubmit = Signal();
        fixture.Coordinator.BeforeSubmitDeferredCleanupStartForTesting = () =>
        {
            betweenGateAndStart.TrySetResult();
            if (!releaseSubmit.Task.Wait(Timeout + Timeout)) throw new TimeoutException("Test did not release SubmitSnapshot.");
        };
        var submit = Task.Run(() => fixture.RetireAll());
        try
        {
            await betweenGateAndStart.Task.WaitAsync(Timeout);
            Assert.All(fixture.Raws, raw => Assert.Equal(0, raw.DisposeCount));
            await fixture.Stop();
            fixture.AssertDisposedOnce();
        }
        finally
        {
            releaseSubmit.TrySetResult();
            await submit.WaitAsync(Timeout);
        }
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T3iii_StopRethrowsOriginalFatalAfterDisposingRemainingTiles()
    {
        var fixture = new Fixture();
        await fixture.Prepare();
        var fatal = new BadImageFormatException("Test-only fatal Dispose failure");
        using var first = new DisposalBlock(fixture.Raws[0], fatal);
        fixture.RetireAll();
        await first.Entered.Task.WaitAsync(Timeout);
        var stop = fixture.Coordinator.DisposeAsync().AsTask();
        first.Release.TrySetResult();
        Assert.Same(fatal, await Assert.ThrowsAsync<BadImageFormatException>(() => stop.WaitAsync(Timeout)));
        fixture.AssertDisposedOnce();
        Assert.Same(fatal, await Assert.ThrowsAsync<BadImageFormatException>(fixture.Stop));
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T4_DeferredDisposalIsFifoAndDoesNotOverlapAcrossSubmissions()
    {
        await using var fixture = new Fixture();
        await fixture.Prepare();
        var order = new ConcurrentQueue<(TileId Tile, bool Begin)>();
        var firstEntered = Signal();
        var releaseFirst = Signal();
        var allEnded = Signal();
        var ended = 0;
        foreach (var raw in fixture.Raws)
            raw.DisposeAction = () =>
            {
                order.Enqueue((raw.Key.Tile, true));
                if (raw == fixture.Raws[0])
                {
                    firstEntered.TrySetResult();
                    releaseFirst.Task.Wait(Timeout + Timeout);
                }
                order.Enqueue((raw.Key.Tile, false));
                if (Interlocked.Increment(ref ended) == fixture.Raws.Length) allEnded.TrySetResult();
            };

        // First batch retires #0; keep #1 and #2 as targets until the next submit.
        fixture.Submit(fixture.Raws.Skip(1).Select(raw => new TileSnapshotItem(raw.Key.Tile)));
        try
        {
            await firstEntered.Task.WaitAsync(Timeout);
            fixture.RetireAll();
            Assert.Equal(new[] { (fixture.Raws[0].Key.Tile, true) }, order.ToArray());
        }
        finally { releaseFirst.TrySetResult(); }

        // Wait for the running drain, not shutdown's transfer to finalActions.
        await allEnded.Task.WaitAsync(Timeout);
        Assert.Equal(fixture.Raws.SelectMany(raw => new[] { (raw.Key.Tile, true), (raw.Key.Tile, false) }), order.ToArray());
        await fixture.Stop();
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S3_T5_NonfatalDisposalContinuesAndCoordinatorRemainsUsable()
    {
        await using var fixture = new Fixture();
        await fixture.Prepare();
        fixture.Raws[0].DisposeAction = () => throw new InvalidOperationException("Test-only recoverable failure");
        var lastDisposed = Signal();
        fixture.Raws[^1].DisposeAction = () => lastDisposed.TrySetResult();
        fixture.RetireAll();
        await lastDisposed.Task.WaitAsync(Timeout);
        var newTile = new TileId(2, 3, 0);
        var next = fixture.Submit([new TileSnapshotItem(newTile)]);
        await CoordinatorTestSupport.AwaitReadyAsync(next, newTile).WaitAsync(Timeout);
        await fixture.Stop();
        fixture.AssertDisposedOnce();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S3_T6_LeaseAndPinReleaseStillDisposeInline(bool holdPin)
    {
        await using var fixture = new Fixture();
        var initial = await fixture.Prepare();
        var lease = initial.TryAcquire(fixture.Raws[0].Key.Tile).Lease!;
        using (lease)
        {
            using var pin = holdPin ? lease.AcquireDrawPin() : null;
            var disposingThread = 0;
            fixture.Raws[0].DisposeAction = () => disposingThread = Environment.CurrentManagedThreadId;
            fixture.RetireAll();
            Assert.Equal(0, fixture.Raws[0].DisposeCount);
            var releasingThread = Environment.CurrentManagedThreadId;
            lease.Dispose();
            if (pin is not null)
            {
                Assert.Equal(0, fixture.Raws[0].DisposeCount);
                pin.Dispose();
            }
            Assert.Equal(1, fixture.Raws[0].DisposeCount);
            Assert.Equal(releasingThread, disposingThread);
        }
        await fixture.Stop();
        fixture.AssertDisposedOnce();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class DisposalBlock : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = Signal();
        internal TaskCompletionSource Release { get; } = Signal();

        internal DisposalBlock(CoordinatorFakePreparedTile raw, Exception? failure = null)
        {
            raw.DisposeAction = () =>
            {
                Entered.TrySetResult();
                Release.Task.Wait(Timeout + Timeout);
                if (failure is not null) throw failure;
            };
        }

        public void Dispose() => Release.TrySetResult();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly TileId[] Tiles = [new(2, 0, 0), new(2, 1, 0), new(2, 2, 0)];
        private readonly CompiledStyle _style = CoordinatorTestSupport.Style();
        private readonly CoordinatorFakePreparer _preparer = new();
        internal TileLoadCoordinator<CoordinatorFakePreparedTile> Coordinator { get; }
        internal CoordinatorFakePreparedTile[] Raws { get; private set; } = [];

        internal Fixture() => Coordinator = new(new CoordinatorFakeSource(), _preparer,
            CoordinatorTestSupport.DecoderOptions(workers: 1));

        internal async Task<TileSnapshotHandle<CoordinatorFakePreparedTile>> Prepare()
        {
            var handle = Submit(Tiles.Select(tile => new TileSnapshotItem(tile)));
            foreach (var tile in Tiles) await CoordinatorTestSupport.AwaitReadyAsync(handle, tile).WaitAsync(Timeout);
            Raws = Tiles.Select(tile => Assert.Single(_preparer.Prepared, raw => raw.Key.Tile == tile)).ToArray();
            return handle;
        }

        internal TileSnapshotHandle<CoordinatorFakePreparedTile> Submit(IEnumerable<TileSnapshotItem> items) =>
            Coordinator.SubmitSnapshot(items, _style);

        internal void RetireAll() => Submit(Array.Empty<TileSnapshotItem>());
        internal Task Stop() => Coordinator.DisposeAsync().AsTask().WaitAsync(Timeout);
        internal void AssertDisposedOnce() => Assert.All(Raws, raw => Assert.Equal(1, raw.DisposeCount));
        public ValueTask DisposeAsync() => new(Stop());
    }
}
