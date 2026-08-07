namespace Mosaica.PmTiles.Tests;

public sealed class RandomAccessReadExtensionsTests
{
    [Fact]
    public async Task ReadExactReadsTheRequestedRange()
    {
        var reader = new ChunkedReader([1, 2, 3, 4], 4);
        var destination = new byte[4];

        await reader.ReadExactAsync(0, destination, CancellationToken.None);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, destination);
    }

    [Fact]
    public async Task CancellationIsPropagatedAsOperationCanceledException()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var reader = new ChunkedReader([1], 1);

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadExactAsync(0, new byte[1], cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task TimeoutIsNotTranslatedToCancellation()
    {
        var reader = new TimeoutReader();

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await reader.ReadExactAsync(0, new byte[1], CancellationToken.None));
    }

    [Fact]
    public async Task ReadAtMostReturnsShortAtEnd()
    {
        var reader = new ChunkedReader([1, 2], 2);
        var destination = new byte[4];

        var count = await reader.ReadAtMostAsync(0, destination, CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(new byte[] { 1, 2, 0, 0 }, destination);
    }

    [Fact]
    public async Task ReadExactRejectsTruncation()
    {
        var reader = new ChunkedReader([1], 1);

        await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await reader.ReadExactAsync(0, new byte[2], CancellationToken.None));
    }

    [Fact]
    public async Task InvalidReaderCountIsRejected()
    {
        var reader = new InvalidCountReader();

        await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await reader.ReadAtMostAsync(0, new byte[2], CancellationToken.None));
    }

    [Fact]
    public async Task OffsetOverflowIsRejected()
    {
        var reader = new OverflowReader();

        await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await reader.ReadAtMostAsync(long.MaxValue, new byte[2], CancellationToken.None));
    }

    private sealed class ChunkedReader(byte[] data, int chunkSize) : IRandomAccessReader
    {
        public ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var count = Math.Min(Math.Min(chunkSize, destination.Length), data.Length - checked((int)offset));
            data.AsMemory(checked((int)offset), count).CopyTo(destination);
            return ValueTask.FromResult(count);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(data.Length);
    }

    private sealed class InvalidCountReader : IRandomAccessReader
    {
        public ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(destination.Length + 1);

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(0);
    }

    private sealed class OverflowReader : IRandomAccessReader
    {
        private int _calls;

        public ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                destination.Span[0] = 1;
                return ValueTask.FromResult(1);
            }

            return ValueTask.FromResult(0);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(long.MaxValue);
    }

    private sealed class TimeoutReader : IRandomAccessReader
    {
        public ValueTask<int> ReadAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken) =>
            throw new TimeoutException("test timeout");

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(1);
    }
}
