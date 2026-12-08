namespace Mosaica.Core.Sources;

/// <summary>Capacity and expiration settings for the in-memory tile cache.</summary>
internal sealed class CachingMvtTileSourceOptions
{
    public const long DefaultMaxPayloadBytes = 64L * 1024 * 1024;
    public const int DefaultMaxEntries = 4096;
    public static TimeSpan DefaultDataTtl => TimeSpan.FromHours(1);
    public static TimeSpan DefaultNoDataTtl => TimeSpan.FromMinutes(5);
    public static CachingMvtTileSourceOptions Default { get; } = new();

    public CachingMvtTileSourceOptions(
        long maxPayloadBytes = DefaultMaxPayloadBytes,
        int maxEntries = DefaultMaxEntries,
        TimeSpan? dataTtl = null,
        TimeSpan? noDataTtl = null,
        TimeProvider? timeProvider = null)
    {
        if (maxPayloadBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes));
        if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        DataTtl = ValidateTtl(dataTtl ?? DefaultDataTtl, nameof(dataTtl));
        NoDataTtl = ValidateTtl(noDataTtl ?? DefaultNoDataTtl, nameof(noDataTtl));
        MaxPayloadBytes = maxPayloadBytes;
        MaxEntries = maxEntries;
        TimeProvider = timeProvider ?? TimeProvider.System;
    }

    public long MaxPayloadBytes { get; }
    public int MaxEntries { get; }
    public TimeSpan DataTtl { get; }
    public TimeSpan NoDataTtl { get; }
    public TimeProvider TimeProvider { get; }

    private static TimeSpan ValidateTtl(TimeSpan value, string parameterName)
    {
        if (value == Timeout.InfiniteTimeSpan) return value;
        if (value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(parameterName);
        return value;
    }
}
