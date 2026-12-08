using Mosaica.Core;

namespace Mosaica.PmTiles;

/// <summary>
/// A fully decoded PMTiles directory. Offset decoding is eager because each
/// offset may depend on the previous entry's length.
/// </summary>
internal sealed class PmTilesDirectory
{
    internal const int MaxEntryCount = 2_000_000;

    private readonly PmTilesDirectoryEntry[] _entries;

    /// <summary>The decoded entries in ascending tile-id order.</summary>
    public IReadOnlyList<PmTilesDirectoryEntry> Entries => _entries;

    /// <summary>The number of decoded entries.</summary>
    public int Count => _entries.Length;

    /// <summary>Creates a directory from already decoded, sorted entries.</summary>
    /// <exception cref="ArgumentNullException">The entries collection is null.</exception>
    /// <exception cref="ArgumentException">The entries are malformed or unsorted.</exception>
    private PmTilesDirectory(PmTilesDirectoryEntry[] entries) => _entries = entries;

    /// <summary>Decodes an uncompressed PMTiles directory blob.</summary>
    /// <exception cref="PmTilesArchiveException">The directory is malformed.</exception>
    public static PmTilesDirectory Parse(ReadOnlySpan<byte> source) =>
        Parse(source, MaxEntryCount, Varint.MaxBytes);

    internal static PmTilesDirectory Parse(
        ReadOnlySpan<byte> source,
        int maxEntryCount,
        int maxVarintBytes)
    {
        if (maxEntryCount < 1 || maxEntryCount > MaxEntryCount)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntryCount));
        }

        if (maxVarintBytes < 1 || maxVarintBytes > Varint.MaxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxVarintBytes));
        }

        var index = 0;
        var countValue = Varint.Read(source, ref index, maxVarintBytes);
        if (countValue == 0)
        {
            throw new PmTilesArchiveException("A PMTiles directory must contain an entry.");
        }

        if (countValue > (ulong)maxEntryCount)
        {
            throw new PmTilesArchiveException("The PMTiles directory exceeds the entry limit.");
        }

        var count = checked((int)countValue);
        var tileIds = new long[count];
        var runLengths = new long[count];
        var lengths = new long[count];
        var offsets = new long[count];

        var previousTileId = -1L;
        for (var i = 0; i < count; i++)
        {
            var delta = ToLong(Varint.Read(source, ref index, maxVarintBytes), "tile id delta");
            long tileId;
            try
            {
                tileId = checked(i == 0 ? delta : previousTileId + delta);
            }
            catch (OverflowException ex)
            {
                throw new PmTilesArchiveException("The tile id delta overflows.", ex);
            }

            if (tileId < 0 || (i > 0 && tileId <= previousTileId))
            {
                throw new PmTilesArchiveException("Directory tile ids must be strictly ascending.");
            }

            tileIds[i] = tileId;
            previousTileId = tileId;
        }

        for (var i = 0; i < count; i++)
        {
            runLengths[i] = ToLong(Varint.Read(source, ref index, maxVarintBytes), "run length");
        }

        for (var i = 0; i < count; i++)
        {
            lengths[i] = ToLong(Varint.Read(source, ref index, maxVarintBytes), "entry length");
            if (lengths[i] <= 0)
            {
                throw new PmTilesArchiveException(
                    "A PMTiles directory entry length must be greater than zero.");
            }
        }

        for (var i = 0; i < count; i++)
        {
            var encoded = Varint.Read(source, ref index, maxVarintBytes);
            try
            {
                if (i > 0 && encoded == 0)
                {
                    offsets[i] = checked(offsets[i - 1] + lengths[i - 1]);
                }
                else
                {
                    if (encoded == 0)
                    {
                        throw new PmTilesArchiveException(
                            "The first directory offset cannot use the zero continuation value.");
                    }

                    offsets[i] = checked(ToLong(encoded, "entry offset") - 1);
                }
            }
            catch (OverflowException ex)
            {
                throw new PmTilesArchiveException("The directory offset overflows.", ex);
            }

            if (offsets[i] < 0)
            {
                throw new PmTilesArchiveException("A directory offset is negative.");
            }

            if (runLengths[i] > 0)
            {
                try
                {
                    _ = checked(tileIds[i] + runLengths[i]);
                }
                catch (OverflowException ex)
                {
                    throw new PmTilesArchiveException("A directory run end overflows.", ex);
                }
            }
        }

        if (index != source.Length)
        {
            throw new PmTilesArchiveException("The PMTiles directory has trailing bytes.");
        }

        var entries = new PmTilesDirectoryEntry[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = new PmTilesDirectoryEntry(
                tileIds[i], offsets[i], lengths[i], runLengths[i]);
        }

        return new PmTilesDirectory(entries);
    }

    /// <summary>
    /// Finds a tile entry or leaf pointer using PMTiles' predecessor search.
    /// </summary>
    public PmTilesDirectoryEntry? Find(long tileId)
    {
        if (tileId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileId), tileId, "Tile id must be non-negative.");
        }

        var lower = 0;
        var upper = _entries.Length - 1;
        while (lower <= upper)
        {
            var middle = lower + ((upper - lower) >> 1);
            var entry = _entries[middle];
            if (tileId == entry.TileId)
            {
                return entry;
            }

            if (tileId < entry.TileId)
            {
                upper = middle - 1;
            }
            else
            {
                lower = middle + 1;
            }
        }

        if (upper < 0)
        {
            return null;
        }

        var predecessor = _entries[upper];
        if (predecessor.IsLeaf)
        {
            // A leaf pointer represents a whole directory blob; its tile-id
            // range is intentionally not checked at this level.
            return predecessor;
        }

        return predecessor.Contains(tileId) ? predecessor : null;
    }

    /// <summary>Finds the entry for a canonical tile identifier.</summary>
    public PmTilesDirectoryEntry? Find(TileId tile) =>
        Find(PmTilesTileId.ToTileId(tile));

    private static long ToLong(ulong value, string field)
    {
        if (value > long.MaxValue)
        {
            throw new PmTilesArchiveException($"The {field} does not fit in Int64.");
        }

        return (long)value;
    }
}
