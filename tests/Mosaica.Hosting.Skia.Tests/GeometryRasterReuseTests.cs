using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using System.Collections.Concurrent;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class GeometryRasterReuseTests
{
    [Fact]
    public void R0_E1_KeyDeepSnapshotsOrderedSlicesAndIgnoresNonGeometryState()
    {
        var slices = new List<GeometryRasterSlice> { Slice(0), Slice(1) };
        var key = Key(slices: slices);
        var same = Key(slices: [Slice(0), Slice(1)]);
        slices.Reverse(); slices.Add(Slice(0));
        Assert.True(key.CanReuseWith(same));
        Assert.Equal(key.GetHashCode(), same.GetHashCode());
        Assert.False(key.CanReuseWith(Key(slices: [Slice(1), Slice(0)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, contentRevision: 2), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, preparedStyleRevision: 5), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, backend: (RenderBackendKind)7), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, sourceId: "other"), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, preparedSourceId: "other"), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0, tileY: 1), Slice(1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0), Slice(1, layer: 2)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0), Slice(1, wrap: 1)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0), Slice(1, originX: 0.5)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0), Slice(1, originY: 0.5)])));
        Assert.False(key.CanReuseWith(Key(slices: [Slice(0), Slice(1, sourceBinding: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"))])));
        Assert.False(key.CanReuseWith(Key(generation: 2)));
        Assert.False(key.CanReuseWith(Key(submission: 2)));
        Assert.False(key.CanReuseWith(Key(style: new object())));
        Assert.False(key.CanReuseWith(Key(binding: new object())));
        Assert.False(key.CanReuseWith(Key(camera: Camera(zoom: 1))));
        Assert.False(key.CanReuseWith(Key(camera: Camera(centerX: 1))));
        Assert.False(key.CanReuseWith(Key(camera: new CameraState(new WorldXY(0, 1), 0, 0, Insets.Zero))));
        Assert.False(key.CanReuseWith(Key(camera: Camera(bearing: 1))));
        Assert.False(key.CanReuseWith(Key(camera: Camera(padding: new Insets(1, 0, 0, 0)))));
        Assert.False(key.CanReuseWith(Key(logicalSize: new SizeD(101, 100))));
        Assert.False(key.CanReuseWith(Key(scale: 2)));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(width: 101))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(height: 101))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(originX: 1))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(originY: 1))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(canvasScale: true))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(colorType: SKColorType.Rgb565))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(alpha: SKAlphaType.Opaque))));
        Assert.False(key.CanReuseWith(Key(descriptor: Descriptor(colorSpace: "Display-P3"))));
        Assert.False(Key(descriptor: Descriptor(colorSpace: null)).CanReuseWith(Key(descriptor: Descriptor(colorSpace: null))));
    }

    [Fact]
    public void R0_E1_CandidateHitMissAndReplacementKeepBorrowedRetiredImageAlive()
    {
        var disposed = new List<SKImage>();
        var invokedUnderLock = false;
        GeometryRasterCache? cache = null;
        var gate = typeof(GeometryRasterCache).GetField("_gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4, disposedObserver: image =>
        {
            invokedUnderLock |= System.Threading.Monitor.IsEntered(gate.GetValue(cache)!);
            disposed.Add(image);
        });
        var firstKey = Key(generation: 1, descriptor: Descriptor(width: 2, height: 2));
        var secondKey = Key(generation: 1, descriptor: Descriptor(width: 2, height: 2, originX: 1));
        Assert.Null(cache.Borrow(firstKey));
        Assert.True(cache.TryReserve(firstKey, out var firstReservation));
        Assert.Equal((0, 0, 1, 16L), cache.Snapshot);
        Assert.True(cache.TryPublish(firstReservation!, MakeImage(2, 2)));
        firstReservation!.Dispose();
        var oldLease = cache.Borrow(firstKey)!;
        Assert.NotNull(oldLease);

        Assert.True(cache.TryReserve(secondKey, out var secondReservation)); // old 16 + reservation 16
        Assert.Equal(32, cache.Snapshot.AccountedBytes);
        Assert.True(cache.TryPublish(secondReservation!, MakeImage(2, 2)));
        Assert.Equal((1, 1, 0, 32L), cache.Snapshot);
        Assert.Null(cache.Borrow(firstKey));
        using var newLease = cache.Borrow(secondKey)!;
        cache.Dispose(); cache.Dispose();
        Assert.Equal((0, 2, 0, 32L), cache.Snapshot);
        Assert.Empty(disposed);
        oldLease.Dispose(); oldLease.Dispose();
        Assert.Single(disposed);
        Assert.Equal(16, cache.Snapshot.AccountedBytes);
        newLease.Dispose();
        Assert.Equal(2, disposed.Count);
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        Assert.False(invokedUnderLock);
    }

    [Fact]
    public void R0_E1_ReservationsEnforceAggregateBudgetDimensionsAndCheckedBytes()
    {
        using var cache = new GeometryRasterCache(1, maximumBytes: 32, maximumSide: 2);
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(2, 2)), out var first));
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1)), out var second));
        Assert.Equal(32, cache.Snapshot.AccountedBytes);
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(1, 1, originX: 2)), out _));
        first!.Dispose(); first.Dispose();
        Assert.Equal(16, cache.Snapshot.AccountedBytes);
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(1, 1, originX: 2)), out var small));
        Assert.Equal(20, cache.Snapshot.AccountedBytes);
        second!.Dispose(); small!.Dispose();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(3, 1)), out _));
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(1, 3)), out _));
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(1, 1, colorSpace: null)), out _));
        Assert.False(cache.TryReserve(Key(generation: 1, slices: []), out _));
    }

    [Fact]
    public void R0_E1_UnsupportedColorDescriptorsCannotReserveRgbaBudget()
    {
        using var cache = new GeometryRasterCache(1);

        var highByteKey = Key(generation: 1, descriptor: Descriptor(4096, 4096, colorType: SKColorType.RgbaF16));
        Assert.False(cache.TryReserve(highByteKey, out _));
        Assert.False(Key(generation: 1, descriptor: Descriptor(colorType: SKColorType.Rgb565)).CanReuseWith(
            Key(generation: 1, descriptor: Descriptor(colorType: SKColorType.Rgb565))));
        Assert.False(Key(generation: 1, descriptor: Descriptor(alpha: SKAlphaType.Opaque)).CanReuseWith(
            Key(generation: 1, descriptor: Descriptor(alpha: SKAlphaType.Opaque))));
        Assert.False(Key(generation: 1, descriptor: Descriptor(colorSpace: null)).CanReuseWith(
            Key(generation: 1, descriptor: Descriptor(colorSpace: null))));
        Assert.False(Key(generation: 1, descriptor: Descriptor(colorSpace: "Display-P3")).CanReuseWith(
            Key(generation: 1, descriptor: Descriptor(colorSpace: "Display-P3"))));
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    [Fact]
    public void R0_E1_PublishChecksRealColorAlphaAndColorSpaceAndKeepsExistingCandidate()
    {
        var disposed = new ConcurrentBag<SKImage>();
        using var cache = new GeometryRasterCache(1, maximumBytes: 256, maximumSide: 8, disposedObserver: disposed.Add);
        var existingKey = Key(generation: 1, descriptor: Descriptor(2, 2));
        var existingImage = MakeImage(2, 2);
        Assert.True(cache.TryReserve(existingKey, out var existingReservation));
        Assert.True(cache.TryPublish(existingReservation!, existingImage));

        var mismatchedProfiles = new[]
        {
            (SKColorType.RgbaF16, SKAlphaType.Premul, TestColorSpace.Srgb),
            (SKColorType.Rgba8888, SKAlphaType.Opaque, TestColorSpace.Srgb),
            (SKColorType.Rgba8888, SKAlphaType.Premul, TestColorSpace.None),
            (SKColorType.Rgba8888, SKAlphaType.Premul, TestColorSpace.LinearSrgb),
        };
        var origin = 1d;
        foreach (var (colorType, alphaType, colorSpace) in mismatchedProfiles)
        {
            var rejectedKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: origin++));
            Assert.True(cache.TryReserve(rejectedKey, out var reservation));
            var rejectedImage = MakeImage(2, 2, colorType, alphaType, colorSpace);
            Assert.False(cache.TryPublish(reservation!, rejectedImage));
            Assert.Contains(disposed, image => ReferenceEquals(image, rejectedImage));
            Assert.Equal((1, 0, 0, 16L), cache.Snapshot);
            using var lease = cache.Borrow(existingKey);
            Assert.NotNull(lease);
            Assert.Same(existingImage, lease!.Image);
        }

        Assert.Equal(4, disposed.Count);
        cache.Dispose();
        Assert.Equal(5, disposed.Count);
        Assert.Contains(disposed, image => ReferenceEquals(image, existingImage));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void R0_E1_DefaultBudgetAllowsExactlyOneMaximumSideRgbaReservation()
    {
        using var cache = new GeometryRasterCache(1);
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(4096, 4096)), out var maximum));
        Assert.Equal(64L * 1024 * 1024, maximum!.Bytes);
        Assert.Equal(64L * 1024 * 1024, cache.Snapshot.AccountedBytes);
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(4097, 1, originX: 1)), out _));
        Assert.False(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(1, 1, originX: 1)), out _));
        maximum.Dispose();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void R0_E1_StaleGenerationPublishRejectsAndReleasesReservationAndImageOnce()
    {
        var disposed = new List<SKImage>();
        using var cache = new GeometryRasterCache(1, maximumBytes: 128, maximumSide: 8, disposedObserver: disposed.Add);
        var old = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(old, out var reservation));
        cache.AdvanceGeneration(2);
        var image = MakeImage(2, 2);
        Assert.False(cache.TryPublish(reservation!, image));
        reservation!.Dispose(); reservation.Dispose();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        Assert.Same(image, Assert.Single(disposed));
        Assert.Null(cache.Borrow(old));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.AdvanceGeneration(1));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_E1_StalePublishKeepsBudgetChargedUntilUnpublishedImageDisposeCompletes()
    {
        using var disposeStarted = new ManualResetEventSlim();
        using var finishDispose = new ManualResetEventSlim();
        var disposed = new ConcurrentBag<SKImage>();
        SKImage? staleImage = null;
        using var cache = new GeometryRasterCache(1, maximumBytes: 16, maximumSide: 2,
            disposedObserver: disposed.Add,
            beforeUnpublishedImageDispose: image =>
            {
                if (!ReferenceEquals(image, staleImage)) return;
                disposeStarted.Set();
                if (!finishDispose.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Stale image disposal did not resume.");
            });
        var staleKey = Key(generation: 1, descriptor: Descriptor(2, 2));
        var currentKey = Key(generation: 2, descriptor: Descriptor(2, 2, originX: 1));
        Assert.True(cache.TryReserve(staleKey, out var staleReservation));
        cache.AdvanceGeneration(2);
        staleImage = MakeImage(2, 2);

        var stalePublish = Task.Run(() => cache.TryPublish(staleReservation!, staleImage));
        try
        {
            Assert.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.Empty(disposed);
            Assert.Equal((0, 0, 0, 16L), cache.Snapshot);
            Assert.False(cache.TryReserve(currentKey, out _));

            await Task.Run(() => staleReservation!.Dispose()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(16, cache.Snapshot.AccountedBytes);

            finishDispose.Set();
            Assert.False(await stalePublish.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Single(disposed, image => ReferenceEquals(image, staleImage));
            Assert.Equal(0, cache.Snapshot.AccountedBytes);

            Assert.True(cache.TryReserve(currentKey, out var replacement));
            Assert.Equal(16, cache.Snapshot.AccountedBytes);
            replacement!.Dispose();
            Assert.Equal(0, cache.Snapshot.AccountedBytes);
        }
        finally
        {
            finishDispose.Set();
            if (!stalePublish.IsCompleted)
                await stalePublish.WaitAsync(TimeSpan.FromSeconds(5));
            staleReservation!.Dispose();
        }
    }

    [Fact]
    public void R0_E1_EmptyOrFailedPublicationReturnsBudgetAndCannotReplaceCandidate()
    {
        var disposed = new List<SKImage>();
        using var cache = new GeometryRasterCache(1, maximumBytes: 256, maximumSide: 8, disposedObserver: disposed.Add);
        var key = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(key, out var first));
        Assert.True(cache.TryPublish(first!, MakeImage(2, 2)));
        var secondKey = Key(generation: 1, descriptor: Descriptor(3, 3));
        Assert.True(cache.TryReserve(secondKey, out var rejected));
        Assert.False(cache.TryPublish(rejected!, MakeImage(2, 2)));
        rejected!.Dispose();
        using var existing = cache.Borrow(key);
        Assert.NotNull(existing);
        Assert.Equal((1, 0, 0, 16L), cache.Snapshot);
        Assert.Single(disposed);
    }

    [Fact]
    public void R0_E1_ConsumedReservationCannotRedisposeItsPublishedImage()
    {
        var disposed = new ConcurrentBag<SKImage>();
        var cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4, disposedObserver: disposed.Add);
        var key = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(key, out var reservation));
        var image = MakeImage(2, 2);
        Assert.True(cache.TryPublish(reservation!, image));

        Assert.False(cache.TryPublish(reservation!, image));
        Assert.Empty(disposed);
        Assert.Equal(16, cache.Snapshot.AccountedBytes);
        var lease = cache.Borrow(key)!;
        cache.Dispose();
        Assert.Empty(disposed);
        Assert.Same(image, lease.Image);
        lease.Dispose();
        Assert.Single(disposed, released => ReferenceEquals(released, image));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void R0_E1_DifferentReservationCannotRedisposeCurrentCandidateImage()
    {
        var disposed = new ConcurrentBag<SKImage>();
        var cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4, disposedObserver: disposed.Add);
        var key = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(key, out var reservation));
        var image = MakeImage(2, 2);
        Assert.True(cache.TryPublish(reservation!, image));

        var otherKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1));
        Assert.True(cache.TryReserve(otherKey, out var otherReservation));
        Assert.False(cache.TryPublish(otherReservation!, image));
        Assert.Empty(disposed);
        Assert.Equal((1, 0, 0, 16L), cache.Snapshot);
        using (var lease = cache.Borrow(key)!) Assert.Same(image, lease.Image);

        cache.Dispose();
        Assert.Single(disposed, released => ReferenceEquals(released, image));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void R0_E1_RetiredBorrowedImageCannotBeRepublishedOrDisposedEarly()
    {
        var disposed = new ConcurrentBag<SKImage>();
        var cache = new GeometryRasterCache(1, maximumBytes: 128, maximumSide: 4, disposedObserver: disposed.Add);
        var retiredKey = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(retiredKey, out var retiredReservation));
        var retiredImage = MakeImage(2, 2);
        Assert.True(cache.TryPublish(retiredReservation!, retiredImage));
        var lease = cache.Borrow(retiredKey)!;

        var currentKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1));
        Assert.True(cache.TryReserve(currentKey, out var currentReservation));
        var currentImage = MakeImage(2, 2);
        Assert.True(cache.TryPublish(currentReservation!, currentImage));
        var retryKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: 2));
        Assert.True(cache.TryReserve(retryKey, out var retryReservation));
        Assert.False(cache.TryPublish(retryReservation!, retiredImage));

        Assert.Same(retiredImage, lease.Image);
        Assert.Empty(disposed);
        Assert.Equal((1, 1, 0, 32L), cache.Snapshot);
        lease.Dispose();
        Assert.Single(disposed, image => ReferenceEquals(image, retiredImage));
        Assert.Equal(16, cache.Snapshot.AccountedBytes);
        cache.Dispose();
        Assert.Equal(2, disposed.Count);
        Assert.Contains(disposed, image => ReferenceEquals(image, currentImage));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_E1_ConcurrentRepublishOfOwnedImageRejectsBothWithoutTakingOwnershipAgain()
    {
        var disposed = new ConcurrentBag<SKImage>();
        var cache = new GeometryRasterCache(1, maximumBytes: 128, maximumSide: 4, disposedObserver: disposed.Add);
        var key = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(key, out var reservation));
        var image = MakeImage(2, 2);
        Assert.True(cache.TryPublish(reservation!, image));

        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1)), out var first));
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(2, 2, originX: 2)), out var second));
        using var start = new Barrier(3);
        var firstPublish = Task.Run(() => { start.SignalAndWait(TimeSpan.FromSeconds(5)); return cache.TryPublish(first!, image); });
        var secondPublish = Task.Run(() => { start.SignalAndWait(TimeSpan.FromSeconds(5)); return cache.TryPublish(second!, image); });
        Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(5)));
        var results = await Task.WhenAll(firstPublish, secondPublish).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(results[0]);
        Assert.False(results[1]);
        Assert.Empty(disposed);
        Assert.Equal((1, 0, 0, 16L), cache.Snapshot);
        using (var lease = cache.Borrow(key)!) Assert.Same(image, lease.Image);
        cache.Dispose();
        Assert.Single(disposed, released => ReferenceEquals(released, image));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_E1_ConcurrentPublishCannotTransferImageDuringRejectedReturn()
    {
        using var returnStarted = new ManualResetEventSlim();
        using var finishReturn = new ManualResetEventSlim();
        var disposed = new ConcurrentBag<SKImage>();
        SKImage? returningImage = null;
        var cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4, disposedObserver: image =>
        {
            disposed.Add(image);
            if (ReferenceEquals(image, returningImage))
            {
                returnStarted.Set();
                if (!finishReturn.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Rejected image return did not resume.");
            }
        });
        var abandonedKey = Key(generation: 1, descriptor: Descriptor(2, 2));
        var liveKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1));
        Assert.True(cache.TryReserve(abandonedKey, out var abandoned));
        Assert.True(cache.TryReserve(liveKey, out var live));
        abandoned!.Dispose();
        returningImage = MakeImage(2, 2);

        var rejectedReturn = Task.Run(() => cache.TryPublish(abandoned!, returningImage!));
        Assert.True(returnStarted.Wait(TimeSpan.FromSeconds(5)));
        var racingPublish = Task.Run(() => cache.TryPublish(live!, returningImage!));
        Assert.False(await racingPublish.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
        finishReturn.Set();
        Assert.False(await rejectedReturn.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(disposed, image => ReferenceEquals(image, returningImage));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        cache.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_E1_ConcurrentReplaceDisposeAndReservationReturnReleaseImagesExactlyOnce()
    {
        var disposed = new ConcurrentBag<SKImage>();
        using var cache = new GeometryRasterCache(1, maximumBytes: 128, maximumSide: 8, disposedObserver: disposed.Add);
        var oldKey = Key(generation: 1, descriptor: Descriptor(2, 2));
        var nextKey = Key(generation: 1, descriptor: Descriptor(2, 2, originX: 1));
        Assert.True(cache.TryReserve(oldKey, out var initial));
        var oldImage = MakeImage(2, 2);
        Assert.True(cache.TryPublish(initial!, oldImage));
        using var oldLease = cache.Borrow(oldKey)!;
        Assert.True(cache.TryReserve(nextKey, out var replacement));
        var nextImage = MakeImage(2, 2);
        using var start = new Barrier(3);
        var publish = Task.Run(() => { start.SignalAndWait(TimeSpan.FromSeconds(5)); return cache.TryPublish(replacement!, nextImage); });
        var dispose = Task.Run(() => { start.SignalAndWait(TimeSpan.FromSeconds(5)); cache.Dispose(); });
        Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(publish, dispose).WaitAsync(TimeSpan.FromSeconds(10));
        Parallel.For(0, 16, _ => oldLease.Dispose());
        replacement!.Dispose();
        cache.Dispose();
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
        var released = disposed.ToArray();
        Assert.Equal(2, released.Length);
        Assert.Single(released, image => ReferenceEquals(image, oldImage));
        Assert.Single(released, image => ReferenceEquals(image, nextImage));
        Assert.Null(cache.Borrow(nextKey));
    }

    [Fact]
    public void R0_E1_CacheEvictionKeepsOldBorrowUntilLastRelease()
    {
        var disposed = new List<SKImage>();
        using var cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4, disposedObserver: disposed.Add);
        var key = Key(generation: 1, descriptor: Descriptor(2, 2));
        Assert.True(cache.TryReserve(key, out var reservation));
        var image = MakeImage(2, 2);
        Assert.True(cache.TryPublish(reservation!, image));
        var lease = cache.Borrow(key)!;
        cache.AdvanceGeneration(2);
        Assert.Null(cache.Borrow(key));
        Assert.Equal((0, 1, 0, 16L), cache.Snapshot);
        lease.Dispose(); lease.Dispose();
        Assert.Same(image, Assert.Single(disposed));
        Assert.Equal(0, cache.Snapshot.AccountedBytes);
    }

    [Fact]
    public void R0_E1_AbandonedReservationReturnsAllBudgetWithoutPublishing()
    {
        using var cache = new GeometryRasterCache(1, maximumBytes: 64, maximumSide: 4);
        Assert.True(cache.TryReserve(Key(generation: 1, descriptor: Descriptor(2, 2)), out var reservation));
        try { throw new InvalidOperationException("synthetic image creation failure"); }
        catch (InvalidOperationException) { }
        finally { reservation!.Dispose(); }
        reservation!.Dispose();
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
    }

    private static GeometryRasterKey Key(
        long generation = 1,
        long submission = 1,
        object? style = null,
        object? binding = null,
        CameraState? camera = null,
        SizeD? logicalSize = null,
        double scale = 1,
        GeometryRasterDescriptor? descriptor = null,
        IReadOnlyList<GeometryRasterSlice>? slices = null)
    {
        var viewport = new ViewportSnapshot(camera ?? Camera(), new ViewportMetrics(logicalSize ?? new SizeD(100, 100), scale));
        return new GeometryRasterKey(generation, submission, style ?? Style, binding ?? Binding, viewport,
            descriptor ?? Descriptor(), slices ?? [Slice(0)]);
    }

    private static readonly object Style = new();
    private static readonly object Binding = new();
    private static CameraState Camera(double zoom = 0, double centerX = 0, double bearing = 0, Insets? padding = null) =>
        new(new WorldXY(centerX, 0), zoom, bearing, padding ?? Insets.Zero);
    private static GeometryRasterDescriptor Descriptor(int width = 100, int height = 100, double originX = 0,
        double originY = 0, bool canvasScale = false, SKColorType colorType = SKColorType.Rgba8888,
        SKAlphaType alpha = SKAlphaType.Premul, string? colorSpace = "sRGB") =>
        new(width, height, originX, originY, canvasScale, colorType, alpha, colorSpace);
    private static GeometryRasterSlice Slice(int x, int layer = 0, int wrap = 0, double originX = 0,
        double originY = 0, long contentRevision = 1, Guid? sourceBinding = null,
        string sourceId = "roads", string preparedSourceId = "roads", long preparedStyleRevision = 4,
        RenderBackendKind backend = RenderBackendKind.Skia, int tileY = 0)
    {
        var tile = new TileId(1, x, tileY);
        var composite = new CompositePreparedTileKey(
            new CompositeSourceIdentity(sourceBinding ?? Guid.Parse("11111111-1111-1111-1111-111111111111"), sourceId),
            new PreparedTileKey(preparedSourceId, tile, new TileContentRevision(contentRevision), preparedStyleRevision, backend));
        return new GeometryRasterSlice(composite, layer, new TilePlacement(tile, wrap), originX, originY);
    }
    private enum TestColorSpace
    {
        Srgb,
        None,
        LinearSrgb,
    }

    private static SKImage MakeImage(int width, int height,
        SKColorType colorType = SKColorType.Rgba8888,
        SKAlphaType alphaType = SKAlphaType.Premul,
        TestColorSpace colorSpaceKind = TestColorSpace.Srgb)
    {
        using var colorSpace = colorSpaceKind switch
        {
            TestColorSpace.Srgb => SKColorSpace.CreateSrgb(),
            TestColorSpace.LinearSrgb => SKColorSpace.CreateSrgbLinear(),
            _ => null,
        };
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, colorType, alphaType, colorSpace));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.Transparent);
        return SKImage.FromBitmap(bitmap);
    }
}
