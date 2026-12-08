namespace Mosaica.PmTiles;

/// <summary>Compression identifiers used by PMTiles v3.</summary>
internal enum PmTilesCompression : byte
{
    Unknown = 0,
    None = 1,
    Gzip = 2,
    Brotli = 3,
    Zstd = 4,
}
