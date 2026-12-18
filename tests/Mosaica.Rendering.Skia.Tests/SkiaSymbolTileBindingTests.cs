using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class SkiaSymbolTileBindingTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_CoordinatorReadyInheritancePreservesRealSkiaPayloadAndPreparedSymbols()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var source = new CoordinatorSymbolSource();
        var renderer = new SkiaTileRenderer();
        var preparer = new SkiaSymbolTilePreparer(renderer, runtime);
        await using var coordinator = new TileLoadCoordinator<SkiaPreparedTile>(
            source,
            preparer,
            new TileLoadCoordinatorOptions(1, 1, 2)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        var tile = new TileId(0, 0, 0);

        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], context.Style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await first.WaitForOutcomeAsync(tile)).Kind);
        var firstWork = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(firstWork);
        var firstAcquire = first.TryAcquire(tile);
        Assert.True(firstAcquire.IsReady);
        Assert.NotNull(firstAcquire.Lease);
        using var firstLease = firstAcquire.Lease!;
        using var firstPin = firstLease.AcquireDrawPin();
        var firstRaw = firstPin.Raw;

        // Keep the first generation pinned while the second SubmitSnapshot
        // performs ready-current inheritance; this is the real coordinator
        // generation boundary, not two manually fabricated leases.
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], context.Style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var secondWork = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(secondWork);
        var secondAcquire = second.TryAcquire(tile);
        Assert.True(secondAcquire.IsReady);
        Assert.NotNull(secondAcquire.Lease);
        using var secondLease = secondAcquire.Lease!;
        using var secondPin = secondLease.AcquireDrawPin();

        Assert.Same(firstRaw, secondPin.Raw);
        Assert.Same(firstRaw.PreparedSymbols, secondPin.Raw.PreparedSymbols);
        Assert.Equal(firstLease.Key, secondLease.Key);
        Assert.Equal(firstWork!.FetchStartCount, secondWork!.FetchStartCount);
        Assert.Equal(firstWork.DecodeStartCount, secondWork.DecodeStartCount);
        Assert.Equal(firstWork.PrepareStartCount, secondWork.PrepareStartCount);
        Assert.Equal(firstWork.ReadyCurrentReuseCount + 1, secondWork.ReadyCurrentReuseCount);
        Assert.Equal(1, source.FetchCount);
    }

    [Fact]
    public async Task A6_ContentRevisionChangeCreatesDistinctSkiaPayloadAndIdentity()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        using var first = preparer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([]),
            context.Style,
            new TileContentRevision(1));
        using var second = preparer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([]),
            context.Style,
            new TileContentRevision(2));

        Assert.NotEqual(first.Key, second.Key);
        Assert.NotEqual(first.Key.ContentRevision, second.Key.ContentRevision);
        Assert.NotSame(first, second);
        Assert.NotSame(first.PreparedSymbols, second.PreparedSymbols);
        Assert.Equal(first.Key.ContentRevision, first.PreparedSymbols!.ContentRevision);
        Assert.Equal(second.Key.ContentRevision, second.PreparedSymbols!.ContentRevision);
    }

    [Fact]
    public async Task A6_StyleRevisionChangeDoesNotReuseBoundRuntimePayload()
    {
        var firstContext = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"]}}]}"u8,
            new StyleBaseLocation("style-a"));
        var secondContext = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"B\",\"text-font\":[\"A\"]}}]}"u8,
            new StyleBaseLocation("style-b"));
        await using var firstRuntime = new SymbolPreparationRuntime(
            firstContext,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        await using var secondRuntime = new SymbolPreparationRuntime(
            secondContext,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var renderer = new SkiaTileRenderer();
        var firstPreparer = new SkiaSymbolTilePreparer(renderer, firstRuntime);
        var secondPreparer = new SkiaSymbolTilePreparer(renderer, secondRuntime);
        var tile = new TileId(3, 2, 3);
        var content = new TileContentRevision(17);
        using var first = firstPreparer.PrepareTile(
            "s", tile, new DecodedVectorTile([]), firstContext.Style, content);
        using var second = secondPreparer.PrepareTile(
            "s", tile, new DecodedVectorTile([]), secondContext.Style, content);

        Assert.NotEqual(firstContext.Style.Revision, secondContext.Style.Revision);
        Assert.NotEqual(first.Key.StyleRevision, second.Key.StyleRevision);
        Assert.Equal(first.Key.SourceId, second.Key.SourceId);
        Assert.Equal(first.Key.Tile, second.Key.Tile);
        Assert.Equal(first.Key.ContentRevision, second.Key.ContentRevision);
        Assert.NotSame(first, second);
        Assert.NotSame(first.PreparedSymbols, second.PreparedSymbols);
        Assert.Equal(first.Key.StyleRevision, first.PreparedSymbols!.StyleRevision);
        Assert.Equal(second.Key.StyleRevision, second.PreparedSymbols!.StyleRevision);
    }

    [Fact]
    public async Task BoundPreparerTransfersExactPayloadAndSkipsNativeSymbolPaths()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}}]}"u8,
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);

        using var tile = preparer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([
                new DecodedLayer(
                    "roads",
                    2,
                    512,
                    [new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(12, 34)]),
                        new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") })]),
            ]),
            context.Style,
            new TileContentRevision(7));

        Assert.Equal(new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(7), context.Style.Revision, RenderBackendKind.Skia), tile.Key);
        Assert.NotNull(tile.PreparedSymbols);
        Assert.Equal("s", tile.PreparedSymbols!.SourceId);
        Assert.Equal(new TileId(0, 0, 0), tile.PreparedSymbols.Tile);
        Assert.Equal(new TileContentRevision(7), tile.PreparedSymbols.ContentRevision);
        Assert.Equal(context.Style.Revision, tile.PreparedSymbols.StyleRevision);
        Assert.Equal(1, runtime.LiveRegistrationCount);
        Assert.Empty(tile.TypedDrawables);
    }

    [Fact]
    public async Task BoundPreparerRejectsDifferentStyleBeforeRuntimeSideEffects()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}}]}"u8,
            new StyleBaseLocation("base"));
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.Accepted;
            },
        };
        var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        await using var runtimeOwner = runtime;
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        var differentStyle = StyleCompiler.Compile("{\"version\":8,\"sources\":{},\"layers\":[]}"u8);

        Assert.Throws<ArgumentException>(() => preparer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([
                new DecodedLayer(
                    "roads",
                    2,
                    512,
                    [new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(0, 0)]),
                        new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") })]),
            ]),
            differentStyle,
            new TileContentRevision(1)));
        Assert.Equal(0, ensureCalls);
        Assert.Equal(0, runtime.LiveRegistrationCount);
    }

    [Fact]
    public async Task RendererFailureRollsBackTheAlreadyPreparedSymbolPayload()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}},{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\"}]}"u8,
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "roads",
                2,
                512,
                [
                    new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(0, 0)]),
                        new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") }),
                    new DecodedFeature(
                        null,
                        new MvtLineGeometry([[new TileLocalPoint(0, 0), new TileLocalPoint(1, 1)]]),
                        new Dictionary<string, MvtValue>()),
                ]),
        ]);

        var previousObserver = SkiaPathBuilder.PathCreatedForTesting;
        SkiaPathBuilder.PathCreatedForTesting = _ => throw new InvalidOperationException("path preparation");
        try
        {
            Assert.Throws<InvalidOperationException>(() => preparer.PrepareTile(
                "s",
                new TileId(0, 0, 0),
                decoded,
                context.Style,
                new TileContentRevision(1)));
            Assert.Equal(0, runtime.LiveRegistrationCount);
        }
        finally
        {
            SkiaPathBuilder.PathCreatedForTesting = previousObserver;
        }
    }

    [Fact]
    public void LegacyRendererTileHasNoSymbolPayload()
    {
        var style = LineStyle();
        using var tile = new SkiaTileRenderer().PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([]),
            style,
            new TileContentRevision(1));

        Assert.Null(tile.PreparedSymbols);
    }

    [Fact]
    public async Task PlannerExtractorReturnsTheExactLivePayloadWithoutRepreparing()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        using var tile = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime).PrepareTile(
            "s",
            new TileId(0, 0, 0),
            new DecodedVectorTile([]),
            context.Style,
            new TileContentRevision(1));
        var lease = new PreparedTileLease<SkiaPreparedTile>(
            tile.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(tile, static () => { }),
            static _ => { });
        PreparedSymbolTileData? extracted = null;
        var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            candidate => candidate.IsDisposed ? null : candidate.PreparedSymbols,
            new LabelFramePlannerTestHooks
            {
                CandidateFrameFactory = (visible, _) =>
                {
                    extracted = visible[0].Prepared;
                    return new PointLabelFrameResult([], 0);
                },
            });

        using var frame = planner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tile.Key.Tile, 0), lease)],
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(100, 100), 1)),
            CancellationToken.None);

        Assert.Same(tile.PreparedSymbols, extracted);
        lease.Dispose();
    }

    [Fact]
    public void ConstructorRejectsIdentityBeforeOwnershipTransfer()
    {
        var style = LineStyle();
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var wrongKey = new PreparedTileKey("other", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia);

        Assert.Throws<ArgumentException>(() => new SkiaPreparedTile(wrongKey, [], payload));
        Assert.False(payload.IsDisposed);
        payload.Dispose();
    }

    [Fact]
    public void ConstructorCommitHookFailureLeavesCallerOwnedResourcesUntouched()
    {
        var style = LineStyle();
        var path = new SKPath();
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var pathReleases = 0;
        var symbolReleases = 0;

        Assert.Throws<InvalidOperationException>(() => new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia),
            [],
            payload,
            new SkiaPreparedTileTestHooks
            {
                PathRelease = _ => pathReleases++,
                SymbolRelease = _ => symbolReleases++,
                BeforeOwnershipCommit = () => throw new InvalidOperationException("commit hook"),
            }));

        Assert.Equal(0, pathReleases);
        Assert.Equal(0, symbolReleases);
        Assert.False(payload.IsDisposed);
        path.Dispose();
        payload.Dispose();
    }

    [Fact]
    public async Task CompositePreparerRollsBackPathsAndPayloadWhenOwnershipCommitFails()
    {
        var context = StyleDocumentContext.Load(SymbolAndLineStyleJson(), new StyleBaseLocation("base"));
        var pathReleases = 0;
        var payloadReleases = 0;
        var runtimeHooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterPreparedDisposed = _ => payloadReleases++,
        };
        var hooks = new SkiaPreparedTileTestHooks
        {
            BeforeOwnershipCommit = () => throw new InvalidOperationException("ownership commit"),
        };
        var previousPathObserver = SkiaTileRenderer.PathDisposedForTesting;
        SkiaTileRenderer.PathDisposedForTesting = _ => pathReleases++;
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: runtimeHooks);
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime, hooks);

        try
        {
            Assert.Throws<InvalidOperationException>(() => preparer.PrepareTile(
                "s",
                new TileId(0, 0, 0),
                SymbolTileWithLine(),
                context.Style,
                new TileContentRevision(1)));
            Assert.Equal(1, pathReleases);
            Assert.Equal(1, payloadReleases);
            Assert.Equal(0, runtime.LiveRegistrationCount);
        }
        finally
        {
            SkiaTileRenderer.PathDisposedForTesting = previousPathObserver;
        }
    }

    [Fact]
    public async Task CompositePreparerRollsBackPathsAndPayloadWhenIdentityIsRejected()
    {
        var context = StyleDocumentContext.Load(SymbolAndLineStyleJson(), new StyleBaseLocation("base"));
        var pathReleases = 0;
        var payloadReleases = 0;
        var runtimeHooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterPreparedDisposed = _ => payloadReleases++,
        };
        var hooks = new SkiaPreparedTileTestHooks
        {
            KeyOverride = key => new PreparedTileKey(
                "wrong-source",
                key.Tile,
                key.ContentRevision,
                key.StyleRevision,
                key.BackendKind),
        };
        var previousPathObserver = SkiaTileRenderer.PathDisposedForTesting;
        SkiaTileRenderer.PathDisposedForTesting = _ => pathReleases++;
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: runtimeHooks);
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime, hooks);

        try
        {
            Assert.Throws<ArgumentException>(() => preparer.PrepareTile(
                "s",
                new TileId(0, 0, 0),
                SymbolTileWithLine(),
                context.Style,
                new TileContentRevision(1)));
            Assert.Equal(1, pathReleases);
            Assert.Equal(1, payloadReleases);
            Assert.Equal(0, runtime.LiveRegistrationCount);
        }
        finally
        {
            SkiaTileRenderer.PathDisposedForTesting = previousPathObserver;
        }
    }

    [Fact]
    public void DisposeReleasesPathsAndPayloadExactlyOnceAndContinuesAfterPathFailure()
    {
        var style = LineStyle();
        var path = new SKPath();
        var layer = style.Layers[0];
        var feature = new SkiaPreparedFeature(
            MvtGeometryKind.LineString,
            [path],
            new SkiaPaintDescriptor(layer.Line!.Color, layer.Line.Opacity, layer.Line.Width),
            null);
        var drawable = new SkiaPreparedDrawable(layer, [new SkiaExtentBatch(512, [feature])]);
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var pathReleases = 0;
        var symbolReleases = 0;
        using var tile = new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia),
            [drawable],
            payload,
            new SkiaPreparedTileTestHooks
            {
                PathRelease = _ =>
                {
                    pathReleases++;
                    throw new InvalidOperationException("path release");
                },
                SymbolRelease = _ => symbolReleases++,
            });

        Assert.Throws<InvalidOperationException>(() => tile.Dispose());
        Assert.Equal(1, pathReleases);
        Assert.Equal(1, symbolReleases);
        tile.Dispose();
        Assert.Equal(1, pathReleases);
        Assert.Equal(1, symbolReleases);
    }

    [Fact]
    public void DisposePayloadReleaseExceptionIsRethrownAndDoubleDisposeIsNoOp()
    {
        var style = LineStyle();
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var payloadException = new InvalidOperationException("payload release");
        var payloadReleases = 0;
        var tile = new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia),
            [],
            payload,
            new SkiaPreparedTileTestHooks
            {
                SymbolRelease = _ =>
                {
                    payloadReleases++;
                    throw payloadException;
                },
            });

        var first = Assert.Throws<InvalidOperationException>(() => tile.Dispose());
        Assert.Same(payloadException, first);
        Assert.Equal(1, payloadReleases);
        tile.Dispose();
        Assert.Equal(1, payloadReleases);
        payload.Dispose();
    }

    [Fact]
    public void DisposePathAndPayloadExceptionsReleaseEverythingAndRethrowFirst()
    {
        var style = LineStyle();
        var path = new SKPath();
        var layer = style.Layers[0];
        var drawable = new SkiaPreparedDrawable(
            layer,
            [new SkiaExtentBatch(512, [new SkiaPreparedFeature(
                MvtGeometryKind.LineString,
                [path],
                new SkiaPaintDescriptor(layer.Line!.Color, layer.Line.Opacity, layer.Line.Width),
                null)])]);
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var pathException = new InvalidOperationException("path release");
        var payloadException = new InvalidOperationException("payload release");
        var pathReleases = 0;
        var payloadReleases = 0;
        var tile = new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia),
            [drawable],
            payload,
            new SkiaPreparedTileTestHooks
            {
                PathRelease = _ =>
                {
                    pathReleases++;
                    throw pathException;
                },
                SymbolRelease = _ =>
                {
                    payloadReleases++;
                    throw payloadException;
                },
            });

        var first = Assert.Throws<InvalidOperationException>(() => tile.Dispose());
        Assert.Same(pathException, first);
        Assert.Equal(1, pathReleases);
        Assert.Equal(1, payloadReleases);
        tile.Dispose();
        Assert.Equal(1, pathReleases);
        Assert.Equal(1, payloadReleases);
        payload.Dispose();
        path.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ParallelDisposeReleasesSymbolPayloadExactlyOnce()
    {
        var style = LineStyle();
        var payload = EmptyPayload("s", new TileId(0, 0, 0), style.Revision, new TileContentRevision(1));
        var symbolReleases = 0;
        var disposeBarrier = new Barrier(2);
        var disposeAttempts = 0;
        using var tile = new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), new TileContentRevision(1), style.Revision, RenderBackendKind.Skia),
            [],
            payload,
            new SkiaPreparedTileTestHooks
            {
                BeforeDisposeAttempt = () =>
                {
                    if (Interlocked.Increment(ref disposeAttempts) <= 2)
                    {
                        disposeBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    }
                },
                SymbolRelease = _ => Interlocked.Increment(ref symbolReleases),
            });

        var disposals = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => tile.Dispose()))
            .ToArray();
        await Task.WhenAll(disposals);

        Assert.Equal(1, symbolReleases);
    }

    private static PreparedSymbolTileData EmptyPayload(
        string source,
        TileId tile,
        long styleRevision,
        TileContentRevision contentRevision) =>
        new(
            source,
            tile,
            contentRevision,
            styleRevision,
            [],
            []);

    private static CompiledStyle LineStyle() => StyleCompiler.Compile(
        "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\",\"paint\":{\"line-width\":2}}]}"u8);

    private static ReadOnlySpan<byte> SymbolAndLineStyleJson() =>
        "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}},{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\"}]}"u8;

    private static DecodedVectorTile SymbolTileWithLine() => new([
        new DecodedLayer(
            "roads",
            2,
            512,
            [
                new DecodedFeature(
                    null,
                    new MvtPointGeometry([new TileLocalPoint(0, 0)]),
                    new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") }),
                new DecodedFeature(
                    null,
                    new MvtLineGeometry([[new TileLocalPoint(0, 0), new TileLocalPoint(1, 1)]]),
                    new Dictionary<string, MvtValue>()),
            ]),
    ]);

    private sealed class CoordinatorSymbolSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("s", new TilePyramidSpec(0, 14, wrapX: true));

        internal int FetchCount;

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            return new(MvtFetchResult.FromData(tile, [1]));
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
}
