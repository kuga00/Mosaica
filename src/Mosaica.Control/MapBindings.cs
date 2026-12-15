using System.Collections.ObjectModel;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control;

internal sealed class MapSourceBinding
{
    private MapSourceBinding(IMvtTileSource source, CompiledStyle style, string styleSourceId,
        AttributionResourceKey key, IReadOnlyList<AttributionContribution> inputs)
    { Source = source; BoundStyle = style; StyleSourceId = styleSourceId; ResourceKey = key; Inputs = inputs; }

    public static MapSourceBinding CreateCaller(IMvtTileSource source, CompiledStyle style, string styleSourceId,
        string contentIdentity, AttributionResourceOriginKind originKind,
        IReadOnlyList<AttributionDeclarationInput> callerInputs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(style);
        AttributionValidation.Text(styleSourceId, nameof(styleSourceId));
        var declaration = style.Sources.SingleOrDefault(candidate => string.Equals(candidate.Id, styleSourceId, StringComparison.Ordinal))
            ?? throw new ArgumentException("Style source id is not present in the style.", nameof(styleSourceId));
        var key = new AttributionResourceKey(AttributionResourceKind.Data, styleSourceId, contentIdentity, originKind, Guid.NewGuid());
        var contributions = new List<AttributionContribution>();
        if (declaration.Attribution is not null)
            AttributionMarkupParser.Parse(declaration.Attribution, styleSourceId)
                .AddTo(contributions, key, AttributionInputKind.StyleMetadata, 0);
        contributions.AddRange(BindCaller(key, callerInputs));
        return new MapSourceBinding(source, style, styleSourceId, key, Snapshot(contributions));
    }

    internal static MapSourceBinding CreateBridge(IMvtTileSource source, CompiledStyle style, string styleSourceId,
        AttributionResourceKey key, IReadOnlyList<AttributionContribution> inputs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(style); ArgumentNullException.ThrowIfNull(key);
        AttributionValidation.Text(styleSourceId, nameof(styleSourceId));
        if (key.Kind != AttributionResourceKind.Data || !string.Equals(key.ResourceId, styleSourceId, StringComparison.Ordinal))
            throw new ArgumentException("Source bridge key must identify the bound Data source.", nameof(key));
        var snapshot = Snapshot(inputs);
        ValidateContributionKeys(key, snapshot, nameof(inputs));
        return new MapSourceBinding(source, style, styleSourceId, key, snapshot);
    }

    internal static MapSourceBinding CreateContainerBridge(
        IMvtTileSource source,
        CompiledStyle style,
        string styleSourceId,
        string contentIdentity,
        string? attribution,
        string? attributionProfileId,
        bool isAttributionNotRequired,
        IReadOnlyList<AttributionDeclarationInput> callerInputs,
        AttributionResourceOriginKind originKind = AttributionResourceOriginKind.Archive,
        bool replaceStyleAttribution = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(style);
        AttributionValidation.Text(styleSourceId, nameof(styleSourceId));
        AttributionValidation.Text(contentIdentity, nameof(contentIdentity));
        var declaration = style.Sources.SingleOrDefault(candidate =>
            string.Equals(candidate.Id, styleSourceId, StringComparison.Ordinal))
            ?? throw new ArgumentException("Style source id is not present in the style.", nameof(styleSourceId));
        if (isAttributionNotRequired && (attribution is not null || attributionProfileId is not null))
            throw new ArgumentException("NotRequired cannot coexist with container attribution metadata.");
        if (attributionProfileId is not null
            && !string.Equals(attributionProfileId, "openstreetmap", StringComparison.Ordinal))
            throw new ArgumentException("Unknown container attribution profile.", nameof(attributionProfileId));

        var key = new AttributionResourceKey(
            AttributionResourceKind.Data,
            styleSourceId,
            contentIdentity,
            originKind,
            Guid.NewGuid());
        var contributions = new List<AttributionContribution>();
        var useContainer = true;
        if (!replaceStyleAttribution && declaration.Attribution is not null)
        {
            var parsed = AttributionMarkupParser.Parse(declaration.Attribution, styleSourceId);
            parsed.AddTo(contributions, key, AttributionInputKind.StyleMetadata, 0);
            // Only a readable style credit supersedes the container. Keep invalid inputs for diagnostics.
            useContainer = !parsed.IsValid;
        }

        long sequence = 0;
        if (useContainer && isAttributionNotRequired)
        {
            contributions.Add(new AttributionContribution(
                key,
                AttributionInputKind.ContainerMetadata,
                sequence++,
                AttributionDeclaration.NotRequired("Container metadata declared attribution not required.")));
        }
        else if (useContainer)
        {
            if (attribution is not null && attributionProfileId is not null)
            {
                var raw = AttributionMarkupParser.Parse(attribution, styleSourceId);
                if (raw.Error is not null)
                {
                    raw.AddTo(contributions, key, AttributionInputKind.ContainerMetadata, sequence++);
                }
                else
                {
                    var entries = (raw.Declaration?.Entries ?? [])
                        .Concat(AttributionProfiles.OpenStreetMap(0).Declaration.Entries)
                        .ToArray();
                    contributions.Add(new AttributionContribution(
                        key,
                        AttributionInputKind.ContainerMetadata,
                        sequence++,
                        AttributionDeclaration.Declared(entries)));
                }
            }
            else if (attribution is not null)
            {
                AttributionMarkupParser.Parse(attribution, styleSourceId)
                    .AddTo(contributions, key, AttributionInputKind.ContainerMetadata, sequence++);
            }
            else if (attributionProfileId is not null)
            {
                contributions.Add(new AttributionContribution(
                    key,
                    AttributionInputKind.ContainerMetadata,
                    sequence++,
                    AttributionProfiles.OpenStreetMap(0).Declaration));
            }
        }

        contributions.AddRange(BindCaller(key, callerInputs));
        return CreateBridge(source, style, styleSourceId, key, contributions);
    }

    public IMvtTileSource Source { get; }
    public string StyleSourceId { get; }
    public AttributionResourceKey ResourceKey { get; }
    public IReadOnlyList<AttributionContribution> Inputs { get; }
    internal CompiledStyle BoundStyle { get; }

    internal static IReadOnlyList<AttributionContribution> BindCaller(AttributionResourceKey key, IReadOnlyList<AttributionDeclarationInput> inputs)
    {
        var snapshot = AttributionValidation.Snapshot(inputs, nameof(inputs));
        long previous = -1;
        var result = new List<AttributionContribution>(snapshot.Count);
        foreach (var input in snapshot)
        {
            if (input.InputKind != AttributionInputKind.Caller) throw new ArgumentException("Public binding inputs must use Caller provenance.", nameof(inputs));
            if (input.InputSequence <= previous) throw new ArgumentException("Caller input sequences must be strictly increasing.", nameof(inputs));
            previous = input.InputSequence;
            result.Add(new AttributionContribution(key, input.InputKind, input.InputSequence, input.Declaration));
        }
        return Snapshot(result);
    }

    internal static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values) =>
        new ReadOnlyCollection<T>(AttributionValidation.Snapshot(values, nameof(values)).ToArray());

    internal static void ValidateContributionKeys(AttributionResourceKey key, IReadOnlyList<AttributionContribution> inputs, string parameterName)
    {
        if (inputs.Any(input => !input.Key.Equals(key)))
            throw new ArgumentException("Every contribution must use the binding's exact resource key.", parameterName);
    }
}

internal sealed class MapStyleBinding
{
    internal MapStyleBinding(CompiledStyle style, AttributionResourceKey key, IReadOnlyList<AttributionContribution> inputs)
    {
        Style = style ?? throw new ArgumentNullException(nameof(style));
        ResourceKey = key ?? throw new ArgumentNullException(nameof(key));
        Inputs = MapSourceBinding.Snapshot(inputs);
        if (key.Kind != AttributionResourceKind.Style || !string.Equals(key.ResourceId, "style", StringComparison.Ordinal)
            || key.OriginKind != AttributionResourceOriginKind.Generated
            || !string.Equals(key.ContentIdentity, $"compiled-style-revision:{style.Revision}", StringComparison.Ordinal))
            throw new ArgumentException("Style key does not match the compiled style.", nameof(key));
        MapSourceBinding.ValidateContributionKeys(key, Inputs, nameof(inputs));
    }

    public static MapStyleBinding Create(CompiledStyle style, IReadOnlyList<AttributionDeclarationInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(style);
        var key = new AttributionResourceKey(AttributionResourceKind.Style, "style", $"compiled-style-revision:{style.Revision}", AttributionResourceOriginKind.Generated, Guid.NewGuid());
        return new MapStyleBinding(style, key, MapSourceBinding.BindCaller(key, inputs));
    }

    public CompiledStyle Style { get; }
    public AttributionResourceKey ResourceKey { get; }
    public IReadOnlyList<AttributionContribution> Inputs { get; }
}

internal sealed class MapAssetBinding
{
    private MapAssetBinding(AttributionResourceKind kind, AttributionResourceKey key, IReadOnlyList<AttributionContribution> inputs)
    { Kind = kind; ResourceKey = key; Inputs = inputs; }

    public static MapAssetBinding CreateCaller(AttributionResourceKind kind, string resourceId, string contentIdentity,
        AttributionResourceOriginKind originKind, IReadOnlyList<AttributionDeclarationInput> inputs)
    {
        if (kind is not AttributionResourceKind.Glyphs and not AttributionResourceKind.Sprite)
            throw new ArgumentOutOfRangeException(nameof(kind));
        var key = new AttributionResourceKey(kind, resourceId, contentIdentity, originKind, Guid.NewGuid());
        return new MapAssetBinding(kind, key, MapSourceBinding.BindCaller(key, inputs));
    }

    internal static MapAssetBinding CreateBridge(AttributionResourceKind kind, AttributionResourceKey key,
        IReadOnlyList<AttributionContribution> inputs)
    {
        if (kind is not AttributionResourceKind.Glyphs and not AttributionResourceKind.Sprite)
            throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentNullException.ThrowIfNull(key);
        if (key.Kind != kind) throw new ArgumentException("Asset key kind must match the binding kind.", nameof(key));
        var snapshot = MapSourceBinding.Snapshot(inputs);
        MapSourceBinding.ValidateContributionKeys(key, snapshot, nameof(inputs));
        return new MapAssetBinding(kind, key, snapshot);
    }

    public AttributionResourceKind Kind { get; }
    public AttributionResourceKey ResourceKey { get; }
    public IReadOnlyList<AttributionContribution> Inputs { get; }
}

internal sealed class MapContent
{
    public MapContent(IReadOnlyList<MapSourceBinding> sources, MapStyleBinding style, StyleRuntimeBinding runtimeBinding,
        IReadOnlyList<MapAssetBinding> assets, AttributionPolicy attributionPolicy)
        : this(sources, style, runtimeBinding, assets, attributionPolicy, includeUnusedDeclarations: false) { }

    internal static MapContent FromStyle(IReadOnlyList<MapSourceBinding> sources, MapStyleBinding style,
        StyleRuntimeBinding runtimeBinding, IReadOnlyList<MapAssetBinding> assets, AttributionEntry? supplementalEntry,
        bool hasNetworkTileSource = false) =>
        new(sources, style, runtimeBinding, assets, AttributionPolicy.AllowUnknown, includeUnusedDeclarations: true, supplementalEntry)
        { HasNetworkTileSource = hasNetworkTileSource };

    internal bool HasNetworkTileSource { get; private init; }

    internal MapContent(IReadOnlyList<MapSourceBinding> sources, MapStyleBinding style, StyleRuntimeBinding runtimeBinding,
        IReadOnlyList<MapAssetBinding> assets, AttributionPolicy attributionPolicy, bool includeUnusedDeclarations,
        AttributionEntry? supplementalEntry = null)
    {
        Sources = MapSourceBinding.Snapshot(sources); Style = style ?? throw new ArgumentNullException(nameof(style));
        RuntimeBinding = runtimeBinding ?? throw new ArgumentNullException(nameof(runtimeBinding));
        Assets = MapSourceBinding.Snapshot(assets); AttributionPolicy = AttributionValidation.Enum(attributionPolicy, nameof(attributionPolicy));
        SupplementalEntry = supplementalEntry;
        Validate(includeUnusedDeclarations);
    }

    public IReadOnlyList<MapSourceBinding> Sources { get; }
    public MapStyleBinding Style { get; }
    public StyleRuntimeBinding RuntimeBinding { get; }
    public IReadOnlyList<MapAssetBinding> Assets { get; }
    public AttributionPolicy AttributionPolicy { get; }
    internal AttributionEntry? SupplementalEntry { get; }

    internal (IReadOnlyList<string> Visible, AttributionResolution Resolution) Resolve(double zoom)
    {
        var visibleLayers = Style.Style.Layers.Where(layer => layer.IsVisibleAt(zoom)).ToArray();
        var used = visibleLayers.Select(layer => layer.SourceId).ToHashSet(StringComparer.Ordinal);
        var visible = Style.Style.Sources.Select(source => source.Id).Where(used.Contains).ToArray();
        var glyphsVisible = visibleLayers.Any(layer => layer.ReferencesTextAsset);
        var spriteVisible = visibleLayers.Any(layer => layer.ReferencesIconAsset);
        var requirements = new List<AttributionRequirement>(); var contributions = new List<AttributionContribution>();
        foreach (var id in visible)
        {
            var binding = Sources.Single(source => string.Equals(source.StyleSourceId, id, StringComparison.Ordinal));
            requirements.Add(new AttributionRequirement(binding.ResourceKey, true)); contributions.AddRange(binding.Inputs);
        }
        requirements.Add(new AttributionRequirement(Style.ResourceKey, true)); contributions.AddRange(Style.Inputs);
        foreach (var kind in new[] { AttributionResourceKind.Glyphs, AttributionResourceKind.Sprite })
        {
            if (kind == AttributionResourceKind.Glyphs ? !glyphsVisible : !spriteVisible) continue;
            var asset = Assets.SingleOrDefault(item => item.Kind == kind);
            if (asset is null) continue;
            requirements.Add(new AttributionRequirement(asset.ResourceKey, true)); contributions.AddRange(asset.Inputs);
        }
        return (Array.AsReadOnly(visible), AttributionAggregator.Resolve(requirements, contributions, AttributionPolicy));
    }

    internal IReadOnlyList<AttributionSourceGap> GetSourceGaps(IReadOnlyList<string> visible, AttributionResolution resolution)
    {
        if (resolution.Issues.Count == 0 || visible.Count == 0) return Array.Empty<AttributionSourceGap>();
        var gaps = new List<AttributionSourceGap>();
        foreach (var id in visible)
        {
            var key = Sources.Single(source => string.Equals(source.StyleSourceId, id, StringComparison.Ordinal)).ResourceKey;
            if (resolution.CoveredResources.Contains(key)) continue;
            AttributionSourceGapReason? reason = null;
            foreach (var issue in resolution.Issues)
            {
                if (issue.Kind == AttributionIssueKind.BindingMismatch)
                {
                    if (issue.Key.Kind == AttributionResourceKind.Data && string.Equals(issue.Key.ResourceId, id, StringComparison.Ordinal))
                        reason = AttributionSourceGapReason.Unreadable;
                }
                else if (issue.Key.Equals(key))
                {
                    if (issue.Kind is AttributionIssueKind.Invalid or AttributionIssueKind.Conflict)
                        reason = AttributionSourceGapReason.Unreadable;
                    else if (issue.Kind is AttributionIssueKind.Missing or AttributionIssueKind.Unknown)
                        reason ??= AttributionSourceGapReason.Missing;
                }
                if (reason == AttributionSourceGapReason.Unreadable) break;
            }
            if (reason is { } missing) gaps.Add(new AttributionSourceGap(id, missing));
        }
        return gaps.AsReadOnly();
    }

    private void Validate(bool includeUnusedDeclarations)
    {
        if (Sources.Count == 0 && (Style.Style.Layers.Count != 0 || Style.Style.Backgrounds.Count == 0))
            throw new ArgumentException("At least one source binding is required unless the style contains only supported backgrounds.", nameof(Sources));
        if (!ReferenceEquals(Style.Style, RuntimeBinding.Context.Style)) throw new ArgumentException("Runtime binding style mismatch.", nameof(RuntimeBinding));
        if (Sources.Any(source => !ReferenceEquals(source.BoundStyle, Style.Style))) throw new ArgumentException("Source binding style mismatch.", nameof(Sources));
        if (Sources.Any(source => !string.Equals(source.Source.Descriptor.Id, source.StyleSourceId, StringComparison.Ordinal))) throw new ArgumentException("Source descriptor id mismatch.", nameof(Sources));
        if (Sources.Any(source => source.ResourceKey.Kind != AttributionResourceKind.Data
            || !string.Equals(source.ResourceKey.ResourceId, source.StyleSourceId, StringComparison.Ordinal)
            || source.Inputs.Any(input => !input.Key.Equals(source.ResourceKey))))
            throw new ArgumentException("Source key or contribution does not match its binding.", nameof(Sources));
        if (Sources.Select(source => source.StyleSourceId).Distinct(StringComparer.Ordinal).Count() != Sources.Count
            || Sources.Select(source => source.ResourceKey.BindingId).Distinct().Count() != Sources.Count) throw new ArgumentException("Source bindings must be unique.", nameof(Sources));
        var layerSources = Style.Style.Layers.Select(layer => layer.SourceId);
        var referenced = (includeUnusedDeclarations ? Style.Style.Sources.Select(source => source.Id).Concat(layerSources)
            : layerSources).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var bound = Sources.Select(source => source.StyleSourceId).Order(StringComparer.Ordinal).ToArray();
        if (!referenced.SequenceEqual(bound, StringComparer.Ordinal)) throw new ArgumentException("Source bindings must exactly cover compiled layers.", nameof(Sources));
        ValidateAsset(AttributionResourceKind.Glyphs, Style.Style.Glyphs);
        ValidateAsset(AttributionResourceKind.Sprite, Style.Style.Sprite);
    }

    private void ValidateAsset(AttributionResourceKind kind, string? template)
    {
        var matches = Assets.Where(asset => asset.Kind == kind).ToArray();
        if (template is null) { if (matches.Length != 0) throw new ArgumentException("Unexpected asset binding.", nameof(Assets)); return; }
        if (matches.Length != 1 || matches[0].ResourceKey.Kind != kind
            || !string.Equals(matches[0].ResourceKey.ResourceId, template, StringComparison.Ordinal)
            || !string.Equals(matches[0].ResourceKey.ContentIdentity, template, StringComparison.Ordinal))
            throw new ArgumentException("Asset binding must exactly match the style template.", nameof(Assets));
        if (matches[0].Inputs.Any(input => !input.Key.Equals(matches[0].ResourceKey)))
            throw new ArgumentException("Asset contribution does not match its binding.", nameof(Assets));
    }
}
