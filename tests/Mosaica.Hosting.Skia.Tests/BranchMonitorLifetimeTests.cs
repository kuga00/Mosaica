using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class BranchMonitorLifetimeTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedMonitorRemainsTrackedAndDisposeWaitsForIt(bool stopStart)
    {
        var fixture = new Fixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task? dispose = null;
        try
        {
            var session = fixture.Session;
            var once = 0;
            long oldGeneration = -1;
            session.BeforeBranchMonitorAdmissionForTesting = generation =>
            {
                if (Interlocked.Increment(ref once) != 1) return;
                Volatile.Write(ref oldGeneration, generation);
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("old monitor barrier");
            };
            var delivered = new System.Collections.Concurrent.ConcurrentQueue<long>();
            var currentDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.FrameInvalidated += (_, args) =>
            {
                delivered.Enqueue(args.Generation);
                var old = Volatile.Read(ref oldGeneration);
                if (old >= 0 && args.Generation != old) currentDelivered.TrySetResult();
            };
            session.Start();
            var oldTasks = session.BranchMonitoringCompletionForTesting;
            fixture.Release.TrySetResult();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var currentTracked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.AfterBranchMonitorTrackingForTesting = generation =>
            {
                if (generation != Volatile.Read(ref oldGeneration)) currentTracked.TrySetResult();
            };
            if (stopStart) { session.Stop(); session.Start(); }
            else session.SetViewport(Fixture.Viewport(4));
            await fixture.Ready();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            await currentTracked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Delivery is serial, so the new notification follows any already admitted old notification.
            await currentDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var before = delivered.Count(generation => generation == oldGeneration);
            Assert.False(oldTasks.IsCompleted);
            Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
            dispose = session.DisposeAsync().AsTask();
            Assert.False(dispose.IsCompleted);
            release.Set();
            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(oldTasks.IsCompletedSuccessfully);
            Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
            Assert.Equal(before, delivered.Count(generation => generation == oldGeneration));
        }
        finally
        {
            release.Set(); fixture.Release.TrySetResult();
            await (dispose ?? fixture.Session.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NormallyCompletedMonitorIsRemovedWithoutWaitingForDispose()
    {
        var fixture = new Fixture();
        var tracked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.AfterBranchMonitorTrackingForTesting = _ => tracked.TrySetResult();
        try
        {
            fixture.Session.Start();
            fixture.Release.TrySetResult();
            await fixture.Ready();
            await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            await tracked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, fixture.Session.LiveBranchMonitorCountForTesting);
        }
        finally { fixture.Release.TrySetResult(); await fixture.Session.DisposeAsync(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedMonitorFaultIsObservedButEarlierCleanupFaultHasPriority(bool cleanupFault)
    {
        var fixture = new Fixture();
        var monitorError = new InvalidOperationException("monitor fault");
        var cleanupError = new InvalidOperationException("retirement cleanup fault");
        fixture.Session.BeforeBranchMonitorAdmissionForTesting = _ => throw monitorError;
        var tracked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.AfterBranchMonitorTrackingForTesting = _ => tracked.TrySetResult();
        try
        {
            fixture.Session.Start();
            fixture.Release.TrySetResult();
            await fixture.Ready();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(monitorError, failure);
            await tracked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, fixture.Session.LiveBranchMonitorCountForTesting);
            if (cleanupFault)
            {
                fixture.Session.RetirementCleanupStartedForTesting = () => throw cleanupError;
                fixture.Session.Stop();
            }
        }
        finally
        {
            fixture.Release.TrySetResult();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(cleanupFault ? cleanupError : monitorError, error);
            Assert.Equal(0, fixture.Session.LiveBranchMonitorCountForTesting);
        }
    }

    private sealed class Fixture : IMvtTileSource, IStyleAssetResolver
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MultiSourceMapSession Session { get; }
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(0, 14, false));
        public Fixture()
        {
            var context = StyleDocumentContext.Load(
                """
                {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
                {"id":"land","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#ff0000"}}]}
                """u8, new StyleBaseLocation("base"));
            Session = new MultiSourceMapSession(Viewport(3), coordinatorOptions: new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = static _ => MvtDecoder.Decode(Convert.FromHexString(
                    "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"))
            });
            Session.SetContent(context.Style, new StyleRuntimeBinding(context, this),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), this)]);
        }
        public static ViewportSnapshot Viewport(double zoom) => new(
            new CameraState(new WorldXY(1000, -1000), zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        public async Task Ready()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var branch in Session.BranchesForTesting)
            {
                var submission = branch.CurrentSubmission;
                foreach (var tile in submission.Targets.Select(item => item.Tile).Distinct())
                    Assert.Equal(TileLoadOutcomeKind.Ready,
                        (await submission.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            }
        }
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            await Release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromData(tile, [1]);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
