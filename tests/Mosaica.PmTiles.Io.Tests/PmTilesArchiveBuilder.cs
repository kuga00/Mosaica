using System.Buffers.Binary;
using System.Text;
using Mosaica.Core;
using Mosaica.PmTiles;

namespace Mosaica.PmTiles.Io.Tests;

/// <summary>Small deterministic PMTiles fixture builder for file-I/O tests.</summary>
internal sealed class PmTilesArchiveBuilder
{
    private TileId? _tile;
    private byte[]? _content;
    private int _minZoom;
    private int _maxZoom = 14;

    internal PmTilesArchiveBuilder WithZoomRange(int minZoom, int maxZoom)
    {
        _minZoom = minZoom;
        _maxZoom = maxZoom;
        return this;
    }

    internal PmTilesArchiveBuilder AddTile(int zoom, int x, int y, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length == 0)
        {
            throw new ArgumentException("A fixture tile must have non-empty content.", nameof(content));
        }

        _tile = new TileId(zoom, x, y);
        _content = content.ToArray();
        return this;
    }

    internal byte[] Build()
    {
        if (_tile is not { } tile || _content is not { } content)
        {
            throw new InvalidOperationException("A fixture archive needs one tile.");
        }

        var tileId = PmTilesTileId.ToTileId(tile);
        var root = new List<byte>();
        WriteVarint(1, root);
        WriteVarint(checked((ulong)tileId), root);
        WriteVarint(1, root);
        WriteVarint(checked((ulong)content.Length), root);
        WriteVarint(1, root);

        var rootOffset = PmTilesHeader.SerializedLength;
        var tileOffset = checked(rootOffset + root.Count);
        var output = new byte[checked(tileOffset + content.Length)];
        var magic = Encoding.ASCII.GetBytes("PMTiles");
        magic.CopyTo(output, 0);
        output[7] = 3;
        WriteU64(output, 8, rootOffset);
        WriteU64(output, 16, root.Count);
        WriteU64(output, 24, tileOffset);
        WriteU64(output, 32, 0);
        WriteU64(output, 40, tileOffset);
        WriteU64(output, 48, 0);
        WriteU64(output, 56, tileOffset);
        WriteU64(output, 64, content.Length);
        WriteU64(output, 72, 1);
        WriteU64(output, 80, 1);
        WriteU64(output, 88, 1);
        output[96] = 1;
        output[97] = (byte)PmTilesCompression.None;
        output[98] = (byte)PmTilesCompression.None;
        output[99] = (byte)PmTilesTileType.Mvt;
        output[100] = checked((byte)_minZoom);
        output[101] = checked((byte)_maxZoom);
        WriteI32(output, 102, 0);
        WriteI32(output, 106, 0);
        WriteI32(output, 110, 0);
        WriteI32(output, 114, 0);
        output[118] = checked((byte)_minZoom);
        WriteI32(output, 119, 0);
        WriteI32(output, 123, 0);
        root.CopyTo(output, rootOffset);
        content.CopyTo(output, tileOffset);
        return output;
    }

    private static void WriteVarint(ulong value, List<byte> destination)
    {
        do
        {
            var next = checked((byte)(value & 0x7f));
            value >>= 7;
            destination.Add(value == 0 ? next : (byte)(next | 0x80));
        }
        while (value != 0);
    }

    private static void WriteU64(byte[] destination, int offset, long value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), checked((ulong)value));

    private static void WriteI32(byte[] destination, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(offset), value);
}
