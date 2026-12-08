namespace Mosaica.Core.Http;

/// <summary>
/// Settings for <see cref="HttpMvtTileSource"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Independent of decoder limits.</b> Transfer size and decoder limits on
/// element count and recursion serve different purposes. Changing one must
/// not silently change the other. Only the defaults match.
/// </para>
/// </remarks>
internal sealed class HttpMvtTileSourceOptions
{
    /// <summary>Default limit (8 MiB).</summary>
    public const int DefaultMaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="maxResponseBytes">
    /// Maximum response body size in bytes, from 1 through <see cref="MaxAllowedResponseBytes"/>.
    /// Measured <b>after decompression</b> (see <see cref="HttpMvtTileSource"/>).
    /// </param>
    /// <remarks>
    /// See <see cref="MaxAllowedResponseBytes"/> for the <see cref="Array.MaxLength"/> cap.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxResponseBytes"/> is less than 1
    /// or exceeds <see cref="MaxAllowedResponseBytes"/>.
    /// </exception>
    public HttpMvtTileSourceOptions(int maxResponseBytes = DefaultMaxResponseBytes)
    {
        if (maxResponseBytes < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxResponseBytes), maxResponseBytes,
                "The response size limit must be at least 1 byte.");
        }

        if (maxResponseBytes > MaxAllowedResponseBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxResponseBytes), maxResponseBytes,
                $"The response size limit must not exceed {MaxAllowedResponseBytes}.");
        }

        MaxResponseBytes = maxResponseBytes;
    }

    /// <summary>
    /// Largest configurable limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The body must fit in one <see cref="byte"/> array.
    /// A limit above <see cref="Array.MaxLength"/> would be impossible to honor:
    /// <c>new byte[int.MaxValue]</c> throws <see cref="OutOfMemoryException"/>.
    /// </para>
    /// <para>
    /// The cap also lets the reader probe one byte beyond the limit.
    /// Allowing <see cref="int.MaxValue"/> would make <c>limit + 1</c> wrap negative.
    /// </para>
    /// </remarks>
    public static int MaxAllowedResponseBytes => Array.MaxLength - 1;

    /// <summary>Maximum accepted response body size in bytes.</summary>
    public int MaxResponseBytes { get; }

    /// <summary>Default settings.</summary>
    public static HttpMvtTileSourceOptions Default { get; } = new();
}
