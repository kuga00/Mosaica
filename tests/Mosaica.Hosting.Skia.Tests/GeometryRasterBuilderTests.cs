using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class GeometryRasterBuilderTests(ITestOutputHelper output)
{
    [Fact]
    public void NonObsoleteProbeMatchesAllPixelsAndRetainsCompleteCacheImage()
    {
        using var fixture = CreateFixture(1.75);
        using var originalCache = new GeometryRasterCache(fixture.Snapshot.Generation);
        using var probedCache = new GeometryRasterCache(fixture.Snapshot.Generation);
        using var original = new GeometryRasterBuilder(fixture.Renderer, originalCache).TryBuild(fixture.Snapshot)!;
        using var probed = new GeometryRasterBuilder(fixture.Renderer, probedCache)
            .TryBuild(fixture.Snapshot, isObsolete: () => false)!;
        using var originalPixels = SKBitmap.FromImage(original.Image);
        using var probedPixels = SKBitmap.FromImage(probed.Image);
        Assert.Equal(originalPixels.Pixels, probedPixels.Pixels);
        Assert.Contains(probedPixels.Pixels, p => p.Alpha is > 0 and < 255);
        Assert.True(probed.TryTransferToCache());
        using (var cached = probedCache.Borrow(fixture.Snapshot.CreateKey()))
        {
            Assert.NotNull(cached);
            using var cachedPixels = SKBitmap.FromImage(cached.Image);
            Assert.Equal(originalPixels.Pixels, cachedPixels.Pixels);
        }
        probedCache.Dispose(); original.Dispose();
        Assert.Equal(0, probedCache.Snapshot.AccountedBytes);
        Assert.Equal(0, originalCache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void ObsoleteAtSlicePinReleaseWithRealFaultStillReleasesSurfaceAndReservations()
    {
        using var fixture = CreateFixture(1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation);
        var obsolete = false;
        var releasedPins = 0;
        var releasedSurfaces = 0;
        var drawn = 0;
        var fault = new InvalidOperationException("draw pin release");
        using var faultLease = new PreparedTileLease<SkiaPreparedTile>(fixture.Prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(fixture.Prepared, () =>
            {
                releasedPins++;
                Assert.True(obsolete);
                throw fault;
            }), _ => { });
        var slices = fixture.Snapshot.Slices.ToArray();
        slices[0] = slices[0] with { Item = slices[0].Item with { Lease = faultLease } };
        var snapshot = CreateSnapshot(fixture.Snapshot.Generation, fixture.Snapshot.SubmissionRevision,
            fixture.Snapshot.StyleIdentity, fixture.Snapshot.SourceBindingIdentity,
            fixture.Viewport, fixture.Descriptor, slices);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceDisposer: surface => { surface.Dispose(); releasedSurfaces++; });
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => { drawn++; obsolete = true; };
        try
        {
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() =>
                builder.TryBuild(snapshot, isObsolete: () => obsolete)));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.Equal(1, drawn); Assert.Equal(1, releasedPins); Assert.Equal(1, releasedSurfaces);
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        Assert.Null(cache.Borrow(snapshot.CreateKey()));
    }

    [Fact]
    public void ObsoleteWithFrameCleanupFaultStillReleasesSurfaceAndBudget()
    {
        using var fixture = CreateFixture(1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation);
        using var native = SKSurface.Create(new SKImageInfo(fixture.Descriptor.PixelWidth,
            fixture.Descriptor.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        var fault = new InvalidOperationException("frame restore");
        var obsolete = false;
        var releases = 0;
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (_, _, _) => SkiaRenderSurface.ForTesting(
                new ThrowingRestoreAdapter(native.Canvas, fault),
                new SizeD(fixture.Descriptor.PixelWidth, fixture.Descriptor.PixelHeight), new PhysicalPoint(0, 0)),
            surfaceDisposer: surface => { surface.Dispose(); releases++; });
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => obsolete = true;
        try
        {
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() =>
                builder.TryBuild(fixture.Snapshot, isObsolete: () => obsolete)));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.Equal(1, releases);
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        cache.RetryPendingCleanups();
        Assert.Equal(1, releases);
    }

    [Fact]
    public void CleanupContinuesAndFirstRealFaultReplacesObsolescence()
    {
        var obsolete = new ObsoleteFrameRenderException();
        var first = new InvalidOperationException("first cleanup");
        var second = new InvalidOperationException("second cleanup");
        var primary = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(obsolete);
        var visited = new List<int>();
        FrameRenderObsolescence.Cleanup(ref primary, () => { visited.Add(1); throw first; });
        FrameRenderObsolescence.Cleanup(ref primary, () => { visited.Add(2); throw second; });
        FrameRenderObsolescence.Cleanup(ref primary, () => visited.Add(3));
        Assert.Equal(new[] { 1, 2, 3 }, visited);
        Assert.Same(first, primary!.SourceException);
    }

    [Fact]
    public void ObsoleteBeforeAllocationDoesNotBecomeBudgetMissOrAllocate()
    {
        using var fixture = CreateFixture(1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation);
        var allocations = 0;
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (_, _, _) => { allocations++; return null; });
        Assert.Throws<ObsoleteFrameRenderException>(() => builder.TryBuild(fixture.Snapshot, isObsolete: () => true));
        Assert.Equal(0, allocations);
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void ObsoleteAfterSnapshotDiscardsImageAndImageCleanupFaultWins()
    {
        using var fixture = CreateFixture(1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation);
        var obsolete = false;
        SKImage? partial = null;
        var imageDisposals = 0;
        var expected = new InvalidOperationException("image cleanup");
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            afterSnapshot: image => { partial = image; obsolete = true; },
            imageDisposer: image =>
            {
                image.Dispose();
                if (++imageDisposals == 1) throw expected;
            });
        Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
            builder.TryBuild(fixture.Snapshot, isObsolete: () => obsolete)));
        Assert.NotNull(partial);
        Assert.Equal(IntPtr.Zero, partial.Handle);
        Assert.Null(cache.Borrow(fixture.Snapshot.CreateKey()));
        Assert.True(cache.Snapshot.AccountedBytes > 0);
        cache.RetryPendingCleanups();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObsoleteBetweenSlicesStopsBeforeNextSliceAndReleasesReservations(bool cleanupFault)
    {
        using var fixture = CreateFixture(1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation);
        var layers = new List<string>();
        var obsolete = false;
        var snapshots = 0;
        var released = 0;
        var expectedFault = new InvalidOperationException("surface cleanup after dispose");
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            snapshotter: surface => { snapshots++; return surface.OwnedSurface!.Snapshot(); },
            surfaceDisposer: surface =>
            {
                surface.Dispose();
                released++;
                if (cleanupFault && released == 1) throw expectedFault;
            });
        SkiaTileRenderer.LayerDrawObserverForTesting = layer => { layers.Add(layer); obsolete = true; };
        try
        {
            if (cleanupFault)
                Assert.Same(expectedFault, Assert.Throws<InvalidOperationException>(() =>
                    builder.TryBuild(fixture.Snapshot, isObsolete: () => obsolete)));
            else
                Assert.Throws<ObsoleteFrameRenderException>(() =>
                    builder.TryBuild(fixture.Snapshot, isObsolete: () => obsolete));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.Equal(new[] { "land" }, layers);
        Assert.Equal(0, snapshots);
        Assert.Equal(1, released);
        Assert.Null(cache.Borrow(fixture.Snapshot.CreateKey()));
        if (cleanupFault)
        {
            Assert.True(cache.Snapshot.AccountedBytes > 0);
            // Failed surface cleanup retains its reservation until the existing retry.
            cache.Dispose();
        }
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public void BuildCreatesIndependentSrgbRasterAndCompositesLikeCanonicalDirectDraw(double deviceScale)
    {
        using var fixture = CreateFixture(deviceScale);
        var expectedBytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        var allocationObserved = false;
        var snapshotObserved = false;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: expectedBytes * 2);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (width, height, colorSpace) =>
            {
                Assert.Equal((0, 0, 2, expectedBytes * 2), cache.Snapshot);
                allocationObserved = true;
                return SkiaRenderSurface.TryCreateOwnedRaster(width, height, colorSpace);
            },
            afterSnapshot: image =>
            {
                Assert.Equal((0, 0, 2, expectedBytes * 2), cache.Snapshot);
                Assert.True(image.Info.ColorSpace?.IsSrgb);
                snapshotObserved = true;
            });

        var drawnLayers = new List<string>();
        SkiaTileRenderer.LayerDrawObserverForTesting = drawnLayers.Add;
        GeometryRasterBuilder.GeometryRasterBuildResult? result;
        try { result = builder.TryBuild(fixture.Snapshot); }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.NotNull(result);
        using (result)
        {
            Assert.True(allocationObserved);
            Assert.True(snapshotObserved);
            Assert.Equal(expectedBytes, cache.Snapshot.AccountedBytes);
            Assert.Equal(new[] { 0, 1 }, fixture.Snapshot.Slices.Select(static slice => slice.Item.DocumentLayerIndex));
            Assert.Equal(new[] { "land", "roads" }, drawnLayers);
            Assert.Equal(fixture.Snapshot.Slices.Count, result!.Key.SliceCount);
            for (var index = 0; index < fixture.Snapshot.Slices.Count; index++)
            {
                var slice = fixture.Snapshot.Slices[index];
                Assert.Equal(slice.Item.Key, result.Key.GetSlice(index).PreparedKey);
                Assert.Equal(slice.Item.DocumentLayerIndex, result.Key.GetSlice(index).DocumentLayerIndex);
                Assert.Equal(slice.Item.Placement, result.Key.GetSlice(index).Placement);
                Assert.Equal(slice.OriginX, result.Key.GetSlice(index).OriginX);
                Assert.Equal(slice.OriginY, result.Key.GetSlice(index).OriginY);
            }

            var generatedImage = result.Image;
            Assert.Equal(fixture.Descriptor.PixelWidth, generatedImage.Width);
            Assert.Equal(fixture.Descriptor.PixelHeight, generatedImage.Height);
            using (var pixels = generatedImage.PeekPixels())
            {
                Assert.NotNull(pixels);
                Assert.Equal(0, pixels!.GetPixelAlpha(0, 0));
            }

            using var parityColorSpace = SKColorSpace.CreateSrgb();
            var directPixels = RenderDirect(fixture, parityColorSpace);
            var compositedPixels = RenderComposite(fixture, generatedImage, parityColorSpace);
            var parity = ComparePixels(directPixels, compositedPixels);
            output.WriteLine($"profile=sRGB scale={deviceScale:R} differingPixels={parity.DifferingPixels} maxChannelDifference={parity.MaximumChannelDifference} totalChannelDifference={parity.TotalChannelDifference}");
            Assert.True(parity.MaximumChannelDifference <= 1,
                $"sRGB SrcOver nearest composition exceeded the fixed one-LSB channel gate: {parity}");

            Assert.True(generatedImage.Info.ColorSpace?.IsSrgb);
            var unspecifiedParity = ComparePixels(
                RenderDirect(fixture, colorSpace: null),
                RenderComposite(fixture, generatedImage, colorSpace: null));
            output.WriteLine($"source=sRGB target=unspecified scale={deviceScale:R} differingPixels={unspecifiedParity.DifferingPixels} maxChannelDifference={unspecifiedParity.MaximumChannelDifference} totalChannelDifference={unspecifiedParity.TotalChannelDifference}");
            // The generated source remains sRGB; only the destination is profile-unspecified.
            // Permit one quantization LSB at the intermediate raster/composite byte boundary,
            // while keeping the same fixed <=1 gate used by the declared-sRGB comparison.
            Assert.True(unspecifiedParity.MaximumChannelDifference <= 1,
                $"sRGB-source/unspecified-target SrcOver nearest composition exceeded the fixed one-LSB channel gate: {unspecifiedParity}");

            Assert.Null(cache.Borrow(result.Key));
            Assert.True(result.TryTransferToCache());
            Assert.Equal(expectedBytes, cache.Snapshot.AccountedBytes);
            Assert.Throws<ObjectDisposedException>(() => _ = result.Image);
            using var cached = cache.Borrow(result.Key);
            Assert.NotNull(cached);
            Assert.Same(generatedImage, cached!.Image);
        }
    }

    [Fact]
    public void BuilderReservesTwoBuffersBeforeAllocationAndBudgetRefusalDoesNotDrawOrAllocate()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        var drawCount = 0;
        var allocationCount = 0;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2 - 1);
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        try
        {
            var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
                surfaceFactory: (_, _, _) => { allocationCount++; return null; });
            Assert.Null(builder.TryBuild(fixture.Snapshot));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal(0, allocationCount);
        Assert.Equal(0, drawCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void RasterAllocationMissAndEmptySnapshotAreSafeNoOps()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var drawCount = 0;
        var empty = new GeometryRasterBuildSnapshot(
            fixture.Snapshot.Generation,
            fixture.Snapshot.SubmissionRevision,
            fixture.Snapshot.StyleIdentity,
            fixture.Snapshot.SourceBindingIdentity,
            fixture.Snapshot.Viewport,
            fixture.Snapshot.Descriptor,
            Array.Empty<GeometryRasterBuildSlice>());
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var allocations = 0;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        try
        {
            var emptyBuilder = new GeometryRasterBuilder(fixture.Renderer, cache,
                surfaceFactory: (_, _, _) => { allocations++; return null; });
            Assert.Null(emptyBuilder.TryBuild(empty));
            Assert.Equal(0, allocations);

            var allocationMiss = new GeometryRasterBuilder(fixture.Renderer, cache,
                surfaceFactory: (_, _, _) => { allocations++; return null; });
            Assert.Null(allocationMiss.TryBuild(fixture.Snapshot));

            var allocationThrow = new GeometryRasterBuilder(fixture.Renderer, cache,
                surfaceFactory: (_, _, _) => { allocations++; throw new InvalidOperationException("synthetic raster allocation failure"); });
            Assert.Null(allocationThrow.TryBuild(fixture.Snapshot));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal(2, allocations);
        Assert.Equal(0, drawCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void ValidZeroAxisAndFullPaddingSnapshotsAreValidatedNoOpsWithoutAdmissionOrDrawing()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var draws = 0;
        var allocations = 0;
        GeometryRasterBuildSnapshot Snapshot(ViewportSnapshot viewport, GeometryRasterDescriptor descriptor) =>
            new(fixture.Snapshot.Generation, fixture.Snapshot.SubmissionRevision, fixture.Snapshot.StyleIdentity,
                fixture.Snapshot.SourceBindingIdentity, viewport, descriptor, fixture.Snapshot.Slices);

        var zeroWidthMetrics = new ViewportMetrics(new SizeD(0, 44), 1);
        var zeroWidthViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero), zeroWidthMetrics);
        var zeroWidth = Snapshot(zeroWidthViewport,
            new GeometryRasterDescriptor(0, 44, 0, 0, false, SKColorType.Rgba8888, SKAlphaType.Premul, "sRGB"));

        var zeroHeightMetrics = new ViewportMetrics(new SizeD(52, 0), 1);
        var zeroHeightViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero), zeroHeightMetrics);
        var zeroHeight = Snapshot(zeroHeightViewport,
            new GeometryRasterDescriptor(52, 0, 0, 0, false, SKColorType.Rgba8888, SKAlphaType.Premul, "sRGB"));

        var fullyPaddedViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(52, 0, 0, 0)), fixture.Viewport.Metrics);
        var fullyPadded = Snapshot(fullyPaddedViewport, fixture.Descriptor);

        SkiaTileRenderer.LayerDrawObserverForTesting = _ => draws++;
        try
        {
            var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
                surfaceFactory: (_, _, _) => { allocations++; return null; });
            Assert.Null(builder.TryBuild(zeroWidth));
            Assert.Null(builder.TryBuild(zeroHeight));
            Assert.Null(builder.TryBuild(fullyPadded));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal(0, allocations);
        Assert.Equal(0, draws);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void InvalidPaddingOverflowAndNegativeSizeAreRejectedSeparatelyFromValidNoOps()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var invalidViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(53, 0, 0, 0)), fixture.Viewport.Metrics);
        var invalid = new GeometryRasterBuildSnapshot(
            fixture.Snapshot.Generation, fixture.Snapshot.SubmissionRevision, fixture.Snapshot.StyleIdentity,
            fixture.Snapshot.SourceBindingIdentity, invalidViewport, fixture.Descriptor, fixture.Snapshot.Slices);
        var allocations = 0;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (_, _, _) => { allocations++; return null; });

        Assert.Throws<ArgumentException>(() => builder.TryBuild(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeD(-1, 44));
        Assert.Equal(0, allocations);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void BuildResultShapePreventsArbitraryCacheIdentityReservationAndImageBinding()
    {
        var resultType = typeof(GeometryRasterBuilder).GetNestedType(
            "GeometryRasterBuildResult", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(resultType);
        Assert.Same(typeof(GeometryRasterBuilder), resultType!.DeclaringType);
        Assert.NotEmpty(resultType.GetConstructors(System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
        Assert.All(resultType.GetConstructors(System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic),
            static constructor => Assert.True(constructor.IsPrivate));
        var transfer = resultType.GetMethod("TryTransferToCache", System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(transfer);
        Assert.Empty(transfer!.GetParameters());
        var factory = resultType.GetMethod("CreateFromBuilder", System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(factory);
        Assert.Equal(new[] { typeof(GeometryRasterBuilder), typeof(object) },
            factory!.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.DoesNotContain(factory.GetParameters(), static parameter =>
            parameter.ParameterType == typeof(GeometryRasterCache)
            || parameter.ParameterType == typeof(GeometryRasterKey)
            || parameter.ParameterType == typeof(SKImage));

        using var fixture = CreateFixture(deviceScale: 1);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache);
        var invalidPermit = Assert.Throws<System.Reflection.TargetInvocationException>(
            () => factory!.Invoke(null, [builder, new object()]));
        Assert.IsType<InvalidOperationException>(invalidPermit.InnerException);

        var result = builder.TryBuild(fixture.Snapshot);
        Assert.NotNull(result);
        using (result)
        {
            Assert.True(result!.TryTransferToCache());
            using var cached = cache.Borrow(result.Key);
            Assert.NotNull(cached);
            using var cachedAgain = cache.Borrow(result.Key);
            Assert.NotNull(cachedAgain);
            Assert.Same(cached!.Image, cachedAgain!.Image);
        }
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("content")]
    [InlineData("layer")]
    [InlineData("order")]
    public void BuilderPublishAndBorrowRejectSameSizeRasterWhenAnyIdentityDimensionChanges(string dimension)
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 3);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache);
        using var first = builder.TryBuild(fixture.Snapshot);
        Assert.NotNull(first);
        var firstKey = first!.Key;
        var firstImage = first.Image;
        Assert.True(first.TryTransferToCache());
        using var firstLease = cache.Borrow(firstKey);
        Assert.NotNull(firstLease);
        Assert.Same(firstImage, firstLease!.Image);

        var secondSnapshot = CreateIdentityVariant(fixture, dimension, out var variantPrepared, out var variantLeases);
        try
        {
            using var second = builder.TryBuild(secondSnapshot);
            Assert.NotNull(second);
            var secondKey = second!.Key;
            Assert.False(firstKey.CanReuseWith(secondKey));
            Assert.Null(cache.Borrow(secondKey));
            Assert.True(second.TryTransferToCache());
            Assert.Null(cache.Borrow(firstKey));
            using var secondLease = cache.Borrow(secondKey);
            Assert.NotNull(secondLease);
            Assert.NotSame(firstLease.Image, secondLease!.Image);
            Assert.Same(firstImage, firstLease.Image);
            Assert.Equal(2 * bytes, cache.Snapshot.AccountedBytes);
        }
        finally
        {
            foreach (var lease in variantLeases) lease.Dispose();
            variantPrepared?.Dispose();
        }
    }

    [Fact]
    public void OffscreenBeginFrameFailureFaultsBeforeGeometryAndReturnsBothReservations()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var invalidViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, new Insets(53, 0, 0, 0)),
            fixture.Viewport.Metrics);
        var invalid = new GeometryRasterBuildSnapshot(
            fixture.Snapshot.Generation,
            fixture.Snapshot.SubmissionRevision,
            fixture.Snapshot.StyleIdentity,
            fixture.Snapshot.SourceBindingIdentity,
            invalidViewport,
            fixture.Descriptor,
            fixture.Snapshot.Slices);
        var drawCount = 0;
        using var cache = new GeometryRasterCache(invalid.Generation, maximumBytes: 1_000_000);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache);
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        try
        {
            Assert.Throws<ArgumentException>(() => builder.TryBuild(invalid));
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.Equal(0, drawCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void SnapshotFailureIsPrimaryAndDoesNotRetryCanonicalSlices()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var failure = new InvalidOperationException("synthetic snapshot failure");
        var drawCount = 0;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            snapshotter: _ => throw failure);
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => builder.TryBuild(fixture.Snapshot));
            Assert.Same(failure, thrown);
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.Equal(2, drawCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void GenerationRejectionDisposesUnpublishedImageAndReturnsBothReservationsOnce()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var disposed = new List<SKImage>();
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2,
            disposedObserver: disposed.Add);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache);
        var result = builder.TryBuild(fixture.Snapshot);
        Assert.NotNull(result);
        var image = result!.Image;
        Assert.Equal(bytes, cache.Snapshot.AccountedBytes);

        cache.AdvanceGeneration(fixture.Snapshot.Generation + 1);
        Assert.False(result.TryTransferToCache());
        result.Dispose();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        Assert.Same(image, Assert.Single(disposed));
    }

    [Fact]
    public void DisposingUnpublishedBuildResultReturnsItsReservationAndClosesImageAccessOnce()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var result = new GeometryRasterBuilder(fixture.Renderer, cache).TryBuild(fixture.Snapshot);
        Assert.NotNull(result);
        _ = result!.Image;
        Assert.Equal(bytes, cache.Snapshot.AccountedBytes);
        Assert.Equal(1, cache.Snapshot.ReservationCount);

        result.Dispose();
        result.Dispose();

        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
        Assert.Throws<ObjectDisposedException>(() => _ = result.Image);
        Assert.Throws<InvalidOperationException>(() => result.TryTransferToCache());
    }

    [Fact]
    public void CompositionFailureRemainsVisibleAndDoesNotLeakOrRetryTheGeneratedImage()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var builtLayers = new List<string>();
        SkiaTileRenderer.LayerDrawObserverForTesting = builtLayers.Add;
        GeometryRasterBuilder.GeometryRasterBuildResult? result;
        try { result = new GeometryRasterBuilder(fixture.Renderer, cache).TryBuild(fixture.Snapshot); }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }
        Assert.NotNull(result);
        Assert.Equal(new[] { "land", "roads" }, builtLayers);
        Assert.Equal(bytes, cache.Snapshot.AccountedBytes);

        using (var resultHandle = result!)
        {
            var compositionFailure = new InvalidOperationException("synthetic image composition failure");
            using var native = SKSurface.Create(new SKImageInfo(fixture.Descriptor.PixelWidth, fixture.Descriptor.PixelHeight))!;
            using var surface = SkiaRenderSurface.ForTesting(
                new ThrowingImageAdapter(native.Canvas, compositionFailure),
                new SizeD(fixture.Descriptor.PixelWidth, fixture.Descriptor.PixelHeight),
                new PhysicalPoint(0, 0));
            using var frame = fixture.Renderer.BeginFrame(surface, fixture.Viewport);
            using var paint = new SKPaint { BlendMode = SKBlendMode.SrcOver, IsAntialias = false };
            var image = resultHandle.Image;
            var source = new SKRect(0, 0, image.Width, image.Height);
            var destination = new SKRect(0, 0, image.Width, image.Height);
            var thrown = Assert.Throws<InvalidOperationException>(() => surface.Adapter.DrawImage(
                image, source, destination,
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), paint));
            Assert.Same(compositionFailure, thrown);
        }

        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
        Assert.Equal(new[] { "land", "roads" }, builtLayers);
    }

    [Fact]
    public void LeaseKeyMismatchIsRejectedBeforeRasterAllocationOrDrawing()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var original = fixture.Snapshot.Slices[0];
        var mismatchedKey = original.Item.Key with
        {
            Prepared = original.Item.Key.Prepared with { StyleRevision = original.Item.Key.Prepared.StyleRevision + 1 },
        };
        var slices = fixture.Snapshot.Slices.ToArray();
        slices[0] = original with { Item = original.Item with { Key = mismatchedKey } };
        var mismatch = new GeometryRasterBuildSnapshot(
            fixture.Snapshot.Generation,
            fixture.Snapshot.SubmissionRevision,
            fixture.Snapshot.StyleIdentity,
            fixture.Snapshot.SourceBindingIdentity,
            fixture.Snapshot.Viewport,
            fixture.Snapshot.Descriptor,
            slices);
        var allocationCount = 0;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (_, _, _) => { allocationCount++; return null; });

        var error = Assert.Throws<ArgumentException>(() => builder.TryBuild(mismatch));
        Assert.Contains("prepared tile", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, allocationCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void GeometryFailureIsNotRetriedAndPrimaryExceptionSurvivesRestoreFailure()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var primary = new InvalidOperationException("synthetic geometry failure");
        var cleanup = new InvalidOperationException("synthetic restore failure");
        var drawCount = 0;
        var allocationCount = 0;
        var imageInfo = new SKImageInfo(fixture.Descriptor.PixelWidth, fixture.Descriptor.PixelHeight,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using var nativeSurface = SKSurface.Create(imageInfo)!;
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: 1_000_000);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (_, _, _) =>
            {
                allocationCount++;
                return SkiaRenderSurface.ForTesting(new ThrowingRestoreAdapter(nativeSurface.Canvas, cleanup),
                    new SizeD(fixture.Descriptor.PixelWidth, fixture.Descriptor.PixelHeight), new PhysicalPoint(0, 0));
            });
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => { drawCount++; throw primary; };
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => builder.TryBuild(fixture.Snapshot));
            Assert.Same(primary, thrown);
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal(1, allocationCount);
        Assert.Equal(1, drawCount);
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);
        Assert.Equal(1, cache.PendingCleanupCount);
        cache.RetryPendingCleanups();
        Assert.Equal(0, cache.PendingCleanupCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void SurfaceCleanupFailurePreservesPrimaryAndRetainsBudgetedOwnerForRetry()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var primary = new InvalidOperationException("primary geometry failure");
        var cleanupFailure = new InvalidOperationException("first surface cleanup failure");
        var surfaceDisposeCalls = 0;
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceDisposer: surface =>
            {
                if (Interlocked.Increment(ref surfaceDisposeCalls) == 1) throw cleanupFailure;
                surface.Dispose();
            });
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => throw primary;
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => builder.TryBuild(fixture.Snapshot));
            Assert.Same(primary, thrown);
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);
        Assert.Equal(1, cache.PendingCleanupCount);
        cache.RetryPendingCleanups();
        Assert.Equal(2, surfaceDisposeCalls);
        Assert.Equal(0, cache.PendingCleanupCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void BeginFrameNoOpStillThrowsSurfaceCleanupFailureAndRetainsChargeForRetry()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var cleanupFailure = new InvalidOperationException("surface cleanup failed after no-op frame");
        var surfaceDisposeCalls = 0;
        var allocationCount = 0;
        var drawCount = 0;
        var snapshotCount = 0;
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        var noOpViewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero),
            new ViewportMetrics(new SizeD(0, 44), deviceScale: 1));
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            surfaceFactory: (width, height, colorSpace) =>
            {
                allocationCount++;
                return SkiaRenderSurface.TryCreateOwnedRaster(width, height, colorSpace);
            },
            snapshotter: surface =>
            {
                snapshotCount++;
                return surface.OwnedSurface!.Snapshot();
            },
            surfaceDisposer: surface =>
            {
                if (Interlocked.Increment(ref surfaceDisposeCalls) == 1) throw cleanupFailure;
                surface.Dispose();
            },
            beginFrame: (surface, _) => fixture.Renderer.BeginFrame(surface, noOpViewport));

        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        try
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => builder.TryBuild(fixture.Snapshot));
            Assert.Same(cleanupFailure, thrown);
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        Assert.Equal(1, allocationCount);
        Assert.Equal(0, drawCount);
        Assert.Equal(0, snapshotCount);
        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);
        Assert.Equal(1, cache.PendingCleanupCount);

        cache.RetryPendingCleanups();

        Assert.Equal(2, surfaceDisposeCalls);
        Assert.Equal(0, cache.PendingCleanupCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void ImageCleanupFailureDoesNotReplacePrimaryAndRemainsRecoverable()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var primary = new InvalidOperationException("primary post-snapshot failure");
        var cleanupFailure = new InvalidOperationException("first image cleanup failure");
        var imageDisposeCalls = 0;
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var builder = new GeometryRasterBuilder(fixture.Renderer, cache,
            imageDisposer: image =>
            {
                if (Interlocked.Increment(ref imageDisposeCalls) == 1) throw cleanupFailure;
                image.Dispose();
            },
            afterSnapshot: _ => throw primary);
        var thrown = Assert.Throws<InvalidOperationException>(() => builder.TryBuild(fixture.Snapshot));
        Assert.Same(primary, thrown);
        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);
        Assert.Equal(1, cache.PendingCleanupCount);

        cache.RetryPendingCleanups();
        Assert.Equal(2, imageDisposeCalls);
        Assert.Equal(0, cache.PendingCleanupCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void BuildResultRetainsImageAndReservationWhenItsCleanupThrows()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var cleanupFailure = new InvalidOperationException("first result cleanup failure");
        var imageDisposeCalls = 0;
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2);
        var result = new GeometryRasterBuilder(fixture.Renderer, cache,
            imageDisposer: image =>
            {
                if (Interlocked.Increment(ref imageDisposeCalls) == 1) throw cleanupFailure;
                image.Dispose();
            }).TryBuild(fixture.Snapshot);
        Assert.NotNull(result);
        var image = result!.Image;
        var thrown = Assert.Throws<InvalidOperationException>(result.Dispose);
        Assert.Same(cleanupFailure, thrown);
        Assert.Same(image, result.Image);
        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);

        result.Dispose();
        Assert.Equal(2, imageDisposeCalls);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
        Assert.Throws<ObjectDisposedException>(() => _ = result.Image);
    }

    [Fact]
    public void PublishCleanupFailureLeavesImageAndReservationOwnedByBuildResult()
    {
        using var fixture = CreateFixture(deviceScale: 1);
        var cleanupFailure = new InvalidOperationException("synthetic unpublished image cleanup failure");
        var failDisposal = true;
        var bytes = checked((long)fixture.Descriptor.PixelWidth * fixture.Descriptor.PixelHeight * 4);
        using var cache = new GeometryRasterCache(fixture.Snapshot.Generation, maximumBytes: bytes * 2,
            unpublishedImageDisposer: image =>
            {
                if (failDisposal)
                {
                    failDisposal = false;
                    throw cleanupFailure;
                }
                image.Dispose();
            });
        var result = new GeometryRasterBuilder(fixture.Renderer, cache).TryBuild(fixture.Snapshot);
        Assert.NotNull(result);
        var image = result!.Image;
        cache.AdvanceGeneration(fixture.Snapshot.Generation + 1);

        var thrown = Assert.Throws<InvalidOperationException>(() => { result.TryTransferToCache(); });
        Assert.Same(cleanupFailure, thrown);
        Assert.Same(image, result.Image);
        Assert.Equal((0, 0, 1, bytes), cache.Snapshot);

        result.Dispose();
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    private static GeometryRasterBuildSnapshot CreateSnapshot(
        long generation,
        long submission,
        object styleIdentity,
        GeometryRasterSourceBindingIdentity bindingIdentity,
        ViewportSnapshot viewport,
        GeometryRasterDescriptor descriptor,
        IReadOnlyList<GeometryRasterBuildSlice> slices) =>
        new(generation, submission, styleIdentity, bindingIdentity, viewport, descriptor, slices);

    private static GeometryRasterBuildSnapshot CreateIdentityVariant(
        Fixture fixture,
        string dimension,
        out SkiaPreparedTile? ownedPrepared,
        out PreparedTileLease<SkiaPreparedTile>[] ownedLeases)
    {
        ownedPrepared = null;
        var createdLeases = new List<PreparedTileLease<SkiaPreparedTile>>();
        ownedLeases = Array.Empty<PreparedTileLease<SkiaPreparedTile>>();
        var viewport = fixture.Viewport;
        var slices = fixture.Snapshot.Slices.ToArray();
        switch (dimension)
        {
            case "camera":
                viewport = new ViewportSnapshot(
                    new CameraState(new WorldXY(1, 0), fixture.Viewport.Camera.Zoom,
                        fixture.Viewport.Camera.BearingDegrees, fixture.Viewport.Camera.PaddingLogical),
                    fixture.Viewport.Metrics);
                break;
            case "content":
                var changedKey = fixture.Prepared.Key with { ContentRevision = new TileContentRevision(1) };
                var clonedDrawables = new List<SkiaPreparedDrawable>();
                foreach (var drawable in fixture.Prepared.TypedDrawables)
                {
                    var clonedBatches = new List<SkiaExtentBatch>();
                    foreach (var batch in drawable.Batches)
                    {
                        var clonedFeatures = batch.Features.Select(static feature => new SkiaPreparedFeature(
                            feature.Kind,
                            Array.AsReadOnly(feature.Paths.Select(static path => new SKPath(path)).ToArray()),
                            feature.Paint,
                            feature.Outline)).ToArray();
                        clonedBatches.Add(new SkiaExtentBatch(batch.Extent, Array.AsReadOnly(clonedFeatures)));
                    }
                    clonedDrawables.Add(new SkiaPreparedDrawable(drawable.Layer, Array.AsReadOnly(clonedBatches.ToArray())));
                }
                var createdPrepared = new SkiaPreparedTile(changedKey, Array.AsReadOnly(clonedDrawables.ToArray()));
                ownedPrepared = createdPrepared;
                var changedCompositeKey = new CompositePreparedTileKey(slices[0].Item.Key.Source, changedKey);
                for (var index = 0; index < slices.Length; index++)
                {
                    var lease = new PreparedTileLease<SkiaPreparedTile>(
                        changedKey,
                        _ => new LeaseDrawPin<SkiaPreparedTile>(createdPrepared, static () => { }),
                        static _ => { });
                    createdLeases.Add(lease);
                    slices[index] = slices[index] with
                    {
                        Item = slices[index].Item with { Key = changedCompositeKey, Lease = lease },
                    };
                }
                ownedLeases = createdLeases.ToArray();
                break;
            case "layer":
                if (slices.Length >= 2)
                {
                    var first = slices[0];
                    slices[0] = first with { Item = first.Item with { DocumentLayerIndex = slices[1].Item.DocumentLayerIndex } };
                    var second = slices[1];
                    slices[1] = second with { Item = second.Item with { DocumentLayerIndex = first.Item.DocumentLayerIndex } };
                }
                break;
            case "order":
                Array.Reverse(slices);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(dimension));
        }

        return CreateSnapshot(
            fixture.Snapshot.Generation,
            fixture.Snapshot.SubmissionRevision,
            fixture.Snapshot.StyleIdentity,
            fixture.Snapshot.SourceBindingIdentity,
            viewport,
            fixture.Snapshot.Descriptor,
            slices);
    }

    private static Fixture CreateFixture(double deviceScale)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[
               {"id":"land","type":"fill","source":"s","source-layer":"land",
                "paint":{"fill-color":"#2d934b","fill-opacity":0.62}},
               {"id":"roads","type":"line","source":"s","source-layer":"roads",
                "paint":{"line-color":"#d52b37","line-width":3,"line-opacity":0.76}}
             ]}
            """);
        var tile = new TileId(0, 0, 0);
        var renderer = new SkiaTileRenderer();
        var fillPaint = style.Layers[0].Fill!;
        var fillPath = new SKPath();
        fillPath.AddRect(new SKRect(240, 240, 360, 360));
        var fillFeature = new SkiaPreparedFeature(
            MvtGeometryKind.Polygon,
            [fillPath],
            new SkiaPaintDescriptor(fillPaint.Color, fillPaint.Opacity),
            null);
        var linePaint = style.Layers[1].Line!;
        var linePath = new SKPath();
        linePath.MoveTo(200, 260);
        linePath.LineTo(460, 260);
        linePath.MoveTo(200, 300);
        linePath.LineTo(460, 300);
        var lineFeature = new SkiaPreparedFeature(
            MvtGeometryKind.LineString,
            [linePath],
            new SkiaPaintDescriptor(linePaint.Color, linePaint.Opacity, linePaint.Width),
            null);
        var fillDrawable = new SkiaPreparedDrawable(style.Layers[0], [new SkiaExtentBatch(512, [fillFeature])]);
        var lineDrawable = new SkiaPreparedDrawable(style.Layers[1], [new SkiaExtentBatch(512, [lineFeature])]);
        var prepared = new SkiaPreparedTile(
            new PreparedTileKey("s", tile, default, style.Revision, RenderBackendKind.Skia),
            [fillDrawable, lineDrawable]);
        var source = new CompositeSourceIdentity(Guid.Parse("55555555-5555-5555-5555-555555555555"), "s");
        var compositeKey = new CompositePreparedTileKey(source, prepared.Key);
        PreparedTileLease<SkiaPreparedTile> NewLease() => new(
            prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }),
            static _ => { });

        var mutableSlices = new List<GeometryRasterBuildSlice>
        {
            new(new SourceLayerFrameItem<SkiaPreparedTile>(compositeKey, 0, new TilePlacement(tile, 0), NewLease()), 1.25, 2.5),
            new(new SourceLayerFrameItem<SkiaPreparedTile>(compositeKey, 1, new TilePlacement(tile, 0), NewLease()), 1.25, 2.5),
        };
        var bindingIdentity = new GeometryRasterSourceBindingIdentity([source]);
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(3, 2, 1, 1)),
            new ViewportMetrics(new SizeD(52, 44), deviceScale));
        var width = checked((int)Math.Ceiling(viewport.Metrics.PhysicalSize.Width));
        var height = checked((int)Math.Ceiling(viewport.Metrics.PhysicalSize.Height));
        var descriptor = new GeometryRasterDescriptor(width, height, 5, 4, false,
            SKColorType.Rgba8888, SKAlphaType.Premul, "sRGB");
        var snapshot = CreateSnapshot(1, 7, style, bindingIdentity, viewport, descriptor, mutableSlices);
        mutableSlices.Reverse();
        return new Fixture(renderer, prepared, viewport, descriptor, snapshot);
    }

    private static uint[] RenderDirect(Fixture fixture, SKColorSpace? colorSpace = null)
    {
        using var targetSurface = CreateTargetSurface(fixture, colorSpace);
        using var borrowed = SkiaRenderSurface.Borrow(targetSurface.Canvas,
            new SizeD(targetSurface.Canvas.DeviceClipBounds.Width, targetSurface.Canvas.DeviceClipBounds.Height),
            new PhysicalPoint(fixture.Descriptor.OriginX, fixture.Descriptor.OriginY), canvasHasDeviceScale: false);
        borrowed.Canvas.Clear(SKColors.White);
        using (var frame = fixture.Renderer.BeginFrame(borrowed, fixture.Viewport))
        {
            foreach (var slice in fixture.Snapshot.Slices)
            {
                using var pin = slice.Item.Lease.AcquireDrawPin();
                fixture.Renderer.DrawTileLayerSlice(frame, pin.Raw, slice.Item.Placement, slice.Item.DocumentLayerIndex);
            }
        }
        using var image = targetSurface.Snapshot();
        return ReadPixels(image);
    }

    private static uint[] RenderComposite(Fixture fixture, SKImage geometryImage, SKColorSpace? colorSpace = null)
    {
        using var targetSurface = CreateTargetSurface(fixture, colorSpace);
        using var borrowed = SkiaRenderSurface.Borrow(targetSurface.Canvas,
            new SizeD(targetSurface.Canvas.DeviceClipBounds.Width, targetSurface.Canvas.DeviceClipBounds.Height),
            new PhysicalPoint(fixture.Descriptor.OriginX, fixture.Descriptor.OriginY), canvasHasDeviceScale: false);
        borrowed.Canvas.Clear(SKColors.White);
        using (var frame = fixture.Renderer.BeginFrame(borrowed, fixture.Viewport))
        using (var paint = new SKPaint { BlendMode = SKBlendMode.SrcOver, Color = SKColors.White, IsAntialias = false })
        {
            var source = new SKRect(0, 0, geometryImage.Width, geometryImage.Height);
            var logical = fixture.Viewport.Metrics.LogicalSize;
            var destination = new SKRect(0, 0, (float)logical.Width, (float)logical.Height);
            borrowed.Canvas.DrawImage(geometryImage, source, destination,
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), paint);
        }
        using var image = targetSurface.Snapshot();
        return ReadPixels(image);
    }

    private static SKSurface CreateTargetSurface(Fixture fixture, SKColorSpace? colorSpace)
    {
        var width = checked((int)fixture.Descriptor.OriginX + fixture.Descriptor.PixelWidth + 3);
        var height = checked((int)fixture.Descriptor.OriginY + fixture.Descriptor.PixelHeight + 3);
        return SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))
            ?? throw new InvalidOperationException("Could not create parity-test target surface.");
    }

    private static uint[] ReadPixels(SKImage image)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var result = new uint[pixels!.Width * pixels.Height];
        for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
                result[y * pixels.Width + x] = (uint)pixels.GetPixelColor(x, y);
        return result;
    }

    private static PixelParity ComparePixels(IReadOnlyList<uint> expected, IReadOnlyList<uint> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        var differingPixels = 0;
        var maximum = 0;
        long total = 0;
        for (var index = 0; index < expected.Count; index++)
        {
            var before = expected[index];
            var after = actual[index];
            if (before == after) continue;
            differingPixels++;
            for (var shift = 0; shift < 32; shift += 8)
            {
                var channelDifference = Math.Abs((int)((before >> shift) & 0xff) - (int)((after >> shift) & 0xff));
                maximum = Math.Max(maximum, channelDifference);
                total += channelDifference;
            }
        }
        return new PixelParity(differingPixels, maximum, total);
    }

    private readonly record struct PixelParity(int DifferingPixels, int MaximumChannelDifference, long TotalChannelDifference);

    private sealed class Fixture(
        SkiaTileRenderer renderer,
        SkiaPreparedTile prepared,
        ViewportSnapshot viewport,
        GeometryRasterDescriptor descriptor,
        GeometryRasterBuildSnapshot snapshot) : IDisposable
    {
        internal SkiaTileRenderer Renderer { get; } = renderer;
        internal SkiaPreparedTile Prepared { get; } = prepared;
        internal ViewportSnapshot Viewport { get; } = viewport;
        internal GeometryRasterDescriptor Descriptor { get; } = descriptor;
        internal GeometryRasterBuildSnapshot Snapshot { get; } = snapshot;
        public void Dispose()
        {
            foreach (var slice in Snapshot.Slices) slice.Item.Lease.Dispose();
            Prepared.Dispose();
        }
    }

    private sealed class ThrowingRestoreAdapter(SKCanvas canvas, Exception failure) : ICanvasAdapter
    {
        private readonly SkiaCanvasAdapter _inner = new(canvas);
        private int _restoreCount;
        public int Save() => _inner.Save();
        public void RestoreToCount(int count)
        {
            _inner.RestoreToCount(count);
            if (Interlocked.Increment(ref _restoreCount) == 1) throw failure;
        }
        public void Translate(float x, float y) => _inner.Translate(x, y);
        public void Scale(float scale) => _inner.Scale(scale);
        public void RotateDegrees(float degrees) => _inner.RotateDegrees(degrees);
        public void ClipRect(float left, float top, float right, float bottom) => _inner.ClipRect(left, top, right, bottom);
        public void DrawPath(SKPath path, SKPaint paint) => _inner.DrawPath(path, paint);
        public void Clear(SKColor color) => _inner.Clear(color);
        public void DrawImage(SKImage image, SKRect source, SKRect destination, SKSamplingOptions sampling, SKPaint paint) =>
            _inner.DrawImage(image, source, destination, sampling, paint);
        public void Concat(SKMatrix matrix) => _inner.Concat(matrix);
        public SKMatrix TotalMatrix => _inner.TotalMatrix;
        public bool IsClipRect => _inner.IsClipRect;
        public SKRectI DeviceClipBounds => _inner.DeviceClipBounds;
        public int SaveCount => _inner.SaveCount;
    }

    private sealed class ThrowingImageAdapter(SKCanvas canvas, Exception failure) : ICanvasAdapter
    {
        private readonly SkiaCanvasAdapter _inner = new(canvas);
        public int Save() => _inner.Save();
        public void RestoreToCount(int count) => _inner.RestoreToCount(count);
        public void Translate(float x, float y) => _inner.Translate(x, y);
        public void Scale(float scale) => _inner.Scale(scale);
        public void RotateDegrees(float degrees) => _inner.RotateDegrees(degrees);
        public void ClipRect(float left, float top, float right, float bottom) => _inner.ClipRect(left, top, right, bottom);
        public void DrawPath(SKPath path, SKPaint paint) => _inner.DrawPath(path, paint);
        public void Clear(SKColor color) => _inner.Clear(color);
        public void DrawImage(SKImage image, SKRect source, SKRect destination, SKSamplingOptions sampling, SKPaint paint) =>
            throw failure;
        public void Concat(SKMatrix matrix) => _inner.Concat(matrix);
        public SKMatrix TotalMatrix => _inner.TotalMatrix;
        public bool IsClipRect => _inner.IsClipRect;
        public SKRectI DeviceClipBounds => _inner.DeviceClipBounds;
        public int SaveCount => _inner.SaveCount;
    }
}
