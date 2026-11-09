using System.Security;
using System.Text.Json;
using Mosaica.PmTiles;

namespace Mosaica.Demo.Avalonia;

/// <summary>A best-effort local debugging shortcut, not a cryptographic integrity guarantee.</summary>
internal sealed class SamplePmTilesDigestCache
{
    private const int MaximumBytes = 64 * 1024;
    private const int MaximumEntries = 16;
    private readonly string? _path;
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal SamplePmTilesDigestCache(string? path = null)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // An unavailable application-data directory must not turn into a
        // relative path in the checkout or next to the caller's archive.
        _path = path ?? (Path.IsPathFullyQualified(localData)
            ? Path.Combine(localData, "Mosaica", "Demo", "pmtiles-digests.json") : null);
    }

    internal async ValueTask<bool> ValidateAsync(SampleAttributionManifestDocument manifest,
        IRandomAccessReader reader, string pmTilesPath, bool verifyFull, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Reject the opened reader's length before inspecting metadata or cache records.
        var length = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false);
        if (length is null)
            throw new InvalidDataException("Attribution manifest $.binding.pmTilesByteLength: reader length is unavailable.");
        if (length != manifest.Binding.PmTilesByteLength)
            throw new InvalidDataException("Attribution manifest $.binding.pmTilesByteLength: does not match opened PMTiles length.");

        var current = Inspect(pmTilesPath, length.Value, manifest.Binding.PmTilesSha256);
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!verifyFull && current is not null && entries.Any(entry => Matches(entry, current))) return true;

        if (verifyFull)
        {
            // Retire the old success before verifying again. A failed digest
            // must not leave that success available to a later normal launch.
            // Persistence remains best-effort, just like a successful cache write.
            try
            {
                var fullPath = Path.GetFullPath(pmTilesPath);
                entries = entries.Where(entry => !PathComparer.Equals(entry.Path, fullPath)).ToArray();
                await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (IsCacheFailure(error)) { }
        }

        // Keep the existing same-reader, full-file digest implementation unchanged.
        await SampleAttributionManifest.ValidatePmTilesBindingAsync(manifest, reader, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (current is not null)
        {
            var updated = entries.Where(entry => !PathComparer.Equals(entry.Path, current.Path))
                .TakeLast(MaximumEntries - 1).Append(current).ToArray();
            await WriteAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private static bool Matches(Entry entry, Entry current) => PathComparer.Equals(entry.Path, current.Path)
        && entry.Length == current.Length
        && entry.CreatedUtcTicks == current.CreatedUtcTicks
        && entry.ModifiedUtcTicks == current.ModifiedUtcTicks
        && string.Equals(entry.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase);

    private static Entry? Inspect(string path, long readerLength, string digest)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            info.Refresh();
            if (!info.Exists || info.Length != readerLength) return null;
            return new Entry(fullPath, info.Length, info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks, digest);
        }
        catch (Exception error) when (IsCacheFailure(error)) { return null; }
    }

    private async Task<Entry[]> ReadAsync(CancellationToken cancellationToken)
    {
        if (_path is null) return [];
        try
        {
            await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            if (input.Length > MaximumBytes) return [];
            var bytes = new byte[MaximumBytes + 1];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await input.ReadAsync(bytes.AsMemory(count), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            if (count > MaximumBytes) return [];
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (!Shape(root, "version", "entries") || root.GetProperty("version").ValueKind != JsonValueKind.Number
                || !root.GetProperty("version").TryGetInt32(out var version)
                || version != 1) return [];
            var items = root.GetProperty("entries");
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > MaximumEntries) return [];
            var entries = new List<Entry>();
            var paths = new HashSet<string>(PathComparer);
            foreach (var item in items.EnumerateArray())
            {
                if (!Shape(item, "path", "length", "createdUtcTicks", "modifiedUtcTicks", "sha256")) return [];
                var path = item.GetProperty("path");
                var digest = item.GetProperty("sha256");
                if (path.ValueKind != JsonValueKind.String || digest.ValueKind != JsonValueKind.String
                    || !Path.IsPathFullyQualified(path.GetString()!) || !paths.Add(path.GetString()!)
                    || !Number(item, "length", long.MaxValue, out var size)
                    || !Number(item, "createdUtcTicks", DateTime.MaxValue.Ticks, out var created)
                    || !Number(item, "modifiedUtcTicks", DateTime.MaxValue.Ticks, out var modified)) return [];
                var hash = digest.GetString()!;
                if (hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character))) return [];
                entries.Add(new Entry(path.GetString()!, size, created, modified, hash));
            }
            return entries.ToArray();
        }
        catch (Exception error) when (IsCacheFailure(error)) { return []; }
    }

    private async Task WriteAsync(Entry[] entries, CancellationToken cancellationToken)
    {
        if (_path is null) return;
        string? temporary = null;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, entries = entries.Select(entry => new
            {
                path = entry.Path, length = entry.Length, createdUtcTicks = entry.CreatedUtcTicks,
                modifiedUtcTicks = entry.ModifiedUtcTicks, sha256 = entry.Sha256,
            }) });
            if (bytes.Length > MaximumBytes) return;
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            temporary = Path.Combine(directory, $".pmtiles-digests-{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (IsCacheFailure(error)) { /* Cache failure must not prevent startup. */ }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (IsCacheFailure(error)) { }
            }
        }
    }

    private static bool Number(JsonElement item, string name, long maximum, out long value)
    {
        var property = item.GetProperty(name);
        value = 0;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value)
            && value >= 0 && value <= maximum;
    }

    private static bool Shape(JsonElement element, params string[] fields) => element.ValueKind == JsonValueKind.Object
        && element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(fields.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    // Never log these exceptions: their messages can contain a user's full path.
    private static bool IsCacheFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or SecurityException or JsonException or ArgumentException or NotSupportedException;

    private sealed record Entry(string Path, long Length, long CreatedUtcTicks, long ModifiedUtcTicks, string Sha256);
}
