namespace Mosaica.PmTiles;

/// <summary>Resource and cache limits used by <see cref="PmTilesTileSource"/>.</summary>
/// <remarks>
/// The limits are deliberately explicit because a PMTiles archive is an
/// untrusted input.  The decompressor and directory decoder enforce the same
/// limits before allocating or retaining data.
/// </remarks>
internal sealed class PmTilesTileSourceOptions
{
    /// <summary>Default compressed section limit (8 MiB).</summary>
    public const int DefaultMaxCompressedBytes = 8 * 1024 * 1024;

    /// <summary>Default decompressed tile limit (8 MiB).</summary>
    public const int DefaultMaxTileBytes = 8 * 1024 * 1024;

    /// <summary>Default decompressed directory limit (16 MiB).</summary>
    public const int DefaultMaxDirectoryBytes = 16 * 1024 * 1024;

    /// <summary>Default directory entry limit.</summary>
    public const int DefaultMaxDirectoryEntries = 2_000_000;

    /// <summary>Default varint length limit.</summary>
    public const int DefaultMaxVarintBytes = 10;

    /// <summary>Default maximum number of leaf levels followed below root.</summary>
    public const int DefaultMaxLeafDepth = 4;

    /// <summary>Default number of decompressed leaf directories retained.</summary>
    public const int DefaultMaxCachedLeafEntries = 64;

    /// <summary>Default decompressed leaf-directory cache budget (64 MiB).</summary>
    public const long DefaultMaxCachedLeafBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Creates options.  All size limits are applied before a buffer is read or
    /// retained; cache limits apply to decompressed leaf directories.
    /// </summary>
    public PmTilesTileSourceOptions(
        int maxCompressedBytes = DefaultMaxCompressedBytes,
        int maxTileBytes = DefaultMaxTileBytes,
        int maxDirectoryBytes = DefaultMaxDirectoryBytes,
        int maxDirectoryEntries = DefaultMaxDirectoryEntries,
        int maxVarintBytes = DefaultMaxVarintBytes,
        int maxLeafDepth = DefaultMaxLeafDepth,
        int maxCachedLeafEntries = DefaultMaxCachedLeafEntries,
        long maxCachedLeafBytes = DefaultMaxCachedLeafBytes,
        bool wrapX = false)
    {
        MaxCompressedBytes = ValidateIntLimit(
            maxCompressedBytes,
            nameof(maxCompressedBytes),
            PmTilesDecompressor.MaxCompressedBytes);
        MaxTileBytes = ValidateIntLimit(
            maxTileBytes,
            nameof(maxTileBytes),
            PmTilesDecompressor.MaxTileBytes);
        MaxDirectoryBytes = ValidateIntLimit(
            maxDirectoryBytes,
            nameof(maxDirectoryBytes),
            PmTilesDecompressor.MaxDirectoryBytes);
        MaxDirectoryEntries = ValidateIntLimit(
            maxDirectoryEntries,
            nameof(maxDirectoryEntries),
            PmTilesDirectory.MaxEntryCount);
        MaxVarintBytes = ValidateIntLimit(maxVarintBytes, nameof(maxVarintBytes), Varint.MaxBytes);
        MaxLeafDepth = ValidateIntLimit(maxLeafDepth, nameof(maxLeafDepth), DefaultMaxLeafDepth);

        if (maxCachedLeafEntries < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCachedLeafEntries),
                maxCachedLeafEntries,
                "The leaf cache entry limit must be at least one.");
        }

        if (maxCachedLeafBytes < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCachedLeafBytes),
                maxCachedLeafBytes,
                "The leaf cache byte limit must be at least one.");
        }

        MaxCachedLeafEntries = maxCachedLeafEntries;
        MaxCachedLeafBytes = maxCachedLeafBytes;
        WrapX = wrapX;
    }

    /// <summary>Maximum compressed tile or directory section size.</summary>
    public int MaxCompressedBytes { get; }

    /// <summary>Maximum decompressed tile payload size.</summary>
    public int MaxTileBytes { get; }

    /// <summary>Maximum decompressed directory size.</summary>
    public int MaxDirectoryBytes { get; }

    /// <summary>Maximum number of entries decoded from one directory.</summary>
    public int MaxDirectoryEntries { get; }

    /// <summary>Maximum number of bytes in one directory varint.</summary>
    public int MaxVarintBytes { get; }

    /// <summary>Maximum number of leaf-directory levels followed below root.</summary>
    public int MaxLeafDepth { get; }

    /// <summary>Maximum number of cached decompressed leaf directories.</summary>
    public int MaxCachedLeafEntries { get; }

    /// <summary>Maximum total bytes of cached decompressed leaf directories.</summary>
    public long MaxCachedLeafBytes { get; }

    /// <summary>Whether the descriptor permits horizontal world copies.</summary>
    public bool WrapX { get; }

    /// <summary>Default limits.</summary>
    public static PmTilesTileSourceOptions Default { get; } = new();

    private static int ValidateIntLimit(int value, string name, int maximum)
    {
        if (value < 1 || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                name,
                value,
                $"The {name} limit must be in the range [1, {maximum}].");
        }

        return value;
    }
}
