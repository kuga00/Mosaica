using System.Collections.ObjectModel;

namespace Mosaica.Demo.Avalonia;

internal enum SampleAttributionResourceKind
{
    Data,
    Schema,
    Style,
    Glyphs,
    Sprite,
    Font,
    Icon,
}

internal enum SampleAttributionLinkKind
{
    Origin,
    License,
    Terms,
    Provider,
}

internal sealed record SampleAttributionResource(
    string Id,
    SampleAttributionResourceKind Kind,
    string Identity);

internal sealed record SampleAttributionLink(
    SampleAttributionLinkKind Kind,
    string Label,
    Uri Uri);

internal sealed class SampleAttributionEntry : IEquatable<SampleAttributionEntry>
{
    internal SampleAttributionEntry(
        string providerId,
        string displayText,
        IReadOnlyList<string> appliesTo,
        IReadOnlyList<SampleAttributionLink> links)
    {
        ProviderId = providerId;
        DisplayText = displayText;
        AppliesTo = Snapshot(appliesTo);
        Links = Snapshot(links);
    }

    internal string ProviderId { get; }
    internal string DisplayText { get; }
    internal IReadOnlyList<string> AppliesTo { get; }
    internal IReadOnlyList<SampleAttributionLink> Links { get; }

    public bool Equals(SampleAttributionEntry? other) => other is not null
        && string.Equals(ProviderId, other.ProviderId, StringComparison.Ordinal)
        && string.Equals(DisplayText, other.DisplayText, StringComparison.Ordinal)
        && AppliesTo.SequenceEqual(other.AppliesTo, StringComparer.Ordinal)
        && Links.SequenceEqual(other.Links);

    public override bool Equals(object? obj) => Equals(obj as SampleAttributionEntry);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ProviderId, StringComparer.Ordinal);
        hash.Add(DisplayText, StringComparer.Ordinal);
        foreach (var id in AppliesTo) hash.Add(id, StringComparer.Ordinal);
        foreach (var link in Links) hash.Add(link);
        return hash.ToHashCode();
    }

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values) =>
        new ReadOnlyCollection<T>(values.ToArray());
}

internal sealed class SampleAttributionSnapshot
{
    internal SampleAttributionSnapshot(
        IReadOnlyList<SampleAttributionResource> resources,
        IReadOnlyList<SampleAttributionEntry> entries)
    {
        Resources = new ReadOnlyCollection<SampleAttributionResource>(resources.ToArray());
        Entries = new ReadOnlyCollection<SampleAttributionEntry>(entries.ToArray());
    }

    internal IReadOnlyList<SampleAttributionResource> Resources { get; }
    internal IReadOnlyList<SampleAttributionEntry> Entries { get; }
    internal int TotalLinkCount => Entries.Sum(static entry => entry.Links.Count);
}

internal sealed record SampleAttributionBinding(
    string SourceId,
    string? SourceAttribution,
    string StyleSha256,
    string? GlyphsUri,
    string? SpriteUri,
    string PmTilesFileName,
    long PmTilesByteLength,
    string PmTilesSha256);

internal sealed record SampleAttributionManifestDocument(
    SampleAttributionBinding Binding,
    SampleAttributionSnapshot Snapshot,
    IReadOnlyDictionary<SampleAttributionResourceKind, string> NotApplicable);
