using static Mosaica.Control.Tests.AttributionValueTests;

namespace Mosaica.Control.Tests;

public sealed class AttributionAggregatorTests
{
    [Fact]
    public void A2_ResolvedOutputPreservesRequirementAndPerResourceTrustOrder()
    {
        var data = Key(AttributionResourceKind.Data, "data");
        var style = Key(AttributionResourceKind.Style, "style", bindingId: Guid.Parse("10000000-0000-0000-0000-000000000002"));
        var glyphs = Key(AttributionResourceKind.Glyphs, "glyphs", bindingId: Guid.Parse("10000000-0000-0000-0000-000000000003"));
        var sprite = Key(AttributionResourceKind.Sprite, "sprite", bindingId: Guid.Parse("10000000-0000-0000-0000-000000000004"));
        var requirements = new[]
        {
            new AttributionRequirement(data, true),
            new AttributionRequirement(style, true),
            new AttributionRequirement(glyphs, true),
            new AttributionRequirement(sprite, true),
        };
        var contributions = new[]
        {
            Declared(sprite, AttributionInputKind.Caller, 4, "sprite-caller"),
            Declared(data, AttributionInputKind.Caller, 8, "data-caller"),
            Declared(glyphs, AttributionInputKind.AssetMetadata, 5, "glyphs-asset"),
            Declared(style, AttributionInputKind.Caller, 9, "style-caller"),
            Declared(data, AttributionInputKind.ContainerMetadata, 3, "data-container"),
            Declared(sprite, AttributionInputKind.StyleMetadata, 1, "sprite-style"),
            Declared(glyphs, AttributionInputKind.Caller, 7, "glyphs-caller"),
            Declared(style, AttributionInputKind.StyleMetadata, 2, "style-style"),
            Declared(data, AttributionInputKind.StyleMetadata, 1, "data-style"),
            Declared(sprite, AttributionInputKind.AssetMetadata, 2, "sprite-asset"),
            Declared(glyphs, AttributionInputKind.StyleMetadata, 0, "glyphs-style"),
        };

        var result = AttributionAggregator.Resolve(requirements, contributions, AttributionPolicy.RequireResolved);

        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Empty(result.Issues);
        Assert.Equal(new[] { data, style, glyphs, sprite }, result.CoveredResources);
        Assert.Equal(
            new[]
            {
                "data-style", "data-container", "data-caller",
                "style-style", "style-caller",
                "glyphs-style", "glyphs-asset", "glyphs-caller",
                "sprite-style", "sprite-asset", "sprite-caller",
            },
            result.Entries.Select(entry => entry.ProviderId));
    }

    [Theory]
    [InlineData(AttributionPolicy.RequireResolved)]
    [InlineData(AttributionPolicy.AllowUnknown)]
    public void A2_RequiredMissingAndUnknownAreHasUnknown(object policyValue)
    {
        var policy = (AttributionPolicy)policyValue;
        var missing = Key(resourceId: "missing");
        var unknown = Key(resourceId: "unknown", bindingId: Guid.NewGuid());
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(missing, true), new AttributionRequirement(unknown, true) },
            new[]
            {
                Contribution(unknown, AttributionInputKind.Caller, 0, AttributionDeclaration.Unknown("not supplied")),
            },
            policy);

        Assert.Equal(AttributionComplianceState.HasUnknown, result.ComplianceState);
        Assert.Equal(new[] { AttributionIssueKind.Missing, AttributionIssueKind.Unknown }, result.Issues.Select(issue => issue.Kind));
        Assert.Empty(result.CoveredResources);
    }

    [Fact]
    public void A2_OptionalMissingAndUnknownDoNotChangeStateOrCoverage()
    {
        var missing = Key(resourceId: "optional-missing");
        var unknown = Key(resourceId: "optional-unknown", bindingId: Guid.NewGuid());
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(missing, false), new AttributionRequirement(unknown, false) },
            new[] { Contribution(unknown, AttributionInputKind.Caller, 0, AttributionDeclaration.Unknown("unknown")) },
            AttributionPolicy.RequireResolved);

        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Empty(result.Issues);
        Assert.Empty(result.CoveredResources);
    }

    [Fact]
    public void A2_NotRequiredIsCoveredButDoesNotProduceEntries()
    {
        var key = Key();
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[] { Contribution(key, AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("public domain")) },
            AttributionPolicy.RequireResolved);

        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Equal(new[] { key }, result.CoveredResources);
        Assert.Empty(result.Entries);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void A2_DeclaredVersusNotRequiredAndDifferentReasonsAreConflicts()
    {
        var key = Key();
        var declaredConflict = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[]
            {
                Declared(key, AttributionInputKind.StyleMetadata, 0, "declared"),
                Contribution(key, AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("none")),
            },
            AttributionPolicy.AllowUnknown);
        var reasonConflict = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[]
            {
                Contribution(key, AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("one")),
                Contribution(key, AttributionInputKind.Caller, 1, AttributionDeclaration.NotRequired("two")),
            },
            AttributionPolicy.AllowUnknown);

        Assert.Equal(AttributionComplianceState.Invalid, declaredConflict.ComplianceState);
        Assert.Equal(AttributionIssueKind.Conflict, Assert.Single(declaredConflict.Issues).Kind);
        Assert.Equal(AttributionComplianceState.Invalid, reasonConflict.ComplianceState);
        Assert.Equal(AttributionIssueKind.Conflict, Assert.Single(reasonConflict.Issues).Kind);
    }

    [Fact]
    public void A2_MultipleDeclaredDeduplicateExactEntriesAndRejectLogicalConflicts()
    {
        var key = Key();
        var same = Entry("provider", "Credit", Link(AttributionLinkKind.Provider, "Site", "https://one.test/"));
        var deduped = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[]
            {
                Contribution(key, AttributionInputKind.StyleMetadata, 0, AttributionDeclaration.Declared(new[] { same })),
                Contribution(key, AttributionInputKind.Caller, 0, AttributionDeclaration.Declared(new[] { same })),
            },
            AttributionPolicy.RequireResolved);
        Assert.Same(same, Assert.Single(deduped.Entries));

        var displayConflict = ResolveTwoEntries(key, Entry("provider", "One"), Entry("provider", "Two"));
        var linkConflict = ResolveTwoEntries(
            key,
            Entry("a", "A", Link(AttributionLinkKind.Provider, "Site", "https://one.test/")),
            Entry("b", "B", Link(AttributionLinkKind.Provider, "Site", "https://two.test/")));
        Assert.Equal(AttributionIssueKind.Conflict, Assert.Single(displayConflict.Issues).Kind);
        Assert.Equal(AttributionIssueKind.Conflict, Assert.Single(linkConflict.Issues).Kind);
        Assert.Equal(AttributionComplianceState.Invalid, linkConflict.ComplianceState);
    }

    [Theory]
    [InlineData(AttributionPolicy.RequireResolved, AttributionComplianceState.Invalid)]
    [InlineData(AttributionPolicy.AllowUnknown, AttributionComplianceState.HasUnknown)]
    public void A2_ExtraAndBindingMismatchRespectPolicy(
        object policyValue,
        object expectedStateValue)
    {
        var policy = (AttributionPolicy)policyValue;
        var expectedState = (AttributionComplianceState)expectedStateValue;
        var required = Key(resourceId: "roads");
        var mismatch = Key(resourceId: "roads", contentIdentity: "other", bindingId: Guid.NewGuid());
        var extra = Key(resourceId: "buildings", bindingId: Guid.NewGuid());
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(required, false) },
            new[]
            {
                Declared(mismatch, AttributionInputKind.Caller, 0, "mismatch"),
                Declared(extra, AttributionInputKind.Caller, 0, "extra"),
            },
            policy);

        Assert.Equal(expectedState, result.ComplianceState);
        Assert.Equal(new[] { AttributionIssueKind.BindingMismatch, AttributionIssueKind.Extra }, result.Issues.Select(issue => issue.Kind));
    }

    [Fact]
    public void A2_IdentityMismatchDetectsEveryResourceKeyField()
    {
        var binding = Guid.NewGuid();
        var required = Key(AttributionResourceKind.Data, "roads", "opaque", AttributionResourceOriginKind.Uri, binding);
        var variants = new[]
        {
            Key(AttributionResourceKind.Data, "roads", "different", AttributionResourceOriginKind.Uri, binding),
            Key(AttributionResourceKind.Data, "roads", "opaque", AttributionResourceOriginKind.File, binding),
            Key(AttributionResourceKind.Data, "roads", "opaque", AttributionResourceOriginKind.Uri, Guid.NewGuid()),
        };
        foreach (var variant in variants)
        {
            var result = AttributionAggregator.Resolve(
                new[] { new AttributionRequirement(required, false) },
                new[] { Declared(variant, AttributionInputKind.Caller, 0, "credit") },
                AttributionPolicy.RequireResolved);
            Assert.Equal(AttributionIssueKind.BindingMismatch, Assert.Single(result.Issues).Kind);
        }
    }

    [Fact]
    public void A2_SequenceIsUniquePerBindingAndInputKindButRestartsForAnotherBinding()
    {
        var first = Key(resourceId: "first");
        var second = Key(resourceId: "second", bindingId: Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(first, true) },
            new[]
            {
                Declared(first, AttributionInputKind.Caller, 0, "one"),
                Declared(first, AttributionInputKind.Caller, 0, "two"),
            },
            AttributionPolicy.RequireResolved));
        Assert.Throws<ArgumentException>(() => AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(first, true) },
            new[]
            {
                Declared(first, AttributionInputKind.Caller, 1, "one"),
                Declared(first, AttributionInputKind.Caller, 0, "two"),
            },
            AttributionPolicy.RequireResolved));

        var valid = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(first, true), new AttributionRequirement(second, true) },
            new[]
            {
                Declared(first, AttributionInputKind.Caller, 0, "one"),
                Declared(second, AttributionInputKind.Caller, 0, "two"),
            },
            AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Resolved, valid.ComplianceState);
    }

    [Fact]
    public void A2_SequenceGroupIncludesInputKindSoEachProvenanceCanStartAtZero()
    {
        var key = Key();
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[]
            {
                Declared(key, AttributionInputKind.StyleMetadata, 0, "style"),
                Declared(key, AttributionInputKind.Caller, 0, "caller"),
            },
            AttributionPolicy.RequireResolved);

        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Equal(new[] { "style", "caller" }, result.Entries.Select(entry => entry.ProviderId));
    }

    [Fact]
    public void A2_SameProvenanceEntriesAreEmittedInOrdinalSequenceOrder()
    {
        var key = Key();
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[]
            {
                Declared(key, AttributionInputKind.Caller, 0, "sequence-0"),
                Declared(key, AttributionInputKind.Caller, 1, "sequence-1"),
            },
            AttributionPolicy.RequireResolved);

        Assert.Equal(new[] { "sequence-0", "sequence-1" }, result.Entries.Select(entry => entry.ProviderId));
    }

    public static TheoryData<object, object, bool> ProvenanceMatrix => new()
    {
        { AttributionResourceKind.Data, AttributionInputKind.StyleMetadata, true },
        { AttributionResourceKind.Data, AttributionInputKind.ContainerMetadata, true },
        { AttributionResourceKind.Data, AttributionInputKind.Caller, true },
        { AttributionResourceKind.Data, AttributionInputKind.AssetMetadata, false },
        { AttributionResourceKind.Style, AttributionInputKind.StyleMetadata, true },
        { AttributionResourceKind.Style, AttributionInputKind.Caller, true },
        { AttributionResourceKind.Style, AttributionInputKind.ContainerMetadata, false },
        { AttributionResourceKind.Style, AttributionInputKind.AssetMetadata, false },
        { AttributionResourceKind.Glyphs, AttributionInputKind.StyleMetadata, true },
        { AttributionResourceKind.Glyphs, AttributionInputKind.AssetMetadata, true },
        { AttributionResourceKind.Glyphs, AttributionInputKind.Caller, true },
        { AttributionResourceKind.Glyphs, AttributionInputKind.ContainerMetadata, false },
        { AttributionResourceKind.Sprite, AttributionInputKind.StyleMetadata, true },
        { AttributionResourceKind.Sprite, AttributionInputKind.AssetMetadata, true },
        { AttributionResourceKind.Sprite, AttributionInputKind.Caller, true },
        { AttributionResourceKind.Sprite, AttributionInputKind.ContainerMetadata, false },
    };

    [Theory]
    [MemberData(nameof(ProvenanceMatrix))]
    public void A2_ResourceKindAndInputKindProvenanceMatrixIsExact(
        object resourceKindValue,
        object inputKindValue,
        bool allowed)
    {
        var resourceKind = (AttributionResourceKind)resourceKindValue;
        var inputKind = (AttributionInputKind)inputKindValue;
        var key = Key(resourceKind);
        AttributionResolution Resolve() => AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[] { Declared(key, inputKind, 0, $"{resourceKind}-{inputKind}") },
            AttributionPolicy.RequireResolved);

        if (!allowed)
        {
            Assert.Throws<ArgumentException>(Resolve);
            return;
        }

        var result = Resolve();
        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Single(result.Entries);
        Assert.Empty(result.Issues);
    }

    [Theory]
    [InlineData(AttributionPolicy.RequireResolved, AttributionComplianceState.Invalid)]
    [InlineData(AttributionPolicy.AllowUnknown, AttributionComplianceState.HasUnknown)]
    public void A2_RequiredBindingMismatchIsNotMisreportedAsMissing(
        object policyValue,
        object expectedStateValue)
    {
        var policy = (AttributionPolicy)policyValue;
        var expectedState = (AttributionComplianceState)expectedStateValue;
        var required = Key(resourceId: "roads");
        var mismatch = Key(resourceId: "roads", contentIdentity: "other", bindingId: Guid.NewGuid());
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(required, true) },
            new[] { Declared(mismatch, AttributionInputKind.Caller, 0, "credit") },
            policy);

        Assert.Equal(expectedState, result.ComplianceState);
        Assert.Equal(AttributionIssueKind.BindingMismatch, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void A2_InvalidParserContributionProducesInvalidIssue()
    {
        var key = Key();
        var invalid = AttributionMarkupParser.Parse("<script>bad()</script>", "raw")
            .Bind(key, AttributionInputKind.Caller, 0)!;
        var result = AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(key, true) },
            new[] { invalid },
            AttributionPolicy.AllowUnknown);

        Assert.Equal(AttributionComplianceState.Invalid, result.ComplianceState);
        Assert.Equal(AttributionIssueKind.Invalid, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public void A2_InvalidProvenanceAndDuplicateRequirementsAreRejectedBeforeResolution()
    {
        var style = Key(AttributionResourceKind.Style);
        Assert.Throws<ArgumentException>(() => AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(style, true) },
            new[] { Declared(style, AttributionInputKind.ContainerMetadata, 0, "invalid") },
            AttributionPolicy.RequireResolved));
        Assert.Throws<ArgumentException>(() => AttributionAggregator.Resolve(
            new[] { new AttributionRequirement(style, true), new AttributionRequirement(style, false) },
            Array.Empty<AttributionContribution>(),
            AttributionPolicy.RequireResolved));
    }

    private static AttributionContribution Declared(
        AttributionResourceKey key,
        AttributionInputKind kind,
        long sequence,
        string provider) => Contribution(
        key,
        kind,
        sequence,
        AttributionDeclaration.Declared(new[] { Entry(provider) }));

    private static AttributionResolution ResolveTwoEntries(
        AttributionResourceKey key,
        AttributionEntry first,
        AttributionEntry second) => AttributionAggregator.Resolve(
        new[] { new AttributionRequirement(key, true) },
        new[]
        {
            Contribution(key, AttributionInputKind.StyleMetadata, 0, AttributionDeclaration.Declared(new[] { first })),
            Contribution(key, AttributionInputKind.Caller, 0, AttributionDeclaration.Declared(new[] { second })),
        },
        AttributionPolicy.RequireResolved);
}
