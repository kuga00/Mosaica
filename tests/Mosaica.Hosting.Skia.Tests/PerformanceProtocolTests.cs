using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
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
public sealed class PerformanceProtocolTests(ITestOutputHelper output)
{
    private const int IterationsPerBatch = 300;
    private const int BatchesPerSide = 40;

    [Fact(Skip = "Manual performance protocol; run explicitly when a fresh measurement is requested.")]
    public async Task ReleaseCommonCoreProtocol_ABABThenBABA_TwoIndependentRuns()
    {
        using var affinity = ProcessorAffinityScope.TryPinSingleCpu();
        var run1 = await RunAsync(new[] { true, false });
        var run2 = await RunAsync(new[] { false, true });

        WriteEnvironment();
        Write("run1 ABAB", run1[0], run1[1]);
        Write("run2 BABA", run2[0], run2[1]);
    }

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

    private async Task<SampleSummary[]> RunAsync(IReadOnlyList<bool> order)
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
        for (var iteration = 0; iteration < 100; iteration++)
        {
            RenderOne(session, surface, order[iteration & 1]);
            RenderOne(session, surface, !order[iteration & 1]);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var summaries = new[] { new SampleSummary(), new SampleSummary() };
        for (var batch = 0; batch < BatchesPerSide; batch++)
        {
            var pair = MeasureBatchPair(session, surface, order[0]);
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
                            new byte[64],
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
                                    new byte[64],
                                    false)
                                : new SpriteImageSlice(
                                    "marker",
                                    SpritePixelRatio.TwoX,
                                    2,
                                    8,
                                    8,
                                    new byte[256],
                                    false)
                            : null,
                }));
        session.SetRuntimeBinding(binding);
        session.SetSource(new SymbolDataSource());
        return session;
    }

    private static void AssertPreparedTextAndIconFixture(MapSession session)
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
    }

    private static PairSample MeasureBatchPair(
        MapSession session,
        SkiaRenderSurface surface,
        bool newFirst)
    {
        var first = new SideAccumulator();
        var second = new SideAccumulator();
        for (var iteration = 0; iteration < IterationsPerBatch; iteration++)
        {
            first.Add(MeasureOne(session, surface, newFirst));
            second.Add(MeasureOne(session, surface, !newFirst));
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
        bool newPath)
    {
        var beforeAllocated = GC.GetAllocatedBytesForCurrentThread();
        var before0 = GC.CollectionCount(0);
        var before1 = GC.CollectionCount(1);
        var before2 = GC.CollectionCount(2);
        var stopwatch = Stopwatch.StartNew();
        RenderOne(session, surface, newPath);
        stopwatch.Stop();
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
                using var renderFrame = session.Renderer.BeginFrame(surface, session.Viewport);
                if (!renderFrame.IsNoOp)
                {
                    foreach (var group in placements.GroupBy(static placement => placement.Tile))
                    {
                        if (!leases.TryGetValue(group.Key, out var lease)) continue;
                        foreach (var placement in group)
                        {
                            session.Renderer.DrawTile(renderFrame, lease, placement);
                        }
                    }

                    pass.Renderer.DrawLabels(renderFrame, plan);
                }
            }
            finally
            {
                foreach (var lease in leases.Values.Reverse()) lease.Dispose();
            }
        }
    }

    private void WriteEnvironment()
    {
        output.WriteLine(
            $"environment: os={RuntimeInformation.OSDescription}; arch={RuntimeInformation.ProcessArchitecture}; " +
            $"processors={Environment.ProcessorCount}; serverGC={System.Runtime.GCSettings.IsServerGC}; " +
            $"stopwatchFrequency={Stopwatch.Frequency}; processPriority={Process.GetCurrentProcess().PriorityClass}; " +
            $"affinity={CurrentAffinity()}; power={PowerCondition()}");
    }

    private void Write(string name, SampleSummary newSide, SampleSummary baselineSide)
    {
        var allocationDelta = newSide.AllocatedBytesPerFrame - baselineSide.AllocatedBytesPerFrame;
        var allocationRatio = baselineSide.AllocatedBytesPerFrame == 0
            ? 0
            : allocationDelta / baselineSide.AllocatedBytesPerFrame;
        output.WriteLine(
            $"{name}: new median={newSide.MedianMs:F4}ms p95={newSide.P95Ms:F4}ms " +
            $"alloc/frame={newSide.AllocatedBytesPerFrame:F1} " +
            $"gc0={newSide.Gen0Collections} gc1={newSide.Gen1Collections} gc2={newSide.Gen2Collections}; " +
            $"baseline median={baselineSide.MedianMs:F4}ms p95={baselineSide.P95Ms:F4}ms " +
            $"alloc/frame={baselineSide.AllocatedBytesPerFrame:F1} " +
            $"gc0={baselineSide.Gen0Collections} gc1={baselineSide.Gen1Collections} gc2={baselineSide.Gen2Collections}");
        output.WriteLine(
            $"{name} allocationDeltaBytesPerFrame={allocationDelta:F1} " +
            $"allocationDeltaRatio={allocationRatio:P2} " +
            "profile=GC.GetAllocatedBytesForCurrentThread around symmetric frame path");
        output.WriteLine($"{name} rawNewMs={string.Join(',', newSide.RawMs.Select(static value => value.ToString("F4")))}");
        output.WriteLine($"{name} rawBaselineMs={string.Join(',', baselineSide.RawMs.Select(static value => value.ToString("F4")))}");
        output.WriteLine($"{name} rawNewAlloc={string.Join(',', newSide.RawAlloc.Select(static value => value.ToString("F1")))}");
        output.WriteLine($"{name} rawBaselineAlloc={string.Join(',', baselineSide.RawAlloc.Select(static value => value.ToString("F1")))}");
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
