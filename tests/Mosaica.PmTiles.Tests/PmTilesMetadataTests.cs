using System.Reflection;
using System.Text;
using System.Buffers.Binary;
using Mosaica.Core.Sources;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesMetadataTests
{
    [Fact]
    public async Task AbsentMetadataIsUnknownAndIdentityIsStableOnlyWithinOpen()
    {
        var archive = Archive();
        await using var first = await Open(archive);
        await using var second = await Open(archive);

        Assert.Null(first.Metadata.Attribution);
        Assert.Null(first.Metadata.AttributionProfileId);
        Assert.False(first.Metadata.IsAttributionNotRequired);
        Assert.Same(first.Metadata, first.Metadata);
        Assert.Equal(first.Metadata.ContentIdentity, first.Metadata.ContentIdentity);
        Assert.NotEqual(first.Metadata.ContentIdentity, second.Metadata.ContentIdentity);
    }

    [Theory]
    [InlineData("{\"attribution\":\"Copyright Example\"}", "Copyright Example", null, false)]
    [InlineData("{\"attribution\":null}", null, null, false)]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}", null, "openstreetmap", false)]
    [InlineData("{\"attribution\":\"Raw\",\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"isAttributionNotRequired\":false}}", "Raw", "openstreetmap", false)]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":true}}", null, null, true)]
    [InlineData("{\"unknown\":{\"provider\":\"openstreetmap\"}}", null, null, false)]
    public async Task AcceptedMetadataShapesArePreserved(
        string json,
        string? attribution,
        string? profile,
        bool notRequired)
    {
        await using var source = await Open(Archive(json));

        Assert.Equal(attribution, source.Metadata.Attribution);
        Assert.Equal(profile, source.Metadata.AttributionProfileId);
        Assert.Equal(notRequired, source.Metadata.IsAttributionNotRequired);
    }

    [Theory]
    [InlineData("{\"attribution\":\"\"}", "InvalidValue")]
    [InlineData("{\"attribution\":\" raw\"}", "InvalidValue")]
    [InlineData("{\"attribution\":1}", "InvalidValue")]
    [InlineData("{\"mosaica\":null}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":null}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"\"}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\" openstreetmap\"}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":1}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"OpenStreetMap\"}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"unknown\"}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":null}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":\"true\"}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":1}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"other\":true}}", "Unsupported")]
    [InlineData("{\"attribution\":null,\"attribution\":null}", "DuplicateProperty")]
    [InlineData("{\"mosaica\":{},\"mosaica\":{}}", "DuplicateProperty")]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":false,\"isAttributionNotRequired\":false}}", "DuplicateProperty")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"attributionProfileId\":\"openstreetmap\"}}", "DuplicateProperty")]
    [InlineData("{\"attribution\":\"Raw\",\"mosaica\":{\"isAttributionNotRequired\":true}}", "InvalidValue")]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"isAttributionNotRequired\":true}}", "InvalidValue")]
    [InlineData("{\"unknown\":/* comment */null}", "InvalidValue")]
    [InlineData("{\"attribution\":null,}", "InvalidValue")]
    [InlineData("{\"attribution\":null}null", "InvalidValue")]
    public async Task InvalidTrustShapesFailOpen(string json, string errorKind)
    {
        var exception = await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await Open(Archive(json)));

        Assert.Contains(errorKind, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StrictUtf8DepthStringAndCompressedLimitsAreEnforced()
    {
        var invalidUtf8 = ArchiveBytes([0x7b, 0x22, 0x61, 0x22, 0x3a, 0x22, 0xff, 0x22, 0x7d]);
        await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(invalidUtf8));

        var deep = "{\"unknown\":" + string.Concat(Enumerable.Repeat("[", PmTilesMetadataParser.MaxDepth + 1))
            + string.Concat(Enumerable.Repeat("]", PmTilesMetadataParser.MaxDepth + 1)) + "}";
        await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(Archive(deep)));

        var longString = "{\"attribution\":\"" + new string('a', PmTilesMetadataParser.MaxStringBytes + 1) + "\"}";
        await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(Archive(longString)));

        var archive = Archive("{\"attribution\":\"Raw\"}");
        var header = PmTilesHeader.Parse(archive);
        Assert.True(header.JsonMetadataLength > header.RootDirectoryLength);
        var compressedException = await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new MemoryReader(archive),
                "s",
                new PmTilesTileSourceOptions(maxCompressedBytes: (int)header.RootDirectoryLength),
                CancellationToken.None));
        Assert.Equal(ResourceLoadIssue.Unspecified, ResourceLoadExceptionInfo.GetIssue(compressedException));

        var properties = "{" + string.Join(',', Enumerable.Range(0, PmTilesMetadataParser.MaxProperties + 1)
            .Select(index => $"\"x{index}\":null")) + "}";
        await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(Archive(properties)));

        var expanded = new PmTilesArchiveBuilder()
            .WithInternalCompression(PmTilesCompression.Gzip)
            .WithMetadata("{\"unknown\":\"" + new string('x', 512) + "\"}")
            .AddTile(0, 0, 0, [1])
            .Build();
        var expandedHeader = PmTilesHeader.Parse(expanded);
        Assert.True(expandedHeader.JsonMetadataLength < 128);
        var expandedException = await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new MemoryReader(expanded),
                "s",
                new PmTilesTileSourceOptions(maxDirectoryBytes: 128),
                CancellationToken.None));
        Assert.Contains("decompressed", expandedException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContentIdentityDependsOnEveryArchiveComponentAndNonce()
    {
        byte[] header = [1, 2, 3];
        byte[] metadata = [4, 5];
        byte[] root = [6, 7, 8];
        byte[] nonce = [9, 10];
        var expected = PmTilesTileSource.CreateContentIdentityForTests(header, metadata, root, nonce);

        Assert.Equal(expected, PmTilesTileSource.CreateContentIdentityForTests(header, metadata, root, nonce));
        Assert.NotEqual(expected, PmTilesTileSource.CreateContentIdentityForTests([0, 2, 3], metadata, root, nonce));
        Assert.NotEqual(expected, PmTilesTileSource.CreateContentIdentityForTests(header, [0, 5], root, nonce));
        Assert.NotEqual(expected, PmTilesTileSource.CreateContentIdentityForTests(header, metadata, [0, 7, 8], nonce));
        Assert.NotEqual(expected, PmTilesTileSource.CreateContentIdentityForTests(header, metadata, root, [0, 10]));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CancellationAtEveryMetadataBoundaryNeverPublishesSource()
    {
        var archive = Archive("{\"attribution\":\"Raw\"}");

        using (var before = new CancellationTokenSource())
        {
            before.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await OpenForTests(archive, before.Token));
        }

        foreach (var stage in new[] { "before-decompress", "after-decompress", "parse", "after-parse", "publish" })
        {
            using var cancellation = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action barrier = () =>
            {
                started.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            };
            var hooks = new PmTilesOpenTestHooks
            {
                BeforeMetadataDecompress = stage == "before-decompress" ? barrier : null,
                AfterMetadataDecompress = stage == "after-decompress" ? barrier : null,
                MetadataParseStarted = stage == "parse" ? barrier : null,
                AfterMetadataParse = stage == "after-parse" ? barrier : null,
                BeforeSourcePublish = stage == "publish" ? barrier : null,
            };
            var open = Task.Run(async () => await OpenForTests(archive, cancellation.Token, hooks));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await open.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        var header = PmTilesHeader.Parse(archive);
        using var readCancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await PmTilesTileSource.OpenForTestsAsync(
                new CancelAtOffsetReader(archive, header.JsonMetadataOffset, readCancellation),
                "s",
                PmTilesTileSourceOptions.Default,
                readCancellation.Token,
                new byte[] { 1 }));
    }

    [Fact]
    public async Task MetadataOffsetRangeEofAndOverflowFailAtTheirOwnBoundary()
    {
        var outside = Archive("{\"attribution\":null}");
        WriteU64(outside, 24, checked((ulong)outside.Length + 1));
        var outsideException = await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(outside));
        Assert.Contains("metadata section is outside", outsideException.Message, StringComparison.OrdinalIgnoreCase);

        var complete = Archive("{\"attribution\":\"Raw\"}");
        var header = PmTilesHeader.Parse(complete);
        var truncatedLength = checked((int)(header.JsonMetadataOffset + header.JsonMetadataLength - 1));
        var truncated = complete[..truncatedLength];
        var eofException = await Assert.ThrowsAsync<PmTilesArchiveException>(async () =>
            await PmTilesTileSource.OpenAsync(
                new MemoryReader(truncated, reportLength: false),
                "s",
                CancellationToken.None));
        Assert.Contains("ended", eofException.Message, StringComparison.OrdinalIgnoreCase);

        var overflow = Archive("{\"attribution\":null}");
        WriteU64(overflow, 24, ulong.MaxValue);
        var overflowException = await Assert.ThrowsAsync<PmTilesArchiveException>(async () => await Open(overflow));
        Assert.Contains("metadata offset does not fit", overflowException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PublicShapeAndOwnershipAreExact()
    {
        Assert.True(typeof(PmTilesMetadata).IsSealed);
        Assert.Empty(typeof(PmTilesMetadata).GetConstructors());
        Assert.Equal(
            new[] { "Attribution", "AttributionProfileId", "ContentIdentity", "IsAttributionNotRequired" },
            typeof(PmTilesMetadata).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.All(typeof(PmTilesMetadata).GetProperties(), property => Assert.Null(property.SetMethod));
        var constructor = Assert.Single(typeof(PmTilesMetadata).GetConstructors(
            BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.Equal(
            new[] { typeof(string), typeof(string), typeof(string), typeof(bool) },
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
        var metadata = typeof(PmTilesTileSource).GetProperty(nameof(PmTilesTileSource.Metadata))!;
        Assert.Equal(typeof(PmTilesMetadata), metadata.PropertyType);
        Assert.Null(metadata.SetMethod);
        Assert.Equal(
            NullabilityState.NotNull,
            new NullabilityInfoContext().Create(metadata).ReadState);
    }

    private static byte[] Archive(string? metadata = null) => metadata is null
        ? new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build()
        : new PmTilesArchiveBuilder().WithMetadata(metadata).AddTile(0, 0, 0, [1]).Build();

    private static byte[] ArchiveBytes(byte[] metadata) =>
        new PmTilesArchiveBuilder().WithMetadataBytes(metadata).AddTile(0, 0, 0, [1]).Build();

    private static ValueTask<PmTilesTileSource> Open(byte[] archive) =>
        PmTilesTileSource.OpenAsync(new MemoryReader(archive), "s", CancellationToken.None);

    private static ValueTask<PmTilesTileSource> OpenForTests(
        byte[] archive,
        CancellationToken cancellationToken,
        PmTilesOpenTestHooks? hooks = null) =>
        PmTilesTileSource.OpenForTestsAsync(
            new MemoryReader(archive),
            "s",
            PmTilesTileSourceOptions.Default,
            cancellationToken,
            new byte[] { 1, 2, 3 },
            hooks);

    private static void WriteU64(byte[] bytes, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);

    private sealed class MemoryReader(byte[] bytes, bool reportLength = true) : IRandomAccessReader
    {
        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset < 0 || offset >= bytes.LongLength) return ValueTask.FromResult(0);
            var count = Math.Min(destination.Length, bytes.Length - checked((int)offset));
            bytes.AsMemory(checked((int)offset), count).CopyTo(destination);
            return ValueTask.FromResult(count);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(reportLength ? bytes.LongLength : null);
    }

    private sealed class CancelAtOffsetReader(
        byte[] bytes,
        long cancellationOffset,
        CancellationTokenSource cancellation) : IRandomAccessReader
    {
        private readonly MemoryReader _inner = new(bytes);

        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (offset == cancellationOffset)
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return _inner.ReadAsync(offset, destination, cancellationToken);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            _inner.GetLengthAsync(cancellationToken);
    }
}
