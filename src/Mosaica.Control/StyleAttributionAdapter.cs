using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control;

internal static class StyleAttributionAdapter
{
    internal static StyleAttributionBindings Create(
        StyleRuntimeBinding runtimeBinding,
        IReadOnlyList<AttributionDeclarationInput> styleCallerInputs,
        IReadOnlyList<AttributionDeclarationInput> glyphCallerInputs,
        IReadOnlyList<AttributionDeclarationInput> spriteCallerInputs)
    {
        ArgumentNullException.ThrowIfNull(runtimeBinding);
        ArgumentNullException.ThrowIfNull(styleCallerInputs);
        ArgumentNullException.ThrowIfNull(glyphCallerInputs);
        ArgumentNullException.ThrowIfNull(spriteCallerInputs);

        var style = MapStyleBinding.Create(runtimeBinding.Context.Style, styleCallerInputs);
        var assets = new List<MapAssetBinding>(2);
        AddAsset(
            assets,
            runtimeBinding,
            StyleAssetResourceKind.Glyphs,
            AttributionResourceKind.Glyphs,
            runtimeBinding.Context.Style.Glyphs,
            glyphCallerInputs);
        AddAsset(
            assets,
            runtimeBinding,
            StyleAssetResourceKind.Sprite,
            AttributionResourceKind.Sprite,
            runtimeBinding.Context.Style.Sprite,
            spriteCallerInputs);
        return new StyleAttributionBindings(style, MapSourceBinding.Snapshot(assets));
    }

    private static void AddAsset(
        ICollection<MapAssetBinding> assets,
        StyleRuntimeBinding runtimeBinding,
        StyleAssetResourceKind providerKind,
        AttributionResourceKind resourceKind,
        string? resourceId,
        IReadOnlyList<AttributionDeclarationInput> callerInputs)
    {
        if (resourceId is null)
        {
            if (callerInputs.Count != 0)
                throw new ArgumentException("Caller inputs cannot target an absent style asset.", nameof(callerInputs));
            return;
        }

        var key = new AttributionResourceKey(
            resourceKind,
            resourceId,
            resourceId,
            AttributionResourceOriginKind.Generated,
            Guid.NewGuid());
        var contributions = BindProvider(runtimeBinding.AssetAttributionProvider, providerKind, resourceId, key);
        contributions.AddRange(MapSourceBinding.BindCaller(key, callerInputs));
        assets.Add(MapAssetBinding.CreateBridge(resourceKind, key, MapSourceBinding.Snapshot(contributions)));
    }

    private static List<AttributionContribution> BindProvider(
        IStyleAssetAttributionProvider? provider,
        StyleAssetResourceKind providerKind,
        string resourceId,
        AttributionResourceKey key)
    {
        if (provider is null)
            return [Unknown(key, "Style asset attribution provider is unavailable.")];

        var found = provider.TryGetAttributionMetadata(providerKind, resourceId, out var metadata);
        if (!found)
        {
            if (metadata is not null)
                throw new InvalidOperationException("An attribution provider must return null metadata when reporting false.");
            return [Unknown(key, "Style asset attribution metadata is unavailable.")];
        }

        if (metadata is null)
            throw new InvalidOperationException("An attribution provider must return metadata when reporting true.");
        if (metadata.Kind != providerKind)
            throw new InvalidOperationException("Style asset attribution kind does not match the request.");
        if (!string.Equals(metadata.ResourceId, resourceId, StringComparison.Ordinal))
            throw new InvalidOperationException("Style asset attribution resource id does not match the request.");
        if (!string.Equals(metadata.ContentIdentity, resourceId, StringComparison.Ordinal))
            throw new InvalidOperationException("Style asset attribution content identity does not match the style template.");

        if (metadata.IsAttributionNotRequired)
        {
            return
            [
                new AttributionContribution(
                    key,
                    AttributionInputKind.AssetMetadata,
                    0,
                    AttributionDeclaration.NotRequired("Asset provider declared attribution not required.")),
            ];
        }

        var result = new List<AttributionContribution>(2);
        long sequence = 0;
        if (metadata.Attribution is not null)
            AttributionMarkupParser.Parse(metadata.Attribution, metadata.ResourceId)
                .AddTo(result, key, AttributionInputKind.AssetMetadata, sequence++);
        if (metadata.AttributionProfileId is not null)
        {
            if (!string.Equals(metadata.AttributionProfileId, "openstreetmap", StringComparison.Ordinal))
            {
                result.Add(new AttributionContribution(
                    key,
                    AttributionInputKind.AssetMetadata,
                    sequence++,
                    AttributionDeclaration.Unknown("Unknown style asset attribution profile."),
                    "Unknown style asset attribution profile."));
            }
            else
            {
                result.Add(new AttributionContribution(
                    key,
                    AttributionInputKind.AssetMetadata,
                    sequence++,
                    AttributionProfiles.OpenStreetMap(0).Declaration));
            }
        }
        if (result.Count == 0 && metadata.Attribution is null)
            result.Add(Unknown(key, "Style asset attribution metadata contains no declaration."));
        return result;
    }

    private static AttributionContribution Unknown(AttributionResourceKey key, string reason) =>
        new(key, AttributionInputKind.AssetMetadata, 0, AttributionDeclaration.Unknown(reason));
}

internal sealed class StyleAttributionBindings
{
    internal StyleAttributionBindings(MapStyleBinding style, IReadOnlyList<MapAssetBinding> assets)
    {
        Style = style;
        Assets = assets;
    }

    internal MapStyleBinding Style { get; }
    internal IReadOnlyList<MapAssetBinding> Assets { get; }
}
