using System.Buffers.Binary;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.PmTiles;

/// <summary>
/// The fixed 127-byte PMTiles v3 header.
/// </summary>
public sealed class PmTilesHeader
{
    /// <summary>The serialized PMTiles v3 header length.</summary>
    public const int SerializedLength = 127;

    /// <summary>The PMTiles specification version.</summary>
    public byte SpecVersion { get; }

    /// <summary>Offset of the compressed root directory.</summary>
    public long RootDirectoryOffset { get; }

    /// <summary>Length of the compressed root directory.</summary>
    public long RootDirectoryLength { get; }

    /// <summary>Offset of the JSON metadata section.</summary>
    public long JsonMetadataOffset { get; }

    /// <summary>Length of the JSON metadata section.</summary>
    public long JsonMetadataLength { get; }

    /// <summary>Offset of the compressed leaf-directory section.</summary>
    public long LeafDirectoriesOffset { get; }

    /// <summary>Length of the compressed leaf-directory section.</summary>
    public long LeafDirectoriesLength { get; }

    /// <summary>Offset of the tile-data section.</summary>
    public long TileDataOffset { get; }

    /// <summary>Length of the tile-data section.</summary>
    public long TileDataLength { get; }

    /// <summary>Number of addressed tiles, including run lengths.</summary>
    public long NumAddressedTiles { get; }

    /// <summary>Number of directory entries.</summary>
    public long NumTileEntries { get; }

    /// <summary>Number of distinct tile contents.</summary>
    public long NumTileContents { get; }

    /// <summary>Whether the archive is clustered.</summary>
    public bool Clustered { get; }

    /// <summary>Compression used for root and leaf directories.</summary>
    public PmTilesCompression InternalCompression { get; }

    /// <summary>Compression used for tile contents.</summary>
    public PmTilesCompression TileCompression { get; }

    /// <summary>The archive tile type. Stage 2 accepts MVT only.</summary>
    public PmTilesTileType TileType { get; }

    /// <summary>Minimum tile zoom.</summary>
    public int MinZoom { get; }

    /// <summary>Maximum tile zoom.</summary>
    public int MaxZoom { get; }

    /// <summary>Minimum longitude in degrees.</summary>
    public double MinLongitude { get; }

    /// <summary>Minimum latitude in degrees.</summary>
    public double MinLatitude { get; }

    /// <summary>Maximum longitude in degrees.</summary>
    public double MaxLongitude { get; }

    /// <summary>Maximum latitude in degrees.</summary>
    public double MaxLatitude { get; }

    /// <summary>Geographic bounds, or <see langword="null"/> when all four values are zero.</summary>
    public GeoBounds? Bounds { get; }

    /// <summary>Recommended center zoom.</summary>
    public int CenterZoom { get; }

    /// <summary>Recommended center longitude in degrees.</summary>
    public double CenterLongitude { get; }

    /// <summary>Recommended center latitude in degrees.</summary>
    public double CenterLatitude { get; }

    /// <summary>Recommended center coordinate.</summary>
    public LngLat Center => new(CenterLongitude, CenterLatitude);

    private PmTilesHeader(
        byte specVersion,
        long rootDirectoryOffset,
        long rootDirectoryLength,
        long jsonMetadataOffset,
        long jsonMetadataLength,
        long leafDirectoriesOffset,
        long leafDirectoriesLength,
        long tileDataOffset,
        long tileDataLength,
        long numAddressedTiles,
        long numTileEntries,
        long numTileContents,
        bool clustered,
        PmTilesCompression internalCompression,
        PmTilesCompression tileCompression,
        PmTilesTileType tileType,
        int minZoom,
        int maxZoom,
        double minLongitude,
        double minLatitude,
        double maxLongitude,
        double maxLatitude,
        GeoBounds? bounds,
        int centerZoom,
        double centerLongitude,
        double centerLatitude)
    {
        SpecVersion = specVersion;
        RootDirectoryOffset = rootDirectoryOffset;
        RootDirectoryLength = rootDirectoryLength;
        JsonMetadataOffset = jsonMetadataOffset;
        JsonMetadataLength = jsonMetadataLength;
        LeafDirectoriesOffset = leafDirectoriesOffset;
        LeafDirectoriesLength = leafDirectoriesLength;
        TileDataOffset = tileDataOffset;
        TileDataLength = tileDataLength;
        NumAddressedTiles = numAddressedTiles;
        NumTileEntries = numTileEntries;
        NumTileContents = numTileContents;
        Clustered = clustered;
        InternalCompression = internalCompression;
        TileCompression = tileCompression;
        TileType = tileType;
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        MinLongitude = minLongitude;
        MinLatitude = minLatitude;
        MaxLongitude = maxLongitude;
        MaxLatitude = maxLatitude;
        Bounds = bounds;
        CenterZoom = centerZoom;
        CenterLongitude = centerLongitude;
        CenterLatitude = centerLatitude;
    }

    /// <summary>Parses and validates a PMTiles v3 header.</summary>
    /// <param name="source">At least 127 bytes beginning at the archive start.</param>
    /// <exception cref="PmTilesArchiveException">The header is malformed or unsupported.</exception>
    public static PmTilesHeader Parse(ReadOnlySpan<byte> source)
    {
        if (source.Length < SerializedLength)
        {
            throw new PmTilesArchiveException(
                $"The PMTiles header is truncated: expected {SerializedLength} bytes.");
        }

        ReadOnlySpan<byte> magic = "PMTiles"u8;
        if (!source[..magic.Length].SequenceEqual(magic))
        {
            throw new PmTilesArchiveException("The PMTiles magic is invalid.");
        }

        var version = source[7];
        if (version != 3)
        {
            throw new PmTilesArchiveException($"Unsupported PMTiles specification version: {version}.");
        }

        var rootOffset = ReadLong(source, 8, "root directory offset");
        var rootLength = ReadLong(source, 16, "root directory length");
        var metadataOffset = ReadLong(source, 24, "metadata offset");
        var metadataLength = ReadLong(source, 32, "metadata length");
        var leafOffset = ReadLong(source, 40, "leaf directory offset");
        var leafLength = ReadLong(source, 48, "leaf directory length");
        var tileOffset = ReadLong(source, 56, "tile data offset");
        var tileLength = ReadLong(source, 64, "tile data length");
        var addressedTiles = ReadLong(source, 72, "addressed tile count");
        var tileEntries = ReadLong(source, 80, "tile entry count");
        var tileContents = ReadLong(source, 88, "tile content count");

        ValidateSection("root directory", rootOffset, rootLength, requireData: true);
        ValidateSection("metadata", metadataOffset, metadataLength, requireData: false);
        ValidateSection("leaf directory", leafOffset, leafLength, requireData: false);
        ValidateSection("tile data", tileOffset, tileLength, requireData: false);

        if (rootOffset < SerializedLength)
        {
            throw new PmTilesArchiveException("The root directory starts inside the header.");
        }

        var rootEnd = CheckedEnd(rootOffset, rootLength, "root directory");
        if (rootEnd > 16 * 1024)
        {
            throw new PmTilesArchiveException(
                "The root directory does not fit in the first 16 KiB of the archive.");
        }

        if (tileEntries > 2_000_000)
        {
            throw new PmTilesArchiveException("The directory entry count exceeds the parser limit.");
        }

        var clusteredByte = source[96];
        if (clusteredByte > 1)
        {
            throw new PmTilesArchiveException("The clustered flag is not 0 or 1.");
        }

        var internalCompression = ReadCompression(source[97], "internal");
        var tileCompression = ReadCompression(source[98], "tile");
        var tileType = (PmTilesTileType)source[99];
        if (tileType != PmTilesTileType.Mvt)
        {
            throw new PmTilesArchiveException(
                $"Unsupported PMTiles tile type: {(byte)tileType}.");
        }

        var minZoom = source[100];
        var maxZoom = source[101];
        if (minZoom > maxZoom || maxZoom > PmTilesTileId.MaxZoom)
        {
            throw new PmTilesArchiveException("The PMTiles zoom range is invalid.");
        }

        var minLongitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[102..]));
        var minLatitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[106..]));
        var maxLongitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[110..]));
        var maxLatitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[114..]));
        if (minLongitude > maxLongitude || minLatitude > maxLatitude)
        {
            throw new PmTilesArchiveException(
                "The PMTiles geographic bounds have reversed minimum and maximum coordinates.");
        }

        GeoBounds? bounds = null;
        if (minLongitude != 0 || minLatitude != 0 || maxLongitude != 0 || maxLatitude != 0)
        {
            try
            {
                bounds = new GeoBounds(minLongitude, minLatitude, maxLongitude, maxLatitude);
            }
            catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
            {
                throw new PmTilesArchiveException("The PMTiles geographic bounds are invalid.", ex);
            }
        }

        var centerZoom = source[118];
        if (centerZoom > PmTilesTileId.MaxZoom)
        {
            throw new PmTilesArchiveException("The PMTiles center zoom is invalid.");
        }

        var centerLongitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[119..]));
        var centerLatitude = E7ToDegrees(BinaryPrimitives.ReadInt32LittleEndian(source[123..]));
        if (centerLongitude < -180 || centerLongitude > 180
            || centerLatitude < -90 || centerLatitude > 90)
        {
            throw new PmTilesArchiveException("The PMTiles center coordinate is invalid.");
        }

        return new PmTilesHeader(
            version,
            rootOffset,
            rootLength,
            metadataOffset,
            metadataLength,
            leafOffset,
            leafLength,
            tileOffset,
            tileLength,
            addressedTiles,
            tileEntries,
            tileContents,
            clusteredByte != 0,
            internalCompression,
            tileCompression,
            tileType,
            minZoom,
            maxZoom,
            minLongitude,
            minLatitude,
            maxLongitude,
            maxLatitude,
            bounds,
            centerZoom,
            centerLongitude,
            centerLatitude);
    }

    private static long ReadLong(ReadOnlySpan<byte> source, int offset, string field)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(source[offset..]);
        if (value > long.MaxValue)
        {
            throw new PmTilesArchiveException($"The {field} does not fit in Int64.");
        }

        return (long)value;
    }

    private static PmTilesCompression ReadCompression(byte value, string field)
    {
        var compression = (PmTilesCompression)value;
        if (compression is PmTilesCompression.Unknown or PmTilesCompression.Zstd)
        {
            throw new PmTilesArchiveException(
                $"Unsupported {field} compression: {value}.");
        }

        if (compression is not PmTilesCompression.None
            and not PmTilesCompression.Gzip
            and not PmTilesCompression.Brotli)
        {
            throw new PmTilesArchiveException($"Unknown {field} compression: {value}.");
        }

        return compression;
    }

    private static void ValidateSection(string name, long offset, long length, bool requireData)
    {
        if (offset < 0 || length < 0)
        {
            throw new PmTilesArchiveException($"The {name} section has a negative range.");
        }

        if (requireData && length == 0)
        {
            throw new PmTilesArchiveException($"The {name} section is empty.");
        }

        if (length > 0 && offset < SerializedLength)
        {
            throw new PmTilesArchiveException($"The {name} section starts inside the header.");
        }

        _ = CheckedEnd(offset, length, name);
    }

    private static long CheckedEnd(long offset, long length, string name)
    {
        try
        {
            return checked(offset + length);
        }
        catch (OverflowException ex)
        {
            throw new PmTilesArchiveException($"The {name} section range overflows.", ex);
        }
    }

    private static double E7ToDegrees(int value) => value / 10_000_000.0;
}
