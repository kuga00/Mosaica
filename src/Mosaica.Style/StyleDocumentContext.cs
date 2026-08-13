using System.Collections.ObjectModel;

namespace Mosaica.Style;

/// <summary>Describes the raw source references retained from a style document.</summary>
public sealed class SourceReferenceDescriptor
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
public sealed class StyleBaseLocation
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
public sealed class StyleDocumentContext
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
}

/// <summary>Describes one source binding requested from a document context.</summary>
public sealed class SourceBindingRequest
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
