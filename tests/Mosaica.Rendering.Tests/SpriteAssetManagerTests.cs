using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class SpriteAssetManagerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Style04_RequestOwnershipAndActualRatioSurviveDifferentAtlasPacking(int twoActual)
    {
        static byte[] Index(int x, int size, int actual) => Encoding.UTF8.GetBytes(
            $"{{\"神社\":{{\"x\":{x},\"y\":1,\"width\":{size},\"height\":{size},\"pixelRatio\":{actual},\"visible\":true}}}}");
        static byte[] Image(int x, int size, byte red)
        {
            var width = x + size + 1;
            var raw = new byte[(width * 4 + 1) * (size + 2)];
            for (var y = 1; y <= size; y++)
                for (var col = x; col < x + size; col++)
                {
                    var offset = y * (width * 4 + 1) + 1 + col * 4;
                    raw[offset] = red;
                    raw[offset + 3] = 255;
                }
            return PngScanlines(width, size + 2, raw);
        }
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Index(1, 64, 1)), StyleAssetResult.FromFound(Image(1, 64, 80)),
            StyleAssetResult.FromFound(Index(3, 64 * twoActual, twoActual)),
            StyleAssetResult.FromFound(Image(3, 64 * twoActual, 160)));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        foreach (var requested in new[] { SpritePixelRatio.OneX, SpritePixelRatio.TwoX })
        {
            Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(requested, CancellationToken.None)).Kind);
            Assert.True(manager.TryGetSprite(requested, "神社", out var slice));
            Assert.Equal(requested, slice.RequestedRatio);
            var actual = requested == SpritePixelRatio.OneX ? 1 : twoActual;
            Assert.Equal(actual, slice.PixelRatio);
            Assert.Equal(64, slice.PixelWidth / slice.PixelRatio);
            Assert.Equal(64, slice.PixelHeight / slice.PixelRatio);
            var pixels = slice.PremultipliedRgba.ToArray();
            for (var i = 0; i < pixels.Length; i += 4)
                Assert.Equal(new byte[] { requested == SpritePixelRatio.OneX ? (byte)80 : (byte)160, 0, 0, 255 }, pixels[i..(i + 4)]);
        }
        Assert.Equal(4, resolver.Requests.Count);
        Assert.Equal(new[] { SpritePixelRatio.OneX, SpritePixelRatio.OneX, SpritePixelRatio.TwoX, SpritePixelRatio.TwoX },
            resolver.Requests.Select(request => request.PixelRatio));
    }

    [Fact]
    public async Task DuplicateSpriteNamesRemainReadyAndReportOneNonFatalRuntimeDiagnostic()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"icon\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1},\"icon\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(json),
            StyleAssetResult.FromFound(Png(1, 1, [10, 20, 30, 255])));
        await using var runtime = new SymbolPreparationRuntime(Context(), resolver,
            GlyphBitmapLayout.Create(0, 0), static () => { });
        var manager = Assert.IsType<SpriteAssetManager>(runtime.SpriteManager);
        Assert.Equal(SpriteLoadResultKind.Ready,
            (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.Equal(SpriteLoadResultKind.Ready,
            (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.False(runtime.TryGetSpriteFailure(SpritePixelRatio.OneX, out _));
        var entry = Assert.Single(runtime.Collector.GetSnapshot());
        Assert.Equal(1, entry.OccurrenceCount);
        Assert.Equal(StyleErrorCode.DuplicateProperty, entry.Diagnostic.Code);
        Assert.Equal("sprite", entry.Diagnostic.JsonPath);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, entry.Diagnostic.Disposition);
        Assert.Contains("count: 1", entry.Diagnostic.Message);
        var occurrence = Assert.Single(runtime.Collector.GetOccurrenceSnapshot());
        Assert.Null(occurrence.Failure);
        Assert.Null(occurrence.FailureEpoch);
        Assert.Null(occurrence.RetryDisposition);
        Assert.Null(occurrence.FeatureIdentity);
    }

    [Theory]
    [InlineData(0.75, SpritePixelRatio.OneX)]
    [InlineData(1, SpritePixelRatio.OneX)]
    [InlineData(1.25, SpritePixelRatio.TwoX)]
    [InlineData(2, SpritePixelRatio.TwoX)]
    public void A1_SelectPixelRatioIsTotalForFinitePositiveScales(double scale, object expectedValue)
    {
        var expected = (SpritePixelRatio)expectedValue;
        Assert.Equal(expected, SpriteAssetManager.SelectPixelRatio(scale));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A1_SelectPixelRatioRejectsInvalidScale(double scale) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SpriteAssetManager.SelectPixelRatio(scale));

    [Fact]
    public async Task A1_DirectRatioApisValidateBeforeStateAndName()
    {
        await using var manager = new SpriteAssetManager(Context(), new RecordingResolver(StyleAssetResult.FromNotFound()));
        var invalid = (SpritePixelRatio)3;
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.EnsureAtlasRequested(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.LoadAtlasAsync(invalid, CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.TryGetSprite(invalid, "icon", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.TryGetFailure(invalid, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.Invalidate(invalid));
        Assert.Throws<ArgumentNullException>(() => manager.TryGetSprite(SpritePixelRatio.OneX, null!, out _));

        await manager.DisposeAsync();
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.EnsureAtlasRequested(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.LoadAtlasAsync(invalid, CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.TryGetSprite(invalid, "icon", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.TryGetFailure(invalid, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.Invalidate(invalid));
    }

    [Fact]
    public async Task A2_ResolverPairUsesContextFactoryAndJsonBeforePng()
    {
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [10, 20, 30, 255])));
        var context = Context();
        await using var manager = new SpriteAssetManager(context, resolver);
        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);

        Assert.Equal(SpriteLoadResultKind.Ready, result.Kind);
        Assert.Equal(2, resolver.Requests.Count);
        Assert.Equal([SpriteArtifactKind.Json, SpriteArtifactKind.Png], resolver.Requests.Select(request => request.ArtifactKind));
        Assert.All(resolver.Requests, request =>
        {
            Assert.Equal("opaque-sprite", request.OriginalReference);
            Assert.Same(context.Base, request.Base);
            Assert.Same(request.Base, resolver.Requests[0].Base);
            Assert.Equal(SpritePixelRatio.OneX, request.PixelRatio);
        });
        Assert.Same(resolver, result.AtlasIdentity.ResolverIdentity);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out var slice));
        Assert.Equal([10, 20, 30, 255], slice.PremultipliedRgba.ToArray());
    }

    [Fact]
    public async Task A3_ReadySliceIsImmutableAndLookupIsOrdinalCached()
    {
        var json = Json(1, name: " icon ");
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, " icon ", out var first));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, " icon ", out var second));
        Assert.Same(first, second);
        Assert.False(manager.TryGetSprite(SpritePixelRatio.TwoX, " icon ", out _));
        Assert.False(manager.TryGetSprite(SpritePixelRatio.OneX, "ICON", out _));
    }

    [Fact]
    public async Task A3_ResolverBuffersDoNotAliasReadySlice()
    {
        var json = Json(1);
        var png = Png(1, 1, [7, 8, 9, 255]);
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(png));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        png[^1] = 0;
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out var slice));
        Assert.Equal([7, 8, 9, 255], slice.PremultipliedRgba.ToArray());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_P9_7b1_RatioRetentionIsBoundedAndReleasedExactlyOnce()
    {
        Assert.Equal(24L * 1024 * 1024, SpriteAssetManagerOptions.DefaultMaxRetainedBytesPerRatio);
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])),
            StyleAssetResult.FromFound(Json(2)),
            StyleAssetResult.FromFound(Png(1, 1, [4, 5, 6, 255])));
        var manager = new SpriteAssetManager(
            Context(), resolver, SpriteAssetManagerOptions.Create(memoryObserver: snapshots.Enqueue));

        var one = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        var two = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, one.Kind);
        Assert.Equal(SpriteLoadResultKind.Ready, two.Kind);
        Assert.NotNull(one.Atlas);
        Assert.NotNull(two.Atlas);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out _));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.TwoX, "icon", out _));
        Assert.Contains(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained
            && snapshot.RetainedCharge > 0
            && snapshot.ManagerTotal <= SpriteAssetManagerOptions.MaxLedgerBytes);

        var beforeInvalidateSnapshots = snapshots.Count;
        manager.Invalidate(SpritePixelRatio.OneX);
        await WaitUntilAsync(() => snapshots.Count > beforeInvalidateSnapshots);
        Assert.Contains(snapshots.Skip(beforeInvalidateSnapshots), snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.PixelRatio == SpritePixelRatio.OneX
            && snapshot.RetainedCharge > 0
            && snapshot.ManagerTotal > 0);
        Assert.False(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out _));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.TwoX, "icon", out _));
        Assert.True(one.Atlas!.TryGetSprite("icon", out _));

        var beforeDisposeSnapshots = snapshots.Count;
        await manager.DisposeAsync();
        await WaitUntilAsync(() => snapshots.Count > beforeDisposeSnapshots);
        Assert.Contains(snapshots.Skip(beforeDisposeSnapshots), snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.RetainedCharge == 0
            && snapshot.ManagerTotal == 0);
        await manager.DisposeAsync();
        Assert.All(snapshots, snapshot => Assert.InRange(snapshot.ManagerTotal, 0, SpriteAssetManagerOptions.MaxLedgerBytes));
    }

    [Fact]
    public async Task A3_P9_7b1_PerRatioOverLimitFailsBeforeReadyPublish()
    {
        const int width = 2600;
        const int height = 2600;
        var json = Json(1, width: width, height: height);
        var raw = new byte[checked((width * 4 + 1) * height)];
        var png = PngScanlines(width, height, raw);
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var diagnostics = new CollectingSpriteDiagnostics();
        var options = SpriteAssetManagerOptions.Create(
            memoryObserver: snapshots.Enqueue,
            diagnosticSink: diagnostics,
            pngOptions: SpritePngDecoderOptions.Create(
                maxDecodedPixels: 7_000_000,
                maxDecodedBytes: 32L * 1024 * 1024,
                maxSliceBytes: 32L * 1024 * 1024));
        await using var manager = new SpriteAssetManager(
            Context(), new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(png)), options);

        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, result.Kind);
        Assert.Equal("sprite atlas retained bytes exceed the ratio limit", result.Failure!.Message);
        Assert.Null(manager.TryGetAtlasForTesting(SpritePixelRatio.OneX));
        Assert.DoesNotContain(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained);
        Assert.Single(diagnostics.Items);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_SameRatioConcurrentLoadsShareOnePairAndDifferentRatiosDoNot()
    {
        var resolver = new BlockingPairResolver(Json(1), Png(1, 1, [9, 8, 7, 255]));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        var one = Enumerable.Range(0, 100).Select(_ => manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask()).ToArray();
        await resolver.JsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, resolver.JsonCalls);
        resolver.ReleaseJson();
        await resolver.PngStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.ReleasePng();
        var results = await Task.WhenAll(one);
        Assert.All(results, result => Assert.Equal(SpriteLoadResultKind.Ready, result.Kind));
        Assert.Equal(1, resolver.JsonCalls);
        Assert.Equal(1, resolver.PngCalls);
    }

    [Fact]
    public async Task A8_NotFoundIsStickyUntilRatioSpecificInvalidate()
    {
        var resolver = new RecordingResolver(StyleAssetResult.FromNotFound());
        await using var manager = new SpriteAssetManager(Context(), resolver);
        var first = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        var cached = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, first.Kind);
        Assert.Equal(SpriteLoadResultKind.NotFound, cached.Kind);
        Assert.Single(resolver.Requests);
        Assert.True(manager.TryGetFailure(SpritePixelRatio.TwoX, out var failure));
        Assert.True(failure.IsNotFound);
        Assert.Equal(SpriteArtifactKind.Json, failure.AssetIdentity.ArtifactKind);
        manager.Invalidate(SpritePixelRatio.TwoX);
        Assert.False(manager.TryGetFailure(SpritePixelRatio.TwoX, out _));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_EnsureQueuesBackgroundEvenForCompletedResolver()
    {
        var before = new ManualResetEventSlim(false);
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [1, 1, 1, 255])));
        var options = SpriteAssetManagerOptions.Create(beforeFlightStart: before.Wait);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);
        var ensure = manager.EnsureAtlasRequested(SpritePixelRatio.OneX);
        Assert.Equal(SpriteEnsureResultKind.Accepted, ensure.Kind);
        Assert.Empty(resolver.Requests);
        before.Set();
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_DisposeDuringBeforeFlightStartPreventsResolverAndReleasesLedger()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])));
        var options = SpriteAssetManagerOptions.Create(beforeFlightStart: () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        var manager = new SpriteAssetManager(Context(), resolver, options);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = manager.DisposeAsync().AsTask();
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(resolver.Requests);
        release.TrySetResult();
        await dispose;

        await Task.Delay(100);
        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        Assert.Empty(resolver.Requests);
        Assert.True(manager.LifetimeDisposed);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_DisposeDuringJsonParsePermitPreventsPngResolverAndClearsCharges()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [4, 5, 6, 255])));
        var options = SpriteAssetManagerOptions.Create(memoryObserver: snapshot =>
        {
            snapshots.Enqueue(snapshot);
            if (snapshot.Phase == SpriteAssetBuildPhase.JsonParse
                && snapshot.WorkingCharge == 8L * 1024 * 1024)
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
        });
        var manager = new SpriteAssetManager(Context(), resolver, options);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = manager.DisposeAsync().AsTask();
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(resolver.Requests);
        release.TrySetResult();
        await dispose;

        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        Assert.Single(resolver.Requests);
        await WaitUntilAsync(() => snapshots.Any(snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.ManagerTotal == 0));
        Assert.Null(manager.TryGetAtlasForTesting(SpritePixelRatio.OneX));
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_DisposeDuringPngDecodePermitPreventsReadyPublicationAndClearsCharges()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [7, 8, 9, 255])));
        var options = SpriteAssetManagerOptions.Create(memoryObserver: snapshot =>
        {
            snapshots.Enqueue(snapshot);
            if (snapshot.Phase == SpriteAssetBuildPhase.PngDecode
                && snapshot.WorkingCharge == 33L * 1024 * 1024)
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
        });
        var manager = new SpriteAssetManager(Context(), resolver, options);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = manager.DisposeAsync().AsTask();
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, resolver.Requests.Count);
        release.TrySetResult();
        await dispose;

        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        Assert.Null(manager.TryGetAtlasForTesting(SpritePixelRatio.OneX));
        Assert.DoesNotContain(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained);
        await WaitUntilAsync(() => snapshots.Any(snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.ManagerTotal == 0));
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_DisposeBeforePhaseReservationDoesNotPublishPhaseCharge()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [13, 14, 15, 255])));
        var options = new SpriteAssetManagerOptions
        {
            MemoryObserver = snapshots.Enqueue,
            BeforePhaseReserve = phase =>
            {
                if (phase == SpriteAssetBuildPhase.JsonParse)
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                }
            },
        };
        var manager = new SpriteAssetManager(Context(), resolver, options);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = manager.DisposeAsync().AsTask();
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        release.TrySetResult();
        await dispose;

        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        Assert.Single(resolver.Requests);
        Assert.DoesNotContain(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.JsonParse);
        Assert.DoesNotContain(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.PngResolver);
        Assert.True(manager.LifetimeDisposed);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_PhaseReservationRejectsStaleIdentityAndDisposedControlBeforeObserver()
    {
        await RunPhaseReservationRace(staleFlight: true, controlState: null);
        await RunPhaseReservationRace(staleFlight: false, controlState: SpriteAssetManagerControlState.Disposed);

        static async Task RunPhaseReservationRace(bool staleFlight, SpriteAssetManagerControlState? controlState)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
            var options = new SpriteAssetManagerOptions
            {
                MemoryObserver = snapshots.Enqueue,
                BeforePhaseReserve = phase =>
                {
                    if (phase == SpriteAssetBuildPhase.JsonParse)
                    {
                        entered.TrySetResult();
                        release.Task.GetAwaiter().GetResult();
                    }
                },
            };
            var manager = new SpriteAssetManager(Context(), new RecordingResolver(
                StyleAssetResult.FromFound(Json(1)),
                StyleAssetResult.FromFound(Png(1, 1, [16, 17, 18, 255]))), options);
            var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            manager.SetPhaseReservationTestState(SpritePixelRatio.OneX, staleFlight, controlState);
            release.TrySetResult();
            await Task.Delay(30);
            Assert.DoesNotContain(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.JsonParse);
            await manager.DisposeAsync();
            Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_CallerCancellationDoesNotCancelSharedResolver()
    {
        var resolver = new BlockingPairResolver(Json(1), Png(1, 1, [1, 2, 3, 255]));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        using var caller = new CancellationTokenSource();
        var canceled = manager.LoadAtlasAsync(SpritePixelRatio.OneX, caller.Token).AsTask();
        await resolver.JsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        resolver.ReleaseJson();
        await resolver.PngStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.ReleasePng();
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.Equal(1, resolver.JsonCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_MemoryObserverShowsFoundRetentionAndBoundedCleanup()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [11, 22, 33, 255])));
        var options = SpriteAssetManagerOptions.Create(memoryObserver: snapshots.Enqueue);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);

        Assert.Equal(SpriteLoadResultKind.Ready,
            (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        await WaitUntilAsync(() => snapshots.Any(snapshot =>
            snapshot.FoundReferenceRetained && snapshot.JsonFoundCharge == SpriteAssetManagerOptions.DefaultJsonBytes)
            && snapshots.Any(snapshot => snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained));

        Assert.All(snapshots, snapshot => Assert.InRange(snapshot.ManagerTotal, 0, SpriteAssetManagerOptions.MaxLedgerBytes));
        Assert.Contains(snapshots, snapshot => snapshot.FoundReferenceRetained
            && snapshot.PngFoundCharge == SpriteAssetManagerOptions.DefaultPngBytes);
        Assert.Contains(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.JsonFoundCharge == 0 && snapshot.PngFoundCharge == 0 && snapshot.WorkingCharge == 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_TwoRatioQueueIsExplicitFifoAndNextWaiterStartsAfterCleanup()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var resolver = new FifoGateResolver();
        await using var manager = new SpriteAssetManager(
            Context(), resolver, SpriteAssetManagerOptions.Create(memoryObserver: snapshots.Enqueue));

        var one = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await resolver.OneJsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var two = manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None).AsTask();
        await Task.Delay(20);
        Assert.Single(resolver.Requests);
        Assert.Equal(SpritePixelRatio.OneX, resolver.Requests[0].PixelRatio);

        resolver.ReleaseOneJson();
        await resolver.OnePngStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.ReleaseOnePng();
        await resolver.TwoJsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.ReleaseTwoJson();
        await resolver.TwoPngStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolver.ReleaseTwoPng();

        Assert.Equal(SpriteLoadResultKind.Ready, (await one).Kind);
        Assert.Equal(SpriteLoadResultKind.Ready, (await two).Kind);
        Assert.Equal(
            new[]
            {
                (SpritePixelRatio.OneX, SpriteArtifactKind.Json),
                (SpritePixelRatio.OneX, SpriteArtifactKind.Png),
                (SpritePixelRatio.TwoX, SpriteArtifactKind.Json),
                (SpritePixelRatio.TwoX, SpriteArtifactKind.Png),
            },
            resolver.Requests.Select(request => (request.PixelRatio, request.ArtifactKind)));
        Assert.Contains(snapshots, snapshot => snapshot.NextWaiterStarted
            && snapshot.JsonFoundCharge == 0 && snapshot.MetadataCharge == 0
            && snapshot.PngFoundCharge == 0 && snapshot.WorkingCharge == 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_EpochExhaustedRejectsQueuedPermitFlightWithoutResolver()
    {
        var resolver = new EpochQueueResolver();
        var options = SpriteAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);

        var first = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await resolver.OneJsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var queued = manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None).AsTask();
        await Task.Delay(20);
        Assert.Equal(0, resolver.TwoJsonCalls);
        resolver.ReleaseOneJson();

        Assert.Equal(SpriteLoadResultKind.NotFound, (await first).Kind);
        Assert.Equal(SpriteLoadResultKind.EpochExhausted, (await queued).Kind);
        var queuedResult = await queued;
        Assert.NotNull(queuedResult.AtlasIdentity);
        Assert.Null(queuedResult.AssetIdentity);
        Assert.Null(queuedResult.Atlas);
        Assert.Null(queuedResult.Failure);
        Assert.Null(queuedResult.RetryDisposition);
        Assert.Null(queuedResult.FailureEpoch);
        Assert.Equal(0, resolver.TwoJsonCalls);
        Assert.Equal(SpriteAssetManagerControlState.EpochExhausted, manager.GetControlState());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_NonCooperativeJsonAfterDisposeDoesNotStartPng()
    {
        var resolver = new NonCooperativeJsonResolver(Json(1));
        var manager = new SpriteAssetManager(Context(), resolver);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await resolver.JsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await manager.DisposeAsync();
        resolver.ReleaseJson();
        await resolver.JsonCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            resolver.PngStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(0, resolver.PngCalls);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_ReadyRetainedObserverReentryReleasesLedgerExactlyOnce()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        SpriteAssetManager? manager = null;
        var options = SpriteAssetManagerOptions.Create(memoryObserver: snapshot =>
        {
            snapshots.Enqueue(snapshot);
            if (snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained && manager is not null)
                manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
        manager = new SpriteAssetManager(Context(),
            new RecordingResolver(StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [2, 3, 4, 255]))),
            options);

        Assert.Equal(SpriteLoadResultKind.Ready,
            (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => snapshots.Any(snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup
            && snapshot.ManagerTotal == 0));
        Assert.Single(snapshots, snapshot => snapshot.Phase == SpriteAssetBuildPhase.ReadyRetained);
        Assert.All(snapshots.Where(snapshot => snapshot.Phase == SpriteAssetBuildPhase.Cleanup),
            snapshot => Assert.Equal(0, snapshot.ManagerTotal));
        Assert.All(snapshots, snapshot => Assert.InRange(snapshot.ManagerTotal, 0, SpriteAssetManagerOptions.MaxLedgerBytes));
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task A9_AsyncThrowNullAndTransientFailureRemainStickyUntilInvalidate()
    {
        await using (var throwing = new SpriteAssetManager(Context(), new AsyncThrowingSpriteResolver()))
        {
            Assert.Equal(SpriteLoadResultKind.Failure,
                (await throwing.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
            Assert.Equal(SpriteLoadResultKind.Failure,
                (await throwing.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        }

        await using (var nullResult = new SpriteAssetManager(Context(), new NullSpriteResolver()))
        {
            Assert.Equal(SpriteLoadResultKind.Failure,
                (await nullResult.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        }

        var transient = new RecordingResolver(
            StyleAssetResult.FromFailure(new FailureInfo("transient"), StyleAssetRetryDisposition.Transient),
            StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [5, 6, 7, 255])));
        await using var manager = new SpriteAssetManager(Context(), transient);
        var failed = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, failed.Kind);
        Assert.True(manager.TryGetFailure(SpritePixelRatio.OneX, out var snapshot));
        Assert.Equal(StyleAssetRetryDisposition.Transient, snapshot.RetryDisposition);
        Assert.Single(transient.Requests);
        manager.Invalidate(SpritePixelRatio.OneX);
        Assert.Equal(SpriteLoadResultKind.Ready,
            (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.Equal(3, transient.Requests.Count);
    }

    [Fact]
    public async Task A9_OverLimitFoundPayloadIsDroppedBeforeFailureDiagnostic()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var diagnostics = new CollectingSpriteDiagnostics();
        var oversizedJson = new byte[SpriteAssetManagerOptions.DefaultJsonBytes + 1];
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(oversizedJson));
        await using var manager = new SpriteAssetManager(
            Context(), resolver,
            SpriteAssetManagerOptions.Create(memoryObserver: snapshots.Enqueue, diagnosticSink: diagnostics));

        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, result.Kind);
        Assert.Equal(SpriteArtifactKind.Json, result.AssetIdentity!.ArtifactKind);
        Assert.Contains(snapshots, snapshot => !snapshot.FoundReferenceRetained
            && snapshot.JsonFoundCharge == 0 && snapshot.ManagerTotal == 0);
        Assert.Single(diagnostics.Items);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_JsonAdmissionRejectsValidOverLimitBeforeDecodeAndUnblocksFifoAfterDiagnostic()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var diagnostics = new BlockingSpriteDiagnostics();
        var decodeCalls = 0;
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(OverLimitJson()),
            StyleAssetResult.FromFound(Json(2)),
            StyleAssetResult.FromFound(Png(1, 1, [21, 22, 23, 255])));
        var options = new SpriteAssetManagerOptions
        {
            MaxJsonBytes = SpriteAssetManagerOptions.DefaultJsonBytes,
            IndexOptions = SpriteIndexDecoderOptions.Create(
                maxJsonBytes: SpriteAssetManagerOptions.DefaultJsonBytes + 1024),
            MemoryObserver = snapshots.Enqueue,
            DiagnosticSink = diagnostics,
            JsonDecodeStarted = () => Interlocked.Increment(ref decodeCalls),
        };
        await using var manager = new SpriteAssetManager(Context(), resolver, options);

        var first = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await diagnostics.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None).AsTask();
        await Task.Delay(30);

        Assert.Equal(0, decodeCalls);
        Assert.Contains(snapshots, snapshot => !snapshot.FoundReferenceRetained
            && snapshot.JsonFoundCharge == 0 && snapshot.ManagerTotal == 0);
        Assert.Single(resolver.Requests);

        diagnostics.Release();
        Assert.Equal(SpriteLoadResultKind.Failure, (await first).Kind);
        await WaitUntilAsync(() => resolver.Requests.Any(request => request.PixelRatio == SpritePixelRatio.TwoX));
        Assert.Equal(SpriteLoadResultKind.Ready, (await second).Kind);
        Assert.Equal(1, decodeCalls);
    }

    [Fact]
    public async Task A9_OverLimitPngPayloadIsDroppedBeforeFailureDiagnostic()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var diagnostics = new CollectingSpriteDiagnostics();
        var oversizedPng = new byte[SpriteAssetManagerOptions.DefaultPngBytes + 1];
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(oversizedPng));
        await using var manager = new SpriteAssetManager(
            Context(), resolver,
            SpriteAssetManagerOptions.Create(memoryObserver: snapshots.Enqueue, diagnosticSink: diagnostics));

        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, result.Kind);
        Assert.Equal(SpriteArtifactKind.Png, result.AssetIdentity!.ArtifactKind);
        Assert.Contains(snapshots, snapshot => !snapshot.FoundReferenceRetained
            && snapshot.PngFoundCharge == 0 && snapshot.ManagerTotal == 0);
        Assert.Single(diagnostics.Items);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_PngAdmissionRejectsValidOverLimitBeforeDecodeAndUnblocksFifoAfterDiagnostic()
    {
        var snapshots = new ConcurrentQueue<SpriteAssetMemorySnapshot>();
        var diagnostics = new BlockingSpriteDiagnostics();
        var decodeCalls = 0;
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(OverLimitPng()),
            StyleAssetResult.FromFound(Json(2)),
            StyleAssetResult.FromFound(Png(1, 1, [31, 32, 33, 255])));
        var options = new SpriteAssetManagerOptions
        {
            MaxPngBytes = SpriteAssetManagerOptions.DefaultPngBytes,
            PngOptions = SpritePngDecoderOptions.Create(
                maxEncodedBytes: SpriteAssetManagerOptions.DefaultPngBytes + 1024),
            MemoryObserver = snapshots.Enqueue,
            DiagnosticSink = diagnostics,
            PngDecodeStarted = () => Interlocked.Increment(ref decodeCalls),
        };
        await using var manager = new SpriteAssetManager(Context(), resolver, options);

        var first = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await diagnostics.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None).AsTask();
        await Task.Delay(30);

        Assert.Equal(0, decodeCalls);
        Assert.Contains(snapshots, snapshot => !snapshot.FoundReferenceRetained
            && snapshot.PngFoundCharge == 0);
        Assert.True(resolver.Requests.Count == 2);

        diagnostics.Release();
        Assert.Equal(SpriteLoadResultKind.Failure, (await first).Kind);
        await WaitUntilAsync(() => resolver.Requests.Any(request => request.PixelRatio == SpritePixelRatio.TwoX));
        Assert.Equal(SpriteLoadResultKind.Ready, (await second).Kind);
        Assert.Equal(1, decodeCalls);
    }

    [Fact]
    public async Task A8_ResultUnionKeepsAtlasOnlyAndFailurePayloadsDistinct()
    {
        await using (var readyManager = new SpriteAssetManager(Context(), new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])))))
        {
            var ready = await readyManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Ready, ready.Kind);
            Assert.NotNull(ready.AtlasIdentity);
            Assert.NotNull(ready.Atlas);
            Assert.Null(ready.AssetIdentity);
            Assert.Null(ready.Failure);
            Assert.Null(ready.RetryDisposition);
            Assert.Null(ready.FailureEpoch);
        }

        await using (var notFoundManager = new SpriteAssetManager(Context(), new RecordingResolver(StyleAssetResult.FromNotFound())))
        {
            var notFound = await notFoundManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.NotFound, notFound.Kind);
            Assert.NotNull(notFound.AtlasIdentity);
            Assert.NotNull(notFound.AssetIdentity);
            Assert.Null(notFound.Atlas);
            Assert.Null(notFound.Failure);
            Assert.Null(notFound.RetryDisposition);
            Assert.NotNull(notFound.FailureEpoch);
        }

        await using (var failureManager = new SpriteAssetManager(Context(), new RecordingResolver(
            StyleAssetResult.FromFailure(new FailureInfo("terminal"), StyleAssetRetryDisposition.Terminal))))
        {
            var failure = await failureManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Failure, failure.Kind);
            Assert.NotNull(failure.AtlasIdentity);
            Assert.NotNull(failure.AssetIdentity);
            Assert.NotNull(failure.Failure);
            Assert.NotNull(failure.RetryDisposition);
            Assert.NotNull(failure.FailureEpoch);
            Assert.Null(failure.Atlas);
        }

        await using (var canceledManager = new SpriteAssetManager(Context(), new CancelingSpriteResolver()))
        {
            var canceled = await canceledManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Canceled, canceled.Kind);
            Assert.NotNull(canceled.AtlasIdentity);
            Assert.Null(canceled.AssetIdentity);
            Assert.Null(canceled.Failure);
            Assert.Null(canceled.RetryDisposition);
            Assert.Null(canceled.FailureEpoch);
        }

        await using (var disposedManager = new SpriteAssetManager(Context(), new RecordingResolver(StyleAssetResult.FromNotFound())))
        {
            await disposedManager.DisposeAsync();
            var disposed = await disposedManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Disposed, disposed.Kind);
            Assert.NotNull(disposed.AtlasIdentity);
            Assert.Null(disposed.AssetIdentity);
            Assert.Null(disposed.Failure);
            Assert.Null(disposed.RetryDisposition);
            Assert.Null(disposed.FailureEpoch);
        }

        await using (var exhaustedManager = new SpriteAssetManager(
            Context(), new RecordingResolver(StyleAssetResult.FromNotFound()),
            SpriteAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1)))
        {
            _ = await exhaustedManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            var exhausted = await exhaustedManager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.EpochExhausted, exhausted.Kind);
            Assert.NotNull(exhausted.AtlasIdentity);
            Assert.Null(exhausted.AssetIdentity);
            Assert.Null(exhausted.Failure);
            Assert.Null(exhausted.RetryDisposition);
            Assert.Null(exhausted.FailureEpoch);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_InvalidateCallbackReentryDoesNotDuplicateCallbackOrRetainedRelease()
    {
        SpriteAssetManager? manager = null;
        var callbackCount = 0;
        var options = SpriteAssetManagerOptions.Create(invalidate: () =>
        {
            Interlocked.Increment(ref callbackCount);
            manager!.DisposeAsync().GetAwaiter().GetResult();
        });
        manager = new SpriteAssetManager(Context(), new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [7, 8, 9, 255]))), options);

        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, result.Kind);
        Assert.Equal(1, callbackCount);
        await manager.DisposeCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(manager.LifetimeDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_DisposeAbsorbsCancellationCallbackAggregateAndReleasesPendingFlight()
    {
        var resolver = new CancellationThrowingResolver();
        var manager = new SpriteAssetManager(Context(), resolver);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await resolver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await manager.DisposeAsync();
        Assert.NotNull(manager.DisposeCallbackFault);
        resolver.Release();
        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_MaxValueFailureIsStoredAndExhaustsOnlyNewRatio()
    {
        var resolver = new RecordingResolver(StyleAssetResult.FromNotFound());
        var events = new ConcurrentQueue<SpriteAssetManagerControlEventEnvelope>();
        var diagnostics = new CollectingSpriteDiagnostics();
        var options = SpriteAssetManagerOptions.Create(
            initialFailureGeneration: ulong.MaxValue - 1,
            control: events.Enqueue,
            diagnosticSink: diagnostics);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);
        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, result.Kind);
        Assert.Equal(ulong.MaxValue, result.FailureEpoch);
        Assert.NotNull(result.AssetIdentity);
        Assert.Null(result.Atlas);
        Assert.Null(result.Failure);
        Assert.Null(result.RetryDisposition);
        Assert.Equal(SpriteAssetManagerControlState.EpochExhausted, manager.GetControlState());
        Assert.True(manager.TryGetFailure(SpritePixelRatio.OneX, out var snapshot));
        Assert.Equal(ulong.MaxValue, snapshot.FailureEpoch);
        Assert.Equal(SpriteLoadResultKind.EpochExhausted, (await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None)).Kind);
        await WaitUntilAsync(() => events.Count == 1 && diagnostics.Items.Count(item => item.AssetIdentity is null) == 1);
        Assert.Single(events);
        Assert.Single(diagnostics.Items, item => item.AssetIdentity is null);
        await manager.DisposeAsync();
        await WaitUntilAsync(() => events.Count == 2);
        Assert.Equal(SpriteAssetManagerControlEventKind.EpochExhausted, events.ElementAt(0).Kind);
        Assert.Equal(SpriteAssetManagerControlEventKind.Disposed, events.ElementAt(1).Kind);
        Assert.True(events.ElementAt(1).Sequence > events.ElementAt(0).Sequence);
    }

    [Fact]
    public async Task A10_EpochExhaustedKeepsExistingReadyAndMakesInvalidatedRatioAbsent()
    {
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromFound(Png(1, 1, [41, 42, 43, 255])),
            StyleAssetResult.FromNotFound());
        var options = SpriteAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);

        var ready = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, ready.Kind);
        var maxFailure = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, maxFailure.Kind);
        Assert.Equal(ulong.MaxValue, maxFailure.FailureEpoch);
        Assert.Equal(SpriteAssetManagerControlState.EpochExhausted, manager.GetControlState());

        var cachedReady = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, cachedReady.Kind);
        Assert.Same(ready.Atlas, cachedReady.Atlas);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out var slice));
        Assert.Equal([41, 42, 43, 255], slice.PremultipliedRgba.ToArray());
        Assert.False(manager.TryGetFailure(SpritePixelRatio.OneX, out _));

        manager.Invalidate(SpritePixelRatio.OneX);
        Assert.False(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out _));
        var absent = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.EpochExhausted, absent.Kind);
        Assert.NotNull(absent.AtlasIdentity);
        Assert.Null(absent.AssetIdentity);
        Assert.Null(absent.Failure);
        Assert.Null(absent.RetryDisposition);
        Assert.Null(absent.FailureEpoch);
        Assert.Equal(3, resolver.Requests.Count);
    }

    [Fact]
    public async Task A10_InvalidateReFailureUsesAUniqueEpoch()
    {
        var resolver = new RecordingResolver(
            StyleAssetResult.FromNotFound(),
            StyleAssetResult.FromNotFound());
        await using var manager = new SpriteAssetManager(Context(), resolver);

        var first = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, first.Kind);
        Assert.Equal(1UL, first.FailureEpoch);
        manager.Invalidate(SpritePixelRatio.OneX);
        var second = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, second.Kind);
        Assert.Equal(2UL, second.FailureEpoch);
        Assert.NotEqual(first.FailureEpoch, second.FailureEpoch);
        Assert.True(manager.TryGetFailure(SpritePixelRatio.OneX, out var snapshot));
        Assert.Equal(2UL, snapshot.FailureEpoch);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_DisposeEndsPendingAndIsIdempotent()
    {
        var resolver = new BlockingPairResolver(Json(1), Png(1, 1, [1, 2, 3, 255]));
        var options = SpriteAssetManagerOptions.Create();
        var manager = new SpriteAssetManager(Context(), resolver, options);
        var load = manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None).AsTask();
        await resolver.JsonStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await manager.DisposeAsync();
        Assert.Equal(SpriteLoadResultKind.Disposed, (await load).Kind);
        Assert.Equal(1, resolver.JsonCalls);
        await manager.DisposeAsync();
        Assert.True(manager.LifetimeDisposed);
        Assert.Equal(SpriteAssetManagerControlState.Disposed, manager.GetControlState());
        resolver.ReleaseJson();
    }

    [Fact]
    public async Task A10_DiagnosticCallbackThrowDoesNotBlockFailureCompletion()
    {
        var diagnostics = new CollectingSpriteDiagnostics { Throw = true };
        var resolver = new RecordingResolver(StyleAssetResult.FromNotFound());
        var options = SpriteAssetManagerOptions.Create(diagnosticSink: diagnostics);
        await using var manager = new SpriteAssetManager(Context(), resolver, options);
        Assert.Equal(SpriteLoadResultKind.NotFound, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.NotNull(manager.AssetCallbackFault);
    }

    [Fact]
    public async Task A7_RectanglesAcceptExactBoundaryAndRejectOverflow()
    {
        var exactJson = Encoding.UTF8.GetBytes("{\"a\":{\"x\":1,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        var exactResolver = new RecordingResolver(StyleAssetResult.FromFound(exactJson), StyleAssetResult.FromFound(Png(2, 1, [1, 2, 3, 255, 4, 5, 6, 255])));
        await using var exactManager = new SpriteAssetManager(Context(), exactResolver);
        Assert.Equal(SpriteLoadResultKind.Ready, (await exactManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);

        var overflowJson = Encoding.UTF8.GetBytes("{\"a\":{\"x\":2,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        var overflowResolver = new RecordingResolver(StyleAssetResult.FromFound(overflowJson), StyleAssetResult.FromFound(Png(2, 1, [1, 2, 3, 255, 4, 5, 6, 255])));
        await using var overflowManager = new SpriteAssetManager(Context(), overflowResolver);
        var failure = await overflowManager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, failure.Kind);
        Assert.Equal(SpriteArtifactKind.Png, failure.AssetIdentity!.ArtifactKind);
    }

    [Fact]
    public async Task A7_OverlappingSlicesAndSourceRowStrideArePreserved()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"a\":{\"x\":0,\"y\":0,\"width\":2,\"height\":2,\"pixelRatio\":1},\"b\":{\"x\":1,\"y\":0,\"width\":2,\"height\":2,\"pixelRatio\":1}}");
        var pixels = new byte[]
        {
            1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255,
            11, 12, 13, 255, 14, 15, 16, 255, 17, 18, 19, 255,
        };
        var resolver = new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(PngScanlines(3, 2,
            [0, ..pixels[..12], 0, ..pixels[12..]])));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "a", out var first));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "b", out var second));
        Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255, 11, 12, 13, 255, 14, 15, 16, 255], first.PremultipliedRgba.ToArray());
        Assert.Equal([4, 5, 6, 255, 7, 8, 9, 255, 14, 15, 16, 255, 17, 18, 19, 255], second.PremultipliedRgba.ToArray());
    }

    [Fact]
    public async Task A7_AggregateSliceLimitAcceptsExactAndRejectsPlusOne()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1},\"b\":{\"x\":1,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        var png = Png(2, 1, [1, 2, 3, 255, 4, 5, 6, 255]);
        var exact = new SpriteAssetManager(Context(),
            new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(png)),
            SpriteAssetManagerOptions.Create(pngOptions: SpritePngDecoderOptions.Create(maxSliceBytes: 8)));
        await using (exact)
            Assert.Equal(SpriteLoadResultKind.Ready, (await exact.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);

        var plusOne = new SpriteAssetManager(Context(),
            new RecordingResolver(StyleAssetResult.FromFound(json), StyleAssetResult.FromFound(png)),
            SpriteAssetManagerOptions.Create(pngOptions: SpritePngDecoderOptions.Create(maxSliceBytes: 7)));
        await using (plusOne)
            Assert.Equal(SpriteLoadResultKind.Failure, (await plusOne.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task A7_RatioIdentityKeepsSameNameRectanglesDistinctAndNoCrossRatioFallback()
    {
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)), StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])),
            StyleAssetResult.FromFound(Json(2, width: 2)), StyleAssetResult.FromFound(Png(2, 1, [4, 5, 6, 255, 7, 8, 9, 255])));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        Assert.False(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out _));
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        Assert.Equal(SpriteLoadResultKind.Ready, (await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None)).Kind);
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, "icon", out var one));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.TwoX, "icon", out var two));
        Assert.Equal(SpritePixelRatio.OneX, one.RequestedRatio);
        Assert.Equal(SpritePixelRatio.TwoX, two.RequestedRatio);
        Assert.Equal(1, one.PixelWidth);
        Assert.Equal(2, two.PixelWidth);
        Assert.Equal([1, 2, 3, 255], one.PremultipliedRgba.ToArray());
        Assert.Equal([4, 5, 6, 255, 7, 8, 9, 255], two.PremultipliedRgba.ToArray());
    }

    [Fact]
    public async Task A8_PngFailureIdentityIsRetainedSeparatelyFromJson()
    {
        var resolver = new RecordingResolver(
            StyleAssetResult.FromFound(Json(1)),
            StyleAssetResult.FromNotFound());
        await using var manager = new SpriteAssetManager(Context(), resolver);
        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.NotFound, result.Kind);
        Assert.Equal(SpriteArtifactKind.Png, result.AssetIdentity!.ArtifactKind);
        Assert.True(manager.TryGetFailure(SpritePixelRatio.OneX, out var failure));
        Assert.Equal(SpriteArtifactKind.Png, failure.AssetIdentity.ArtifactKind);
    }

    [Fact]
    public async Task A9_ActiveResolverOceReturnsCanceledWithoutDiagnostic()
    {
        var resolver = new CancelingSpriteResolver();
        var diagnostics = new CollectingSpriteDiagnostics();
        await using var manager = new SpriteAssetManager(Context(), resolver, SpriteAssetManagerOptions.Create(diagnosticSink: diagnostics));
        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Canceled, result.Kind);
        Assert.False(manager.TryGetFailure(SpritePixelRatio.OneX, out _));
        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public async Task A9_SynchronousResolverThrowNormalizesToTerminalFailure()
    {
        var resolver = new ThrowingSpriteResolver(new InvalidOperationException("sync resolver"));
        await using var manager = new SpriteAssetManager(Context(), resolver);
        var result = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Failure, result.Kind);
        Assert.Equal("sync resolver", result.Failure!.Message);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, result.RetryDisposition);
    }

    [OptInEnvironmentFact("MOSAICA_SPRITE_1X_JSON", "MOSAICA_SPRITE_1X_PNG", "MOSAICA_SPRITE_2X_JSON", "MOSAICA_SPRITE_2X_PNG")]
    public async Task A12_OptInTargetFixtureLoadsBothRatiosAndKeepsPairsDistinct()
    {
        var paths = new[]
        {
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_1X_JSON"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_1X_PNG"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_2X_JSON"),
            Environment.GetEnvironmentVariable("MOSAICA_SPRITE_2X_PNG"),
        };
        Assert.All(paths, path => Assert.True(File.Exists(path), $"Missing sprite fixture: {path}"));
        var expected = new[]
        {
            "43ac957888dd61c237584e8c218bbaacd836b5acc31e49f3d1a8ccc38cbca545",
            "abfc4038c6987790294ec73db88bf240980738da3f6df5e21b577ebd0f63e349",
            "129f9e2bba872cc078907e49182cf7d6e595828490e1287f5f3979d315477160",
            "b3aa0deb688c3cba0ca74679727168248c40a6f30051ee8005ea1036097cb925",
        };
        for (var index = 0; index < paths.Length; index++)
            Assert.Equal(expected[index], Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths[index]!))).ToLowerInvariant());

        var json1 = File.ReadAllBytes(paths[0]!);
        var png1 = File.ReadAllBytes(paths[1]!);
        var json2 = File.ReadAllBytes(paths[2]!);
        var png2 = File.ReadAllBytes(paths[3]!);
        var resolver = new FixtureFileResolver(json1, png1, json2, png2);
        await using var manager = new SpriteAssetManager(Context(), resolver);
        var oneResult = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
        var twoResult = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
        Assert.Equal(SpriteLoadResultKind.Ready, oneResult.Kind);
        Assert.Equal(SpriteLoadResultKind.Ready, twoResult.Kind);
        Assert.Equal(SpritePixelRatio.OneX, oneResult.AtlasIdentity.PixelRatio);
        Assert.Equal(SpritePixelRatio.TwoX, twoResult.AtlasIdentity.PixelRatio);
        Assert.Equal(101, manager.TryGetAtlasForTesting(SpritePixelRatio.OneX)!.Entries.Count);
        Assert.Equal(101, manager.TryGetAtlasForTesting(SpritePixelRatio.TwoX)!.Entries.Count);
        Assert.Equal((334, 157), (manager.TryGetAtlasForTesting(SpritePixelRatio.OneX)!.PixelWidth, manager.TryGetAtlasForTesting(SpritePixelRatio.OneX)!.PixelHeight));
        Assert.Equal((669, 314), (manager.TryGetAtlasForTesting(SpritePixelRatio.TwoX)!.PixelWidth, manager.TryGetAtlasForTesting(SpritePixelRatio.TwoX)!.PixelHeight));
        const string representativeName = "airport_11";
        using var oneIndex = JsonDocument.Parse(json1);
        using var twoIndex = JsonDocument.Parse(json2);
        var oneEntry = oneIndex.RootElement.GetProperty(representativeName);
        var twoEntry = twoIndex.RootElement.GetProperty(representativeName);
        Assert.Equal((0, 21, 17, 17), (
            oneEntry.GetProperty("x").GetInt32(), oneEntry.GetProperty("y").GetInt32(),
            oneEntry.GetProperty("width").GetInt32(), oneEntry.GetProperty("height").GetInt32()));
        Assert.Equal((0, 42, 34, 34), (
            twoEntry.GetProperty("x").GetInt32(), twoEntry.GetProperty("y").GetInt32(),
            twoEntry.GetProperty("width").GetInt32(), twoEntry.GetProperty("height").GetInt32()));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.OneX, representativeName, out var one));
        Assert.True(manager.TryGetSprite(SpritePixelRatio.TwoX, representativeName, out var two));
        Assert.Equal((17, 17), (one.PixelWidth, one.PixelHeight));
        Assert.Equal((34, 34), (two.PixelWidth, two.PixelHeight));
        var oneSliceSha = Convert.ToHexString(SHA256.HashData(one.PremultipliedRgba.ToArray())).ToLowerInvariant();
        var twoSliceSha = Convert.ToHexString(SHA256.HashData(two.PremultipliedRgba.ToArray())).ToLowerInvariant();
        Assert.Equal("650ac9d9ab6f3e9f2034eea4c93a890c73835f1e970a04094b6eb33032400739", oneSliceSha);
        Assert.Equal("88d3a30b42615afef1f78d3b5b98400a00af1b45000e4e5a2cb8c8a89541b426", twoSliceSha);
        Assert.Equal(SpritePixelRatio.OneX, one.RequestedRatio);
        Assert.Equal(SpritePixelRatio.TwoX, two.RequestedRatio);
    }

    [Fact]
    public async Task P94a_A4_A5_A8_SpriteReuseRatioSwitchAndInvalidateAreMeasuredWithDiagnosticsOffAndOn()
    {
        static async Task<(
            int Calls,
            SpriteLoadResultKind InvalidatedResultKind,
            ulong InvalidatedFailureEpoch,
            ulong SnapshotFailureEpoch,
            int InvalidateCallbackCount,
            int DisposeCallbackCount)> RunAsync(AssetDemandDiagnostics? diagnostics)
        {
            var resolver = new RecordingResolver(
                StyleAssetResult.FromFound(Json(1)),
                StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255])),
                StyleAssetResult.FromFound(Json(2)),
                StyleAssetResult.FromFound(Png(1, 1, [4, 5, 6, 255])),
                StyleAssetResult.FromFound(Json(1)),
                StyleAssetResult.FromFound(Png(1, 1, [7, 8, 9, 255])),
                StyleAssetResult.FromNotFound());
            var invalidateCallbackCount = 0;
            var controlEvents = new List<SpriteAssetManagerControlEventEnvelope>();
            var options = SpriteAssetManagerOptions.Create(
                invalidate: () => Interlocked.Increment(ref invalidateCallbackCount),
                control: envelope =>
                {
                    lock (controlEvents) controlEvents.Add(envelope);
                });
            await using var manager = diagnostics is null
                ? new SpriteAssetManager(Context(), resolver, options)
                : new SpriteAssetManager(Context(), resolver, options, diagnostics);

            var firstOne = await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Ready, firstOne.Kind);
            Assert.Equal(SpritePixelRatio.OneX, firstOne.AtlasIdentity.PixelRatio);
            Assert.Equal(SpriteLoadResultKind.Ready,
                (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
            var firstTwo = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.Ready, firstTwo.Kind);
            Assert.Equal(SpritePixelRatio.TwoX, firstTwo.AtlasIdentity.PixelRatio);
            Assert.Equal(SpriteLoadResultKind.Ready,
                (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
            manager.Invalidate(SpritePixelRatio.OneX);
            Assert.Equal(SpriteLoadResultKind.Ready,
                (await manager.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
            Assert.True(manager.TryGetSprite(SpritePixelRatio.TwoX, "icon", out _));
            manager.Invalidate(SpritePixelRatio.TwoX);
            var invalidated = await manager.LoadAtlasAsync(SpritePixelRatio.TwoX, CancellationToken.None);
            Assert.Equal(SpriteLoadResultKind.NotFound, invalidated.Kind);
            Assert.NotNull(invalidated.FailureEpoch);
            Assert.True(manager.TryGetFailure(SpritePixelRatio.TwoX, out var failureSnapshot));
            Assert.Equal(invalidated.FailureEpoch, failureSnapshot.FailureEpoch);

            await manager.DisposeAsync();
            Assert.True(manager.LifetimeDisposed);
            Assert.True(manager.DisposeCompletion.IsCompletedSuccessfully);
            var disposeCallbackCount = controlEvents.Count(item => item.Kind == SpriteAssetManagerControlEventKind.Disposed);
            return (
                resolver.Requests.Count,
                invalidated.Kind,
                invalidated.FailureEpoch!.Value,
                failureSnapshot.FailureEpoch,
                invalidateCallbackCount,
                disposeCallbackCount);
        }

        var off = await RunAsync(null);
        var enabledDiagnostics = new AssetDemandDiagnostics();
        var on = await RunAsync(enabledDiagnostics);
        var snapshot = enabledDiagnostics.GetSnapshot();

        Assert.Equal(off, on);
        Assert.Equal(SpriteLoadResultKind.NotFound, on.InvalidatedResultKind);
        Assert.Equal(on.InvalidatedFailureEpoch, on.SnapshotFailureEpoch);
        Assert.Equal(1, on.DisposeCallbackCount);
        Assert.Equal(7, on.Calls);
        Assert.Equal(4, snapshot.SpriteJsonResolverStartCount);
        Assert.Equal(3, snapshot.SpriteJsonParseStartCount);
        Assert.Equal(3, snapshot.SpritePngResolverStartCount);
        Assert.Equal(3, snapshot.SpritePngDecodeStartCount);
        Assert.Equal(3, snapshot.SpriteAtlasBuildStartCount);
        Assert.Equal(3, snapshot.SpriteAtlasReadyPublishCount);
        Assert.Equal(2, snapshot.SpriteRatioSpecificInvalidateCount);
        Assert.Equal(1, snapshot.SpriteFailurePublishCount);
    }

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"sources\":{},\"layers\":[],\"sprite\":\"opaque-sprite\"}"u8,
        new StyleBaseLocation("base"));

    private static byte[] Json(int ratio, string name = "icon", int width = 1, int height = 1) => Encoding.UTF8.GetBytes(
        $"{{\"{name}\":{{\"x\":0,\"y\":0,\"width\":{width},\"height\":{height},\"pixelRatio\":{ratio}}}}}");

    private static byte[] OverLimitJson()
    {
        var valid = Json(1);
        var result = Enumerable.Repeat((byte)' ', SpriteAssetManagerOptions.DefaultJsonBytes + 1).ToArray();
        valid.CopyTo(result, 0);
        return result;
    }

    private static byte[] Png(int width, int height, byte[] rgba)
        => PngScanlines(width, height, [0, ..rgba]);

    private static byte[] OverLimitPng()
    {
        var compressed = Compress([0, 1, 2, 3, 255]);
        return PngWithChunks(
            1,
            1,
            6,
            ("tEXt", new byte[SpriteAssetManagerOptions.DefaultPngBytes + 1]),
            ("IDAT", compressed));
    }

    private static byte[] PngScanlines(int width, int height, byte[] rawScanlines)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(output, "IHDR", ihdr);
        using var raw = new MemoryStream();
        raw.Write(rawScanlines);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true)) zlib.Write(raw.ToArray());
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte[] PngWithChunks(
        int width,
        int height,
        byte colorType,
        params (string Type, byte[] Data)[] chunks)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        WriteChunk(output, "IHDR", ihdr);
        foreach (var chunk in chunks) WriteChunk(output, chunk.Type, chunk.Data);
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte[] Compress(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        output.Write(typeBytes);
        output.Write(data);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(typeBytes, data));
        output.Write(crc);
    }

    private static uint Crc(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var value in type) crc = Update(crc, value);
        foreach (var value in data) crc = Update(crc, value);
        return ~crc;
    }

    private static uint Update(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        return crc;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    private sealed class RecordingResolver(params StyleAssetResult[] results) : IStyleAssetResolver
    {
        private readonly Queue<StyleAssetResult> _results = new(results);
        internal List<SpriteAssetBindingRequest> Requests { get; } = [];
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            lock (_results) return new(_results.Count == 0 ? StyleAssetResult.FromNotFound() : _results.Dequeue());
        }
    }

    private sealed class BlockingPairResolver(byte[] json, byte[] png) : IStyleAssetResolver
    {
        private readonly byte[] _json = json;
        private readonly byte[] _png = png;
        private readonly TaskCompletionSource _jsonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pngRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource JsonStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PngStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int JsonCalls;
        internal int PngCalls;
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            if (request.ArtifactKind == SpriteArtifactKind.Json)
            {
                Interlocked.Increment(ref JsonCalls);
                JsonStarted.TrySetResult();
                await _jsonRelease.Task.WaitAsync(cancellationToken);
                return StyleAssetResult.FromFound(_json);
            }
            Interlocked.Increment(ref PngCalls);
            PngStarted.TrySetResult();
            await _pngRelease.Task.WaitAsync(cancellationToken);
            return StyleAssetResult.FromFound(_png);
        }
        internal void ReleaseJson() => _jsonRelease.TrySetResult();
        internal void ReleasePng() => _pngRelease.TrySetResult();
    }

    private sealed class FifoGateResolver : IStyleAssetResolver
    {
        private readonly TaskCompletionSource _oneJsonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _onePngRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _twoJsonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _twoPngRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<SpriteAssetBindingRequest> Requests { get; } = [];
        internal TaskCompletionSource OneJsonStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OnePngStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource TwoJsonStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource TwoPngStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            var isOne = request.PixelRatio == SpritePixelRatio.OneX;
            var isJson = request.ArtifactKind == SpriteArtifactKind.Json;
            var release = isOne
                ? isJson ? _oneJsonRelease : _onePngRelease
                : isJson ? _twoJsonRelease : _twoPngRelease;
            var started = isOne
                ? isJson ? OneJsonStarted : OnePngStarted
                : isJson ? TwoJsonStarted : TwoPngStarted;
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return isJson
                ? StyleAssetResult.FromFound(Json((int)request.PixelRatio))
                : StyleAssetResult.FromFound(Png(1, 1, [10, 20, 30, 255]));
        }

        internal void ReleaseOneJson() => _oneJsonRelease.TrySetResult();
        internal void ReleaseOnePng() => _onePngRelease.TrySetResult();
        internal void ReleaseTwoJson() => _twoJsonRelease.TrySetResult();
        internal void ReleaseTwoPng() => _twoPngRelease.TrySetResult();
    }

    private sealed class EpochQueueResolver : IStyleAssetResolver
    {
        private readonly TaskCompletionSource _oneJsonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OneJsonStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int TwoJsonCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            if (request.PixelRatio == SpritePixelRatio.OneX && request.ArtifactKind == SpriteArtifactKind.Json)
            {
                OneJsonStarted.TrySetResult();
                await _oneJsonRelease.Task.ConfigureAwait(false);
                return StyleAssetResult.FromNotFound();
            }

            if (request.PixelRatio == SpritePixelRatio.TwoX && request.ArtifactKind == SpriteArtifactKind.Json)
                Interlocked.Increment(ref TwoJsonCalls);
            return StyleAssetResult.FromNotFound();
        }

        internal void ReleaseOneJson() => _oneJsonRelease.TrySetResult();
    }

    private sealed class NonCooperativeJsonResolver(byte[] json) : IStyleAssetResolver
    {
        private readonly byte[] _json = json;
        private readonly TaskCompletionSource _jsonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource JsonStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource JsonCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PngStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int PngCalls;

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            if (request.ArtifactKind == SpriteArtifactKind.Json)
            {
                JsonStarted.TrySetResult();
                await _jsonRelease.Task.ConfigureAwait(false);
                JsonCompleted.TrySetResult();
                return StyleAssetResult.FromFound(_json);
            }

            Interlocked.Increment(ref PngCalls);
            PngStarted.TrySetResult();
            return StyleAssetResult.FromFound(Png(1, 1, [1, 2, 3, 255]));
        }

        internal void ReleaseJson() => _jsonRelease.TrySetResult();
    }

    private sealed class AsyncThrowingSpriteResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("async resolver");
        }
    }

    private sealed class NullSpriteResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new((StyleAssetResult)null!);
    }

    private sealed class CancellationThrowingResolver : IStyleAssetResolver
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(static () => throw new OperationCanceledException("cancel callback"));
            Started.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            return StyleAssetResult.FromNotFound();
        }

        internal void Release() => _release.TrySetResult();
    }

    private sealed class CollectingSpriteDiagnostics : ISpriteAssetDiagnosticSink
    {
        internal List<SpriteAssetDiagnostic> Items { get; } = [];
        internal bool Throw { get; init; }
        public void RecordState(SpriteAssetDiagnostic diagnostic)
        {
            lock (Items) Items.Add(diagnostic);
            if (Throw) throw new InvalidOperationException("diagnostic callback");
        }
    }

    private sealed class BlockingSpriteDiagnostics : ISpriteAssetDiagnosticSink
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<SpriteAssetDiagnostic> Items { get; } = [];

        public void RecordState(SpriteAssetDiagnostic diagnostic)
        {
            lock (Items) Items.Add(diagnostic);
            Entered.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
        }

        internal void Release() => _release.TrySetResult();
    }

    private sealed class FixtureFileResolver(byte[] json1, byte[] png1, byte[] json2, byte[] png2) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            var bytes = request.PixelRatio == SpritePixelRatio.OneX
                ? request.ArtifactKind == SpriteArtifactKind.Json ? json1 : png1
                : request.ArtifactKind == SpriteArtifactKind.Json ? json2 : png2;
            return new(StyleAssetResult.FromFound(bytes));
        }
    }

    private sealed class CancelingSpriteResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromCanceled<StyleAssetResult>(new CancellationToken(canceled: true));
    }

    private sealed class ThrowingSpriteResolver(Exception exception) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => throw exception;
    }
}
