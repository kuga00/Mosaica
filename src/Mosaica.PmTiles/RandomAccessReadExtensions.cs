namespace Mosaica.PmTiles;

/// <summary>Safe exact and bounded reads for <see cref="IRandomAccessReader"/>.</summary>
internal static class RandomAccessReadExtensions
{
    /// <summary>
    /// Reads until the destination is full or the resource ends.
    /// </summary>
    public static async ValueTask<int> ReadAtMostAsync(
        this IRandomAccessReader reader,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset must be non-negative.");
        }

        var total = 0;
        while (total < destination.Length)
        {
            long readOffset;
            try
            {
                readOffset = checked(offset + total);
            }
            catch (OverflowException ex)
            {
                throw new PmTilesArchiveException("The read offset overflowed.", ex);
            }

            var read = await reader
                .ReadAsync(readOffset, destination[total..], cancellationToken)
                .ConfigureAwait(false);

            if (read < 0 || read > destination.Length - total)
            {
                throw new PmTilesArchiveException(
                    $"The reader returned an invalid byte count ({read}).");
            }

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>Reads exactly the destination length or throws on truncation.</summary>
    public static async ValueTask ReadExactAsync(
        this IRandomAccessReader reader,
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        var read = await reader
            .ReadAtMostAsync(offset, destination, cancellationToken)
            .ConfigureAwait(false);

        if (read != destination.Length)
        {
            throw new PmTilesArchiveException(
                $"The resource ended after {read} of {destination.Length} requested bytes.");
        }
    }
}
