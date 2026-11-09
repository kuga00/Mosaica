using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Mosaica.Demo.Avalonia;
using Mosaica.PmTiles;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SamplePmTilesDigestCacheTests
{
    [Fact]
    public async Task FirstVerificationReadsEveryByteAndSecondReadsNone()
    {
        using var files = new Files();
        var first = files.Reader();
        Assert.False(await files.Validate(first));
        Assert.Equal(files.Bytes.Length, first.BytesRead);
        Assert.True(File.Exists(files.CachePath));
        var second = files.Reader();
        Assert.True(await files.Validate(second));
        Assert.Equal(0, second.BytesRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaderLengthMismatchRejectsBeforeReadingCacheOrBody(bool cached)
    {
        using var files = new Files();
        if (cached) await files.Validate(files.Reader());
        var reader = files.Reader(length: files.Bytes.Length + 1);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await files.Validate(reader));
        Assert.Equal(0, reader.BytesRead);
        Assert.Equal(cached, File.Exists(files.CachePath));
    }

    [Theory]
    [InlineData("length")]
    [InlineData("createdUtcTicks")]
    [InlineData("modifiedUtcTicks")]
    [InlineData("path")]
    [InlineData("sha256")]
    public async Task ChangingOnlyOneCachedFieldRequiresFullVerification(string field)
    {
        using var files = new Files();
        await files.Validate(files.Reader());
        var root = JsonNode.Parse(await File.ReadAllTextAsync(files.CachePath))!;
        var entry = root["entries"]![0]!;
        entry[field] = field switch
        {
            "path" => JsonValue.Create(Path.Combine(files.Root, "other.pmtiles")),
            "sha256" => JsonValue.Create(new string('0', 64)),
            _ => JsonValue.Create(entry[field]!.GetValue<long>() + 1),
        };
        await File.WriteAllTextAsync(files.CachePath, root.ToJsonString());
        var reader = files.Reader();
        Assert.False(await files.Validate(reader));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"version\":\"1\",\"entries\":[]}")]
    [InlineData("{\"version\":2,\"entries\":[]}")]
    [InlineData("{\"version\":1,\"entries\":[],\"extra\":0}")]
    [InlineData("{\"version\":1,\"version\":1,\"entries\":[]}")]
    [InlineData("{\"version\":1,\"entries\":[{}]}")]
    public async Task InvalidCacheFallsBackToFullVerification(string json)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.CachePath, json);
        var reader = files.Reader();
        Assert.False(await files.Validate(reader));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("wrong-type")]
    [InlineData("oversized")]
    [InlineData("too-many")]
    public async Task InvalidRecordOrLimitsInvalidateTheWholeCache(string kind)
    {
        using var files = new Files();
        await files.Validate(files.Reader());
        var root = JsonNode.Parse(await File.ReadAllTextAsync(files.CachePath))!;
        var entry = root["entries"]![0]!.AsObject();
        switch (kind)
        {
            case "missing": entry.Remove("createdUtcTicks"); break;
            case "extra": entry["extra"] = 0; break;
            case "wrong-type": entry["length"] = "3"; break;
            case "too-many":
                var entries = root["entries"]!.AsArray();
                for (var i = 0; i < 16; i++) entries.Add(entry.DeepClone());
                break;
        }
        await File.WriteAllTextAsync(files.CachePath, kind == "oversized" ? new string(' ', 65537) : root.ToJsonString());
        var reader = files.Reader();
        Assert.False(await files.Validate(reader));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
    }

    [Fact]
    public async Task DigestMismatchNeverWritesSuccessfulVerification()
    {
        using var files = new Files();
        var reader = new CountingReader(new byte[files.Bytes.Length]);
        await Assert.ThrowsAnyAsync<Exception>(async () => await files.Validate(reader));
        Assert.False(File.Exists(files.CachePath));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
    }

    [Fact]
    public async Task FailedForcedVerificationRetiresAnEarlierSuccessBeforeNormalRetry()
    {
        using var files = new Files();
        await files.Validate(files.Reader());
        Assert.True(await files.Validate(files.Reader()));

        // File metadata stays unchanged; only the same-length opened reader's
        // contents differ, reproducing restored timestamps or replacement data.
        var forced = new CountingReader(new byte[files.Bytes.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await files.Validate(forced, full: true));
        Assert.Equal(files.Bytes.Length, forced.BytesRead);

        var normal = new CountingReader(new byte[files.Bytes.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await files.Validate(normal));
        Assert.Equal(files.Bytes.Length, normal.BytesRead);
    }

    [Fact]
    public async Task UnwritableCacheAndMissingMetadataDoNotBlockVerification()
    {
        using var files = new Files();
        Directory.CreateDirectory(files.CachePath);
        var reader = files.Reader();
        Assert.False(await files.Validate(reader));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
        var noMetadata = files.Reader();
        Assert.False(await new SamplePmTilesDigestCache(Path.Combine(files.Root, "unused.json")).ValidateAsync(
            files.Manifest(), noMetadata, Path.Combine(files.Root, "absent.pmtiles"), false, default));
        Assert.Equal(files.Bytes.Length, noMetadata.BytesRead);
    }

    [Fact]
    public async Task CancellationDuringVerificationPropagatesAndDoesNotWrite()
    {
        using var files = new Files();
        using var cancellation = new CancellationTokenSource();
        var reader = files.Reader();
        reader.BeforeRead = () => { cancellation.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await files.Validate(reader, token: cancellation.Token));
        Assert.False(File.Exists(files.CachePath));
    }

    [Fact]
    public async Task FullVerificationOptionBypassesAValidCacheAndRejectsDuplicates()
    {
        using var files = new Files();
        var args = new[] { "--style", files.MapPath, "--pmtiles", files.MapPath,
            "--attribution-manifest", files.MapPath, "--source-id", "source",
            "--longitude", "0", "--latitude", "0", "--zoom", "0", "--verify-pmtiles-full" };
        Assert.True(SampleOptions.TryParse(args, out var options, out _));
        Assert.True(options!.VerifyPmTilesFull);
        Assert.False(SampleOptions.TryParse(args.Concat(["--verify-pmtiles-full"]).ToArray(), out _, out _));
        await files.Validate(files.Reader());
        var reader = files.Reader();
        Assert.False(await files.Validate(reader, options.VerifyPmTilesFull));
        Assert.Equal(files.Bytes.Length, reader.BytesRead);
    }

    [Fact]
    public async Task ConcurrentWritersBothVerifyAndLeaveAValidCache()
    {
        using var files = new Files();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        Task Barrier() { if (Interlocked.Increment(ref arrived) == 2) gate.SetResult(); return gate.Task; }
        var first = files.Reader(); first.BeforeRead = Barrier;
        var second = files.Reader(); second.BeforeRead = Barrier;
        var results = await Task.WhenAll(files.Validate(first).AsTask(), files.Validate(second).AsTask());
        Assert.All(results, Assert.False);
        Assert.Equal(files.Bytes.Length, first.BytesRead);
        Assert.Equal(files.Bytes.Length, second.BytesRead);
        Assert.True(await files.Validate(files.Reader()));
        Assert.Empty(Directory.EnumerateFiles(files.Root, "*.tmp"));
    }

    [Fact]
    public async Task SeventeenthEntryEvictsTheOldestVerifiedFile()
    {
        using var files = new Files();
        for (var i = 0; i < 17; i++)
        {
            var path = Path.Combine(files.Root, $"map-{i}.pmtiles");
            await File.WriteAllBytesAsync(path, files.Bytes);
            await new SamplePmTilesDigestCache(files.CachePath).ValidateAsync(files.Manifest(), files.Reader(), path, false, default);
        }
        var root = JsonNode.Parse(await File.ReadAllTextAsync(files.CachePath))!;
        var entries = root["entries"]!.AsArray();
        Assert.Equal(16, entries.Count);
        Assert.DoesNotContain(true, entries.Select(entry =>
            entry!["path"]!.GetValue<string>() == Path.Combine(files.Root, "map-0.pmtiles")));
    }

    private sealed class Files : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "mosaica-digest-" + Guid.NewGuid().ToString("N"));
        internal byte[] Bytes { get; } = [1, 2, 3, 4, 5];
        internal string MapPath => Path.Combine(Root, "map.pmtiles");
        internal string CachePath => Path.Combine(Root, "pmtiles-digests.json");
        internal Files() { Directory.CreateDirectory(Root); File.WriteAllBytes(MapPath, Bytes); }
        internal CountingReader Reader(long? length = null) => new(Bytes, length);
        internal SampleAttributionManifestDocument Manifest() => new(
            new("source", null, new string('0', 64), null, null, "map.pmtiles", Bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(Bytes))), new([], []),
            new Dictionary<SampleAttributionResourceKind, string>());
        internal ValueTask<bool> Validate(CountingReader reader, bool full = false, CancellationToken token = default) =>
            new SamplePmTilesDigestCache(CachePath).ValidateAsync(Manifest(), reader, MapPath, full, token);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class CountingReader(byte[] bytes, long? length = null) : IRandomAccessReader
    {
        internal int BytesRead { get; private set; }
        internal Func<Task>? BeforeRead { get; set; }
        public async ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (BeforeRead is { } callback) await callback();
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(destination.Length, bytes.Length - (int)offset);
            bytes.AsMemory((int)offset, count).CopyTo(destination);
            BytesRead += count;
            return count;
        }
        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<long?>(length ?? bytes.Length);
        }
    }
}
