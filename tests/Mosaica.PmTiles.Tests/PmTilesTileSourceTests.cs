using System.Buffers.Binary;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesTileSourceTests
{
    [Fact]
    public async Task OpenAndFetchReadsRootDirectTile()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1, 2, 3, 4])
            .Build();
        var reader = new CountingReader(archive);

        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "direct",
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var data = Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data.Payload.ToArray());
        Assert.Equal(new TilePyramidSpec(1, 1, wrapX: false), source.Descriptor.Pyramid);
        Assert.Equal(2, reader.ReadCalls);
    }

    [Fact]
    public async Task ArchiveEntryCountDoesNotLimitOpeningIndividualDirectories()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 14)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1])
            .AddTile(1, 0, 1, [2])
            .AddTile(1, 1, 0, [3])
            .Build();

        // Set the archive-wide header counts without allocating millions of fixture entries.
        const long archiveEntryCount = 2_000_001;
        BinaryPrimitives.WriteInt64LittleEndian(archive.AsSpan(72), archiveEntryCount);
        BinaryPrimitives.WriteInt64LittleEndian(archive.AsSpan(80), archiveEntryCount);

        var header = PmTilesHeader.Parse(archive);
        Assert.Equal(archiveEntryCount, header.NumAddressedTiles);
        Assert.Equal(archiveEntryCount, header.NumTileEntries);

        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "archive-count",
            new PmTilesTileSourceOptions(maxDirectoryEntries: 2),
            CancellationToken.None);

        var first = Assert.IsType<MvtFetchResult.Data>(await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None));
        var last = Assert.IsType<MvtFetchResult.Data>(await source.FetchAsync(new TileId(1, 1, 0), CancellationToken.None));
        Assert.Equal(new byte[] { 1 }, first.Payload.ToArray());
        Assert.Equal(new byte[] { 3 }, last.Payload.ToArray());
    }

    [Fact]
    public async Task OutOfRangeFetchDoesNotReadTheReader()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1])
            .Build();
        var reader = new CountingReader(archive);

        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "range",
            CancellationToken.None);
        var callsAfterOpen = reader.ReadCalls;

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        var noData = Assert.IsType<MvtFetchResult.NoData>(result);
        Assert.Equal(NoDataReason.OutOfZoomRange, noData.Reason);
        Assert.Equal(callsAfterOpen, reader.ReadCalls);
    }

    [Fact]
    public async Task LeafFetchIsCachedButTileBytesAreReadPerRequest()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1, 2])
            .AddTile(1, 0, 1, [3, 4])
            .Build();
        var reader = new CountingReader(archive);

        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "leaves",
            CancellationToken.None);

        _ = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);
        var callsAfterFirst = reader.ReadCalls;
        _ = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        // Open + leaf + tile, then only tile on the cache hit.
        Assert.Equal(callsAfterFirst + 1, reader.ReadCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ParallelLeafFetchesShareOneFlightAndCallerCancellationIsLocal()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1, 2])
            .AddTile(1, 0, 1, [3, 4])
            .Build();
        using var leafReadStarted = new ManualResetEventSlim();
        var releaseLeafRead = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new BlockingRangeReader(archive, leafReadStarted, releaseLeafRead.Task);

        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "flight",
            CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        Task<MvtFetchResult>? first = null;
        Task<MvtFetchResult>? second = null;

        try
        {
            first = source.FetchAsync(new TileId(1, 0, 0), canceled.Token).AsTask();
            second = source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None).AsTask();
            Assert.True(leafReadStarted.Wait(TimeSpan.FromSeconds(5)));

            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await first.WaitAsync(TimeSpan.FromSeconds(5)));

            releaseLeafRead.TrySetResult(null);
            var result = await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsType<MvtFetchResult.Data>(result);
            Assert.Equal(1, reader.LeafReadCalls);
        }
        finally
        {
            releaseLeafRead.TrySetResult(null);
            await ObserveTaskAsync(first);
            await ObserveTaskAsync(second);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task AllCanceledLeafWaitersEndWhenSourceIsDisposed()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1, 2])
            .AddTile(1, 0, 1, [3, 4])
            .Build();
        using var leafReadStarted = new ManualResetEventSlim();
        var releaseLeafRead = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new BlockingRangeReader(archive, leafReadStarted, releaseLeafRead.Task);
        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "all-canceled",
            CancellationToken.None);
        using var firstCanceled = new CancellationTokenSource();
        using var secondCanceled = new CancellationTokenSource();
        Task<MvtFetchResult>? first = null;
        Task<MvtFetchResult>? second = null;

        try
        {
            first = source.FetchAsync(new TileId(1, 0, 0), firstCanceled.Token).AsTask();
            second = source.FetchAsync(new TileId(1, 0, 0), secondCanceled.Token).AsTask();
            Assert.True(leafReadStarted.Wait(TimeSpan.FromSeconds(5)));

            firstCanceled.Cancel();
            secondCanceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await first.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await second.WaitAsync(TimeSpan.FromSeconds(5)));

            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(reader.LeafReadCanceled);
        }
        finally
        {
            releaseLeafRead.TrySetResult(null);
            await ObserveTaskAsync(first);
            await ObserveTaskAsync(second);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeCancelsBlockedRootTileReadAndWaitsForIt()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1, 2])
            .Build();
        using var tileReadStarted = new ManualResetEventSlim();
        var releaseTileRead = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new BlockingTileReader(archive, tileReadStarted, releaseTileRead.Task);

        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "dispose",
            CancellationToken.None);
        Task<MvtFetchResult>? fetch = null;

        try
        {
            fetch = source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None).AsTask();
            Assert.True(tileReadStarted.Wait(TimeSpan.FromSeconds(5)));

            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(reader.TileReadCanceled);
            Assert.True(fetch.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None));
        }
        finally
        {
            releaseTileRead.TrySetResult(null);
            await ObserveTaskAsync(fetch);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeCancelsBlockedLeafReadAndWaitsForIt()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1, 2])
            .AddTile(1, 0, 1, [3, 4])
            .Build();
        using var leafReadStarted = new ManualResetEventSlim();
        var releaseLeafRead = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new BlockingRangeReader(archive, leafReadStarted, releaseLeafRead.Task);
        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "dispose-leaf",
            CancellationToken.None);
        Task<MvtFetchResult>? fetch = null;

        try
        {
            fetch = source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None).AsTask();
            Assert.True(leafReadStarted.Wait(TimeSpan.FromSeconds(5)));

            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(reader.LeafReadCanceled);
            Assert.True(fetch.IsCompleted);
        }
        finally
        {
            releaseLeafRead.TrySetResult(null);
            await ObserveTaskAsync(fetch);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DisposedSourceRejectsOutOfRangeFetch()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1])
            .Build();
        var reader = new CountingReader(archive);
        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "disposed-range",
            CancellationToken.None);

        await source.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FetchAndDisposeRaceCompletesWithSuccessOrDisposed()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1])
            .Build();
        var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "fetch-dispose-race",
            CancellationToken.None);
        using var barrier = new Barrier(2);

        try
        {
            var fetch = Task.Run(async () =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                return await TryFetchAsync(source, new TileId(1, 0, 0));
            });
            var dispose = Task.Run(async () =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            });

            await Task.WhenAll(fetch, dispose).WaitAsync(TimeSpan.FromSeconds(5));

            var fetchError = await fetch;
            if (fetchError is not null)
            {
                Assert.IsType<ObjectDisposedException>(fetchError);
            }

            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None));
        }
        finally
        {
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConcurrentDisposeCallsShareCompletionAndCancelReadOnce()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1, 2])
            .Build();
        using var tileReadStarted = new ManualResetEventSlim();
        var releaseTileRead = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new BlockingTileReader(archive, tileReadStarted, releaseTileRead.Task);
        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "double-dispose",
            CancellationToken.None);
        Task<MvtFetchResult>? fetch = null;

        try
        {
            fetch = source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None).AsTask();
            Assert.True(tileReadStarted.Wait(TimeSpan.FromSeconds(5)));

            var firstDispose = source.DisposeAsync().AsTask();
            var secondDispose = source.DisposeAsync().AsTask();

            Assert.Same(firstDispose, secondDispose);
            await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, reader.TileReadCancellationCount);
            Assert.True(fetch.IsCompleted);
        }
        finally
        {
            releaseTileRead.TrySetResult(null);
            await ObserveTaskAsync(fetch);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task FailedLeafFlightIsRemovedSoRetryCanSucceed()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(2)
            .AddTile(1, 0, 0, [1, 2])
            .AddTile(1, 0, 1, [3, 4])
            .Build();
        var reader = new FailOnceLeafReader(archive);

        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "retry-leaf",
            CancellationToken.None);

        var first = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);
        Assert.IsType<MvtFetchResult.TransientFailure>(first);

        var second = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);
        Assert.IsType<MvtFetchResult.Data>(second);
        Assert.Equal(2, reader.LeafReadCalls);
    }

    [Fact]
    public async Task LeafCacheEntryLimitEvictsTheLeastRecentlyUsedLeaf()
    {
        var tiles = OrderedTiles(
            new TileId(2, 0, 0),
            new TileId(2, 0, 1),
            new TileId(2, 1, 0),
            new TileId(2, 1, 1),
            new TileId(2, 2, 0),
            new TileId(2, 2, 1));
        var builder = new PmTilesArchiveBuilder()
            .WithZoomRange(2, 2)
            .ForceLeafDirectories(3);
        foreach (var tile in tiles)
        {
            builder.AddTile(tile, [1]);
        }

        var reader = new SectionCountingReader(builder.Build());
        var options = new PmTilesTileSourceOptions(maxCachedLeafEntries: 2);
        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "leaf-entry-eviction",
            options,
            CancellationToken.None);

        _ = await source.FetchAsync(tiles[0], CancellationToken.None);
        _ = await source.FetchAsync(tiles[2], CancellationToken.None);
        _ = await source.FetchAsync(tiles[0], CancellationToken.None);
        _ = await source.FetchAsync(tiles[4], CancellationToken.None);
        _ = await source.FetchAsync(tiles[0], CancellationToken.None);
        _ = await source.FetchAsync(tiles[2], CancellationToken.None);

        Assert.Equal(4, reader.LeafReadCalls);
        Assert.Equal(reader.LeafReadOffsets[1], reader.LeafReadOffsets[3]);
        Assert.NotEqual(reader.LeafReadOffsets[0], reader.LeafReadOffsets[3]);
    }

    [Fact]
    public async Task LeafCacheByteLimitEvictsEvenWhenEntryLimitAllowsRetention()
    {
        var tiles = OrderedTiles(
            new TileId(2, 0, 0),
            new TileId(2, 0, 1),
            new TileId(2, 1, 0),
            new TileId(2, 1, 1));
        var builder = new PmTilesArchiveBuilder()
            .WithZoomRange(2, 2)
            .ForceLeafDirectories(2);
        foreach (var tile in tiles)
        {
            builder.AddTile(tile, [1]);
        }

        var reader = new SectionCountingReader(builder.Build());
        var archive = reader.Data;
        var root = ReadRootDirectory(archive, out var header);
        var leafByteCounts = root.Entries
            .Select(pointer => ReadLeafByteCount(archive, header, pointer))
            .ToArray();
        var byteBudget = Math.Max(leafByteCounts[0], leafByteCounts[1]);
        var options = new PmTilesTileSourceOptions(
            maxCachedLeafEntries: 64,
            maxCachedLeafBytes: byteBudget);
        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "leaf-byte-eviction",
            options,
            CancellationToken.None);

        _ = await source.FetchAsync(tiles[0], CancellationToken.None);
        _ = await source.FetchAsync(tiles[^1], CancellationToken.None);
        _ = await source.FetchAsync(tiles[0], CancellationToken.None);

        Assert.Equal(3, reader.LeafReadCalls);
        Assert.Equal(reader.LeafReadOffsets[0], reader.LeafReadOffsets[2]);
    }

    [Fact]
    public async Task FetchesThroughMultipleLeavesIncludingTheLastLeafSucceed()
    {
        var tiles = OrderedTiles(
            new TileId(2, 0, 0),
            new TileId(2, 0, 1),
            new TileId(2, 1, 0),
            new TileId(2, 1, 1),
            new TileId(2, 2, 0),
            new TileId(2, 2, 1));
        var builder = new PmTilesArchiveBuilder()
            .WithZoomRange(2, 2)
            .ForceLeafDirectories(3);
        foreach (var tile in tiles)
        {
            builder.AddTile(tile, [checked((byte)(tile.X + 1))]);
        }

        var reader = new SectionCountingReader(builder.Build());
        await using var source = await PmTilesTileSource.OpenAsync(
            reader,
            "multiple-leaves",
            CancellationToken.None);

        var first = Assert.IsType<MvtFetchResult.Data>(
            await source.FetchAsync(tiles[0], CancellationToken.None));
        var middle = Assert.IsType<MvtFetchResult.Data>(
            await source.FetchAsync(tiles[2], CancellationToken.None));
        var last = Assert.IsType<MvtFetchResult.Data>(
            await source.FetchAsync(tiles[^1], CancellationToken.None));

        Assert.Equal(new byte[] { checked((byte)(tiles[0].X + 1)) }, first.Payload.ToArray());
        Assert.Equal(new byte[] { checked((byte)(tiles[2].X + 1)) }, middle.Payload.ToArray());
        Assert.Equal(new byte[] { checked((byte)(tiles[^1].X + 1)) }, last.Payload.ToArray());
        Assert.Equal(3, reader.LeafReadCalls);
    }

    [Fact]
    public async Task LeafSectionBoundaryViolationReturnsPermanentFailure()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .ForceLeafDirectories()
            .AddTile(0, 0, 0, [1, 2])
            .Build();
        ShrinkHeaderSectionLength(archive, leafLengthOffset: 48);

        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "leaf-boundary",
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task TileSectionBoundaryViolationReturnsPermanentFailure()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .AddTile(0, 0, 0, [1, 2])
            .Build();
        ShrinkHeaderSectionLength(archive, tileLengthOffset: 64);

        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "tile-boundary",
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task SourceHonorsConfiguredDirectoryEntryLimit()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1])
            .AddTile(1, 0, 1, [2])
            .Build();
        var options = new PmTilesTileSourceOptions(maxDirectoryEntries: 1);

        await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new CountingReader(archive),
                "entry-limit",
                options,
                CancellationToken.None));
    }

    [Fact]
    public async Task SourceHonorsConfiguredVarintLengthLimit()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .AddRun(300, 1, [1])
            .Build();
        var options = new PmTilesTileSourceOptions(maxVarintBytes: 1);

        await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new CountingReader(archive),
                "varint-limit",
                options,
                CancellationToken.None));
    }

    [Fact]
    public async Task SourceHonorsConfiguredCompressedSectionLimit()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .AddTile(0, 0, 0, [1])
            .Build();
        var options = new PmTilesTileSourceOptions(maxCompressedBytes: 1);

        var exception = await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new CountingReader(archive),
                "compressed-limit",
                options,
                CancellationToken.None));
        Assert.Equal(ResourceLoadIssue.Unspecified, ResourceLoadExceptionInfo.GetIssue(exception));
    }

    [Fact]
    public async Task SourceHonorsConfiguredDirectoryEntryLimitForLeafFetch()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .ForceLeafDirectories(1)
            .AddTile(1, 0, 0, [1])
            .AddTile(1, 0, 1, [2])
            .Build();
        var options = new PmTilesTileSourceOptions(maxDirectoryEntries: 1);
        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "leaf-entry-limit",
            options,
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task SourceHonorsConfiguredVarintLengthLimitForLeafFetch()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .ForceLeafDirectories(1)
            .AddRun(0, 1, [1])
            .AddRun(300, 1, [2])
            .Build();
        var options = new PmTilesTileSourceOptions(maxVarintBytes: 1);
        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "leaf-varint-limit",
            options,
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task SourceHonorsConfiguredCompressedLimitForTileFetch()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 0)
            .AddTile(0, 0, 0, Enumerable.Range(1, 20).Select(static value => (byte)value).ToArray())
            .Build();
        var header = PmTilesHeader.Parse(archive);
        var options = new PmTilesTileSourceOptions(
            maxCompressedBytes: checked((int)header.RootDirectoryLength));
        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "tile-compressed-limit",
            options,
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task SourceHonorsConfiguredCompressedLimitForLeafFetch()
    {
        var builder = new PmTilesArchiveBuilder()
            .WithZoomRange(3, 3)
            .ForceLeafDirectories(1);
        for (var i = 0; i < 8; i++)
        {
            builder.AddTile(3, i % 4, i / 4, [checked((byte)(i + 1))]);
        }

        var archive = builder.Build();
        var header = PmTilesHeader.Parse(archive);
        Assert.True(header.LeafDirectoriesLength > header.RootDirectoryLength);
        var options = new PmTilesTileSourceOptions(
            maxCompressedBytes: checked((int)header.RootDirectoryLength));
        await using var source = await PmTilesTileSource.OpenAsync(
            new CountingReader(archive),
            "leaf-compressed-limit",
            options,
            CancellationToken.None);

        var result = await source.FetchAsync(new TileId(3, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
    }

    [Fact]
    public async Task ReaderIsNotDisposedBySource()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1])
            .Build();
        var reader = new DisposableTrackingReader(archive);

        var source = await PmTilesTileSource.OpenAsync(
            reader,
            "ownership",
            CancellationToken.None);
        await source.DisposeAsync();

        Assert.False(reader.IsDisposed);
    }

    private static async Task ObserveTaskAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // Cleanup must observe and contain pending test operations without
            // masking the assertion that caused the cleanup path.
        }
    }

    private static async Task<Exception?> TryFetchAsync(
        PmTilesTileSource source,
        TileId tile)
    {
        try
        {
            _ = await source.FetchAsync(tile, CancellationToken.None);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static TileId[] OrderedTiles(params TileId[] tiles) =>
        tiles.OrderBy(static tile => PmTilesTileId.ToTileId(tile)).ToArray();

    private static PmTilesDirectory ReadRootDirectory(
        byte[] archive,
        out PmTilesHeader header)
    {
        header = PmTilesHeader.Parse(archive);
        var compressed = archive.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength));
        var bytes = PmTilesDecompressor.Decompress(
            compressed,
            header.InternalCompression,
            PmTilesDecompressor.MaxDirectoryBytes);
        return PmTilesDirectory.Parse(bytes);
    }

    private static int ReadLeafByteCount(
        byte[] archive,
        PmTilesHeader header,
        PmTilesDirectoryEntry pointer)
    {
        var compressed = archive.AsSpan(
            checked((int)(header.LeafDirectoriesOffset + pointer.Offset)),
            checked((int)pointer.Length));
        return PmTilesDecompressor.Decompress(
            compressed,
            header.InternalCompression,
            PmTilesDecompressor.MaxDirectoryBytes).Length;
    }

    private static void ShrinkHeaderSectionLength(byte[] archive, int leafLengthOffset = -1, int tileLengthOffset = -1)
    {
        var lengthOffset = leafLengthOffset >= 0 ? leafLengthOffset : tileLengthOffset;
        Assert.True(lengthOffset >= 0);
        var header = archive.AsSpan(lengthOffset, sizeof(ulong));
        var length = BinaryPrimitives.ReadUInt64LittleEndian(header);
        Assert.True(length > 0);
        BinaryPrimitives.WriteUInt64LittleEndian(header, length - 1);
    }

    private class CountingReader(byte[] data) : IRandomAccessReader
    {
        private int _readCalls;

        internal int ReadCalls => Volatile.Read(ref _readCalls);

        public virtual ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _readCalls);

            if (offset >= data.LongLength)
            {
                return ValueTask.FromResult(0);
            }

            var start = checked((int)offset);
            var count = Math.Min(destination.Length, data.Length - start);
            data.AsMemory(start, count).CopyTo(destination);
            return ValueTask.FromResult(count);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<long?>(data.LongLength);
        }
    }

    private sealed class SectionCountingReader(byte[] data) : CountingReader(data)
    {
        private readonly PmTilesHeader _header = PmTilesHeader.Parse(data);
        private int _leafReadCalls;
        private readonly List<long> _leafReadOffsets = [];

        internal int LeafReadCalls => Volatile.Read(ref _leafReadCalls);
        internal byte[] Data { get; } = data;
        internal IReadOnlyList<long> LeafReadOffsets => _leafReadOffsets;

        public override ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            if (IsLeafRead(offset))
            {
                Interlocked.Increment(ref _leafReadCalls);
                _leafReadOffsets.Add(offset);
            }

            return base.ReadAsync(offset, destination, cancellationToken);
        }

        private bool IsLeafRead(long offset) =>
            offset >= _header.LeafDirectoriesOffset
            && offset - _header.LeafDirectoriesOffset < _header.LeafDirectoriesLength;
    }

    private sealed class FailOnceLeafReader(byte[] data) : CountingReader(data)
    {
        private readonly PmTilesHeader _header = PmTilesHeader.Parse(data);
        private int _leafReadCalls;
        private int _failed;

        internal int LeafReadCalls => Volatile.Read(ref _leafReadCalls);

        public override ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            if (offset >= _header.LeafDirectoriesOffset
                && offset - _header.LeafDirectoriesOffset < _header.LeafDirectoriesLength)
            {
                Interlocked.Increment(ref _leafReadCalls);
                if (Interlocked.Exchange(ref _failed, 1) == 0)
                {
                    throw new IOException("Synthetic leaf failure.");
                }
            }

            return base.ReadAsync(offset, destination, cancellationToken);
        }
    }

    private sealed class BlockingRangeReader(
        byte[] data,
        ManualResetEventSlim leafReadStarted,
        Task releaseLeafRead) : CountingReader(data)
    {
        private readonly PmTilesHeader _header = PmTilesHeader.Parse(data);
        private int _leafReadCalls;
        private int _blocked;

        internal int LeafReadCalls => Volatile.Read(ref _leafReadCalls);
        internal bool LeafReadCanceled { get; private set; }

        public override async ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            var isLeafRead = offset >= _header.LeafDirectoriesOffset
                && offset - _header.LeafDirectoriesOffset < _header.LeafDirectoriesLength;
            if (isLeafRead)
            {
                Interlocked.Increment(ref _leafReadCalls);
                if (Interlocked.Exchange(ref _blocked, 1) == 0)
                {
                    leafReadStarted.Set();
                    try
                    {
                        await releaseLeafRead.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        LeafReadCanceled = true;
                        throw;
                    }
                }
            }

            return await base.ReadAsync(offset, destination, cancellationToken);
        }
    }

    private sealed class BlockingTileReader(
        byte[] data,
        ManualResetEventSlim tileReadStarted,
        Task releaseTileRead)
        : CountingReader(data)
    {
        internal bool TileReadCanceled { get; private set; }
        private int _tileReadCancellationCount;

        internal int TileReadCancellationCount => Volatile.Read(ref _tileReadCancellationCount);

        public override async ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            if (offset > PmTilesHeader.SerializedLength)
            {
                tileReadStarted.Set();
                try
                {
                    await releaseTileRead.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    TileReadCanceled = true;
                    Interlocked.Increment(ref _tileReadCancellationCount);
                    throw;
                }
            }

            return await base.ReadAsync(offset, destination, cancellationToken);
        }
    }

    private sealed class DisposableTrackingReader(byte[] data) : CountingReader(data), IDisposable
    {
        internal bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }
}
