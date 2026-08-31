using System.Net;
using System.Net.Http;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.PmTiles;
using Mosaica.PmTiles.Io;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Style.Http;

namespace Mosaica.Demo.Avalonia;

/// <summary>
/// Owns the resources composed by the sample worker.  The owner deliberately
/// does not know about Avalonia; only <see cref="Commit"/> crosses the UI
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
    private readonly LabelPathDiagnosticCollector? _labelTraceCollector;
    private readonly LabelPathDiagnosticRegistrationToken? _labelTraceRegistration;
    private readonly LabelTraceWriter? _labelTraceWriter;
    private Task? _disposeTask;
    private Exception? _cleanupFault;
    private int _disposeCount;

    private sealed record DisposeCapture(
        SampleDiagnosticSink DiagnosticSink,
        LabelPathDiagnosticRegistrationToken? LabelTraceRegistration,
        LabelPathDiagnosticCollector? LabelTraceCollector,
        LabelTraceWriter? LabelTraceWriter,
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
        LabelPathDiagnosticCollector? labelTraceCollector,
        LabelPathDiagnosticRegistrationToken? labelTraceRegistration,
        LabelTraceWriter? labelTraceWriter,
        SampleAttributionSnapshot attribution)
    {
        Context = context;
        Style = context.Style;
        _httpClient = httpClient;
        _reader = reader;
        _source = source;
        RuntimeBinding = binding;
        _diagnosticSink = diagnosticSink;
        _labelTraceCollector = labelTraceCollector;
        _labelTraceRegistration = labelTraceRegistration;
        _labelTraceWriter = labelTraceWriter;
        Attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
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
    internal LabelPathDiagnosticCollector? LabelTraceCollectorForTesting => _labelTraceCollector;
    internal bool LabelTraceFilterActiveForTesting => _labelTraceCollector?.HasLayerFilter == true;
    internal IReadOnlyList<string> LabelTraceLayerIdsForTesting =>
        _labelTraceCollector?.LayerFilterIds ?? Array.Empty<string>();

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
        LabelPathDiagnosticCollector? labelTraceCollector = null;
        LabelPathDiagnosticRegistrationToken? labelTraceRegistration = null;
        LabelTraceWriter? labelTraceWriter = null;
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
            var context = StyleDocumentContext.Load(bytes, baseLocation);
            ValidateStyle(context, options.SourceId);
            SampleAttributionManifest.ValidateStyleBinding(manifest, options, context, bytes);

            reader = FileRandomAccessReader.Open(options.PmTilesPath);
            await SampleAttributionManifest.ValidatePmTilesBindingAsync(
                    manifest,
                    reader,
                    cancellationToken)
                .ConfigureAwait(false);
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
            if (options.LabelTracePath is { } tracePath)
            {
                labelTraceCollector = new LabelPathDiagnosticCollector(
                    LabelPathDiagnosticFilter.Create(options.LabelTraceLayerIds));
                if (!LabelPathDiagnosticRegistry.TryAttach(
                        diagnosticSink,
                        labelTraceCollector,
                        out labelTraceRegistration))
                {
                    throw new InvalidOperationException("The label trace sink is already registered.");
                }

                labelTraceWriter = new LabelTraceWriter(labelTraceCollector, tracePath);
            }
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
                labelTraceCollector,
                labelTraceRegistration,
                labelTraceWriter,
                manifest.Snapshot);
        }
        catch
        {
            // The sink is a composition-owned resource even when registration
            // or writer startup fails halfway through. Retire it before
            // detaching the collector so no late callback can observe a
            // partially composed owner.
            diagnosticSink?.Retire();
            LabelPathDiagnosticRegistry.Detach(labelTraceRegistration);
            labelTraceCollector?.Retire();
            if (labelTraceWriter is not null)
            {
                await labelTraceWriter.DisposeAsync().ConfigureAwait(false);
            }

            await DisposePartialAsync(source, reader, client).ConfigureAwait(false);
            throw;
        }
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

    internal void Commit(
        ISampleMapCommitTarget target,
        SampleOptions options) =>
        CommitCore(target, options, Attribution, _source, RuntimeBinding);

    /// <summary>
    /// Applies composed camera and resource state in the one production order
    /// used by both the real owner and hermetic composition tests.
    /// </summary>
    internal static void CommitCore(
        ISampleMapCommitTarget target,
        SampleOptions options,
        SampleAttributionSnapshot attribution,
        IMvtTileSource? source,
        StyleRuntimeBinding? runtimeBinding)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(attribution);
        ValidateCommitOptions(options);

        target.SetAttribution(attribution);
        target.SetCenter(new LngLat(options.Longitude, options.Latitude));
        target.SetZoom(options.Zoom);
        target.SetSource(source);
        target.SetRuntimeBinding(runtimeBinding);
        target.SetTileVisibilityDiagnosticsEnabled(true);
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

    void ISampleComposedResources.Commit(
        ISampleMapCommitTarget target,
        SampleOptions options) => Commit(target, options);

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
                _labelTraceRegistration,
                _labelTraceCollector,
                _labelTraceWriter,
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
            LabelPathDiagnosticRegistry.Detach(capture.LabelTraceRegistration);
            capture.LabelTraceCollector?.Retire();
            ObserveDisposeOrder("collector-retire");
            if (capture.LabelTraceWriter is not null)
            {
                await capture.LabelTraceWriter.DisposeAsync().ConfigureAwait(false);
                ObserveDisposeOrder("writer-dispose");
            }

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
