using Microsoft.Win32.SafeHandles;
using Mosaica.PmTiles;

namespace Mosaica.PmTiles.Io;

/// <summary>
/// Reads a local file through offset-based asynchronous I/O.
/// </summary>
internal sealed class FileRandomAccessReader : IRandomAccessReader, IDisposable
{
    private readonly SafeFileHandle _handle;
    private int _disposed;

    private FileRandomAccessReader(SafeFileHandle handle) => _handle = handle;

    /// <summary>Opens an existing file for random asynchronous reads.</summary>
    public static FileRandomAccessReader Open(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.Asynchronous);
        return new FileRandomAccessReader(handle);
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                offset,
                "Offset must be non-negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ReadCoreAsync(offset, destination, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<long?>(RandomAccess.GetLength(_handle));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _handle.Dispose();
        }
    }

    private async ValueTask<int> ReadCoreAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long readOffset;
            try
            {
                readOffset = checked(offset + total);
            }
            catch (OverflowException ex)
            {
                throw new PmTilesArchiveException("The read offset overflowed.", ex);
            }

            var read = await RandomAccess.ReadAsync(
                    _handle,
                    destination[total..],
                    readOffset,
                    cancellationToken)
                .ConfigureAwait(false);
            if (read < 0 || read > destination.Length - total)
            {
                throw new PmTilesArchiveException(
                    $"The file reader returned an invalid byte count ({read}).");
            }

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FileRandomAccessReader));
        }
    }
}
