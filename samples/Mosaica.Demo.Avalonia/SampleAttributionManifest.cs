using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Demo.Avalonia;

internal static class SampleAttributionManifest
{
    internal const int MaxBytes = 256 * 1024;
    private const int MaxDepth = 8;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async ValueTask<SampleAttributionManifestDocument> ReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81_920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxBytes) throw Error("$", $"manifest exceeds {MaxBytes} bytes");
        using var buffer = new MemoryStream((int)Math.Min(stream.Length, MaxBytes));
        var chunk = new byte[81_920];
        while (true)
        {
            var remaining = MaxBytes + 1 - checked((int)buffer.Length);
            if (remaining <= 0) throw Error("$", $"manifest exceeds {MaxBytes} bytes");
            var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) break;
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (buffer.Length > MaxBytes) throw Error("$", $"manifest exceeds {MaxBytes} bytes");
        }
        return Parse(buffer.ToArray());
    }

    internal static SampleAttributionManifestDocument Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw Error("$", $"manifest exceeds {MaxBytes} bytes");
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        try { _ = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException exception) { throw Error("$", "manifest is not strict UTF-8", exception); }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxDepth,
            });
        }
        catch (JsonException exception)
        {
            throw Error(string.IsNullOrWhiteSpace(exception.Path) ? "$" : exception.Path!, "invalid JSON", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            Shape(root, "$", ["version", "binding", "resources", "notApplicable", "entries"]);
            if (Integer(root, "version", "$.version") != 1) throw Error("$.version", "must equal 1");
            var binding = ParseBinding(root.GetProperty("binding"));
            var resources = ParseResources(root.GetProperty("resources"));
            var notApplicable = ParseNotApplicable(root.GetProperty("notApplicable"));
            ValidateRoleDeclarations(binding, resources, notApplicable);
            var entries = ParseEntries(root.GetProperty("entries"), resources);
            ValidateCoverage(resources, entries);
            return new SampleAttributionManifestDocument(
                binding,
                new SampleAttributionSnapshot(resources, entries),
                new ReadOnlyDictionary<SampleAttributionResourceKind, string>(
                    new Dictionary<SampleAttributionResourceKind, string>(notApplicable)));
        }
    }

    internal static void ValidateStyleBinding(
        SampleAttributionManifestDocument manifest,
        SampleOptions options,
        StyleDocumentContext context,
        ReadOnlySpan<byte> styleBytes)
    {
        var binding = manifest.Binding;
        var source = context.Style.Sources.SingleOrDefault(candidate =>
            string.Equals(candidate.Id, options.SourceId, StringComparison.Ordinal));
        if (source is null) throw Error("$.binding.sourceId", "selected style source is missing");
        Equal(binding.SourceId, options.SourceId, "$.binding.sourceId");
        Equal(binding.SourceAttribution, ReadRawSourceAttribution(styleBytes, options.SourceId), "$.binding.sourceAttribution");
        Equal(binding.StyleSha256, Hex(SHA256.HashData(styleBytes)), "$.binding.styleSha256");
        Equal(binding.GlyphsUri, ResolveAsset(context.Base.Value, context.Style.Glyphs), "$.binding.glyphsUri");
        Equal(binding.SpriteUri, ResolveAsset(context.Base.Value, context.Style.Sprite), "$.binding.spriteUri");
        Equal(binding.PmTilesFileName, Path.GetFileName(options.PmTilesPath), "$.binding.pmTilesFileName");
    }

    internal static async ValueTask ValidatePmTilesBindingAsync(
        SampleAttributionManifestDocument manifest,
        IRandomAccessReader reader,
        CancellationToken cancellationToken)
    {
        var firstLength = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false)
            ?? throw Error("$.binding.pmTilesByteLength", "reader length is unavailable");
        if (firstLength != manifest.Binding.PmTilesByteLength)
            throw Error("$.binding.pmTilesByteLength", "does not match opened PMTiles length");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long offset = 0;
        while (offset < firstLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requested = (int)Math.Min(buffer.Length, firstLength - offset);
            var read = await reader.ReadAsync(offset, buffer.AsMemory(0, requested), cancellationToken)
                .ConfigureAwait(false);
            if (read != requested) throw Error("$.binding.pmTilesSha256", "PMTiles short read during digest");
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        var secondLength = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false)
            ?? throw Error("$.binding.pmTilesByteLength", "reader length became unavailable");
        if (secondLength != firstLength) throw Error("$.binding.pmTilesByteLength", "PMTiles length changed during digest");
        Equal(manifest.Binding.PmTilesSha256, Hex(hash.GetHashAndReset()), "$.binding.pmTilesSha256");
    }

    private static SampleAttributionBinding ParseBinding(JsonElement element)
    {
        const string path = "$.binding";
        Shape(element, path, ["sourceId", "sourceAttribution", "styleSha256", "glyphsUri", "spriteUri", "pmTilesFileName", "pmTilesByteLength", "pmTilesSha256"]);
        return new SampleAttributionBinding(
            Text(element, "sourceId", path + ".sourceId", 128),
            RawNullableText(element, "sourceAttribution", path + ".sourceAttribution"),
            Digest(element, "styleSha256", path + ".styleSha256"),
            NullableUriText(element, "glyphsUri", path + ".glyphsUri"),
            NullableUriText(element, "spriteUri", path + ".spriteUri"),
            Text(element, "pmTilesFileName", path + ".pmTilesFileName", 512),
            Integer(element, "pmTilesByteLength", path + ".pmTilesByteLength", nonnegative: true),
            Digest(element, "pmTilesSha256", path + ".pmTilesSha256"));
    }

    private static IReadOnlyList<SampleAttributionResource> ParseResources(JsonElement element)
    {
        Array(element, "$.resources", 32);
        var result = new List<SampleAttributionResource>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var path = $"$.resources[{index++}]";
            Shape(item, path, ["id", "kind", "identity"]);
            var id = Text(item, "id", path + ".id", 128);
            if (!ids.Add(id)) throw Error(path + ".id", "duplicate resource id");
            result.Add(new SampleAttributionResource(
                id,
                EnumValue<SampleAttributionResourceKind>(item, "kind", path + ".kind"),
                Text(item, "identity", path + ".identity", 512)));
        }
        return result.AsReadOnly();
    }

    private static IReadOnlyDictionary<SampleAttributionResourceKind, string> ParseNotApplicable(JsonElement element)
    {
        Array(element, "$.notApplicable", 7);
        var result = new Dictionary<SampleAttributionResourceKind, string>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var path = $"$.notApplicable[{index++}]";
            Shape(item, path, ["kind", "reason"]);
            var kind = EnumValue<SampleAttributionResourceKind>(item, "kind", path + ".kind");
            var reason = Text(item, "reason", path + ".reason", 128);
            var expected = kind switch
            {
                SampleAttributionResourceKind.Schema => "NoSchemaDependency",
                SampleAttributionResourceKind.Glyphs => "NoRuntimeGlyphReference",
                SampleAttributionResourceKind.Sprite => "NoRuntimeSpriteReference",
                SampleAttributionResourceKind.Font => "NoIndependentFontAsset",
                SampleAttributionResourceKind.Icon => "NoIndependentIconAsset",
                _ => throw Error(path + ".kind", "Data and Style cannot be NotApplicable"),
            };
            if (!string.Equals(reason, expected, StringComparison.Ordinal)) throw Error(path + ".reason", "reason does not match kind");
            if (!result.TryAdd(kind, reason)) throw Error(path + ".kind", "duplicate NotApplicable kind");
        }
        return result;
    }

    private static IReadOnlyList<SampleAttributionEntry> ParseEntries(
        JsonElement element,
        IReadOnlyList<SampleAttributionResource> resources)
    {
        Array(element, "$.entries", 32);
        var resourceIds = resources.Select(static value => value.Id).ToHashSet(StringComparer.Ordinal);
        var all = new List<SampleAttributionEntry>();
        var totalLinks = 0;
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var path = $"$.entries[{index++}]";
            Shape(item, path, ["providerId", "displayText", "appliesTo", "links"]);
            var applies = Strings(item.GetProperty("appliesTo"), path + ".appliesTo", 32, 128, requireNonempty: true);
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in applies)
            {
                if (!distinct.Add(id)) throw Error(path + ".appliesTo", "duplicate resource id");
                if (!resourceIds.Contains(id)) throw Error(path + ".appliesTo", "references unknown resource id");
            }
            var linksElement = item.GetProperty("links");
            Array(linksElement, path + ".links", 8);
            var links = new List<SampleAttributionLink>();
            var linkIndex = 0;
            foreach (var link in linksElement.EnumerateArray())
            {
                var linkPath = $"{path}.links[{linkIndex++}]";
                Shape(link, linkPath, ["kind", "label", "uri"]);
                var uriText = Text(link, "uri", linkPath + ".uri", 2048);
                if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
                    throw Error(linkPath + ".uri", "must be absolute HTTPS without userinfo");
                links.Add(new SampleAttributionLink(
                    EnumValue<SampleAttributionLinkKind>(link, "kind", linkPath + ".kind"),
                    Text(link, "label", linkPath + ".label", 128),
                    new Uri(uri.AbsoluteUri, UriKind.Absolute)));
            }
            totalLinks += links.Count;
            if (totalLinks > 64) throw Error(path + ".links", "total link count exceeds 64");
            var displayText = Text(item, "displayText", path + ".displayText", 512);
            all.Add(new SampleAttributionEntry(
                Text(item, "providerId", path + ".providerId", 128),
                displayText,
                applies,
                links.AsReadOnly()));
        }
        var deduplicated = new List<SampleAttributionEntry>();
        foreach (var entry in all)
            if (!deduplicated.Contains(entry)) deduplicated.Add(entry);
        return deduplicated.AsReadOnly();
    }

    private static void ValidateRoleDeclarations(
        SampleAttributionBinding binding,
        IReadOnlyList<SampleAttributionResource> resources,
        IReadOnlyDictionary<SampleAttributionResourceKind, string> notApplicable)
    {
        if (resources.Count(static value => value.Kind == SampleAttributionResourceKind.Data) != 1)
            throw Error("$.resources", "Data must have exactly one resource");
        if (resources.Count(static value => value.Kind == SampleAttributionResourceKind.Style) != 1)
            throw Error("$.resources", "Style must have exactly one resource");
        foreach (var kind in Enum.GetValues<SampleAttributionResourceKind>())
        {
            var count = resources.Count(value => value.Kind == kind);
            var hasNotApplicable = notApplicable.ContainsKey(kind);
            if (kind is SampleAttributionResourceKind.Data or SampleAttributionResourceKind.Style)
            {
                if (hasNotApplicable) throw Error("$.notApplicable", $"{kind} cannot be NotApplicable");
            }
            else if ((count > 0) == hasNotApplicable)
            {
                throw Error("$.resources", $"{kind} must have resources or one NotApplicable declaration, exclusively");
            }
        }
        if ((binding.GlyphsUri is not null) != resources.Any(static value => value.Kind == SampleAttributionResourceKind.Glyphs))
            throw Error("$.binding.glyphsUri", "Glyphs binding and resource coverage disagree");
        if ((binding.SpriteUri is not null) != resources.Any(static value => value.Kind == SampleAttributionResourceKind.Sprite))
            throw Error("$.binding.spriteUri", "Sprite binding and resource coverage disagree");
    }

    private static void ValidateCoverage(
        IReadOnlyList<SampleAttributionResource> resources,
        IReadOnlyList<SampleAttributionEntry> entries)
    {
        var covered = entries.SelectMany(static entry => entry.AppliesTo).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in resources)
            if (!covered.Contains(resource.Id)) throw Error("$.entries", $"resource '{resource.Id}' is uncovered");
        var dataIds = resources.Where(static value => value.Kind == SampleAttributionResourceKind.Data)
            .Select(static value => value.Id).ToHashSet(StringComparer.Ordinal);
        if (!entries.Any(entry => entry.AppliesTo.Any(dataIds.Contains)
            && entry.Links.Any(static link => link.Kind == SampleAttributionLinkKind.License)))
            throw Error("$.entries", "Data coverage requires a License link");
    }

    private static string? ReadRawSourceAttribution(ReadOnlySpan<byte> styleBytes, string sourceId)
    {
        try
        {
            using var document = JsonDocument.Parse(styleBytes.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });
            if (!document.RootElement.TryGetProperty("sources", out var sources)
                || !sources.TryGetProperty(sourceId, out var source)
                || !source.TryGetProperty("attribution", out var attribution)
                || attribution.ValueKind == JsonValueKind.Null)
            {
                return null;
            }
            if (attribution.ValueKind != JsonValueKind.String)
                throw Error("$.binding.sourceAttribution", "style source attribution is not a string or null");
            return attribution.GetString()!;
        }
        catch (JsonException exception)
        {
            throw Error("$.binding.sourceAttribution", "style JSON cannot be inspected", exception);
        }
    }

    private static void Shape(JsonElement element, string path, IReadOnlyList<string> expected)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Error(path, "must be an object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw Error(path + "." + property.Name, "duplicate property");
            if (!expected.Contains(property.Name, StringComparer.Ordinal)) throw Error(path + "." + property.Name, "unknown property");
        }
        foreach (var property in expected)
            if (!seen.Contains(property)) throw Error(path + "." + property, "required property is missing");
    }

    private static void Array(JsonElement element, string path, int max)
    {
        if (element.ValueKind != JsonValueKind.Array) throw Error(path, "must be an array");
        if (element.GetArrayLength() > max) throw Error(path, $"count exceeds {max}");
    }

    private static IReadOnlyList<string> Strings(JsonElement element, string path, int maxCount, int maxBytes, bool requireNonempty)
    {
        Array(element, path, maxCount);
        if (requireNonempty && element.GetArrayLength() == 0) throw Error(path, "must not be empty");
        var result = new List<string>();
        var index = 0;
        foreach (var value in element.EnumerateArray()) result.Add(TextValue(value, $"{path}[{index++}]", maxBytes));
        return result.AsReadOnly();
    }

    private static string Text(JsonElement element, string property, string path, int maxBytes) =>
        TextValue(element.GetProperty(property), path, maxBytes);

    private static string TextValue(JsonElement value, string path, int maxBytes)
    {
        if (value.ValueKind != JsonValueKind.String) throw Error(path, "must be a string");
        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim()) throw Error(path, "must be nonblank without surrounding whitespace");
        if (Encoding.UTF8.GetByteCount(text) > maxBytes) throw Error(path, $"exceeds {maxBytes} UTF-8 bytes");
        return text;
    }

    private static string? NullableText(JsonElement element, string property, string path, int maxBytes)
    {
        var value = element.GetProperty(property);
        return value.ValueKind == JsonValueKind.Null ? null : TextValue(value, path, maxBytes);
    }

    private static string? RawNullableText(JsonElement element, string property, string path)
    {
        var value = element.GetProperty(property);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw Error(path, "must be a string or null");
        return value.GetString()!;
    }

    private static string? NullableUriText(JsonElement element, string property, string path)
    {
        var value = NullableText(element, property, path, 2048);
        if (value is null) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw Error(path, "must be absolute HTTP(S) without userinfo");
        return uri.AbsoluteUri;
    }

    private static string Digest(JsonElement element, string property, string path)
    {
        var value = Text(element, property, path, 64);
        if (value.Length != 64 || value.Any(static character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw Error(path, "must be 64 lowercase hexadecimal characters");
        return value;
    }

    private static long Integer(JsonElement element, string property, string path, bool nonnegative = false)
    {
        var value = element.GetProperty(property);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number)) throw Error(path, "must be an integer");
        if (nonnegative && number < 0) throw Error(path, "must be nonnegative");
        return number;
    }

    private static T EnumValue<T>(JsonElement element, string property, string path) where T : struct, Enum
    {
        var text = Text(element, property, path, 128);
        if (!Enum.TryParse<T>(text, ignoreCase: false, out var value) || !string.Equals(value.ToString(), text, StringComparison.Ordinal))
            throw Error(path, "contains an unknown enum value");
        return value;
    }

    private static string? ResolveAsset(string baseValue, string? reference)
    {
        if (reference is null) return null;
        if (!Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
        {
            if (!Uri.TryCreate(baseValue, UriKind.Absolute, out var baseUri)
                || !Uri.TryCreate(baseUri, reference, out absolute))
                throw Error("$.binding", "style asset URI cannot be resolved");
        }
        return absolute.AbsoluteUri;
    }

    private static void Equal(string? actual, string? expected, string path)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal)) throw Error(path, "does not match current input");
    }

    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    private static InvalidDataException Error(string path, string reason, Exception? inner = null) =>
        new($"Attribution manifest {path}: {reason}.", inner);
}
