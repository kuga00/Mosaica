using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class HeadlessRenderTests
{
    [Fact]
    public async Task FrameIsNullUntilSourceAndStyleAreConfigured()
    {
        await using var session = new MapSession(Viewport());
        session.Start();

        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        Assert.Null(session.TryAcquireFrame());
        Assert.False(surface.IsFaulted);
    }

    [Fact]
    public async Task ReadyFrameOwnsItsLeasePastSessionDispose()
    {
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetStyle(StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\",\"fill-opacity\":1}}]}"));
        session.Start();

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(10);
        }

        if (frame is null && session.CurrentHandleForTesting is { } diagnosticHandle)
        {
            var outcomes = new List<TileLoadOutcomeKind>();
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                outcomes.Add((await diagnosticHandle.WaitForOutcomeAsync(placement.Tile)).Kind);
            }

            Assert.Fail(string.Join(",", outcomes));
        }

        Assert.NotNull(frame);
        await session.DisposeAsync();
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        frame!.Render(surface);
        Assert.False(surface.IsFaulted);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var nonBackground = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (pixels!.GetPixelAlpha(x, y) != 0)
                {
                    nonBackground++;
                }
            }
        }

        Assert.True(nonBackground > 0);

        // The headless gate must observe the owned vertical slice after the
        // actual PNG boundary too, not only the in-memory Skia surface.  This
        // keeps an accidentally blank/invalid encoder path from passing the
        // geometry assertion above.
        using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        Assert.NotNull(encoded);
        Assert.True(encoded!.Size > 0);
        using var decoded = SkiaSharp.SKBitmap.Decode(encoded);
        Assert.NotNull(decoded);
        var decodedNonBackground = 0;
        for (var y = 0; y < decoded.Height; y++)
        {
            for (var x = 0; x < decoded.Width; x++)
            {
                if (decoded.GetPixel(x, y).Alpha != 0)
                {
                    decodedNonBackground++;
                }
            }
        }

        Assert.True(decodedNonBackground > 0);
        frame.Dispose();
    }

    [Fact]
    public async Task RenderUsesCapturedFrameWithoutReacquiringRuntimePermit()
    {
        const string json =
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\",\"fill-opacity\":1}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.Start();

        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        var handle = session.CurrentHandleForTesting;
        Assert.NotNull(handle);
        foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
        {
            await handle.WaitForOutcomeAsync(placement.Tile);
        }

        var acquireCountBefore = runtime.FramePermitGateAcquireCount;
        var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        var acquireCount = runtime.FramePermitGateAcquireCount;
        var stages = new List<string>();
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
            // Exercise the same captured frame with more than one placement.
            // Render must remain draw-only: the permit is acquired once while
            // the frame is built, regardless of the number of tile draws.
            var placementCount = session.PlacementsForTesting.Count;
            Assert.True(placementCount > 1);
            for (var iteration = 0; iteration < Math.Max(2, placementCount); iteration++)
            {
                surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
                frame.Render(surface);
            }
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = null;
        }

        Assert.Equal(1, acquireCount - acquireCountBefore);
        Assert.Equal(acquireCount, runtime.FramePermitGateAcquireCount);
        Assert.True(stages.Count(static stage => stage == "DrawTile") > 1);
        Assert.DoesNotContain(stages, static stage =>
            stage is "PrepareFrame" or "FeatureLease" or "AssetResolve" or "Decode" or "Fetch");
        frame.Dispose();
    }

    [Fact]
    public async Task A13_TryAcquireFrameUsesOnePermitForSmallAndLargeSymbolWorkAndRenderIsDrawOnly()
    {
        await using var small = await PermitGateFixture.CreateAsync(featureCount: 1);
        await using var many = await PermitGateFixture.CreateAsync(featureCount: 12);

        using var smallFrame = await small.AcquireFrameAsync();
        using var manyFrame = await many.AcquireFrameAsync();

        var smallPermitDelta = small.LastAcquirePermitDelta;
        var manyPermitDelta = many.LastAcquirePermitDelta;
        Assert.Equal(1, smallPermitDelta);
        Assert.Equal(smallPermitDelta, manyPermitDelta);
        Assert.True(many.PreparedLabelCountForFirstTile() > small.PreparedLabelCountForFirstTile());

        using var smallSurface = SkiaRenderSurface.CreateOwned(small.Session.Viewport.Metrics);
        using var manySurface = SkiaRenderSurface.CreateOwned(many.Session.Viewport.Metrics);
        var smallSessionBeforeRender = small.Session.TryAcquireFrameCountForTesting;
        var manySessionBeforeRender = many.Session.TryAcquireFrameCountForTesting;
        var smallSourceWorkBeforeRender = small.Coordinator.SourceWorkCount;
        var smallPrepareWorkBeforeRender = small.Coordinator.PrepareWorkCount;
        var manySourceWorkBeforeRender = many.Coordinator.SourceWorkCount;
        var manyPrepareWorkBeforeRender = many.Coordinator.PrepareWorkCount;
        var smallPermitBeforeRender = small.Runtime.FramePermitGateAcquireCount;
        var manyPermitBeforeRender = many.Runtime.FramePermitGateAcquireCount;
        var smallBeforeRender = small.Counters.Snapshot(small.Source.FetchCount);
        var manyBeforeRender = many.Counters.Snapshot(many.Source.FetchCount);

        var stages = new List<string>();
        var previousObserver = MapFrame.RenderStageObserverForTesting;
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            smallFrame.Render(smallSurface);
            manyFrame.Render(manySurface);
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = previousObserver;
        }

        Assert.Equal(smallBeforeRender, small.Counters.Snapshot(small.Source.FetchCount));
        Assert.Equal(manyBeforeRender, many.Counters.Snapshot(many.Source.FetchCount));
        Assert.Equal(smallSessionBeforeRender, small.Session.TryAcquireFrameCountForTesting);
        Assert.Equal(manySessionBeforeRender, many.Session.TryAcquireFrameCountForTesting);
        Assert.Equal(smallSourceWorkBeforeRender, small.Coordinator.SourceWorkCount);
        Assert.Equal(smallPrepareWorkBeforeRender, small.Coordinator.PrepareWorkCount);
        Assert.Equal(manySourceWorkBeforeRender, many.Coordinator.SourceWorkCount);
        Assert.Equal(manyPrepareWorkBeforeRender, many.Coordinator.PrepareWorkCount);
        Assert.Equal(smallPermitBeforeRender, small.Runtime.FramePermitGateAcquireCount);
        Assert.Equal(manyPermitBeforeRender, many.Runtime.FramePermitGateAcquireCount);
        Assert.Contains("DrawTile", stages);
        Assert.Contains("DrawLabels", stages);
        Assert.DoesNotContain(stages, static stage =>
            stage is "PrepareFrame" or "FeatureLease" or "AssetResolve" or "Decode" or "Fetch");
    }

    [Theory]
    [InlineData("BeginFrame")]
    [InlineData("DrawTile")]
    [InlineData("DrawLabels")]
    public async Task A2_RenderStageFailureKeepsTheExactTerminalBoundary(string failingStage)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        try
        {
            var handle = session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                await handle!.WaitForOutcomeAsync(placement.Tile).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }

            using var frame = session.TryAcquireFrame();
            Assert.NotNull(frame);
            Assert.True(frame!.HasResolvedLabelPlanForTesting);
            var previous = MapFrame.RenderStageObserverForTesting;
            MapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage == failingStage)
                {
                    throw new InvalidOperationException(failingStage + " failure");
                }
            };
            try
            {
                using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
                Assert.Throws<InvalidOperationException>(() => frame.Render(surface));
            }
            finally
            {
                MapFrame.RenderStageObserverForTesting = previous;
            }

            var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles);
            var expected = failingStage == "DrawLabels"
                ? LabelPresentationTerminalReason.LabelDrawFailed
                : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
            Assert.Equal(expected, bundle.PresentationSnapshot.TerminalReason);
            Assert.DoesNotContain(
                bundle.PresentationSnapshot.Events,
                static @event => @event.Stage == LabelDiagnosticStage.D9Skia);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A2_MapFrameConstructorFailureIsAControlAndNotFrameUnavailable()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\"}]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var previous = MapFrame.ConstructorObserverForTesting;
        MapFrame.ConstructorObserverForTesting = () =>
            throw new InvalidOperationException("constructor failure");
        try
        {
            var handle = session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                await handle!.WaitForOutcomeAsync(placement.Tile).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame());
            var export = collector.GetExport();
            Assert.Empty(export.PresentationFrameBundles);
            Assert.Equal(1, export.PresentationControlState.ConstructorFailureCount);
            Assert.Equal(0, export.PresentationControlState.FrameUnavailableCount);
            Assert.Contains(collector.PresentationControls, static control =>
                control.Reason == LabelPresentationTerminalReason.ConstructorFailure);
        }
        finally
        {
            MapFrame.ConstructorObserverForTesting = previous;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public void MapFrameDisposeReleasesEveryCapturedLeaseExactlyOnce()
    {
        var releases = 0;
        var tile = new TileId(0, 0, 0);
        var key = new PreparedTileKey(
            "source",
            tile,
            new TileContentRevision(1),
            1,
            RenderBackendKind.Skia);
        var lease = new PreparedTileLease<SkiaPreparedTile>(
            key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(null!, static () => { }),
            _ => releases++);
        using var frame = new MapFrame(
            1,
            1,
            Viewport(),
            new SkiaTileRenderer(),
            Array.Empty<MapFrame.FrameItem>(),
            new[] { lease },
            labelPlan: null);

        frame.Dispose();
        frame.Dispose();
        Assert.Equal(1, releases);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Fact]
    public async Task ThrowingFrameObserverDoesNotBreakFrameOwnership()
    {
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetStyle(StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#00ff00\"}}]}"));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetFrameObserver(_ => throw new InvalidOperationException("diagnostic observer"));
        session.Start();

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(10);
        }

        Assert.NotNull(frame);
        frame!.Dispose();
    }

    [Fact]
    public async Task FramePermitRejectsForeignThreadEvenWhileActive()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
        Assert.NotNull(permit);
        Assert.True(runtime.ValidateFrameBuildPermit(permit!));
        var foreignResult = await Task.Run(() => runtime.ValidateFrameBuildPermit(permit!));
        Assert.False(foreignResult);
        permit!.Dispose();
    }

    [Fact]
    public async Task TwoFramePermitsRetainExternalRuntimeUntilBothRelease()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var first));
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var second));
        runtime.RequestExternalRetirement();
        Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);

        first!.Dispose();
        await Task.Delay(100);
        Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);
        second!.Dispose();
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }


    internal static ViewportSnapshot Viewport() =>
        new(
            new CameraState(
                WebMercator.Project(new LngLat(139.7, 35.6)),
                3,
                0,
                Insets.Zero),
            new ViewportMetrics(new SizeD(320, 240), 1.5));

    internal sealed class DataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, MvtTile(
                "land",
                512,
                MvtFeature(3, [
                    MoveTo(1), ZigZag(1), ZigZag(1),
                    LineTo(3), ZigZag(510), ZigZag(0), ZigZag(0), ZigZag(510), ZigZag(-510), ZigZag(0),
                    ClosePath()] ))));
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

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    private sealed class PermitGateFixture : IAsyncDisposable
    {
        private PermitGateFixture(
            MapSession session,
            SymbolPreparationRuntime runtime,
            SymbolGateSource source,
            GateCounters counters,
            TileLoadCoordinator<SkiaPreparedTile> coordinator)
        {
            Session = session;
            Runtime = runtime;
            Source = source;
            Counters = counters;
            Coordinator = coordinator;
        }

        internal MapSession Session { get; }
        internal SymbolPreparationRuntime Runtime { get; }
        internal SymbolGateSource Source { get; }
        internal GateCounters Counters { get; }
        internal TileLoadCoordinator<SkiaPreparedTile> Coordinator { get; }
        internal long LastAcquirePermitDelta { get; private set; }

        internal static Task<PermitGateFixture> CreateAsync(int featureCount)
        {
            const string json =
                "{\"version\":8,\"glyphs\":\"glyph-root\",\"sprite\":\"sprite-root\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"labels\",\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12,\"text-allow-overlap\":true,\"text-optional\":true,\"text-padding\":0,\"icon-image\":\"{icon}\",\"icon-size\":1,\"icon-allow-overlap\":true,\"icon-optional\":true,\"icon-padding\":0},\"paint\":{\"text-color\":\"#000000\",\"text-opacity\":1,\"icon-opacity\":1}}]}";
            var context = StyleDocumentContext.Load(
                System.Text.Encoding.UTF8.GetBytes(json),
                new StyleBaseLocation("permit-gate"));
            var counters = new GateCounters();
            var source = new SymbolGateSource(featureCount);
            var session = new MapSession(Viewport());
            var bridge = (IMapSessionDiagnosticsBridge)session;
            bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
                new SymbolPreparationRuntime(
                    runtimeBinding.Context,
                    runtimeBinding.AssetResolver,
                    GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                    invalidate,
                    testHooks: new SymbolPreparationRuntimeTestHooks
                    {
                        EnsureRangeRequested = (_, _) =>
                        {
                            Interlocked.Increment(ref counters.GlyphEnsureCalls);
                            return GlyphEnsureResult.Accepted;
                        },
                        TryGetGlyph = (_, codePoint) =>
                        {
                            Interlocked.Increment(ref counters.GlyphCalls);
                            return new GlyphRecord(
                                (uint)codePoint,
                                new byte[64],
                                8,
                                8,
                                8,
                                8,
                                0,
                                8,
                                8);
                        },
                        EnsureAtlasRequested = ratio =>
                        {
                            Interlocked.Increment(ref counters.SpriteEnsureCalls);
                            return SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(
                                runtimeBinding.AssetResolver,
                                runtimeBinding.Context.Base,
                                runtimeBinding.Context.Style.Sprite!,
                                ratio));
                        },
                        TryGetSprite = (ratio, name) =>
                        {
                            Interlocked.Increment(ref counters.SpriteCalls);
                            return ratio == SpritePixelRatio.OneX
                                ? new SpriteImageSlice(name, ratio, 1, 4, 4, new byte[64], false)
                                : new SpriteImageSlice(name, ratio, 2, 8, 8, new byte[256], false);
                        },
                    }));
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
            session.SetSource(source);
            session.Start();
            var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
            var coordinator = Assert.IsType<TileLoadCoordinator<SkiaPreparedTile>>(bridge.CoordinatorObject);
            return Task.FromResult(new PermitGateFixture(session, runtime, source, counters, coordinator));
        }

        internal async Task<MapFrame> AcquireFrameAsync()
        {
            for (var attempt = 0; attempt < 500; attempt++)
            {
                var before = Runtime.FramePermitGateAcquireCount;
                var frame = Session.TryAcquireFrame();
                var after = Runtime.FramePermitGateAcquireCount;
                if (frame is not null)
                {
                    LastAcquirePermitDelta = after - before;
                    return frame;
                }
                await Task.Delay(10);
            }

            throw new TimeoutException("The permit-gate fixture did not produce a ready frame.");
        }

        internal int PreparedLabelCountForFirstTile()
        {
            var handle = Session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            var placements = Session.PlacementsForTesting;
            Assert.NotEmpty(placements);
            var placement = placements[0];
            var acquired = handle!.TryAcquire(placement.Tile);
            Assert.True(acquired.IsReady);
            Assert.NotNull(acquired.Lease);
            using (acquired.Lease)
            using (var pin = acquired.Lease!.AcquireDrawPin())
            {
                return Assert.IsType<PreparedSymbolTileData>(pin.Raw.PreparedSymbols).Labels.Count;
            }
        }

        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    private sealed class SymbolGateSource : IMvtTileSource
    {
        private readonly byte[] _payload;

        internal SymbolGateSource(int featureCount)
        {
            FeatureCount = featureCount;
            _payload = BuildTile(featureCount);
        }

        internal int FeatureCount { get; }
        internal int FetchCount;

        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            return new(MvtFetchResult.FromData(tile, _payload));
        }

        private static byte[] BuildTile(int featureCount)
        {
            var layer = new List<byte>();
            Tag(layer, 1, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("labels"));

            var values = new List<byte[]>();
            for (var index = 0; index < featureCount; index++)
            {
                var feature = new List<byte>();
                var tags = new List<byte>();
                Varint(tags, 0);
                Varint(tags, (ulong)(index * 2));
                Varint(tags, 1);
                Varint(tags, (ulong)(index * 2 + 1));
                Tag(feature, 2, 2);
                Bytes(feature, tags.ToArray());
                Tag(feature, 3, 0);
                Varint(feature, 1);
                var geometry = new List<byte>();
                Varint(geometry, 9);
                Varint(geometry, ZigZag(32 + (index * 17 % 900)));
                Varint(geometry, ZigZag(32 + (index * 31 % 900)));
                Tag(feature, 4, 2);
                Bytes(feature, geometry.ToArray());
                Tag(layer, 2, 2);
                Bytes(layer, feature.ToArray());

                values.Add(StringValue($"label-{index:D3}"));
                values.Add(StringValue($"icon-{index:D3}"));
            }

            Tag(layer, 3, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("name"));
            Tag(layer, 3, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("icon"));
            foreach (var value in values)
            {
                Tag(layer, 4, 2);
                Bytes(layer, value);
            }

            Tag(layer, 5, 0);
            Varint(layer, 1024);
            Tag(layer, 15, 0);
            Varint(layer, 2);
            var tile = new List<byte>();
            Tag(tile, 3, 2);
            Bytes(tile, layer.ToArray());
            return tile.ToArray();
        }

        private static byte[] StringValue(string value)
        {
            var encoded = new List<byte>();
            Tag(encoded, 1, 2);
            Bytes(encoded, System.Text.Encoding.UTF8.GetBytes(value));
            return encoded.ToArray();
        }

        private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

        private static void Tag(List<byte> output, int field, int wireType) =>
            Varint(output, (ulong)((field << 3) | wireType));

        private static void Bytes(List<byte> output, byte[] value)
        {
            Varint(output, (ulong)value.Length);
            output.AddRange(value);
        }

        private static void Varint(List<byte> output, ulong value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)(value | 0x80));
                value >>= 7;
            }

            output.Add((byte)value);
        }
    }

    private sealed class GateCounters
    {
        internal int GlyphEnsureCalls;
        internal int GlyphCalls;
        internal int SpriteEnsureCalls;
        internal int SpriteCalls;

        internal GateCounterSnapshot Snapshot(int fetchCount) => new(
            fetchCount,
            GlyphEnsureCalls,
            GlyphCalls,
            SpriteEnsureCalls,
            SpriteCalls);
    }

    private readonly record struct GateCounterSnapshot(
        int FetchCount,
        int GlyphEnsureCalls,
        int GlyphCalls,
        int SpriteEnsureCalls,
        int SpriteCalls);

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2);
        Bytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features)
        {
            Tag(layer, 2, 2);
            Bytes(layer, feature);
        }

        Tag(layer, 5, 0);
        Varint(layer, extent);
        Tag(layer, 15, 0);
        Varint(layer, 2);
        var tile = new List<byte>();
        Tag(tile, 3, 2);
        Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0);
        Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>();
        foreach (var value in geometry) Varint(packed, value);
        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ClosePath() => (1u << 3) | 7;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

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
