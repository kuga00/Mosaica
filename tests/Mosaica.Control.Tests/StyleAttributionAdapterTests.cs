using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control.Tests;

public sealed class StyleAttributionAdapterTests
{
    [Fact]
    public void A6_ProviderMetadataMapsBothOpaqueParentAssetsInExactTrustAndOuterOrder()
    {
        var context = Context(includeSprite: true);
        var provider = new Provider((kind, resourceId) => kind switch
        {
            StyleAssetResourceKind.Glyphs => (true, Metadata(kind, resourceId, "Glyph credit", "openstreetmap")),
            StyleAssetResourceKind.Sprite => (true, Metadata(kind, resourceId, null, null, true)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        });
        var resolver = new Resolver();
        var runtime = new StyleRuntimeBinding(context, resolver, 0, 0, null, provider);
        var glyphCaller = Caller(0, AttributionDeclaration.Declared(
            [new AttributionEntry("caller", "Caller supplement", Array.Empty<AttributionLink>())]));

        var bindings = StyleAttributionAdapter.Create(runtime, CallerNotRequired(), glyphCaller, Array.Empty<AttributionDeclarationInput>());

        Assert.Equal([AttributionResourceKind.Glyphs, AttributionResourceKind.Sprite], bindings.Assets.Select(asset => asset.Kind));
        Assert.All(bindings.Assets, asset =>
        {
            Assert.Equal(asset.ResourceKey.ResourceId, asset.ResourceKey.ContentIdentity);
            Assert.Equal(AttributionResourceOriginKind.Generated, asset.ResourceKey.OriginKind);
            Assert.All(asset.Inputs, input => Assert.Equal(asset.ResourceKey, input.Key));
        });
        var glyph = bindings.Assets[0];
        Assert.Equal(
            [(AttributionInputKind.AssetMetadata, 0L), (AttributionInputKind.AssetMetadata, 1L), (AttributionInputKind.Caller, 0L)],
            glyph.Inputs.Select(input => (input.InputKind, input.InputSequence)));

        var content = Content(context, runtime, bindings);
        var resolution = content.Resolve(0).Resolution;
        Assert.Equal(AttributionComplianceState.Resolved, resolution.ComplianceState);
        Assert.Equal(
            [AttributionResourceKind.Data, AttributionResourceKind.Style, AttributionResourceKind.Glyphs, AttributionResourceKind.Sprite],
            resolution.CoveredResources.Select(key => key.Kind));
        Assert.Equal(["glyphs", "openstreetmap", "caller"], resolution.Entries.Select(entry => entry.ProviderId));
        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, provider.DisposeCalls);
        Assert.Equal(0, resolver.DisposeCalls);
    }

    [Fact]
    public void A6_AbsentFalseAndEmptyProviderMetadataStayUnknownAndNeverBecomeNotRequired()
    {
        var context = Context(includeSprite: false);
        AssertUnknown(new StyleRuntimeBinding(context, new Resolver()));
        AssertUnknown(new StyleRuntimeBinding(context, new Resolver(), 0, 0, null,
            new Provider((_, _) => (false, null))));
        AssertUnknown(new StyleRuntimeBinding(context, new Resolver(), 0, 0, null,
            new Provider((kind, id) => (true, Metadata(kind, id, null, null)))));

        void AssertUnknown(StyleRuntimeBinding runtime)
        {
            var bindings = StyleAttributionAdapter.Create(runtime, CallerNotRequired(),
                Array.Empty<AttributionDeclarationInput>(), Array.Empty<AttributionDeclarationInput>());
            var resolution = Content(context, runtime, bindings, AttributionPolicy.AllowUnknown).Resolve(0).Resolution;
            Assert.Equal(AttributionComplianceState.HasUnknown, resolution.ComplianceState);
            Assert.Contains(resolution.Issues, issue => issue.Kind == AttributionIssueKind.Unknown
                && issue.Key.Kind == AttributionResourceKind.Glyphs);
            Assert.DoesNotContain(resolution.CoveredResources, key => key.Kind == AttributionResourceKind.Glyphs);
        }
    }

    [Fact]
    public void A6_ProviderContractAndExactIdentityMismatchesFailClosed()
    {
        var context = Context(includeSprite: false);
        AssertInvalidProvider((kind, id) => (false, Metadata(kind, id, "raw", null)));
        AssertInvalidProvider((_, _) => (true, null));
        AssertInvalidProvider((_, id) => (true, Metadata(StyleAssetResourceKind.Sprite, id, "raw", null)));
        AssertInvalidProvider((kind, _) => (true, Metadata(kind, "other", "raw", null)));
        AssertInvalidProvider((kind, id) => (true, new StyleAssetAttributionMetadata(kind, id, "other", "raw", null, false)));

        void AssertInvalidProvider(Func<StyleAssetResourceKind, string, (bool Found, StyleAssetAttributionMetadata? Metadata)> callback)
        {
            var runtime = new StyleRuntimeBinding(context, new Resolver(), 0, 0, null, new Provider(callback));
            Assert.Throws<InvalidOperationException>(() => StyleAttributionAdapter.Create(
                runtime, CallerNotRequired(), Array.Empty<AttributionDeclarationInput>(), Array.Empty<AttributionDeclarationInput>()));
        }
    }

    [Fact]
    public void A7_OnlyExactTypedProfileSelectsOsmAndUnsafeMarkupOrUnknownProfileIsInvalid()
    {
        var context = Context(includeSprite: false, glyphs: "https://openstreetmap.example/{range}.pbf");
        var rawRuntime = Runtime(context, (kind, id) => (true, Metadata(kind, id, "OpenStreetMap raw words", null)));
        var raw = Resolve(context, rawRuntime);
        Assert.Equal(["https://openstreetmap.example/{range}.pbf"], raw.Entries.Select(entry => entry.ProviderId));
        Assert.DoesNotContain(raw.Entries, entry => entry.ProviderId == "openstreetmap");

        var exactRuntime = Runtime(context, (kind, id) => (true, Metadata(kind, id, null, "openstreetmap")));
        Assert.Contains(Resolve(context, exactRuntime).Entries, entry => entry.ProviderId == "openstreetmap");

        var wrongCaseRuntime = Runtime(context, (kind, id) => (true, Metadata(kind, id, null, "OpenStreetMap")));
        Assert.Equal(AttributionComplianceState.Invalid, Resolve(context, wrongCaseRuntime).ComplianceState);
        var unsafeRuntime = Runtime(context, (kind, id) => (true, Metadata(kind, id, "<script>bad()</script>", null)));
        Assert.Equal(AttributionComplianceState.Invalid, Resolve(context, unsafeRuntime).ComplianceState);
    }

    [Fact]
    public void M9_RawMetadataIsNotDroppedOrOverwrittenAndM9aSequencesAreBindingLocal()
    {
        var context = Context(includeSprite: true);
        var runtime = Runtime(context, (kind, id) => kind == StyleAssetResourceKind.Glyphs
            ? (true, Metadata(kind, id, "Provider credit", null))
            : (true, Metadata(kind, id, null, null, true)));
        var conflictingCaller = Caller(0, AttributionDeclaration.Declared(
            [new AttributionEntry("glyphs", "Caller replacement", Array.Empty<AttributionLink>())]));
        var bindings = StyleAttributionAdapter.Create(runtime, CallerNotRequired(), conflictingCaller, CallerNotRequired());
        Assert.Equal(0, bindings.Style.Inputs.Single().InputSequence);
        Assert.Equal(0, bindings.Assets[0].Inputs.Single(input => input.InputKind == AttributionInputKind.Caller).InputSequence);
        Assert.Equal(0, bindings.Assets[1].Inputs.Single(input => input.InputKind == AttributionInputKind.Caller).InputSequence);
        var resolution = Content(context, runtime, bindings, AttributionPolicy.AllowUnknown).Resolve(0).Resolution;
        Assert.Equal(AttributionComplianceState.Invalid, resolution.ComplianceState);
        Assert.Contains(resolution.Issues, issue => issue.Kind == AttributionIssueKind.Conflict);

        foreach (var inputKind in new[]
        {
            AttributionInputKind.StyleMetadata,
            AttributionInputKind.ContainerMetadata,
            AttributionInputKind.AssetMetadata,
        })
        {
            var invalidProvenance = new[]
            {
                new AttributionDeclarationInput(inputKind, 0, AttributionDeclaration.NotRequired("n/a")),
            };
            Assert.Throws<ArgumentException>(() => StyleAttributionAdapter.Create(
                runtime, invalidProvenance, Array.Empty<AttributionDeclarationInput>(), Array.Empty<AttributionDeclarationInput>()));
        }
        var invalidAssetProvenance = new[]
        {
            new AttributionDeclarationInput(AttributionInputKind.AssetMetadata, 0, AttributionDeclaration.NotRequired("n/a")),
        };
        Assert.Throws<ArgumentException>(() => StyleAttributionAdapter.Create(
            runtime, CallerNotRequired(), invalidAssetProvenance, Array.Empty<AttributionDeclarationInput>()));
    }

    private static AttributionResolution Resolve(StyleDocumentContext context, StyleRuntimeBinding runtime)
    {
        var bindings = StyleAttributionAdapter.Create(runtime, CallerNotRequired(),
            Array.Empty<AttributionDeclarationInput>(), Array.Empty<AttributionDeclarationInput>());
        return Content(context, runtime, bindings, AttributionPolicy.AllowUnknown).Resolve(0).Resolution;
    }

    private static StyleRuntimeBinding Runtime(
        StyleDocumentContext context,
        Func<StyleAssetResourceKind, string, (bool Found, StyleAssetAttributionMetadata? Metadata)> callback) =>
        new(context, new Resolver(), 0, 0, null, new Provider(callback));

    private static MapContent Content(
        StyleDocumentContext context,
        StyleRuntimeBinding runtime,
        StyleAttributionBindings bindings,
        AttributionPolicy policy = AttributionPolicy.RequireResolved)
    {
        var source = MapSourceBinding.CreateCaller(
            new Source(), context.Style, "s", "source", AttributionResourceOriginKind.Caller, CallerNotRequired());
        return new MapContent([source], bindings.Style, runtime, bindings.Assets, policy);
    }

    private static StyleAssetAttributionMetadata Metadata(
        StyleAssetResourceKind kind,
        string id,
        string? raw,
        string? profile,
        bool notRequired = false) =>
        new(kind, id, id, raw, profile, notRequired);

    private static IReadOnlyList<AttributionDeclarationInput> CallerNotRequired() =>
        Caller(0, AttributionDeclaration.NotRequired("not required"));

    private static IReadOnlyList<AttributionDeclarationInput> Caller(long sequence, AttributionDeclaration declaration) =>
        [new AttributionDeclarationInput(AttributionInputKind.Caller, sequence, declaration)];

    private static StyleDocumentContext Context(bool includeSprite, string glyphs = "glyphs")
    {
        var sprite = includeSprite ? ",\"sprite\":\"sprite\"" : string.Empty;
        var icon = includeSprite ? ",\"icon-image\":\"marker\"" : string.Empty;
        var json = "{\"version\":8,\"glyphs\":\"" + glyphs + "\"" + sprite
            + ",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"symbol\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"r\",\"layout\":{\"text-field\":\"label\""
            + icon + "}}]}";
        return StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
    }

    private sealed class Source : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(0, 30, false));
        public ValueTask<MvtFetchResult> FetchAsync(Mosaica.Core.TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class Resolver : IStyleAssetResolver, IDisposable
    {
        public int DisposeCalls { get; private set; }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public void Dispose() => DisposeCalls++;
    }

    private sealed class Provider(
        Func<StyleAssetResourceKind, string, (bool Found, StyleAssetAttributionMetadata? Metadata)> callback)
        : IStyleAssetAttributionProvider, IDisposable
    {
        public int Calls { get; private set; }
        public int DisposeCalls { get; private set; }

        public bool TryGetAttributionMetadata(
            StyleAssetResourceKind kind,
            string resourceId,
            out StyleAssetAttributionMetadata? metadata)
        {
            Calls++;
            var result = callback(kind, resourceId);
            metadata = result.Metadata;
            return result.Found;
        }

        public void Dispose() => DisposeCalls++;
    }
}
