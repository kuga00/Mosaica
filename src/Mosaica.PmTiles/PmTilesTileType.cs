namespace Mosaica.PmTiles;

/// <summary>Tile payload formats defined by PMTiles v3.</summary>
internal enum PmTilesTileType : byte
{
    Unknown = 0,
    Mvt = 1,
    Png = 2,
    Jpeg = 3,
    Webp = 4,
    Avif = 5,
    Mlt = 6,
}
