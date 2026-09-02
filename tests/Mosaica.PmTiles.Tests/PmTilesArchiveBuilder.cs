using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.PmTiles.Tests;

/// <summary>
/// Deterministic test-only PMTiles v3 archive builder. It deliberately keeps
/// the fixture surface small and does not use time, randomness, or a dictionary.
/// </summary>
internal sealed class PmTilesArchiveBuilder
{
    private sealed record BuilderEntry(long TileId, long RunLength, byte[] Content);

    private readonly List<BuilderEntry> _entries = [];
    private string _magic = "PMTiles";
    private byte _specVersion = 3;
    private PmTilesCompression _internalCompression = PmTilesCompression.None;
    private PmTilesCompression _tileCompression = PmTilesCompression.None;
    private PmTilesTileType _tileType = PmTilesTileType.Mvt;
    private int _minZoom;
    private int _maxZoom = 14;
    private GeoBounds? _bounds;
    private bool _worldBoundsZero;
    private bool _forceLeafDirectories;
    private int _leafCount;
    private int? _truncateTo;
    private byte[] _metadata = [];

    internal PmTilesArchiveBuilder WithMagic(string magic)
    {
        ArgumentNullException.ThrowIfNull(magic);
        _magic = magic;
        return this;
    }

    internal PmTilesArchiveBuilder WithSpecVersion(byte version)
    {
        _specVersion = version;
        return this;
    }

    internal PmTilesArchiveBuilder WithInternalCompression(PmTilesCompression compression)
    {
        _internalCompression = compression;
        return this;
    }

    internal PmTilesArchiveBuilder WithTileCompression(PmTilesCompression compression)
    {
        _tileCompression = compression;
        return this;
    }

    internal PmTilesArchiveBuilder WithTileType(PmTilesTileType tileType)
    {
        _tileType = tileType;
        return this;
    }

    internal PmTilesArchiveBuilder WithZoomRange(int minZoom, int maxZoom)
    {
        _minZoom = minZoom;
        _maxZoom = maxZoom;
        return this;
    }

    internal PmTilesArchiveBuilder WithBounds(GeoBounds bounds)
    {
        _bounds = bounds;
        _worldBoundsZero = false;
        return this;
    }

    internal PmTilesArchiveBuilder WithBounds(
        double west,
        double south,
        double east,
        double north) => WithBounds(new GeoBounds(west, south, east, north));

    internal PmTilesArchiveBuilder WithWorldBoundsZero()
    {
        _bounds = null;
        _worldBoundsZero = true;
        return this;
    }

    internal PmTilesArchiveBuilder WithMetadata(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        _metadata = Encoding.UTF8.GetBytes(json);
        return this;
    }

    internal PmTilesArchiveBuilder WithMetadataBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _metadata = bytes.ToArray();
        return this;
    }

    internal PmTilesArchiveBuilder AddTile(TileId tile, byte[] content) =>
        AddRun(PmTilesTileId.ToTileId(tile), 1, content);

    internal PmTilesArchiveBuilder AddTile(int zoom, int x, int y, byte[] content) =>
        AddTile(new TileId(zoom, x, y), content);

    internal PmTilesArchiveBuilder AddRun(TileId firstTile, long runLength, byte[] content) =>
        AddRun(PmTilesTileId.ToTileId(firstTile), runLength, content);

    internal PmTilesArchiveBuilder AddRun(long tileId, long runLength, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (tileId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileId));
        }

        if (runLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runLength));
        }

        if (content.Length == 0)
        {
            throw new ArgumentException("A fixture tile must have non-empty content.", nameof(content));
        }

        _entries.Add(new BuilderEntry(tileId, runLength, content.ToArray()));
        return this;
    }

    internal PmTilesArchiveBuilder ForceLeafDirectories()
    {
        _forceLeafDirectories = true;
        _leafCount = 0;
        return this;
    }

    internal PmTilesArchiveBuilder ForceLeafDirectories(int leafCount)
    {
        if (leafCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(leafCount));
        }

        _forceLeafDirectories = true;
        _leafCount = leafCount;
        return this;
    }

    internal PmTilesArchiveBuilder TruncateTo(int length)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        _truncateTo = length;
        return this;
    }

    internal byte[] Build()
    {
        var entries = _entries
            .OrderBy(static entry => entry.TileId)
            .ToArray();

        for (var i = 1; i < entries.Length; i++)
        {
            if (entries[i].TileId <= entries[i - 1].TileId)
            {
                throw new InvalidOperationException("Fixture tile ids must be strictly ascending.");
            }
        }

        if (entries.Length == 0)
        {
            throw new InvalidOperationException("A fixture archive needs at least one entry.");
        }

        var tileBlobs = new byte[entries.Length][];
        var tileOffsets = new long[entries.Length];
        var tileOffset = 0L;
        for (var i = 0; i < entries.Length; i++)
        {
            tileBlobs[i] = Compress(entries[i].Content, _tileCompression);
            tileOffsets[i] = tileOffset;
            tileOffset = checked(tileOffset + tileBlobs[i].LongLength);
        }

        var tileData = tileBlobs.SelectMany(static blob => blob).ToArray();
        var rootEntries = new List<PmTilesDirectoryEntry>();
        var leafData = Array.Empty<byte>();

        if (_forceLeafDirectories)
        {
            var leafGroups = SplitLeaves(entries.Length);
            var leafBlobs = new List<byte[]>(leafGroups.Count);
            var leafOffset = 0L;
            foreach (var group in leafGroups)
            {
                var first = group.Start;
                var last = group.End;
                var leafEntries = new List<PmTilesDirectoryEntry>(last - first);
                for (var i = first; i < last; i++)
                {
                    leafEntries.Add(new PmTilesDirectoryEntry(
                        entries[i].TileId,
                        tileOffsets[i],
                        tileBlobs[i].LongLength,
                        entries[i].RunLength));
                }

                var encoded = EncodeDirectory(leafEntries);
                var compressed = Compress(encoded, _internalCompression);
                leafBlobs.Add(compressed);
                rootEntries.Add(new PmTilesDirectoryEntry(
                    entries[first].TileId,
                    leafOffset,
                    compressed.LongLength,
                    0));
                leafOffset = checked(leafOffset + compressed.LongLength);
            }

            leafData = leafBlobs.SelectMany(static blob => blob).ToArray();
        }
        else
        {
            for (var i = 0; i < entries.Length; i++)
            {
                rootEntries.Add(new PmTilesDirectoryEntry(
                    entries[i].TileId,
                    tileOffsets[i],
                    tileBlobs[i].LongLength,
                    entries[i].RunLength));
            }
        }

        var rootData = Compress(EncodeDirectory(rootEntries), _internalCompression);
        var metadataData = _metadata.Length == 0 ? [] : Compress(_metadata, _internalCompression);
        var rootOffset = PmTilesHeader.SerializedLength;
        var metadataOffset = checked(rootOffset + rootData.LongLength);
        var leafOffsetInArchive = checked(metadataOffset + metadataData.LongLength);
        var tileOffsetInArchive = checked(leafOffsetInArchive + leafData.LongLength);
        var output = new byte[checked((int)(tileOffsetInArchive + tileData.LongLength))];
        WriteHeader(
            output,
            rootOffset,
            rootData.LongLength,
            metadataOffset,
            metadataData.LongLength,
            leafOffsetInArchive,
            leafData.LongLength,
            tileOffsetInArchive,
            tileData.LongLength,
            entries,
            _bounds);

        rootData.CopyTo(output, (int)rootOffset);
        metadataData.CopyTo(output, (int)metadataOffset);
        leafData.CopyTo(output, (int)leafOffsetInArchive);
        tileData.CopyTo(output, (int)tileOffsetInArchive);

        if (_truncateTo is { } truncate)
        {
            return output[..Math.Min(truncate, output.Length)];
        }

        return output;
    }

    private List<(int Start, int End)> SplitLeaves(int entryCount)
    {
        var leafCount = _leafCount > 0
            ? Math.Min(_leafCount, entryCount)
            : Math.Max(2, (entryCount + 1) / 2);
        var groupSize = (entryCount + leafCount - 1) / leafCount;
        var groups = new List<(int Start, int End)>();
        for (var start = 0; start < entryCount; start += groupSize)
        {
            groups.Add((start, Math.Min(entryCount, start + groupSize)));
        }

        return groups;
    }

    private static byte[] EncodeDirectory(IReadOnlyList<PmTilesDirectoryEntry> entries)
    {
        var bytes = new List<byte>();
        Varint.Write((ulong)entries.Count, bytes);

        var previousTileId = 0L;
        for (var i = 0; i < entries.Count; i++)
        {
            var delta = i == 0 ? entries[i].TileId : checked(entries[i].TileId - previousTileId);
            Varint.Write((ulong)delta, bytes);
            previousTileId = entries[i].TileId;
        }

        foreach (var entry in entries)
        {
            Varint.Write((ulong)entry.RunLength, bytes);
        }

        foreach (var entry in entries)
        {
            Varint.Write((ulong)entry.Length, bytes);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (i > 0 && entry.Offset == checked(entries[i - 1].Offset + entries[i - 1].Length))
            {
                Varint.Write(0, bytes);
            }
            else
            {
                Varint.Write(checked((ulong)entry.Offset + 1), bytes);
            }
        }

        return bytes.ToArray();
    }

    private static byte[] Compress(byte[] source, PmTilesCompression compression)
    {
        if (compression == PmTilesCompression.None)
        {
            return source.ToArray();
        }

        if (compression is not PmTilesCompression.Gzip and not PmTilesCompression.Brotli)
        {
            return source.ToArray();
        }

        using var output = new MemoryStream();
        using (var encoder = compression == PmTilesCompression.Gzip
                   ? (Stream)new GZipStream(output, CompressionMode.Compress, leaveOpen: true)
                   : new BrotliStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            encoder.Write(source);
        }

        return output.ToArray();
    }

    private void WriteHeader(
        byte[] output,
        long rootOffset,
        long rootLength,
        long metadataOffset,
        long metadataLength,
        long leafOffset,
        long leafLength,
        long tileOffset,
        long tileLength,
        IReadOnlyList<BuilderEntry> entries,
        GeoBounds? bounds)
    {
        var magicBytes = System.Text.Encoding.ASCII.GetBytes(_magic);
        Array.Copy(magicBytes, 0, output, 0, Math.Min(7, magicBytes.Length));
        output[7] = _specVersion;
        WriteU64(output, 8, rootOffset);
        WriteU64(output, 16, rootLength);
        WriteU64(output, 24, metadataOffset);
        WriteU64(output, 32, metadataLength);
        WriteU64(output, 40, leafOffset);
        WriteU64(output, 48, leafLength);
        WriteU64(output, 56, tileOffset);
        WriteU64(output, 64, tileLength);
        WriteU64(output, 72, checked((ulong)entries.Sum(static entry => entry.RunLength)));
        WriteU64(output, 80, checked((ulong)entries.Count));
        WriteU64(output, 88, checked((ulong)entries.Count));
        output[96] = 1;
        output[97] = (byte)_internalCompression;
        output[98] = (byte)_tileCompression;
        output[99] = (byte)_tileType;
        output[100] = checked((byte)_minZoom);
        output[101] = checked((byte)_maxZoom);

        var minLongitude = bounds?.West ?? 0;
        var minLatitude = bounds?.South ?? 0;
        var maxLongitude = bounds?.East ?? 0;
        var maxLatitude = bounds?.North ?? 0;
        if (_worldBoundsZero)
        {
            minLongitude = minLatitude = maxLongitude = maxLatitude = 0;
        }

        WriteI32(output, 102, ToE7(minLongitude));
        WriteI32(output, 106, ToE7(minLatitude));
        WriteI32(output, 110, ToE7(maxLongitude));
        WriteI32(output, 114, ToE7(maxLatitude));
        output[118] = checked((byte)_minZoom);
        WriteI32(output, 119, 0);
        WriteI32(output, 123, 0);
    }

    private static int ToE7(double value) => checked((int)Math.Round(value * 10_000_000.0));

    private static void WriteU64(byte[] destination, int offset, long value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), checked((ulong)value));

    private static void WriteU64(byte[] destination, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), value);

    private static void WriteI32(byte[] destination, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(offset), value);
}
