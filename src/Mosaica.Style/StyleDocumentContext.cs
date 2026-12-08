using System.Collections.ObjectModel;

namespace Mosaica.Style;

/// <summary>Describes the raw source references retained from a style document.</summary>
internal sealed class SourceReferenceDescriptor
{
    internal SourceReferenceDescriptor(
        string? singleReference,
        IReadOnlyList<string> tileTemplates)
    {
        ArgumentNullException.ThrowIfNull(tileTemplates);

        SingleReference = singleReference;
        TileTemplates = new ReadOnlyCollection<string>(tileTemplates.ToArray());
    }

    /// <summary>Gets the optional single source reference, such as a URL.</summary>
    public string? SingleReference { get; }

    /// <summary>Gets the source tile templates in their document order.</summary>
    public IReadOnlyList<string> TileTemplates { get; }
}

/// <summary>Wraps the opaque base location supplied by the style owner.</summary>
internal sealed class StyleBaseLocation
{
    public StyleBaseLocation(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    /// <summary>Gets the opaque base value without interpreting it.</summary>
    public string Value { get; }
}

/// <summary>Pairs a compiled style with the base location used to load it.</summary>
internal sealed class StyleDocumentContext
{
    private StyleDocumentContext(CompiledStyle style, StyleBaseLocation baseLocation)
    {
        Style = style;
        Base = baseLocation;
    }

    /// <summary>Loads a style and binds it to an opaque base location.</summary>
    public static StyleDocumentContext Load(
        ReadOnlySpan<byte> utf8Json,
        StyleBaseLocation baseLocation)
    {
        ArgumentNullException.ThrowIfNull(baseLocation);

        var style = StyleCompiler.Compile(utf8Json);
        return new StyleDocumentContext(style, baseLocation);
    }

    /// <summary>Gets the compiled style retained by this context.</summary>
    public CompiledStyle Style { get; }

    /// <summary>Gets the base location retained by this context.</summary>
    public StyleBaseLocation Base { get; }

    /// <summary>Creates a source binding request from this style/base pair.</summary>
    public SourceBindingRequest CreateBindingRequest(string sourceId)
    {
        ArgumentNullException.ThrowIfNull(sourceId);

        var source = Style.Sources.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, sourceId, StringComparison.Ordinal));

        if (source is null)
        {
            throw new ArgumentException(
                $"The style does not contain a usable source with id '{sourceId}'.",
                nameof(sourceId));
        }

        return new SourceBindingRequest(source.Id, source.Reference, Base);
    }

    /// <summary>Creates a glyph asset request without interpreting the raw reference or range.</summary>
    public GlyphAssetBindingRequest CreateGlyphAssetBindingRequest(
        IReadOnlyList<string> fontStack,
        string range)
    {
        if (Style.Glyphs is null)
        {
            throw new InvalidOperationException("The style does not define a glyphs descriptor.");
        }

        ValidateFontStack(fontStack);
        ValidateNonBlank(range, nameof(range));

        return new GlyphAssetBindingRequest(Style.Glyphs, Base, fontStack, range);
    }

    /// <summary>Creates a sprite asset request without interpreting the raw reference.</summary>
    public SpriteAssetBindingRequest CreateSpriteAssetBindingRequest(
        SpriteArtifactKind artifactKind,
        SpritePixelRatio pixelRatio)
    {
        if (Style.Sprite is null)
        {
            throw new InvalidOperationException("The style does not define a sprite descriptor.");
        }

        ValidateArtifactKind(artifactKind);
        ValidatePixelRatio(pixelRatio);

        return new SpriteAssetBindingRequest(Style.Sprite, Base, artifactKind, pixelRatio);
    }

    private static void ValidateFontStack(IReadOnlyList<string> fontStack)
    {
        ArgumentNullException.ThrowIfNull(fontStack);

        if (fontStack.Count == 0)
        {
            throw new ArgumentException("The font stack must contain at least one value.", nameof(fontStack));
        }

        for (var index = 0; index < fontStack.Count; index++)
        {
            if (fontStack[index] is null || string.IsNullOrWhiteSpace(fontStack[index]))
            {
                throw new ArgumentException(
                    "The font stack must not contain null or blank values.",
                    nameof(fontStack));
            }
        }
    }

    private static void ValidateNonBlank(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("The value must not be blank.", parameterName);
        }
    }

    private static void ValidateArtifactKind(SpriteArtifactKind artifactKind)
    {
        if (artifactKind is not SpriteArtifactKind.Json and not SpriteArtifactKind.Png)
        {
            throw new ArgumentOutOfRangeException(nameof(artifactKind), artifactKind, "The artifact kind is not defined.");
        }
    }

    private static void ValidatePixelRatio(SpritePixelRatio pixelRatio)
    {
        if (pixelRatio is not SpritePixelRatio.OneX and not SpritePixelRatio.TwoX)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelRatio), pixelRatio, "The pixel ratio is not defined.");
        }
    }
}

/// <summary>Describes one source binding requested from a document context.</summary>
internal sealed class SourceBindingRequest
{
    internal SourceBindingRequest(
        string sourceId,
        SourceReferenceDescriptor reference,
        StyleBaseLocation baseLocation)
    {
        SourceId = sourceId;
        Reference = reference;
        Base = baseLocation;
    }

    /// <summary>Gets the source identifier requested by the caller.</summary>
    public string SourceId { get; }

    /// <summary>Gets the raw source reference descriptor.</summary>
    public SourceReferenceDescriptor Reference { get; }

    /// <summary>Gets the base location retained by the owning context.</summary>
    public StyleBaseLocation Base { get; }
}
