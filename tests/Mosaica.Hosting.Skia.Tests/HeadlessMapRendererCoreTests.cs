using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class HeadlessMapRendererCoreTests
{
    [Fact]
    public void A1_A9_E2KeepsOneWayControlReferenceAndApprovedPublicTypes()
    {
        var assembly = typeof(MultiSourceMapSession).Assembly;
        Assert.False(typeof(HeadlessMapRenderer).IsVisible);
        Assert.Contains(assembly.GetReferencedAssemblies(), static name => name.Name == "Mosaica.Control");
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), static name => name.Name?.Contains("Avalonia", StringComparison.Ordinal) == true);
        Assert.True(typeof(HeadlessMapRendererCore).IsNotPublic);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A1_DiagnosticsReuseOneIdleSurfaceAndKeepResultBytesEqual()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var first = await renderer.RenderAsync(snapshot, options);
        var second = await renderer.RenderAsync(snapshot, options);

        await using var rendererWithoutDiagnostics = new HeadlessMapRendererCore();
        var withoutDiagnostics = await rendererWithoutDiagnostics.RenderAsync(snapshot, options);

        Assert.Equal(first.ImageBytes.ToArray(), second.ImageBytes.ToArray());
        Assert.Equal(first.ImageBytes.ToArray(), withoutDiagnostics.ImageBytes.ToArray());
        Assert.Equal(first.Width, withoutDiagnostics.Width);
        Assert.Equal(first.Height, withoutDiagnostics.Height);
        Assert.Equal(first.Revision, withoutDiagnostics.Revision);
        Assert.Same(first.Attribution, withoutDiagnostics.Attribution);
        Assert.Equal(first.Attribution.Revision, withoutDiagnostics.Attribution.Revision);
        Assert.Equal(first.Attribution.ComplianceState, withoutDiagnostics.Attribution.ComplianceState);
        Assert.Equal(first.Attribution.Entries, withoutDiagnostics.Attribution.Entries);
        Assert.Equal(first.Attribution.Issues, withoutDiagnostics.Attribution.Issues);
        Assert.Equal(first.Attribution.CoveredResources, withoutDiagnostics.Attribution.CoveredResources);
        Assert.Equal(first.IsComplete, withoutDiagnostics.IsComplete);
        Assert.Equal(2, diagnostics.SurfaceRentCount);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.IdleReuseHitCount);
        Assert.Equal(2, diagnostics.CommittedReturnCount);
        Assert.Equal(2, diagnostics.SnapshotCount);
        Assert.Equal(2, diagnostics.PngEncodeCount);
        Assert.Equal(2, diagnostics.EncodedDataCopyCount);
        Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);

        await renderer.DisposeAsync();
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A2_WidthOnlyMismatchRetiresOnlyTheWidthIdentity()
    {
        var firstSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var widthSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 33, 24);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        await renderer.RenderAsync(firstSnapshot, options);
        await renderer.RenderAsync(widthSnapshot, options);

        Assert.Equal(2, diagnostics.SurfaceRentCount);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(2, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A2_HeightOnlyMismatchRetiresOnlyTheHeightIdentity()
    {
        var firstSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var heightSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 25);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        await renderer.RenderAsync(firstSnapshot, options);
        await renderer.RenderAsync(heightSnapshot, options);

        Assert.Equal(2, diagnostics.SurfaceRentCount);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(2, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(8192.1, 1)]
    [InlineData(1, 8192.1)]
    public async Task P9_5a_A2_InvalidDimensionsFailBeforeRentWithZeroDiagnostics(
        double width, double height)
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), width, height);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(1))));

        Assert.Equal(0, diagnostics.SurfaceRentCount);
        Assert.Equal(0, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(0, diagnostics.CommittedReturnCount);
        Assert.Equal(0, diagnostics.RetiredCount);
        Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A2_CallTransformKeepsOverlayAtExpectedPhysicalPixelsAcrossScale()
    {
        var camera = new MapCamera(new LngLat(0, 0), 0);
        const double firstWidth = 32;
        const double firstHeight = 24;
        const double targetX = 13;
        const double targetY = 10;
        var markerPosition = ScreenToLngLat(targetX, targetY, firstWidth, firstHeight, 1, camera);
        var marker = new MapMarker("marker", markerPosition,
            new MapOverlayColor(255, 0, 0, 255), diameter: 4);
        var firstSnapshot = await SnapshotAsync(Content(NoDataSource("a")),
            firstWidth, firstHeight, 1, camera, [marker]);
        var samePhysicalSnapshot = await SnapshotAsync(Content(NoDataSource("a")),
            16, 12, 2, camera, [marker]);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var first = await renderer.RenderAsync(firstSnapshot, options);
        var second = await renderer.RenderAsync(samePhysicalSnapshot, options);

        Assert.Equal((32, 24), (first.Width, first.Height));
        Assert.Equal((32, 24), (second.Width, second.Height));
        var firstCenter = FindDominantRedPixel(first.ImageBytes);
        var secondCenter = FindDominantRedPixel(second.ImageBytes);
        Assert.InRange(firstCenter.X, targetX - .6, targetX + .6);
        Assert.InRange(firstCenter.Y, targetY - .6, targetY + .6);
        Assert.InRange(secondCenter.X, 10 - .6, 10 + .6);
        Assert.InRange(secondCenter.Y, 8 - .6, 8 + .6);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.IdleReuseHitCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A2_PhysicalIdentityReusesAcrossScaleAndRetiresOnResize()
    {
        var firstSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24, deviceScale: 1);
        var samePhysicalSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 16, 12, deviceScale: 2);
        var resizedSnapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 40);
        var backToFirstSize = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        await renderer.RenderAsync(firstSnapshot, options);
        await renderer.RenderAsync(samePhysicalSnapshot, options);
        await renderer.RenderAsync(resizedSnapshot, options);
        await renderer.RenderAsync(backToFirstSize, options);

        Assert.Equal(4, diagnostics.SurfaceRentCount);
        Assert.Equal(3, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.IdleReuseHitCount);
        Assert.Equal(4, diagnostics.CommittedReturnCount);
        Assert.Equal(2, diagnostics.RetiredCount);
        Assert.Equal(2, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A3_TransparentClearPreventsStalePixelsOnReuse()
    {
        var drawn = await SnapshotAsync(Content("a"), 24, 24);
        var empty = await SnapshotAsync(Content(NoDataSource("a")), 24, 24);
        await using var reused = new HeadlessMapRendererCore();
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        await reused.RenderAsync(drawn, options);
        var second = await reused.RenderAsync(empty, options);
        await using var fresh = new HeadlessMapRendererCore();
        var expected = await fresh.RenderAsync(empty, options);

        using var actualBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(second.ImageBytes.ToArray()));
        using var expectedBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(expected.ImageBytes.ToArray()));
        Assert.Equal(expectedBitmap.Pixels, actualBitmap.Pixels);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A4_FaultedSnapshotSurfaceIsRetiredAndNotReused()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 24, 24);
        var fail = true;
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
            BeforeSnapshot = _ =>
            {
                if (fail) throw new InvalidOperationException("snapshot fault");
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderAsync(snapshot, options).AsTask());
        Assert.Equal("snapshot fault", fault.Message);
        Assert.Equal(0, diagnostics.SnapshotCount);
        fail = false;
        await renderer.RenderAsync(snapshot, options);

        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task P9_5a_A4_EncodeAndCopyFaultsRetireThePendingSurface(int faultStage)
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 24, 24);
        var fail = true;
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
            BeforeEncode = _ =>
            {
                if (faultStage == 0 && fail) throw new InvalidOperationException("encode fault");
            },
            BeforeEncodedDataCopy = _ =>
            {
                if (faultStage == 1 && fail) throw new InvalidOperationException("copy fault");
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderAsync(snapshot, options).AsTask());
        Assert.Contains(faultStage == 0 ? "encode" : "copy", fault.Message, StringComparison.Ordinal);
        fail = false;
        await renderer.RenderAsync(snapshot, options);

        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A4_AfterOwnedCleanupFaultDoesNotPublishPendingReturn()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 24, 24);
        var fail = true;
        var cleanup = new List<string>();
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            SurfaceDiagnostics = diagnostics,
            CleanupObserved = (_, resource) => cleanup.Add(resource),
            AfterOwnedCleanup = _ =>
            {
                if (fail) throw new InvalidOperationException("after-owned cleanup fault");
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderAsync(snapshot, options).AsTask());
        Assert.Equal("after-owned cleanup fault", fault.Message);
        Assert.Equal(["handler", "frame", "surface", "session"], cleanup);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(0, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        fail = false;
        await renderer.RenderAsync(snapshot, options);

        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(0, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Fact]
    public void P9_5a_A5_CacheRejectsConcurrentRentalAndReusesOnlyAfterCommit()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var cache = new HeadlessOwnedSurfaceCache(diagnostics);
        var first = cache.Rent(8, 8);

        Assert.Equal(1, cache.ActiveRentalCountForTesting);
        Assert.Throws<InvalidOperationException>(() => cache.Rent(8, 8));
        first.CommitReturn();
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.True(cache.HasIdleSurfaceForTesting);
        Assert.Equal(1, diagnostics.CommittedReturnCount);
        Assert.Equal(0, diagnostics.RetiredCount);
        Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);
        first.CommitReturn();
        first.Retire();
        first.Retire();
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.True(cache.HasIdleSurfaceForTesting);
        Assert.Equal(1, diagnostics.CommittedReturnCount);
        Assert.Equal(0, diagnostics.RetiredCount);
        Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);

        var second = cache.Rent(8, 8);
        Assert.Same(first.Surface, second.Surface);
        second.Retire();
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.Equal(2, diagnostics.SurfaceRentCount);
        Assert.Equal(1, diagnostics.IdleReuseHitCount);
        Assert.Equal(1, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        Assert.False(cache.HasIdleSurfaceForTesting);
        second.CommitReturn();
        second.Retire();
        second.Retire();
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.False(cache.HasIdleSurfaceForTesting);
        Assert.Equal(1, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Fact]
    public void P9_5a_A6_DisposingOwnerRetiresAnActiveRentalInsteadOfCreatingAnIdleSurface()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var cache = new HeadlessOwnedSurfaceCache(diagnostics);
        var rental = cache.Rent(8, 8);

        cache.Dispose();
        rental.CommitReturn();

        Assert.False(cache.HasIdleSurfaceForTesting);
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Fact]
    public void P9_5a_A6_FaultedRentalCommitIsRetiredAndDisposedExactlyOnce()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var cache = new HeadlessOwnedSurfaceCache(diagnostics);
        var rental = cache.Rent(8, 8);
        rental.Surface.MarkFaulted(new InvalidOperationException("faulted surface"));

        rental.CommitReturn();

        Assert.Equal(0, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.False(cache.HasIdleSurfaceForTesting);
    }

    [Fact]
    public void P9_5a_A6_ActiveRentalReturnWaitsForFrameReleaseBeforeRetire()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var cache = new HeadlessOwnedSurfaceCache(diagnostics);
        var rental = cache.Rent(8, 8);
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(8, 8), 1));
        using var frame = new SkiaTileRenderer().BeginFrame(rental.Surface, viewport);

        rental.CommitReturn();
        Assert.Equal(1, cache.ActiveRentalCountForTesting);
        Assert.Equal(0, diagnostics.CommittedReturnCount);
        Assert.Equal(0, diagnostics.RetiredCount);
        Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);

        frame.Dispose();
        rental.Retire();

        Assert.Equal(0, cache.ActiveRentalCountForTesting);
        Assert.Equal(0, diagnostics.CommittedReturnCount);
        Assert.Equal(1, diagnostics.RetiredCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A8_PublicResultBytesSurviveReuseAndRendererDispose()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 20, 16);
        var options = new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(10));
        var renderer = new HeadlessMapRenderer();

        var first = await renderer.RenderAsync(snapshot, options);
        var savedMemory = first.ImageBytes;
        var expected = savedMemory.ToArray();
        await renderer.RenderAsync(snapshot, options);
        await renderer.DisposeAsync();

        Assert.Equal(expected, savedMemory.ToArray());
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(savedMemory.ToArray()));
        Assert.Equal((20, 16), (bitmap.Width, bitmap.Height));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_5a_A8_ResultBytesRemainOwnedAfterReuseAndRendererDispose()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 20, 16);
        await using var renderer = new HeadlessMapRendererCore();
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10));

        var result = await renderer.RenderAsync(snapshot, options);
        var before = result.ImageBytes.ToArray();
        await renderer.RenderAsync(snapshot, options);
        await renderer.DisposeAsync();

        Assert.Equal(before, result.ImageBytes.ToArray());
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));
        Assert.Equal((20, 16), (bitmap.Width, bitmap.Height));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_A3_A4_TwoSourceSnapshotUsesD0AndReturnsOneAtomicPngCandidate()
    {
        var snapshot = await SnapshotAsync(Content("a", "b"), 73, 41);
        await using var renderer = new HeadlessMapRendererCore();

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));

        Assert.Equal(73, result.Width);
        Assert.Equal(41, result.Height);
        Assert.Equal(snapshot.Revision, result.Revision);
        Assert.Same(snapshot.Attribution, result.Attribution);
        Assert.True(result.IsComplete);
        using var bitmap = SKBitmap.Decode(result.ImageBytes.ToArray());
        Assert.NotNull(bitmap);
        Assert.Equal(73, bitmap.Width);
        Assert.Equal(41, bitmap.Height);
        Assert.Contains(bitmap.Pixels, static pixel => pixel.Alpha != 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_TwoSourcePointAndLineFrameKeepsDocumentOrderAndOneGlobalCollisionPlan()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = DiagnosticSink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var pointContext = TwoSourceLabelContext("point");
        var pointContent = Content(pointContext, FoundGlyphResolver(), sink,
            MixedGeometrySource("a"), MixedGeometrySource("b"));
        var pointSnapshot = await SnapshotAsync(pointContent, 320, 240, 1.5,
            new MapCamera(new LngLat(139.7, 35.6), 3));
        string[]? itemOrder = null;
        string[]? pointWinners = null;
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAdmission = (_, frame) => frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0,
            FrameAccepted = (_, frame) =>
            {
                itemOrder = frame.Items.Select(static item => $"{item.DocumentLayerIndex}:{item.Key.Source.SourceId}").ToArray();
                pointWinners = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is null)
                    .SelectMany(static placement => placement.DiagnosticLabels)
                    .Select(static trace => Assert.IsType<CompositeLabelIdentity>(trace.CompositeIdentity).Source.SourceId)
                    .Distinct(StringComparer.Ordinal).ToArray();
            },
        }))
        try
        {
            var result = await renderer.RenderAsync(pointSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));
            Assert.True(result.IsComplete);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
        Assert.Equal(
            ["0:a", "0:a", "0:a", "0:a", "2:b", "2:b", "2:b", "2:b"],
            Assert.IsType<string[]>(itemOrder));
        Assert.Equal(new[] { "b" }, pointWinners);

        var lineContext = TwoSourceLabelContext("line");
        var lineCollector = new LabelPathDiagnosticCollector();
        var lineSink = DiagnosticSink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(lineSink, lineCollector, out var lineRegistration));
        var lineContent = Content(lineContext, FoundGlyphResolver(), lineSink,
            LineGeometrySource("a"), LineGeometrySource("b"));
        var lineSnapshot = await SnapshotAsync(lineContent, 320, 240, 1.5,
            new MapCamera(new LngLat(139.7, 35.6), 3));
        var lineInputs = new List<PreparedLabelData>();
        var priorLineObserver = CompositeLabelIdentityContext.LineInputObserverForTesting;
        CompositeLabelIdentityContext.LineInputObserverForTesting = identity => lineInputs.Add(identity);
        LinePhaseAttemptOutcome? lineOutcome = null;
        var lineDescriptorCount = 0;
        string[]? lineItemOrder = null;
        string[]? lineWinners = null;
        long[]? lineRuntimeGenerations = null;
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAdmission = (_, frame) => frame.IsComplete
                && frame.LabelPlanForTesting.LinePhaseAttempt.DescriptorCount > 1
                && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed,
            FrameAccepted = (_, frame) =>
            {
                lineOutcome = frame.LabelPlanForTesting.LinePhaseAttempt.Outcome;
                lineDescriptorCount = frame.LabelPlanForTesting.LinePhaseAttempt.DescriptorCount;
                lineItemOrder = frame.Items
                    .Select(static item => $"{item.DocumentLayerIndex}:{item.Key.Source.SourceId}").ToArray();
                lineWinners = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is not null)
                    .Select(static placement =>
                    {
                        var identity = placement.LineRepeatDisplayIdentity!.Value;
                        var composite = Assert.IsType<CompositeLabelIdentity>(
                            Assert.Single(placement.DiagnosticLabels).CompositeIdentity);
                        return $"{identity.Kind}:{identity.Sequence}:" +
                               $"{composite.Source.SourceId}:{composite.Prepared.StyleLayerId}";
                    }).ToArray();
                lineRuntimeGenerations = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is not null)
                    .Select(static placement => placement.LineRepeatDisplayIdentity!.Value.RuntimeGeneration)
                    .ToArray();
            },
        }))
        try
        {
            var result = await renderer.RenderAsync(lineSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));
            Assert.True(result.IsComplete);
        }
        finally
        {
            CompositeLabelIdentityContext.LineInputObserverForTesting = priorLineObserver;
            Assert.True(LabelPathDiagnosticRegistry.Detach(lineRegistration));
            lineCollector.Retire();
        }
        Assert.Contains(lineInputs, static input => input.Identity.SourceId == "a" && input.Identity.StyleLayerId == "a-line");
        Assert.Contains(lineInputs, static input => input.Identity.SourceId == "b" && input.Identity.StyleLayerId == "b-line");
        Assert.True(lineDescriptorCount > 1);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, lineOutcome);
        Assert.Equal(
            ["0:a", "0:a", "0:a", "0:a", "2:b", "2:b", "2:b", "2:b"],
            Assert.IsType<string[]>(lineItemOrder));
        Assert.Equal(
            [
                // Each line has x59,309. Registry assigns deeper x309 first:
                // Y/X tile order and source A then B give B IDs2,4,6,8;
                // x59 gets10,12,14,16. Draw order is X/Y tile order with
                // x59 then309. B wins both A/B collisions in every tile.
                "Registered:10:b:b-line",
                "Registered:2:b:b-line",
                "Registered:14:b:b-line",
                "Registered:6:b:b-line",
                "Registered:12:b:b-line",
                "Registered:4:b:b-line",
                "Registered:16:b:b-line",
                "Registered:8:b:b-line",
            ],
            Assert.IsType<string[]>(lineWinners));
        var runtimeGenerations = Assert.IsType<long[]>(lineRuntimeGenerations);
        Assert.Single(runtimeGenerations.Distinct());
        Assert.All(runtimeGenerations, static generation => Assert.True(generation > 0));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_OldGenerationAndOldSubmissionFramesAreDisposedAndCannotWin()
    {
        var snapshot = await SnapshotAsync(Content("a"), 24, 24);
        var identityObservation = 0;
        var rejected = new List<MultiSourceMapFrame>();
        MultiSourceMapFrame? accepted = null;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameIdentity = (_, frame) => Interlocked.Increment(ref identityObservation) switch
            {
                1 => (frame.Generation - 1, frame.SubmissionRevision),
                2 => (frame.Generation, frame.SubmissionRevision - 1),
                _ => (frame.Generation, frame.SubmissionRevision),
            },
            FrameRejected = (_, frame) => rejected.Add(frame),
            SignalAfterRejectedFrame = true,
            FrameAccepted = (_, frame) => accepted = frame,
        });

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(5)));

        Assert.Equal(3, identityObservation);
        Assert.Equal(2, rejected.Count);
        Assert.All(rejected, static frame => Assert.Equal(1, frame.DisposeCountForTesting));
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
        Assert.Equal(snapshot.Revision, result.Revision);
        Assert.Same(snapshot.Attribution, result.Attribution);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_FirstMatchingAcceptsPartialWhileCompleteWaitsForTerminalCoverage()
    {
        var firstSource = new BlockingSource("b");
        var firstSnapshot = await SnapshotAsync(Content(new Source("a", Tile()), firstSource), 32, 32);
        await using (var renderer = new HeadlessMapRendererCore())
        {
            var partial = await renderer.RenderAsync(firstSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5)));
            Assert.False(partial.IsComplete);
        }
        firstSource.Release();

        var completeSource = new BlockingSource("b");
        var completeSnapshot = await SnapshotAsync(Content(new Source("a", Tile()), completeSource), 32, 32);
        await using (var renderer = new HeadlessMapRendererCore())
        {
            var pending = renderer.RenderAsync(completeSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5))).AsTask();
            await completeSource.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            completeSource.Release();
            var complete = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(complete.IsComplete);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_CompleteEmptyCoverageReturnsARealCompleteTransparentPng()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var acceptedFrames = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, _) => Interlocked.Increment(ref acceptedFrames),
        });

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5)));

        Assert.True(result.IsComplete);
        Assert.Equal(1, acceptedFrames);
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));
        Assert.Equal(32, bitmap.Width);
        Assert.Equal(24, bitmap.Height);
        Assert.All(bitmap.Pixels, static pixel => Assert.Equal(0, pixel.Alpha));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(8192.1, 1)]
    [InlineData(1, 8192.1)]
    public async Task A5_InvalidDimensionsFailBeforeExecution(double width, double height)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height);
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                throw new InvalidOperationException("must not execute");
            },
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1))));
        Assert.Equal(0, executions);
    }

    [Fact]
    public async Task A5_PhysicalDimensionsUseCheckedCeiling()
    {
        var snapshot = await SnapshotAsync(Content("a"), 12.1, 9.1);
        await using var renderer = new HeadlessMapRendererCore();
        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1)));
        Assert.Equal(13, result.Width);
        Assert.Equal(10, result.Height);
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(8192, 8192, 8192, 8192)]
    public async Task A5_ExactPhysicalBoundariesValidateWithoutAllocatingHugeSurfaces(
        double width, double height, int expectedWidth, int expectedHeight)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height);
        (int Width, int Height)? admitted = null;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, physicalWidth, physicalHeight) => admitted = (physicalWidth, physicalHeight),
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        });

        await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5)));
        Assert.Equal((expectedWidth, expectedHeight), admitted);
    }

    [Theory]
    [InlineData(8192, 8192.0000001, 1)]
    [InlineData(1.7976931348623157E+308, 1, 1.7976931348623157E+308)]
    public async Task A5_TotalCapPlusOneAndFiniteProductOverflowFailBeforeAdmission(
        double width, double height, double scale)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height, scale);
        var admissions = 0;
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, _, _) => Interlocked.Increment(ref admissions),
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5))));
        Assert.Equal(0, admissions);
        Assert.Equal(0, executions);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_BorrowedSourceIsNotDisposedByTheRenderCall()
    {
        var source = new Source("a", Tile());
        var snapshot = await SnapshotAsync(Content(source), 24, 24);
        await using var renderer = new HeadlessMapRendererCore();
        await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, source.DisposeCalls);
        await source.DisposeAsync();
        Assert.Equal(1, source.DisposeCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_ActualSurfaceStageFaultCleansFrameSurfaceAndSessionExactlyOnce()
    {
        var snapshot = await SnapshotAsync(Content("a"), 24, 24);
        MultiSourceMapFrame? accepted = null;
        var cleanup = new List<string>();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            AfterSurfaceCreate = _ => throw new InvalidOperationException("render-stage fault"),
            CleanupObserved = (_, item) => cleanup.Add(item),
        });

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(5))).AsTask());
        Assert.Equal("render-stage fault", fault.Message);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_CleanupFaultPreventsCandidateFromEscaping()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
            AfterOwnedCleanup = _ => throw new InvalidOperationException("cleanup fault"),
        });

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))).AsTask());
        Assert.Equal("cleanup fault", fault.Message);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A7_SuccessReservationAndCancellationKeepTheFirstWinner(
        bool successWins, bool deadline)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hooks = new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        };
        if (successWins)
        {
            hooks.BeforeCompletionPublication = _ =>
            {
                barrierEntered.TrySetResult();
                release.Wait();
            };
        }
        else
        {
            hooks.BeforeSuccessReservation = _ =>
            {
                barrierEntered.TrySetResult();
                release.Wait();
            };
        }
        await using var renderer = new HeadlessMapRendererCore(hooks);
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5)), caller.Token).AsTask();
        await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
        else caller.Cancel();
        release.Set();

        if (successWins)
            Assert.Equal(snapshot.Revision, (await call.WaitAsync(TimeSpan.FromSeconds(5))).Revision);
        else if (deadline)
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        else
            Assert.Equal(caller.Token,
                (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call)).CancellationToken);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A7_WorkFaultAndCancellationKeepTheFirstWinner(
        bool faultWins, bool deadline)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var workEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWork = new ManualResetEventSlim();
        using var releasePublication = new ManualResetEventSlim();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) =>
            {
                workEntered.TrySetResult();
                releaseWork.Wait();
                throw new InvalidOperationException("work fault");
            },
            BeforeCompletionPublication = _ =>
            {
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
        });
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5)), caller.Token).AsTask();
        await workEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (faultWins)
        {
            releaseWork.Set();
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
            else caller.Cancel();
            releasePublication.Set();
            Assert.Equal("work fault", (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message);
        }
        else
        {
            if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
            else caller.Cancel();
            releaseWork.Set();
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releasePublication.Set();
            if (deadline)
                await Assert.ThrowsAsync<TimeoutException>(() => call);
            else
                Assert.Equal(caller.Token,
                    (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call)).CancellationToken);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_OneActivePlusSixtyFourQueuedAreBoundedAndPendingCancellationPhysicallyUnlinks()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<long>();
        var orderGate = new object();
        var completionObservedUnderGate = 0;
        HeadlessMapRendererCore? renderer = null;
        var hooks = new HeadlessCoreTestHooks
        {
            BeforeCompletionPublication = _ =>
            {
                if (renderer!.IsGateEnteredForTesting)
                    Interlocked.Exchange(ref completionObservedUnderGate, 1);
            },
            ExecuteOverride = async (id, token) =>
            {
                lock (orderGate) order.Add(id);
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await releaseActive.Task.WaitAsync(token);
                }
                return Result(snapshot);
            },
        };
        await using var ownedRenderer = renderer = new HeadlessMapRendererCore(hooks);
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const int cancellationWaveCount = 8;
        const int timeoutWaveCount = 8;
        for (var wave = 0; wave < cancellationWaveCount; wave++)
        {
            var cancellations = Enumerable.Range(0, 64).Select(_ => new CancellationTokenSource()).ToArray();
            var pending = cancellations.Select(cts => renderer.RenderAsync(snapshot, options, cts.Token).AsTask()).ToArray();
            AssertQueueCounts(renderer, 64);
            AssertWakeState(renderer, true, 1);
            Assert.Throws<InvalidOperationException>(() => renderer.RenderAsync(snapshot, options));
            for (var index = 0; index < cancellations.Length; index++)
            {
                cancellations[index].Cancel();
                AssertQueueCounts(renderer, 63 - index);
                AssertWakeState(renderer, true, 1);
            }
            for (var index = 0; index < pending.Length; index++)
            {
                var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending[index]);
                Assert.Equal(cancellations[index].Token, cancellation.CancellationToken);
                cancellations[index].Dispose();
            }
        }

        var timeoutOptions = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        for (var wave = 0; wave < timeoutWaveCount; wave++)
        {
            var timedOut = Enumerable.Range(0, 64)
                .Select(_ => renderer.RenderAsync(snapshot, timeoutOptions).AsTask()).ToArray();
            AssertQueueCounts(renderer, 64);
            AssertWakeState(renderer, true, 1);
            var firstCallId = 2 + (cancellationWaveCount * 64L) + (wave * 64L);
            for (var index = 0; index < timedOut.Length; index++)
            {
                Assert.True(renderer.TimeoutCallForTesting(firstCallId + index));
                AssertQueueCounts(renderer, 63 - index);
                AssertWakeState(renderer, true, 1);
            }
            foreach (var task in timedOut)
                await Assert.ThrowsAsync<TimeoutException>(() => task);
            AssertQueueCounts(renderer, 0);
        }

        var survivors = Enumerable.Range(0, 3).Select(_ => renderer.RenderAsync(snapshot, options).AsTask()).ToArray();
        releaseActive.TrySetResult();
        await active;
        await Task.WhenAll(survivors);
        lock (orderGate) Assert.Equal(new long[] { 1, 1026, 1027, 1028 }, order);
        AssertWakeState(renderer, false, 0);
        Assert.Equal(0, completionObservedUnderGate);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_TimeoutStartsAtAdmissionAndCanExpireBeforeRegistrationsAreInstalled()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        using var admitted = new ManualResetEventSlim();
        using var releaseAdmission = new ManualResetEventSlim();
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterQueueAdmission = id =>
            {
                if (id != 1) return;
                admitted.Set();
                releaseAdmission.Wait();
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);

        var expired = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));
        Interlocked.Exchange(ref nowTicks, timeout.Ticks);
        releaseAdmission.Set();

        await Assert.ThrowsAsync<TimeoutException>(() => expired.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertQueueCounts(renderer, 0);
        Assert.Equal(0, executions);

        var recovered = await renderer.RenderAsync(snapshot, options);
        Assert.Equal(snapshot.Revision, recovered.Revision);
        Assert.Equal(1, executions);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A6_A8_DeadlineTimerInstallArmRacePreservesTheFirstTerminal(
        bool deadlineFirst,
        bool disposeContender)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        using var installed = new ManualResetEventSlim();
        using var releaseArm = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<string>();
        var cleanupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterDeadlineTimerInstalledBeforeArm = id =>
            {
                if (id != 1) return;
                installed.Set();
                releaseArm.Wait();
            },
            CallResourceCleanupObserved = (id, resource) =>
            {
                if (id != 1) return;
                cleanup.Enqueue(resource);
                if (cleanup.Count == 3) cleanupDone.TrySetResult();
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        using var caller = new CancellationTokenSource();
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);
        var invocation = Task.Run(async () => await renderer.RenderAsync(snapshot, options, caller.Token));
        Assert.True(installed.Wait(TimeSpan.FromSeconds(5)));

        if (deadlineFirst)
        {
            Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            releaseArm.Set();
            await Assert.ThrowsAsync<TimeoutException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
            if (disposeContender) await renderer.DisposeAsync();
            else caller.Cancel();
        }
        else
        {
            if (disposeContender) await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            else caller.Cancel();
            await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            releaseArm.Set();
            if (disposeContender)
            {
                var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(
                    () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
            }
            else
            {
                var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(caller.Token, canceled.CancellationToken);
            }
        }

        if (deadlineFirst) await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            new[] { "caller-registration", "deadline-timer", "work-cancellation" },
            cleanup.ToArray());
        AssertQueueCounts(renderer, 0);
        Assert.Equal(0, executions);
        if (!disposeContender)
        {
            var recovered = await renderer.RenderAsync(snapshot, options);
            Assert.Equal(snapshot.Revision, recovered.Revision);
            Assert.Equal(1, executions);
            await renderer.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_A8_PreArmTimeoutPublicationIsJoinedByDisposeAndCleansResourcesExactlyOnce()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<string>();
        var executions = 0;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterDeadlineTimerInstalledBeforeArm = id =>
            {
                if (id == 1) Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 1) return;
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
            CallResourceCleanupObserved = (id, resource) =>
            {
                if (id == 1) cleanup.Enqueue(resource);
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);

        var call = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();

        await Assert.ThrowsAsync<TimeoutException>(
            () => dispose.WaitAsync(TimeSpan.FromMilliseconds(100)));
        Assert.False(call.IsCompleted);
        releasePublication.Set();

        await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            new[] { "caller-registration", "deadline-timer", "work-cancellation" },
            cleanup.ToArray());
        AssertQueueCounts(renderer, 0);
        AssertWakeState(renderer, false, 0);
        Assert.Equal(0, executions);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_A7_FirstTerminalReservationWinsAndLaterCallsRecover()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var task = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20)),
            caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        release.TrySetResult();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(caller.Token, cancellation.CancellationToken);

        var recovered = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20)));
        Assert.Equal(snapshot.Revision, recovered.Revision);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A6_CallerCancellationAndDeadlineKeepTheFirstExactMarker(bool callerWins)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            AfterOwnedCleanup = id =>
            {
                if (id != 1) return;
                cleanupEntered.TrySetResult();
                releaseCleanup.Wait();
            },
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var call = renderer.RenderAsync(snapshot, options, caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (callerWins)
        {
            caller.Cancel();
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(renderer.TimeoutCallForTesting(1));
            releaseCleanup.Set();
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(caller.Token, cancellation.CancellationToken);
        }
        else
        {
            Assert.True(renderer.TimeoutCallForTesting(1));
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            releaseCleanup.Set();
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }

        var recovered = await renderer.RenderAsync(snapshot, options);
        Assert.Equal(snapshot.Revision, recovered.Revision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_QueuedCallerCancellationDoesNotCancelTheActiveCallOrReorderRecovery()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<long>();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                order.Add(id);
                if (id == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queuedCaller = new CancellationTokenSource();
        var queued = renderer.RenderAsync(snapshot, options, queuedCaller.Token).AsTask();
        queuedCaller.Cancel();
        Assert.True(renderer.TimeoutCallForTesting(2));
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(queuedCaller.Token, cancellation.CancellationToken);
        Assert.False(active.IsCompleted);
        var survivor = renderer.RenderAsync(snapshot, options).AsTask();
        release.TrySetResult();
        await Task.WhenAll(active, survivor);
        Assert.Equal(new long[] { 1, 3 }, order);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_A7_DeadlineAndUnexpectedInternalCancellationHaveDistinctResults()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        }))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => renderer.RenderAsync(snapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                    TimeSpan.FromMilliseconds(50))).AsTask());
        }

        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => throw new OperationCanceledException("internal"),
        }))
        {
            var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                    TimeSpan.FromSeconds(5))).AsTask());
            Assert.IsType<OperationCanceledException>(fault.InnerException);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeWinsActiveAndQueuedCallsAndAllDisposersShareCompletion()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var firstDispose = renderer.DisposeAsync().AsTask();
        var secondDispose = renderer.DisposeAsync().AsTask();
        await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot, options));
        Assert.Equal(0, renderer.PhysicalQueuedNodeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_WorkCancellationCallbackCanSynchronouslyReenterDisposeWithoutDeadlock()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    reentered.TrySetResult();
                });
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });

        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20))).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        await renderer.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_WorkerStoppedCallbackCanSynchronouslyReenterDisposeWithoutDeadlock()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var workEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                workEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
            AfterWorkerStoppedDuringDispose = () =>
            {
                callbackEntered.TrySetResult();
                renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                callbackReturned.TrySetResult();
            },
        });

        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(20))).AsTask();
        await workEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();

        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))));
        await renderer.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A2_PendingPublicationCallbackCanSynchronouslyReenterDisposeDirectOrHandoff(bool handoff)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                publicationEntered.TrySetResult();
                if (handoff)
                {
                    Task.Run(() => renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult())
                        .GetAwaiter().GetResult();
                }
                else
                {
                    renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                publicationReturned.TrySetResult();
            },
        });

        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var dispose = renderer.DisposeAsync().AsTask();

        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await publicationReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        AssertQueueCounts(renderer, 0);
        await renderer.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_DetachedPendingPublicationScopeMustAwaitActualDisposeCompletion()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationScopeInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStoppedScopeInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeEvents = new ConcurrentQueue<string>();
        var releaseDetached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorkerStopped = new ManualResetEventSlim();
        HeadlessMapRendererCore? renderer = null;
        Task? detachedDispose = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                detachedDispose = Task.Run(async () =>
                {
                    detachedStarted.TrySetResult();
                    await releaseDetached.Task;
                    await publicationScopeInactive.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    detachedCallEntered.TrySetResult();
                    await renderer!.DisposeAsync().AsTask();
                });
                publicationEntered.TrySetResult();
            },
            AfterWorkerStoppedDuringDispose = () =>
            {
                workerStopped.TrySetResult();
                releaseWorkerStopped.Wait();
            },
        });
        renderer.ScopeDeactivatedForTesting = site =>
        {
            scopeEvents.Enqueue(site);
            if (site == "pending-publication") publicationScopeInactive.TrySetResult();
            if (site == "worker-stopped") workerStoppedScopeInactive.TrySetResult();
        };

        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var dispose = renderer.DisposeAsync().AsTask();

        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await detachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        await workerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDetached.TrySetResult();
        await detachedCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var detached = detachedDispose ?? throw new InvalidOperationException("Detached dispose was not scheduled.");
        Assert.False(detached.IsCompleted);
        releaseWorkerStopped.Set();
        await workerStoppedScopeInactive.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await detached.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        AssertQueueCounts(renderer, 0);
        Assert.Equal(1, scopeEvents.Count(static site => site == "execute"));
        Assert.Equal(1, scopeEvents.Count(static site => site == "pending-publication"));
        Assert.Equal(1, scopeEvents.Count(static site => site == "worker-stopped"));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_DetachedExecuteScopeMustAwaitActualDisposeCompletion()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var workEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executeScopeInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStoppedScopeInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeEvents = new ConcurrentQueue<string>();
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDetached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorkerStopped = new ManualResetEventSlim();
        HeadlessMapRendererCore? renderer = null;
        Task? detachedDispose = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, _) =>
            {
                detachedDispose = Task.Run(async () =>
                {
                    detachedStarted.TrySetResult();
                    await releaseDetached.Task;
                    await executeScopeInactive.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    detachedCallEntered.TrySetResult();
                    await renderer!.DisposeAsync().AsTask();
                });
                workEntered.TrySetResult();
                await releaseWork.Task;
                return Result(snapshot);
            },
            AfterWorkerStoppedDuringDispose = () =>
            {
                workerStopped.TrySetResult();
                releaseWorkerStopped.Wait();
            },
        });
        renderer.ScopeDeactivatedForTesting = site =>
        {
            scopeEvents.Enqueue(site);
            if (site == "execute") executeScopeInactive.TrySetResult();
            if (site == "worker-stopped") workerStoppedScopeInactive.TrySetResult();
        };

        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(20))).AsTask();
        await workEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await detachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();
        releaseWork.TrySetResult();

        await workerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDetached.TrySetResult();
        await detachedCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var detached = detachedDispose ?? throw new InvalidOperationException("Detached dispose was not scheduled.");
        Assert.False(detached.IsCompleted);
        releaseWorkerStopped.Set();
        await workerStoppedScopeInactive.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await detached.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        AssertQueueCounts(renderer, 0);
        Assert.Equal(1, scopeEvents.Count(static site => site == "execute"));
        Assert.Equal(1, scopeEvents.Count(static site => site == "worker-stopped"));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_DetachedWorkerStoppedScopeMustAwaitPendingPublicationCompletion()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStoppedScopeInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeEvents = new ConcurrentQueue<string>();
        var releaseDetached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        HeadlessMapRendererCore? renderer = null;
        Task? detachedDispose = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
            AfterWorkerStoppedDuringDispose = () =>
            {
                detachedDispose = Task.Run(async () =>
                {
                    detachedStarted.TrySetResult();
                    await releaseDetached.Task;
                    await workerStoppedScopeInactive.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    detachedCallEntered.TrySetResult();
                    await renderer!.DisposeAsync().AsTask();
                });
                workerStopped.TrySetResult();
            },
        });
        renderer.ScopeDeactivatedForTesting = site =>
        {
            scopeEvents.Enqueue(site);
            if (site == "worker-stopped") workerStoppedScopeInactive.TrySetResult();
        };

        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var dispose = renderer.DisposeAsync().AsTask();

        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await detachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDetached.TrySetResult();
        await detachedCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var detached = detachedDispose ?? throw new InvalidOperationException("Detached dispose was not scheduled.");
        Assert.False(detached.IsCompleted);
        releasePublication.Set();

        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await detached.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        AssertQueueCounts(renderer, 0);
        Assert.Equal(1, scopeEvents.Count(static site => site == "execute"));
        Assert.Equal(1, scopeEvents.Count(static site => site == "pending-publication"));
        Assert.Equal(1, scopeEvents.Count(static site => site == "worker-stopped"));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A6_WorkerStoppedCallbackExceptionDoesNotInterruptDisposeCleanup(bool operationCanceled)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
            AfterWorkerStoppedDuringDispose = () =>
            {
                callbackEntered.TrySetResult();
                renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                callbackReturned.TrySetResult();
                if (operationCanceled) throw new OperationCanceledException("callback");
                throw new InvalidOperationException("callback");
            },
        });

        var call = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5)));
        Assert.Equal(snapshot.Revision, call.Revision);
        var dispose = renderer.DisposeAsync().AsTask();
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))));
        await renderer.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A6_PendingPublicationCallbackExceptionStillSignalsCleanup(bool operationCanceled)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new ConcurrentQueue<string>();
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                publicationEntered.TrySetResult();
                renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                publicationReturned.TrySetResult();
                if (operationCanceled) throw new OperationCanceledException("callback");
                throw new InvalidOperationException("callback");
            },
            CallResourceCleanupObserved = (id, resource) =>
            {
                if (id == 2) cleanup.Enqueue(resource);
            },
        });

        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var dispose = renderer.DisposeAsync().AsTask();

        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await publicationReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        Assert.Equal(
            new[] { "caller-registration", "deadline-timer", "work-cancellation" }, cleanup.ToArray());
        AssertQueueCounts(renderer, 0);
        await renderer.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_HeadlessOwnedScopeRemainsStableAcrossFiftySameProcessRuns()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5));
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
            {
                ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
            });
            var result = await renderer.RenderAsync(snapshot, options);
            Assert.Equal(snapshot.Revision, result.Revision);
            await renderer.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("caller", false)]
    [InlineData("caller", true)]
    [InlineData("timeout", false)]
    [InlineData("timeout", true)]
    [InlineData("dispose", false)]
    [InlineData("dispose", true)]
    public async Task A6_A8_AllWorkCancellationOriginsAllowSyncDisposeReentryAcrossThreadHandoff(
        string origin,
        bool handoff)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    if (handoff)
                    {
                        Task.Run(() => renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult())
                            .GetAwaiter().GetResult();
                    }
                    else
                    {
                        renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    reentered.TrySetResult();
                });
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(20)), caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (origin == "caller")
        {
            await Task.Run(caller.Cancel).WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (origin == "timeout")
        {
            await Task.Run(() => Assert.True(renderer.TimeoutCallForTesting(1)))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        else
        {
            await Task.Run(async () => await renderer.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        }

        await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (origin == "caller")
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(caller.Token, canceled.CancellationToken);
        }
        else if (origin == "timeout")
        {
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }
        else
        {
            var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
            Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        }
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeWaitsForEveryQueuedPublicationAndCallResourceCleanup()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<(long CallId, string Resource)>();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                publicationBlocked.TrySetResult();
                releasePublication.Wait();
            },
            AfterWorkerStoppedDuringDispose = () => workerStopped.TrySetResult(),
            CallResourceCleanupObserved = (id, resource) => cleanup.Enqueue((id, resource)),
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Enumerable.Range(0, 8)
            .Select(_ => renderer.RenderAsync(snapshot, options).AsTask()).ToArray();

        var dispose = renderer.DisposeAsync().AsTask();
        await publicationBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(
            () => dispose.WaitAsync(TimeSpan.FromMilliseconds(100)));
        var secondDispose = renderer.DisposeAsync().AsTask();
        Assert.False(secondDispose.IsCompleted);
        Assert.False(queued[0].IsCompleted);
        releasePublication.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await secondDispose.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        foreach (var task in queued)
        {
            Assert.True(task.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => task);
        }
        foreach (var callId in Enumerable.Range(1, 9).Select(static value => (long)value))
        {
            Assert.Equal(
                ["caller-registration", "deadline-timer", "work-cancellation"],
                cleanup.Where(item => item.CallId == callId).Select(static item => item.Resource).ToArray());
        }
        AssertQueueCounts(renderer, 0);
        AssertWakeState(renderer, false, 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeBetweenAdmissionAndSignalReturnsOnlyTheReservedObjectDisposedTerminal()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        using var admitted = new ManualResetEventSlim();
        using var releaseAdmission = new ManualResetEventSlim();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            AfterQueueAdmission = _ =>
            {
                admitted.Set();
                releaseAdmission.Wait();
            },
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));

        var invocation = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        releaseAdmission.Set();

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(0, renderer.PhysicalQueuedNodeCountForTesting);
        Assert.Equal(0, renderer.LivePendingCountForTesting);
        Assert.Equal(0, renderer.QueuedCapacityCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A8_DisposeCannotReplaceAnAlreadyReservedSuccessOrFault(bool successReserved)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => successReserved
                ? ValueTask.FromResult(Result(snapshot))
                : throw new InvalidOperationException("reserved fault"),
            BeforeCompletionPublication = _ =>
            {
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))).AsTask();
        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        releasePublication.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        if (successReserved)
            Assert.Equal(snapshot.Revision, (await call).Revision);
        else
            Assert.Equal("reserved fault", (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message);
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeWhileWaitingForARealFrameDetachesHandlerAndDisposesSessionOnce()
    {
        var blocked = new BlockingSource("b");
        var snapshot = await SnapshotAsync(Content(new Source("a", Tile()), blocked), 32, 32);
        var cleanup = new List<string>();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            CleanupObserved = (_, resource) => cleanup.Add(resource),
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "session" }, cleanup);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeAfterRealSurfaceCreationDiscardsWorkAndCleansEveryOwnedResourceOnce()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var surfaceCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSurface = new ManualResetEventSlim();
        var cleanup = new List<string>();
        MultiSourceMapFrame? accepted = null;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            AfterSurfaceCreate = _ =>
            {
                surfaceCreated.TrySetResult();
                releaseSurface.Wait();
            },
            CleanupObserved = (_, resource) => cleanup.Add(resource),
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await surfaceCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = renderer.DisposeAsync().AsTask();
        releaseSurface.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_DisposeAfterPngCandidateBeforeSuccessReservationDiscardsTheCandidate()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var candidateReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReservation = new ManualResetEventSlim();
        var cleanup = new List<string>();
        MultiSourceMapFrame? accepted = null;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            CleanupObserved = (_, resource) => cleanup.Add(resource),
            BeforeSuccessReservation = _ =>
            {
                candidateReady.TrySetResult();
                releaseReservation.Wait();
            },
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await candidateReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = renderer.DisposeAsync().AsTask();
        releaseReservation.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    [Fact]
    public void A9_PublicOptionsAndResultsUseClosedValuesAndDefensiveBuffers()
    {
        var source = new byte[] { 1, 2, 3 };
        var text = new HeadlessAttributionTextOptions(source, 12);
        source[0] = 9;
        Assert.Equal(new byte[] { 1, 2, 3 }, text.OpenTypeFontBytes.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(text.OpenTypeFontBytes, out var exposedFont));
        exposedFont.Array![exposedFont.Offset] = 8;
        Assert.Equal((byte)1, text.OpenTypeFontBytes.Span[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessAttributionTextOptions(Array.Empty<byte>(), 12));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessAttributionTextOptions(new byte[] { 1 }, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.None, HeadlessFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            (HeadlessAttributionOutput)4, HeadlessFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, (HeadlessFrameReadiness)2, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.FirstMatchingFrame, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.BurnIntoImage, HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromSeconds(1)));
        var adjacentOnly = new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromHours(24), text);
        Assert.Same(text, adjacentOnly.TextOptions);

        Assert.Equal(1, new HeadlessAttributionTextOptions(new byte[1], 12).OpenTypeFontBytes.Length);
        Assert.Equal(16_777_216,
            new HeadlessAttributionTextOptions(new byte[16_777_216], 256).OpenTypeFontBytes.Length);
        foreach (var invalidSize in new[] { 11.999f, 256.001f, float.NegativeInfinity, float.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new HeadlessAttributionTextOptions(new byte[1], invalidSize));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HeadlessAttributionTextOptions(new byte[16_777_217], 12));
        Assert.NotNull(new HeadlessRenderOptions(
            HeadlessAttributionOutput.BurnIntoImage | HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.FirstMatchingFrame, TimeSpan.FromTicks(1), text));
        Assert.NotNull(new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromHours(24)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromHours(24).Add(TimeSpan.FromTicks(1))));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromTicks(-1)));
    }

    [Fact]
    public async Task A10_PublicValidationMatrixFailsBeforeAdmissionAndAdjacentOnlySkipsFontWork()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var admissions = 0;
        var fontChecks = 0;
        var renderer = new HeadlessMapRenderer(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, _, _) => admissions++,
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        }, new HeadlessAttributionTestHooks
        {
            ValidateFont = _ => { fontChecks++; return false; },
        });
        var adjacent = new HeadlessRenderOptions(HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1),
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12));

        var result = await renderer.RenderAsync(snapshot, adjacent);
        Assert.NotNull(result.AdjacentManifest);
        Assert.Equal(1, admissions);
        Assert.Equal(0, fontChecks);

        admissions = 0;
        Assert.Throws<ArgumentNullException>(() => renderer.RenderAsync(null!, adjacent));
        Assert.Throws<ArgumentNullException>(() => renderer.RenderAsync(snapshot, null!));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            Assert.Throws<OperationCanceledException>(() => renderer.RenderAsync(snapshot, adjacent, canceled.Token));
        }
        var stopped = CloneSnapshot(snapshot, isRunning: false);
        Assert.Throws<InvalidOperationException>(() => renderer.RenderAsync(stopped, adjacent));
        var noContent = CloneSnapshot(snapshot, content: null, replaceContent: true);
        Assert.Throws<InvalidOperationException>(() => renderer.RenderAsync(noContent, adjacent));
        var wrongAttribution = CreateAttributionSnapshot(snapshot.Revision + 1,
            snapshot.Attribution.ComplianceState, snapshot.Attribution.Entries,
            snapshot.Attribution.Issues, snapshot.Attribution.CoveredResources);
        Assert.Throws<InvalidOperationException>(() => renderer.RenderAsync(
            CloneSnapshot(snapshot, attribution: wrongAttribution), adjacent));
        foreach (var viewport in new[]
                 {
                     default(MapViewport),
                     new MapViewport(8192, 8192, 1),
                     new MapViewport(8192, 8192, 1.0001),
                 })
        {
            var candidate = CloneSnapshot(snapshot, viewport: viewport);
            if (viewport.Width == 8192 && viewport.DeviceScale == 1)
                Assert.Equal((8192, 8192), HeadlessAttributionRenderer.CheckedDimensions(candidate));
            else
                Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(candidate, adjacent));
        }
        Assert.Equal(0, admissions);
        await renderer.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot, adjacent));
    }

    [Fact]
    public async Task A10_MissingColonGlyphFailsBeforeCoreAdmissionSessionOrSurface()
    {
        var entry = new AttributionEntry("provider", "Credit",
            [new AttributionLink(AttributionLinkKind.Origin, "Site", new Uri("https://example.test/"))]);
        var snapshot = await SnapshotAsync(ContentWithAttribution([entry]), 240, 120);
        var admissions = 0;
        var sessions = 0;
        var surfaces = 0;
        var colonCount = 0;
        var renderer = new HeadlessMapRenderer(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, _, _) => admissions++,
            BeforeSessionCreate = _ => sessions++,
            AfterSurfaceCreate = _ => surfaces++,
        }, SyntheticAttributionHooks(codePoint =>
            codePoint != ':' || Interlocked.Increment(ref colonCount) != 2));
        var options = new HeadlessRenderOptions(
            HeadlessAttributionOutput.BurnIntoImage,
            HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromSeconds(5),
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12));

        Assert.Throws<ArgumentException>(() => renderer.RenderAsync(snapshot, options));
        Assert.Equal(0, admissions);
        Assert.Equal(0, sessions);
        Assert.Equal(0, surfaces);
        await renderer.DisposeAsync();

        var invalidFontAdmissions = 0;
        var invalidFontRenderer = new HeadlessMapRenderer(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, _, _) => invalidFontAdmissions++,
        }, null);
        Assert.Throws<ArgumentException>(() => invalidFontRenderer.RenderAsync(snapshot, options));
        Assert.Equal(0, invalidFontAdmissions);
        await invalidFontRenderer.DisposeAsync();
    }

    [Fact]
    public async Task A11_AdjacentManifestUsesCanonicalOrderShapeEscapingAndOriginalUri()
    {
        var entry = new AttributionEntry("provider", "Credit © <x>",
            [new AttributionLink(AttributionLinkKind.Origin, "Site", new Uri("https://example.test/a?x=1&y=2"))]);
        var snapshot = await SnapshotAsync(ContentWithAttribution([entry]), 320, 200);
        var actual = HeadlessAttributionRenderer.CreateManifest(snapshot.Attribution);
        var covered = string.Join(',', snapshot.Attribution.CoveredResources.Select(static key =>
            $"{{\"kind\":\"{key.Kind}\",\"resourceId\":\"{key.ResourceId}\",\"contentIdentity\":\"{key.ContentIdentity}\",\"originKind\":\"{key.OriginKind}\",\"bindingId\":\"{key.BindingId:D}\"}}"));
        var expected = $"{{\"revision\":{snapshot.Revision},\"complianceState\":\"Resolved\",\"entries\":[{{\"providerId\":\"provider\",\"displayText\":\"Credit \\u00A9 \\u003Cx\\u003E\",\"links\":[{{\"kind\":\"Origin\",\"label\":\"Site\",\"uri\":\"https://example.test/a?x=1\\u0026y=2\"}}]}}],\"issues\":[],\"coveredResources\":[{covered}]}}";
        Assert.Equal(expected, actual);
        Assert.DoesNotContain('\n', actual);
        Assert.DoesNotContain('\r', actual);
        using var document = System.Text.Json.JsonDocument.Parse(actual);
        Assert.Equal(snapshot.Revision, document.RootElement.GetProperty("revision").GetUInt64());
        Assert.Equal(new[] { "revision", "complianceState", "entries", "issues", "coveredResources" },
            document.RootElement.EnumerateObject().Select(static property => property.Name));

        var unknownSnapshot = await SnapshotAsync(ContentWithSourceDeclaration(
            AttributionDeclaration.Unknown("unknown test"), AttributionPolicy.AllowUnknown), 320, 200);
        using var unknownDocument = System.Text.Json.JsonDocument.Parse(
            HeadlessAttributionRenderer.CreateManifest(unknownSnapshot.Attribution));
        var issue = Assert.Single(unknownDocument.RootElement.GetProperty("issues").EnumerateArray());
        Assert.Equal(new[] { "kind", "key", "message", "inputKinds" },
            issue.EnumerateObject().Select(static property => property.Name));
        Assert.Equal(new[] { "kind", "resourceId", "contentIdentity", "originKind", "bindingId" },
            issue.GetProperty("key").EnumerateObject().Select(static property => property.Name));
        Assert.Equal("Caller", Assert.Single(issue.GetProperty("inputKinds").EnumerateArray()).GetString());

        var emptySnapshot = await SnapshotAsync(Content("a"), 16, 16);
        Assert.Contains("\"entries\":[],\"issues\":[]",
            HeadlessAttributionRenderer.CreateManifest(emptySnapshot.Attribution), StringComparison.Ordinal);
    }

    [Fact]
    public void A11_ManifestExactFullShapePreservesEveryArrayAndEscapedField()
    {
        var key1 = CreateResourceKey(AttributionResourceKind.Data, "r\"1", "c\\1\n©<>&",
            AttributionResourceOriginKind.Uri, Guid.Parse("00000000-0000-0000-0000-0000000000ab"));
        var key2 = CreateResourceKey(AttributionResourceKind.Glyphs, "r2", "c2",
            AttributionResourceOriginKind.Generated, Guid.Parse("ABCDEFAB-CDEF-ABCD-EFAB-CDEFABCDEFAB"));
        var issues = new[]
        {
            CreateIssue(AttributionIssueKind.Missing, key1, "m\"\\\n©<>&",
                [AttributionInputKind.ContainerMetadata, AttributionInputKind.Caller]),
            CreateIssue(AttributionIssueKind.Invalid, key2, "second", Array.Empty<AttributionInputKind>()),
        };
        var entries = new[]
        {
            new AttributionEntry("p\"1", "d\\1\n©<>&",
            [
                new AttributionLink(AttributionLinkKind.Origin, "l1", new Uri("https://example.test/a%2fb?x=1&y=2")),
                new AttributionLink(AttributionLinkKind.Terms, "l2", new Uri("https://example.test/T")),
            ]),
            new AttributionEntry("p2", "d2", Array.Empty<AttributionLink>()),
        };
        var snapshot = CreateAttributionSnapshot(42, AttributionComplianceState.Invalid,
            entries, issues, [key2, key1]);

        const string expected = "{\"revision\":42,\"complianceState\":\"Invalid\",\"entries\":[{\"providerId\":\"p\\u00221\",\"displayText\":\"d\\\\1\\n\\u00A9\\u003C\\u003E\\u0026\",\"links\":[{\"kind\":\"Origin\",\"label\":\"l1\",\"uri\":\"https://example.test/a%2fb?x=1\\u0026y=2\"},{\"kind\":\"Terms\",\"label\":\"l2\",\"uri\":\"https://example.test/T\"}]},{\"providerId\":\"p2\",\"displayText\":\"d2\",\"links\":[]}],\"issues\":[{\"kind\":\"Missing\",\"key\":{\"kind\":\"Data\",\"resourceId\":\"r\\u00221\",\"contentIdentity\":\"c\\\\1\\n\\u00A9\\u003C\\u003E\\u0026\",\"originKind\":\"Uri\",\"bindingId\":\"00000000-0000-0000-0000-0000000000ab\"},\"message\":\"m\\u0022\\\\\\n\\u00A9\\u003C\\u003E\\u0026\",\"inputKinds\":[\"ContainerMetadata\",\"Caller\"]},{\"kind\":\"Invalid\",\"key\":{\"kind\":\"Glyphs\",\"resourceId\":\"r2\",\"contentIdentity\":\"c2\",\"originKind\":\"Generated\",\"bindingId\":\"abcdefab-cdef-abcd-efab-cdefabcdefab\"},\"message\":\"second\",\"inputKinds\":[]}],\"coveredResources\":[{\"kind\":\"Glyphs\",\"resourceId\":\"r2\",\"contentIdentity\":\"c2\",\"originKind\":\"Generated\",\"bindingId\":\"abcdefab-cdef-abcd-efab-cdefabcdefab\"},{\"kind\":\"Data\",\"resourceId\":\"r\\u00221\",\"contentIdentity\":\"c\\\\1\\n\\u00A9\\u003C\\u003E\\u0026\",\"originKind\":\"Uri\",\"bindingId\":\"00000000-0000-0000-0000-0000000000ab\"}]}";
        Assert.Equal(expected, HeadlessAttributionRenderer.CreateManifest(snapshot));
    }

    [Fact]
    public async Task A12_BurnLayoutPreservesParagraphOrderSpacesBoundsPaddingAndAnchors()
    {
        var entry = new AttributionEntry("provider", "Display text",
            [new AttributionLink(AttributionLinkKind.License, "Terms", new Uri("https://example.test/license"))]);
        var snapshot = await SnapshotAsync(ContentWithAttribution([entry]), 320, 200);
        HeadlessBurnLayout? observed = null;
        var hooks = SyntheticAttributionHooks(_ => true);
        hooks.LayoutObserved = layout => observed = layout;
        _ = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 320, 200,
            HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), hooks);
        var layout = Assert.IsType<HeadlessBurnLayout>(observed);
        Assert.Equal(312, layout.BoxRightExclusive);
        Assert.Equal(192, layout.BoxBottomExclusive);
        Assert.Equal(14, layout.LineAdvance);
        Assert.Equal(3, layout.ParagraphGap);
        Assert.Equal(new[] { "Display text", "Terms: https://example.test/license" },
            layout.Lines.Select(static line => line.Text));
        Assert.Equal(new[] { 0, 1 }, layout.Lines.Select(static line => line.ParagraphIndex));
        Assert.Equal(148, layout.BoxTop);
        Assert.Equal(new[] { 165, 182 }, layout.Lines.Select(static line => line.BaselineY));
        Assert.All(layout.Lines, line =>
        {
            Assert.True(line.OriginX + line.PixelLeft >= layout.BoxLeft + 6);
            Assert.True(line.OriginX + line.PixelRight <= layout.BoxRightExclusive - 6);
        });
        Assert.True(layout.BoxLeft >= 8);
        Assert.True(layout.BoxTop >= 8);
    }

    [Fact]
    public async Task A12_WrapBudgetPreservesSpacesAndSplitsOnlyAtUnicodeScalarBoundaries()
    {
        var entry = new AttributionEntry("provider", "A 😀B", Array.Empty<AttributionLink>());
        var snapshot = await SnapshotAsync(ContentWithAttribution([entry]), 38, 100);
        HeadlessBurnLayout? observed = null;
        var hooks = new HeadlessAttributionTestHooks
        {
            ValidateFont = static _ => true,
            HasGlyph = static _ => true,
            Metrics = new HeadlessFontMetrics(-8, 2, 10),
            Measure = static value =>
            {
                var width = value.EnumerateRunes().Count() * 5f;
                return new HeadlessTextMeasurement(width, new SKRect(0, -8, width, 2));
            },
            LayoutObserved = layout => observed = layout,
            DrawOverride = static (_, _) => { },
        };
        _ = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 38, 100,
            HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), hooks);
        var layout = Assert.IsType<HeadlessBurnLayout>(observed);
        Assert.Equal(10, 38 - 28);
        Assert.Equal(new[] { "A ", "😀B" }, layout.Lines.Select(static line => line.Text));
        Assert.All(layout.Lines, static line =>
            Assert.DoesNotContain('\uFFFD', line.Text));
    }

    [Fact]
    public async Task A12_ExactFitOverhangMetricsAndFailureBoundariesAreDeterministic()
    {
        var snapshot = await SnapshotAsync(ContentWithAttribution(
            [new AttributionEntry("p", "ABC", Array.Empty<AttributionLink>())]), 43, 80);
        HeadlessBurnLayout? observed = null;
        var hooks = SyntheticAttributionHooks(_ => true);
        hooks.Metrics = new HeadlessFontMetrics(-7.2f, 2.1f, 10.1f);
        hooks.Measure = value => value switch
        {
            "A" => new HeadlessTextMeasurement(4, new SKRect(-1.2f, -9.2f, 4.1f, 3.2f)),
            "AB" => new HeadlessTextMeasurement(9, new SKRect(-1.2f, -9.2f, 12.8f, 3.2f)),
            "ABC" => new HeadlessTextMeasurement(14, new SKRect(0, -9.2f, 15.2f, 3.2f)),
            "B" => new HeadlessTextMeasurement(5, new SKRect(0, -9.2f, 5, 3.2f)),
            "BC" => new HeadlessTextMeasurement(10, new SKRect(0, -9.2f, 10, 3.2f)),
            "C" => new HeadlessTextMeasurement(5, new SKRect(0, -9.2f, 5, 3.2f)),
            _ => throw new Xunit.Sdk.XunitException(value),
        };
        hooks.LayoutObserved = value => observed = value;
        _ = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 43, 80,
            HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), hooks);
        var layout = Assert.IsType<HeadlessBurnLayout>(observed);
        Assert.Equal(15, 43 - 28);
        Assert.Equal(new[] { "AB", "C" }, layout.Lines.Select(static line => line.Text));
        Assert.Equal(15, layout.Lines[0].PixelRight - layout.Lines[0].PixelLeft);
        Assert.Equal(11, layout.LineAdvance);
        Assert.Equal(3, layout.ParagraphGap);
        Assert.Equal(layout.BoxRightExclusive - 6,
            layout.Lines[0].OriginX + layout.Lines[0].PixelRight);
        Assert.True(layout.Lines[0].OriginX + layout.Lines[0].PixelLeft >= layout.BoxLeft + 6);
        Assert.Equal(72, layout.BoxBottomExclusive);
        Assert.True(layout.BoxLeft >= 8 && layout.BoxTop >= 8);

        foreach (var broken in new[]
                 {
                     new HeadlessFontMetrics(float.NaN, 2, 10),
                     new HeadlessFontMetrics(-8, float.PositiveInfinity, 10),
                     new HeadlessFontMetrics(-8, 2, 0),
                 })
        {
            var invalid = SyntheticAttributionHooks(_ => true);
            invalid.Metrics = broken;
            Assert.Throws<InvalidOperationException>(() => HeadlessAttributionRenderer.Prepare(
                snapshot.Attribution, 43, 80, HeadlessAttributionOutput.BurnIntoImage,
                new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), invalid));
        }
        var nonfinite = SyntheticAttributionHooks(_ => true);
        nonfinite.Measure = _ => new HeadlessTextMeasurement(float.NaN, SKRect.Empty);
        Assert.Throws<InvalidOperationException>(() => HeadlessAttributionRenderer.Prepare(
            snapshot.Attribution, 43, 80, HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), nonfinite));
        Assert.Throws<InvalidOperationException>(() => HeadlessAttributionRenderer.Prepare(
            snapshot.Attribution, 28, 80, HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), hooks));
        Assert.Throws<InvalidOperationException>(() => HeadlessAttributionRenderer.Prepare(
            snapshot.Attribution, 43, 20, HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), hooks));

        var tooWideSnapshot = await SnapshotAsync(ContentWithAttribution(
            [new AttributionEntry("p", "Z", Array.Empty<AttributionLink>())]), 43, 80);
        var singleTooWide = SyntheticAttributionHooks(_ => true);
        singleTooWide.Measure = _ => new HeadlessTextMeasurement(16, new SKRect(0, -8, 16, 2));
        Assert.Throws<InvalidOperationException>(() => HeadlessAttributionRenderer.Prepare(
            tooWideSnapshot.Attribution, 43, 80, HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12), singleTooWide));
    }

    [Fact]
    public async Task A13_CombinedModeKeepsBurnLayoutAndAdjacentManifestParity()
    {
        var entry = new AttributionEntry("provider", "Credit",
            [new AttributionLink(AttributionLinkKind.Provider, "Home", new Uri("https://example.test/"))]);
        var snapshot = await SnapshotAsync(ContentWithAttribution([entry]), 320, 200);
        HeadlessBurnLayout? burnLayout = null;
        HeadlessBurnLayout? combinedLayout = null;
        var burnHooks = SyntheticAttributionHooks(_ => true);
        burnHooks.LayoutObserved = layout => burnLayout = layout;
        var combinedHooks = SyntheticAttributionHooks(_ => true);
        combinedHooks.LayoutObserved = layout => combinedLayout = layout;
        var text = new HeadlessAttributionTextOptions(new byte[] { 1 }, 12);
        var burn = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 320, 200,
            HeadlessAttributionOutput.BurnIntoImage, text, burnHooks);
        var adjacent = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 320, 200,
            HeadlessAttributionOutput.AdjacentManifest, null);
        var combined = HeadlessAttributionRenderer.Prepare(snapshot.Attribution, 320, 200,
            HeadlessAttributionOutput.BurnIntoImage | HeadlessAttributionOutput.AdjacentManifest,
            text, combinedHooks);
        Assert.Null(burn.AdjacentManifest);
        Assert.Equal(adjacent.AdjacentManifest, combined.AdjacentManifest);
        Assert.Equal(burnLayout!.Lines.Select(static line => (line.Text, line.OriginX, line.BaselineY)),
            combinedLayout!.Lines.Select(static line => (line.Text, line.OriginX, line.BaselineY)));
        Assert.Equal((burnLayout.BoxLeft, burnLayout.BoxTop, burnLayout.BoxRightExclusive, burnLayout.BoxBottomExclusive),
            (combinedLayout.BoxLeft, combinedLayout.BoxTop, combinedLayout.BoxRightExclusive, combinedLayout.BoxBottomExclusive));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_A13_RealPngBurnDrawsEveryParagraphWithFixedColorsAndCombinedPixelParity()
    {
        var entries = new[]
        {
            new AttributionEntry("p1", "First credit",
            [
                new AttributionLink(AttributionLinkKind.Origin, "Origin", new Uri("https://a.test/")),
                new AttributionLink(AttributionLinkKind.License, "License", new Uri("https://a.test/license")),
            ]),
            new AttributionEntry("p2", "Second credit",
            [new AttributionLink(AttributionLinkKind.Provider, "Home", new Uri("https://b.test/"))]),
        };
        var snapshot = await SnapshotAsync(ContentWithAttribution(entries), 480, 260);
        var fontBytes = CreateDeterministicTestFont();
        using (var fontData = SKData.CreateCopy(fontBytes))
        using (var typeface = Assert.IsType<SKTypeface>(SKTypeface.FromData(fontData)))
            Assert.All("First creditOrigin: https://a.test/LicenseSecondHomeb".Distinct(), character =>
                Assert.NotEqual(0, typeface.GetGlyph(character)));
        var text = new HeadlessAttributionTextOptions(fontBytes, 14);
        HeadlessBurnLayout? burnLayout = null;
        HeadlessBurnLayout? combinedLayout = null;
        await using var burnRenderer = new HeadlessMapRenderer(null,
            new HeadlessAttributionTestHooks { LayoutObserved = value => burnLayout = value });
        await using var combinedRenderer = new HeadlessMapRenderer(null,
            new HeadlessAttributionTestHooks { LayoutObserved = value => combinedLayout = value });
        await using var adjacentRenderer = new HeadlessMapRenderer();
        var burn = await burnRenderer.RenderAsync(snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.BurnIntoImage, HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(10), text));
        var combined = await combinedRenderer.RenderAsync(snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.BurnIntoImage | HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10), text));
        var adjacent = await adjacentRenderer.RenderAsync(snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(10)));

        using var burnBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(burn.ImageBytes.ToArray()));
        using var combinedBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(combined.ImageBytes.ToArray()));
        using var adjacentBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(adjacent.ImageBytes.ToArray()));
        Assert.Equal(burnBitmap.Pixels, combinedBitmap.Pixels);
        Assert.Equal(HeadlessAttributionRenderer.CreateManifest(snapshot.Attribution), combined.AdjacentManifest);
        Assert.Null(burn.AdjacentManifest);
        Assert.NotNull(adjacent.AdjacentManifest);
        var layout = Assert.IsType<HeadlessBurnLayout>(burnLayout);
        Assert.Equal(layout.Lines.Select(static line => line.Text),
            Assert.IsType<HeadlessBurnLayout>(combinedLayout).Lines.Select(static line => line.Text));
        Assert.Equal(new[]
        {
            "First credit", "Origin: https://a.test/", "License: https://a.test/license",
            "Second credit", "Home: https://b.test/",
        }, layout.Lines.Select(static line => line.Text));

        var backgroundPixels = 0;
        var whiteGlyphPixels = 0;
        for (var y = layout.BoxTop; y < layout.BoxBottomExclusive; y++)
        for (var x = layout.BoxLeft; x < layout.BoxRightExclusive; x++)
        {
            var pixel = burnBitmap.GetPixel(x, y);
            if (pixel.Alpha == 0xB3 && pixel.Red == 0 && pixel.Green == 0 && pixel.Blue == 0)
                backgroundPixels++;
            if (pixel.Red > 220 && pixel.Green > 220 && pixel.Blue > 220 && pixel.Alpha > 0xB3)
                whiteGlyphPixels++;
        }
        Assert.True(backgroundPixels > 0);
        Assert.True(whiteGlyphPixels > 0);
        Assert.NotEqual(adjacentBitmap.Pixels, burnBitmap.Pixels);
        Assert.Equal(adjacentBitmap.GetPixel(0, 0), burnBitmap.GetPixel(0, 0));
        foreach (var line in layout.Lines)
        {
            var left = Math.Max(layout.BoxLeft, (int)MathF.Floor(line.OriginX + line.Bounds.Left));
            var right = Math.Min(layout.BoxRightExclusive, (int)MathF.Ceiling(line.OriginX + line.Bounds.Right));
            var top = Math.Max(layout.BoxTop, (int)MathF.Floor(line.BaselineY + line.Bounds.Top));
            var bottom = Math.Min(layout.BoxBottomExclusive, (int)MathF.Ceiling(line.BaselineY + line.Bounds.Bottom));
            Assert.Contains(true, Enumerable.Range(top, Math.Max(0, bottom - top)).SelectMany(y =>
                Enumerable.Range(left, Math.Max(0, right - left)).Select(x =>
                    burnBitmap.GetPixel(x, y) != adjacentBitmap.GetPixel(x, y))));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_PublicRendererDelegatesToCoreAndReturnsAtomicResultShape()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var renderer = new HeadlessMapRenderer(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(
                new HeadlessCoreRenderResult([1, 2, 3], 16, 16, snapshot.Revision,
                    snapshot.Attribution, true)),
        }, null);
        var options = new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.FirstMatchingFrame,
            TimeSpan.FromSeconds(5));
        var result = await renderer.RenderAsync(snapshot, options);
        Assert.Equal("image/png", result.MediaType);
        Assert.Equal((16, 16, snapshot.Revision, true),
            (result.Width, result.Height, result.Revision, result.IsComplete));
        Assert.Same(snapshot.Attribution, result.Attribution);
        Assert.Equal(HeadlessAttributionRenderer.CreateManifest(snapshot.Attribution), result.AdjacentManifest);
        Assert.True(MemoryMarshal.TryGetArray(result.ImageBytes, out var exposed));
        exposed.Array![exposed.Offset] = 9;
        Assert.Equal((byte)1, result.ImageBytes.Span[0]);
        Assert.Equal(typeof(HeadlessMapRendererCore), typeof(HeadlessMapRenderer)
            .GetField("_core", BindingFlags.NonPublic | BindingFlags.Instance)!.FieldType);
        await renderer.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot, options));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_PublicRendererUsesTheRealE1FrameSurfaceAndPngPath()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        await using var renderer = new HeadlessMapRenderer();
        var result = await renderer.RenderAsync(snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest,
            HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(10)));
        using var bitmap = SKBitmap.Decode(result.ImageBytes.ToArray());
        Assert.NotNull(bitmap);
        Assert.Equal((32, 24), (bitmap.Width, bitmap.Height));
        Assert.True(result.IsComplete);
        Assert.Equal(snapshot.Revision, result.Revision);
        Assert.Same(snapshot.Attribution, result.Attribution);
        Assert.NotNull(result.AdjacentManifest);
    }

    [Fact]
    public void A15_E2SourceContainsNoCliHttpAvaloniaOrSystemFontFallback()
    {
        var root = FindRepositoryRoot();
        var sources = Directory.GetFiles(Path.Combine(root, "src", "Mosaica.Hosting.Skia", "Headless"), "*.cs")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert.DoesNotContain(sources, static line => line.Contains("System.IO.File", StringComparison.Ordinal)
            || line.Contains("HttpClient", StringComparison.Ordinal)
            || line.Contains("Avalonia", StringComparison.Ordinal)
            || line.Contains("SKTypeface." + "Default", StringComparison.Ordinal)
            || line.Contains("SKTypeface." + "FromFamilyName", StringComparison.Ordinal));
        var testSource = File.ReadAllLines(Path.Combine(root, "tests", "Mosaica.Hosting.Skia.Tests",
            "HeadlessMapRendererCoreTests.cs"));
        Assert.DoesNotContain(testSource, static line =>
            line.Contains("SKTypeface." + "Default", StringComparison.Ordinal)
            || line.Contains("SKTypeface." + "FromFamilyName", StringComparison.Ordinal));
    }

    private static HeadlessCoreRenderResult Result(MapSnapshot snapshot) =>
        new([137, 80, 78, 71], 16, 16, snapshot.Revision, snapshot.Attribution, true);

    internal static async Task<MapSnapshot> SnapshotAsync(
        MapContent content,
        double width,
        double height,
        double deviceScale = 1,
        MapCamera? camera = null,
        IReadOnlyList<MapOverlay>? overlays = null)
    {
        await using var adapter = new SnapshotAdapter();
        await using var model = new MapModel(adapter,
            camera ?? new MapCamera(new LngLat(0, 0), 0), new MapViewport(width, height, deviceScale));
        model.SetContent(content);
        if (overlays is not null) model.ReplaceOverlays(overlays);
        await model.StartAsync();
        return model.Snapshot;
    }

    private static LngLat ScreenToLngLat(
        double x, double y, double width, double height, double deviceScale, MapCamera camera)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(width, height), deviceScale));
        return WebMercator.Unproject(new ScreenProjector(viewport).Unproject(new ScreenPoint(x, y)));
    }

    private static (double X, double Y) FindDominantRedPixel(ReadOnlyMemory<byte> imageBytes)
    {
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(imageBytes.ToArray()));
        double total = 0;
        double x = 0;
        double y = 0;
        for (var row = 0; row < bitmap.Height; row++)
        {
            for (var column = 0; column < bitmap.Width; column++)
            {
                var color = bitmap.GetPixel(column, row);
                if (color.Red < 200 || color.Green > 80 || color.Blue > 80 || color.Alpha == 0) continue;
                var weight = color.Alpha;
                total += weight;
                x += column * weight;
                y += row * weight;
            }
        }

        Assert.True(total > 0, "The marker did not produce a red pixel.");
        return (x / total, y / total);
    }

    private static MapContent Content(params string[] ids)
    {
        var sourcesJson = string.Join(',', ids.Select(static id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layersJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\",\"paint\":{{\"line-color\":\"#ff0000\",\"line-width\":4}}}}"));
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{{sourcesJson}}},\"layers\":[{layersJson}]}}"), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var payload = Tile();
        var sources = ids.Select(id => new Source(id, payload)).ToArray();
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()), runtime,
            Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private static MapContent ContentWithAttribution(IReadOnlyList<AttributionEntry> entries)
        => ContentWithSourceDeclaration(AttributionDeclaration.Declared(entries), AttributionPolicy.RequireResolved);

    private static MapContent ContentWithSourceDeclaration(
        AttributionDeclaration declaration,
        AttributionPolicy policy)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"a\",\"source-layer\":\"r\"}]}"),
            new StyleBaseLocation("base"));
        var declared = new AttributionDeclarationInput(
            AttributionInputKind.Caller, 0, declaration);
        var notRequired = new AttributionDeclarationInput(
            AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"));
        var source = new Source("a", Tile());
        var binding = MapSourceBinding.CreateCaller(source, context.Style, "a", "content-a",
            AttributionResourceOriginKind.Caller, [declared]);
        return new MapContent([binding], MapStyleBinding.Create(context.Style, [notRequired]),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(),
            policy);
    }

    private static HeadlessAttributionTestHooks SyntheticAttributionHooks(Func<int, bool> coverage) => new()
    {
        ValidateFont = static _ => true,
        HasGlyph = coverage,
        Metrics = new HeadlessFontMetrics(-10, 3, 14),
        Measure = static value =>
        {
            var width = value.EnumerateRunes().Count() * 5f;
            return new HeadlessTextMeasurement(width, new SKRect(-1, -11, width + 2, 4));
        },
        DrawOverride = static (_, _) => { },
    };

    private static AttributionResourceKey CreateResourceKey(
        AttributionResourceKind kind, string resourceId, string contentIdentity,
        AttributionResourceOriginKind originKind, Guid bindingId) =>
        (AttributionResourceKey)typeof(AttributionResourceKey)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([kind, resourceId, contentIdentity, originKind, bindingId]);

    private static AttributionIssue CreateIssue(
        AttributionIssueKind kind, AttributionResourceKey key, string message,
        IReadOnlyList<AttributionInputKind> inputKinds) =>
        (AttributionIssue)typeof(AttributionIssue)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([kind, key, message, inputKinds]);

    private static AttributionSnapshot CreateAttributionSnapshot(
        ulong revision,
        AttributionComplianceState complianceState,
        IReadOnlyList<AttributionEntry> entries,
        IReadOnlyList<AttributionIssue> issues,
        IReadOnlyList<AttributionResourceKey> coveredResources)
    {
        var resolution = (AttributionResolution)typeof(AttributionResolution)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([complianceState, entries, issues, coveredResources]);
        return (AttributionSnapshot)typeof(AttributionSnapshot)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([revision, resolution]);
    }

    private static MapSnapshot CloneSnapshot(
        MapSnapshot source,
        bool? isRunning = null,
        MapViewport? viewport = null,
        MapContent? content = null,
        bool replaceContent = false,
        AttributionSnapshot? attribution = null) =>
        (MapSnapshot)typeof(MapSnapshot)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([
                source.Revision,
                isRunning ?? source.IsRunning,
                source.Camera,
                viewport ?? source.Viewport,
                replaceContent ? content : source.Content,
                source.VisibleSourceIds,
                attribution ?? source.Attribution,
                HostingInputOriginParticipant.TryReadOrigin(source, out var origin) ? origin.InputSequence : null,
            ]);

    private static byte[] CreateDeterministicTestFont()
    {
        static void U16(List<byte> bytes, int value)
        {
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }
        static void S16(List<byte> bytes, int value) => U16(bytes, unchecked((ushort)value));
        static void U32(List<byte> bytes, uint value)
        {
            bytes.Add((byte)(value >> 24)); bytes.Add((byte)(value >> 16));
            bytes.Add((byte)(value >> 8)); bytes.Add((byte)value);
        }
        static byte[] Table(Action<List<byte>> write)
        {
            var bytes = new List<byte>();
            write(bytes);
            return bytes.ToArray();
        }
        static uint Checksum(byte[] bytes)
        {
            uint sum = 0;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                uint word = 0;
                for (var j = 0; j < 4; j++) word = (word << 8) | (i + j < bytes.Length ? bytes[i + j] : 0u);
                sum = unchecked(sum + word);
            }
            return sum;
        }

        var glyph = Table(bytes =>
        {
            S16(bytes, 1); S16(bytes, 0); S16(bytes, 0); S16(bytes, 500); S16(bytes, 700);
            U16(bytes, 3); U16(bytes, 0);
            bytes.AddRange([1, 1, 1, 1]);
            S16(bytes, 0); S16(bytes, 500); S16(bytes, 0); S16(bytes, -500);
            S16(bytes, 0); S16(bytes, 0); S16(bytes, 700); S16(bytes, 0);
        });
        var glyf = glyph.Concat(glyph).ToArray();
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["cmap"] = Table(bytes =>
            {
                U16(bytes, 0); U16(bytes, 1); U16(bytes, 3); U16(bytes, 1); U32(bytes, 12);
                U16(bytes, 4); U16(bytes, 222); U16(bytes, 0); U16(bytes, 4);
                U16(bytes, 4); U16(bytes, 1); U16(bytes, 0);
                U16(bytes, 126); U16(bytes, 0xffff); U16(bytes, 0);
                U16(bytes, 32); U16(bytes, 0xffff);
                S16(bytes, 0); S16(bytes, 1); U16(bytes, 4); U16(bytes, 0);
                for (var code = 32; code <= 126; code++) U16(bytes, 1);
            }),
            ["glyf"] = glyf,
            ["head"] = Table(bytes =>
            {
                U32(bytes, 0x00010000); U32(bytes, 0x00010000); U32(bytes, 0); U32(bytes, 0x5f0f3cf5);
                U16(bytes, 3); U16(bytes, 1000); U32(bytes, 0); U32(bytes, 0); U32(bytes, 0); U32(bytes, 0);
                S16(bytes, 0); S16(bytes, 0); S16(bytes, 500); S16(bytes, 700);
                U16(bytes, 0); U16(bytes, 8); S16(bytes, 2); S16(bytes, 0); S16(bytes, 0);
            }),
            ["hhea"] = Table(bytes =>
            {
                U32(bytes, 0x00010000); S16(bytes, 800); S16(bytes, -200); S16(bytes, 200);
                U16(bytes, 600); S16(bytes, 0); S16(bytes, 100); S16(bytes, 500);
                S16(bytes, 1); S16(bytes, 0); S16(bytes, 0);
                for (var i = 0; i < 5; i++) S16(bytes, 0);
                U16(bytes, 2);
            }),
            ["hmtx"] = Table(bytes => { U16(bytes, 600); S16(bytes, 0); U16(bytes, 600); S16(bytes, 0); }),
            ["loca"] = Table(bytes => { U16(bytes, 0); U16(bytes, glyph.Length / 2); U16(bytes, glyf.Length / 2); }),
            ["maxp"] = Table(bytes =>
            {
                U32(bytes, 0x00010000); U16(bytes, 2); U16(bytes, 4); U16(bytes, 1);
                for (var i = 0; i < 11; i++) U16(bytes, 0);
            }),
            ["name"] = Table(bytes =>
            {
                var name = Encoding.BigEndianUnicode.GetBytes("MosaicaTest");
                U16(bytes, 0); U16(bytes, 1); U16(bytes, 18);
                U16(bytes, 3); U16(bytes, 1); U16(bytes, 0x0409); U16(bytes, 1); U16(bytes, name.Length); U16(bytes, 0);
                bytes.AddRange(name);
            }),
            ["post"] = Table(bytes =>
            {
                U32(bytes, 0x00030000); U32(bytes, 0); S16(bytes, 0); S16(bytes, 0);
                U32(bytes, 0); U32(bytes, 0); U32(bytes, 0); U32(bytes, 0); U32(bytes, 0);
            }),
        };
        var font = new List<byte>();
        U32(font, 0x00010000); U16(font, tables.Count); U16(font, 128); U16(font, 3); U16(font, tables.Count * 16 - 128);
        var offset = 12 + tables.Count * 16;
        foreach (var pair in tables)
        {
            font.AddRange(Encoding.ASCII.GetBytes(pair.Key)); U32(font, Checksum(pair.Value));
            U32(font, (uint)offset); U32(font, (uint)pair.Value.Length);
            offset += (pair.Value.Length + 3) & ~3;
        }
        foreach (var pair in tables)
        {
            font.AddRange(pair.Value);
            while ((font.Count & 3) != 0) font.Add(0);
        }
        var result = font.ToArray();
        var headOffset = 12 + tables.Keys.ToList().IndexOf("head") * 16;
        var headTableOffset = (result[headOffset + 8] << 24) | (result[headOffset + 9] << 16)
            | (result[headOffset + 10] << 8) | result[headOffset + 11];
        var adjustment = unchecked(0xb1b0afbaU - Checksum(result));
        result[headTableOffset + 8] = (byte)(adjustment >> 24);
        result[headTableOffset + 9] = (byte)(adjustment >> 16);
        result[headTableOffset + 10] = (byte)(adjustment >> 8);
        result[headTableOffset + 11] = (byte)adjustment;
        return result;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Mosaica repository root was not found.");
    }

    private static MapContent Content(params IMvtTileSource[] sources)
    {
        var ids = sources.Select(static source => source.Descriptor.Id).ToArray();
        var sourcesJson = string.Join(',', ids.Select(static id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layersJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}"));
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{{sourcesJson}}},\"layers\":[{layersJson}]}}"), new StyleBaseLocation("base"));
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private static MapContent Content(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        IRuntimeDiagnosticSink diagnosticSink,
        params IMvtTileSource[] sources)
    {
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        var assets = context.Style.Glyphs is { } glyphs
            ? new[] { MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, glyphs, glyphs,
                AttributionResourceOriginKind.Caller, Inputs()) }
            : Array.Empty<MapAssetBinding>();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, resolver, diagnosticSink: diagnosticSink), assets,
            AttributionPolicy.RequireResolved);
    }

    private static StyleDocumentContext TwoSourceLabelContext(string placement)
    {
        var layout = placement == "point"
            ? "\"symbol-placement\":\"point\""
            : "\"symbol-placement\":\"line\",\"symbol-spacing\":250";
        var json = $"{{\"version\":8,\"glyphs\":\"opaque/{{fontstack}}/{{range}}.pbf\",\"sources\":{{\"a\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"b\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":["
            + $"{{\"id\":\"a-fill\",\"type\":\"fill\",\"source\":\"a\",\"source-layer\":\"land\"}},{{\"id\":\"a-{placement}\",\"type\":\"symbol\",\"source\":\"a\",\"source-layer\":\"land\",\"layout\":{{{layout},\"text-field\":\"A\",\"text-font\":[\"Test\"],\"text-size\":24}}}},"
            + $"{{\"id\":\"b-fill\",\"type\":\"fill\",\"source\":\"b\",\"source-layer\":\"land\"}},{{\"id\":\"b-{placement}\",\"type\":\"symbol\",\"source\":\"b\",\"source-layer\":\"land\",\"layout\":{{{layout},\"text-field\":\"B\",\"text-font\":[\"Test\"],\"text-size\":24}}}}]}}";
        return StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
    }

    private static IMvtTileSource MixedGeometrySource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("MixedGeometrySource", id);

    private static IMvtTileSource LineGeometrySource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("LineGeometrySource", id);

    private static IMvtTileSource NoDataSource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("NoDataSource", id);

    private static IStyleAssetResolver FoundGlyphResolver() =>
        (IStyleAssetResolver)CreateMultiSourceFixture("FoundGlyphResolver");

    private static IRuntimeDiagnosticSink DiagnosticSink() =>
        (IRuntimeDiagnosticSink)CreateMultiSourceFixture("Sink");

    private static object CreateMultiSourceFixture(string nestedType, params object[] arguments)
    {
        var type = typeof(MultiSourceMapSessionTests).GetNestedType(nestedType, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing D0 fixture {nestedType}.");
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                   binder: null, args: arguments, culture: null)
               ?? throw new InvalidOperationException($"Could not create D0 fixture {nestedType}.");
    }

    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];

    private static byte[] Tile()
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0); Varint(feature, 2);
        Tag(feature, 4, 2);
        var geometry = new List<byte>();
        foreach (var value in new uint[] { 9, 20, 512, 10, 984, 0 }) Varint(geometry, value);
        Bytes(feature, geometry.ToArray());
        var layer = new List<byte>();
        Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes("r"));
        Tag(layer, 2, 2); Bytes(layer, feature.ToArray());
        Tag(layer, 5, 0); Varint(layer, 512);
        Tag(layer, 15, 0); Varint(layer, 2);
        var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static void Tag(List<byte> output, int field, int wire) => Varint(output, (ulong)((field << 3) | wire));
    private static void Bytes(List<byte> output, byte[] value) { Varint(output, (ulong)value.Length); output.AddRange(value); }
    private static void Varint(List<byte> output, ulong value)
    {
        while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; }
        output.Add((byte)value);
    }

    private static async Task Eventually(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static void AssertQueueCounts(HeadlessMapRendererCore renderer, int expected)
    {
        Assert.Equal(expected, renderer.PhysicalQueuedNodeCountForTesting);
        Assert.Equal(expected, renderer.LivePendingCountForTesting);
        Assert.Equal(expected, renderer.QueuedCapacityCountForTesting);
        Assert.InRange(renderer.PhysicalQueuedNodeCountForTesting, 0, 64);
    }

    private static void AssertWakeState(
        HeadlessMapRendererCore renderer,
        bool expectedScheduled,
        int expectedSignalCount)
    {
        Assert.Equal(expectedScheduled, renderer.WorkerWakeScheduledForTesting);
        Assert.Equal(expectedSignalCount, renderer.WorkerSignalCountForTesting);
        Assert.InRange(renderer.WorkerSignalCountForTesting, 0, 1);
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Source(string id, byte[] payload) : IMvtTileSource, IAsyncDisposable
    {
        internal int DisposeCalls;
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, payload));
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingSource(string id) : IMvtTileSource
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
        }
        internal void Release() => _release.TrySetResult();
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
