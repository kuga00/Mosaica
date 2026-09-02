namespace Mosaica.Control.Tests;

public sealed class AttributionValueTests
{
    [Fact]
    public void A1_ResourceKeyUsesAllFieldsForOrdinalValueEquality()
    {
        var binding = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var key = Key(AttributionResourceKind.Data, "roads", "opaque-A", AttributionResourceOriginKind.Uri, binding);
        var equal = Key(AttributionResourceKind.Data, "roads", "opaque-A", AttributionResourceOriginKind.Uri, binding);

        Assert.Equal(key, equal);
        Assert.Equal(key.GetHashCode(), equal.GetHashCode());
        Assert.NotEqual(key, Key(AttributionResourceKind.Style, "roads", "opaque-A", AttributionResourceOriginKind.Uri, binding));
        Assert.NotEqual(key, Key(AttributionResourceKind.Data, "Roads", "opaque-A", AttributionResourceOriginKind.Uri, binding));
        Assert.NotEqual(key, Key(AttributionResourceKind.Data, "roads", "opaque-a", AttributionResourceOriginKind.Uri, binding));
        Assert.NotEqual(key, Key(AttributionResourceKind.Data, "roads", "opaque-A", AttributionResourceOriginKind.File, binding));
        Assert.NotEqual(key, Key(AttributionResourceKind.Data, "roads", "opaque-A", AttributionResourceOriginKind.Uri, Guid.NewGuid()));
    }

    [Fact]
    public void A1_LinkEqualityUsesKindLabelAndOriginalStringPairwise()
    {
        var normalized = new Uri("https://example.test/a/../credit", UriKind.Absolute);
        var direct = new Uri("https://example.test/credit", UriKind.Absolute);
        Assert.Equal(normalized, direct);

        var baseline = new AttributionLink(AttributionLinkKind.Provider, "Provider", normalized);
        var equal = new AttributionLink(AttributionLinkKind.Provider, "Provider", new Uri(normalized.OriginalString));
        var differentKind = new AttributionLink(AttributionLinkKind.License, "Provider", normalized);
        var differentLabel = new AttributionLink(AttributionLinkKind.Provider, "provider", normalized);
        var differentOriginalString = new AttributionLink(AttributionLinkKind.Provider, "Provider", direct);

        Assert.Equal(baseline, equal);
        Assert.Equal(baseline.GetHashCode(), equal.GetHashCode());
        Assert.NotEqual(baseline, differentKind);
        Assert.NotEqual(baseline, differentLabel);
        Assert.NotEqual(baseline, differentOriginalString);
    }

    [Fact]
    public void A1_EntryEqualityUsesProviderDisplayTextAndOrderedLinksPairwise()
    {
        var origin = Link(AttributionLinkKind.Origin, "Origin", "https://example.test/");
        var license = Link(AttributionLinkKind.License, "License", "https://example.test/license");
        var baseline = new AttributionEntry("provider", "Credit", new[] { origin, license });
        var equal = new AttributionEntry(
            "provider",
            "Credit",
            new[]
            {
                Link(AttributionLinkKind.Origin, "Origin", "https://example.test/"),
                Link(AttributionLinkKind.License, "License", "https://example.test/license"),
            });
        var differentProvider = new AttributionEntry("Provider", "Credit", new[] { origin, license });
        var differentDisplay = new AttributionEntry("provider", "credit", new[] { origin, license });
        var reordered = new AttributionEntry("provider", "Credit", new[] { license, origin });

        Assert.Equal(baseline, equal);
        Assert.Equal(baseline.GetHashCode(), equal.GetHashCode());
        Assert.NotEqual(baseline, differentProvider);
        Assert.NotEqual(baseline, differentDisplay);
        Assert.NotEqual(baseline, reordered);
    }

    [Fact]
    public void A1_CollectionsAreCopiedAndReadOnly()
    {
        var originalLinks = new[] { Link(AttributionLinkKind.Origin, "Origin", "https://example.test/") };
        var entry = new AttributionEntry("provider", "Credit", originalLinks);
        originalLinks[0] = Link(AttributionLinkKind.Terms, "Changed", "https://example.test/changed");
        Assert.Equal("Origin", entry.Links[0].Label);
        Assert.Throws<NotSupportedException>(() => ((IList<AttributionLink>)entry.Links).Add(originalLinks[0]));

        var originalEntries = new[] { entry };
        var declaration = AttributionDeclaration.Declared(originalEntries);
        originalEntries[0] = new AttributionEntry("other", "Other", Array.Empty<AttributionLink>());
        Assert.Same(entry, declaration.Entries[0]);
        Assert.Throws<NotSupportedException>(() => ((IList<AttributionEntry>)declaration.Entries).Clear());
    }

    [Fact]
    public void A1_InternalIssueAndResolutionCollectionsAreCopiedAndReadOnly()
    {
        var key = Key();
        var entry = Entry("provider", "Credit");
        var inputKinds = new List<AttributionInputKind> { AttributionInputKind.StyleMetadata };
        var issue = new AttributionIssue(AttributionIssueKind.Unknown, key, "unknown", inputKinds);
        var entries = new List<AttributionEntry> { entry };
        var issues = new List<AttributionIssue> { issue };
        var covered = new List<AttributionResourceKey> { key };
        var resolution = new AttributionResolution(
            AttributionComplianceState.HasUnknown,
            entries,
            issues,
            covered);

        inputKinds.Add(AttributionInputKind.Caller);
        entries.Clear();
        issues.Clear();
        covered.Clear();

        Assert.Equal(new[] { AttributionInputKind.StyleMetadata }, issue.InputKinds);
        Assert.Equal(new[] { entry }, resolution.Entries);
        Assert.Equal(new[] { issue }, resolution.Issues);
        Assert.Equal(new[] { key }, resolution.CoveredResources);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<AttributionInputKind>)issue.InputKinds).Add(AttributionInputKind.Caller));
        Assert.Throws<NotSupportedException>(() => ((IList<AttributionEntry>)resolution.Entries).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<AttributionIssue>)resolution.Issues).Clear());
        Assert.Throws<NotSupportedException>(() =>
            ((IList<AttributionResourceKey>)resolution.CoveredResources).Clear());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    public void A1_TextValuesRejectNullBlankAndSurroundingWhitespace(string? invalid)
    {
        Assert.ThrowsAny<ArgumentException>(() => Key(resourceId: invalid!));
        Assert.ThrowsAny<ArgumentException>(() => new AttributionEntry(invalid!, "Credit", Array.Empty<AttributionLink>()));
        Assert.ThrowsAny<ArgumentException>(() => new AttributionEntry("provider", invalid!, Array.Empty<AttributionLink>()));
        Assert.ThrowsAny<ArgumentException>(() => AttributionDeclaration.Unknown(invalid!));
    }

    [Fact]
    public void A1_ConstructorsRejectIllegalEnumsSequencesUrisAndPayloads()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Key(kind: (AttributionResourceKind)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => Key(originKind: (AttributionResourceOriginKind)99));
        Assert.Throws<ArgumentException>(() => Key(bindingId: Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AttributionDeclarationInput(
            AttributionInputKind.Caller, -1, AttributionDeclaration.Unknown("unknown")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AttributionDeclarationInput(
            (AttributionInputKind)99, 0, AttributionDeclaration.Unknown("unknown")));
        Assert.Throws<ArgumentException>(() => new AttributionLink(
            AttributionLinkKind.Provider, "Provider", new Uri("http://example.test/")));
        Assert.Throws<ArgumentException>(() => new AttributionLink(
            AttributionLinkKind.Provider, "Provider", new Uri("/relative", UriKind.Relative)));
        Assert.Throws<ArgumentException>(() => AttributionDeclaration.Declared(Array.Empty<AttributionEntry>()));
    }

    [Fact]
    public void A1_DeclarationUnionHasOnlyLegalPayloadShapes()
    {
        var entry = new AttributionEntry("provider", "Credit", Array.Empty<AttributionLink>());
        var declared = AttributionDeclaration.Declared(new[] { entry });
        var notRequired = AttributionDeclaration.NotRequired("public domain");
        var unknown = AttributionDeclaration.Unknown("metadata absent");

        Assert.Equal(AttributionDeclarationKind.Declared, declared.Kind);
        Assert.Equal(new[] { entry }, declared.Entries);
        Assert.Null(declared.Reason);
        Assert.Equal(AttributionDeclarationKind.NotRequired, notRequired.Kind);
        Assert.Empty(notRequired.Entries);
        Assert.Equal("public domain", notRequired.Reason);
        Assert.Equal(AttributionDeclarationKind.Unknown, unknown.Kind);
        Assert.Empty(unknown.Entries);
        Assert.Equal("metadata absent", unknown.Reason);
    }

    [Fact]
    public void A7_OpenStreetMapProfileIsTypedCallerInputWithCopyrightAndOdblLinks()
    {
        var input = AttributionProfiles.OpenStreetMap(7);

        Assert.Equal(AttributionInputKind.Caller, input.InputKind);
        Assert.Equal(7, input.InputSequence);
        Assert.Equal(AttributionDeclarationKind.Declared, input.Declaration.Kind);
        var entry = Assert.Single(input.Declaration.Entries);
        Assert.Equal("openstreetmap", entry.ProviderId);
        Assert.Contains("OpenStreetMap", entry.DisplayText, StringComparison.Ordinal);
        Assert.Contains(entry.Links, link =>
            link.Uri.OriginalString == "https://www.openstreetmap.org/copyright");
        Assert.Contains(entry.Links, link =>
            link.Label.Contains("ODbL", StringComparison.Ordinal)
            && link.Uri.Scheme == Uri.UriSchemeHttps);
    }

    internal static AttributionResourceKey Key(
        AttributionResourceKind kind = AttributionResourceKind.Data,
        string resourceId = "resource",
        string contentIdentity = "opaque-identity",
        AttributionResourceOriginKind originKind = AttributionResourceOriginKind.Caller,
        Guid? bindingId = null) => new(kind, resourceId, contentIdentity, originKind, bindingId ?? Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));

    internal static AttributionLink Link(AttributionLinkKind kind, string label, string uri) =>
        new(kind, label, new Uri(uri, UriKind.Absolute));

    internal static AttributionEntry Entry(string id, string? text = null, params AttributionLink[] links) =>
        new(id, text ?? id, links);

    internal static AttributionContribution Contribution(
        AttributionResourceKey key,
        AttributionInputKind kind,
        long sequence,
        AttributionDeclaration declaration) => new(key, kind, sequence, declaration);
}
