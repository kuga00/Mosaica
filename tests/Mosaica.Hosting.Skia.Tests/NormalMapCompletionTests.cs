using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Control;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class NormalMapCompletionTests(ITestOutputHelper output)
{
    // Real session/decode/pixel regression for the resident asset snapshot boundary.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("camera")]
    [InlineData("style")]
    [InlineData("resolver")]
    [InlineData("reload")]
    [InlineData("restart")]
    [InlineData("failed-start")]
    [InlineData("failed-content")]
    public async Task CompletedGlyphSnapshotSurvivesCameraButNotContentEpoch(string change)
    {
        const string json = """
            {"version":8,"glyphs":"glyph/{fontstack}/{range}","sources":{"a":{"type":"vector","tiles":["tile"]}},"layers":[
            {"id":"land","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
            {"id":"place","type":"symbol","source":"a","source-layer":"points","layout":{"text-field":"A","text-font":["Test"],"text-size":24},"paint":{"text-color":"#00ff00"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new CountingGlyphAssets();
        var binding = new StyleRuntimeBinding(context, resolver);
        var branch = MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", new FixedSource());
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        await using var session = new MultiSourceMapSession(view);
        session.SetContent(context.Style, binding, [branch]);
        session.Start();
        async Task<MultiSourceMapFrame> Complete()
        {
            MultiSourceMapFrame? completed = null;
            await Until(() =>
            {
                var frame = session.TryAcquireFrame();
                if (frame?.IsComplete == true) { completed = frame; return true; }
                frame?.Dispose();
                return false;
            }, "one-glyph complete frame");
            return completed!;
        }
        using var first = await Complete();
        Assert.Single(first.LabelPlanForTesting.Placements);
        Assert.Contains(Render(first), p => p.Green > 240 && p.Red < 15);
        Assert.Single(resolver.Calls);
        var runtime = session.RuntimeForTesting;
        CountingGlyphAssets targetResolver = resolver;
        if (change == "camera")
            session.SetViewport(new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0.25, 0, Insets.Zero), view.Metrics));
        else if (change == "failed-content")
        {
            var failure = new InvalidOperationException("candidate failure");
            session.SubmissionFailureForTesting = () => failure;
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.SetContent(context.Style, binding, [branch])));
            Assert.Same(runtime, session.RuntimeForTesting);
            session.SubmissionFailureForTesting = null;
            session.SetViewport(new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0.25, 0, Insets.Zero), view.Metrics));
        }
        else if (change == "restart") { session.Stop(); session.Start(); }
        else if (change == "failed-start")
        {
            session.Stop();
            var late = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = default(Task<StyleAssetResult>);
            StyleAssetSnapshotResolver? failedSnapshot = null;
            resolver.Fetch = () => new ValueTask<StyleAssetResult>(late.Task);
            session.StartAssetSnapshotCreatedForTesting = snapshot =>
            {
                failedSnapshot = snapshot;
                pending = snapshot.ResolveAsync(context.CreateGlyphAssetBindingRequest(["Test"], "0-255"), default).AsTask();
            };
            var failure = new InvalidOperationException("start candidate failure");
            session.SubmissionFailureForTesting = () => failure;
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.Start()));
            Assert.NotNull(failedSnapshot);
            Assert.Null(session.RuntimeForTesting);
            session.SubmissionFailureForTesting = null;
            session.StartAssetSnapshotCreatedForTesting = snapshot => Assert.NotSame(failedSnapshot, snapshot);
            resolver.Fetch = null;
            session.Start();
            late.SetResult(StyleAssetResult.FromFound(GlyphPbf(65)));
            Assert.IsType<StyleAssetResult.Found>(await pending!);
            Assert.Equal((0, 0L), failedSnapshot!.RetainedForTesting);
            session.StartAssetSnapshotCreatedForTesting = null;
        }
        else if (change == "reload") session.SetContent(context.Style, binding, [branch]);
        else if (change == "style")
        {
            var changed = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json.Replace("\"place\"", "\"renamed-place\"")), new StyleBaseLocation("base"));
            session.SetContent(changed.Style, new StyleRuntimeBinding(changed, resolver), [branch]);
        }
        else
        {
            targetResolver = new CountingGlyphAssets();
            session.SetContent(context.Style, new StyleRuntimeBinding(context, targetResolver), [branch]);
        }
        using var second = await Complete();
        Assert.NotSame(runtime, session.RuntimeForTesting);
        Assert.Single(second.LabelPlanForTesting.Placements);
        Assert.Contains(Render(second), p => p.Green > 240 && p.Red < 15);
        var allCalls = ReferenceEquals(resolver, targetResolver) ? resolver.Calls.ToArray()
            : resolver.Calls.Concat(targetResolver.Calls).ToArray();
        Assert.Equal(change is "camera" or "failed-content" ? 1 : change == "failed-start" ? 3 : 2, allCalls.Length);
        Assert.All(allCalls, call =>
        {
            Assert.Equal("glyph/{fontstack}/{range}", call.OriginalReference);
            Assert.Equal("base", call.Base.Value);
            Assert.Equal(new[] { "Test" }, call.FontStack);
            Assert.Equal("0-255", call.Range);
        });
        Assert.Equal(GlyphPbf(65), resolver.Bytes);
        output.WriteLine($"change={change}; runtimeChanged=true; completedGlyphFetches={allCalls.Length}; real glyph pixels verified before/after; network=0");
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RecoveryBetweenCaptureAndNotificationDoesNotReportStaleFailure()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["tile"]}},"layers":[
            {"id":"land","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var source = new RecoveringSource();
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        await using var session = new MultiSourceMapSession(view);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new CountingGlyphAssets { Retry = new() }),
            [MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", source)]);
        var dispatchHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        // Keep the dispatcher inside its first callback so recovery cannot advance the sequence.
        session.FrameInvalidated += (_, _) =>
        {
            dispatchHeld.TrySetResult();
            resumeDispatch.Task.Wait(timeout);
        };
        try
        {
            session.Start();
            await dispatchHeld.Task.WaitAsync(timeout);
            await source.RetryStarted.Task.WaitAsync(timeout);
            var branch = Assert.Single(session.BranchesForTesting);
            var handle = branch.Handle!;
            var tile = branch.Targets.First().Tile;
            Assert.Equal(TileLoadOutcomeKind.TransientFailure, handle.TryAcquire(tile).Outcome.Kind);
            session.AfterBranchCaptureForTesting = () =>
            {
                captured.TrySetResult();
                if (!resumeFrame.Task.Wait(timeout)) throw new TimeoutException("Old capture held");
            };
            int failures = 0;
            var old = Task.Run(() => session.TryAcquireFrameWithLoadObservation(_ => Interlocked.Increment(ref failures)));
            await captured.Task.WaitAsync(timeout);
            source.Release.TrySetResult();
            await Until(() =>
            {
                var result = handle.TryAcquire(tile);
                using var lease = result.Lease;
                return result.IsReady;
            }, "tile recovered before failure decision");
            resumeFrame.TrySetResult();
            using var stale = await old.WaitAsync(timeout);
            Assert.Null(stale);
            Assert.Equal(0, failures);
            session.AfterBranchCaptureForTesting = null;
            resumeDispatch.TrySetResult();
            await Until(() => !session.IsInvalidationDispatcherRunningForTesting, "redraw dispatched");
            using var current = session.TryAcquireFrameWithLoadObservation(_ => Interlocked.Increment(ref failures));
            Assert.NotNull(current);
            Assert.True(current.IsComplete);
            Assert.Empty(current.LoadFailures!);
            Assert.Equal(0, failures);
        }
        finally
        {
            source.Release.TrySetResult();
            resumeFrame.TrySetResult();
            resumeDispatch.TrySetResult();
        }
    }

    private sealed class RecoveringSource : IMvtTileSource
    {
        private readonly FixedSource _source = new();
        private int _calls;
        internal readonly TaskCompletionSource RetryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MvtTileSourceDescriptor Descriptor => _source.Descriptor;
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                return MvtFetchResult.FromTransientFailure(tile, new FailureInfo("temporary"));
            RetryStarted.TrySetResult();
            await Release.Task.WaitAsync(token);
            return await _source.FetchAsync(tile, token);
        }
    }

    private sealed class CountingGlyphAssets : IStyleAssetResolver, IRetrySource
    {
        public MapRetry? Retry { get; init; }
        internal readonly byte[] Bytes = GlyphPbf(65);
        internal readonly ConcurrentQueue<GlyphAssetBindingRequest> Calls = new();
        internal Func<ValueTask<StyleAssetResult>>? Fetch;
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Enqueue(request);
            return Fetch?.Invoke() ?? ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(Bytes));
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token)
            => throw new InvalidOperationException("No sprite in the one-glyph reproduction.");
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("normal")]
    [InlineData("separated-success")]
    [InlineData("BeginLabelFrame")]
    [InlineData("DrawLabels")]
    [InlineData("geometry-dispose")]
    [InlineData("label-dispose")]
    [InlineData("draw-and-dispose")]
    [InlineData("obsolete")]
    [InlineData("obsolete-cleanup-fault")]
    [InlineData("obsolete-cache-hit")]
    [InlineData("obsolete-after-cache-publish")]
    [InlineData("obsolete-before-begin")]
    [InlineData("obsolete-presentation-fault")]
    [InlineData("obsolete-deferred-cleanup-fault")]
    public async Task PointTextAndIconCompleteRenderAndStopFetchingThroughRealSession(string renderCase)
    {
        const string json = """
            {"version":8,"glyphs":"glyph/{fontstack}/{range}","sprite":"sprite","sources":{"a":{"type":"vector","tiles":["tile"]}},"layers":[
            {"id":"land","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
            {"id":"letter-a","type":"symbol","source":"a","source-layer":"points","layout":{"text-field":"A","text-font":["Test"],"text-size":24,"text-offset":[-3,0]},"paint":{"text-color":"#00ff00"}},
            {"id":"letter-b","type":"symbol","source":"a","source-layer":"points","layout":{"text-field":"Ā","text-font":["Test"],"text-size":24,"text-offset":[3,0]},"paint":{"text-color":"#0000ff"}},
            {"id":"marker","type":"symbol","source":"a","source-layer":"points","layout":{"icon-image":"marker","icon-offset":[0,50]}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Empty(context.Style.Diagnostics);
        var resolver = new ControlledAssets();
        var source = new FixedSource();
        var sink = new DiagnosticSink();
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        await using var session = new MultiSourceMapSession(view);
        var delivered = new ConcurrentQueue<(long Generation, long Submission, long Sequence)>();
        session.FrameInvalidated += (_, e) => delivered.Enqueue((e.Generation, e.SubmissionRevision, e.Sequence));
        var collector = new LabelPathDiagnosticCollector();
        var queue = new DrawQueue();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver, 0, 0, sink),
                [MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", source)]);
            session.StartWithCorrelation(new R0SubmissionCorrelation(
                new R0RequestKey(1, new MapCamera(new LngLat(0, 0), 0), new MapViewport(256, 256, 1)),
                queue, new R0SubmissionOrigin(1, 1)));
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !session.IsInvalidationDispatcherRunningForTesting, "tile notifications drained");
            var branch = Assert.Single(session.BranchesForTesting);
            var submission = branch.CurrentSubmission;
            var target = Assert.Single(submission.Targets);
            var acquired = submission.Handle!.TryAcquire(target.Tile);
            using var lease = acquired.Lease;
            Assert.True(acquired.IsReady);
            Assert.NotNull(lease);
            using var pin = lease.AcquireDrawPin();
            var prepared = Assert.IsType<PreparedSymbolTileData>(pin.Raw.PreparedSymbols);
            Assert.Equal(2, prepared.RequestCount);
            Assert.Equal(1, source.Calls);
            output.WriteLine("tile: 1/1 Ready, actual MVT decode and prepare reached");
            using (var waiting = session.TryAcquireFrame())
            {
                Assert.NotNull(waiting);
                Assert.False(waiting.IsComplete);
            }
            await Until(() => resolver.Calls.Count == 3, "two glyph ranges and sprite JSON requested");
            Assert.Equal(new[] { "glyph:0-255", "glyph:256-511", "sprite:Json" }, resolver.Calls.Order());
            var runtime = session.RuntimeForTesting!;
            var generation = session.Generation;
            var revision = session.SubmissionRevision;
            foreach (var cp in new[] { 65, 256 })
            {
                var before = session.InvalidationSequence;
                resolver.Release($"glyph:{GlyphAssetManager.GenerateRange(cp)}", GlyphPbf((uint)cp));
                await Until(() => runtime.TryGetGlyph(prepared, ["Test"], cp, out _)
                    && delivered.Any(e => e.Generation == generation && e.Submission == revision && e.Sequence > before)
                    && !session.IsInvalidationDispatcherRunningForTesting, $"glyph {cp} Ready and notification delivered");
                Assert.False(runtime.TryGetGlyphFailure(prepared.GetRequest(cp == 65 ? 0 : 1), out _));
                output.WriteLine($"glyph {cp}: Ready, completion notification delivered");
            }
            resolver.Release("sprite:Json", Encoding.UTF8.GetBytes(
                "{\"marker\":{\"x\":0,\"y\":0,\"width\":8,\"height\":8,\"pixelRatio\":1}}"));
            await Until(() => resolver.Calls.Count == 4, "sprite PNG requested");
            Assert.Equal("sprite:Png", resolver.Calls.Last());
            var spriteBefore = session.InvalidationSequence;
            resolver.Release("sprite:Png", SpritePng());
            await Until(() => runtime.TryGetSprite(prepared, SpritePixelRatio.OneX, "marker", out _)
                && delivered.Any(e => e.Generation == generation && e.Submission == revision && e.Sequence > spriteBefore)
                && !session.IsInvalidationDispatcherRunningForTesting, "atlas Ready and completion notification delivered");
            Assert.False(runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out _));
            Assert.False(runtime.HasAssetWorkInFlight);
            Assert.Empty(sink.Events);
            output.WriteLine("sprite: marker Ready; all known completion notifications drained; failure=0");

            using var frame = session.TryAcquireFrame();
            Assert.NotNull(frame);
            Assert.True(frame.IsComplete);
            Assert.Equal(generation, frame.Generation);
            Assert.Equal(revision, frame.SubmissionRevision);
            if (renderCase != "normal")
            {
                VerifyFreshSeparatedTerminal(frame, renderCase, collector, queue);
                return;
            }
            var placements = frame.LabelPlanForTesting.Placements;
            Assert.Equal(3, placements.Count);
            Assert.Equal(new[] { 65, 256 }, placements.SelectMany(p => p.Glyphs).Select(g => g.CodePoint).Order());
            Assert.Single(placements, p => p.Icon is not null);
            Assert.Equal(2, placements.Count(p => p.Glyphs.Count == 1));
            var letterA = Assert.Single(placements, p => p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == "letter-a"));
            var letterB = Assert.Single(placements, p => p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == "letter-b"));
            var marker = Assert.Single(placements, p => p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == "marker"));
            Assert.Equal(LabelRole.Text, Assert.Single(letterA.DiagnosticLabels).Role);
            Assert.Equal(LabelRole.Text, Assert.Single(letterB.DiagnosticLabels).Role);
            Assert.Equal(65, Assert.Single(letterA.Glyphs).CodePoint);
            Assert.Equal(256, Assert.Single(letterB.Glyphs).CodePoint);
            Assert.Null(letterA.Icon);
            Assert.Null(letterB.Icon);
            Assert.Equal(LabelRole.Icon, Assert.Single(marker.DiagnosticLabels).Role);
            Assert.Empty(marker.Glyphs);
            Assert.NotNull(marker.Icon);
            Assert.Equal("marker", marker.Icon.Name);
            Assert.Equal(SpritePixelRatio.OneX, marker.Icon.PixelRatio);
            Assert.Equal(8, marker.Icon.WidthLogical);
            Assert.Equal(8, marker.Icon.HeightLogical);
            Assert.False(session.IsInvalidationDispatcherRunningForTesting);
            Assert.False(runtime.HasAssetWorkInFlight);
            Assert.Equal(4, resolver.Calls.Count);
            var baseline = session.InvalidationSequence;
            var pixels = Render(frame);
            Assert.Contains(pixels, p => p.Red > 240 && p.Green < 15 && p.Blue < 15);
            Assert.Contains(pixels, p => p.Green > 240 && p.Red < 15 && p.Blue < 15);
            Assert.Contains(pixels, p => p.Blue > 240 && p.Red < 15 && p.Green < 15);
            Assert.Contains(pixels, p => p.Red > 240 && p.Blue > 240 && p.Green < 15);
            // Fixed anchor is (128,128), offsets are -72/+72 X and +50 Y.
            AssertRegion(pixels, 40, 100, 75, 150, p => p.Green > 240 && p.Red < 15 && p.Blue < 15);
            AssertRegion(pixels, 180, 100, 220, 150, p => p.Blue > 240 && p.Red < 15 && p.Green < 15);
            AssertRegion(pixels, 120, 170, 136, 186, p => p.Red > 240 && p.Blue > 240 && p.Green < 15);
            Assert.InRange(letterA.ScreenPosition.X + Assert.Single(letterA.Glyphs).BaselineX, 40, 75);
            Assert.InRange(letterB.ScreenPosition.X + Assert.Single(letterB.Glyphs).BaselineX, 180, 220);
            Assert.InRange(marker.ScreenPosition.Y + marker.Icon.DrawTop, 170, 186);
            VerifySeparatedRendering(frame, pixels);
            for (var index = 0; index < 10; index++)
            {
                using var next = session.TryAcquireFrame();
                Assert.Null(next);
                Assert.Equal(pixels, Render(frame));
                Assert.Equal(baseline, session.InvalidationSequence);
                Assert.False(runtime.HasAssetWorkInFlight);
                Assert.Equal(4, resolver.Calls.Count);
                Assert.Equal(1, source.Calls);
            }
            Assert.Empty(sink.Events);
            output.WriteLine("complete=true; plan=A/Ā/marker; geometry/text/icon pixels verified; 10 idle repetitions: no new fetch/invalidation/candidate");
        }
        finally
        {
            resolver.CancelAll();
            try { await session.DisposeAsync(); }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
            }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SessionDoesNotRequestCapacityExcludedPointText()
        => await VerifyPointTextWorkingSet(useDefaultCapacity: false);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DefaultCapacitySelectsCompletesAndDrawsAll65PointTextRanges()
        => await VerifyPointTextWorkingSet(useDefaultCapacity: true);

    private async Task VerifyPointTextWorkingSet(bool useDefaultCapacity)
    {
        // Same one-tile geometry/icon fixture; only point text demand is expanded.
        var layers = new List<object>
        {
            new Dictionary<string, object> { ["id"] = "land", ["type"] = "fill", ["source"] = "a",
                ["source-layer"] = "land", ["paint"] = new Dictionary<string, object> { ["fill-color"] = "#ff0000" } },
        };
        for (var index = 0; index < 65; index++)
            layers.Add(new Dictionary<string, object>
            {
                ["id"] = $"letter-{index}", ["type"] = "symbol", ["source"] = "a", ["source-layer"] = "points",
                ["layout"] = new Dictionary<string, object>
                {
                    ["text-field"] = char.ConvertFromUtf32(65 + index * 256), ["text-font"] = new[] { "Test" },
                    ["text-size"] = 12, ["symbol-z-order"] = "source",
                    ["text-offset"] = new[] { (-100.0 + index % 9 * 24) / 12, (-100.0 + index / 9 * 24) / 12 },
                },
                ["paint"] = new Dictionary<string, object> { ["text-color"] = "#00ff00" },
            });
        layers.Add(new Dictionary<string, object> { ["id"] = "marker", ["type"] = "symbol", ["source"] = "a",
            ["source-layer"] = "points", ["layout"] = new Dictionary<string, object> { ["icon-image"] = "marker", ["icon-offset"] = new[] { 0, 100 } } });
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 8, glyphs = "glyph/{fontstack}/{range}", sprite = "sprite",
            sources = new { a = new { type = "vector", tiles = new[] { "tile" } } }, layers,
        });
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Empty(context.Style.Diagnostics);
        var resolver = new ControlledAssets();
        var source = new FixedSource();
        var sink = new DiagnosticSink();
        var collector = new LabelPathDiagnosticCollector();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        await using var session = useDefaultCapacity
            ? new MultiSourceMapSession(view)
            : new MultiSourceMapSession(view, glyphOptions: new GlyphAssetManagerOptions { MaxReadyEntries = 64 });
        var delivered = new ConcurrentQueue<(long Generation, long Submission, long Sequence)>();
        session.FrameInvalidated += (_, e) => delivered.Enqueue((e.Generation, e.SubmissionRevision, e.Sequence));
        try
        {
            session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver, 0, 0, sink),
                [MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", source)]);
            session.Start();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !session.IsInvalidationDispatcherRunningForTesting, "tile notifications drained");
            var submission = Assert.Single(session.BranchesForTesting).CurrentSubmission;
            var acquired = submission.Handle!.TryAcquire(Assert.Single(submission.Targets).Tile);
            using var lease = acquired.Lease;
            Assert.True(acquired.IsReady);
            Assert.NotNull(lease);
            using var pin = lease.AcquireDrawPin();
            Assert.Equal(65, pin.Raw.PreparedSymbols!.RequestCount);
            if (!useDefaultCapacity) Assert.Equal(64, session.RuntimeForTesting!.GlyphReadyCapacity);
            using (var first = session.TryAcquireFrame())
            {
                Assert.NotNull(first);
                Assert.False(first.IsComplete);
            }
            var excluded = collector.GetSnapshot().SelectMany(p => p.Events)
                .Where(e => e.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded).ToArray();
            if (useDefaultCapacity) Assert.Empty(excluded);
            else
            {
                var exclusion = Assert.Single(excluded);
                Assert.Equal("letter-0", exclusion.Label!.Value.Prepared.StyleLayerId);
                Assert.Equal(LabelRole.Text, exclusion.Label.Value.Role);
            }
            var firstSelected = useDefaultCapacity ? 0 : 1;
            var selectedCount = 65 - firstSelected;
            output.WriteLine($"tile Ready; prepared ranges=65; selected={selectedCount}");
            // All responses remain blocked. Observe the first forbidden admission directly,
            // rather than waiting for a full frame or manufacturing a cache-thrash loop.
            await Until(() => resolver.Calls.Contains("glyph:0-255")
                || resolver.Calls.Count(c => c.StartsWith("glyph:", StringComparison.Ordinal)) == 64,
                "initial glyph flights arrived");
            output.WriteLine($"initial resolver requests={string.Join(',', resolver.Calls.Order())}");
            Assert.Empty(sink.Events);
            if (!useDefaultCapacity) Assert.DoesNotContain("glyph:0-255", resolver.Calls);
            if (!useDefaultCapacity)
                await Until(() => resolver.Calls.Count == 65, "64 selected glyphs and sprite JSON arrived");
            var expectedKeys = Enumerable.Range(firstSelected, selectedCount).Select(index =>
                $"glyph:{GlyphAssetManager.GenerateRange(65 + index * 256)}").Append("sprite:Json").Order().ToArray();
            if (!useDefaultCapacity) Assert.Equal(expectedKeys, resolver.Calls.Order());
            var runtime = session.RuntimeForTesting!;
            var generation = session.Generation;
            var revision = session.SubmissionRevision;
            foreach (var index in Enumerable.Range(firstSelected, selectedCount))
            {
                var cp = 65 + index * 256;
                await Until(() => resolver.Calls.Contains($"glyph:{GlyphAssetManager.GenerateRange(cp)}"), "selected range requested");
                var before = session.InvalidationSequence;
                // A 4px source retains interior SDF coverage at half-pixel destinations.
                resolver.Release($"glyph:{GlyphAssetManager.GenerateRange(cp)}", GlyphPbf((uint)cp, bitmapSize: 4));
                await Until(() => runtime.TryGetGlyph(pin.Raw.PreparedSymbols!, ["Test"], cp, out _)
                    && delivered.Any(e => e.Generation == generation && e.Submission == revision && e.Sequence > before)
                    && !session.IsInvalidationDispatcherRunningForTesting, $"selected glyph {cp} notification delivered");
            }
            await Until(() => resolver.Calls.Count == selectedCount + 1, "selected glyph ranges and sprite JSON requested");
            Assert.Equal(expectedKeys, resolver.Calls.Order());
            resolver.Release("sprite:Json", Encoding.UTF8.GetBytes(
                "{\"marker\":{\"x\":0,\"y\":0,\"width\":8,\"height\":8,\"pixelRatio\":1}}"));
            await Until(() => resolver.Calls.Contains("sprite:Png"), "PNG requested");
            var spriteBefore = session.InvalidationSequence;
            resolver.Release("sprite:Png", SpritePng());
            await Until(() => runtime.TryGetSprite(pin.Raw.PreparedSymbols!, SpritePixelRatio.OneX, "marker", out _)
                && delivered.Any(e => e.Generation == generation && e.Submission == revision && e.Sequence > spriteBefore)
                && !session.IsInvalidationDispatcherRunningForTesting, "selected frame asset notifications drained");
            Assert.False(runtime.HasAssetWorkInFlight);
            Assert.Empty(sink.Events);
            using var complete = session.TryAcquireFrame();
            Assert.NotNull(complete);
            Assert.True(complete.IsComplete);
            var placements = complete.LabelPlanForTesting.Placements;
            // Complete the ordinary diagnostic presentation scope before reading
            // its immutable snapshot. No collision or frame state is substituted.
            _ = Render(complete);
            var currentEvents = collector.GetSnapshot().SelectMany(p => p.Events)
                .Where(e => e.HostingFrame == complete.HostingFrame).ToArray();
            Assert.DoesNotContain(currentEvents, e => e.Reason == LabelDiagnosticReason.CollisionBlocked);
            foreach (var e in currentEvents.Where(e => e.Reason == LabelDiagnosticReason.CollisionBlocked))
                output.WriteLine($"collision label={e.Label?.Prepared.StyleLayerId}/{e.Label?.Role} blocker={e.BlockingLabel?.Prepared.StyleLayerId}/{e.BlockingLabel?.Role}");
            foreach (var index in Enumerable.Range(firstSelected, selectedCount).Where(index => !placements.Any(p =>
                         p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == $"letter-{index}"))))
            {
                var reasons = currentEvents.Where(e => e.Label?.Prepared.StyleLayerId == $"letter-{index}")
                    .Select(e => e.Reason).Distinct();
                output.WriteLine($"missing=letter-{index}; anchor=({28 + index % 9 * 24},{28 + index / 9 * 24}); reasons={string.Join(',', reasons)}");
            }
            Assert.Equal(selectedCount + 1, placements.Count);
            var pixels = Render(complete);
            foreach (var index in Enumerable.Range(firstSelected, selectedCount))
            {
                var label = Assert.Single(placements, p => p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == $"letter-{index}"));
                Assert.Equal(LabelRole.Text, Assert.Single(label.DiagnosticLabels).Role);
                Assert.Equal(65 + index * 256, Assert.Single(label.Glyphs).CodePoint);
                Assert.Null(label.Icon);
                var anchorX = 28 + index % 9 * 24;
                var anchorY = 28 + index / 9 * 24;
                var command = Assert.Single(label.Glyphs);
                var scale = label.TextSizeLogical / 24.0;
                var left = label.ScreenPosition.X + command.BaselineX + command.Left * scale;
                var top = label.ScreenPosition.Y + command.BaselineY - command.Top * scale;
                var right = left + command.BitmapWidth * scale;
                var bottom = top + command.BitmapHeight * scale;
                Assert.InRange(left, anchorX - 8, anchorX + 8);
                Assert.InRange(right, anchorX - 8, anchorX + 8);
                // Size 12, center anchor: baseline -8.5, top 0 and height 4
                // give ink Y [anchorY-8.5, anchorY-6.5]. Keep 16px disjoint regions.
                Assert.InRange(top, anchorY - 10, anchorY + 6);
                Assert.InRange(bottom, anchorY - 10, anchorY + 6);
                var greenPixels = Enumerable.Range(anchorY - 10, 16).SelectMany(y =>
                    Enumerable.Range(anchorX - 8, 16).Select(x => (X: x, Y: y, Color: pixels[y * 256 + x])))
                    .Where(p => p.Color.Green > 0).ToArray();
                Assert.NotEmpty(greenPixels);
                foreach (var pixel in greenPixels)
                {
                    // Support is the set of pixel cells intersecting the destination rect,
                    // confined to this glyph's independent, non-overlapping fixture region.
                    Assert.True(pixel.X < right && pixel.X + 1 > left && pixel.Y < bottom && pixel.Y + 1 > top);
                    Assert.Equal(0, pixel.Color.Blue);
                    Assert.Equal(255, pixel.Color.Red + pixel.Color.Green);
                    Assert.Equal(255, pixel.Color.Alpha);
                }
            }
            if (!useDefaultCapacity)
                Assert.DoesNotContain(placements, p => p.DiagnosticLabels.Any(d => d.Prepared.StyleLayerId == "letter-0"));
            Assert.DoesNotContain(currentEvents, e => useDefaultCapacity
                && e.Reason == LabelDiagnosticReason.TextWorkingSetCapacityExcluded);
            var marker = Assert.Single(placements, p => p.Icon is not null);
            Assert.Equal("marker", Assert.Single(marker.DiagnosticLabels).Prepared.StyleLayerId);
            Assert.Equal("marker", marker.Icon!.Name);
            AssertRegion(pixels, 120, 220, 136, 236, p => p.Red > 240 && p.Blue > 240 && p.Green < 15);
            AssertRegion(pixels, 0, 0, 16, 16, p => p.Red > 240 && p.Blue < 15 && p.Green < 15);
            Assert.False(session.IsInvalidationDispatcherRunningForTesting);
            var baseline = session.InvalidationSequence;
            for (var index = 0; index < 10; index++)
            {
                using var next = session.TryAcquireFrame();
                Assert.Null(next);
                Assert.Equal(pixels, Render(complete));
                Assert.Equal(baseline, session.InvalidationSequence);
                Assert.Equal(selectedCount + 2, resolver.Calls.Count);
                if (!useDefaultCapacity) Assert.DoesNotContain("glyph:0-255", resolver.Calls);
                Assert.False(runtime.HasAssetWorkInFlight);
            }
            Assert.Empty(sink.Events);
            output.WriteLine($"selected {selectedCount}: Ready/identity-codepoint/region pixels/complete verified; 10 idle repetitions stable");
        }
        finally
        {
            resolver.CancelAll();
            try { await session.DisposeAsync(); }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
            }
        }
    }

    private static async Task Until(Func<bool> condition, string stage)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(stage);
            await Task.Delay(5);
        }
    }

    private static void VerifyFreshSeparatedTerminal(MultiSourceMapFrame frame, string renderCase,
        LabelPathDiagnosticCollector collector, DrawQueue queue)
    {
        if (renderCase is "obsolete-cache-hit" or "obsolete-after-cache-publish" or "obsolete-before-begin")
        {
            using var cachedGeometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var cachedLabels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            if (renderCase == "obsolete-cache-hit") frame.RenderSeparated(cachedGeometry, cachedLabels);
            var oldObserver = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
            var stages = new List<string>();
            var cacheObsolete = renderCase == "obsolete-before-begin";
            try
            {
                MultiSourceMapFrame.GeometryRasterPathObserverForTesting = stage =>
                {
                    stages.Add(stage);
                    if (stage == (renderCase == "obsolete-cache-hit" ? "Hit" : "Published")) cacheObsolete = true;
                };
                var before = queue.Events.Count;
                Assert.Throws<ObsoleteFrameRenderException>(() => frame.RenderSeparated(cachedGeometry, cachedLabels, () => cacheObsolete));
                var attempt = queue.Events.Skip(before).ToArray();
                Assert.Single(attempt, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                Assert.Single(attempt, e => e.Kind == R0InternalEventKind.SkiaDrawAborted);
                Assert.DoesNotContain(attempt, e => e.Kind is R0InternalEventKind.DrawFault or R0InternalEventKind.SkiaDrawCompleted);
                Assert.False(cachedGeometry.IsFrameActive); Assert.False(cachedLabels.IsFrameActive);
                stages.Clear();
                MultiSourceMapFrame.GeometryRasterPathObserverForTesting = stages.Add;
                frame.RenderSeparated(cachedGeometry, cachedLabels);
                Assert.Contains(renderCase == "obsolete-before-begin" ? "Published" : "Hit", stages);
                Assert.DoesNotContain("StaleRegistrationRejected", stages);
            }
            finally { MultiSourceMapFrame.GeometryRasterPathObserverForTesting = oldObserver; }
            return;
        }
        var primary = new InvalidOperationException("primary draw");
        var cleanup = new InvalidOperationException("restore failure");
        RestoreFaultAdapter? geometryAdapter = null, labelAdapter = null;
        using var geometry = SkiaRenderSurface.CreateOwnedForTesting(
            SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul))!,
            canvas => geometryAdapter = new RestoreFaultAdapter(canvas, cleanup));
        using var labels = SkiaRenderSurface.CreateOwnedForTesting(
            SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul))!,
            canvas => labelAdapter = new RestoreFaultAdapter(canvas, cleanup));
        geometry.OwnedSurface!.Canvas.Clear(SKColors.Transparent);
        labels.OwnedSurface!.Canvas.Clear(SKColors.Transparent);
        // The wrapper retains real pixels but the public Canvas getter intentionally does not
        // unwrap it. Geometry uses the canonical fallback, not the normal raster-cache hit path.
        geometryAdapter!.FailFrameRestore = renderCase is "geometry-dispose" or "obsolete-cleanup-fault";
        labelAdapter!.FailFrameRestore = renderCase is "label-dispose" or "draw-and-dispose";
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var priorCleanup = MultiSourceMapFrame.CleanupStageObserverForTesting;
        var cleanupStages = new List<string>();
        var presentationCalls = 0;
        var obsolete = false;
        try
        {
            if (renderCase == "obsolete-presentation-fault")
                frame.AfterPresentationTerminalForTesting = () => { presentationCalls++; throw primary; };
            if (renderCase is "obsolete-presentation-fault" or "obsolete-deferred-cleanup-fault")
                MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
                {
                    cleanupStages.Add(stage);
                    if (renderCase == "obsolete-deferred-cleanup-fault" && stage == "DisposeLabelPlan") throw cleanup;
                };
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage == renderCase || (renderCase == "draw-and-dispose" && stage == "DrawLabels")) throw primary;
                if (renderCase.StartsWith("obsolete", StringComparison.Ordinal) && stage == "DrawTileLayerSlice") obsolete = true;
                if (obsolete && renderCase is "obsolete-presentation-fault" or "obsolete-deferred-cleanup-fault")
                    frame.Dispose(); // Same render thread: requests deferred ownership cleanup, not a wait.
            };
            if (renderCase is "obsolete-presentation-fault" or "obsolete-deferred-cleanup-fault")
                Assert.Same(renderCase == "obsolete-presentation-fault" ? primary : cleanup,
                    Assert.Throws<InvalidOperationException>(() => frame.RenderSeparated(geometry, labels, () => obsolete)));
            else if (renderCase == "obsolete")
                Assert.Throws<ObsoleteFrameRenderException>(() => frame.RenderSeparated(geometry, labels, () => obsolete));
            else if (renderCase == "obsolete-cleanup-fault")
                Assert.Same(cleanup, Assert.Throws<InvalidOperationException>(() => frame.RenderSeparated(geometry, labels, () => obsolete)));
            else if (renderCase == "separated-success") frame.RenderSeparated(geometry, labels);
            else
            {
                var expected = renderCase is "geometry-dispose" or "label-dispose" ? cleanup : primary;
                Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => frame.RenderSeparated(geometry, labels)));
            }
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = prior;
            MultiSourceMapFrame.CleanupStageObserverForTesting = priorCleanup;
            frame.AfterPresentationTerminalForTesting = null;
        }
        Assert.False(geometry.IsFrameActive); Assert.False(labels.IsFrameActive);
        Assert.Equal(renderCase is "geometry-dispose" or "obsolete-cleanup-fault", geometry.IsFaulted);
        Assert.Equal(renderCase is "label-dispose" or "draw-and-dispose", labels.IsFaulted);
        var events = queue.Events.Where(e => e.HostingFrame == frame.HostingFrame).ToArray();
        Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
        var terminal = Assert.Single(events, e => e.Kind is R0InternalEventKind.SkiaDrawCompleted
            or R0InternalEventKind.DrawFault or R0InternalEventKind.SkiaDrawAborted);
        Assert.Equal(renderCase == "separated-success" ? R0InternalEventKind.SkiaDrawCompleted
            : renderCase == "obsolete" ? R0InternalEventKind.SkiaDrawAborted : R0InternalEventKind.DrawFault, terminal.Kind);
        var expectedReason = renderCase switch
        {
            "separated-success" => LabelPresentationTerminalReason.RenderCompleted,
            "BeginLabelFrame" or "geometry-dispose" or "obsolete" or "obsolete-cleanup-fault"
                or "obsolete-presentation-fault" or "obsolete-deferred-cleanup-fault"
                => LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels,
            _ => LabelPresentationTerminalReason.LabelDrawFailed,
        };
        var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles, b => b.HostingFrame == frame.HostingFrame);
        Assert.Equal(expectedReason, bundle.PresentationSnapshot.TerminalReason);
        if (renderCase is "obsolete-presentation-fault" or "obsolete-deferred-cleanup-fault")
        {
            Assert.Equal(renderCase == "obsolete-presentation-fault" ? 1 : 0, presentationCalls);
            Assert.Contains("DisposeLabelPlan", cleanupStages);
            Assert.Contains("DisposeTileLease", cleanupStages);
            Assert.Contains("CompletePresentation", cleanupStages);
            var gate = typeof(MultiSourceMapFrame).GetField("_renderActive",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.False((bool)gate.GetValue(frame)!);
            Assert.Throws<ObjectDisposedException>(() => frame.RenderSeparated(geometry, labels));
            var completed = cleanupStages.ToArray();
            frame.Dispose();
            Assert.Equal(completed, cleanupStages);
            return;
        }
        // Failed output targets are never reused. Verify frame gate recovery on fresh normal target.
        var pixels = Render(frame);
        Assert.Contains(pixels, p => p.Green > 240 && p.Red < 15);
    }

    private sealed class DrawQueue : IR0InternalEventQueue
    {
        internal ConcurrentQueue<R0InternalEvent> Events { get; } = new();
        public bool TryWrite(in R0InternalEvent value) { Events.Enqueue(value); return true; }
        public void RecordProducerFailure(Exception exception) => throw new InvalidOperationException("Unexpected diagnostic producer failure", exception);
        public void RecordRequestCorrelationLoss(long count) => throw new InvalidOperationException("Unexpected correlation loss");
    }

    private sealed class RestoreFaultAdapter(SKCanvas canvas, Exception failure) : ICanvasAdapter
    {
        private readonly ICanvasAdapter _inner = new SkiaCanvasAdapter(canvas);
        internal bool FailFrameRestore { get; set; }
        public int Save() => _inner.Save();
        public void RestoreToCount(int count)
        {
            if (FailFrameRestore && count == 1)
            {
                FailFrameRestore = false;
                throw failure;
            }
            _inner.RestoreToCount(count);
        }
        public void Translate(float x, float y) => _inner.Translate(x, y);
        public void Scale(float scale) => _inner.Scale(scale);
        public void RotateDegrees(float degrees) => _inner.RotateDegrees(degrees);
        public void ClipRect(float left, float top, float right, float bottom) => _inner.ClipRect(left, top, right, bottom);
        public void DrawPath(SKPath path, SKPaint paint) => _inner.DrawPath(path, paint);
        public void Clear(SKColor color) => _inner.Clear(color);
        public void DrawImage(SKImage image, SKRect source, SKRect destination, SKSamplingOptions sampling, SKPaint paint) => _inner.DrawImage(image, source, destination, sampling, paint);
        public void Concat(SKMatrix matrix) => _inner.Concat(matrix);
        public SKMatrix TotalMatrix => _inner.TotalMatrix;
        public bool IsClipRect => _inner.IsClipRect;
        public SKRectI DeviceClipBounds => _inner.DeviceClipBounds;
        public int SaveCount => _inner.SaveCount;
    }

    private void VerifySeparatedRendering(MultiSourceMapFrame frame, SKColor[] normal)
    {
        using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        using var wrongSize = SkiaRenderSurface.CreateOwned(32, 32);
        geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
        Assert.Throws<ArgumentException>(() => frame.RenderSeparated(geometry, geometry));
        Assert.Throws<ArgumentException>(() => frame.RenderSeparated(geometry, wrongSize));
        labels.Canvas.Translate(1, 0);
        Assert.Throws<ArgumentException>(() => frame.RenderSeparated(geometry, labels));
        labels.Canvas.ResetMatrix();
        var stages = new List<string>();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
            using (var hole = new SKPath { FillType = SKPathFillType.EvenOdd })
            {
                hole.AddRect(SKRect.Create(256, 256));
                hole.AddCircle(128, 128, 16);
                var save = labels.Canvas.Save();
                try
                {
                    labels.Canvas.ClipPath(hole);
                    Assert.Equal(SKRectI.Create(256, 256), labels.Canvas.DeviceClipBounds);
                    Assert.False(labels.Canvas.IsClipRect);
                    Assert.Throws<ArgumentException>(() => frame.RenderSeparated(geometry, labels));
                    Assert.Empty(stages);
                    using var untouched = geometry.OwnedSurface!.Snapshot();
                    using var pixels = untouched.PeekPixels(); Assert.NotNull(pixels);
                    for (var y = 0; y < 256; y++) for (var x = 0; x < 256; x++)
                        Assert.Equal((byte)0, pixels.GetPixelColor(x, y).Alpha);
                }
                finally { labels.Canvas.RestoreToCount(save); }
            }
            frame.RenderSeparated(geometry, labels);
            Assert.Equal(1, stages.Count(s => s == "BeginFrame"));
            Assert.Equal(1, stages.Count(s => s == "BeginLabelFrame"));
            Assert.Equal(1, stages.Count(s => s == "DrawLabels"));
            using var gi = geometry.OwnedSurface!.Snapshot();
            using var li = labels.OwnedSurface!.Snapshot();
            using var gp = gi.PeekPixels(); using var lp = li.PeekPixels();
            Assert.NotNull(gp); Assert.NotNull(lp);
            var geometryPixels = new SKColor[256 * 256]; var labelPixels = new SKColor[256 * 256];
            for (var y = 0; y < 256; y++) for (var x = 0; x < 256; x++)
            {
                geometryPixels[y * 256 + x] = gp.GetPixelColor(x, y);
                labelPixels[y * 256 + x] = lp.GetPixelColor(x, y);
            }
            Assert.Contains(geometryPixels, p => p.Red > 240 && p.Green < 15 && p.Blue < 15);
            Assert.DoesNotContain(geometryPixels, p => p.Green > 240 || p.Blue > 240);
            Assert.DoesNotContain(labelPixels, p => p.Red > 240 && p.Green < 15 && p.Blue < 15);
            AssertRegion(labelPixels, 40, 100, 75, 150, p => p.Green > 240 && p.Red < 15);
            AssertRegion(labelPixels, 180, 100, 220, 150, p => p.Blue > 240 && p.Red < 15);
            AssertRegion(labelPixels, 120, 170, 136, 186, p => p.Red > 240 && p.Blue > 240 && p.Green < 15);
            using var composed = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            composed.Canvas.Clear(SKColors.White); composed.Canvas.DrawImage(gi, 0, 0); composed.Canvas.DrawImage(li, 0, 0);
            composed.Canvas.Flush();
            using var ci = composed.OwnedSurface!.Snapshot(); using var cp = ci.PeekPixels(); Assert.NotNull(cp);
            var changed = 0; var max = 0;
            for (var y = 0; y < 256; y++) for (var x = 0; x < 256; x++)
            {
                var a = normal[y * 256 + x]; var b = cp.GetPixelColor(x, y);
                if (a != b) changed++;
                max = Math.Max(max, Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue))));
            }
            output.WriteLine($"SEPARATED_RENDER composition_changed_pixels={changed} max_RGB_delta={max}; component presence/position verified, not generic quality equivalence");

            foreach (var failureStage in new[] { "BeginLabelFrame", "DrawLabels" })
            {
                var injected = new InvalidOperationException(failureStage);
                MultiSourceMapFrame.RenderStageObserverForTesting = stage => { if (stage == failureStage) throw injected; };
                Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => frame.RenderSeparated(geometry, labels)));
                // Both active frame boundaries must be released even when the pair is unusable.
                Assert.False(geometry.IsFrameActive); Assert.False(labels.IsFrameActive);
                MultiSourceMapFrame.RenderStageObserverForTesting = null;
                Assert.Equal(normal, Render(frame));
            }
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage == "BeginLabelFrame")
                    Assert.Throws<InvalidOperationException>(() => frame.RenderSeparated(geometry, labels));
            };
            geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
            frame.RenderSeparated(geometry, labels);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
    }

    private static SKColor[] Render(MultiSourceMapFrame frame)
    {
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        surface.Canvas.Clear(SKColors.White);
        frame.Render(surface);
        Assert.False(surface.IsFaulted);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        return Enumerable.Range(0, image.Height).SelectMany(y =>
            Enumerable.Range(0, image.Width).Select(x => pixels!.GetPixelColor(x, y))).ToArray();
    }

    private static void AssertRegion(SKColor[] pixels, int left, int top, int right, int bottom, Func<SKColor, bool> matches) =>
        Assert.Contains(Enumerable.Range(top, bottom - top).SelectMany(y =>
            Enumerable.Range(left, right - left).Select(x => pixels[y * 256 + x])), color => matches(color));

    private sealed class DiagnosticSink : IRuntimeDiagnosticSink
    {
        internal ConcurrentQueue<RuntimeDiagnosticEvent> Events { get; } = new();
        public void Report(RuntimeDiagnosticEvent value) => Events.Enqueue(value);
    }

    private sealed class ControlledAssets : IStyleAssetResolver
    {
        internal ConcurrentQueue<string> Calls { get; } = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<StyleAssetResult>> _pending = new();
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        {
            Assert.Equal(new[] { "Test" }, request.FontStack);
            return Request($"glyph:{request.Range}", token);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token)
        {
            Assert.Equal(SpritePixelRatio.OneX, request.PixelRatio);
            return Request($"sprite:{request.ArtifactKind}", token);
        }
        private ValueTask<StyleAssetResult> Request(string key, CancellationToken token)
        {
            var completion = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(_pending.TryAdd(key, completion), $"unexpected repeated request: {key}");
            Calls.Enqueue(key);
            return new(completion.Task.WaitAsync(token));
        }
        internal void Release(string key, byte[] bytes) => Assert.True(_pending[key].TrySetResult(StyleAssetResult.FromFound(bytes)));
        internal void CancelAll() { foreach (var pending in _pending.Values) pending.TrySetCanceled(); }
    }

    private sealed class FixedSource : IMvtTileSource
    {
        internal int Calls;
        public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 0, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var polygon = Message((3, 0, V(3)), (4, 2, new uint[] { 9, 0, 0, 26, 1024, 0, 0, 1024, 1023, 0, 15 }.SelectMany(V).ToArray()));
            var point = Message((3, 0, V(1)), (4, 2, new uint[] { 9, 512, 512 }.SelectMany(V).ToArray()));
            var layer = Message((1, 2, Encoding.UTF8.GetBytes("land")), (2, 2, polygon), (5, 0, V(512)), (15, 0, V(2)));
            var points = Message((1, 2, Encoding.UTF8.GetBytes("points")), (2, 2, point), (5, 0, V(512)), (15, 0, V(2)));
            return ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, Message((3, 2, layer), (3, 2, points))));
        }
    }

    private static byte[] GlyphPbf(uint cp, int bitmapSize = 2)
    {
        var glyph = Message((1, 0, V(cp)), (2, 2, Enumerable.Repeat((byte)255, bitmapSize * bitmapSize).ToArray()),
            (3, 0, V((uint)bitmapSize)), (4, 0, V((uint)bitmapSize)), (7, 0, V(8)));
        return Message((1, 2, Message((1, 2, Encoding.UTF8.GetBytes("Test")), (3, 2, glyph))));
    }

    private static byte[] SpritePng()
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Magenta);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Message(params (uint Field, uint Wire, byte[] Bytes)[] fields) => fields
        .SelectMany(f => V((f.Field << 3) | f.Wire).Concat(f.Wire == 2 ? V((uint)f.Bytes.Length) : []).Concat(f.Bytes)).ToArray();
    private static byte[] V(uint value)
    {
        var bytes = new List<byte>();
        while (value >= 128) { bytes.Add((byte)(value | 128)); value >>= 7; }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }
}
