using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class SymbolPreparationRuntimeTests
{
    [Fact]
    public async Task VisibleGlyphCapture_RepeatedSuccessfulOwnerIsReadOncePerInvocation()
    {
        var captures = 0;
        var ensures = 0;
        var diagnostics = new AssetDemandDiagnostics();
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                BeforeVisibleGlyphStateCapture = () => captures++,
                EnsureRangeRequested = (_, _) => { ensures++; return GlyphEnsureResult.Accepted; },
                DemandDiagnostics = diagnostics,
            });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0),
            Tile(Feature("name", "A")), new TileContentRevision(1));
        captures = ensures = 0;
        var request = prepared.GetRequest(0);
        var equalRequest = new PreparedGlyphRequest(request.FontStack, request.Range, request.RepresentativeCodePoint);
        var demands = Enumerable.Range(0, 40).Select(i =>
            new VisibleGlyphDemand(prepared, i % 2 == 0 ? request : equalRequest, 0)).ToArray();
        Assert.Equal(0, runtime.EnsureVisibleGlyphDemands(demands));
        Assert.Equal(1, captures);
        Assert.Equal(1, ensures);
        var after = diagnostics.GetSnapshot();
        Assert.Equal(40, after.GlyphInputDemandCount);
        Assert.Equal(1, after.GlyphDistinctIdentityCount);
        runtime.EnsureVisibleGlyphDemands(demands);
        Assert.Equal(2, captures);
        Assert.Equal(2, ensures);
    }

    [Fact]
    public async Task VisibleGlyphCapture_FailedCapturesDoNotSuppressValidOrDistinctOwnersAndValidation()
    {
        var captures = 0;
        var ensures = 0;
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                BeforeVisibleGlyphStateCapture = () => captures++,
                EnsureRangeRequested = (_, _) => { ensures++; return GlyphEnsureResult.Accepted; },
            });
        using var first = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("name", "A")), new TileContentRevision(1));
        using var second = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("name", "A")), new TileContentRevision(2));
        var request = first.GetRequest(0);
        var mismatch = new PreparedGlyphRequest(request.FontStack, "256-511", 256);
        captures = ensures = 0;
        runtime.EnsureVisibleGlyphDemands([
            new(first, request, -1), new(first, mismatch, 0), new(first, request, 0),
            new(first, request, 0), new(second, second.GetRequest(0), 0), new(second, request, 0)]);
        Assert.Equal(4, captures); // Two failed captures, two successful owners.
        Assert.Equal(1, ensures);
        Assert.Throws<ArgumentNullException>(() => runtime.EnsureVisibleGlyphDemands(
            [new(first, request, 0), new(first, null!, 0)]));
        Assert.Throws<ArgumentNullException>(() => runtime.EnsureVisibleGlyphDemands(
            [new(first, request, 0), new(null!, request, 0)]));
        await using var foreignRuntime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var foreign = foreignRuntime.PrepareTile("src", new TileId(0, 0, 0),
            Tile(Feature("name", "A")), new TileContentRevision(1));
        Assert.Throws<ArgumentException>(() => runtime.EnsureVisibleGlyphDemands(
            [new(first, request, 0), new(foreign, request, 0)]));
    }

    [Fact]
    public async Task VisibleGlyphCapture_DisposalBetweenDuplicatesKeepsFirstOwnerWithoutRecapture()
    {
        var captures = 0;
        var ensures = 0;
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                BeforeVisibleGlyphStateCapture = () => captures++,
                EnsureRangeRequested = (_, _) => { ensures++; return GlyphEnsureResult.Accepted; },
            });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0),
            Tile(Feature("name", "A")), new TileContentRevision(1));
        var request = prepared.GetRequest(0);
        captures = ensures = 0;
        var demands = new DisposeBetweenDemands(prepared, request);
        Assert.Equal(0, runtime.EnsureVisibleGlyphDemands(demands));
        Assert.True(prepared.IsDisposed);
        Assert.Equal(1, captures);
        Assert.Equal(1, ensures); // The first owner was retained before, too.
    }

    private sealed class DisposeBetweenDemands(PreparedSymbolTileData prepared, PreparedGlyphRequest request)
        : IReadOnlyList<VisibleGlyphDemand>
    {
        public int Count => 2;
        public VisibleGlyphDemand this[int index] => new(prepared, request, 0);
        public IEnumerator<VisibleGlyphDemand> GetEnumerator()
        {
            yield return this[0];
            prepared.Dispose();
            yield return this[1];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task A1_PointAndLinePreparationCountersAreSemanticAndDiagnosticsOffMatches()
    {
        var context = Style("{name}", "marker", includeFilter: true);
        var diagnostics = new SymbolPreparationDiagnostics();
        var sink = new CountingSink();
        var collector = new LabelPathDiagnosticCollector();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            var fixture = Tile(
                new DecodedFeature(
                    null,
                    new MvtPointGeometry(new[] { new TileLocalPoint(10, 20) }),
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("point"),
                        ["ok"] = MvtValue.FromString("yes"),
                    }),
                new DecodedFeature(
                    null,
                    new MvtLineGeometry(new[]
                    {
                        new[] { new TileLocalPoint(10, 20), new TileLocalPoint(20, 30) },
                    }),
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("line"),
                        ["ok"] = MvtValue.FromString("yes"),
                    }),
                new DecodedFeature(
                    null,
                    new MvtPointGeometry(new[] { new TileLocalPoint(30, 40) }),
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("filtered"),
                        ["ok"] = MvtValue.FromString("no"),
                    }),
                new DecodedFeature(
                    null,
                    null!,
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("unsupported"),
                        ["ok"] = MvtValue.FromString("yes"),
                    }));
            await using var observedRuntime = new SymbolPreparationRuntime(
                context,
                new FakeResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    PreparationDiagnostics = diagnostics,
                });
            using var observed = observedRuntime.PrepareTile(
                "src",
                new TileId(2, 1, 0),
                fixture,
                new TileContentRevision(1));

            var snapshot = diagnostics.GetSnapshot();
            Assert.Equal(1, snapshot.BuildStarts);
            Assert.Equal(1, snapshot.PointPrepares);
            Assert.Equal(1, snapshot.LinePrepares);
            Assert.Equal(1, snapshot.Publishes);
            Assert.Equal(2, observed.Labels.Count);

            await using var unobservedRuntime = new SymbolPreparationRuntime(
                context,
                new FakeResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { });
            using var unobserved = unobservedRuntime.PrepareTile(
                "src",
                new TileId(2, 1, 0),
                fixture,
                new TileContentRevision(1));

            Assert.Equal(observed.Labels.Count, unobserved.Labels.Count);
            for (var index = 0; index < observed.Labels.Count; index++)
            {
                var observedLabel = observed.Labels[index];
                var unobservedLabel = unobserved.Labels[index];
                Assert.Equal(observedLabel.Identity, unobservedLabel.Identity);
                Assert.Equal(observedLabel.Geometry.IsLine, unobservedLabel.Geometry.IsLine);
                Assert.Equal(observedLabel.Text?.ResolvedText, unobservedLabel.Text?.ResolvedText);
                Assert.Equal(observedLabel.Text?.FontStack, unobservedLabel.Text?.FontStack);
                Assert.Equal(observedLabel.Text?.CodePoints, unobservedLabel.Text?.CodePoints);
                Assert.Equal(observedLabel.Icon.Kind, unobservedLabel.Icon.Kind);
                Assert.Equal(observedLabel.Icon.Image, unobservedLabel.Icon.Image);
                Assert.Equal(observedLabel.IconRequested, unobservedLabel.IconRequested);
            }

            Assert.Equal(
                observed.DeferredSymbols.Select(static symbol =>
                    (symbol.Identity, symbol.GeometryKind, symbol.Reason)),
                unobserved.DeferredSymbols.Select(static symbol =>
                    (symbol.Identity, symbol.GeometryKind, symbol.Reason)));
            Assert.Equal(observed.RequestsForTest(), unobserved.RequestsForTest());
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
        }
    }

    [Fact]
    public async Task PrepareTile_UsesDocumentOrderFilterAndPointOrdinals()
    {
        var context = Style("{name}", "", includeSkippedLayer: true);
        var resolver = new FakeResolver();
        await using var runtime = new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(1, 1), static () => { });
        var decoded = Tile(
            new DecodedFeature(7, new MvtPointGeometry(new[] { new TileLocalPoint(1, 2), new TileLocalPoint(3, 4) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AA") }),
            new DecodedFeature(9, new MvtPointGeometry(new[] { new TileLocalPoint(5, 6) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("B") }),
            new DecodedFeature(8, new MvtLineGeometry(new[] { new[] { new TileLocalPoint(1, 2), new TileLocalPoint(2, 3) } }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("line") }));

        using var prepared = runtime.PrepareTile("src", new TileId(2, 1, 2), decoded, new TileContentRevision(5));
        Assert.Equal(4, prepared.Labels.Count);
        Assert.All(prepared.Labels, label => Assert.Equal(1, label.Identity.DocumentLayerIndex));
        Assert.All(prepared.Labels, label =>
        {
            Assert.Equal("src", label.Identity.SourceId);
            Assert.Equal(new TileId(2, 1, 2), label.Identity.Tile);
            Assert.Equal(new TileContentRevision(5), label.Identity.ContentRevision);
            Assert.Equal(context.Style.Revision, label.Identity.StyleRevision);
            Assert.Equal("label", label.Identity.StyleLayerId);
            Assert.Equal("roads", label.Identity.SourceLayer);
        });
        Assert.Equal(new[] { 0, 1, 0, 0 }, prepared.Labels.Select(label => label.Identity.LabelInstanceOrdinal));
        Assert.Equal(new[] { 0, 0, 1, 2 }, prepared.Labels.Select(label => label.Identity.FeatureStableOrdinal));
        Assert.Equal(new TileLocalPoint(1, 2), prepared.Labels[0].Anchor);
        Assert.Equal(4096u, prepared.Labels[0].Extent);
        Assert.Single(prepared.Labels[0].Text!.GlyphRequests);
        Assert.True(prepared.Labels[3].Geometry.IsLine);
    }

    [Fact]
    public async Task PrepareTile_AppliesInvariantTransformAndEnumeratesUnicodeScalars()
    {
        var context = Style("{name}", "", transform: "uppercase");
        await using var runtime = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("a😀") })),
            new TileContentRevision(1));

        var text = Assert.Single(prepared.Labels).Text!;
        Assert.Equal("A😀", text.ResolvedText);
        Assert.Equal(new[] { 0x41, 0x1F600 }, text.CodePoints);
        Assert.Equal(new[] { "0-255", "128512-128767" }, text.GlyphRequests.Select(request => request.Range));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareTile_IsNonblockingWhileGlyphFlightStartIsBarred()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>()),
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(1, 1) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        var elapsedMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Assert.True(elapsedMilliseconds < 500, $"Prepare unexpectedly waited {elapsedMilliseconds} ms.");
        barrier.Set();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareFrame_IsNonblockingBeforeResolverFlightCompletes()
    {
        using var barrier = new ManualResetEventSlim(false);
        var resolver = new FakeResolver
        {
            Result = StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])),
        };
        var options = GlyphAssetManagerOptions.Create(beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1));

        Assert.Equal(0, resolver.GlyphCalls);
        var frameTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 128), 1))));
        var frame = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(frame.Candidates);
        Assert.Equal(0, resolver.GlyphCalls);

        barrier.Set();
        await WaitUntilAsync(() => resolver.GlyphCalls == 1);
        await WaitUntilAsync(() =>
        {
            var probe = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
                new ViewportSnapshot(
                    new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(128, 128), 1)));
            return probe.Candidates.Count == 1;
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P94a_A1_A7_A8_RepeatedRuntimeDemandsAggregateByIdentityWithoutDuplicateWork()
    {
        var diagnostics = new AssetDemandDiagnostics();
        var resolver = new BlockingResolver();
        var hooks = new SymbolPreparationRuntimeTestHooks { DemandDiagnostics = diagnostics };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(FeatureAt("name", "value", 0, 0)), new TileContentRevision(1));
        using var preparedSecond = runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(FeatureAt("name", "value", 2048, 2048)), new TileContentRevision(2));

        var preparedTiles = new[] { prepared, preparedSecond };
        var firstReadiness = runtime.EnsureFrameAssetDemands(preparedTiles, 1);
        // Release the glyph only after the runtime has sampled the pending state.
        resolver.Complete(StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        Assert.False(firstReadiness.IsResolved);
        var firstSnapshot = diagnostics.GetSnapshot();
        Assert.Equal(1, firstSnapshot.GlyphDemandPassCount);
        Assert.Equal(2, firstSnapshot.GlyphInputDemandCount);
        Assert.Equal(1, firstSnapshot.GlyphDistinctIdentityCount);
        Assert.Equal(1, firstSnapshot.GlyphManagerAdmissionCount);
        Assert.Equal(1, firstSnapshot.GlyphAcceptedCount);
        await WaitUntilAsync(() => resolver.GlyphCalls == 1
            && runtime.TryGetGlyph(prepared, ["A"], 65, out _)
            && runtime.TryGetGlyph(preparedSecond, ["A"], 65, out _));

        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            new VisiblePreparedSymbolTile(preparedSecond, new TilePlacement(preparedSecond.Tile, 0)),
        };
        var planner = new PointLabelCandidatePlanner(runtime);
        var frameAtZero = planner.PrepareFrame(
            visible,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 128), 1)));
        var zeroCandidates = frameAtZero.Candidates.ToArray();
        Assert.Equal(2, zeroCandidates.Length);
        Assert.All(zeroCandidates, candidate =>
        {
            Assert.Equal("A", candidate.Layout.Text);
            Assert.Equal(new[] { "A" }, candidate.Layout.FontStack);
            Assert.Contains(candidate.Layout.LabelIdentity, preparedTiles.SelectMany(tile => tile.Labels.Select(label => label.Identity)));
        });
        Assert.Equal(
            preparedTiles.SelectMany(tile => tile.Labels).Select(label => label.Text!.ResolvedText).OrderBy(value => value),
            zeroCandidates.Select(candidate => candidate.Layout.Text).OrderBy(value => value));

        var frameAtChangedCamera = planner.PrepareFrame(
            visible,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 4, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 128), 1)));
        var changedCandidates = frameAtChangedCamera.Candidates.ToArray();
        Assert.Equal(zeroCandidates.Length, changedCandidates.Length);
        Assert.Equal(
            zeroCandidates.Select(candidate => (candidate.Layout.LabelIdentity, candidate.Layout.Text, candidate.Layout.FontStack.ToArray())),
            changedCandidates.Select(candidate => (candidate.Layout.LabelIdentity, candidate.Layout.Text, candidate.Layout.FontStack.ToArray())));
        Assert.True(runtime.EnsureFrameAssetDemands(preparedTiles, 1).IsResolved);

        var snapshot = diagnostics.GetSnapshot();
        Assert.Equal(4, snapshot.GlyphDemandPassCount);
        Assert.Equal(8, snapshot.GlyphInputDemandCount);
        Assert.Equal(4, snapshot.GlyphDistinctIdentityCount);
        Assert.Equal(4, snapshot.GlyphManagerAdmissionCount);
        Assert.Equal(1, snapshot.GlyphAcceptedCount);
        Assert.Equal(3, snapshot.GlyphAlreadyTrackedCount);
        Assert.Equal(1, snapshot.GlyphResolverFlightStartCount);
        Assert.Equal(1, snapshot.GlyphPbfDecodeStartCount);
        Assert.Equal(1, snapshot.GlyphReadyPublishCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P94a_A6_GlyphAndSpriteFailuresRemainIndependentInBothDirections()
    {
        await VerifyDirectionAsync(spriteFailure: true);
        await VerifyDirectionAsync(spriteFailure: false);

        static async Task VerifyDirectionAsync(bool spriteFailure)
        {
            var resolver = new MixedAssetResolver(spriteFailure);
            var diagnostics = new AssetDemandDiagnostics();
            var hooks = new SymbolPreparationRuntimeTestHooks { DemandDiagnostics = diagnostics };
            await using var runtime = new SymbolPreparationRuntime(
                StyleWithSprite(), resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
            using var prepared = runtime.PrepareTile(
                "src", new TileId(0, 0, 0), Tile(Feature("name", "value")), new TileContentRevision(1));

            _ = runtime.EnsureFrameAssetDemands([prepared], 1);
            if (spriteFailure)
            {
                await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 65, out _)
                    && runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out _));
                var readiness = runtime.EnsureFrameAssetDemands([prepared], 1);
                Assert.True(readiness.GlyphsResolved);
                Assert.True(readiness.SpritesResolved);
                Assert.False(runtime.IsSpriteAtlasReady(SpritePixelRatio.OneX));
                Assert.False(runtime.TryGetGlyphFailure(prepared.GetRequest(0), out _));
                Assert.Equal(1, resolver.GlyphCalls);
                Assert.Equal(2, resolver.SpriteCalls);
                var snapshot = diagnostics.GetSnapshot();
                Assert.Equal(1, snapshot.SpriteAtlasBuildStartCount);
                Assert.Equal(0, snapshot.SpriteAtlasReadyPublishCount);
                Assert.Equal(1, snapshot.SpriteFailurePublishCount);

                Assert.True(runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out var firstSpriteFailure));
                var glyphCallsBeforeInvalidate = resolver.GlyphCalls;
                var glyphDecodeBeforeInvalidate = snapshot.GlyphPbfDecodeStartCount;
                var glyphPublishBeforeInvalidate = snapshot.GlyphReadyPublishCount;
                runtime.InvalidateSpriteDemandForTesting(SpritePixelRatio.OneX);
                _ = runtime.EnsureFrameAssetDemands([prepared], 1);
                await WaitUntilAsync(() => runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out var secondSpriteFailure)
                    && secondSpriteFailure.FailureEpoch > firstSpriteFailure.FailureEpoch);
                Assert.Equal(glyphCallsBeforeInvalidate, resolver.GlyphCalls);
                Assert.True(runtime.TryGetGlyph(prepared, ["A"], 65, out _));
                Assert.False(runtime.TryGetGlyphFailure(prepared.GetRequest(0), out _));
                var afterInvalidate = diagnostics.GetSnapshot();
                Assert.Equal(glyphDecodeBeforeInvalidate, afterInvalidate.GlyphPbfDecodeStartCount);
                Assert.Equal(glyphPublishBeforeInvalidate, afterInvalidate.GlyphReadyPublishCount);
            }
            else
            {
                await WaitUntilAsync(() => runtime.TryGetGlyphFailure(prepared.GetRequest(0), out _)
                    && runtime.IsSpriteAtlasReady(SpritePixelRatio.OneX));
                var readiness = runtime.EnsureFrameAssetDemands([prepared], 1);
                Assert.False(readiness.GlyphsResolved);
                Assert.True(readiness.SpritesResolved);
                Assert.False(runtime.TryGetGlyph(prepared, ["A"], 65, out _));
                Assert.Equal(1, resolver.GlyphCalls);
                Assert.Equal(2, resolver.SpriteCalls);
                var snapshot = diagnostics.GetSnapshot();
                Assert.Equal(1, snapshot.SpriteAtlasBuildStartCount);
                Assert.Equal(1, snapshot.SpriteAtlasReadyPublishCount);
                Assert.Equal(0, snapshot.SpriteFailurePublishCount);

                Assert.True(runtime.TryGetGlyphFailure(prepared.GetRequest(0), out var firstGlyphFailure));
                var spriteCallsBeforeInvalidate = resolver.SpriteCalls;
                var spriteBuildBeforeInvalidate = snapshot.SpriteAtlasBuildStartCount;
                var spriteReadyBeforeInvalidate = snapshot.SpriteAtlasReadyPublishCount;
                runtime.InvalidateGlyphDemandForTesting(["A"], 65);
                _ = runtime.EnsureFrameAssetDemands([prepared], 1);
                await WaitUntilAsync(() => runtime.TryGetGlyphFailure(prepared.GetRequest(0), out var secondGlyphFailure)
                    && secondGlyphFailure.FailureEpoch > firstGlyphFailure.FailureEpoch);
                Assert.Equal(spriteCallsBeforeInvalidate, resolver.SpriteCalls);
                Assert.True(runtime.IsSpriteAtlasReady(SpritePixelRatio.OneX));
                Assert.False(runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out _));
                var afterInvalidate = diagnostics.GetSnapshot();
                Assert.Equal(spriteBuildBeforeInvalidate, afterInvalidate.SpriteAtlasBuildStartCount);
                Assert.Equal(spriteReadyBeforeInvalidate, afterInvalidate.SpriteAtlasReadyPublishCount);
            }
        }
    }

    [Fact]
    public async Task A5_AssetReadinessReevaluatesCandidatesWithoutRepreparingTile()
    {
        await VerifyGlyphReadinessAsync();
        await VerifySpriteReadinessAsync();

        async Task VerifyGlyphReadinessAsync()
        {
            var glyphReady = false;
            var spriteReady = true;
            var diagnostics = new SymbolPreparationDiagnostics();
            var context = StyleWithSpriteOptional();
            SpriteAtlasIdentity? atlas = null;
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                PreparationDiagnostics = diagnostics,
                EnsureRangeRequested = static (_, _) => GlyphEnsureResult.AlreadyTracked,
                TryGetGlyph = (_, codePoint) => glyphReady && codePoint == 65
                    ? TestGlyph(65)
                    : null,
                EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlas!),
                TryGetSprite = (_, name) => spriteReady && name == "marker"
                    ? TestSprite("marker")
                    : null,
            };
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new FakeResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                testHooks: hooks);
            atlas = new SpriteAtlasIdentity(new object(), context.Base, context.Style.Sprite!, SpritePixelRatio.OneX);
            using var prepared = runtime.PrepareTile(
                "src", new TileId(0, 0, 0), Tile(Feature("name", "ignored")), new TileContentRevision(1));
            var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
            var viewport = TestViewport();
            var pending = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport);
            Assert.Empty(pending.Candidates);
            var pendingIcon = Assert.Single(pending.IconCandidates);
            var before = diagnostics.GetSnapshot();

            glyphReady = true;
            var ready = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport);
            Assert.Single(ready.Candidates);
            Assert.Single(ready.IconCandidates);
            Assert.Equal(
                Assert.Single(ready.Candidates).Layout.LabelIdentity,
                Assert.Single(prepared.Labels).Identity);
            Assert.Equal(pendingIcon.Layout.LabelIdentity, Assert.Single(ready.IconCandidates).Layout.LabelIdentity);
            var after = diagnostics.GetSnapshot();
            Assert.Equal(before.BuildStarts, after.BuildStarts);
            Assert.Equal(before.PointPrepares, after.PointPrepares);
            Assert.Equal(before.LinePrepares, after.LinePrepares);
            Assert.Equal(before.Publishes, after.Publishes);
        }

        async Task VerifySpriteReadinessAsync()
        {
            var glyphReady = true;
            var spriteReady = false;
            var diagnostics = new SymbolPreparationDiagnostics();
            var context = StyleWithSpriteOptional();
            SpriteAtlasIdentity? atlas = null;
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                PreparationDiagnostics = diagnostics,
                EnsureRangeRequested = static (_, _) => GlyphEnsureResult.AlreadyTracked,
                TryGetGlyph = (_, codePoint) => glyphReady && codePoint == 65
                    ? TestGlyph(65)
                    : null,
                EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlas!),
                TryGetSprite = (_, name) => spriteReady && name == "marker"
                    ? TestSprite("marker")
                    : null,
            };
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new FakeResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                testHooks: hooks);
            atlas = new SpriteAtlasIdentity(new object(), context.Base, context.Style.Sprite!, SpritePixelRatio.OneX);
            using var prepared = runtime.PrepareTile(
                "src", new TileId(0, 0, 0), Tile(Feature("name", "ignored")), new TileContentRevision(1));
            var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
            var viewport = TestViewport();
            var pending = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport);
            var pendingText = Assert.Single(pending.Candidates);
            Assert.Empty(pending.IconCandidates);
            var before = diagnostics.GetSnapshot();

            spriteReady = true;
            var ready = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport);
            Assert.Single(ready.Candidates);
            Assert.Single(ready.IconCandidates);
            Assert.Equal(pendingText.Layout.LabelIdentity, Assert.Single(ready.Candidates).Layout.LabelIdentity);
            var after = diagnostics.GetSnapshot();
            Assert.Equal(before.BuildStarts, after.BuildStarts);
            Assert.Equal(before.PointPrepares, after.PointPrepares);
            Assert.Equal(before.LinePrepares, after.LinePrepares);
            Assert.Equal(before.Publishes, after.Publishes);
        }

        static GlyphRecord TestGlyph(uint id) => new(
            id,
            ReadOnlyMemory<byte>.Empty,
            8,
            12,
            8,
            12,
            0,
            10,
            8);

        static SpriteImageSlice TestSprite(string name) => new(
            name,
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            isSdf: false);

        static ViewportSnapshot TestViewport() => new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TryGetGlyph_FrameExternalMissDoesNotSeedAFlight()
    {
        var resolver = new FakeResolver();
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1));

        Assert.False(runtime.TryGetGlyph(prepared, new[] { "A" }, 65, out _));
        await Task.Delay(100);
        Assert.Equal(0, resolver.GlyphCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_GlyphManagerCompletionInvokesRuntimeInvalidateExactlyOnce()
    {
        var resolver = new CompletionResolver();
        var invalidations = 0;
        var invalidated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            () =>
            {
                Interlocked.Increment(ref invalidations);
                invalidated.TrySetResult(true);
            });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("name", "value")),
            new TileContentRevision(1));

        var readiness = runtime.EnsureFrameAssetDemands([prepared], 1);
        Assert.False(readiness.GlyphsResolved);
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));
        Assert.Empty(new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport).Candidates);
        await resolver.GlyphEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        resolver.CompleteGlyph(StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, ["A"], 65, out _));
        Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport).Candidates);
        Assert.Equal(1, Volatile.Read(ref invalidations));
        Assert.Equal(1, resolver.GlyphCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_SpriteManagerCompletionInvokesRuntimeInvalidateExactlyOnce()
    {
        var resolver = new CompletionResolver();
        var invalidations = 0;
        var invalidated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new SymbolPreparationRuntime(
            StyleWithSpriteOnly(),
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            () =>
            {
                Interlocked.Increment(ref invalidations);
                invalidated.TrySetResult(true);
            });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("name", "value")),
            new TileContentRevision(1));

        Assert.Empty(prepared.RequestsForTest());
        var readiness = runtime.EnsureFrameAssetDemands([prepared], 1);
        Assert.False(readiness.SpritesResolved);
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));
        Assert.Empty(new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport).IconCandidates);
        await resolver.SpriteJsonEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        resolver.CompleteSpriteJson(StyleAssetResult.FromFound(SpriteJson()));
        await resolver.SpritePngEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.CompleteSpritePng(StyleAssetResult.FromFound(SpritePng()));

        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => runtime.IsSpriteAtlasReady(SpritePixelRatio.OneX));
        Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport).IconCandidates);
        Assert.Equal(1, Volatile.Read(ref invalidations));
        Assert.Equal(2, resolver.SpriteCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RealManagerCompletionInvalidateReentryCanPrepareAndDisposeWithoutDeadlock()
    {
        var resolver = new BlockingResolver();
        SymbolPreparationRuntime? runtime = null;
        PreparedSymbolTileData? prepared = null;
        var invalidateCalls = 0;
        var callbackStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackPrepared = new TaskCompletionSource<PointLabelFrameResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackTaskSource = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackError = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Invalidate()
        {
            Assert.Equal(1, Interlocked.Increment(ref invalidateCalls));
            var task = Task.Run(async () =>
            {
                try
                {
                    callbackStarted.TrySetResult(true);
                    Assert.True(runtime!.TryGetGlyph(prepared!, new[] { "A" }, 65, out _));
                    var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                        [new VisiblePreparedSymbolTile(prepared!, new TilePlacement(prepared!.Tile, 0))],
                        new ViewportSnapshot(
                            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                            new ViewportMetrics(new SizeD(128, 128), 1)));
                    callbackPrepared.TrySetResult(frame);
                    await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    callbackError.TrySetResult(null);
                }
                catch (Exception exception)
                {
                    callbackError.TrySetResult(exception);
                    callbackPrepared.TrySetException(exception);
                }
            });
            callbackTaskSource.TrySetResult(task);
        }

        runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            Invalidate);
        prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));

        var first = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, viewport))
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(first.Candidates);
        await resolver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, resolver.GlyphCalls);

        resolver.Complete(StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var callbackFrame = await callbackPrepared.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(callbackFrame.Candidates);
        Assert.Equal(1, invalidateCalls);
        Assert.Equal(1, resolver.GlyphCalls);
        Assert.Null(await callbackError.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        var callbackTask = await callbackTaskSource.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var externalDispose = runtime.DisposeAsync().AsTask();
        await Task.WhenAll(
            callbackTask.WaitAsync(TimeSpan.FromSeconds(5)),
            externalDispose.WaitAsync(TimeSpan.FromSeconds(5)));
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_IsBoundedAndUsesPreparedRequests()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        var resolver = new FakeResolver();
        await using var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>()),
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(1, 1) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        Assert.Equal(3, prepared.RequestCount);
        Assert.Equal(1, RetryFlagCount(prepared));
        var firstRetry = runtime.RetrySuppressedRanges(new[] { prepared });
        Assert.Equal(1, firstRetry);
        barrier.Set();
        await Task.Delay(100);
        var secondRetry = runtime.RetrySuppressedRanges(new[] { prepared });
        Assert.InRange(secondRetry, 0, 32);
        runtime.RequestDispose();
        await runtime.DisposeAsync();
        Assert.Equal(0, runtime.RetrySuppressedRanges(new[] { prepared }));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_NeverExceedsThirtyTwoAttemptsPerCall()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        var text = string.Concat(Enumerable.Range(0, 40).Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        await using var runtime = new SymbolPreparationRuntime(
            Style(text, ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        Assert.Equal(40, prepared.RequestCount);
        Assert.Equal(32, runtime.RetrySuppressedRanges(new[] { prepared }));
        barrier.Set();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_UsesOneGlobalBudgetAcrossMultipleTiles()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("{name}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        var firstText = string.Concat(Enumerable.Range(0, 40).Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        var secondText = string.Concat(Enumerable.Range(40, 40).Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        using var first = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(firstText) })), new TileContentRevision(1));
        using var second = runtime.PrepareTile("src", new TileId(1, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(secondText) })), new TileContentRevision(1));

        EnsureAllRequests(runtime, first);
        EnsureAllRequests(runtime, second);
        Assert.True(RetryFlagCount(first) + RetryFlagCount(second) > 32);
        Assert.Equal(32, runtime.RetrySuppressedRanges(new[] { first, second }));
        Assert.Equal(32, runtime.RetrySuppressedRanges(new[] { second, first }));
        barrier.Set();
    }

    [Fact]
    public async Task RetrySuppressedRanges_RepeatedSameTileOrderFairlyAdvancesBothCursors()
    {
        var phase = 0;
        var initialCalls = 0;
        var retryKeys = new List<string>();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                var call = Interlocked.Increment(ref initialCalls);
                if (Volatile.Read(ref phase) != 0)
                {
                    lock (retryKeys) retryKeys.Add(GlyphAssetManager.GenerateRange(codePoint));
                }

                return call <= 2 ? GlyphEnsureResult.SuppressedQueuedInternally : GlyphEnsureResult.SuppressedRetryRequired;
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("{name}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        var firstText = string.Concat(Enumerable.Range(0, 40).Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        var secondText = string.Concat(Enumerable.Range(40, 40).Select(index => char.ConvertFromUtf32(65 + (index * 256))));
        using var first = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(firstText) })), new TileContentRevision(1));
        using var second = runtime.PrepareTile("src", new TileId(1, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(secondText) })), new TileContentRevision(1));

        EnsureAllRequests(runtime, first);
        EnsureAllRequests(runtime, second);
        Volatile.Write(ref phase, 1);
        Assert.Equal(32, runtime.RetrySuppressedRanges(new[] { first, second }));
        var firstBatch = retryKeys.ToArray();
        retryKeys.Clear();
        Assert.Equal(32, runtime.RetrySuppressedRanges(new[] { first, second }));
        var secondBatch = retryKeys.ToArray();

        Assert.Equal(16, firstBatch.Count(key => int.Parse(key[..key.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) < 10_240));
        Assert.Equal(16, firstBatch.Count(key => int.Parse(key[..key.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) >= 10_240));
        Assert.Equal(16, secondBatch.Count(key => int.Parse(key[..key.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) < 10_240));
        Assert.Equal(16, secondBatch.Count(key => int.Parse(key[..key.IndexOf('-')], System.Globalization.CultureInfo.InvariantCulture) >= 10_240));
        Assert.Equal(firstBatch.Length, firstBatch.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(secondBatch.Length, secondBatch.Distinct(StringComparer.Ordinal).Count());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_DisposeBeforePermitHasNoEnsureSideEffect()
    {
        using var barrier = new ManualResetEventSlim(false);
        var resolver = new FakeResolver();
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        var callsBefore = resolver.GlyphCalls;
        prepared.Dispose();

        Assert.Equal(0, runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.Equal(callsBefore, resolver.GlyphCalls);
        barrier.Set();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    public async Task RetrySuppressedRanges_ProductionPathMapsEveryEnsureResult(
        int retryResultValue,
        bool expectedRetry)
    {
        var retryResult = (GlyphEnsureResult)retryResultValue;
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                var call = Interlocked.Increment(ref ensureCalls);
                return call == 1 ? GlyphEnsureResult.SuppressedRetryRequired : retryResult;
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        Assert.True(prepared.IsRetryRequired(0));
        Assert.Equal(1, runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.Equal(2, ensureCalls);
        Assert.Equal(expectedRetry, prepared.IsRetryRequired(0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_ProductionPathPublishesPermitBeforeEnsure()
    {
        var ensureCalls = 0;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            AfterRetryPermitAcquired = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        var retryTask = Task.Run(() => runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.Dispose();
        release.Set();
        Assert.Equal(1, await retryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, ensureCalls);
        Assert.False(prepared.IsRetryRequired(0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_ProductionPathControlAfterPermitEnsuresOnceWithoutRevival()
    {
        var ensureCalls = 0;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            AfterRetryPermitAcquired = _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        var retryTask = Task.Run(() => runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.RetireRetries();
        release.Set();

        Assert.Equal(1, await retryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, ensureCalls);
        Assert.False(prepared.IsRetryRequired(0));
    }

    [Fact]
    public async Task RetrySuppressedRanges_ProductionPathRetireBeforePermitHasNoEnsure()
    {
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        prepared.RetireRetries();

        Assert.Equal(0, runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.Equal(1, ensureCalls);
        Assert.False(prepared.IsRetryRequired(0));
    }

    [Fact]
    public async Task RetrySuppressedRanges_ProductionPathDisposeBeforePermitHasNoEnsure()
    {
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
        };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        prepared.Dispose();

        Assert.Equal(0, runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.Equal(1, ensureCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ManagerControlEvent_RetiresAllPreparedRetryFlags()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        Assert.Equal(1, RetryFlagCount(prepared));
        var callback = typeof(SymbolPreparationRuntime).GetMethod("OnControlEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        callback.Invoke(runtime, new object[]
        {
            new GlyphAssetManagerControlEventEnvelope(
                GlyphAssetManagerControlEventKind.EpochExhausted, 1, 1),
        });
        Assert.False(prepared.IsRetryRequired(2));
        barrier.Set();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetrySuppressedRanges_UsesControlStateFallbackWhenCallbackIsNotDelivered()
    {
        using var barrier = new ManualResetEventSlim(false);
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxSuppressedKeys: 1,
            beforeFlightStart: barrier.Wait);
        await using var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: options);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        Assert.Equal(1, RetryFlagCount(prepared));

        var manager = typeof(SymbolPreparationRuntime).GetField("_glyphManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;
        manager.GetType().GetMethod("TransitionEpochExhaustedLocked", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, null);

        Assert.Equal(0, runtime.RetrySuppressedRanges(new[] { prepared }));
        Assert.False(prepared.IsRetryRequired(2));
        barrier.Set();
    }

    [Fact]
    public async Task PrepareTile_ResolvesFeatureTextAndIconWithoutFixedZoom()
    {
        var context = Style("{name}", "{icon}");
        await using var runtime = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        var first = Tile(new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
            new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("Alpha"), ["icon"] = MvtValue.FromString("pin"),
            }));
        var second = Tile(new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
            new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("Beta"), ["icon"] = MvtValue.FromString(string.Empty),
            }));

        using var preparedA = runtime.PrepareTile("src", new TileId(1, 0, 0), first, new TileContentRevision(1));
        using var preparedB = runtime.PrepareTile("src", new TileId(2, 0, 0), second, new TileContentRevision(2));
        Assert.Single(preparedA.Labels);
        Assert.Single(preparedB.Labels);
        Assert.Equal("Alpha", preparedA.Labels[0].Text!.ResolvedText);
        Assert.Equal("pin", preparedA.Labels[0].Icon.Image);
        Assert.Equal("Beta", preparedB.Labels[0].Text!.ResolvedText);
        Assert.True(preparedB.Labels[0].Icon.IsNone);
        Assert.Equal(5, preparedA.Labels[0].Text!.CodePoints.Count);
    }

    [Fact]
    public async Task PrepareTile_FilterFalseAndNonPointDoNotEvaluateOrRequest()
    {
        var context = Style("{name}", "", includeFilter: true);
        var resolver = new FakeResolver();
        await using var runtime = new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
        var decoded = Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["ok"] = MvtValue.FromString("no"), ["name"] = MvtValue.FromString("bad") }),
            new DecodedFeature(null, new MvtLineGeometry(new[] { new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 1) } }),
                new Dictionary<string, MvtValue> { ["ok"] = MvtValue.FromString("yes"), ["name"] = MvtValue.FromString("line") }));

        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), decoded, new TileContentRevision(1));
        Assert.Single(prepared.Labels);
        Assert.Single(prepared.RequestsForTest());
        Assert.True(prepared.Labels[0].Geometry.IsLine);
        Assert.Empty(runtime.Collector.GetSnapshot());
    }

    [Fact]
    public async Task PrepareTile_FailureOccurrencesArePerPointAndPerRole()
    {
        var context = Style("{missing}", "{icon}", includeSkippedLayer: true);
        await using var runtime = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        var points = new MvtPointGeometry(new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 1), new TileLocalPoint(2, 2) });
        var decoded = Tile(new DecodedFeature(null, points,
            new Dictionary<string, MvtValue> { ["missing"] = default, ["icon"] = default }));

        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), decoded, new TileContentRevision(1));
        Assert.Empty(prepared.Labels);
        var snapshot = runtime.Collector.GetSnapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.All(snapshot, entry => Assert.Equal(3, entry.OccurrenceCount));
        Assert.Contains(snapshot, entry => entry.Diagnostic.JsonPath == "layers[1].layout.text-field");
        Assert.Contains(snapshot, entry => entry.Diagnostic.JsonPath == "layers[1].layout.icon-image");
    }

    [Fact]
    public async Task PrepareTile_ReachableFailureKindsAreCapturedForEachRole()
    {
        var cases = new[]
        {
            ("{name}", "", new Dictionary<string, MvtValue> { ["name"] = default }, "text-field", "PropertyTypeMismatch"),
            ("", "{icon}", new Dictionary<string, MvtValue> { ["icon"] = default }, "icon-image", "PropertyTypeMismatch"),
        };

        foreach (var (text, icon, properties, pathRole, failureName) in cases)
        {
            await using var runtime = new SymbolPreparationRuntime(
                Style(text, icon), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
            using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
                new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }), properties)),
                new TileContentRevision(1));
            var entry = Assert.Single(runtime.Collector.GetSnapshot());
            Assert.Contains($"layout.{pathRole}", entry.Diagnostic.JsonPath);
            Assert.Contains(failureName, entry.Diagnostic.Message);
        }
        await using var missingRuntime = new SymbolPreparationRuntime(
            Style("{missing}", "{icon}"), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var missingPrepared = missingRuntime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        Assert.Empty(missingRuntime.Collector.GetSnapshot());
    }

    [Fact]
    public async Task PrepareTile_OneHundredThousandPointFailuresAggregateAndNotifyOnce()
    {
        var sink = new CountingSink();
        var points = Enumerable.Range(0, 100_000)
            .Select(index => new TileLocalPoint(index % 4096, index / 4096))
            .ToArray();
        await using var runtime = new SymbolPreparationRuntime(
            Style("{missing}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, sink);

        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(points),
                new Dictionary<string, MvtValue> { ["missing"] = default })), new TileContentRevision(1));

        var entry = Assert.Single(runtime.Collector.GetSnapshot());
        Assert.Equal(100_000, entry.OccurrenceCount);
        Assert.Equal(1, sink.Calls);
        runtime.ObserveGlyphFailures(prepared);
        runtime.ObserveGlyphFailures(prepared);
        Assert.Equal(100_000, Assert.Single(runtime.Collector.GetSnapshot()).OccurrenceCount);
    }

    [Fact]
    public async Task PrepareTile_LocalBuildFailureHasNoPartialCommit()
    {
        var resolver = new FakeResolver();
        await using var runtime = new SymbolPreparationRuntime(
            Style("{name}", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { });

        var invalid = Tile(new DecodedFeature(null,
            new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
            new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("\uD800") }));
        Assert.Throws<ArgumentException>(() => runtime.PrepareTile(
            "src", new TileId(0, 0, 0), invalid, new TileContentRevision(1)));
        Assert.Equal(0, resolver.GlyphCalls);
        Assert.Empty(runtime.Collector.GetSnapshot());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareTile_DisposeBeforeCommitPermitHasNoExternalEffects()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var ensureIdentityCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeCommitPermit = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
            EnsureRangeRequested = (fontStack, codePoint) =>
            {
                Interlocked.Increment(ref ensureCalls);
                var identity = $"{string.Join('\u001F', fontStack)}:{GlyphAssetManager.GenerateRange(codePoint)}";
                lock (ensureIdentityCounts)
                {
                    ensureIdentityCounts[identity] = ensureIdentityCounts.TryGetValue(identity, out var count)
                        ? count + 1
                        : 1;
                }
                return GlyphEnsureResult.Accepted;
            },
        };
        var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", "{icon}"), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        var prepareTask = Task.Run(() => runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(new DecodedFeature(
                null,
                new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["icon"] = MvtValue.FromDouble(3) })),
            new TileContentRevision(1)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        runtime.RequestDispose();
        release.Set();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await prepareTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, ensureCalls);
        lock (ensureIdentityCounts) Assert.Empty(ensureIdentityCounts);
        Assert.Empty(runtime.Collector.GetSnapshot());
        Assert.Equal(0, runtime.LiveRegistrationCount);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PrepareTile_CommitPermitFirstCommitsEveryEnsureAtFirstMiddleLast(int blockedIndex)
    {
        Assert.InRange(blockedIndex, 0, 2);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.Accepted;
            },
        };
        var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = await Task.Run(() => runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1)));

        Assert.Equal(3, prepared.RequestCount);
        Assert.Equal(0, ensureCalls);
        Assert.False(prepared.IsDisposed);
        Assert.False(runtime.DisposeCompletion.IsCompleted);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
        Assert.True(prepared.IsDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareTile_RegistrationBarrierRetainsPermitAndCompletesDispose()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeRegistration = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.Accepted;
            },
        };
        var runtime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        var prepareTask = Task.Run(() => runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        runtime.RequestDispose();
        release.Set();
        using var prepared = await prepareTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, ensureCalls);
        Assert.Single(prepared.Labels);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
        Assert.True(prepared.IsDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ExternalRetirementRejectsNewPrepareButKeepsExistingPayloadOperational()
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            TryGetGlyph = (_, _) => new GlyphRecord(
                65,
                new byte[] { 1 },
                1,
                1,
                1,
                1,
                0,
                0,
                1),
        };
        var runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1));

        runtime.RequestExternalRetirement();

        Assert.True(runtime.IsExternalRetiring || runtime.ExternalRetirementCompletion.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => runtime.PrepareTile(
            "src",
            new TileId(1, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(2)));
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.ExternalRetirementCompletion.IsCompletedSuccessfully);
        Assert.False(prepared.IsDisposed);
        prepared.Dispose();
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ExternalRetirementAfterPreparePermitAllowsRegistrationUntilPayloadRelease()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeRegistration = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
        };
        var runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var prepareTask = Task.Run(() => runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1)));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        runtime.RequestExternalRetirement();
        release.Set();
        using var prepared = await prepareTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(runtime.IsExternalRetiring || runtime.ExternalRetirementCompletion.IsCompleted);
        Assert.Equal(1, runtime.LiveRegistrationCount);
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.ExternalRetirementCompletion.IsCompletedSuccessfully);
        prepared.Dispose();
        Assert.Equal(0, runtime.LiveRegistrationCount);
        Assert.True(runtime.ExternalRetirementCompletion.IsCompletedSuccessfully);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ExternalRetirementBeforePreparePermitHasNoEnsureOrLiveRegistration()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var resolver = new FakeResolver();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeCommitPermit = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            },
        };
        var runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            resolver,
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var prepareTask = Task.Run(() => runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1)));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        runtime.RequestExternalRetirement();
        release.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await prepareTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, resolver.GlyphCalls);
        Assert.Equal(0, runtime.LiveRegistrationCount);
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StandaloneDisposeEscalatesExternalRetirementAndForceReleasesPayload()
    {
        var runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { });
        var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("unused", "value")),
            new TileContentRevision(1));
        runtime.RequestExternalRetirement();

        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(prepared.IsDisposed);
        Assert.Equal(0, runtime.LiveRegistrationCount);
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
        Assert.True(runtime.ExternalRetirementCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareTile_SinkReentryCanSnapshotPrepareAndRequestDispose()
    {
        SymbolPreparationRuntime? runtime = null;
        var entered = new ManualResetEventSlim(false);
        var sink = new CallbackSink(() =>
        {
            _ = runtime!.Collector.GetSnapshot();
            runtime.RequestDispose();
            Assert.Throws<ObjectDisposedException>(() => runtime.PrepareTile(
                "src", new TileId(9, 9, 9), Tile(), new TileContentRevision(9)));
            entered.Set();
        });
        runtime = new SymbolPreparationRuntime(
            Style("{missing}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, sink);

        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["missing"] = default })), new TileContentRevision(1));
        Assert.True(entered.IsSet);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PreparedDisposeCallbackDoesNotHoldRuntimeGate()
    {
        SymbolPreparationRuntime? runtime = null;
        var callbackCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reentryDone = new ManualResetEventSlim(false);
        Exception? reentryError = null;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterPreparedDisposed = prepared =>
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        runtime!.RequestExternalRetirement();
                    }
                    catch (Exception exception)
                    {
                        reentryError = exception;
                    }
                    finally
                    {
                        reentryDone.Set();
                    }
                });
                Assert.True(reentryDone.Wait(TimeSpan.FromSeconds(2)));
                Assert.Null(reentryError);
                callbackCompleted.TrySetResult(true);
            },
        };
        runtime = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);

        var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            Tile(Feature("name", "A")),
            new TileContentRevision(1));
        prepared.Dispose();

        await callbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PrepareTile_RequestDisposeFromFirstOccurrenceStillCommitsEveryEnsure()
    {
        SymbolPreparationRuntime? runtime = null;
        var sink = new CallbackSink(() => runtime!.RequestDispose());
        runtime = new SymbolPreparationRuntime(
            Style("{name}", "{icon}"), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, sink);
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>
                {
                    ["name"] = MvtValue.FromString("AĀࠀ"),
                    ["icon"] = MvtValue.FromDouble(3),
                })), new TileContentRevision(1));

        Assert.Single(prepared.Labels);
        Assert.Equal(3, prepared.RequestCount);
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ObserveGlyphFailures_ReadyPendingMissingSuppressedCanceledEpochAndDisposedAreZero()
    {
        var readyResolver = new FakeResolver { Result = StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])) };
        await using (var readyRuntime = new SymbolPreparationRuntime(
            Style("{name}", ""), readyResolver, GlyphBitmapLayout.Create(0, 0), static () => { }))
        {
            using var ready = readyRuntime.PrepareTile("src", new TileId(0, 0, 0), Tile(
                new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 1) }),
                    new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AB") })), new TileContentRevision(1));
            EnsureAllRequests(readyRuntime, ready);
            await Task.Delay(100);
            readyRuntime.ObserveGlyphFailures(ready);
            Assert.Empty(readyRuntime.Collector.GetSnapshot());
        }

        using var pendingBarrier = new ManualResetEventSlim(false);
        var pendingOptions = GlyphAssetManagerOptions.Create(beforeFlightStart: pendingBarrier.Wait);
        await using (var pendingRuntime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: pendingOptions))
        {
            using var pending = pendingRuntime.PrepareTile("src", new TileId(1, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
            EnsureAllRequests(pendingRuntime, pending);
            pendingRuntime.ObserveGlyphFailures(pending);
            Assert.Empty(pendingRuntime.Collector.GetSnapshot());
            pendingBarrier.Set();
        }

        using var suppressedBarrier = new ManualResetEventSlim(false);
        var suppressedOptions = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1, maxSuppressedKeys: 1, beforeFlightStart: suppressedBarrier.Wait);
        await using (var suppressedRuntime = new SymbolPreparationRuntime(
            Style("AĀࠀ", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: suppressedOptions))
        {
            using var suppressed = suppressedRuntime.PrepareTile("src", new TileId(2, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
            EnsureAllRequests(suppressedRuntime, suppressed);
            suppressedRuntime.ObserveGlyphFailures(suppressed);
            Assert.Empty(suppressedRuntime.Collector.GetSnapshot());
            suppressedBarrier.Set();
        }

        var canceledResolver = new CancelResolver();
        await using (var canceledRuntime = new SymbolPreparationRuntime(
            Style("A", ""), canceledResolver, GlyphBitmapLayout.Create(0, 0), static () => { }))
        {
            using var canceled = canceledRuntime.PrepareTile("src", new TileId(3, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
            EnsureAllRequests(canceledRuntime, canceled);
            await WaitUntilAsync(() => canceledResolver.GlyphCalls > 0);
            await Task.Delay(50);
            canceledRuntime.ObserveGlyphFailures(canceled);
            Assert.Empty(canceledRuntime.Collector.GetSnapshot());
        }

        var epochOptions = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        await using (var epochRuntime = new SymbolPreparationRuntime(
            Style("{name}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, options: epochOptions))
        {
            using var first = epochRuntime.PrepareTile("src", new TileId(4, 0, 0), Tile(Feature("name", "A")), new TileContentRevision(1));
            EnsureAllRequests(epochRuntime, first);
            await Task.Delay(100);
            using var exhausted = epochRuntime.PrepareTile("src", new TileId(5, 0, 0), Tile(Feature("name", "Ā")), new TileContentRevision(1));
            EnsureAllRequests(epochRuntime, exhausted);
            epochRuntime.ObserveGlyphFailures(exhausted);
            Assert.Empty(epochRuntime.Collector.GetSnapshot());
        }

        var disposedRuntime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var disposed = disposedRuntime.PrepareTile("src", new TileId(6, 0, 0), Tile(Feature("unused", "value")), new TileContentRevision(1));
        await disposedRuntime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        disposedRuntime.ObserveGlyphFailures(disposed);
        Assert.Empty(disposedRuntime.Collector.GetSnapshot());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ObserveGlyphFailures_DeduplicatesByLabelRequestAndEpoch()
    {
        var resolver = new FakeResolver { Result = StyleAssetResult.FromNotFound() };
        var context = Style("A", "");
        await using var runtime = new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>()),
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(1, 1) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));

        EnsureAllRequests(runtime, prepared);
        await Task.Delay(100);
        Assert.Empty(runtime.Collector.GetSnapshot());
        runtime.ObserveGlyphFailures(prepared);
        runtime.ObserveGlyphFailures(prepared);
        var glyphEntries = runtime.Collector.GetSnapshot().Where(entry => entry.Diagnostic.JsonPath == "glyphs").ToArray();
        Assert.Single(glyphEntries);
        Assert.Equal(2, glyphEntries[0].OccurrenceCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ObserveGlyphFailures_RecordsOnlyNewEpochAfterInvalidate()
    {
        var resolver = new FakeResolver { Result = StyleAssetResult.FromNotFound() };
        await using var runtime = new SymbolPreparationRuntime(
            Style("A", ""), resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        EnsureAllRequests(runtime, prepared);
        await WaitUntilAsync(() => resolver.GlyphCalls >= 1);
        runtime.ObserveGlyphFailures(prepared);
        await WaitUntilAsync(() => runtime.Collector.GetSnapshot()
            .Any(entry => entry.Diagnostic.JsonPath == "glyphs"));
        var manager = typeof(SymbolPreparationRuntime).GetField("_glyphManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;
        manager.GetType().GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, new object[] { new[] { "A" }, 65 });
        manager.GetType().GetMethod("EnsureRangeRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, new object[] { new[] { "A" }, 65 });
        await WaitUntilAsync(() => resolver.GlyphCalls >= 2);
        runtime.ObserveGlyphFailures(prepared);
        await WaitUntilAsync(() => runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.JsonPath == "glyphs")
            .Any(entry => entry.OccurrenceCount >= 2));
        var glyph = Assert.Single(runtime.Collector.GetSnapshot(), entry => entry.Diagnostic.JsonPath == "glyphs");
        Assert.Equal(2, glyph.OccurrenceCount);
    }

    [Fact]
    public async Task CameraIconIsDeferredAndDisposeStopsNewOperations()
    {
        var context = Style("", "camera");
        await using var runtime = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue>())), new TileContentRevision(1));
        Assert.True(prepared.Labels[0].Icon.IsDeferredCamera);

        runtime.RequestDispose();
        Assert.Throws<ObjectDisposedException>(() => runtime.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(), new TileContentRevision(2)));
        await runtime.DisposeAsync();
        Assert.True(runtime.DisposeCompletion.IsCompleted);
    }

    [Fact]
    public async Task RuntimeInstances_DoNotShareCollectorOrPreparedOwnership()
    {
        var context = Style("A", "");
        await using var first = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        await using var second = new SymbolPreparationRuntime(
            context, new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        using var prepared = first.PrepareTile("src", new TileId(0, 0, 0), Tile(), new TileContentRevision(1));

        Assert.NotSame(first.Collector, second.Collector);
        Assert.Throws<ArgumentException>(() => second.RetrySuppressedRanges(new[] { prepared }));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_RetirementIsCountedOnceAndPreparedOwnershipDoesNotCrossRuntimes()
    {
        var firstDiagnostics = new SymbolPreparationDiagnostics();
        var secondDiagnostics = new SymbolPreparationDiagnostics();
        await using var first = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                PreparationDiagnostics = firstDiagnostics,
            });
        await using var second = new SymbolPreparationRuntime(
            Style("A", ""),
            new FakeResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                PreparationDiagnostics = secondDiagnostics,
            });

        using var firstPrepared = first.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(Feature("name", "A")), new TileContentRevision(1));
        using var secondPrepared = second.PrepareTile(
            "src", new TileId(0, 0, 0), Tile(Feature("name", "A")), new TileContentRevision(1));
        Assert.NotSame(firstPrepared, secondPrepared);
        Assert.Equal(1, firstDiagnostics.GetSnapshot().Publishes);
        Assert.Equal(1, secondDiagnostics.GetSnapshot().Publishes);

        first.RequestExternalRetirement();
        await first.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(firstPrepared.IsDisposed);
        Assert.Equal(0, firstDiagnostics.GetSnapshot().Retirements);
        Assert.Throws<ArgumentException>(() => second.RetrySuppressedRanges(new[] { firstPrepared }));

        firstPrepared.Dispose();
        await first.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, firstDiagnostics.GetSnapshot().Retirements);
        Assert.Equal(0, secondDiagnostics.GetSnapshot().Retirements);
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentCallersShareOneTrueCompletion()
    {
        var runtime = new SymbolPreparationRuntime(
            Style("A", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { });
        var first = runtime.DisposeAsync().AsTask();
        var second = runtime.DisposeAsync().AsTask();
        await Task.WhenAll(first, second);
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeAsync_DoesNotCompleteBeforeAnActivePreparePermitLeaves()
    {
        using var sink = new BlockingSink();
        var runtime = new SymbolPreparationRuntime(
            Style("{missing}", ""), new FakeResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, sink);
        var prepareTask = Task.Run(() => runtime.PrepareTile("src", new TileId(0, 0, 0), Tile(
            new DecodedFeature(null, new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
                new Dictionary<string, MvtValue> { ["missing"] = default })), new TileContentRevision(1)));
        Assert.True(sink.Entered.Wait(TimeSpan.FromSeconds(2)));
        var disposeTask = runtime.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(disposeTask.IsCompleted);
        sink.Release.Set();
        using var prepared = await prepareTask;
        await disposeTask;
        Assert.True(runtime.DisposeCompletion.IsCompletedSuccessfully);
    }

    private static StyleDocumentContext Style(string text, string icon, bool includeSkippedLayer = false, bool includeFilter = false, string transform = "")
    {
        var skipped = includeSkippedLayer ? "{\"id\":\"bad\",\"type\":\"unsupported\"}," : string.Empty;
        var filter = includeFilter ? ",\"filter\":[\"==\",[\"get\",\"ok\"],\"yes\"]" : string.Empty;
        var transformJson = transform.Length == 0 ? string.Empty : ",\"text-transform\":" + JsonString(transform);
        var iconValue = icon == "camera" ? "{\"stops\":[[0,\"a\"],[10,\"b\"]]}" : JsonString(icon);
        var json = string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            skipped,
            "{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\"",
            filter,
            ",\"layout\":{\"text-field\":",
            JsonString(text),
            ",\"text-font\":[\"A\"]",
            transformJson,
            ",\"icon-image\":",
            iconValue,
            "}}]}" );
        return StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
    }

    private static StyleDocumentContext StyleWithSprite() => StyleDocumentContext.Load(
        System.Text.Encoding.UTF8.GetBytes(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"icon-image\":\"marker\"}}]}"),
        new StyleBaseLocation("base"));

    private static StyleDocumentContext StyleWithSpriteOptional() => StyleDocumentContext.Load(
        System.Text.Encoding.UTF8.GetBytes(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-optional\":true,\"icon-image\":\"marker\",\"icon-optional\":true}}]}"),
        new StyleBaseLocation("base"));

    private static StyleDocumentContext StyleWithSpriteOnly() => StyleDocumentContext.Load(
        System.Text.Encoding.UTF8.GetBytes(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"\",\"text-font\":[\"A\"],\"icon-image\":\"marker\"}}]}"),
        new StyleBaseLocation("base"));

    private static string JsonString(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static int RetryFlagCount(PreparedSymbolTileData tile)
    {
        var count = 0;
        for (var index = 0; index < tile.RequestCount; index++)
        {
            if (tile.IsRetryRequired(index)) count++;
        }

        return count;
    }

    private static int EnsureAllRequests(SymbolPreparationRuntime runtime, PreparedSymbolTileData tile)
    {
        var demands = new List<VisibleGlyphDemand>();
        for (var index = 0; index < tile.RequestCount; index++)
        {
            demands.Add(new VisibleGlyphDemand(tile, tile.GetRequest(index), index));
        }

        return runtime.EnsureVisibleGlyphDemands(demands);
    }

    private static DecodedFeature Feature(string key, string value) => new(
        null,
        new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
        new Dictionary<string, MvtValue> { [key] = MvtValue.FromString(value) });

    private static DecodedFeature FeatureAt(string key, string value, int x, int y) => new(
        null,
        new MvtPointGeometry(new[] { new TileLocalPoint(x, y) }),
        new Dictionary<string, MvtValue> { [key] = MvtValue.FromString(value) });

    private static DecodedVectorTile Tile(params DecodedFeature[] features) => new(new[]
    {
        new DecodedLayer("roads", 2, 4096, features),
    });

    private sealed class FakeResolver : IStyleAssetResolver
    {
        internal StyleAssetResult Result { get; init; } = StyleAssetResult.FromNotFound();
        public int GlyphCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref GlyphCalls);
            return ValueTask.FromResult(Result);
        }

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result);
    }

    private sealed class MixedAssetResolver(bool spriteFailure) : IStyleAssetResolver
    {
        internal int GlyphCalls;
        internal int SpriteCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref GlyphCalls);
            return ValueTask.FromResult<StyleAssetResult>(spriteFailure
                ? StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4]))
                : StyleAssetResult.FromFailure(new FailureInfo("glyph transient"), StyleAssetRetryDisposition.Transient));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SpriteCalls);
            return ValueTask.FromResult<StyleAssetResult>(request.ArtifactKind == SpriteArtifactKind.Json
                ? StyleAssetResult.FromFound(SpriteJson(spriteFailure))
                : StyleAssetResult.FromFound(SpritePng()));
        }
    }

    private sealed class BlockingResolver : IStyleAssetResolver
    {
        internal readonly TaskCompletionSource<bool> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StyleAssetResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int GlyphCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref GlyphCalls);
            Entered.TrySetResult(true);
            return new ValueTask<StyleAssetResult>(_completion.Task);
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        internal void Complete(StyleAssetResult result) => _completion.TrySetResult(result);
    }

    private sealed class CompletionResolver : IStyleAssetResolver
    {
        internal readonly TaskCompletionSource<bool> GlyphEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> SpriteJsonEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> SpritePngEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StyleAssetResult> _glyphCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StyleAssetResult> _spriteJsonCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StyleAssetResult> _spritePngCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int GlyphCalls;
        internal int SpriteCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref GlyphCalls);
            GlyphEntered.TrySetResult(true);
            return new ValueTask<StyleAssetResult>(_glyphCompletion.Task);
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SpriteCalls);
            return request.ArtifactKind switch
            {
                SpriteArtifactKind.Json => EnterAndAwait(SpriteJsonEntered, _spriteJsonCompletion),
                SpriteArtifactKind.Png => EnterAndAwait(SpritePngEntered, _spritePngCompletion),
                _ => throw new ArgumentOutOfRangeException(nameof(request), request.ArtifactKind, "Unknown sprite artifact kind."),
            };
        }

        internal void CompleteGlyph(StyleAssetResult result) => _glyphCompletion.TrySetResult(result);
        internal void CompleteSpriteJson(StyleAssetResult result) => _spriteJsonCompletion.TrySetResult(result);
        internal void CompleteSpritePng(StyleAssetResult result) => _spritePngCompletion.TrySetResult(result);

        private static ValueTask<StyleAssetResult> EnterAndAwait(
            TaskCompletionSource<bool> entered,
            TaskCompletionSource<StyleAssetResult> completion)
        {
            entered.TrySetResult(true);
            return new ValueTask<StyleAssetResult>(completion.Task);
        }
    }

    private sealed class BlockingSink : IRuntimeDiagnosticSink, IDisposable
    {
        internal readonly ManualResetEventSlim Entered = new(false);
        internal readonly ManualResetEventSlim Release = new(false);

        public void Report(RuntimeDiagnosticEvent @event)
        {
            Entered.Set();
            Release.Wait();
        }

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }

    private sealed class CountingSink : IRuntimeDiagnosticSink
    {
        internal int Calls;
        public void Report(RuntimeDiagnosticEvent @event) => Interlocked.Increment(ref Calls);
    }

    private sealed class CallbackSink(Action callback) : IRuntimeDiagnosticSink
    {
        private readonly Action _callback = callback;
        public void Report(RuntimeDiagnosticEvent @event) => _callback();
    }

    private sealed class CancelResolver : IStyleAssetResolver
    {
        internal int GlyphCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref GlyphCalls);
            throw new OperationCanceledException("cancelled");
        }

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new OperationCanceledException("cancelled");
    }

    private static byte[] Pbf(string fontstack, uint id, byte[] bitmap)
    {
        static byte[] Var(ulong value)
        {
            var bytes = new List<byte>();
            while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
            bytes.Add((byte)value);
            return bytes.ToArray();
        }

        static void Field(List<byte> target, uint field, byte[] value)
        {
            target.AddRange(Var((field << 3) | 2));
            target.AddRange(Var((ulong)value.Length));
            target.AddRange(value);
        }

        var glyph = new List<byte>();
        glyph.AddRange(Var(8));
        glyph.AddRange(Var(id));
        Field(glyph, 2, bitmap);
        glyph.AddRange(Var(24));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(32));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(56));
        glyph.AddRange(Var(1));
        var stack = new List<byte>();
        Field(stack, 1, System.Text.Encoding.UTF8.GetBytes(fontstack));
        Field(stack, 3, glyph.ToArray());
        var root = new List<byte>();
        Field(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private static byte[] SpriteJson(bool invalid = false) => System.Text.Encoding.UTF8.GetBytes(
        invalid
            ? "{\"marker\":{\"x\":0,\"y\":0,\"width\":2,\"height\":1,\"pixelRatio\":1}}"
            : "{\"marker\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");

    private static byte[] SpritePng()
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WritePngChunk(output, "IHDR", ihdr);
        using var raw = new MemoryStream();
        raw.Write([0, 1, 2, 3, 255]);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true)) zlib.Write(raw.ToArray());
        WritePngChunk(output, "IDAT", compressed.ToArray());
        WritePngChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        output.Write(typeBytes);
        output.Write(data);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, PngCrc(typeBytes, data));
        output.Write(crc);
    }

    private static uint PngCrc(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var value in type) crc = PngCrcUpdate(crc, value);
        foreach (var value in data) crc = PngCrcUpdate(crc, value);
        return ~crc;
    }

    private static uint PngCrcUpdate(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        return crc;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }
}

internal static class PreparedTestExtensions
{
    internal static IReadOnlyList<PreparedGlyphRequest> RequestsForTest(this PreparedSymbolTileData tile)
    {
        var requests = new List<PreparedGlyphRequest>();
        for (var index = 0; index < tile.RequestCount; index++) requests.Add(tile.GetRequest(index));
        return requests;
    }
}
