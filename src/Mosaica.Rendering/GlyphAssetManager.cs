using System.Runtime.CompilerServices;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal sealed class GlyphAssetManagerOptions
{
    internal const int DefaultMaxPendingFlights = 64;
    internal const int DefaultMaxReadyEntries = 512;
    internal const long DefaultMaxReadyBitmapBytes = 128L * 1024 * 1024;
    internal const int DefaultMaxFailureStates = 128;
    internal const int DefaultMaxSuppressedKeys = 256;

    internal int MaxPendingFlights { get; init; } = DefaultMaxPendingFlights;
    internal int MaxReadyEntries { get; init; } = DefaultMaxReadyEntries;
    internal long MaxReadyBitmapBytes { get; init; } = DefaultMaxReadyBitmapBytes;
    internal int MaxFailureStates { get; init; } = DefaultMaxFailureStates;
    internal int MaxSuppressedKeys { get; init; } = DefaultMaxSuppressedKeys;
    internal ulong InitialFailureGeneration { get; init; }
    internal GlyphPbfDecoderOptions DecoderOptions { get; init; } = GlyphPbfDecoderOptions.Default;
    internal Action? BeforeFlightStart { get; init; }
    internal AssetDemandDiagnostics? DemandDiagnostics { get; init; }

    internal static GlyphAssetManagerOptions Create(
        ulong initialFailureGeneration = 0,
        int maxPendingFlights = DefaultMaxPendingFlights,
        int maxReadyEntries = DefaultMaxReadyEntries,
        int maxFailureStates = DefaultMaxFailureStates,
        int maxSuppressedKeys = DefaultMaxSuppressedKeys,
        GlyphPbfDecoderOptions? decoderOptions = null,
        Action? beforeFlightStart = null,
        AssetDemandDiagnostics? demandDiagnostics = null,
        long maxReadyBitmapBytes = DefaultMaxReadyBitmapBytes)
    {
        if (initialFailureGeneration == ulong.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(initialFailureGeneration));
        }

        Positive(maxPendingFlights, nameof(maxPendingFlights));
        Positive(maxReadyEntries, nameof(maxReadyEntries));
        Positive(maxReadyBitmapBytes, nameof(maxReadyBitmapBytes));
        Positive(maxFailureStates, nameof(maxFailureStates));
        Positive(maxSuppressedKeys, nameof(maxSuppressedKeys));
        return new GlyphAssetManagerOptions
        {
            InitialFailureGeneration = initialFailureGeneration,
            MaxPendingFlights = maxPendingFlights,
            MaxReadyEntries = maxReadyEntries,
            MaxReadyBitmapBytes = maxReadyBitmapBytes,
            MaxFailureStates = maxFailureStates,
            MaxSuppressedKeys = maxSuppressedKeys,
            DecoderOptions = decoderOptions ?? GlyphPbfDecoderOptions.Default,
            BeforeFlightStart = beforeFlightStart,
            DemandDiagnostics = demandDiagnostics,
        };
    }

    private static void Positive(int value, string name)
    {
        if (value <= 0) throw new ArgumentOutOfRangeException(name, value, "The value must be positive.");
    }

    private static void Positive(long value, string name)
    {
        if (value <= 0) throw new ArgumentOutOfRangeException(name, value, "The value must be positive.");
    }
}

/// <summary>
/// Optional runtime adapter for failure-transition diagnostics.  The manager
/// invokes this only from the gate-external callback action captured at the
/// failure state transition, so identity/epoch de-duplication remains owned
/// by the manager state machine rather than by frame observation.
/// </summary>
internal interface IGlyphAssetFailureDiagnosticSink : IGlyphAssetDiagnosticSink
{
    void RecordState(
        GlyphAssetDiagnostic diagnostic,
        ulong failureEpoch,
        bool isNotFound);
}

internal sealed class GlyphAssetManager : IAsyncDisposable
{
    private static readonly AsyncLocal<GlyphAssetManager?> DispatcherContext = new();
    private readonly object _gate = new();
    private readonly StyleDocumentContext _context;
    private readonly IStyleAssetResolver _resolver;
    private readonly MapRetry? _retry;
    private readonly GlyphBitmapLayout _layout;
    private readonly Action _invalidate;
    private readonly IGlyphAssetDiagnosticSink _diagnosticSink;
    private readonly Action<GlyphAssetManagerControlEventEnvelope> _controlSink;
    private readonly GlyphAssetManagerOptions _options;
    private readonly GlyphPbfDecoder _decoder = new();
    private readonly AssetDemandDiagnostics? _demandDiagnostics;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<GlyphKey, Entry> _entries = new();
    private readonly LinkedList<GlyphKey> _readyLru = new();
    private readonly HashSet<GlyphKey> _suppressedSet = new();
    private readonly Queue<GlyphKey> _suppressedQueue = new();
    private readonly Queue<ControlWork> _controlQueue = new();
    private long _readyBitmapBytes;
    private readonly long _revision = Environment.TickCount64;
    private ulong _nextFailureEpoch;
    private ulong _controlSequence;
    private GlyphAssetManagerControlState _controlState;
    private bool _disposeRequested;
    private bool _controlDispatcherRunning;
    private GlyphCallbackFault? _assetCallbackFault;
    private GlyphCallbackFault? _disposeCallbackFault;
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _lifetimeDisposed;

    internal GlyphAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        GlyphBitmapLayout layout,
        Action invalidate,
        IGlyphAssetDiagnosticSink diagnosticSink,
        Action<GlyphAssetManagerControlEventEnvelope> controlSink,
        GlyphAssetManagerOptions? options = null,
        AssetDemandDiagnostics? demandDiagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _retry = (resolver as IRetrySource)?.Retry;
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _invalidate = invalidate ?? throw new ArgumentNullException(nameof(invalidate));
        _diagnosticSink = diagnosticSink ?? throw new ArgumentNullException(nameof(diagnosticSink));
        _controlSink = controlSink ?? throw new ArgumentNullException(nameof(controlSink));
        _options = options ?? GlyphAssetManagerOptions.Create();
        _demandDiagnostics = demandDiagnostics ?? _options.DemandDiagnostics;
        _nextFailureEpoch = _options.InitialFailureGeneration;
    }

    internal GlyphAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        GlyphBitmapLayout layout,
        Action invalidate,
        IGlyphAssetDiagnosticSink diagnosticSink,
        GlyphAssetManagerOptions? options = null)
        : this(context, resolver, layout, invalidate, diagnosticSink, _ => { }, options) { }

    internal GlyphAssetManagerControlState GetControlState()
    {
        GlyphAssetManagerControlState state;
        bool startDispatcher;
        lock (_gate)
        {
            state = _controlState;
            startDispatcher = MarkDispatcherStartLocked();
        }
        StartDispatcher(startDispatcher);
        return state;
    }

    /// <summary>
    /// Returns the configured number of Ready identities.  The value is an
    /// internal read-only seam so frame-level admission can use the manager's
    /// actual bound without copying the default (64) into another component.
    /// </summary>
    internal int ReadyCapacity => _options.MaxReadyEntries;

    /// <summary>Read-only test seam for the number of currently retained ready ranges.</summary>
    internal int ReadyCount
    {
        get { lock (_gate) return _entries.Values.Count(static entry => entry.State == EntryState.Ready); }
    }

    /// <summary>Read-only test seam for the checked aggregate decoded bitmap charge.</summary>
    internal long ReadyBitmapBytes
    {
        get { lock (_gate) return _readyBitmapBytes; }
    }

    /// <summary>Read-only test seam for the configured aggregate bitmap budget.</summary>
    internal long ReadyBitmapByteLimit => _options.MaxReadyBitmapBytes;

    internal bool CanReuseAfterJump
    {
        get
        {
            lock (_gate)
                return _controlState == GlyphAssetManagerControlState.Active
                    && _suppressedQueue.Count == 0
                    && _entries.Values.All(static entry => entry.State == EntryState.Ready
                        || (entry.State == EntryState.TerminalFailure && entry.IsNotFound));
        }
    }

    internal bool HasPendingWork
    {
        get { lock (_gate) return _entries.Values.Any(static entry => entry.State == EntryState.Pending); }
    }

    internal bool IsDemandResolved(IReadOnlyList<string> fontStack, int codePoint)
    {
        if (!TryCreateKey(fontStack, codePoint, out var key, out _)) return false;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed) return false;
            if (_entries.TryGetValue(key, out var entry))
            {
                return entry.State is EntryState.Ready or EntryState.TerminalFailure
                    || entry.State == EntryState.TransientFailure
                    && _controlState == GlyphAssetManagerControlState.EpochExhausted;
            }
            return _controlState == GlyphAssetManagerControlState.EpochExhausted;
        }
    }

    internal bool TryGetFailure(IReadOnlyList<string> fontStack, int codePoint, out GlyphFailureSnapshot failure,
        bool visible = false)
    {
        failure = null!;
        if (!TryCreateKey(fontStack, codePoint, out var key, out var identity)) return false;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed
                || !_entries.TryGetValue(key, out var entry)) return false;
            if (visible && entry.Retry is { } retry)
            {
                entry.Seen = true;
                if (retry.Due && entry.Flight is null && _controlState == GlyphAssetManagerControlState.Active
                    && CanReserve())
                {
                    var flight = CreatePending(key, identity, entry.FlightTcs);
                    _entries[key].Retry = flight.Demand = retry;
                    QueueFlight(flight);
                    return false;
                }
            }
            if (entry.State is EntryState.Pending or EntryState.Ready
                || entry.Failure is null || entry.RetryDisposition is null || entry.FailureEpoch is null) return false;
            failure = new GlyphFailureSnapshot(identity, entry.Failure, entry.RetryDisposition.Value, entry.FailureEpoch.Value, entry.IsNotFound);
            return true;
        }
    }

    // Run after visible bundle selection, including frames with no selected text.
    internal void FinishVisiblePass()
    {
        if (_retry is null) return;
        lock (_gate)
        {
            foreach (var (key, entry) in _entries)
            {
                if (entry.Retry is null) continue;
                if (!entry.Seen && entry.Flight is null && entry.State == EntryState.Pending && entry.Retry.Deferred)
                {
                    entry.Retry.CancelWait();
                    entry.FlightTcs?.TrySetResult(GlyphLoadResult.Canceled(entry.Identity));
                    _entries.Remove(key);
                }
                entry.Seen = false;
            }
        }
    }

    internal void TouchNotFound(PreparedGlyphRequest request, ulong epoch)
    {
        if (!TryCreateKey(request.FontStack, request.RepresentativeCodePoint, out var key, out _)) return;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.IsNotFound && entry.FailureEpoch == epoch)
                TouchReady(key, entry);
        }
    }

    internal GlyphCallbackFault? AssetCallbackFault
    {
        get { lock (_gate) return _assetCallbackFault; }
    }

    internal GlyphCallbackFault? DisposeCallbackFault
    {
        get { lock (_gate) return _disposeCallbackFault; }
    }

    internal Task DisposeCompletion => _disposeCompletion.Task;

    internal bool LifetimeDisposed
    {
        get { lock (_gate) return _lifetimeDisposed; }
    }

    // Do not pin the range or its bitmaps while the font worker is running.
    internal object? MissingGeneration(IReadOnlyList<string> stack, int codePoint) =>
        MissingGeneration(stack, codePoint, out _);

    internal object? MissingGeneration(IReadOnlyList<string> stack, int codePoint, out bool pending)
    {
        pending = false;
        if (!TryCreateKey(stack, codePoint, out var key, out _)) return null;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed) return null;
            if (!_entries.TryGetValue(key, out var entry) || entry.State == EntryState.Pending)
            {
                pending = _controlState == GlyphAssetManagerControlState.Active;
                return null;
            }
            return entry.IsNotFound || entry.State == EntryState.Ready &&
                entry.Range is { } range && !range.Glyphs.ContainsKey((uint)codePoint)
                ? entry.Generation : null;
        }
    }

    internal bool TryGetGlyph(IReadOnlyList<string> fontStack, int codePoint, out GlyphRecord glyph)
    {
        glyph = null!;
        if (!TryCreateKey(fontStack, codePoint, out var key, out _)) return false;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed) return false;
            if (!_entries.TryGetValue(key, out var entry) || entry.State != EntryState.Ready || entry.Range is null)
                return false;
            TouchReady(key, entry);
            return entry.Range.Glyphs.TryGetValue((uint)codePoint, out glyph!);
        }
    }

    internal TaskCreationOptions? GetPendingTaskCreationOptions(IReadOnlyList<string> fontStack, int codePoint)
    {
        TryCreateKey(fontStack, codePoint, out var key, out _);
        lock (_gate)
            return _entries.TryGetValue(key, out var entry) && entry.State == EntryState.Pending
                ? entry.Flight?.Task.CreationOptions
                : null;
    }

    internal GlyphEnsureResult EnsureRangeRequested(IReadOnlyList<string> fontStack, int codePoint)
    {
        if (!TryCreateKey(fontStack, codePoint, out var key, out var identity))
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        Flight? start = null;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed) return GlyphEnsureResult.Disposed;
            if (_entries.TryGetValue(key, out var existing))
            {
                TouchReady(key, existing);
                return GlyphEnsureResult.AlreadyTracked;
            }
            if (_controlState == GlyphAssetManagerControlState.EpochExhausted) return GlyphEnsureResult.EpochExhausted;

            if (!CanReserve())
            {
                return Suppress(key)
                    ? GlyphEnsureResult.SuppressedQueuedInternally
                    : GlyphEnsureResult.SuppressedRetryRequired;
            }

            start = CreatePending(key, identity);
        }

        QueueFlight(start);
        return GlyphEnsureResult.Accepted;
    }

    internal ValueTask<GlyphLoadResult> LoadRangeAsync(
        IReadOnlyList<string> fontStack,
        int codePoint,
        CancellationToken cancellationToken)
    {
        if (!TryCreateKey(fontStack, codePoint, out var key, out var identity))
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        Flight? flight = null;
        GlyphLoadResult? immediate = null;
        Task<GlyphLoadResult>? pendingTask = null;
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed)
                immediate = GlyphLoadResult.Disposed(identity);
            else if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.State == EntryState.Pending)
                {
                    pendingTask = entry.FlightTcs!.Task;
                }
                else
                {
                    TouchReady(key, entry);
                    immediate = EntryResult(key, entry, identity);
                }
            }
            else if (_controlState == GlyphAssetManagerControlState.EpochExhausted)
                immediate = GlyphLoadResult.EpochExhausted(identity);
            else if (!CanReserve())
                immediate = Suppress(key)
                    ? GlyphLoadResult.SuppressedQueued(identity)
                    : GlyphLoadResult.SuppressedRetry(identity);
            else
                flight = CreatePending(key, identity);
        }

        if (immediate is not null) return ValueTask.FromResult(immediate);
        if (flight is not null)
        {
            QueueFlight(flight);
            pendingTask = flight.Task;
        }
        return AwaitFlight(pendingTask!, cancellationToken);
    }

    internal void Invalidate(IReadOnlyList<string> fontStack, int codePoint)
    {
        if (!TryCreateKey(fontStack, codePoint, out var key, out _))
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        _demandDiagnostics?.RecordGlyphExplicitInvalidate();
        lock (_gate)
        {
            if (_controlState == GlyphAssetManagerControlState.Disposed) return;
            if (!_entries.TryGetValue(key, out var entry))
            {
                RemoveSuppressed(key);
                return;
            }
            if (entry.Flight is not null) return;
            entry.Retry?.CancelWait();
            entry.FlightTcs?.TrySetResult(GlyphLoadResult.Canceled(entry.Identity));
            RemoveEntry(key, entry);
        }
        _ = DrainSuppressedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        List<FlightCompletion>? completions = null;
        Task? eventDelivered = null;
        var first = false;
        var startDispatcher = false;
        lock (_gate)
        {
            if (!_disposeRequested)
            {
                first = true;
                _disposeRequested = true;
                _controlState = GlyphAssetManagerControlState.Disposed;
                _controlSequence++;
                var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                eventDelivered = delivered.Task;
                _controlQueue.Enqueue(ControlWork.ForEvent(new GlyphAssetManagerControlEventEnvelope(
                    GlyphAssetManagerControlEventKind.Disposed, _controlSequence, _revision), delivered));
                completions = new List<FlightCompletion>();
                foreach (var pair in _entries.ToArray())
                {
                    if (pair.Value.State == EntryState.Pending)
                        completions.AddRange(EndFlightLocked(pair.Key, pair.Value, GlyphLoadResult.Disposed(pair.Value.Identity), false));
                    else RemoveEntry(pair.Key, pair.Value);
                }
                _entries.Clear();
                if (_readyBitmapBytes != 0)
                    throw new InvalidOperationException("Glyph ready bitmap charge invariant was violated.");
                _suppressedQueue.Clear();
                _suppressedSet.Clear();
                startDispatcher = MarkDispatcherStartLocked();
            }
        }

        if (!first)
        {
            return;
        }

        try
        {
            try { _lifetime.Cancel(throwOnFirstException: false); }
            catch (Exception exception) { CaptureDisposeCallbackFault(exception); }
        }
        finally
        {
            foreach (var completion in completions!)
                completion.Source.TrySetResult(GlyphLoadResult.Disposed(completion.Identity));
            StartDispatcher(startDispatcher);
            try
            {
                if (!ReferenceEquals(DispatcherContext.Value, this))
                    await eventDelivered!.ConfigureAwait(false);
            }
            finally
            {
                _lifetime.Dispose();
                lock (_gate) _lifetimeDisposed = true;
                _disposeCompletion.TrySetResult();
            }
        }
    }

    private static async ValueTask<GlyphLoadResult> AwaitFlight(Task<GlyphLoadResult> task, CancellationToken cancellationToken)
    {
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    private async Task RunFlightAsync(Flight flight)
    {
        try
        {
            _options.BeforeFlightStart?.Invoke();
        }
        catch (Exception exception)
        {
            CaptureAssetCallbackFault(exception);
        }
        GlyphLoadResult? startDenied = null;
        lock (_gate)
        {
            if (_disposeRequested || _controlState != GlyphAssetManagerControlState.Active)
            {
                if (_entries.Remove(flight.Key, out var retired))
                {
                    retired.ReadyReservation = false;
                    retired.FailureReservation = false;
                    retired.Flight = null;
                    retired.FlightTcs = null;
                }
                startDenied = _controlState == GlyphAssetManagerControlState.Disposed
                    ? GlyphLoadResult.Disposed(flight.Identity)
                    : GlyphLoadResult.EpochExhausted(flight.Identity);
            }
        }
        if (startDenied is not null)
        {
            flight.Source.TrySetResult(startDenied);
            return;
        }
        StyleAssetResult? result = null;
        using var attempt = _retry is null ? null : new MapRetry.Attempt();
        Exception? error = null;
        try
        {
            var request = _context.CreateGlyphAssetBindingRequest(flight.Identity.FontStack, flight.Identity.Range);
            _demandDiagnostics?.RecordGlyphResolverFlightStart();
            result = flight.Demand is null
                ? await _resolver.ResolveAsync(request, _lifetime.Token).ConfigureAwait(false)
                : await flight.Demand.Fetch(attempt!, _lifetime.Token,
                    token => _resolver.ResolveAsync(request, token).AsTask()).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            error = exception;
        }
        catch (Exception exception)
        {
            error = exception;
        }

        List<Action> actions;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Key, out var entry) || !ReferenceEquals(entry.Flight, flight)) return;
            if (attempt?.Deferred is not null)
            {
                entry.Flight = null;
                entry.FailureReservation = false;
                entry.ReadyReservation = false;
                (entry.Retry ??= new(_retry!)).Schedule(attempt, _lifetime.Token, _invalidate);
                actions = [];
            }
            else
            {
                var final = Normalize(flight, result, error, out var diagnostic);
                if (attempt is not null && final.RetryDisposition == StyleAssetRetryDisposition.Transient)
                    (entry.Retry ??= new(_retry!)).Schedule(attempt, _lifetime.Token, _invalidate);
                else entry.Retry = null;
                actions = CompleteLocked(flight.Key, entry, final, diagnostic);
            }
        }

        foreach (var action in actions)
        {
            try { action(); }
            catch (Exception exception) { CaptureAssetCallbackFault(exception); }
        }
        EnsureDispatcherStarted();
        _ = DrainSuppressedAsync();
    }

    private void QueueFlight(Flight flight) => _ = Task.Run(() => RunFlightAsync(flight));

    private GlyphLoadResult Normalize(Flight flight, StyleAssetResult? result, Exception? error, out GlyphAssetDiagnostic? diagnostic)
    {
        diagnostic = null;
        if (error is OperationCanceledException)
        {
            lock (_gate)
            {
                return _disposeRequested || _controlState == GlyphAssetManagerControlState.Disposed
                    ? GlyphLoadResult.Disposed(flight.Identity)
                    : GlyphLoadResult.Canceled(flight.Identity);
            }
        }

        if (error is not null)
        {
            return FailureResult(flight, error, StyleAssetRetryDisposition.Terminal, out diagnostic);
        }
        if (result is null)
        {
            return FailureResult(flight, new InvalidOperationException("resolver returned null"), StyleAssetRetryDisposition.Terminal, out diagnostic);
        }
        switch (result)
        {
            case StyleAssetResult.NotFound:
                return FailureResult(flight, new InvalidOperationException("glyph asset not found"), StyleAssetRetryDisposition.Terminal, out diagnostic, true);
            case StyleAssetResult.Failure failure:
                return FailureResult(flight, failure.Reason, failure.RetryDisposition, out diagnostic);
            case StyleAssetResult.Found found:
                try
                {
                    _demandDiagnostics?.RecordGlyphPbfDecodeStart();
                    var range = _decoder.Decode(found.Bytes, flight.Identity.Range, _layout, _options.DecoderOptions);
                    if (ComputeReadyBitmapCharge(range) > _options.MaxReadyBitmapBytes)
                    {
                        return FailureResult(
                            flight,
                            new InvalidOperationException("glyph range decoded bitmap bytes exceed the manager ready budget"),
                            StyleAssetRetryDisposition.Terminal,
                            out diagnostic);
                    }
                    return GlyphLoadResult.Ready(flight.Identity, range);
                }
                catch (Exception exception) when (exception is GlyphPbfDecodeException or OverflowException or ArgumentException)
                {
                    return FailureResult(flight, exception, StyleAssetRetryDisposition.Terminal, out diagnostic);
                }
            default:
                return FailureResult(flight, new InvalidOperationException("resolver returned an unsupported result"), StyleAssetRetryDisposition.Terminal, out diagnostic);
        }
    }

    private GlyphLoadResult FailureResult(
        Flight flight,
        Exception exception,
        StyleAssetRetryDisposition disposition,
        out GlyphAssetDiagnostic? diagnostic,
        bool notFound = false)
    {
        var message = SnapshotMessage(exception);
        var info = new FailureInfo(message, exception is OperationCanceledException ? null : exception);
        lock (_gate)
        {
            if (_nextFailureEpoch == ulong.MaxValue)
            {
                TransitionEpochExhaustedLocked();
                diagnostic = null;
                return GlyphLoadResult.EpochExhausted(flight.Identity);
            }
            var epoch = checked(++_nextFailureEpoch);
            var styleDiagnostic = new StyleDiagnostic(
                StyleErrorCode.InvalidValue, "glyphs", message, RecoveryScope.Feature, DiagnosticDisposition.SkipLabel);
            diagnostic = new GlyphAssetDiagnostic(styleDiagnostic, flight.Identity, info, disposition);
            if (epoch == ulong.MaxValue) TransitionEpochExhaustedLocked();
            return notFound
                ? GlyphLoadResult.NotFound(flight.Identity, epoch)
                : GlyphLoadResult.Failed(flight.Identity, info, disposition, epoch);
        }
    }

    private GlyphLoadResult FailureResult(
        Flight flight,
        FailureInfo info,
        StyleAssetRetryDisposition disposition,
        out GlyphAssetDiagnostic? diagnostic,
        bool notFound = false)
    {
        lock (_gate)
        {
            if (_nextFailureEpoch == ulong.MaxValue)
            {
                TransitionEpochExhaustedLocked();
                diagnostic = null;
                return GlyphLoadResult.EpochExhausted(flight.Identity);
            }
            var epoch = checked(++_nextFailureEpoch);
            var styleDiagnostic = new StyleDiagnostic(
                StyleErrorCode.InvalidValue, "glyphs", info.Message, RecoveryScope.Feature, DiagnosticDisposition.SkipLabel);
            diagnostic = new GlyphAssetDiagnostic(styleDiagnostic, flight.Identity, info, disposition);
            if (epoch == ulong.MaxValue) TransitionEpochExhaustedLocked();
            return notFound
                ? GlyphLoadResult.NotFound(flight.Identity, epoch)
                : GlyphLoadResult.Failed(flight.Identity, info, disposition, epoch);
        }
    }

    private static string SnapshotMessage(Exception exception)
    {
        string? snapshot = null;
        try { snapshot = exception.Message; } catch { }
        return snapshot is not null
            && snapshot.Length > 0
            && !string.IsNullOrWhiteSpace(snapshot)
            && snapshot == snapshot.Trim()
            ? snapshot
            : "resolver exception";
    }

    private List<Action> CompleteLocked(GlyphKey key, Entry entry, GlyphLoadResult result, GlyphAssetDiagnostic? diagnostic)
    {
        var actions = new List<Action>();
        if (result.Kind == GlyphLoadResultKind.Ready && result.Range is not null)
        {
            var charge = ComputeReadyBitmapCharge(result.Range);
            EvictReadyForPublishLocked(charge);
            entry.State = EntryState.Ready;
            entry.Range = result.Range;
            entry.Flight = null;
            entry.ReadyNode = _readyLru.AddLast(key);
            entry.ReadyBitmapCharge = charge;
            entry.ReadyReservation = false;
            entry.FailureReservation = false;
            _readyBitmapBytes = checked(_readyBitmapBytes + charge);
            _demandDiagnostics?.RecordGlyphReadyPublish();
            actions.Add(_invalidate);
        }
        else if (result.Kind is GlyphLoadResultKind.NotFound or GlyphLoadResultKind.Failure)
        {
            if (result.Kind == GlyphLoadResultKind.NotFound)
            {
                EvictReadyForPublishLocked(0);
                entry.ReadyNode = _readyLru.AddLast(key);
            }
            entry.State = result.Kind == GlyphLoadResultKind.NotFound
                || result.RetryDisposition == StyleAssetRetryDisposition.Terminal
                    ? EntryState.TerminalFailure
                    : EntryState.TransientFailure;
            entry.Failure = result.Failure ?? diagnostic?.Failure;
            entry.FailureEpoch = result.FailureEpoch;
            entry.RetryDisposition = result.RetryDisposition ?? diagnostic?.RetryDisposition;
            entry.IsNotFound = result.Kind == GlyphLoadResultKind.NotFound;
            entry.Flight = null;
            entry.ReadyReservation = false;
            entry.FailureReservation = false;
            _demandDiagnostics?.RecordGlyphFailurePublish(
                result.RetryDisposition ?? diagnostic?.RetryDisposition ?? StyleAssetRetryDisposition.Terminal,
                result.Kind == GlyphLoadResultKind.NotFound);
            if (diagnostic is not null)
            {
                var failureEpoch = result.FailureEpoch;
                var isNotFound = result.Kind == GlyphLoadResultKind.NotFound;
                actions.Add(() => RecordFailureDiagnostic(diagnostic, failureEpoch, isNotFound));
            }
            actions.Add(_invalidate);
        }
        else
        {
            RemoveEntry(key, entry);
        }
        var tcs = entry.FlightTcs;
        entry.FlightTcs = null;
        if (tcs is not null) actions.Add(() => tcs.TrySetResult(result));
        return actions;
    }

    private void RecordFailureDiagnostic(
        GlyphAssetDiagnostic diagnostic,
        ulong? failureEpoch,
        bool isNotFound)
    {
        if (failureEpoch is { } epoch
            && _diagnosticSink is IGlyphAssetFailureDiagnosticSink failureSink)
        {
            failureSink.RecordState(diagnostic, epoch, isNotFound);
            return;
        }

        _diagnosticSink.RecordState(diagnostic);
    }

    private List<FlightCompletion> EndFlightLocked(GlyphKey key, Entry entry, GlyphLoadResult result, bool remove)
    {
        var list = new List<FlightCompletion>();
        if (entry.FlightTcs is not null) list.Add(new FlightCompletion(entry.FlightTcs, entry.Identity));
        entry.FlightTcs = null;
        entry.Flight = null;
        entry.ReadyReservation = false;
        entry.FailureReservation = false;
        if (remove) RemoveEntry(key, entry);
        return list;
    }

    private Flight CreatePending(GlyphKey key, AssetRequestIdentity identity, TaskCompletionSource<GlyphLoadResult>? previous = null)
    {
        var flight = new Flight(key, identity, previous);
        if (_retry is { } owner) flight.Demand = new(owner);
        _entries[key] = new Entry(flight);
        return flight;
    }

    private bool CanReserve()
    {
        var pending = _entries.Values.Count(e => e.Flight is not null);
        var failures = _entries.Values.Count(e => !e.IsNotFound && e.Retry is null &&
                e.State is EntryState.TerminalFailure or EntryState.TransientFailure)
            + _entries.Values.Count(e => e.FailureReservation);
        if (pending >= _options.MaxPendingFlights || failures >= _options.MaxFailureStates) return false;

        // Ready count/byte eviction is intentionally deferred until a decoded
        // range is known to fit. Pending capacity bounds the number of decode
        // probes while preserving the current Ready set on rejection.
        return true;
    }

    private bool Suppress(GlyphKey key)
    {
        if (_suppressedSet.Contains(key)) return true;
        if (_suppressedQueue.Count >= _options.MaxSuppressedKeys) return false;
        _suppressedSet.Add(key);
        _suppressedQueue.Enqueue(key);
        return true;
    }

    private void RemoveSuppressed(GlyphKey key)
    {
        if (!_suppressedSet.Remove(key)) return;
        var count = _suppressedQueue.Count;
        for (var index = 0; index < count; index++)
        {
            var queued = _suppressedQueue.Dequeue();
            if (!queued.Equals(key)) _suppressedQueue.Enqueue(queued);
        }
    }

    private void RemoveEntry(GlyphKey key, Entry entry)
    {
        ReleaseReadyBitmapChargeLocked(entry);
        _entries.Remove(key);
        if (entry.ReadyNode is not null) _readyLru.Remove(entry.ReadyNode);
    }

    private void ReleaseReadyBitmapChargeLocked(Entry entry)
    {
        if (entry.ReadyBitmapCharge == 0) return;
        if (entry.State != EntryState.Ready || _readyBitmapBytes < entry.ReadyBitmapCharge)
            throw new InvalidOperationException("Glyph ready bitmap charge invariant was violated.");
        _readyBitmapBytes = checked(_readyBitmapBytes - entry.ReadyBitmapCharge);
        entry.ReadyBitmapCharge = 0;
    }

    private void EvictReadyForPublishLocked(long incomingCharge)
    {
        if (incomingCharge < 0 || incomingCharge > _options.MaxReadyBitmapBytes)
            throw new InvalidOperationException("Glyph ready bitmap charge is outside the configured budget.");
        // Count pressure applies to both positive and negative range results.
        // A byte-only eviction must leave zero-cost negative results alone.
        var node = _readyLru.First;
        while (_readyLru.Count >= _options.MaxReadyEntries ||
               _readyBitmapBytes > _options.MaxReadyBitmapBytes - incomingCharge)
        {
            if (node is null) throw new InvalidOperationException("Glyph ready cache invariant was violated.");
            var key = node.Value;
            node = node.Next;
            var victim = _entries[key];
            if (_readyLru.Count < _options.MaxReadyEntries && victim.IsNotFound) continue;
            if (!victim.IsNotFound) _demandDiagnostics?.RecordGlyphReadyEviction();
            RemoveEntry(key, victim);
        }
    }

    private static long ComputeReadyBitmapCharge(GlyphRange range)
    {
        long charge = 0;
        foreach (var glyph in range.Glyphs.Values)
            charge = checked(charge + glyph.Bitmap.Length);
        return charge;
    }

    private void TouchReady(GlyphKey key, Entry entry)
    {
        if (entry.ReadyNode is null) return;
        _readyLru.Remove(entry.ReadyNode);
        entry.ReadyNode = _readyLru.AddLast(key);
    }

    private GlyphLoadResult EntryResult(GlyphKey key, Entry entry, AssetRequestIdentity identity) => entry.State switch
    {
        EntryState.Ready when entry.Range is not null => GlyphLoadResult.Ready(identity, entry.Range),
        EntryState.TerminalFailure when entry.IsNotFound => GlyphLoadResult.NotFound(identity, entry.FailureEpoch!.Value),
        EntryState.TerminalFailure => GlyphLoadResult.Failed(identity, entry.Failure!, entry.RetryDisposition!.Value, entry.FailureEpoch!.Value),
        EntryState.TransientFailure => GlyphLoadResult.Failed(identity, entry.Failure!, entry.RetryDisposition!.Value, entry.FailureEpoch!.Value),
        _ => GlyphLoadResult.EpochExhausted(identity),
    };

    private async Task DrainSuppressedAsync()
    {
        while (true)
        {
            Flight? flight = null;
            lock (_gate)
            {
                if (_suppressedQueue.Count == 0 || _controlState != GlyphAssetManagerControlState.Active || !CanReserve()) return;
                var key = _suppressedQueue.Dequeue();
                _suppressedSet.Remove(key);
                if (_entries.ContainsKey(key)) continue;
                var identity = key.Identity;
                flight = CreatePending(key, identity);
            }
            QueueFlight(flight);
        }
    }

    private void TransitionEpochExhaustedLocked()
    {
        if (_controlState != GlyphAssetManagerControlState.Active) return;
        _controlState = GlyphAssetManagerControlState.EpochExhausted;
        _controlSequence++;
        var diagnostic = new GlyphAssetDiagnostic(
            new StyleDiagnostic(StyleErrorCode.InvalidValue, "glyphs", "glyph failure epoch exhausted",
                RecoveryScope.Feature, DiagnosticDisposition.SkipLabel),
            null, null, null);
        _controlQueue.Enqueue(ControlWork.ForDiagnostic(diagnostic));
        _controlQueue.Enqueue(ControlWork.ForEvent(new GlyphAssetManagerControlEventEnvelope(
            GlyphAssetManagerControlEventKind.EpochExhausted, _controlSequence, _revision)));
        _suppressedQueue.Clear();
        _suppressedSet.Clear();
    }

    private bool MarkDispatcherStartLocked()
    {
        if (_controlDispatcherRunning || _controlQueue.Count == 0) return false;
        _controlDispatcherRunning = true;
        return true;
    }

    private void EnsureDispatcherStarted()
    {
        bool start;
        lock (_gate) start = MarkDispatcherStartLocked();
        StartDispatcher(start);
    }

    private void StartDispatcher(bool start)
    {
        if (start) _ = Task.Run(DispatchControlAsync);
    }

    private async Task DispatchControlAsync()
    {
        while (true)
        {
            ControlWork work;
            lock (_gate)
            {
                if (_controlQueue.Count == 0)
                {
                    _controlDispatcherRunning = false;
                    return;
                }
                work = _controlQueue.Dequeue();
            }
            try
            {
                DispatcherContext.Value = this;
                if (work.Diagnostic is not null) _diagnosticSink.RecordState(work.Diagnostic);
                else if (work.Envelope is not null) _controlSink(work.Envelope);
            }
            catch (Exception exception) { CaptureAssetCallbackFault(exception); }
            finally
            {
                DispatcherContext.Value = null;
                work.Delivered?.TrySetResult();
            }
            await Task.Yield();
        }
    }

    private bool TryCreateKey(IReadOnlyList<string> stack, int codePoint, out GlyphKey key, out AssetRequestIdentity identity)
    {
        if (stack is null || stack.Count == 0 || stack.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Fontstack must contain non-blank values.", nameof(stack));
        var range = GenerateRange(codePoint);
        identity = AssetRequestIdentity.Create(stack, range);
        key = new GlyphKey(identity, _resolver, _context.Base.Value);
        return true;
    }

    internal static string GenerateRange(int codePoint)
    {
        if (codePoint < 0 || codePoint > 0x10FFFF || codePoint is >= 0xD800 and <= 0xDFFF)
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        var start = (codePoint / 256) * 256;
        var end = Math.Min(start + 255, 0x10FFFF);
        return $"{start.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{end.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private void CaptureAssetCallbackFault(Exception exception)
    {
        lock (_gate)
        {
            _assetCallbackFault ??= new GlyphCallbackFault(SafeMessage(exception), exception);
        }
    }

    private void CaptureDisposeCallbackFault(Exception exception)
    {
        lock (_gate)
        {
            _disposeCallbackFault ??= new GlyphCallbackFault(SafeMessage(exception), exception);
        }
    }

    private static string SafeMessage(Exception exception)
    {
        try
        {
            var message = exception.Message;
            return string.IsNullOrWhiteSpace(message) ? "callback exception" : message.Trim();
        }
        catch { return "callback exception"; }
    }

    private sealed record FlightCompletion(TaskCompletionSource<GlyphLoadResult> Source, AssetRequestIdentity Identity);

    private sealed record ControlWork(
        GlyphAssetManagerControlEventEnvelope? Envelope,
        GlyphAssetDiagnostic? Diagnostic,
        TaskCompletionSource? Delivered)
    {
        internal static ControlWork ForEvent(
            GlyphAssetManagerControlEventEnvelope envelope,
            TaskCompletionSource? delivered = null) => new(envelope, null, delivered);
        internal static ControlWork ForDiagnostic(GlyphAssetDiagnostic diagnostic) => new(null, diagnostic, null);
    }

    private sealed class Flight
    {
        internal MapRetry.Demand? Demand;
        internal Flight(GlyphKey key, AssetRequestIdentity identity, TaskCompletionSource<GlyphLoadResult>? previous)
        {
            Key = key;
            Identity = identity;
            Source = previous ?? new TaskCompletionSource<GlyphLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal GlyphKey Key { get; }
        internal AssetRequestIdentity Identity { get; }
        internal TaskCompletionSource<GlyphLoadResult> Source { get; }
        internal Task<GlyphLoadResult> Task => Source.Task;
    }

    private enum EntryState { Pending, Ready, TerminalFailure, TransientFailure }

    // Carry saved failures, not the old manager's tasks, cancellation or callbacks.
    internal void InheritRetries(GlyphAssetManager previous)
    {
        lock (previous._gate)
        {
            _nextFailureEpoch = previous._nextFailureEpoch;
            foreach (var (key, prior) in previous._entries)
            {
                if (prior.Retry is null || prior.Retry.Exhausted && prior.State != EntryState.TransientFailure) continue;
                var retry = prior.Retry.Copy(_lifetime.Token);
                _entries.Add(key, new Entry(prior.Identity)
                {
                    FlightTcs = prior.State == EntryState.Pending ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null,
                    State = prior.State, Retry = retry, Failure = prior.Failure,
                    RetryDisposition = prior.RetryDisposition, FailureEpoch = prior.FailureEpoch,
                });
                retry.Resume(_lifetime.Token, _invalidate);
            }
        }
    }

    private sealed class Entry
    {
        internal Entry(AssetRequestIdentity identity) => Identity = identity;
        internal Entry(Flight flight)
        {
            Retry = flight.Demand;
            Flight = flight;
            FlightTcs = flight.Source;
            State = EntryState.Pending;
            ReadyReservation = true;
            FailureReservation = true;
            Identity = flight.Identity;
        }
        internal EntryState State;
        internal bool Seen;
        internal MapRetry.Demand? Retry;
        internal Flight? Flight;
        internal TaskCompletionSource<GlyphLoadResult>? FlightTcs;
        internal GlyphRange? Range;
        internal FailureInfo? Failure;
        internal StyleAssetRetryDisposition? RetryDisposition;
        internal ulong? FailureEpoch;
        internal LinkedListNode<GlyphKey>? ReadyNode;
        internal bool ReadyReservation;
        internal bool FailureReservation;
        internal long ReadyBitmapCharge;
        internal readonly object Generation = new();
        internal bool IsNotFound;
        internal AssetRequestIdentity Identity;
    }

    private sealed class GlyphKey : IEquatable<GlyphKey>
    {
        internal GlyphKey(AssetRequestIdentity identity, object resolverIdentity, string baseValue)
        {
            Identity = identity;
            ResolverIdentity = resolverIdentity;
            BaseValue = baseValue;
        }
        internal AssetRequestIdentity Identity { get; }
        private object ResolverIdentity { get; }
        private string BaseValue { get; }
        public bool Equals(GlyphKey? other)
        {
            if (other is null || Identity.FontStack.Count != other.Identity.FontStack.Count
                || !ReferenceEquals(ResolverIdentity, other.ResolverIdentity)
                || !string.Equals(BaseValue, other.BaseValue, StringComparison.Ordinal)
                || !string.Equals(Identity.Range, other.Identity.Range, StringComparison.Ordinal)) return false;
            for (var i = 0; i < Identity.FontStack.Count; i++)
                if (!string.Equals(Identity.FontStack[i], other.Identity.FontStack[i], StringComparison.Ordinal)) return false;
            return true;
        }
        public override bool Equals(object? obj) => Equals(obj as GlyphKey);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var item in Identity.FontStack) hash.Add(item, StringComparer.Ordinal);
            hash.Add(Identity.Range, StringComparer.Ordinal);
            hash.Add(RuntimeHelpers.GetHashCode(ResolverIdentity));
            hash.Add(BaseValue, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }
}
