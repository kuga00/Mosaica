using Mosaica.Core;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesDirectoryTests
{
    [Fact]
    public void ColumnarDirectoryDecodesAndFindsEntries()
    {
        var archive = new PmTilesArchiveBuilder()
            .AddTile(1, 0, 0, [1])
            .AddTile(1, 0, 1, [2, 3])
            .AddTile(1, 1, 1, [4, 5, 6])
            .Build();
        var directory = ReadRoot(archive, out _);

        Assert.Equal(3, directory.Count);
        Assert.Equal(0, directory.Entries[0].Offset);
        Assert.Equal(1, directory.Entries[1].Offset);
        Assert.Equal(3, directory.Entries[2].Offset);
        Assert.Equal(2, directory.Find(new TileId(1, 0, 1))!.Value.Length);
    }

    [Fact]
    public void RunEntryCoversOnlyItsRunAndGapsAreMissing()
    {
        var source = Encode(
            new PmTilesDirectoryEntry(5, 0, 3, 2),
            new PmTilesDirectoryEntry(10, 3, 2, 1));
        var directory = PmTilesDirectory.Parse(source);

        Assert.Equal(5, directory.Find(5)!.Value.TileId);
        Assert.Equal(5, directory.Find(6)!.Value.TileId);
        Assert.Null(directory.Find(7));
        Assert.Null(directory.Find(9));
        Assert.Equal(10, directory.Find(10)!.Value.TileId);
        Assert.Null(directory.Find(11));
    }

    [Fact]
    public void LeafPredecessorIsReturnedWithoutTileRangeCheck()
    {
        var archive = new PmTilesArchiveBuilder()
            .AddTile(0, 0, 0, [1])
            .AddTile(1, 0, 0, [2])
            .AddTile(1, 0, 1, [3])
            .AddTile(1, 1, 1, [4])
            .ForceLeafDirectories()
            .Build();
        var root = ReadRoot(archive, out _);

        var leaf = root.Find(long.MaxValue);

        Assert.NotNull(leaf);
        Assert.True(leaf.Value.IsLeaf);
        Assert.Equal(0, leaf.Value.RunLength);
    }

    [Fact]
    public void LeafOffsetIsRelativeToLeafSection()
    {
        var archive = new PmTilesArchiveBuilder()
            .AddTile(0, 0, 0, [1, 2])
            .AddTile(1, 0, 0, [3, 4])
            .AddTile(1, 0, 1, [5, 6])
            .ForceLeafDirectories()
            .Build();
        var header = PmTilesHeader.Parse(archive);
        var root = ReadRoot(archive, out _);
        var pointer = root.Entries[0];
        var start = checked((int)(header.LeafDirectoriesOffset + pointer.Offset));
        var compressed = archive.AsSpan(start, checked((int)pointer.Length));
        var leaf = PmTilesDirectory.Parse(
            PmTilesDecompressor.Decompress(
                compressed, header.InternalCompression, PmTilesDecompressor.MaxDirectoryBytes));

        Assert.Equal(0, leaf.Entries[0].Offset);
        Assert.NotEqual(header.TileDataOffset, header.LeafDirectoriesOffset + pointer.Offset);
    }

    [Fact]
    public void FirstOffsetUsesVMinusOne()
    {
        var source = Encode(new PmTilesDirectoryEntry(0, 0, 1, 1));

        var directory = PmTilesDirectory.Parse(source);

        Assert.Equal(0, directory.Entries[0].Offset);
    }

    [Fact]
    public void FirstOffsetZeroIsRejected()
    {
        var source = Encode(
            new PmTilesDirectoryEntry(0, 0, 1, 1),
            forceFirstOffsetZero: true);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void ZeroLengthEntryIsRejected()
    {
        var source = Encode(new PmTilesDirectoryEntry(0, 0, 0, 1));

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void TrailingGarbageIsRejected()
    {
        var source = Encode(new PmTilesDirectoryEntry(0, 0, 1, 1))
            .Concat(new byte[] { 0 })
            .ToArray();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void EmptyDirectoryIsRejected()
    {
        var source = new List<byte>();
        Varint.Write(0, source);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source.ToArray()));
    }

    [Fact]
    public void TruncatedVarintIsRejected()
    {
        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse([0x80]));
    }

    [Fact]
    public void CustomVarintLimitAcceptsValuesThatFitWithinTheLimit()
    {
        var encoded128 = new byte[] { 0x80, 0x01 };
        var encoded300 = new byte[] { 0xac, 0x02 };
        var index128 = 0;
        var index300 = 0;

        Assert.Equal(128UL, Varint.Read(encoded128, ref index128, maxBytes: 2));
        Assert.Equal(300UL, Varint.Read(encoded300, ref index300, maxBytes: 2));
        Assert.Equal(encoded128.Length, index128);
        Assert.Equal(encoded300.Length, index300);
    }

    [Fact]
    public void CustomVarintLimitRejectsContinuationBeyondTheLimit()
    {
        var index = 0;
        var exception = Assert.Throws<PmTilesArchiveException>(() =>
            Varint.Read(new byte[] { 0x80, 0x80, 0x01 }, ref index, maxBytes: 2));

        Assert.Contains("exceeds 2 bytes", exception.Message);
    }

    [Fact]
    public void TenByteVarintOverflowIsRejected()
    {
        var source = Enumerable.Repeat((byte)0xff, 9).Append((byte)0x02).ToArray();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void MoreThanTenVarintBytesIsRejected()
    {
        var source = Enumerable.Repeat((byte)0x80, 10).Append((byte)0).ToArray();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void EntryLimitIsCheckedBeforeAllocation()
    {
        var source = new List<byte>();
        Varint.Write((ulong)PmTilesDirectory.MaxEntryCount + 1, source);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source.ToArray()));
    }

    [Fact]
    public void RunEndOverflowIsRejected()
    {
        var source = Encode(
            new PmTilesDirectoryEntry(long.MaxValue, 0, 1, 2));

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    [Fact]
    public void OffsetContinuationOverflowIsRejected()
    {
        var source = Encode(
            new[]
            {
                new PmTilesDirectoryEntry(0, 1, long.MaxValue, 1),
                new PmTilesDirectoryEntry(1, 0, 1, 1),
            },
            forceSecondOffsetContinuation: true);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesDirectory.Parse(source));
    }

    private static PmTilesDirectory ReadRoot(byte[] archive, out PmTilesHeader header)
    {
        header = PmTilesHeader.Parse(archive);
        var compressed = archive.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength));
        var bytes = PmTilesDecompressor.Decompress(
            compressed, header.InternalCompression, PmTilesDecompressor.MaxDirectoryBytes);
        return PmTilesDirectory.Parse(bytes);
    }

    private static byte[] Encode(
        params PmTilesDirectoryEntry[] entries) => Encode(entries, forceFirstOffsetZero: false);

    private static byte[] Encode(
        PmTilesDirectoryEntry entry,
        bool forceFirstOffsetZero) =>
        Encode(new[] { entry }, forceFirstOffsetZero);

    private static byte[] Encode(
        IReadOnlyList<PmTilesDirectoryEntry> entries,
        bool forceFirstOffsetZero = false,
        bool forceSecondOffsetContinuation = false)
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
            if (i == 0 && forceFirstOffsetZero)
            {
                Varint.Write(0, bytes);
            }
            else if (i == 1 && forceSecondOffsetContinuation)
            {
                Varint.Write(0, bytes);
            }
            else
            {
                Varint.Write(checked((ulong)entries[i].Offset + 1), bytes);
            }
        }

        return bytes.ToArray();
    }
}
