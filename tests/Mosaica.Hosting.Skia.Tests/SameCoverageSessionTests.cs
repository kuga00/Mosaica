using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class SameCoverageSessionTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyPanPreservesMaterialsAndWorkWhileAdvancingRequest()
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        var branch = Assert.Single(session.BranchesForTesting);
        var runtime = session.RuntimeForTesting;
        var preparer = session.PreparerForTesting;
        var pass = session.LabelPassForTesting;
        var handle = branch.Handle;
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var work = branch.Coordinator.CaptureWorkDiagnostics(handle!);
        Assert.NotNull(work);
        foreach (var left in new[] { 192, 128 })
        {
            session.SetViewport(At(left));
            Assert.Same(branch, Assert.Single(session.BranchesForTesting));
            Assert.Same(runtime, session.RuntimeForTesting);
            Assert.Same(preparer, session.PreparerForTesting);
            Assert.Same(pass, session.LabelPassForTesting);
            Assert.Same(handle, branch.Handle);
            Assert.Equal(++generation, session.Generation);
            Assert.Equal(++revision, session.SubmissionRevision);
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(frame.IsComplete);
            Assert.Equal(At(left), frame.Viewport);
            Assert.Equal(generation, frame.Generation);
            Assert.Equal(revision, frame.SubmissionRevision);
            var after = branch.Coordinator.CaptureWorkDiagnostics(handle!);
            Assert.NotNull(after);
            Assert.Equal(2, work.FetchStartCount);
            Assert.Equal(work.FetchStartCount, after.FetchStartCount);
            Assert.Equal(work.DecodeStartCount, after.DecodeStartCount);
            Assert.Equal(work.PrepareStartCount, after.PrepareStartCount);
            Assert.Equal(2, fixture.FetchCount);
            Assert.Equal(2, fixture.DecodeCount);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanRejectsInFlightOldCaptureWithoutMutatingItsBranch()
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        using var captured = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var once = 0;
        session.AfterBranchCaptureForTesting = () =>
        {
            if (Interlocked.Increment(ref once) != 1) return;
            captured.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("capture barrier");
        };
        var old = Task.Run(session.TryAcquireFrame);
        try
        {
            Assert.True(captured.Wait(TimeSpan.FromSeconds(10)));
            session.SetViewport(At(192));
        }
        finally { release.Set(); }
        using var rejected = await old.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(rejected);
        using var current = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal(At(192), current.Viewport);
        Assert.True(current.IsComplete);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("camera")]
    [InlineData("missing")]
    [InlineData("style")]
    [InlineData("data")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public async Task LateAssemblyTransfersOnlyCompleteTileCapturesWithMatchingInputs(string change)
    {
        await using var fixture = await Fixture.Create(missing: change == "missing");
        var session = fixture.Session;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (change == "missing")
        {
            var branch = Assert.Single(session.BranchesForTesting);
            var ready = branch.Targets.Select(item => item.Tile).First(tile => tile.X % 2 == 0);
            Assert.Equal(TileLoadOutcomeKind.Ready, (await branch.Handle!.WaitForOutcomeAsync(ready, timeout.Token)).Kind);
        }

        var generation = session.Generation;
        var submission = session.SubmissionRevision;
        ValueTask disposing = default;
        var staleReleases = 0;
        var frameReleases = 0;
        var observations = 0;
        session.BeforeFinalAdmissionForTesting = () =>
        {
            session.BeforeFinalAdmissionForTesting = null;
            switch (change)
            {
                case "style": fixture.Bind("#0000ff"); break;
                case "data": fixture.Bind("#ff0000"); break;
                case "stop": session.Stop(); break;
                case "dispose": disposing = session.DisposeAsync(); break;
                default: session.SetViewport(At(192)); break;
            }
        };
        PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
        {
            if (category == PreparedTileLeaseReleaseCategory.StaleCaptureCleanup) Interlocked.Increment(ref staleReleases);
            if (category == PreparedTileLeaseReleaseCategory.FrameOwnership) Interlocked.Increment(ref frameReleases);
        };
        try
        {
            Assert.Null(session.TryAcquireRequestedFrameWithLateFallback(generation, submission,
                _ => observations++, out var late));
            var captured = session.LastCapturedLeaseCountForTesting;
            Assert.True(captured > 0);
            Assert.Equal(0, observations);
            if (change == "camera")
            {
                using (late)
                {
                    var frame = Assert.IsType<MultiSourceMapFrame>(late);
                    Assert.Equal(At(128), frame.Viewport);
                    Assert.Equal(generation, frame.Generation);
                    Assert.True(frame.IsComplete);
                    Assert.Null(frame.LoadFailures);
                    Assert.Equal(0, staleReleases);
                }
                Assert.Equal(captured, frameReleases);
                using var current = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
                Assert.Equal(At(192), current.Viewport);
                Assert.True(current.IsComplete);
            }
            else
            {
                Assert.Null(late);
                Assert.Equal(captured, staleReleases);
                Assert.Equal(0, frameReleases);
            }
        }
        finally
        {
            session.BeforeFinalAdmissionForTesting = null;
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = null;
            await disposing;
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("symbol")]
    [InlineData("coverage")]
    public async Task OutsideBoundaryRecreatesRuntimeAndBranch(string boundary)
    {
        await using var fixture = await Fixture.Create(symbol: boundary == "symbol");
        var session = fixture.Session;
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        // Overlapping ready coverage now has a dedicated reuse path; disjoint coverage stays outside it.
        var next = boundary == "coverage" ? At(1280) : At(192);
        session.SetViewport(next);
        Assert.NotSame(runtime, session.RuntimeForTesting);
        Assert.NotSame(branch, Assert.Single(session.BranchesForTesting));
        await fixture.WaitReady();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FastPanFailureDoesNotCommitRequestAndCanRetry(bool afterCacheAdmission)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var viewport = session.ViewportForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var runtime = session.RuntimeForTesting;
        var failure = new InvalidOperationException("fast transition failure");
        if (afterCacheAdmission)
            session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = _ => throw failure;
        else session.SubmissionFailureForTesting = () => failure;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.SetViewport(At(192))));
        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
        Assert.Equal(viewport, session.ViewportForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.Same(runtime, session.RuntimeForTesting);
        session.SubmissionFailureForTesting = null;
        session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = null;
        using (var prior = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()))
            Assert.Equal(viewport, prior.Viewport);
        session.SetViewport(At(192));
        using var next = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal(At(192), next.Viewport);
        Assert.Equal(generation + 1, next.Generation);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RuntimeCallbackOnlyAdmitsCommittedCurrentOwnerIncludingAfterPan()
    {
        var callbacks = new List<Func<bool>>();
        var fixture = await Fixture.Create(onRuntimeCreated: callback =>
        {
            Assert.False(callback()); // Same callback processing as the real runtime, before commit.
            callbacks.Add(callback);
        });
        try
        {
            var first = Assert.Single(callbacks);
            // Finish all tile-progress producers before isolating the two deliveries.
            await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            using var releasePan = new ManualResetEventSlim();
            var panDelivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var targetGeneration = fixture.Session.Generation + 1;
            var deliveries = 0;
            EventHandler<MultiSourceFrameInvalidatedEventArgs> handler = (_, args) =>
            {
                if (args.Generation != targetGeneration) return;
                if (Interlocked.Increment(ref deliveries) == 1)
                {
                    // The pan event is already dequeued; its dispatcher cannot consume the
                    // callback's separate pending event until this handler is released.
                    panDelivered.TrySetResult(args.Sequence);
                    if (!releasePan.Wait(TimeSpan.FromSeconds(10)))
                        delivered.TrySetException(new TimeoutException("pan delivery barrier"));
                }
                else delivered.TrySetResult(args.Sequence);
            };
            fixture.Session.FrameInvalidated += handler;
            try
            {
                fixture.Session.SetViewport(At(192));
                var panSequence = await panDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(first());
                releasePan.Set();
                Assert.True(await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10)) > panSequence);
            }
            finally
            {
                releasePan.Set();
                fixture.Session.FrameInvalidated -= handler;
            }
            fixture.Session.SetViewport(At(1280)); // Disjoint coverage still replaces the runtime.
            Assert.Equal(2, callbacks.Count);
            Assert.False(first());
            Assert.True(callbacks[1]());
            await fixture.WaitReady();
        }
        finally { await fixture.DisposeAsync(); }
        Assert.All(callbacks, callback => Assert.False(callback()));
    }

    private static ViewportSnapshot At(int left)
    {
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        return new(new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span),
            14, 0, Insets.Zero), new ViewportMetrics(new SizeD(768, 256), 1));
    }

    private sealed class Fixture : IMvtTileSource, IStyleAssetResolver, IAsyncDisposable
    {
        private int _fetchCount;
        private int _decodeCount;
        public int FetchCount => Volatile.Read(ref _fetchCount);
        public int DecodeCount => Volatile.Read(ref _decodeCount);
        public MultiSourceMapSession Session { get; private set; } = null!;
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));

        private bool _missing;
        private StyleDocumentContext? _context;
        private StyleRuntimeBinding? _binding;
        private string? _color;
        private bool _symbol;

        public void Bind(string color)
        {
            if (_color != color)
            {
                var fill = $$$"""
                    {"id":"land","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"{{{color}}}"}}
                    """;
                const string label = """
                    ,{"id":"labels","type":"symbol","source":"s","source-layer":"land","layout":{"text-field":""}}
                    """;
                var json = "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"unused\"]}},\"layers\":["
                    + fill + (_symbol ? label : "") + "]}";
                _context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
                _binding = new StyleRuntimeBinding(_context, this);
                _color = color;
            }
            Session.SetContent(_context!.Style, _binding!, [new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), this)]);
        }

        public static async Task<Fixture> Create(bool symbol = false, Action<Func<bool>>? onRuntimeCreated = null,
            bool missing = false)
        {
            var fixture = new Fixture { _missing = missing, _symbol = symbol };
            fixture.Session = new MultiSourceMapSession(At(128), coordinatorOptions: new TileLoadCoordinatorOptions(missing ? 2 : 1, 1, 4)
            {
                Decoder = _ =>
                {
                    Interlocked.Increment(ref fixture._decodeCount);
                    return MvtDecoder.Decode(Convert.FromHexString(
                        "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));
                }
            });
            try
            {
                fixture.Session.RuntimeInvalidationCreatedForTesting = onRuntimeCreated;
                fixture.Bind("#ff0000");
                fixture.Session.Start();
                if (!missing) await fixture.WaitReady();
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task WaitReady()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var branch in Session.BranchesForTesting)
                foreach (var tile in branch.Targets.Select(item => item.Tile).Distinct())
                    Assert.Equal(TileLoadOutcomeKind.Ready,
                        (await branch.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
        }

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            if (_missing && tile.X % 2 != 0) await Task.Delay(Timeout.Infinite, cancellationToken);
            return MvtFetchResult.FromData(tile, [1]);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }
}
