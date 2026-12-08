namespace Mosaica.PmTiles;

/// <summary>
/// Reads independent byte ranges from a resource without exposing a stateful stream.
/// </summary>
/// <remarks>
/// A short read is only an end-of-resource indication. Implementations must not
/// return a short read for an intermediate transport chunk. Implementations
/// must observe the supplied cancellation token, propagate cancellation as an
/// <see cref="OperationCanceledException"/>, and allow the operation to settle
/// promptly when the caller's lifetime token is canceled. A transport timeout
/// is an I/O failure and must not be represented as an
/// <see cref="OperationCanceledException"/> unless that caller token was also
/// canceled. Implementations must not retain the caller's token after return.
/// </remarks>
internal interface IRandomAccessReader
{
    /// <summary>Reads at <paramref name="offset"/> into the supplied buffer.</summary>
    /// <param name="offset">A non-negative byte offset.</param>
    /// <param name="destination">The destination buffer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of bytes read, possibly less only at the resource end.</returns>
    ValueTask<int> ReadAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken);

    /// <summary>Returns the resource length when it is known.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The length, or <see langword="null"/> when unknown.</returns>
    ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken);
}
