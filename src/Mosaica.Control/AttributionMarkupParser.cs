using System.Xml;

namespace Mosaica.Control;

internal static class AttributionMarkupParser
{
    internal const int MaxMarkupLength = 16_384;
    internal const int MaxTextLength = 4_096;
    internal const int MaxLinks = 32;
    internal const int MaxDepth = 8;

    internal static AttributionMarkupParseResult Parse(string? markup, string providerId)
    {
        try
        {
            AttributionValidation.Text(providerId, nameof(providerId));
            if (markup is null || markup.Length == 0 || markup.Length > MaxMarkupLength)
                return AttributionMarkupParseResult.Invalid("Attribution markup length is invalid.");

            var settings = new XmlReaderSettings
            {
                ConformanceLevel = ConformanceLevel.Document,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = false,
                IgnoreProcessingInstructions = false,
                MaxCharactersInDocument = MaxMarkupLength + 32L,
            };
            using var reader = XmlReader.Create(new StringReader("<mosaica-root>" + markup + "</mosaica-root>"), settings);
            var display = new System.Text.StringBuilder();
            var links = new List<AttributionLink>();
            string? anchorHref = null;
            var anchorText = new System.Text.StringBuilder();
            var anchorDepth = -1;

            while (reader.Read())
            {
                if (reader.Depth > MaxDepth)
                    return AttributionMarkupParseResult.Invalid("Attribution markup nesting is too deep.");
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element when reader.Depth == 0 && reader.LocalName == "mosaica-root":
                        break;
                    case XmlNodeType.EndElement when reader.Depth == 0 && reader.LocalName == "mosaica-root":
                        break;
                    case XmlNodeType.Element when reader.LocalName == "a" && reader.NamespaceURI.Length == 0:
                        if (anchorHref is not null || reader.IsEmptyElement || reader.Depth != 1)
                            return AttributionMarkupParseResult.Invalid("Anchor structure is invalid.");
                        if (reader.AttributeCount != 1 || reader.GetAttribute("href") is not { } href)
                            return AttributionMarkupParseResult.Invalid("Anchor attributes are invalid.");
                        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
                            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                            return AttributionMarkupParseResult.Invalid("Anchor URI must be absolute HTTPS.");
                        anchorHref = href;
                        anchorDepth = reader.Depth;
                        break;
                    case XmlNodeType.EndElement when reader.LocalName == "a" && reader.Depth == anchorDepth:
                        if (anchorHref is null)
                            return AttributionMarkupParseResult.Invalid("Anchor structure is invalid.");
                        var label = anchorText.ToString();
                        var link = new AttributionLink(
                            AttributionLinkKind.Provider,
                            label,
                            new Uri(anchorHref, UriKind.Absolute));
                        links.Add(link);
                        if (links.Count > MaxLinks)
                            return AttributionMarkupParseResult.Invalid("Attribution markup has too many links.");
                        display.Append(label);
                        anchorHref = null;
                        anchorText.Clear();
                        anchorDepth = -1;
                        break;
                    case XmlNodeType.Text:
                    case XmlNodeType.Whitespace:
                    case XmlNodeType.SignificantWhitespace:
                        if (anchorHref is null) display.Append(reader.Value);
                        else anchorText.Append(reader.Value);
                        if (display.Length + anchorText.Length > MaxTextLength)
                            return AttributionMarkupParseResult.Invalid("Attribution markup text is too long.");
                        break;
                    default:
                        return AttributionMarkupParseResult.Invalid("Attribution markup contains an unsupported node.");
                }
            }

            if (anchorHref is not null)
                return AttributionMarkupParseResult.Invalid("Anchor is not closed.");
            var text = display.ToString();
            var entry = new AttributionEntry(providerId, text, links);
            return AttributionMarkupParseResult.Valid(AttributionDeclaration.Declared(new[] { entry }));
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            return AttributionMarkupParseResult.Invalid("Attribution markup is invalid.");
        }
    }
}

internal sealed class AttributionMarkupParseResult
{
    private AttributionMarkupParseResult(bool isValid, AttributionDeclaration? declaration, string? error)
    {
        IsValid = isValid;
        Declaration = declaration;
        Error = error;
    }

    internal bool IsValid { get; }
    internal AttributionDeclaration? Declaration { get; }
    internal string? Error { get; }

    internal static AttributionMarkupParseResult Valid(AttributionDeclaration declaration) =>
        new(true, declaration ?? throw new ArgumentNullException(nameof(declaration)), null);

    internal static AttributionMarkupParseResult Invalid(string error) =>
        new(false, null, AttributionValidation.Text(error, nameof(error)));

    internal AttributionContribution Bind(
        AttributionResourceKey key,
        AttributionInputKind inputKind,
        long inputSequence) => IsValid
        ? new AttributionContribution(key, inputKind, inputSequence, Declaration!)
        : new AttributionContribution(
            key,
            inputKind,
            inputSequence,
            AttributionDeclaration.Unknown(Error!),
            Error);
}
