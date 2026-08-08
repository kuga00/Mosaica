using System.Reflection;
using Microsoft.Win32.SafeHandles;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.PmTiles;
using Mosaica.PmTiles.Io;

namespace Mosaica.PmTiles.Io.Tests;

public sealed class FileRandomAccessReaderTests
{
    [Fact]
    public async Task OpensRealArchiveAndFetchesThroughPmTilesTileSource()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(1, 1)
            .AddTile(1, 0, 0, [1, 2, 3, 4])
            .Build();
        var path = NewTempPath();

        try
        {
            File.WriteAllBytes(path, archive);
            using var reader = FileRandomAccessReader.Open(path);
            Assert.Equal((long)archive.Length, await reader.GetLengthAsync(CancellationToken.None));

            await using var source = await PmTilesTileSource.OpenAsync(
                reader,
                "file-e2e",
                CancellationToken.None);
            var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

            var data = Assert.IsType<MvtFetchResult.Data>(result);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, data.Payload.ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SameHandleSupportsParallelReadsAtDifferentOffsets()
    {
        const int blockSize = 4096;
        const int blockCount = 32;
        var bytes = new byte[blockSize * blockCount];
        for (var index = 0; index < blockCount; index++)
        {
            bytes.AsSpan(index * blockSize, blockSize).Fill(checked((byte)(index + 1)));
        }

        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, bytes);
            using var reader = FileRandomAccessReader.Open(path);

            var reads = Enumerable.Range(0, blockCount).Select(async index =>
            {
                var destination = new byte[blockSize];
                var count = await reader.ReadAsync(
                    checked((long)index * blockSize),
                    destination,
                    CancellationToken.None);

                Assert.Equal(blockSize, count);
                Assert.All(destination, value => Assert.Equal(checked((byte)(index + 1)), value));
            });

            await Task.WhenAll(reads);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadCrossingEndReturnsShortRead()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [10, 20, 30, 40, 50]);
            using var reader = FileRandomAccessReader.Open(path);
            var destination = new byte[8];

            var count = await reader.ReadAsync(3, destination, CancellationToken.None);

            Assert.Equal(2, count);
            Assert.Equal(new byte[] { 40, 50 }, destination[..count]);
            Assert.All(destination[count..], value => Assert.Equal(0, value));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadCompletelyOutsideFileReturnsZero()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            using var reader = FileRandomAccessReader.Open(path);

            var count = await reader.ReadAsync(100, new byte[4], CancellationToken.None);

            Assert.Equal(0, count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadExactlyAtEndReturnsZero()
    {
        var path = NewTempPath();
        try
        {
            var bytes = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(path, bytes);
            using var reader = FileRandomAccessReader.Open(path);

            var count = await reader.ReadAsync(bytes.Length, new byte[4], CancellationToken.None);

            Assert.Equal(0, count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadWithPreCanceledTokenThrowsOperationCanceledException()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1]);
            using var reader = FileRandomAccessReader.Open(path);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await reader.ReadAsync(0, Memory<byte>.Empty, cancellation.Token));

            Assert.Equal(cancellation.Token, exception.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GetLengthWithPreCanceledTokenThrowsOperationCanceledException()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1]);
            using var reader = FileRandomAccessReader.Open(path);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await reader.GetLengthAsync(cancellation.Token));

            Assert.Equal(cancellation.Token, exception.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DisposedReaderRejectsRead()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1]);
            var reader = FileRandomAccessReader.Open(path);
            reader.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await reader.ReadAsync(0, new byte[1], CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NegativeOffsetIsRejected()
    {
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1]);
            using var reader = FileRandomAccessReader.Open(path);

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                reader.ReadAsync(-1, new byte[1], CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingFileExceptionIsPropagated()
    {
        var path = NewTempPath();

        Assert.Throws<FileNotFoundException>(() => FileRandomAccessReader.Open(path));
    }

    [Fact]
    public void OpenUsesAnAsynchronousSafeFileHandleOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Unix regular files correctly report IsAsync=false; RandomAccess.ReadAsync
        // uses the thread pool and pread there. Windows requires an asynchronous handle.
        var path = NewTempPath();
        try
        {
            File.WriteAllBytes(path, [1]);
            using var reader = FileRandomAccessReader.Open(path);
            var field = typeof(FileRandomAccessReader).GetField(
                "_handle",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var handle = Assert.IsType<SafeFileHandle>(field?.GetValue(reader));

            Assert.True(handle.IsAsync);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string NewTempPath() => Path.Combine(
        Path.GetTempPath(),
        $"mosaica-pmtiles-{Guid.NewGuid():N}.pmtiles");
}
