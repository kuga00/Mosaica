using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Control;
using Mosaica.Control.PmTiles;
using Mosaica.PmTiles;
using Mosaica.PmTiles.Io;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Style.Http;

namespace Mosaica.Demo.Avalonia;

/// <summary>
/// Owns the resources composed by the sample worker.  The owner deliberately
/// does not know about Avalonia; only <see cref="CommitAsync"/> crosses the UI
/// boundary after composition has completed.
/// </summary>
internal sealed class SampleMapResources : ISampleComposedResources
{
    internal const int MaxStyleBytes = 16 * 1024 * 1024;
    private static readonly AsyncLocal<Func<HttpClient>?> HttpClientFactoryObserver = new();
    private static readonly AsyncLocal<Action<string>?> DisposeOrderObserver = new();
    private static readonly AsyncLocal<Action?> DisposeRunnerObserver = new();
    private static int _activeOwnerCount;
    private static int _sourceDisposeCount;
    private static int _readerDisposeCount;
    private static int _clientDisposeCount;

    private readonly object _gate = new();
    private readonly HttpClient _httpClient;
    private readonly FileRandomAccessReader _reader;
    private readonly PmTilesTileSource _source;
    private readonly SampleDiagnosticSink _diagnosticSink;
    private readonly MapContent _content;
    private Task? _disposeTask;
    private Exception? _cleanupFault;
    private int _disposeCount;

    private sealed record DisposeCapture(
        SampleDiagnosticSink DiagnosticSink,
        PmTilesTileSource Source,
        FileRandomAccessReader Reader,
        HttpClient HttpClient);

    private SampleMapResources(
        StyleDocumentContext context,
        HttpClient httpClient,
        FileRandomAccessReader reader,
        PmTilesTileSource source,
        StyleRuntimeBinding binding,
        SampleDiagnosticSink diagnosticSink,
        SampleAttributionSnapshot attribution,
        string? expectedStyleAttribution)
    {
        Context = context;
        Style = context.Style;
        _httpClient = httpClient;
        _reader = reader;
        _source = source;
        RuntimeBinding = binding;
        _diagnosticSink = diagnosticSink;
        Attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        _content = CreateContent(context, source, binding, attribution, expectedStyleAttribution);
        Interlocked.Increment(ref _activeOwnerCount);
    }

    internal StyleDocumentContext Context { get; }
    internal CompiledStyle Style { get; }
    internal PmTilesTileSource Source => _source;
    internal StyleRuntimeBinding RuntimeBinding { get; }
    internal SampleDiagnosticSink DiagnosticSink => _diagnosticSink;
    internal SampleAttributionSnapshot Attribution { get; }
    SampleAttributionSnapshot ISampleComposedResources.Attribution => Attribution;
    SampleDiagnosticSink ISampleComposedResources.DiagnosticSink => _diagnosticSink;

    internal bool IsDisposed
    {
        get
        {
            lock (_gate) return _disposeTask is { IsCompleted: true };
        }
    }

    internal bool IsDisposeGateHeldForTesting => Monitor.IsEntered(_gate);

    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal static int ActiveOwnerCountForTesting => Volatile.Read(ref _activeOwnerCount);
    internal static ResourceCleanupCounts CleanupCountsForTesting => new(
        Volatile.Read(ref _sourceDisposeCount),
        Volatile.Read(ref _readerDisposeCount),
        Volatile.Read(ref _clientDisposeCount));

    internal static Func<HttpClient>? HttpClientFactoryForTesting
    {
        get => HttpClientFactoryObserver.Value;
        set => HttpClientFactoryObserver.Value = value;
    }

    internal static Action<string>? DisposeOrderObserverForTesting
    {
        get => DisposeOrderObserver.Value;
        set => DisposeOrderObserver.Value = value;
    }

    internal static Action? DisposeRunnerObserverForTesting
    {
        get => DisposeRunnerObserver.Value;
        set => DisposeRunnerObserver.Value = value;
    }

    internal Exception? CleanupFault
    {
        get
        {
            lock (_gate) return _cleanupFault;
        }
    }

    internal static async Task<SampleMapResources> ComposeAsync(
        SampleOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        HttpClient? client = null;
        FileRandomAccessReader? reader = null;
        PmTilesTileSource? source = null;
        SampleDiagnosticSink? diagnosticSink = null;
        try
        {
            if (options.AttributionManifestPath is null)
            {
                throw new InvalidOperationException("An attribution manifest is required.");
            }
            var manifest = await SampleAttributionManifest.ReadAsync(
                    options.AttributionManifestPath,
                    cancellationToken)
                .ConfigureAwait(false);
            var bytes = await ReadStyleAsync(options.StylePath, cancellationToken)
                .ConfigureAwait(false);
            var baseLocation = new StyleBaseLocation(
                new Uri(options.StylePath, UriKind.Absolute).AbsoluteUri);
            var originalContext = StyleDocumentContext.Load(bytes, baseLocation);
            ValidateStyle(originalContext, options.SourceId);
            SampleAttributionManifest.ValidateStyleBinding(manifest, options, originalContext, bytes);
            var context = options.NoSymbols
                ? StyleDocumentContext.Load(WithoutSymbolLayers(bytes), baseLocation)
                : originalContext;

            reader = FileRandomAccessReader.Open(options.PmTilesPath);
            var digestReused = await new SamplePmTilesDigestCache().ValidateAsync(
                    manifest,
                    reader,
                    options.PmTilesPath,
                    options.VerifyPmTilesFull,
                    cancellationToken)
                .ConfigureAwait(false);
            Console.WriteLine(digestReused ? "PMTiles digest: cached verification reused." : "PMTiles digest: full verification completed.");
            source = await PmTilesTileSource.OpenAsync(
                    reader,
                    options.SourceId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!string.Equals(
                    source.Descriptor.Id,
                    options.SourceId,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"PMTiles descriptor id '{source.Descriptor.Id}' does not match source '{options.SourceId}'.");
            }

            client = CreateHttpClient();
            diagnosticSink = new SampleDiagnosticSink();
            var resolver = new HttpStyleAssetResolver(client);
            var binding = new StyleRuntimeBinding(
                context,
                resolver,
                glyphPaddingX: 3,
                glyphPaddingY: 3,
                diagnosticSink: diagnosticSink);
            return new SampleMapResources(
                context,
                client,
                reader,
                source,
                binding,
                diagnosticSink,
                manifest.Snapshot,
                manifest.Binding.SourceAttribution);
        }
        catch
        {
            // The sink is a composition-owned resource even when registration
            // or writer startup fails halfway through. Retire it before
            // detaching the collector so no late callback can observe a
            // partially composed owner.
            diagnosticSink?.Retire();
            await DisposePartialAsync(source, reader, client).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Creates a sample-only comparison style after the original file has
    /// passed provenance validation. The caller's style file is never edited.
    /// </summary>
    internal static byte[] WithoutSymbolLayers(byte[] original)
    {
        ArgumentNullException.ThrowIfNull(original);
        using var document = JsonDocument.Parse(original);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!property.NameEquals("layers"))
                {
                    property.WriteTo(writer);
                    continue;
                }

                writer.WritePropertyName(property.Name);
                writer.WriteStartArray();
                foreach (var layer in property.Value.EnumerateArray())
                {
                    if (layer.TryGetProperty("type", out var type)
                        && type.ValueKind == JsonValueKind.String
                        && type.GetString() == "symbol")
                        continue;
                    layer.WriteTo(writer);
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    internal static async ValueTask<byte[]> ReadStyleAsync(
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        cancellationToken.ThrowIfCancellationRequested();

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length > MaxStyleBytes)
        {
            throw new InvalidDataException(
                $"Style document exceeds the {MaxStyleBytes}-byte limit.");
        }

        return await ReadBoundedStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads to EOF rather than trusting the initial file length.  A one-byte
    /// probe after the exact limit distinguishes an exact-size document from
    /// a file that grew while it was being read, while keeping the retained
    /// and requested bytes bounded to MaxStyleBytes + 1.
    /// </summary>
    internal static async ValueTask<byte[]> ReadBoundedStreamAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        using var buffer = new MemoryStream(
            capacity: stream.CanSeek && stream.Length >= 0
                ? Math.Min(MaxStyleBytes, checked((int)Math.Min(stream.Length, MaxStyleBytes)))
                : Math.Min(MaxStyleBytes, 81_920));
        var chunk = new byte[81_920];
        while (true)
        {
            var remaining = MaxStyleBytes + 1 - checked((int)buffer.Length);
            if (remaining <= 0)
            {
                throw new InvalidDataException(
                    $"Style document exceeds the {MaxStyleBytes}-byte limit.");
            }

            var read = await stream.ReadAsync(
                    chunk.AsMemory(0, Math.Min(chunk.Length, remaining)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            if (buffer.Length > MaxStyleBytes)
            {
                throw new InvalidDataException(
                    $"Style document exceeds the {MaxStyleBytes}-byte limit.");
            }
        }
    }

    internal static void ValidateAssetReferenceForTesting(string? reference) =>
        ValidateRemoteAsset(reference, "asset");

    internal static void ValidateStyleForTesting(
        StyleDocumentContext context,
        string sourceId) =>
        ValidateStyle(context, sourceId);

    internal Task CommitAsync(
        ISampleMapCommitTarget target,
        SampleOptions options) =>
        CommitCoreAsync(target, options, _content, SelectOverlays(options));

    /// <summary>
    /// Applies composed camera and resource state in the one production order
    /// used by both the real owner and hermetic composition tests.
    /// </summary>
    internal static Task CommitCoreAsync(
        ISampleMapCommitTarget target,
        SampleOptions options,
        MapContent content,
        IReadOnlyList<MapOverlay> overlays)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(overlays);
        ValidateCommitOptions(options);
        return target.CommitAsync(new SampleCanonicalCommit(
            content,
            new MapCamera(new LngLat(options.Longitude, options.Latitude), options.Zoom),
            overlays));
    }

    internal static SampleCanonicalCommit CreateCanonicalCommitForTesting(
        IMvtTileSource source,
        StyleRuntimeBinding runtimeBinding,
        SampleOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(runtimeBinding);
        ArgumentNullException.ThrowIfNull(options);
        ValidateCommitOptions(options);
        var style = runtimeBinding.Context.Style;
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            style,
            source.Descriptor.Id,
            "recording-content",
            AttributionResourceOriginKind.Generated,
            []);
        var content = new MapContent(
            [sourceBinding],
            MapStyleBinding.Create(style, []),
            runtimeBinding,
            [],
            AttributionPolicy.AllowUnknown);
        return new SampleCanonicalCommit(
            content,
            new MapCamera(new LngLat(options.Longitude, options.Latitude), options.Zoom),
            SelectOverlays(options));
    }

    internal static MapContent CreateContent(
        StyleDocumentContext context,
        PmTilesTileSource source,
        StyleRuntimeBinding runtimeBinding,
        SampleAttributionSnapshot attribution,
        string? expectedStyleAttribution)
    {
        var dataInputs = CreateAttributionInputs(attribution, SampleAttributionResourceKind.Data);
        var styleInputs = CreateAttributionInputs(
            attribution,
            SampleAttributionResourceKind.Style,
            SampleAttributionResourceKind.Schema);
        var sourceBinding = expectedStyleAttribution is null
            ? PmTilesMapSourceBinding.Create(source, context.Style, source.Descriptor.Id, dataInputs)
            : PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
                source,
                context.Style,
                source.Descriptor.Id,
                dataInputs,
                expectedStyleAttribution);
        var sources = new[] { sourceBinding };
        var assets = new List<MapAssetBinding>(2);
        var hasGlyphCoverage = attribution.Resources.Any(static resource =>
            resource.Kind is SampleAttributionResourceKind.Glyphs or SampleAttributionResourceKind.Font);
        if (context.Style.Glyphs is null && hasGlyphCoverage)
        {
            throw new InvalidOperationException(
                "Glyphs and Font attribution resources require a glyph template.");
        }

        var hasSpriteCoverage = attribution.Resources.Any(static resource =>
            resource.Kind is SampleAttributionResourceKind.Sprite or SampleAttributionResourceKind.Icon);
        if (context.Style.Sprite is null && hasSpriteCoverage)
        {
            throw new InvalidOperationException(
                "Sprite and Icon attribution resources require a sprite template.");
        }

        if (context.Style.Glyphs is { } glyphs)
        {
            ValidateRemoteAsset(glyphs, "glyphs");
            assets.Add(MapAssetBinding.CreateCaller(
                AttributionResourceKind.Glyphs,
                glyphs,
                glyphs,
                AttributionResourceOriginKind.Uri,
                CreateAttributionInputs(
                    attribution,
                    SampleAttributionResourceKind.Glyphs,
                    SampleAttributionResourceKind.Font)));
        }
        if (context.Style.Sprite is { } sprite)
        {
            ValidateRemoteAsset(sprite, "sprite");
            assets.Add(MapAssetBinding.CreateCaller(
                AttributionResourceKind.Sprite,
                sprite,
                sprite,
                AttributionResourceOriginKind.Uri,
                CreateAttributionInputs(
                    attribution,
                    SampleAttributionResourceKind.Sprite,
                    SampleAttributionResourceKind.Icon)));
        }
        return new MapContent(
            sources,
            MapStyleBinding.Create(context.Style, styleInputs),
            runtimeBinding,
            assets,
            AttributionPolicy.RequireResolved);
    }

    internal static SampleMapContentObservation CreateContentObservationForTesting(
        StyleDocumentContext context,
        PmTilesTileSource source,
        StyleRuntimeBinding runtimeBinding,
        SampleAttributionSnapshot attribution,
        string? expectedStyleAttribution)
    {
        var content = CreateContent(context, source, runtimeBinding, attribution, expectedStyleAttribution);
        var bindings = content.Sources.Select(static binding => Observe(
                binding.ResourceKey.Kind,
                binding.ResourceKey.ResourceId,
                binding.ResourceKey.ContentIdentity,
                binding.ResourceKey.OriginKind,
                binding.Inputs))
            .Append(Observe(
                content.Style.ResourceKey.Kind,
                content.Style.ResourceKey.ResourceId,
                content.Style.ResourceKey.ContentIdentity,
                content.Style.ResourceKey.OriginKind,
                content.Style.Inputs))
            .Concat(content.Assets.Select(static binding => Observe(
                binding.ResourceKey.Kind,
                binding.ResourceKey.ResourceId,
                binding.ResourceKey.ContentIdentity,
                binding.ResourceKey.OriginKind,
                binding.Inputs)))
            .ToArray();
        return new SampleMapContentObservation(
            content.AttributionPolicy.ToString(),
            Array.AsReadOnly(bindings));

        static SampleMapBindingObservation Observe(
            AttributionResourceKind kind,
            string resourceId,
            string contentIdentity,
            AttributionResourceOriginKind origin,
            IReadOnlyList<AttributionContribution> inputs) =>
            new(
                kind.ToString(),
                resourceId,
                contentIdentity,
                origin.ToString(),
                Array.AsReadOnly(inputs.Select(static input => new SampleMapInputObservation(
                    input.InputKind.ToString(),
                    input.InputSequence,
                    input.Declaration.Kind.ToString(),
                    Array.AsReadOnly(input.Declaration.Entries.Select(static entry => entry.ProviderId).ToArray())))
                    .ToArray()));
    }

    private static IReadOnlyList<AttributionDeclarationInput> CreateAttributionInputs(
        SampleAttributionSnapshot attribution,
        params SampleAttributionResourceKind[] kinds)
    {
        var ids = attribution.Resources
            .Where(resource => kinds.Contains(resource.Kind))
            .Select(resource => resource.Id)
            .ToHashSet(StringComparer.Ordinal);
        var entries = attribution.Entries
            .Where(entry => entry.AppliesTo.Any(ids.Contains))
            .Select(static entry => new AttributionEntry(
                entry.ProviderId,
                entry.DisplayText,
                entry.Links.Select(static link => new AttributionLink(
                    (AttributionLinkKind)link.Kind,
                    link.Label,
                    link.Uri)).ToArray()))
            .Distinct()
            .ToArray();
        if (entries.Length == 0)
            throw new InvalidOperationException($"Active attribution bucket '{string.Join("+", kinds)}' has no declaration.");
        return [new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared(entries))];
    }

    internal static IReadOnlyList<string> OverlayIdsForTesting(LngLat center) =>
        CreateOverlays(center).Select(static overlay => overlay.Id).ToArray();

    internal static IReadOnlyList<int> OverlayZIndicesForTesting(LngLat center) =>
        CreateOverlays(center).Select(static overlay => overlay.ZIndex).ToArray();

    internal static int PolygonHoleCountForTesting(LngLat center) =>
        ((MapPolygon)CreateOverlays(center)[0]).Holes.Count;

    private static IReadOnlyList<MapOverlay> SelectOverlays(SampleOptions options) =>
        options.ShowOverlays
            ? CreateOverlays(new LngLat(options.Longitude, options.Latitude))
            : Array.Empty<MapOverlay>();

    private static IReadOnlyList<MapOverlay> CreateOverlays(LngLat center)
    {
        var projected = WebMercator.Project(center);
        LngLat Offset(double x, double y) => WebMercator.Unproject(new WorldXY(projected.X + x, projected.Y + y));
        var marker = new MapMarker(
            "sample-marker",
            center,
            new MapOverlayColor(239, 68, 68, 255),
            18,
            strokeColor: new MapOverlayColor(250, 204, 21, 255),
            strokeWidth: 2,
            zIndex: 30);
        var line = new MapPolyline(
            "sample-route",
            [Offset(-1400, -500), center, Offset(1500, -300)],
            new MapOverlayColor(37, 99, 235, 255),
            1,
            zIndex: 20);
        var polygon = new MapPolygon(
            "sample-area",
            [Offset(-1000, -850), Offset(1000, -850), Offset(1000, 850), Offset(-1000, 850)],
            [[Offset(350, -250), Offset(750, -250), Offset(750, 250), Offset(350, 250)]],
            new MapOverlayColor(16, 185, 129, 255),
            1,
            new MapOverlayColor(5, 150, 105, 255),
            2,
            zIndex: 10);
        return Array.AsReadOnly<MapOverlay>([polygon, line, marker]);
    }

    private static void ValidateCommitOptions(SampleOptions options)
    {
        if (!double.IsFinite(options.Longitude)
            || !double.IsFinite(options.Latitude)
            || !double.IsFinite(options.Zoom)
            || options.Longitude is < -180 or > 180
            || options.Latitude is < -WebMercator.MaxLatitudeDegrees or > WebMercator.MaxLatitudeDegrees
            || options.Zoom is < 0 or > 30)
        {
            throw new ArgumentException("The composed camera options are outside the supported range.", nameof(options));
        }
    }

    Task ISampleComposedResources.CommitAsync(
        ISampleMapCommitTarget target,
        SampleOptions options) => CommitAsync(target, options);

    public ValueTask DisposeAsync()
    {
        Task completion;
        DisposeCapture capture;
        TaskCompletionSource completionSource;
        lock (_gate)
        {
            if (_disposeTask is { } existing)
            {
                return new ValueTask(existing);
            }

            Interlocked.Increment(ref _disposeCount);
            completionSource = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completionSource.Task;
            completion = completionSource.Task;
            capture = new DisposeCapture(
                _diagnosticSink,
                _source,
                _reader,
                _httpClient);

        }

        // Publish the shared completion before scheduling any cleanup.
        // DisposeCoreAsync is queued after the gate is released, so its
        // synchronous prefix cannot re-enter this gate or retire the
        // collector while the task is still being published.
        try
        {
            _ = Task.Run(() => DisposeCoreAsync(capture, completionSource));
        }
        catch (Exception exception)
        {
            lock (_gate) _cleanupFault ??= exception;
            // The fallback starts outside the owner gate and still performs
            // the same exactly-once cleanup and completion publication.
            _ = DisposeCoreAsync(capture, completionSource);
        }

        return new ValueTask(completion);
    }

    private async Task DisposeCoreAsync(
        DisposeCapture capture,
        TaskCompletionSource completion)
    {
        try
        {
            try { DisposeRunnerObserver.Value?.Invoke(); }
            catch { }

            capture.DiagnosticSink.Retire();
            ObserveDisposeOrder("collector-retire");
            Exception? primary = await DisposePartialAsync(
                    capture.Source,
                    capture.Reader,
                    capture.HttpClient)
                .ConfigureAwait(false);
            lock (_gate)
            {
                _cleanupFault ??= primary;
            }
        }
        catch (Exception exception)
        {
            // Cleanup is best-effort and the shared completion must still be
            // observed by every caller. Preserve the first unexpected fault
            // for diagnostics without letting one callback strand disposal.
            lock (_gate)
            {
                _cleanupFault ??= exception;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeOwnerCount);
            completion.TrySetResult();
        }
    }

    private static void ObserveDisposeOrder(string step)
    {
        try { DisposeOrderObserver.Value?.Invoke(step); }
        catch { }
    }

    private static void ValidateStyle(StyleDocumentContext context, string sourceId)
    {
        var request = context.CreateBindingRequest(sourceId);
        if (!string.Equals(request.SourceId, sourceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Style source binding returned a different source id.");
        }

        var source = context.Style.Sources.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, sourceId, StringComparison.Ordinal));
        if (source is null || source.Type != StyleSourceType.Vector)
        {
            throw new InvalidOperationException(
                $"Style source '{sourceId}' is missing or is not a usable vector source.");
        }

        var layers = context.Style.Layers;
        var sourceBoundLayers = layers
            .Where(static layer => !string.IsNullOrWhiteSpace(layer.SourceId))
            .ToArray();
        if (sourceBoundLayers.Length == 0)
        {
            throw new InvalidOperationException(
                $"Style source '{sourceId}' has no source-bound renderable layers.");
        }

        if (sourceBoundLayers.All(layer =>
                !string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Style source '{sourceId}' has no selected source-bound renderable layer.");
        }

        if (sourceBoundLayers.Any(layer =>
                !string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"A source-bound renderable layer references a foreign source instead of '{sourceId}'.");
        }

        ValidateRemoteAsset(context.Style.Glyphs, "glyphs");
        ValidateRemoteAsset(context.Style.Sprite, "sprite");
    }

    private static void ValidateRemoteAsset(string? reference, string name)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return;
        }

        if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"{name} must use an absolute HTTP(S) reference; relative file assets are not supported.");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        if (HttpClientFactoryObserver.Value is { } factory)
        {
            return factory();
        }

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip
                | DecompressionMethods.Deflate
                | DecompressionMethods.Brotli,
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private static async ValueTask<Exception?> DisposePartialAsync(
        PmTilesTileSource? source,
        FileRandomAccessReader? reader,
        HttpClient? client)
    {
        Exception? first = null;
        if (source is not null)
        {
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                first = exception;
            }
            finally
            {
                Interlocked.Increment(ref _sourceDisposeCount);
            }
        }

        try
        {
            reader?.Dispose();
        }
        catch (Exception exception)
        {
            first ??= exception;
        }
        finally
        {
            if (reader is not null)
            {
                Interlocked.Increment(ref _readerDisposeCount);
            }
        }

        try
        {
            client?.Dispose();
        }
        catch (Exception exception)
        {
            first ??= exception;
        }
        finally
        {
            if (client is not null)
            {
                Interlocked.Increment(ref _clientDisposeCount);
            }
        }

        return first;
    }
}

internal sealed record SampleMapContentObservation(
    string AttributionPolicy,
    IReadOnlyList<SampleMapBindingObservation> Bindings);

internal sealed record SampleMapBindingObservation(
    string Kind,
    string ResourceId,
    string ContentIdentity,
    string Origin,
    IReadOnlyList<SampleMapInputObservation> Inputs);

internal sealed record SampleMapInputObservation(
    string Kind,
    long Sequence,
    string DeclarationKind,
    IReadOnlyList<string> ProviderIds);

internal readonly record struct ResourceCleanupCounts(
    int Source,
    int Reader,
    int Client);

/// <summary>Sample-owned bounded diagnostic aggregation and UI-post seam.</summary>
internal sealed class SampleDiagnosticSink : IRuntimeDiagnosticSink
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Subsystem, StyleErrorCode Code), long> _keys = [];
    private Action? _post;
    private bool _postPending;
    private bool _retired;
    private Exception? _firstFault;
    private long _postCount;

    internal void SetPost(Action post)
    {
        ArgumentNullException.ThrowIfNull(post);
        lock (_gate)
        {
            _post = post;
            _postPending = false;
        }
    }

    internal void Retire()
    {
        lock (_gate)
        {
            _retired = true;
            _post = null;
            _postPending = false;
        }
    }

    /// <summary>Called by the UI turn that consumed the coalesced post.</summary>
    internal void MarkPostDelivered()
    {
        lock (_gate)
        {
            _postPending = false;
        }
    }

    internal Exception? FirstFault
    {
        get
        {
            lock (_gate) return _firstFault;
        }
    }

    internal long PostCountForTesting => Interlocked.Read(ref _postCount);

    public void Report(RuntimeDiagnosticEvent @event)
    {
        if (@event is null)
        {
            return;
        }

        Action? post;
        lock (_gate)
        {
            if (_retired)
            {
                return;
            }

            var subsystem = Classify(@event.Diagnostic.JsonPath);
            var key = (subsystem, @event.Diagnostic.Code);
            if (_keys.TryGetValue(key, out var count))
            {
                _keys[key] = count == long.MaxValue ? count : count + 1;
            }
            else
            {
                _keys[key] = 1;
            }

            post = _postPending ? null : _post;
            if (post is not null)
            {
                _postPending = true;
            }
        }

        if (post is null)
        {
            return;
        }

        try
        {
            Interlocked.Increment(ref _postCount);
            post();
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _postPending = false;
                _firstFault ??= exception;
            }
        }
    }

    internal string FormatSummary()
    {
        KeyValuePair<(string Subsystem, StyleErrorCode Code), long>[] entries;
        lock (_gate)
        {
            entries = _keys.ToArray();
        }

        var ordered = entries
            .OrderBy(static item => item.Key.Subsystem, StringComparer.Ordinal)
            .ThenBy(static item => item.Key.Code)
            .ToArray();
        var visible = ordered.Take(8).Select(static item =>
            $"{item.Key.Subsystem}/{item.Key.Code}/{item.Value}");
        var excess = Math.Max(0, ordered.Length - 8);
        return excess == 0
            ? string.Join(" ", visible)
            : string.Join(" ", visible) + $" other/{excess}";
    }

    private static string Classify(string path) =>
        string.Equals(path, "glyphs", StringComparison.Ordinal)
            ? "Glyph"
            : path.Contains("icon-image", StringComparison.Ordinal)
                ? "IconSprite"
                : "Symbol";
}
