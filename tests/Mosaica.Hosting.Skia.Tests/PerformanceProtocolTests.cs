using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

/// <summary>
/// Release-protocol measurement for the shared Skia hosting path. The
/// baseline and the new path intentionally use the same prepared tile,
/// resolved text/icon plan, render surface, and draw order. Only ownership of
/// the frame snapshot differs.
/// </summary>
[Collection("MultiSourceMapSessionSerial")]
public sealed class PerformanceProtocolTests(ITestOutputHelper output)
{
    private const int DefaultIterationsPerBatch = 300;
    private const int DefaultBatchesPerSide = 40;
    private const int MaxIterationsPerBatch = 1_200;
    private const int MaxBatchesPerSide = 40;
    // The cap is the historical two-run ABAB/BABA measurement size.  An
    // explicit setting can therefore shorten the run, but can never make a
    // configuration mistake run longer than the established 48,000 frames.
    private const long MaxMeasuredFramesAcrossRuns = 48_000;
    private const int WarmupIterations = 100;
    private const string IterationsEnvironmentVariable = "MOSAICA_PERF_ITERATIONS_PER_BATCH";
    private const string BatchesEnvironmentVariable = "MOSAICA_PERF_BATCHES_PER_SIDE";
    private static readonly IReadOnlyList<bool> AbabOrder = [true, false];
    private static readonly IReadOnlyList<bool> BabaOrder = [false, true];

    [Trait("Category", "E2E")]
    [Fact(Skip = "Manual performance protocol; run explicitly when a fresh measurement is requested.")]
    public async Task ReleaseCommonCoreProtocol_ABABThenBABA_TwoIndependentRuns()
    {
        var options = ManualProtocolOptions.FromEnvironment();
        using var affinity = ProcessorAffinityScope.TryPinSingleCpu();
        var runs = CreateMeasurementRuns();
        var summaries = new List<(MeasurementRunSpec Run, SampleSummary[] Summary)>();
        foreach (var run in runs)
            summaries.Add((run, await RunAsync(run, options)));

        WriteEnvironment(options);
        foreach (var (run, summary) in summaries)
            Write(run.Name, summary[0], summary[1], options);
    }

    [Fact]
    public void A2_ManualBenchmarkIsOptInAndSkippedByDefault()
    {
        var method = typeof(PerformanceProtocolTests).GetMethod(
            nameof(ReleaseCommonCoreProtocol_ABABThenBABA_TwoIndependentRuns),
            BindingFlags.Instance | BindingFlags.Public);
        var fact = method?.GetCustomAttribute<FactAttribute>();
        Assert.NotNull(fact);
        Assert.False(string.IsNullOrWhiteSpace(fact!.Skip));
    }

    [Fact]
    public void A3_ManualConfigurationUsesStableDefaults()
    {
        var options = ManualProtocolOptions.Parse(null, null);

        Assert.Equal(DefaultIterationsPerBatch, options.IterationsPerBatch);
        Assert.Equal(DefaultBatchesPerSide, options.BatchesPerSide);
        Assert.Equal(4L * DefaultIterationsPerBatch * DefaultBatchesPerSide, options.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("default", options.Source);
    }

    [Fact]
    public void A3_ManualConfigurationSupportsPartialEnvironmentOverrides()
    {
        var iterationsOnly = ManualProtocolOptions.Parse("1", null);
        Assert.Equal(1, iterationsOnly.IterationsPerBatch);
        Assert.Equal(DefaultBatchesPerSide, iterationsOnly.BatchesPerSide);
        Assert.Equal(4L * 1 * DefaultBatchesPerSide, iterationsOnly.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", iterationsOnly.Source);

        var batchesOnly = ManualProtocolOptions.Parse(null, "1");
        Assert.Equal(DefaultIterationsPerBatch, batchesOnly.IterationsPerBatch);
        Assert.Equal(1, batchesOnly.BatchesPerSide);
        Assert.Equal(4L * DefaultIterationsPerBatch, batchesOnly.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", batchesOnly.Source);
    }

    [Theory]
    [InlineData("1", "1", 1, 1)]
    [InlineData("300", "40", 300, 40)]
    [InlineData("1200", "10", 1200, 10)]
    public void A3_ManualConfigurationAcceptsValidExplicitValues(
        string iterations,
        string batches,
        int expectedIterations,
        int expectedBatches)
    {
        var options = ManualProtocolOptions.Parse(iterations, batches);

        Assert.Equal(expectedIterations, options.IterationsPerBatch);
        Assert.Equal(expectedBatches, options.BatchesPerSide);
        Assert.Equal(4L * expectedIterations * expectedBatches, options.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", options.Source);
    }

    [Theory]
    [InlineData("0", "40")]
    [InlineData("-1", "40")]
    [InlineData("1201", "10")]
    [InlineData("300", "0")]
    [InlineData("300", "-1")]
    [InlineData("300", "41")]
    [InlineData("1200", "40")]
    [InlineData("not-a-number", "40")]
    [InlineData("300", " ")]
    public void A3_ManualConfigurationRejectsInvalidValues(string iterations, string batches)
    {
        Assert.ThrowsAny<ArgumentException>(() => ManualProtocolOptions.Parse(iterations, batches));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CapturedFrameRendersResolvedLabelsAfterSessionDispose()
    {
        await using var session = CreateSession();
        session.Start();
        MapFrame? frame = null;
        for (var attempt = 0; attempt < 400 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(5);
        }

        Assert.NotNull(frame);
        Assert.True(frame!.HasResolvedLabelPlanForTesting);
        var prepared = AssertPreparedTextAndIconFixture(session);
        Assert.Equal("benchmark", prepared.ResolvedText);
        Assert.Equal(PreparedIconValue.ValueKind.Resolved, prepared.IconKind);
        Assert.Equal("marker", prepared.IconImage);
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        var stages = new List<string>();
        var previous = MapFrame.RenderStageObserverForTesting;
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            await session.DisposeAsync();
            frame.Render(surface);
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = previous;
            frame.Dispose();
        }

        Assert.Contains("DrawLabels", stages);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_ManualIterationConfigurationDoesNotChangeFrameSemantics()
    {
        var lower = await CaptureSemanticSnapshotAsync(ManualProtocolOptions.Parse("1", "1"));
        var representative = await CaptureSemanticSnapshotAsync(ManualProtocolOptions.Parse("2", "2"));

        Assert.Equal(lower.Prepared, representative.Prepared);
        Assert.True(lower.Stages.SequenceEqual(representative.Stages));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_ShortProbeObservesAbabBabaAndSymmetricFrameContract()
    {
        var options = ManualProtocolOptions.Parse("1", "1");
        var runs = CreateMeasurementRuns();
        Assert.Equal(2, runs.Count);
        Assert.NotEqual(runs[0].NewFirst, runs[1].NewFirst);

        PreparedSemanticSnapshot? firstFixture = null;
        foreach (var run in runs)
        {
            await using var session = CreateSession();
            session.Start();
            MapFrame? warm = null;
            for (var attempt = 0; attempt < 400 && warm is null; attempt++)
            {
                warm = session.TryAcquireFrame();
                if (warm is null) await Task.Delay(5);
            }

            Assert.NotNull(warm);
            warm!.Dispose();
            var fixture = AssertPreparedTextAndIconFixture(session);
            if (firstFixture is null) firstFixture = fixture;
            else Assert.Equal(firstFixture.Value, fixture);

            using (var identityFrame = session.TryAcquireFrame())
            {
                Assert.NotNull(identityFrame);
                AssertPreparedTileIdentityMatchesCurrentHandle(session, identityFrame!);
            }

            using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
            var paths = new List<bool>();
            var surfaces = new List<SkiaRenderSurface>();
            var pixelSnapshots = new List<FramePixelObservation>();
            var stageTraces = new List<List<string>>();
            List<string>? currentTrace = null;
            var previousObserver = MapFrame.RenderStageObserverForTesting;
            MapFrame.RenderStageObserverForTesting = stage => currentTrace?.Add(stage);
            try
            {
                MeasureBatchPair(
                    session,
                    surface,
                    run.NewFirst,
                    options.IterationsPerBatch,
                    frameStartObserver: (newPath, observedSurface) =>
                    {
                        paths.Add(newPath);
                        surfaces.Add(observedSurface);
                        currentTrace = [];
                        stageTraces.Add(currentTrace);
                    },
                    frameCompletedObserver: (newPath, observedSurface, pixels) =>
                    {
                        pixelSnapshots.Add(new FramePixelObservation(newPath, observedSurface, pixels));
                    });
            }
            finally
            {
                MapFrame.RenderStageObserverForTesting = previousObserver;
            }

            Assert.Equal(run.Order, paths);
            Assert.Equal(1, paths.Count(static path => path));
            Assert.Equal(1, paths.Count(static path => !path));
            Assert.All(surfaces, observedSurface => Assert.Same(surface, observedSurface));
            var newPixels = Assert.Single(pixelSnapshots, static observation => observation.NewPath);
            var baselinePixels = Assert.Single(pixelSnapshots, static observation => !observation.NewPath);
            Assert.Same(surface, newPixels.Surface);
            Assert.Same(surface, baselinePixels.Surface);
            Assert.Equal(newPixels.Pixels, baselinePixels.Pixels);
            Assert.True(newPixels.Pixels.NonTransparentPixels > 0);
            Assert.Equal(2, stageTraces.Count);
            Assert.All(stageTraces, trace =>
            {
                Assert.NotEmpty(trace);
                Assert.Equal("BeginFrame", trace[0]);
                Assert.Equal("DrawLabels", trace[^1]);
                Assert.All(trace.Skip(1).SkipLast(1), stage => Assert.Equal("DrawTile", stage));
            });
            Assert.True(stageTraces[0].SequenceEqual(stageTraces[1]));
        }
    }

    [Fact]
    public void A5_ManualReportFormatterRetainsConfigurationEnvironmentAndRawMetrics()
    {
        var options = ManualProtocolOptions.Parse("1", "1");
        var newSide = new SampleSummary()
            .Add(new SideSampleBatch(1.25, 64, 1, 2, 3))
            .Add(new SideSampleBatch(2.75, 128, 4, 5, 6))
            .Complete();
        var baselineSide = new SampleSummary()
            .Add(new SideSampleBatch(11.5, 196, 7, 8, 9))
            .Add(new SideSampleBatch(13.5, 256, 10, 11, 12))
            .Complete();
        var environment = new EnvironmentMetadata(
            Os: "synthetic-os",
            Architecture: "synthetic-arch",
            Processors: 7,
            ServerGc: false,
            StopwatchFrequency: 123456789,
            ProcessPriority: "synthetic-priority",
            Affinity: "synthetic-affinity",
            Power: "synthetic-power",
            RuntimeFrameworkDescription: "synthetic-runtime",
            TargetFramework: "synthetic-target",
            ConfiguredSdkVersion: "synthetic-sdk");
        var report = string.Join(
            "\n",
            FormatEnvironment(options, environment)
                .Concat(FormatSummary("synthetic ABAB", newSide, baselineSide, options)));

        foreach (var field in new[]
                 {
                     "iterationsPerBatch=1",
                     "batchesPerSide=1",
                     "maxMeasuredFramesAcrossRuns=48000",
                     "measuredFramesAcrossRuns=4",
                     "configurationSource=environment",
                     "order=ABAB/BABA",
                     "samePreparedTile=true",
                     "sameResolvedTextIcon=true",
                     "sameSurface=true",
                     "sameDrawOrder=true",
                     "environment:",
                     "os=synthetic-os",
                     "arch=synthetic-arch",
                     "processors=7",
                     "serverGC=False",
                     "stopwatchFrequency=123456789",
                     "processPriority=synthetic-priority",
                     "affinity=synthetic-affinity",
                     "power=synthetic-power",
                     "runtimeFrameworkDescription=synthetic-runtime",
                     "targetFramework=synthetic-target",
                     "configuredSdkVersion=synthetic-sdk",
                     "median=",
                     "p95=",
                     "alloc/frame=",
                     "gc0=",
                     "gc1=",
                     "gc2=",
                     "rawSampleCount=2/2",
                     "new median=2.7500ms p95=2.7500ms",
                     "baseline median=13.5000ms p95=13.5000ms",
                     "new median=2.7500ms p95=2.7500ms alloc/frame=96.0 gc0=5 gc1=7 gc2=9",
                     "baseline median=13.5000ms p95=13.5000ms alloc/frame=226.0 gc0=17 gc1=19 gc2=21",
                     "rawNewMs=1.2500,2.7500",
                     "rawBaselineMs=11.5000,13.5000",
                     "rawNewAlloc=64.0,128.0",
                     "rawBaselineAlloc=196.0,256.0",
                 })
        {
            Assert.Contains(field, report, StringComparison.Ordinal);
        }
    }

    private static IReadOnlyList<MeasurementRunSpec> CreateMeasurementRuns() =>
    [
        new("run1 ABAB", true),
        new("run2 BABA", false),
    ];

    [Fact]
    public void A6_MeasurementContractIsTestOnlyAndAddsNoProductionHotPathSymbols()
    {
        var root = Root();
        var productionFiles = Directory.EnumerateFiles(
                Path.Combine(root, "src"),
                "*.cs",
                SearchOption.AllDirectories)
            .ToArray();
        var forbidden = new[]
        {
            IterationsEnvironmentVariable,
            BatchesEnvironmentVariable,
            nameof(ManualProtocolOptions),
            nameof(SampleSummary),
        };

        foreach (var file in productionFiles)
        {
            var source = File.ReadAllText(file);
            foreach (var symbol in forbidden)
                Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
        }
    }

    private async Task<RenderSemanticSnapshot> CaptureSemanticSnapshotAsync(ManualProtocolOptions options)
    {
        await using var session = CreateSession();
        session.Start();

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 400 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(5);
        }

        Assert.NotNull(frame);
        var prepared = AssertPreparedTextAndIconFixture(session);
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        var stages = new List<string>();
        var previous = MapFrame.RenderStageObserverForTesting;
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            var renderCount = checked(options.IterationsPerBatch * options.BatchesPerSide);
            for (var iteration = 0; iteration < renderCount; iteration++)
                frame!.Render(surface);
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = previous;
            frame!.Dispose();
        }

        return new RenderSemanticSnapshot(
            prepared,
            stages.Distinct(StringComparer.Ordinal).ToArray());
    }

    private async Task<SampleSummary[]> RunAsync(
        MeasurementRunSpec run,
        ManualProtocolOptions options)
    {
        await using var session = CreateSession();
        session.Start();

        MapFrame? warm = null;
        for (var attempt = 0; attempt < 400 && warm is null; attempt++)
        {
            warm = session.TryAcquireFrame();
            if (warm is null) await Task.Delay(5);
        }

        Assert.NotNull(warm);
        Assert.True(warm!.HasResolvedLabelPlanForTesting);
        warm!.Dispose();
        AssertPreparedTextAndIconFixture(session);

        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        // Both sides receive the same warmup before either measured side
        // begins. Each measured batch then alternates the two paths per frame.
        for (var iteration = 0; iteration < WarmupIterations; iteration++)
        {
            RenderOne(session, surface, run.Order[iteration & 1]);
            RenderOne(session, surface, !run.Order[iteration & 1]);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var summaries = new[] { new SampleSummary(), new SampleSummary() };
        for (var batch = 0; batch < options.BatchesPerSide; batch++)
        {
            var pair = MeasureBatchPair(session, surface, run.NewFirst, options.IterationsPerBatch);
            summaries[0] = summaries[0].Add(pair.New);
            summaries[1] = summaries[1].Add(pair.Baseline);
        }

        return summaries
            .Select(static summary => summary.Complete())
            .ToArray();
    }

    private static MapSession CreateSession()
    {
        const string json =
            "{\"version\":8,\"glyphs\":\"glyph-root\",\"sprite\":\"sprite-root\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"labels\",\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12,\"text-allow-overlap\":true,\"text-optional\":true,\"text-padding\":0,\"icon-image\":\"marker\",\"icon-size\":1,\"icon-allow-overlap\":true,\"icon-optional\":true,\"icon-padding\":0},\"paint\":{\"text-color\":\"#000000\",\"text-opacity\":1,\"icon-opacity\":1}}]}";
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("performance"));
        var resolver = new NoopResolver();
        var binding = new StyleRuntimeBinding(context, resolver);
        var session = new MapSession(HeadlessRenderTests.Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
            new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                invalidate,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
                    TryGetGlyph = static (_, codePoint) =>
                        new GlyphRecord(
                            (uint)codePoint,
                            OpaqueAlphaBytes(64),
                            8,
                            8,
                            8,
                            8,
                            0,
                            8,
                            8),
                    EnsureAtlasRequested = ratio =>
                        SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(
                            runtimeBinding.AssetResolver,
                            runtimeBinding.Context.Base,
                            runtimeBinding.Context.Style.Sprite!,
                            ratio)),
                    TryGetSprite = static (ratio, name) =>
                        string.Equals(name, "marker", StringComparison.Ordinal)
                            ? ratio == SpritePixelRatio.OneX
                                ? new SpriteImageSlice(
                                    "marker",
                                    SpritePixelRatio.OneX,
                                    1,
                                    4,
                                    4,
                                    OpaqueRgbaBytes(16),
                                    false)
                                : new SpriteImageSlice(
                                    "marker",
                                    SpritePixelRatio.TwoX,
                                    2,
                                    8,
                                    8,
                                    OpaqueRgbaBytes(64),
                                    false)
                            : null,
                }));
        session.SetRuntimeBinding(binding);
        session.SetSource(new SymbolDataSource());
        return session;
    }

    private static byte[] OpaqueAlphaBytes(int count)
    {
        var bytes = new byte[count];
        Array.Fill(bytes, byte.MaxValue);
        return bytes;
    }

    private static byte[] OpaqueRgbaBytes(int pixelCount)
    {
        var bytes = new byte[checked(pixelCount * 4)];
        for (var pixel = 0; pixel < pixelCount; pixel++)
        {
            var offset = pixel * 4;
            bytes[offset] = 0x20;
            bytes[offset + 1] = 0xA0;
            bytes[offset + 2] = 0xE0;
            bytes[offset + 3] = byte.MaxValue;
        }

        return bytes;
    }

    private static PreparedSemanticSnapshot AssertPreparedTextAndIconFixture(MapSession session)
    {
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        var pass = new SkiaLabelFramePass(runtime, session.Renderer);
        var handle = session.CurrentHandleForTesting;
        Assert.NotNull(handle);
        var placements = session.PlacementsForTesting;
        Assert.NotEmpty(placements);
        var placement = placements[0];
        var acquired = handle!.TryAcquire(placement.Tile);
        Assert.True(acquired.IsReady);
        Assert.NotNull(acquired.Lease);
        PreparedSemanticSnapshot? semantic = null;
        using (acquired.Lease)
        {
            PreparedSymbolTileData prepared;
            using (var pin = acquired.Lease!.AcquireDrawPin())
            {
                Assert.NotNull(pin.Raw.PreparedSymbols);
                prepared = pin.Raw.PreparedSymbols!;
                Assert.NotEmpty(prepared.Labels);
                Assert.NotNull(prepared.Labels[0].Text);
                Assert.True(prepared.Labels[0].IconRequested);
                semantic = new PreparedSemanticSnapshot(
                    prepared.Labels[0].Text!.ResolvedText,
                    prepared.Labels[0].Icon.Kind,
                    prepared.Labels[0].Icon.Image,
                    prepared.Labels.Count,
                    true);
            }
            var labelItems = placements
                .Where(item => item.Tile == placement.Tile)
                .Select(item => new LabelFrameItem<SkiaPreparedTile>(item, acquired.Lease))
                .ToArray();
            Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
            Assert.NotNull(permit);
            using (permit)
            using (runtime.EnterFrameBuildPermit(permit!))
            {
                var candidatePlanner = new PointLabelCandidatePlanner(runtime);
                var candidates = candidatePlanner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, placement)],
                    session.Viewport);
                Assert.NotEmpty(candidates.Candidates);
                Assert.NotEmpty(candidates.IconCandidates);
            }
            Assert.True(runtime.TryAcquireFrameBuildPermit(out permit));
            Assert.NotNull(permit);
            using (permit)
            using (runtime.EnterFrameBuildPermit(permit!))
            using (var plan = pass.Planner.PrepareFrame(
                       labelItems,
                       session.Viewport,
                       permit!,
                       CancellationToken.None))
            {
                var result = Assert.Single(plan.Placements);
                Assert.NotEmpty(result.Glyphs);
                Assert.NotNull(result.Icon);
            }
        }

        return Assert.IsType<PreparedSemanticSnapshot>(semantic);
    }

    private static PairSample MeasureBatchPair(
        MapSession session,
        SkiaRenderSurface surface,
        bool newFirst,
        int iterationsPerBatch,
        Action<bool, SkiaRenderSurface>? frameStartObserver = null,
        Action<bool, SkiaRenderSurface, SurfacePixelSnapshot>? frameCompletedObserver = null)
    {
        var first = new SideAccumulator();
        var second = new SideAccumulator();
        for (var iteration = 0; iteration < iterationsPerBatch; iteration++)
        {
            first.Add(MeasureOne(session, surface, newFirst, frameStartObserver, frameCompletedObserver));
            second.Add(MeasureOne(session, surface, !newFirst, frameStartObserver, frameCompletedObserver));
        }

        var firstSample = first.ToSample();
        var secondSample = second.ToSample();
        return newFirst
            ? new PairSample(firstSample, secondSample)
            : new PairSample(secondSample, firstSample);
    }

    private static SideSample MeasureOne(
        MapSession session,
        SkiaRenderSurface surface,
        bool newPath,
        Action<bool, SkiaRenderSurface>? frameStartObserver = null,
        Action<bool, SkiaRenderSurface, SurfacePixelSnapshot>? frameCompletedObserver = null)
    {
        frameStartObserver?.Invoke(newPath, surface);
        var beforeAllocated = GC.GetAllocatedBytesForCurrentThread();
        var before0 = GC.CollectionCount(0);
        var before1 = GC.CollectionCount(1);
        var before2 = GC.CollectionCount(2);
        var stopwatch = Stopwatch.StartNew();
        RenderOne(session, surface, newPath);
        stopwatch.Stop();
        if (frameCompletedObserver is not null)
        {
            frameCompletedObserver(newPath, surface, CaptureSurfacePixels(surface));
        }

        return new SideSample(
            stopwatch.Elapsed.TotalMilliseconds,
            GC.GetAllocatedBytesForCurrentThread() - beforeAllocated,
            GC.CollectionCount(0) - before0,
            GC.CollectionCount(1) - before1,
            GC.CollectionCount(2) - before2);
    }

    private static void RenderOne(
        MapSession session,
        SkiaRenderSurface surface,
        bool newPath)
    {
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        if (newPath)
        {
            using var frame = session.TryAcquireFrame();
            Assert.NotNull(frame);
            frame!.Render(surface);
            return;
        }

        RenderBaseline(session, surface);
    }

    private static void RenderBaseline(MapSession session, SkiaRenderSurface surface)
    {
        var handle = session.CurrentHandleForTesting;
        Assert.NotNull(handle);
        var placements = session.PlacementsForTesting;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(
            ((IMapSessionDiagnosticsBridge)session).RuntimeObject);
        var pass = new SkiaLabelFramePass(runtime, session.Renderer);
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
        Assert.NotNull(permit);
        using (permit)
        using (runtime.EnterFrameBuildPermit(permit!))
        {
            var leases = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>>();
            var items = new List<LabelFrameItem<SkiaPreparedTile>>();
            try
            {
                foreach (var group in placements.GroupBy(static placement => placement.Tile))
                {
                    var acquired = handle!.TryAcquire(group.Key);
                    if (!acquired.IsReady || acquired.Lease is null) continue;
                    leases.Add(group.Key, acquired.Lease);
                    items.AddRange(group.Select(placement =>
                        new LabelFrameItem<SkiaPreparedTile>(placement, acquired.Lease)));
                }

                using var plan = pass.Planner.PrepareFrame(
                    items,
                    session.Viewport,
                    permit!,
                    CancellationToken.None);
                MapFrame.RenderStageObserverForTesting?.Invoke("BeginFrame");
                using var renderFrame = session.Renderer.BeginFrame(surface, session.Viewport);
                if (!renderFrame.IsNoOp)
                {
                    foreach (var group in placements.GroupBy(static placement => placement.Tile))
                    {
                        if (!leases.TryGetValue(group.Key, out var lease)) continue;
                        foreach (var placement in group)
                        {
                            MapFrame.RenderStageObserverForTesting?.Invoke("DrawTile");
                            session.Renderer.DrawTile(renderFrame, lease, placement);
                        }
                    }

                    MapFrame.RenderStageObserverForTesting?.Invoke("DrawLabels");
                    pass.Renderer.DrawLabels(renderFrame, plan);
                }
            }
            finally
            {
                foreach (var lease in leases.Values.Reverse()) lease.Dispose();
            }
        }
    }

    private static SurfacePixelSnapshot CaptureSurfacePixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);

        const ulong offset = 14_695_981_039_346_656_037UL;
        const ulong prime = 1_099_511_628_211UL;
        var digest = offset;
        var nonTransparent = 0;
        var minX = image.Width;
        var minY = image.Height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var color = pixels!.GetPixelColor(x, y);
                var packed = unchecked((uint)color);
                digest ^= packed;
                digest *= prime;
                if (color.Alpha == 0) continue;
                nonTransparent++;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        return new(
            image.Width,
            image.Height,
            digest,
            nonTransparent,
            minX,
            minY,
            maxX,
            maxY);
    }

    private static void AssertPreparedTileIdentityMatchesCurrentHandle(
        MapSession session,
        MapFrame frame)
    {
        var leasesField = typeof(MapFrame).GetField(
            "_leases",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(leasesField);
        var frameLeases = Assert.IsType<PreparedTileLease<SkiaPreparedTile>[]>(
            leasesField!.GetValue(frame));
        Assert.NotEmpty(frameLeases);

        var frameRawByTile = new Dictionary<TileId, SkiaPreparedTile>();
        foreach (var lease in frameLeases)
        {
            using var pin = lease.AcquireDrawPin();
            Assert.True(frameRawByTile.TryAdd(lease.Key.Tile, pin.Raw));
        }

        var handle = session.CurrentHandleForTesting;
        Assert.NotNull(handle);
        foreach (var tile in frameRawByTile.Keys)
        {
            var acquired = handle!.TryAcquire(tile);
            Assert.True(acquired.IsReady);
            Assert.NotNull(acquired.Lease);
            using (acquired.Lease)
            using (var pin = acquired.Lease!.AcquireDrawPin())
            {
                Assert.Same(frameRawByTile[tile], pin.Raw);
            }
        }
    }

    private void WriteEnvironment(ManualProtocolOptions options)
    {
        foreach (var line in FormatEnvironment(options, EnvironmentMetadata.Capture()))
            output.WriteLine(line);
    }

    private void Write(
        string name,
        SampleSummary newSide,
        SampleSummary baselineSide,
        ManualProtocolOptions options)
    {
        foreach (var line in FormatSummary(name, newSide, baselineSide, options))
            output.WriteLine(line);
    }

    private static IReadOnlyList<string> FormatEnvironment(
        ManualProtocolOptions options,
        EnvironmentMetadata environment) =>
    [
        $"protocol: iterationsPerBatch={options.IterationsPerBatch}; " +
        $"batchesPerSide={options.BatchesPerSide}; " +
        $"maxMeasuredFramesAcrossRuns={MaxMeasuredFramesAcrossRuns}; " +
        $"measuredFramesAcrossRuns={options.TotalMeasuredFramesAcrossRuns}; " +
        $"configurationSource={options.Source}; order=ABAB/BABA; " +
        "samePreparedTile=true; sameResolvedTextIcon=true; sameSurface=true; sameDrawOrder=true",
        $"environment: os={environment.Os}; arch={environment.Architecture}; " +
        $"processors={environment.Processors}; serverGC={environment.ServerGc}; " +
        $"stopwatchFrequency={environment.StopwatchFrequency}; processPriority={environment.ProcessPriority}; " +
        $"affinity={environment.Affinity}; power={environment.Power}; " +
        $"runtimeFrameworkDescription={environment.RuntimeFrameworkDescription}; " +
        $"targetFramework={environment.TargetFramework}; " +
        $"configuredSdkVersion={environment.ConfiguredSdkVersion}",
    ];

    private static IReadOnlyList<string> FormatSummary(
        string name,
        SampleSummary newSide,
        SampleSummary baselineSide,
        ManualProtocolOptions options)
    {
        var allocationDelta = newSide.AllocatedBytesPerFrame - baselineSide.AllocatedBytesPerFrame;
        var allocationRatio = baselineSide.AllocatedBytesPerFrame == 0
            ? 0
            : allocationDelta / baselineSide.AllocatedBytesPerFrame;
        return
        [
            $"{name}: config iterationsPerBatch={options.IterationsPerBatch} " +
            $"batchesPerSide={options.BatchesPerSide} " +
            $"rawSampleCount={newSide.RawMs.Count}/{baselineSide.RawMs.Count}; " +
            $"new median={newSide.MedianMs.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"p95={newSide.P95Ms.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"alloc/frame={newSide.AllocatedBytesPerFrame.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"gc0={newSide.Gen0Collections} gc1={newSide.Gen1Collections} gc2={newSide.Gen2Collections}; " +
            $"baseline median={baselineSide.MedianMs.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"p95={baselineSide.P95Ms.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"alloc/frame={baselineSide.AllocatedBytesPerFrame.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"gc0={baselineSide.Gen0Collections} gc1={baselineSide.Gen1Collections} gc2={baselineSide.Gen2Collections}",
            $"{name} allocationDeltaBytesPerFrame={allocationDelta.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"allocationDeltaRatio={allocationRatio.ToString("P2", CultureInfo.InvariantCulture)} " +
            "profile=GC.GetAllocatedBytesForCurrentThread around symmetric frame path",
            $"{name} rawNewMs={string.Join(',', newSide.RawMs.Select(static value => value.ToString("F4", CultureInfo.InvariantCulture)))}",
            $"{name} rawBaselineMs={string.Join(',', baselineSide.RawMs.Select(static value => value.ToString("F4", CultureInfo.InvariantCulture)))}",
            $"{name} rawNewAlloc={string.Join(',', newSide.RawAlloc.Select(static value => value.ToString("F1", CultureInfo.InvariantCulture)))}",
            $"{name} rawBaselineAlloc={string.Join(',', baselineSide.RawAlloc.Select(static value => value.ToString("F1", CultureInfo.InvariantCulture)))}",
        ];
    }

    private static string PowerCondition()
    {
        if (!OperatingSystem.IsWindows()) return "not-windows";
        try
        {
            if (!GetSystemPowerStatus(out var status)) return "unavailable";
            return status.ACLineStatus switch
            {
                0 => "battery",
                1 => "ac",
                _ => "unknown",
            };
        }
        catch (Exception)
        {
            return "unavailable";
        }
    }

    private static string CurrentAffinity()
    {
        if (!OperatingSystem.IsWindows()) return "unsupported";
        try { return Process.GetCurrentProcess().ProcessorAffinity.ToString(); }
        catch (Exception) { return "unavailable"; }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private sealed class ProcessorAffinityScope : IDisposable
    {
        private readonly Process? _process;
        private readonly IntPtr _original;

        private ProcessorAffinityScope(Process? process, IntPtr original)
        {
            _process = process;
            _original = original;
        }

        internal static ProcessorAffinityScope TryPinSingleCpu()
        {
            if (!OperatingSystem.IsWindows()) return new ProcessorAffinityScope(null, IntPtr.Zero);

            try
            {
                var process = Process.GetCurrentProcess();
                var original = process.ProcessorAffinity;
                process.ProcessorAffinity = new IntPtr(1);
                return new ProcessorAffinityScope(process, original);
            }
            catch (Exception)
            {
                return new ProcessorAffinityScope(null, IntPtr.Zero);
            }
        }

        public void Dispose()
        {
            if (_process is null) return;
            if (!OperatingSystem.IsWindows()) return;
            try { _process.ProcessorAffinity = _original; }
            catch (Exception) { }
        }
    }

    private readonly record struct PairSample(SideSampleBatch New, SideSampleBatch Baseline);

    private readonly record struct MeasurementRunSpec(
        string Name,
        bool NewFirst)
    {
        internal IReadOnlyList<bool> Order => NewFirst ? AbabOrder : BabaOrder;
    }

    private readonly record struct FramePixelObservation(
        bool NewPath,
        SkiaRenderSurface Surface,
        SurfacePixelSnapshot Pixels);

    private readonly record struct SurfacePixelSnapshot(
        int Width,
        int Height,
        ulong Digest,
        int NonTransparentPixels,
        int MinX,
        int MinY,
        int MaxX,
        int MaxY);

    private readonly record struct PreparedSemanticSnapshot(
        string ResolvedText,
        PreparedIconValue.ValueKind IconKind,
        string? IconImage,
        int LabelCount,
        bool HasResolvedPlan);

    private readonly record struct RenderSemanticSnapshot(
        PreparedSemanticSnapshot Prepared,
        IReadOnlyList<string> Stages);

    private readonly record struct EnvironmentMetadata(
        string Os,
        string Architecture,
        int Processors,
        bool ServerGc,
        long StopwatchFrequency,
        string ProcessPriority,
        string Affinity,
        string Power,
        string RuntimeFrameworkDescription,
        string TargetFramework,
        string ConfiguredSdkVersion)
    {
        internal static EnvironmentMetadata Capture() => new(
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC,
            Stopwatch.Frequency,
            Process.GetCurrentProcess().PriorityClass.ToString(),
            CurrentAffinity(),
            PowerCondition(),
            RuntimeInformation.FrameworkDescription,
            typeof(PerformanceProtocolTests).Assembly
                .GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName
                ?? "unavailable",
            ReadConfiguredSdkVersion(Root()));
    }

    private readonly record struct ManualProtocolOptions(
        int IterationsPerBatch,
        int BatchesPerSide,
        string Source)
    {
        internal long TotalMeasuredFramesAcrossRuns =>
            checked(4L * IterationsPerBatch * BatchesPerSide);

        internal static ManualProtocolOptions FromEnvironment() => Parse(
            Environment.GetEnvironmentVariable(IterationsEnvironmentVariable),
            Environment.GetEnvironmentVariable(BatchesEnvironmentVariable));

        internal static ManualProtocolOptions Parse(
            string? iterationsValue,
            string? batchesValue)
        {
            var iterations = ParseValue(
                iterationsValue,
                DefaultIterationsPerBatch,
                MaxIterationsPerBatch,
                IterationsEnvironmentVariable);
            var batches = ParseValue(
                batchesValue,
                DefaultBatchesPerSide,
                MaxBatchesPerSide,
                BatchesEnvironmentVariable);
            var total = checked(4L * iterations * batches);
            if (total > MaxMeasuredFramesAcrossRuns)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(iterationsValue),
                    $"The requested measurement has {total} frames; the maximum is {MaxMeasuredFramesAcrossRuns}.");
            }

            return new(
                iterations,
                batches,
                iterationsValue is null && batchesValue is null ? "default" : "environment");
        }

        private static int ParseValue(
            string? raw,
            int fallback,
            int maximum,
            string name)
        {
            if (raw is null) return fallback;
            if (string.IsNullOrWhiteSpace(raw) ||
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                throw new ArgumentException($"{name} must be an integer in the range 1..{maximum}.", name);
            }

            if (value < 1 || value > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    name,
                    value,
                    $"{name} must be in the range 1..{maximum}.");
            }

            return value;
        }
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Mosaica solution root was not found.");
    }

    private static string ReadConfiguredSdkVersion(string root)
    {
        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(root, "global.json")));
            if (document.RootElement.TryGetProperty("sdk", out var sdk) &&
                sdk.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.String)
            {
                return version.GetString() ?? "unavailable";
            }
        }
        catch (Exception)
        {
            // Metadata capture is diagnostic-only; an unavailable configured
            // SDK must not make the benchmark itself fail.
        }

        return "unavailable";
    }

    private readonly record struct SideSample(
        double ElapsedMs,
        long AllocatedBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections);

    private sealed class SideAccumulator
    {
        private double _elapsed;
        private long _allocated;
        private int _count;
        private int _gen0;
        private int _gen1;
        private int _gen2;

        internal void Add(SideSample sample)
        {
            _elapsed += sample.ElapsedMs;
            _allocated += sample.AllocatedBytes;
            _count++;
            _gen0 += sample.Gen0Collections;
            _gen1 += sample.Gen1Collections;
            _gen2 += sample.Gen2Collections;
        }

        internal SideSampleBatch ToSample() => new(
            _elapsed / _count,
            _allocated / (double)_count,
            _gen0,
            _gen1,
            _gen2);
    }

    private readonly record struct SideSampleBatch(
        double ElapsedMs,
        double AllocatedBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections);

    private sealed class SampleSummary
    {
        private readonly List<double> _rawMs = [];
        private readonly List<double> _rawAlloc = [];
        private double _allocated;

        internal double MedianMs { get; private set; }
        internal double P95Ms { get; private set; }
        internal double AllocatedBytesPerFrame { get; private set; }
        internal int Gen0Collections { get; private set; }
        internal int Gen1Collections { get; private set; }
        internal int Gen2Collections { get; private set; }
        internal IReadOnlyList<double> RawMs => _rawMs;
        internal IReadOnlyList<double> RawAlloc => _rawAlloc;

        internal SampleSummary Add(SideSampleBatch batch)
        {
            _rawMs.Add(batch.ElapsedMs);
            _rawAlloc.Add(batch.AllocatedBytes);
            _allocated += batch.AllocatedBytes;
            Gen0Collections += batch.Gen0Collections;
            Gen1Collections += batch.Gen1Collections;
            Gen2Collections += batch.Gen2Collections;
            return this;
        }

        internal SampleSummary Complete()
        {
            var ordered = _rawMs.OrderBy(static value => value).ToArray();
            MedianMs = ordered[ordered.Length / 2];
            P95Ms = ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1];
            AllocatedBytesPerFrame = _allocated / (double)_rawMs.Count;
            return this;
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class SymbolDataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, MvtTile()));

        private static byte[] MvtTile()
        {
            var feature = new List<byte>();
            Tag(feature, 2, 2);
            Bytes(feature, [0, 0]); // key index/name, value index/benchmark
            Tag(feature, 3, 0);
            Varint(feature, 1); // point geometry
            Tag(feature, 4, 2);
            var geometry = new List<byte>();
            Varint(geometry, 9); // MoveTo(1)
            Varint(geometry, 512); // zig-zag 256
            Varint(geometry, 512);
            Bytes(feature, geometry.ToArray());

            var layer = new List<byte>();
            Tag(layer, 1, 2);
            Bytes(layer, Encoding.UTF8.GetBytes("labels"));
            Tag(layer, 2, 2);
            Bytes(layer, feature.ToArray());
            Tag(layer, 3, 2);
            Bytes(layer, Encoding.UTF8.GetBytes("name"));
            Tag(layer, 4, 2);
            var value = new List<byte>();
            Tag(value, 1, 2);
            Bytes(value, Encoding.UTF8.GetBytes("benchmark"));
            Bytes(layer, value.ToArray());
            Tag(layer, 5, 0);
            Varint(layer, 1024);
            Tag(layer, 15, 0);
            Varint(layer, 2);

            var tile = new List<byte>();
            Tag(tile, 3, 2);
            Bytes(tile, layer.ToArray());
            return tile.ToArray();
        }

        private static void Tag(List<byte> output, int field, int wireType) =>
            Varint(output, (uint)((field << 3) | wireType));

        private static void Bytes(List<byte> output, byte[] value)
        {
            Varint(output, (uint)value.Length);
            output.AddRange(value);
        }

        private static void Varint(List<byte> output, uint value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)(value | 0x80));
                value >>= 7;
            }

            output.Add((byte)value);
        }
    }
}
