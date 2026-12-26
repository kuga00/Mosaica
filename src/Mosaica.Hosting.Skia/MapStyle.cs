using System.Text;
using Mosaica.Control;
using Mosaica.Core.Sources;
using Mosaica.Core.Http;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

/// <summary>Why a source or layer was omitted when reading a style.</summary>
public enum MapStyleSkipReason
{
    /// <summary>The source uses an unsupported data type.</summary>
    UnsupportedSourceType,
    /// <summary>The layer uses an unsupported drawing type.</summary>
    UnsupportedLayerType,
    /// <summary>The style requires a feature that is not supported.</summary>
    UnsupportedFeature,
    /// <summary>A style value is invalid.</summary>
    InvalidValue,
    /// <summary>The referenced source is not defined.</summary>
    UndefinedSource,
    /// <summary>The referenced source was skipped.</summary>
    SourceSkipped,
    /// <summary>Another issue prevented loading this item.</summary>
    Other,
}

/// <summary>A source omitted while reading the style.</summary>
public sealed class MapStyleSkippedSource
{
    internal MapStyleSkippedSource(StyleDiagnostic diagnostic)
    {
        SourceId = diagnostic.UnsupportedSourceId!;
        SourceType = diagnostic.SkippedType!;
        Reason = MapStyle.ToPublicReason(diagnostic.SkipReason);
        JsonPath = diagnostic.JsonPath;
    }

    /// <summary>Source key in the style document.</summary>
    public string SourceId { get; }
    /// <summary>Declared type of the omitted source.</summary>
    public string SourceType { get; }
    /// <summary>Why the source was skipped.</summary>
    public MapStyleSkipReason Reason { get; }
    /// <summary>JSON path identifying the problem.</summary>
    public string JsonPath { get; }
}

/// <summary>A layer omitted while reading the style.</summary>
public sealed class MapStyleSkippedLayer
{
    internal MapStyleSkippedLayer(StyleDiagnostic diagnostic)
    {
        LayerId = diagnostic.SkippedLayerId!;
        LayerIndex = diagnostic.LayerIndex;
        LayerType = diagnostic.SkippedType!;
        Reason = MapStyle.ToPublicReason(diagnostic.SkipReason);
        JsonPath = diagnostic.JsonPath;
    }

    /// <summary>Identifier of the omitted layer.</summary>
    public string LayerId { get; }
    /// <summary>Zero-based position in the original layers array.</summary>
    public int LayerIndex { get; }
    /// <summary>Declared type of the omitted layer.</summary>
    public string LayerType { get; }
    /// <summary>Why the layer was skipped.</summary>
    public MapStyleSkipReason Reason { get; }
    /// <summary>JSON path identifying the problem.</summary>
    public string JsonPath { get; }
}

/// <summary>A parsed map style. Check SkippedSources and SkippedLayers for content omitted during loading.</summary>
public sealed class MapStyle
{
    internal const int MaxStyleBytes = 16 * 1024 * 1024;

    internal StyleDocumentContext Context { get; }
    internal MapStyleLoadOptions Options { get; }
    internal IReadOnlyList<MapStyleSourcePlan> Sources { get; }
    internal AttributionEntry? SupplementalEntry { get; }

    /// <summary>Sources skipped during style loading, in document order. Excludes runtime failures.</summary>
    public IReadOnlyList<MapStyleSkippedSource> SkippedSources { get; }

    /// <summary>Layers skipped during style loading, in document order, with the first reason per layer.</summary>
    public IReadOnlyList<MapStyleSkippedLayer> SkippedLayers { get; }

    private MapStyle(StyleDocumentContext context, MapStyleLoadOptions options, IReadOnlyList<MapStyleSourcePlan> sources,
        AttributionEntry? supplementalEntry)
    {
        (Context, Options, Sources, SupplementalEntry) = (context, options, sources, supplementalEntry);
        SkippedSources = Array.AsReadOnly(context.Style.UnsupportedSources
            .Select(d => new MapStyleSkippedSource(d)).ToArray());
        SkippedLayers = Array.AsReadOnly(context.Style.Diagnostics
            .Where(d => d.Disposition == DiagnosticDisposition.SkipLayer)
            .DistinctBy(d => d.LayerIndex)
            .Select(d => new MapStyleSkippedLayer(d)).ToArray());
    }

    internal static MapStyleSkipReason ToPublicReason(StyleSkipReason reason) => reason switch
    {
        StyleSkipReason.UnsupportedSourceType => MapStyleSkipReason.UnsupportedSourceType,
        StyleSkipReason.UnsupportedLayerType => MapStyleSkipReason.UnsupportedLayerType,
        StyleSkipReason.UnsupportedFeature => MapStyleSkipReason.UnsupportedFeature,
        StyleSkipReason.InvalidValue => MapStyleSkipReason.InvalidValue,
        StyleSkipReason.UndefinedSource => MapStyleSkipReason.UndefinedSource,
        StyleSkipReason.SourceSkipped => MapStyleSkipReason.SourceSkipped,
        _ => MapStyleSkipReason.Other,
    };

    /// <summary>Loads style JSON from an absolute HTTP, HTTPS or file URI without a fragment.</summary>
    /// <param name="styleUri">An absolute <c>http</c>, <c>https</c> or <c>file</c> URI of the style JSON, without a fragment.</param>
    /// <param name="options">Options for reading the style and its resources, or null for the defaults.</param>
    /// <param name="cancellationToken">Cancels reading the style.</param>
    /// <returns>The style, ready to pass to <c>MapControl.SetMapStyle</c>.</returns>
    /// <exception cref="MapStyleLoadException">The style could not be read or parsed.</exception>
    public static async ValueTask<MapStyle> LoadAsync(Uri styleUri, MapStyleLoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(styleUri);
        ValidateUri(styleUri, nameof(styleUri));
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        var supplementalEntry = ReadCustomAttribution(options);
        Uri basis = styleUri;
        byte[] bytes;
        try
        {
            var router = new MapResourceRouter(options);
            var physical = router.Map(styleUri);
            using var request = new HttpRequestMessage(HttpMethod.Get, styleUri);
            using var response = await router.FetchAsync(MapResourceKind.Style, request, physical, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (physical.Equals(styleUri) && MapResourceRouter.IsHttp(styleUri) && response.RequestMessage?.RequestUri is { } effective)
            {
                if (!MapResourceRouter.IsHttp(effective) || effective.Fragment.Length != 0
                    || styleUri.Scheme == "https" && effective.Scheme != "https")
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "The style response reported an unsupported final URI.");
                basis = effective;
            }
            var length = response.Content.Headers.ContentLength;
            if (length > MaxStyleBytes) throw StyleTooLarge();
            using var buffer = new StyleBuffer((int)(length ?? 0));
            // Stream into our bounded destination. ReadAsStreamAsync can first
            // buffer the entire response for a custom HttpContent implementation.
            await response.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new MapStyleLoadException(styleUri, reading: true, ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return ParseCore(bytes, basis, styleUri, options, supplementalEntry, cancellationToken);
    }

    /// <summary>Loads a style from a fully qualified file path, using its location to resolve relative references.</summary>
    /// <param name="absolutePath">The full path of the style JSON file.</param>
    /// <param name="options">Options for reading the style and its resources, or null for the defaults.</param>
    /// <param name="cancellationToken">Cancels reading the style.</param>
    /// <returns>The style, ready to pass to <c>MapControl.SetMapStyle</c>.</returns>
    /// <exception cref="MapStyleLoadException">The style could not be read or parsed.</exception>
    public static ValueTask<MapStyle> LoadFileAsync(string absolutePath, MapStyleLoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        if (!Path.IsPathFullyQualified(absolutePath)) throw new ArgumentException("The style path must be absolute.", nameof(absolutePath));
        return LoadAsync(new Uri(Path.GetFullPath(absolutePath), UriKind.Absolute), options, cancellationToken);
    }

    /// <summary>Parses style JSON in memory. Supply an absolute HTTP, HTTPS or file base URI for relative resource references.</summary>
    /// <param name="json">The style JSON.</param>
    /// <param name="baseUri">An absolute <c>http</c>, <c>https</c> or <c>file</c> URI without a fragment that relative URLs in the style are resolved against, or null if the style has none.</param>
    /// <param name="options">Options for the style's resources, or null for the defaults.</param>
    /// <returns>The style, ready to pass to <c>MapControl.SetMapStyle</c>.</returns>
    /// <exception cref="MapStyleLoadException">The style could not be parsed.</exception>
    public static MapStyle Parse(string json, Uri? baseUri = null, MapStyleLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (baseUri is not null) ValidateUri(baseUri, nameof(baseUri));
        options ??= new();
        return ParseCore(Encoding.UTF8.GetBytes(json), baseUri, baseUri, options, ReadCustomAttribution(options), default);
    }

    internal ValueTask<OwnedMapContent> BuildContentAsync(CancellationToken token) => MapContentAssembler.BuildAsync(this, token);

    private static MapStyle ParseCore(ReadOnlySpan<byte> json, Uri? basis, Uri? source, MapStyleLoadOptions options,
        AttributionEntry? supplementalEntry, CancellationToken token)
    {
        try
        {
            var context = StyleDocumentContext.Load(json, new StyleBaseLocation(basis?.AbsoluteUri ?? ""));
            var skipped = context.Style.Diagnostics.FirstOrDefault(d =>
                d.Scope == RecoveryScope.Source && d.Disposition == DiagnosticDisposition.SkipSource
                && d.UnsupportedSourceId is null);
            if (skipped is null && context.Style.Sources.Count == 0)
                skipped = context.Style.UnsupportedSources.FirstOrDefault();
            if (skipped is not null)
                throw new StyleCompileException(skipped.Code, skipped.JsonPath, skipped.Message)
                {
                    LoadIssue = skipped.LoadIssue,
                    SkipReason = skipped.SkipReason,
                };
            if (context.Style.Glyphs is { } glyph) _ = MapResourceRouter.Resolve(glyph, basis);
            if (context.Style.Sprite is { } sprite) _ = MapResourceRouter.Resolve(sprite, basis);
            var plans = context.Style.Sources.Select(s => MapStyleSourcePlan.Create(s, basis)).ToArray();
            token.ThrowIfCancellationRequested();
            return new(context, options, plans, supplementalEntry);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            token.ThrowIfCancellationRequested();
            throw new MapStyleLoadException(source, reading: false, ex);
        }
    }

    private static AttributionEntry? ReadCustomAttribution(MapStyleLoadOptions options)
    {
        if (options.CustomAttribution is not { } custom) return null;
        var text = custom.Text;
        var uri = custom.Link;
        if (string.IsNullOrWhiteSpace(text) || text.Length > AttributionMarkupParser.MaxTextLength || text != text.Trim())
            throw new ArgumentException("CustomAttribution.Text must contain 1 to 4096 characters without outer whitespace.", nameof(options));
        if (uri is not null && !AttributionMarkupParser.IsHttpsLink(uri))
            throw new ArgumentException("CustomAttribution.Link must use an absolute HTTPS URI with a host.", nameof(options));
        return new AttributionEntry("custom-attribution", text,
            uri is null ? [] : [new AttributionLink(AttributionLinkKind.Provider, text, uri)]);
    }

    internal static bool IsFatal(Exception ex) => ex is OutOfMemoryException or StackOverflowException or AccessViolationException;

    private static void ValidateUri(Uri uri, string name)
    {
        if (!MapResourceRouter.IsFileOrHttp(uri) || uri.Fragment.Length != 0)
            throw new ArgumentException("The style URI must be an absolute HTTP(S) or file URI without a fragment.", name);
    }

    private static InvalidDataException StyleTooLarge() =>
        ResourceLoadExceptionInfo.Mark(new InvalidDataException($"The style document exceeds the {MaxStyleBytes}-byte limit."),
            ResourceLoadIssue.Unspecified);

    private sealed class StyleBuffer(int capacity) : Stream
    {
        private readonly MemoryStream _bytes = new(capacity);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        internal byte[] ToArray() => _bytes.ToArray();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > MaxStyleBytes - _bytes.Length) throw StyleTooLarge();
            int required = (int)_bytes.Length + buffer.Length;
            if (required > _bytes.Capacity)
                _bytes.Capacity = Math.Min(MaxStyleBytes, Math.Max(required, Math.Max(256, _bytes.Capacity * 2)));
            _bytes.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bytes.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal enum MapStyleSourceKind { PmTiles, TileJson, HttpTiles }

internal sealed class MapStyleSourcePlanFailure(string sourceId, MapLoadFailureKind kind, Exception cause)
    : Exception("A source reference could not be resolved.", cause)
{
    internal string SourceId { get; } = sourceId;
    internal MapLoadFailureKind Kind { get; } = kind;
}

internal sealed record MapStyleSourcePlan(StyleSourceDeclaration Source, MapStyleSourceKind Kind,
    Uri? Uri, TileUriTemplate? Template)
{
    private const string ArchiveScheme = "pmtiles://";
    private const string ArchiveTemplate = "/{z}/{x}/{y}";

    internal static MapStyleSourcePlan Create(StyleSourceDeclaration source, Uri? basis)
    {
        MapLoadFailureKind? sourceFailure = null;
        var issue = StyleLoadIssue.None;
        try
        {
            var descriptor = source.Reference;
            var url = descriptor.SingleReference;
            var count = descriptor.TileTemplates.Count;
            if (count > 1 || url is not null && count > 0)
            {
                if (url is null)
                {
                    sourceFailure = MapLoadFailureKind.Style;
                    issue = StyleLoadIssue.MultipleTileUrls;
                }
                throw new NotSupportedException("Use exactly one source URL or one tile template, not both.");
            }
            var raw = url ?? (count == 1 ? descriptor.TileTemplates[0] : throw new ArgumentException("Missing source reference."));
            if (raw.StartsWith(ArchiveScheme, StringComparison.OrdinalIgnoreCase))
            {
                sourceFailure = MapLoadFailureKind.PmTilesResolution;
                var inner = raw[ArchiveScheme.Length..];
                if (inner.Contains('#')) throw new ArgumentException("PMTiles archive URIs do not accept fragments.");
                if (url is null)
                {
                    int q = inner.IndexOf('?');
                    var path = q < 0 ? inner : inner[..q];
                    if (!path.EndsWith(ArchiveTemplate, StringComparison.Ordinal))
                        throw new NotSupportedException("A PMTiles template must end with /{z}/{x}/{y}.");
                    inner = path[..^ArchiveTemplate.Length] + (q < 0 ? "" : inner[q..]);
                }
                if (inner.Length == 0 || inner.StartsWith('?') || inner.Contains('{') || inner.Contains('}'))
                    throw new ArgumentException("The PMTiles archive path is invalid.");
                var archive = MapResourceRouter.Resolve(inner, basis);
                if (!MapResourceRouter.IsFileOrHttp(archive)) throw new NotSupportedException("Unsupported PMTiles archive URI.");
                return new(source, MapStyleSourceKind.PmTiles, archive, null);
            }
            if (url is not null)
            {
                var uri = MapResourceRouter.Resolve(url, basis);
                if (uri.Scheme != "https" || uri.Fragment.Length != 0)
                {
                    if (uri.Scheme == "http" && uri.Fragment.Length == 0)
                    {
                        sourceFailure = MapLoadFailureKind.Style;
                        issue = StyleLoadIssue.InsecureTileJsonUrl;
                    }
                    throw new NotSupportedException("TileJSON requires an absolute HTTPS URI without a fragment.");
                }
                return new(source, MapStyleSourceKind.TileJson, uri, null);
            }
            var template = ResolveTemplate(raw, basis);
            _ = new HttpTileEndpoint(template);
            return new(source, MapStyleSourceKind.HttpTiles, null, template);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UriFormatException)
        {
            var cause = new StyleCompileException(StyleErrorCode.Unsupported, $"sources.{source.Id}", ex.Message, ex)
            {
                LoadIssue = issue,
            };
            if (sourceFailure is { } kind) throw new MapStyleSourcePlanFailure(source.Id, kind, cause);
            throw cause;
        }
    }

    private static TileUriTemplate ResolveTemplate(string raw, Uri? basis)
    {
        if (!raw.StartsWith('/') && Uri.TryCreate(raw, UriKind.Absolute, out _)) return new TileUriTemplate(raw);
        // URI resolution must not escape the template's braces.
        var keys = new[] { "{z}", "{x}", "{y}" };
        var markers = keys.Select((_, index) => $"mos-template-{index}-value").ToArray();
        if (markers.Any(marker => raw.Contains(marker, StringComparison.Ordinal) ||
            basis?.AbsoluteUri.Contains(marker, StringComparison.Ordinal) == true))
            throw new ArgumentException("A tile template uses a reserved marker.");
        for (int i = 0; i < keys.Length; i++) raw = raw.Replace(keys[i], markers[i], StringComparison.Ordinal);
        if (raw.Contains('{') || raw.Contains('}')) throw new ArgumentException("Unsupported tile placeholder.");
        var resolved = MapResourceRouter.Resolve(raw, basis).AbsoluteUri;
        for (int i = 0; i < keys.Length; i++) resolved = resolved.Replace(markers[i], keys[i], StringComparison.Ordinal);
        return new TileUriTemplate(resolved);
    }
}
