using System.Globalization;
using System.Text;

namespace Mosaica.Control;

internal static class AttributionMarkupParser
{
    internal const int MaxMarkupLength = 16_384;
    internal const int MaxTextLength = 4_096;
    internal const int MaxLinks = 32;
    internal const int MaxDepth = 8;

    internal static AttributionMarkupParseResult Parse(string? markup, string providerId)
    {
        if (markup is null) return AttributionMarkupParseResult.Missing();
        if (markup.Length > MaxMarkupLength)
            return AttributionMarkupParseResult.Invalid("Attribution markup length is invalid.");
        try
        {
            AttributionValidation.Text(providerId, nameof(providerId));
            return new Extractor(markup).Extract(providerId);
        }
        catch (MarkupLimitException exception)
        {
            return AttributionMarkupParseResult.Invalid(exception.Message);
        }
        catch (ArgumentException)
        {
            return AttributionMarkupParseResult.Invalid("Attribution markup is invalid.");
        }
    }

    internal static bool IsHttpsLink(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Length != 0;

    private sealed class Extractor(string markup)
    {
        private readonly StringBuilder _display = new();
        private readonly List<AttributionLink> _links = [];
        private readonly List<string> _elements = [];
        private Uri? _anchor;
        private int _anchorStart;
        private bool _suppressedBody;

        internal AttributionMarkupParseResult Extract(string providerId)
        {
            int pos = 0;
            while (pos < markup.Length)
            {
                if (markup[pos] != '<')
                {
                    int next = markup.IndexOf('<', pos);
                    if (next < 0) next = markup.Length;
                    Append(DecodeReferences(markup.AsSpan(pos, next - pos)));
                    pos = next;
                    continue;
                }

                var rest = markup.AsSpan(pos);
                if (rest.StartsWith("<!--", StringComparison.Ordinal))
                {
                    pos = SkipThrough(pos + 4, "-->");
                    continue;
                }
                if (rest.StartsWith("<![CDATA[", StringComparison.Ordinal))
                {
                    pos = SkipThrough(pos + 9, "]]>");
                    continue;
                }
                if (rest.StartsWith("<!", StringComparison.Ordinal) || rest.StartsWith("<?", StringComparison.Ordinal))
                {
                    pos = SkipThrough(pos + 2, ">");
                    continue;
                }
                if (!TryReadTag(markup, pos, out var tag))
                {
                    Append("<");
                    pos++;
                    continue;
                }

                pos = tag.End;
                if (tag.Closing)
                {
                    CloseThrough(_elements.LastIndexOf(tag.Name));
                    continue;
                }
                if (tag.Name == "br") Append(" ");
                if (IsVoid(tag.Name)) continue;

                if (tag.Name == "a") CloseThrough(_elements.LastIndexOf("a"));
                if (_elements.Count == MaxDepth) throw new MarkupLimitException("Attribution markup nesting is too deep.");
                _elements.Add(tag.Name);
                if (tag.Name is "script" or "style")
                {
                    _suppressedBody = true;
                    pos = SkipRawBody(pos, tag.Name);
                    CloseThrough(_elements.Count - 1);
                }
                else if (tag.Name == "a")
                {
                    var href = FirstHref(markup.AsSpan(tag.Attributes, tag.End - 1 - tag.Attributes));
                    _anchor = href is not null && Uri.TryCreate(href.Trim(), UriKind.Absolute, out var uri) && IsHttpsLink(uri)
                        ? uri : null;
                    _anchorStart = _display.Length;
                }
            }

            CloseThrough(0);
            string display = _display.ToString().Trim();
            if (display.Length == 0)
                return _suppressedBody ? AttributionMarkupParseResult.Invalid("Attribution markup has no readable text.")
                    : AttributionMarkupParseResult.Missing();
            return AttributionMarkupParseResult.Valid(AttributionDeclaration.Declared(
                [new AttributionEntry(providerId, display, _links)]));
        }

        private int SkipThrough(int start, string terminator)
        {
            int index = markup.IndexOf(terminator, start, StringComparison.Ordinal);
            return index < 0 ? markup.Length : index + terminator.Length;
        }

        private int SkipRawBody(int pos, string name)
        {
            while ((pos = markup.IndexOf('<', pos)) >= 0)
            {
                var rest = markup.AsSpan(pos);
                int nameEnd = name.Length + 2;
                if (rest.Length > nameEnd && rest[1] == '/' && rest[2..nameEnd].Equals(name, StringComparison.OrdinalIgnoreCase)
                    && IsTagBoundary(rest[nameEnd]) && TryReadTag(markup, pos, out var closing))
                    return closing.End;
                pos++;
            }
            return markup.Length;
        }

        private void Append(string text)
        {
            if (text.Length > MaxTextLength - _display.Length)
                throw new MarkupLimitException("Attribution markup text is too long.");
            _display.Append(text);
        }

        private void CloseThrough(int index)
        {
            if (index < 0) return;
            for (int i = _elements.Count - 1; i >= index; i--)
            {
                if (_elements[i] == "a" && _anchor is { } href)
                {
                    var label = _display.ToString(_anchorStart, _display.Length - _anchorStart).Trim();
                    if (label.Length != 0)
                    {
                        if (_links.Count == MaxLinks)
                            throw new MarkupLimitException("Attribution markup has too many links.");
                        _links.Add(new AttributionLink(AttributionLinkKind.Provider, label, href));
                    }
                    _anchor = null;
                }
                _elements.RemoveAt(i);
            }
        }
    }

    private static bool IsVoid(string name) => name is "area" or "base" or "br" or "col" or "embed" or "hr" or "img"
        or "input" or "link" or "meta" or "param" or "source" or "track" or "wbr";

    private static bool IsTagBoundary(char c) => c is '/' or '>' || IsSpace(c);
    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';

    private static bool TryReadTag(string value, int start, out Tag tag)
    {
        tag = default;
        int nameStart = start + 1;
        bool closing = nameStart < value.Length && value[nameStart] == '/';
        if (closing) nameStart++;
        if (nameStart >= value.Length || !char.IsAsciiLetter(value[nameStart])) return false;
        int nameEnd = nameStart + 1;
        while (nameEnd < value.Length && !IsTagBoundary(value[nameEnd]))
        {
            if (value[nameEnd] is '<' or '\'' or '"' or '=') return false;
            nameEnd++;
        }

        char quote = '\0';
        for (int i = nameEnd; i < value.Length; i++)
        {
            char c = value[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '\'' or '"') quote = c;
            else if (c == '<') return false;
            else if (c == '>')
            {
                tag = new Tag(value[nameStart..nameEnd].ToLowerInvariant(), closing, nameEnd, i + 1);
                return true;
            }
        }
        return false;
    }

    private static string? FirstHref(ReadOnlySpan<char> attributes)
    {
        int i = 0;
        while (i < attributes.Length)
        {
            if (IsSpace(attributes[i]) || attributes[i] is '/' or '=')
            {
                i++;
                continue;
            }
            int start = i++;
            while (i < attributes.Length && !IsSpace(attributes[i]) && attributes[i] is not ('=' or '/')) i++;
            bool href = attributes[start..i].Equals("href", StringComparison.OrdinalIgnoreCase);
            while (i < attributes.Length && IsSpace(attributes[i])) i++;
            if (i == attributes.Length || attributes[i] != '=')
            {
                if (href) return "";
                continue;
            }
            i++;
            while (i < attributes.Length && IsSpace(attributes[i])) i++;
            if (i == attributes.Length) return href ? "" : null;
            char quote = attributes[i];
            bool quoted = quote is '\'' or '"';
            start = quoted ? ++i : i;
            while (i < attributes.Length && (quoted ? attributes[i] != quote : !IsSpace(attributes[i]))) i++;
            if (href) return DecodeReferences(attributes[start..i]);
            if (quoted && i < attributes.Length) i++;
        }
        return null;
    }

    private static string DecodeReferences(ReadOnlySpan<char> input)
    {
        if (!input.Contains('&')) return input.ToString();
        var output = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length;)
        {
            if (input[i] == '&' && TryDecodeReference(input[(i + 1)..], out var rune, out int consumed))
            {
                output.Append(rune.ToString());
                i += 1 + consumed;
            }
            else output.Append(input[i++]);
        }
        return output.ToString();
    }

    private static bool TryDecodeReference(ReadOnlySpan<char> tail, out Rune rune, out int consumed)
    {
        rune = default;
        consumed = 0;
        if (tail.Length == 0) return false;
        if (tail[0] == '#')
        {
            bool hex = tail.Length > 1 && tail[1] is 'x' or 'X';
            int start = hex ? 2 : 1, end = start;
            while (end < tail.Length && (hex ? char.IsAsciiHexDigit(tail[end]) : char.IsAsciiDigit(tail[end]))) end++;
            if (end == start || end == tail.Length || tail[end] != ';'
                || !int.TryParse(tail[start..end], hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                    CultureInfo.InvariantCulture, out int codePoint)
                || codePoint == 0 || !Rune.TryCreate(codePoint, out rune)) return false;
            consumed = end + 1;
            return true;
        }

        // This deliberately small set is documented in the S3 blueprint.
        int nameLength = 0;
        while (nameLength < tail.Length && nameLength < 5 && char.IsAsciiLetterOrDigit(tail[nameLength])) nameLength++;
        bool semicolon = nameLength < tail.Length && tail[nameLength] == ';';
        char? decoded = tail[..nameLength] switch
        {
            "copy" when semicolon || nameLength == tail.Length || tail[nameLength] != '=' => '©',
            "amp" when semicolon => '&',
            "lt" when semicolon => '<',
            "gt" when semicolon => '>',
            "quot" when semicolon => '"',
            "apos" when semicolon => '\'',
            _ => null,
        };
        if (decoded is not { } character) return false;
        rune = new Rune(character);
        consumed = nameLength + (semicolon ? 1 : 0);
        return true;
    }

    private readonly record struct Tag(string Name, bool Closing, int Attributes, int End);
    private sealed class MarkupLimitException(string message) : Exception(message);
}

internal sealed class AttributionMarkupParseResult
{
    private AttributionMarkupParseResult(AttributionDeclaration? declaration, string? error)
        => (Declaration, Error) = (declaration, error);

    internal bool IsValid => Declaration is not null;
    internal bool IsMissing => Declaration is null && Error is null;
    internal AttributionDeclaration? Declaration { get; }
    internal string? Error { get; }

    internal static AttributionMarkupParseResult Valid(AttributionDeclaration declaration) => new(declaration, null);
    internal static AttributionMarkupParseResult Missing() => new(null, null);
    internal static AttributionMarkupParseResult Invalid(string error) => new(null, error);

    internal AttributionContribution? Bind(AttributionResourceKey key, AttributionInputKind inputKind, long inputSequence) =>
        Declaration is { } declaration ? new AttributionContribution(key, inputKind, inputSequence, declaration)
        : Error is { } error ? new AttributionContribution(key, inputKind, inputSequence, AttributionDeclaration.Unknown(error), error)
        : null;

    internal void AddTo(List<AttributionContribution> contributions, AttributionResourceKey key,
        AttributionInputKind inputKind, long inputSequence)
    {
        if (Bind(key, inputKind, inputSequence) is { } contribution) contributions.Add(contribution);
    }
}
