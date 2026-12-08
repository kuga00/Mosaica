namespace Mosaica.Style.Http;

internal sealed class TileJsonLoaderOptions
{
    public const int DefaultMaxResponseBytes = 1_048_576;
    public const int DefaultMaxDepth = 32;
    public const int DefaultMaxStringLength = 262_144;
    public const int DefaultMaxRedirects = 5;

    public static TimeSpan DefaultRequestTimeout { get; } = TimeSpan.FromSeconds(30);
    public static TileJsonLoaderOptions Default { get; } = new();

    public TileJsonLoaderOptions(
        int maxResponseBytes = DefaultMaxResponseBytes,
        int maxDepth = DefaultMaxDepth,
        int maxStringLength = DefaultMaxStringLength,
        int maxRedirects = DefaultMaxRedirects,
        TimeSpan? requestTimeout = null)
    {
        if (maxResponseBytes is < 1 or > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(maxResponseBytes));
        if (maxDepth is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(maxDepth));
        if (maxStringLength is < 1 or > 1_048_576)
            throw new ArgumentOutOfRangeException(nameof(maxStringLength));
        if (maxRedirects is < 0 or > 20)
            throw new ArgumentOutOfRangeException(nameof(maxRedirects));

        var effectiveTimeout = requestTimeout ?? DefaultRequestTimeout;
        if (effectiveTimeout <= TimeSpan.Zero || effectiveTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        MaxResponseBytes = maxResponseBytes;
        MaxDepth = maxDepth;
        MaxStringLength = maxStringLength;
        MaxRedirects = maxRedirects;
        RequestTimeout = effectiveTimeout;
    }

    public int MaxResponseBytes { get; }
    public int MaxDepth { get; }
    public int MaxStringLength { get; }
    public int MaxRedirects { get; }
    public TimeSpan RequestTimeout { get; }
}
