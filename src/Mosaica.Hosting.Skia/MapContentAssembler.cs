using System.Runtime.CompilerServices;
using Mosaica.Control;
using Mosaica.Control.Http;
using Mosaica.Control.PmTiles;
using Mosaica.Core;
using Mosaica.Core.Http;
using Mosaica.Core.Sources;
using Mosaica.PmTiles;
using Mosaica.PmTiles.Http;
using Mosaica.PmTiles.Io;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Style.Http;

namespace Mosaica.Hosting.Skia;

internal static class MapContentAssembler
{
    // MapLibre glyph PBF metrics exclude the 3px SDF border stored in the bitmap.
    private const int MapLibreGlyphPadding = 3;

    internal static async ValueTask<OwnedMapContent> BuildAsync(MapStyle style, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var router = new MapResourceRouter(style.Options);
        var owned = new List<object>();
        var compiled = style.Context.Style;
        var bindings = new List<MapSourceBinding>();
        var hasNetworkTileSource = false;
        string? sourceId = null;
        var failureKind = MapLoadFailureKind.Style;
        List<MapLoadFailure>? undefinedSources = null;
        try
        {
            var tileClient = Track(router.CreateClient(MapResourceKind.Tile), owned);
            var glyphClient = Track(router.CreateClient(MapResourceKind.Glyph), owned);
            var spriteClient = Track(router.CreateClient(MapResourceKind.Sprite), owned);
            foreach (var plan in style.Sources)
            {
                token.ThrowIfCancellationRequested();
                var declaration = plan.Source;
                sourceId = declaration.Id;
                failureKind = MapLoadFailureKind.Source;
                switch (plan.Kind)
                {
                    case MapStyleSourceKind.PmTiles:
                        failureKind = MapLoadFailureKind.PmTilesResolution;
                        var physical = router.Map(plan.Uri!, "pmtiles://" + plan.Uri!.AbsoluteUri);
                        failureKind = MapLoadFailureKind.Source;
                        var external = await router.OpenRangeAsync(physical, token).ConfigureAwait(false);
                        // An external reader can fetch remotely even for a file URI.
                        hasNetworkTileSource |= external is not null || !physical.IsFile;
                        IRandomAccessReader reader = external is not null
                            ? new RangeSourceReaderAdapter(Track(external, owned))
                            : physical.IsFile
                                ? Track(FileRandomAccessReader.Open(physical.LocalPath), owned)
                                : new HttpRangeReader(Track(router.CreateRangeClient(), owned), physical);
                        var source = Track(await PmTilesTileSource.OpenAsync(reader, sourceId, token)
                            .ConfigureAwait(false), owned);
                        bindings.Add(PmTilesMapSourceBinding.Create(source, compiled, sourceId, []));
                        break;
                    case MapStyleSourceKind.TileJson:
                        hasNetworkTileSource = true;
                        await using (var loader = new TileJsonLoader(new RoutedTileJsonTransport(router)))
                        {
                            var document = await loader.LoadAsync(plan.Uri!, token).ConfigureAwait(false);
                            bindings.Add(TileJsonMapSourceBinding.CreateResolved(tileClient, document, compiled, sourceId, plan.Uri!).Binding);
                        }
                        break;
                    case MapStyleSourceKind.HttpTiles:
                        hasNetworkTileSource = true;
                        var endpoint = new HttpTileEndpoint(plan.Template!);
                        var pyramid = new TilePyramidSpec(
                            TileJsonMapSourceBinding.ExactZoom(declaration.MinZoom, "minzoom"),
                            TileJsonMapSourceBinding.ExactZoom(declaration.MaxZoom, "maxzoom"), wrapX: true);
                        var tiles = new HttpMvtTileSource(tileClient, new MvtTileSourceDescriptor(sourceId, pyramid,
                            declaration.Bounds), endpoint);
                        bindings.Add(MapSourceBinding.CreateCaller(tiles, compiled, sourceId,
                            plan.Template!.ToString(), AttributionResourceOriginKind.Uri, []));
                        break;
                    default:
                        throw new NotSupportedException("Unknown source kind.");
                }
            }
            sourceId = null;
            failureKind = MapLoadFailureKind.Style;
            var assets = new List<MapAssetBinding>(2);
            if (compiled.Glyphs is { } glyphs)
                assets.Add(MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, glyphs, glyphs, AttributionResourceOriginKind.Uri, []));
            if (compiled.Sprite is { } sprite)
                assets.Add(MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, sprite, sprite, AttributionResourceOriginKind.Uri, []));
            var runtime = new StyleRuntimeBinding(style.Context, new RoutedStyleAssetResolver(glyphClient, spriteClient, router.Retry),
                glyphPaddingX: MapLibreGlyphPadding, glyphPaddingY: MapLibreGlyphPadding);
            var styleBinding = MapStyleBinding.Create(compiled, []);
            MapContent content;
            try
            {
                content = MapContent.FromStyle(bindings, styleBinding, runtime, assets,
                    style.SupplementalEntry, hasNetworkTileSource);
            }
            catch (ArgumentException cause) when (cause.ParamName == nameof(MapContent.Sources)
                && compiled.Sources.Count == 0 && compiled.Backgrounds.Count == 0 && compiled.Layers.Count == 0
                && compiled.Diagnostics.Where(d => d.Disposition == DiagnosticDisposition.SkipLayer)
                    .All(d => d.UndefinedSourceId is not null))
            {
                var failures = new List<MapLoadFailure>();
                AddUndefinedSourceFailures(failures, compiled);
                if (failures.Count != 0) undefinedSources = failures;
                throw;
            }
            token.ThrowIfCancellationRequested();
            return new(content, owned, style);
        }
        catch (Exception cause) when (!MapStyle.IsFatal(cause))
        {
            try { await OwnedMapContent.DisposeResourcesAsync(owned).ConfigureAwait(false); }
            catch (Exception cleanup) when (!MapStyle.IsFatal(cleanup)) { System.Diagnostics.Debug.WriteLine(cleanup.GetType().Name); }
            token.ThrowIfCancellationRequested();
            throw new MapStylePreparationFailure(sourceId, failureKind, cause) { UndefinedSources = undefinedSources };
        }
    }

    internal static void AddUndefinedSourceFailures(List<MapLoadFailure> failures, CompiledStyle style)
    {
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var diagnostic in style.Diagnostics)
        {
            if (diagnostic.UndefinedSourceId is { } sourceId && sourceIds.Add(sourceId))
                failures.Add(new(MapLoadFailureKind.Style, sourceId, MapLoadProblem.UndefinedSource));
        }
    }

    private static T Track<T>(T resource, List<object> owned) where T : class
    {
        owned.Add(resource);
        return resource;
    }

    private sealed class RoutedStyleAssetResolver(HttpClient glyphClient, HttpClient spriteClient, MapRetry retry)
        : IStyleAssetResolver, IRetrySource
    {
        public MapRetry Retry => retry;
        private readonly HttpStyleAssetResolver _glyph = CreateResolver(glyphClient);
        private readonly HttpStyleAssetResolver _sprite = CreateResolver(spriteClient);

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token) =>
            _glyph.ResolveAsync(request, token);
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token) =>
            _sprite.ResolveAsync(request, token);

        private static HttpStyleAssetResolver CreateResolver(HttpClient client) => new(client, null,
            uri => new HttpRequestMessage(HttpMethod.Get, uri), Resolve);

        private static Uri Resolve(string reference, string basis)
        {
            var uri = MapResourceRouter.Resolve(reference, Uri.TryCreate(basis, UriKind.Absolute, out var parsed) ? parsed : null);
            if (!MapResourceRouter.IsFileOrHttp(uri)) throw new ArgumentException("Unsupported asset URI.");
            return uri;
        }
    }
}

internal sealed class MapStylePreparationFailure(string? sourceId, MapLoadFailureKind kind, Exception cause)
    : Exception("The map content could not be prepared.", cause)
{
    internal string? SourceId { get; } = sourceId;
    internal MapLoadFailureKind Kind { get; } = kind;
    internal IReadOnlyList<MapLoadFailure>? UndefinedSources { get; init; }
}

// The desired model state and the session can hold the same resource bundle.
// Existing (caller-owned) MapContent values do not have an associated bundle.
internal sealed class OwnedMapContent : IAsyncDisposable
{
    private static readonly ConditionalWeakTable<MapContent, OwnedMapContent> Owners = new();
    private readonly IReadOnlyList<object> _resources;
    private int _references = 1;
    private int _desiredEnded;

    internal MapStyle Style { get; }

    internal OwnedMapContent(MapContent content, IReadOnlyList<object> resources, MapStyle style)
    {
        Content = content;
        _resources = resources;
        Style = style;
        Owners.Add(content, this);
    }

    internal MapContent Content { get; }
    internal static OwnedMapContent? Find(MapContent content) => Owners.TryGetValue(content, out var owner) ? owner : null;

    internal AsyncLease Acquire()
    {
        for (int count; (count = Volatile.Read(ref _references)) > 0;)
        {
            if (Interlocked.CompareExchange(ref _references, checked(count + 1), count) == count)
                return new AsyncLease(this);
        }
        throw new ObjectDisposedException(nameof(OwnedMapContent));
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _desiredEnded, 1) == 0
        ? ReleaseAsync() : ValueTask.CompletedTask;

    private ValueTask ReleaseAsync() => Interlocked.Decrement(ref _references) == 0
        ? DisposeResourcesAsync(_resources) : ValueTask.CompletedTask;

    internal static async ValueTask DisposeResourcesAsync(IReadOnlyList<object> resources)
    {
        List<Exception>? failures = null;
        for (int i = resources.Count - 1; i >= 0; i--)
        {
            try
            {
                if (resources[i] is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (resources[i] is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception ex) when (!MapStyle.IsFatal(ex)) { (failures ??= []).Add(ex); }
        }
        if (failures is not null) throw new AggregateException(failures);
    }

    internal sealed class AsyncLease(OwnedMapContent value) : IAsyncDisposable
    {
        private OwnedMapContent? _value = value;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _value, null)?.ReleaseAsync() ?? ValueTask.CompletedTask;
    }
}
