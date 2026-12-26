namespace Mosaica.PmTiles;

/// <summary>
/// Describes a transport failure whose retryability has already been classified.
/// </summary>
/// <remarks>
/// The exception derives from <see cref="IOException"/> so existing readers of
/// <see cref="PmTilesTileSource"/> retain their transport-failure boundary.
/// HTTP-specific code sets <see cref="IsTransient"/>; the PMTiles layer maps the
/// value to a permanent or transient fetch result without knowing about HTTP.
/// </remarks>
internal sealed class PmTilesTransportException : IOException
{
    /// <summary>
    /// Creates a classified transport failure.
    /// </summary>
    /// <param name="message">A non-empty description of the failure.</param>
    /// <param name="isTransient">Whether retrying may recover the failure.</param>
    /// <param name="innerException">The underlying transport exception, if any.</param>
    public PmTilesTransportException(
        string message,
        bool isTransient,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("The message must not be empty.", nameof(message));
        }

        IsTransient = isTransient;
    }

    internal int? HttpStatusCode { get; init; }

    /// <summary>Whether the transport failure is eligible for retry.</summary>
    public bool IsTransient { get; }
}
