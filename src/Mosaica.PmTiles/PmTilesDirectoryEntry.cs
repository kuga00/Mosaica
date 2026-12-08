namespace Mosaica.PmTiles;

/// <summary>A decoded PMTiles directory entry.</summary>
internal readonly record struct PmTilesDirectoryEntry(
    long TileId,
    long Offset,
    long Length,
    long RunLength)
{
    /// <summary>Whether this entry points to a leaf directory.</summary>
    public bool IsLeaf => RunLength == 0;

    /// <summary>
    /// Whether this tile-data entry contains the supplied tile id.
    /// Leaf pointers are directory references rather than tile-data runs, so
    /// they are intentionally not considered to contain any tile here.
    /// </summary>
    public bool Contains(long tileId) =>
        tileId >= TileId && tileId - TileId < RunLength;
}
