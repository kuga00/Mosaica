using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Style.Http;

internal sealed class TileJsonLoader : IAsyncDisposable
{
    private static readonly AsyncLocal<LoadOperation?> CurrentOperation = new();
    private readonly object _gate = new();
    private readonly ITileJsonTransport _transport;
    private readonly TileJsonLoaderOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Guid _instanceNonce;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LoaderState _state;
    private ulong _loadSequence;
    private readonly HashSet<LoadOperation> _activeLoads = [];
    private TaskCompletionSource? _activeDrained;
    private readonly TileJsonLoaderTestHooks? _testHooks;

    public TileJsonLoader(TileJsonLoaderOptions? options = null)
        : this(new HttpTileJsonTransport(), options, Guid.NewGuid(), 0)
    {
    }

    internal TileJsonLoader(
        ITileJsonTransport transport,
        TileJsonLoaderOptions? options = null,
        Guid? instanceNonce = null,
        ulong initialSequence = 0,
        TileJsonLoaderTestHooks? testHooks = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? TileJsonLoaderOptions.Default;
        _instanceNonce = instanceNonce ?? Guid.NewGuid();
        if (_instanceNonce == Guid.Empty)
            throw new ArgumentException("The loader nonce must not be empty.", nameof(instanceNonce));
        _loadSequence = initialSequence;
        _testHooks = testHooks;
    }

    public ValueTask<TileJsonDocument> LoadAsync(
        Uri requestUri,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state != LoaderState.Active)
                throw new ObjectDisposedException(nameof(TileJsonLoader));
        }

        ArgumentNullException.ThrowIfNull(requestUri);
        ValidateHttpsUri(requestUri, nameof(requestUri));
        cancellationToken.ThrowIfCancellationRequested();

        LoadOperation operation;
        lock (_gate)
        {
            if (_state != LoaderState.Active)
                throw new ObjectDisposedException(nameof(TileJsonLoader));
            if (_loadSequence == ulong.MaxValue)
                throw new InvalidOperationException("The TileJSON load sequence is exhausted.");
            var sequence = checked(++_loadSequence);
            operation = new LoadOperation(sequence);
            _activeLoads.Add(operation);
        }

        return new ValueTask<TileJsonDocument>(RunAcceptedLoadAsync(requestUri, operation, cancellationToken));
    }

    public ValueTask DisposeAsync()
    {
        Task completion;
        Task drained;
        var first = false;
        var reentrant = false;
        List<LoadOperation> disposeOperations = [];
        lock (_gate)
        {
            completion = _disposeCompletion.Task;
            reentrant = CurrentOperation.Value is { } current && _activeLoads.Contains(current);
            if (_state == LoaderState.Active)
            {
                _state = LoaderState.Disposing;
                first = true;
                foreach (var operation in _activeLoads)
                {
                    if (operation.TrySetTerminal(TileJsonLoadTerminalKind.Dispose))
                        disposeOperations.Add(operation);
                }
                if (_activeLoads.Count == 0)
                {
                    drained = Task.CompletedTask;
                }
                else
                {
                    _activeDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    drained = _activeDrained.Task;
                }
            }
            else
            {
                drained = Task.CompletedTask;
            }
        }

        foreach (var operation in disposeOperations)
            _testHooks?.AfterTerminal?.Invoke(TileJsonLoadTerminalKind.Dispose);
        if (first)
            _ = DisposeCoreAsync(drained);
        return reentrant ? ValueTask.CompletedTask : new ValueTask(completion);
    }

    private async Task<TileJsonDocument> RunAcceptedLoadAsync(
        Uri requestUri,
        LoadOperation operation,
        CancellationToken callerToken)
    {
        var previousOperation = CurrentOperation.Value;
        CurrentOperation.Value = operation;
        using var deadline = new CancellationTokenSource(_options.RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken,
            deadline.Token,
            _lifetime.Token);
        using var callerRegistration = callerToken.Register(() =>
            TrySetTerminal(operation, TileJsonLoadTerminalKind.Caller));
        using var deadlineRegistration = deadline.Token.Register(() =>
            TrySetTerminal(operation, TileJsonLoadTerminalKind.Deadline));

        try
        {
            try
            {
                var result = await LoadCoreAsync(requestUri, operation.Sequence, linked.Token).ConfigureAwait(false);
                TrySetTerminal(operation, TileJsonLoadTerminalKind.Success, result: result);
            }
            catch (OperationCanceledException exception)
            {
                if (operation.TerminalKind == TileJsonLoadTerminalKind.None)
                {
                    var kind = callerToken.IsCancellationRequested
                        ? TileJsonLoadTerminalKind.Caller
                        : _lifetime.IsCancellationRequested
                            ? TileJsonLoadTerminalKind.Dispose
                            : deadline.IsCancellationRequested
                                ? TileJsonLoadTerminalKind.Deadline
                                : TileJsonLoadTerminalKind.TransportFault;
                    TrySetTerminal(operation, kind, exception: exception);
                }
            }
            catch (HttpRequestException exception)
            {
                TrySetTerminal(operation, TileJsonLoadTerminalKind.HttpFault, exception: exception);
            }
            catch (InvalidDataException exception)
            {
                TrySetTerminal(operation, TileJsonLoadTerminalKind.ParseFault, exception: exception);
            }
            catch (Exception exception)
            {
                TrySetTerminal(operation, TileJsonLoadTerminalKind.TransportFault, exception: exception);
            }
        }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                _activeLoads.Remove(operation);
                if (_state == LoaderState.Disposing && _activeLoads.Count == 0)
                {
                    drained = _activeDrained;
                    _activeDrained = null;
                }
            }

            drained?.TrySetResult();
            CurrentOperation.Value = previousOperation;
        }

        return operation.GetResult(callerToken);
    }

    private void TrySetTerminal(
        LoadOperation operation,
        TileJsonLoadTerminalKind kind,
        TileJsonDocument? result = null,
        Exception? exception = null)
    {
        _testHooks?.BeforeTerminal?.Invoke(kind);
        if (operation.TrySetTerminal(kind, result, exception))
            _testHooks?.AfterTerminal?.Invoke(kind);
    }

    private async Task<TileJsonDocument> LoadCoreAsync(
        Uri requestUri,
        ulong sequence,
        CancellationToken cancellationToken)
    {
        var current = requestUri;
        var visited = new HashSet<string>(StringComparer.Ordinal) { requestUri.OriginalString };
        var redirects = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var response = await _transport.SendAsync(current, cancellationToken).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                if (response.Location is null)
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON redirect omitted Location.");
                if (redirects == _options.MaxRedirects)
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON redirect limit was exceeded.");

                Uri next;
                try
                {
                    next = response.Location.IsAbsoluteUri
                        ? response.Location
                        : new Uri(current, response.Location);
                }
                catch (UriFormatException exception)
                {
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON redirect Location is invalid.", exception);
                }

                ValidateRedirectUri(next);
                if (!visited.Add(next.OriginalString))
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON redirect chain contains a loop.");
                redirects++;
                current = next;
                continue;
            }

            if (response.StatusCode is < 200 or > 299)
                throw new HttpRequestException($"The TileJSON request returned HTTP {response.StatusCode}.",
                    null, (HttpStatusCode)response.StatusCode);
            if (response.ContentLength is < 0 || response.ContentLength > _options.MaxResponseBytes)
                throw ResourceLoadExceptionInfo.Mark(
                    new InvalidDataException("InvalidValue: TileJSON response exceeds the configured byte limit."),
                    ResourceLoadIssue.Unspecified);

            var bytes = await ReadBoundedAsync(response.Content, cancellationToken).ConfigureAwait(false);
            var finalUri = response.FinalUri;
            ValidateRedirectUri(finalUri);
            var parsed = Parse(bytes, cancellationToken);
            var identity = BuildContentIdentity(finalUri, response.Validator, bytes, sequence);
            return new TileJsonDocument(
                requestUri,
                finalUri,
                identity,
                parsed.Tiles,
                parsed.MinZoom,
                parsed.MaxZoom,
                parsed.Bounds,
                parsed.Scheme,
                parsed.Attribution,
                parsed.ProfileId,
                parsed.NotRequired);
        }
    }

    private async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream(Math.Min(_options.MaxResponseBytes, 81_920));
        var buffer = new byte[Math.Min(_options.MaxResponseBytes + 1, 81_920)];
        var total = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return output.ToArray();
            total = checked(total + count);
            if (total > _options.MaxResponseBytes)
                throw ResourceLoadExceptionInfo.Mark(
                    new InvalidDataException("InvalidValue: TileJSON response exceeds the configured byte limit."),
                    ResourceLoadIssue.Unspecified);
            output.Write(buffer, 0, count);
        }
    }

    private ParsedTileJson Parse(byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = _options.MaxDepth,
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Invalid("TileJSON must be an object");

            ValidateTree(root, cancellationToken);
            var values = ReadObject(root, "$", allowUnknown: true);
            var tiles = ReadTiles(values);
            var minZoom = ReadZoom(values, "minzoom");
            var maxZoom = ReadZoom(values, "maxzoom");
            if (minZoom.HasValue && maxZoom.HasValue && minZoom.Value > maxZoom.Value)
                throw Invalid("minzoom must not exceed maxzoom");
            var bounds = ReadBounds(values);
            var scheme = ReadScheme(values);
            var attribution = ReadOptionalText(values, "attribution", allowNull: true);
            var (profile, notRequired) = ReadMosaica(values);
            if (notRequired && (attribution is not null || profile is not null))
                throw Invalid("isAttributionNotRequired cannot coexist with attribution or attributionProfileId");
            cancellationToken.ThrowIfCancellationRequested();
            return new ParsedTileJson(tiles, minZoom, maxZoom, bounds, scheme, attribution, profile, notRequired);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("InvalidValue: TileJSON is not valid bounded JSON.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("InvalidValue: TileJSON is not strict UTF-8 JSON.", exception);
        }
    }

    private void ValidateTree(JsonElement element, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                ValidateString(element.GetString()!, "JSON string");
                break;
            case JsonValueKind.Object:
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    ValidateString(property.Name, "JSON property name");
                    if (!names.Add(property.Name))
                        throw Duplicate(property.Name);
                    ValidateTree(property.Value, cancellationToken);
                }
                break;
            }
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    ValidateTree(item, cancellationToken);
                break;
        }
    }

    private Dictionary<string, JsonElement> ReadObject(JsonElement element, string path, bool allowUnknown)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            result.Add(property.Name, property.Value);
        return result;
    }

    private IReadOnlyList<string> ReadTiles(Dictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("tiles", out var element))
            return Array.Empty<string>();
        if (element.ValueKind != JsonValueKind.Array)
            throw Invalid("tiles must be an array");
        var result = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid("tiles entries must be strings");
            var value = item.GetString()!;
            if (string.IsNullOrWhiteSpace(value) || value != value.Trim())
                throw Invalid("tiles entries must be non-blank with no edge whitespace");
            result.Add(value);
        }
        return result.AsReadOnly();
    }

    private static int? ReadZoom(Dictionary<string, JsonElement> values, string name)
    {
        if (!values.TryGetValue(name, out var element))
            return null;
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var value)
            || value is < 0 or > TileId.MaxZoomLevel)
            throw Invalid($"{name} must be an integer in [0, {TileId.MaxZoomLevel}]");
        return value;
    }

    private static GeoBounds? ReadBounds(Dictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("bounds", out var element))
            return null;
        if (element.ValueKind != JsonValueKind.Array)
            throw Invalid("bounds must be an array");
        var items = element.EnumerateArray().ToArray();
        if (items.Length != 4 || items.Any(item => item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out _)))
            throw Invalid("bounds must contain four numbers");
        try
        {
            return new GeoBounds(
                items[0].GetDouble(), items[1].GetDouble(), items[2].GetDouble(), items[3].GetDouble());
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("InvalidValue: bounds is invalid.", exception);
        }
    }

    private static string ReadScheme(Dictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("scheme", out var element))
            return "xyz";
        var scheme = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (scheme == "tms")
            throw ResourceLoadExceptionInfo.Mark(Invalid("scheme must be exactly 'xyz'"), ResourceLoadIssue.Unspecified);
        if (scheme != "xyz")
            throw Invalid("scheme must be exactly 'xyz'");
        return "xyz";
    }

    private string? ReadOptionalText(
        Dictionary<string, JsonElement> values,
        string name,
        bool allowNull)
    {
        if (!values.TryGetValue(name, out var element))
            return null;
        if (element.ValueKind == JsonValueKind.Null && allowNull)
            return null;
        if (element.ValueKind != JsonValueKind.String)
            throw Invalid($"{name} must be a string");
        var value = element.GetString()!;
        ValidateString(value, name);
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim())
            throw Invalid($"{name} must be non-blank with no edge whitespace");
        return value;
    }

    private (string? Profile, bool NotRequired) ReadMosaica(Dictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("mosaica", out var element))
            return (null, false);
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid("mosaica must be a non-null object");
        var extension = ReadObject(element, "$.mosaica", allowUnknown: false);
        foreach (var name in extension.Keys)
        {
            if (name is not ("attributionProfileId" or "isAttributionNotRequired"))
                throw ResourceLoadExceptionInfo.Mark(
                    new InvalidDataException($"Unsupported: mosaica property '{name}' is unsupported."),
                    ResourceLoadIssue.Unspecified);
        }

        var profile = ReadOptionalText(extension, "attributionProfileId", allowNull: false);
        if (profile is not null && !string.Equals(profile, "openstreetmap", StringComparison.Ordinal))
            throw Invalid("attributionProfileId must be exactly 'openstreetmap'");
        var notRequired = false;
        if (extension.TryGetValue("isAttributionNotRequired", out var notRequiredElement))
        {
            if (notRequiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("isAttributionNotRequired must be a JSON boolean");
            notRequired = notRequiredElement.GetBoolean();
        }
        return (profile, notRequired);
    }

    private void ValidateString(string value, string description)
    {
        if (value.Length > _options.MaxStringLength)
            throw ResourceLoadExceptionInfo.Mark(Invalid($"{description} exceeds the configured string limit"),
                ResourceLoadIssue.Unspecified);
    }

    private string BuildContentIdentity(Uri finalUri, string? validator, byte[] bytes, ulong sequence)
    {
        var bodyHash = Convert.ToHexString(SHA256.HashData(bytes));
        var material = string.Concat(
            finalUri.OriginalString, "\n", validator ?? string.Empty, "\n", bodyHash, "\n",
            _instanceNonce.ToString("N"), ":", sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private async Task DisposeCoreAsync(Task drained)
    {
        Exception? failure = null;
        try
        {
            try
            {
                _lifetime.Cancel(throwOnFirstException: false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            try
            {
                await drained.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = Combine(failure, exception);
            }

            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = Combine(failure, exception);
            }
        }
        finally
        {
            _lifetime.Dispose();
            lock (_gate) { _state = LoaderState.Disposed; }
            if (failure is null)
                _disposeCompletion.TrySetResult();
            else
                _disposeCompletion.TrySetException(failure);
        }
    }

    private static Exception Combine(Exception? first, Exception second) =>
        first is null ? second : new AggregateException(first, second);

    private static bool IsRedirect(int statusCode) =>
        statusCode is (int)HttpStatusCode.MovedPermanently
            or (int)HttpStatusCode.Found
            or (int)HttpStatusCode.SeeOther
            or (int)HttpStatusCode.TemporaryRedirect
            or (int)HttpStatusCode.PermanentRedirect;

    private static void ValidateHttpsUri(Uri uri, string parameterName)
    {
        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("The URI must be absolute HTTPS without a fragment.", parameterName);
    }

    private static void ValidateRedirectUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON redirect URI must be absolute HTTPS without a fragment.");
    }

    private static InvalidDataException Invalid(string message) =>
        new($"InvalidValue: {message}.");

    private static InvalidDataException Duplicate(string path) =>
        new($"DuplicateProperty: '{path}' is duplicated.");

    private enum LoaderState { Active, Disposing, Disposed }

    private sealed class LoadOperation(ulong sequence)
    {
        private int _terminalKind;
        private TileJsonDocument? _result;
        private ExceptionDispatchInfo? _exception;

        internal ulong Sequence { get; } = sequence;
        internal TileJsonLoadTerminalKind TerminalKind =>
            (TileJsonLoadTerminalKind)Volatile.Read(ref _terminalKind);

        internal bool TrySetTerminal(
            TileJsonLoadTerminalKind kind,
            TileJsonDocument? result = null,
            Exception? exception = null)
        {
            if (Interlocked.CompareExchange(ref _terminalKind, (int)kind, 0) != 0)
                return false;
            _result = result;
            _exception = exception is null ? null : ExceptionDispatchInfo.Capture(exception);
            return true;
        }

        internal TileJsonDocument GetResult(CancellationToken callerToken)
        {
            switch (TerminalKind)
            {
                case TileJsonLoadTerminalKind.Success:
                    return _result ?? throw new InvalidOperationException("A successful TileJSON load has no result.");
                case TileJsonLoadTerminalKind.Caller:
                    throw new OperationCanceledException("The TileJSON load was canceled by the caller.", null, callerToken);
                case TileJsonLoadTerminalKind.Deadline:
                    throw new TimeoutException("The TileJSON load timed out.", _exception?.SourceException);
                case TileJsonLoadTerminalKind.Dispose:
                    throw new ObjectDisposedException(nameof(TileJsonLoader), "The TileJSON loader was disposed during the load.");
                case TileJsonLoadTerminalKind.HttpFault:
                case TileJsonLoadTerminalKind.ParseFault:
                case TileJsonLoadTerminalKind.TransportFault:
                    _exception?.Throw();
                    throw new InvalidOperationException("A faulted TileJSON load has no exception.");
                default:
                    throw new InvalidOperationException("The TileJSON load did not reserve a terminal result.");
            }
        }
    }

    private sealed record ParsedTileJson(
        IReadOnlyList<string> Tiles,
        int? MinZoom,
        int? MaxZoom,
        GeoBounds? Bounds,
        string Scheme,
        string? Attribution,
        string? ProfileId,
        bool NotRequired);
}

internal enum TileJsonLoadTerminalKind
{
    None,
    Success,
    HttpFault,
    ParseFault,
    TransportFault,
    Caller,
    Deadline,
    Dispose,
}

internal sealed class TileJsonLoaderTestHooks
{
    internal Action<TileJsonLoadTerminalKind>? BeforeTerminal { get; init; }
    internal Action<TileJsonLoadTerminalKind>? AfterTerminal { get; init; }
}
