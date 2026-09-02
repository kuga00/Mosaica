using System.Text.Json;
using System.Text;

namespace Mosaica.PmTiles;

internal static class PmTilesMetadataParser
{
    internal const int MaxDepth = 32;
    internal const int MaxStringBytes = 262_144;
    internal const int MaxProperties = 4_096;

    internal static (string? Attribution, string? ProfileId, bool NotRequired) Parse(
        ReadOnlySpan<byte> utf8Json,
        CancellationToken cancellationToken,
        Action? parseStarted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (utf8Json.IsEmpty)
            return (null, null, false);

        try
        {
            parseStarted?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            _ = new UTF8Encoding(false, true).GetCharCount(utf8Json);
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxDepth,
            });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw Invalid("metadata must be a JSON object");

            string? attribution = null;
            string? profile = null;
            var notRequired = false;
            var sawAttribution = false;
            var sawMosaica = false;
            var properties = 0;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireProperty(ref reader, ref properties);
                var name = ReadString(ref reader, "property name");
                if (!reader.Read()) throw Invalid("metadata property is truncated");
                switch (name)
                {
                    case "attribution":
                        if (sawAttribution) throw Duplicate("attribution");
                        sawAttribution = true;
                        attribution = ReadNullableText(ref reader, "attribution", allowNull: true);
                        break;
                    case "mosaica":
                        if (sawMosaica) throw Duplicate("mosaica");
                        sawMosaica = true;
                        (profile, notRequired) = ReadMosaica(
                            ref reader,
                            ref properties,
                            cancellationToken);
                        break;
                    default:
                        SkipUnknownValue(ref reader, ref properties, cancellationToken);
                        break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
                throw Invalid("metadata has trailing or incomplete JSON");
            if (notRequired && (attribution is not null || profile is not null))
                throw Invalid("isAttributionNotRequired cannot coexist with attribution or attributionProfileId");
            return (attribution, profile, notRequired);
        }
        catch (PmTilesArchiveException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new PmTilesArchiveException("InvalidValue: PMTiles metadata JSON is invalid.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new PmTilesArchiveException("InvalidValue: PMTiles metadata is not strict UTF-8.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new PmTilesArchiveException("InvalidValue: PMTiles metadata JSON token is invalid.", ex);
        }
    }

    private static (string? ProfileId, bool NotRequired) ReadMosaica(
        ref Utf8JsonReader reader,
        ref int properties,
        CancellationToken cancellationToken)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw Invalid("mosaica must be a non-null object");
        string? profile = null;
        var notRequired = false;
        var sawProfile = false;
        var sawNotRequired = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireProperty(ref reader, ref properties);
            var name = ReadString(ref reader, "mosaica property name");
            if (!reader.Read()) throw Invalid("mosaica property is truncated");
            switch (name)
            {
                case "attributionProfileId":
                    if (sawProfile) throw Duplicate("mosaica.attributionProfileId");
                    sawProfile = true;
                    profile = ReadNullableText(ref reader, "mosaica.attributionProfileId", allowNull: false);
                    if (!string.Equals(profile, "openstreetmap", StringComparison.Ordinal))
                        throw Invalid("attributionProfileId must be exactly 'openstreetmap'");
                    break;
                case "isAttributionNotRequired":
                    if (sawNotRequired) throw Duplicate("mosaica.isAttributionNotRequired");
                    sawNotRequired = true;
                    if (reader.TokenType is not JsonTokenType.True and not JsonTokenType.False)
                        throw Invalid("isAttributionNotRequired must be a JSON boolean");
                    notRequired = reader.GetBoolean();
                    break;
                default:
                    throw new PmTilesArchiveException(
                        $"Unsupported: mosaica metadata property '{name}' is unsupported.");
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject)
            throw Invalid("mosaica object is truncated");
        return (profile, notRequired);
    }

    private static void RequireProperty(ref Utf8JsonReader reader, ref int properties)
    {
        if (reader.TokenType != JsonTokenType.PropertyName)
            throw Invalid("metadata object contains a non-property token");
        if (++properties > MaxProperties)
            throw Invalid("metadata property count exceeds the configured limit");
    }

    private static void SkipUnknownValue(
        ref Utf8JsonReader reader,
        ref int properties,
        CancellationToken cancellationToken)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            _ = ReadString(ref reader, "unknown metadata string");
            return;
        }
        if (reader.TokenType is not JsonTokenType.StartArray and not JsonTokenType.StartObject)
            return;

        var startDepth = reader.CurrentDepth;
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                RequireProperty(ref reader, ref properties);
                _ = ReadString(ref reader, "unknown metadata property name");
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                _ = ReadString(ref reader, "unknown metadata string");
            }
            else if ((reader.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject)
                     && reader.CurrentDepth == startDepth)
            {
                return;
            }
        }
        throw Invalid("unknown metadata value is truncated");
    }

    private static string? ReadNullableText(
        ref Utf8JsonReader reader,
        string name,
        bool allowNull)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            if (allowNull) return null;
            throw Invalid($"{name} must not be null");
        }
        if (reader.TokenType != JsonTokenType.String)
            throw Invalid($"{name} must be a string");
        var value = ReadString(ref reader, name);
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim())
            throw Invalid($"{name} must be non-blank with no edge whitespace");
        return value;
    }

    private static string ReadString(ref Utf8JsonReader reader, string name)
    {
        var byteLength = reader.HasValueSequence
            ? reader.ValueSequence.Length
            : reader.ValueSpan.Length;
        if (byteLength > MaxStringBytes)
            throw Invalid($"{name} exceeds the configured string limit");
        return reader.GetString() ?? throw Invalid($"{name} must not be null");
    }

    private static PmTilesArchiveException Invalid(string message) =>
        new($"InvalidValue: {message}.");

    private static PmTilesArchiveException Duplicate(string path) =>
        new($"DuplicateProperty: '{path}' is duplicated.");
}
