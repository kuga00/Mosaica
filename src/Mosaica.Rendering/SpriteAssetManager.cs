using System.Runtime.CompilerServices;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal enum SpriteLookupResult { Unavailable, Found, MissingName }

/// <summary>Owns one immutable JSON/PNG sprite atlas pair per pixel ratio.</summary>
internal sealed class SpriteAssetManager : IAsyncDisposable
{
    private static readonly AsyncLocal<SpriteAssetManager?> DispatcherContext = new();
    private readonly object _gate = new();
    private readonly StyleDocumentContext _context;
    private readonly IStyleAssetResolver _resolver;
    private MapRetry? Retry => (_resolver as IRetrySource)?.Retry;
    private readonly SpriteAssetManagerOptions _options;
    private readonly SpriteIndexDecoder _indexDecoder = new();
    private readonly SpritePngDecoder _pngDecoder = new();
    private readonly AssetDemandDiagnostics? _demandDiagnostics;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<Flight> _buildQueue = new();
    private readonly Dictionary<SpritePixelRatio, Entry> _entries = new();
    private readonly Queue<ControlWork> _controlQueue = new();
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _revision = Environment.TickCount64;
    private readonly SpriteAtlasIdentity _oneIdentity;
    private readonly SpriteAtlasIdentity _twoIdentity;
    private SpriteAssetManagerControlState _controlState;
    private ulong _nextFailureEpoch;
    private ulong _controlSequence;
    private bool _disposeRequested;
    private bool _controlDispatcherRunning;
    private bool _lifetimeDisposed;
    private SpriteCallbackFault? _assetCallbackFault;
    private SpriteCallbackFault? _disposeCallbackFault;
    private long _jsonFoundCharge;
    private long _metadataCharge;
    private long _pngFoundCharge;
    private long _workingCharge;
    private long _totalRetainedCharge;
    private bool _buildRunnerActive;

    internal SpriteAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        SpriteAssetManagerOptions? options = null)
        : this(context, resolver, null, null, null, options)
    {
    }

    internal SpriteAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        SpriteAssetManagerOptions options,
        AssetDemandDiagnostics demandDiagnostics)
        : this(context, resolver, null, null, null, options, demandDiagnostics)
    {
    }

    internal SpriteAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        Action? invalidate,
        ISpriteAssetDiagnosticSink? diagnosticSink,
        Action<SpriteAssetManagerControlEventEnvelope>? controlSink = null,
        SpriteAssetManagerOptions? options = null,
        AssetDemandDiagnostics? demandDiagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _options = options ?? SpriteAssetManagerOptions.Create();
        if (context.Style.Sprite is null)
            throw new InvalidOperationException("The style does not define a sprite descriptor.");
        _oneIdentity = new SpriteAtlasIdentity(_resolver, context.Base, context.Style.Sprite, SpritePixelRatio.OneX);
        _twoIdentity = new SpriteAtlasIdentity(_resolver, context.Base, context.Style.Sprite, SpritePixelRatio.TwoX);
        _options.InvalidateCallback ??= invalidate;
        _options.DiagnosticSink ??= diagnosticSink;
        _options.ControlCallback ??= controlSink;
        _demandDiagnostics = demandDiagnostics;
        _nextFailureEpoch = _options.InitialFailureGeneration;
    }

    internal SpriteAssetManager(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        Action invalidate,
        ISpriteAssetDiagnosticSink diagnosticSink,
        SpriteAssetManagerOptions? options = null)
        : this(context, resolver, invalidate, diagnosticSink, null, options)
    {
    }

    internal static SpritePixelRatio SelectPixelRatio(double deviceScale)
    {
        if (!double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(deviceScale), deviceScale, "Device scale must be finite and positive.");
        return deviceScale <= 1 ? SpritePixelRatio.OneX : SpritePixelRatio.TwoX;
    }

    internal SpriteAssetManagerControlState GetControlState()
    {
        SpriteAssetManagerControlState state;
        bool start;
        lock (_gate)
        {
            state = _controlState;
            start = MarkDispatcherStartLocked();
        }
        StartDispatcher(start);
        return state;
    }

    internal bool CanReuseAfterJump
    {
        get
        {
            lock (_gate)
                return _controlState == SpriteAssetManagerControlState.Active
                    && _entries.Values.All(static entry => entry.State == EntryState.Ready
                        || (entry.State == EntryState.TerminalFailure && entry.IsNotFound));
        }
    }

    internal bool HasPendingWork
    {
        get { lock (_gate) return _entries.Values.Any(static entry => entry.State == EntryState.Pending); }
    }

    internal SpriteCallbackFault? AssetCallbackFault
    {
        get { lock (_gate) return _assetCallbackFault; }
    }

    internal SpriteCallbackFault? DisposeCallbackFault
    {
        get { lock (_gate) return _disposeCallbackFault; }
    }

    internal Task DisposeCompletion => _disposeCompletion.Task;

    internal bool LifetimeDisposed
    {
        get { lock (_gate) return _lifetimeDisposed; }
    }

    internal SpriteEnsureResult EnsureAtlasRequested(SpritePixelRatio ratio)
    {
        var identity = IdentityFor(ratio);
        Flight? flight = null;
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed)
                return SpriteEnsureResult.Disposed(identity);
            MapRetry.Demand? retry = null;
            if (_entries.TryGetValue(ratio, out var existing))
            {
                existing.Seen = true;
                if (existing.Retry?.Due != true || existing.Flight is not null)
                    return SpriteEnsureResult.AlreadyTracked(identity);
                retry = existing.Retry;
                _entries.Remove(ratio);
            }
            if (_controlState == SpriteAssetManagerControlState.EpochExhausted)
                return SpriteEnsureResult.EpochExhausted(identity);
            flight = CreatePendingLocked(ratio, identity, existing?.FlightTcs);
            _entries[ratio].Seen = true;
            if (retry is not null) _entries[ratio].Retry = flight.Demand = retry;
        }
        QueueFlight(flight);
        return SpriteEnsureResult.Accepted(identity);
    }

    internal bool IsDemandResolved(SpritePixelRatio ratio)
    {
        IdentityFor(ratio);
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed) return false;
            if (_entries.TryGetValue(ratio, out var entry))
            {
                return entry.State is EntryState.Ready or EntryState.TerminalFailure
                    || entry.State == EntryState.TransientFailure
                    && (entry.Retry is not null || _controlState == SpriteAssetManagerControlState.EpochExhausted);
            }
            return _controlState == SpriteAssetManagerControlState.EpochExhausted;
        }
    }

    internal ValueTask<SpriteLoadResult> LoadAtlasAsync(SpritePixelRatio ratio, CancellationToken callerToken)
    {
        var identity = IdentityFor(ratio);
        Flight? flight = null;
        Task<SpriteLoadResult>? pending = null;
        SpriteLoadResult? immediate = null;
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed)
                immediate = SpriteLoadResult.Disposed(identity);
            else if (_entries.TryGetValue(ratio, out var entry))
            {
                if (entry.State == EntryState.Pending) pending = entry.FlightTcs!.Task;
                else immediate = EntryResult(entry, identity);
            }
            else if (_controlState == SpriteAssetManagerControlState.EpochExhausted)
                immediate = SpriteLoadResult.EpochExhausted(identity);
            else
            {
                flight = CreatePendingLocked(ratio, identity);
                pending = flight.Task;
            }
        }
        if (immediate is not null) return ValueTask.FromResult(immediate);
        if (flight is not null) QueueFlight(flight);
        return AwaitFlight(pending!, callerToken);
    }

    internal bool TryGetSprite(SpritePixelRatio ratio, string name, out SpriteImageSlice slice)
        => LookupSprite(ratio, name, out slice) == SpriteLookupResult.Found;

    internal SpriteLookupResult LookupSprite(SpritePixelRatio ratio, string name, out SpriteImageSlice slice)
    {
        var identity = IdentityFor(ratio);
        ArgumentNullException.ThrowIfNull(name);
        slice = null!;
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed
                || !_entries.TryGetValue(ratio, out var entry)
                || entry.State != EntryState.Ready
                || entry.Atlas is null)
                return SpriteLookupResult.Unavailable;
            return entry.Atlas.TryGetSprite(name, out slice!)
                ? SpriteLookupResult.Found : SpriteLookupResult.MissingName;
        }
    }

    internal bool TryGetFailure(SpritePixelRatio ratio, out SpriteFailureSnapshot failure)
    {
        var identity = IdentityFor(ratio);
        failure = null!;
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed
                || !_entries.TryGetValue(ratio, out var entry)
                || entry.State is EntryState.Pending or EntryState.Ready
                || entry.AssetIdentity is null || entry.Failure is null
                || entry.RetryDisposition is null || entry.FailureEpoch is null)
                return false;
            failure = new SpriteFailureSnapshot(
                entry.AssetIdentity,
                entry.Failure,
                entry.RetryDisposition.Value,
                entry.IsNotFound,
                entry.FailureEpoch.Value);
            return true;
        }
    }

    internal SpriteAtlas? TryGetAtlasForTesting(SpritePixelRatio ratio)
    {
        IdentityFor(ratio);
        lock (_gate)
        {
            return _entries.TryGetValue(ratio, out var entry) && entry.State == EntryState.Ready
                ? entry.Atlas
                : null;
        }
    }

    // Test-only race seam: it preserves the pending entry while invalidating
    // either the flight identity or manager control state immediately before
    // a phase reservation. It is internal and never used by runtime callers.
    internal void SetPhaseReservationTestState(
        SpritePixelRatio ratio,
        bool staleFlight,
        SpriteAssetManagerControlState? controlState = null)
    {
        IdentityFor(ratio);
        lock (_gate)
        {
            if (staleFlight && _entries.TryGetValue(ratio, out var entry))
                entry.Flight = null;
            if (controlState is { } state)
                _controlState = state;
        }
    }

    internal void FinishVisiblePass()
    {
        if (Retry is null) return;
        lock (_gate)
        {
            foreach (var (ratio, entry) in _entries)
            {
                if (!entry.Seen && entry.Flight is null && entry.Retry?.Deferred == true)
                {
                    entry.Retry.CancelWait();
                    entry.FlightTcs?.TrySetResult(SpriteLoadResult.Canceled(entry.Identity));
                    _entries.Remove(ratio);
                }
                entry.Seen = false;
            }
        }
    }

    internal void Invalidate(SpritePixelRatio ratio)
    {
        var identity = IdentityFor(ratio);
        Action? invalidate = null;
        lock (_gate)
        {
            if (_controlState == SpriteAssetManagerControlState.Disposed) return;
            if (!_entries.TryGetValue(ratio, out var entry)) return;
            if (entry.Flight is not null) return;
            entry.Retry?.CancelWait();
            entry.FlightTcs?.TrySetResult(SpriteLoadResult.Canceled(entry.Identity));
            ReleaseRetainedLocked(ratio, entry);
            _entries.Remove(ratio);
            _demandDiagnostics?.RecordSpriteRatioSpecificInvalidate();
            invalidate = _options.InvalidateCallback;
            ReportMemoryLocked(SpriteAssetBuildPhase.Cleanup, ratio, false, nextWaiterStarted: false);
        }
        InvokeCallback(invalidate, isDispose: false);
    }

    public async ValueTask DisposeAsync()
    {
        List<PendingCompletion>? completions = null;
        List<Action>? callbacks = null;
        Task? eventDelivered = null;
        var first = false;
        var startDispatcher = false;
        lock (_gate)
        {
            if (!_disposeRequested)
            {
                first = true;
                _disposeRequested = true;
                _controlState = SpriteAssetManagerControlState.Disposed;
                _controlSequence++;
                var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                eventDelivered = delivered.Task;
                _controlQueue.Enqueue(ControlWork.ForEvent(
                    new SpriteAssetManagerControlEventEnvelope(
                        SpriteAssetManagerControlEventKind.Disposed, _controlSequence, _revision), delivered));
                completions = [];
                callbacks = [];
                foreach (var pair in _entries.ToArray())
                {
                    ReleaseRetainedLocked(pair.Key, pair.Value);
                    if (pair.Value.State == EntryState.Pending)
                    {
                        if (pair.Value.FlightTcs is not null)
                            completions.Add(new PendingCompletion(pair.Value.FlightTcs, pair.Value.Identity));
                    }
                    else if (pair.Value.State == EntryState.Ready)
                    {
                        if (_options.InvalidateCallback is not null && !pair.Value.CallbackCaptured)
                            callbacks.Add(_options.InvalidateCallback);
                    }
                }
                _buildQueue.Clear();
                _entries.Clear();
                _jsonFoundCharge = 0;
                _metadataCharge = 0;
                _pngFoundCharge = 0;
                _workingCharge = 0;
                if (_options.MemoryObserver is not null)
                {
                    var snapshot = SnapshotLocked(
                        SpriteAssetBuildPhase.Cleanup,
                        SpritePixelRatio.OneX,
                        foundRetained: false,
                        nextWaiterStarted: false);
                    _ = Task.Run(() => InvokeMemoryObserver(snapshot));
                }
                startDispatcher = MarkDispatcherStartLocked();
            }
        }
        if (!first) return;

        try
        {
            try { _lifetime.Cancel(throwOnFirstException: false); }
            catch (Exception exception) { CaptureDisposeCallbackFault(exception); }
        }
        finally
        {
            foreach (var completion in completions!)
                completion.Source.TrySetResult(SpriteLoadResult.Disposed(completion.Identity));
            foreach (var callback in callbacks!) InvokeCallback(callback, isDispose: true);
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

    private static async ValueTask<SpriteLoadResult> AwaitFlight(Task<SpriteLoadResult> task, CancellationToken callerToken)
    {
        return await task.WaitAsync(callerToken).ConfigureAwait(false);
    }

    private void QueueFlight(Flight flight)
    {
        Flight? first = null;
        lock (_gate)
        {
            _buildQueue.Enqueue(flight);
            if (!_buildRunnerActive)
            {
                _buildRunnerActive = true;
                first = _buildQueue.Dequeue();
            }
        }
        if (first is not null) StartFlight(first, nextWaiter: false);
    }

    private void StartFlight(Flight flight, bool nextWaiter)
    {
        _ = Task.Run(async () =>
        {
            if (nextWaiter) ReportNextWaiterStarted(flight.Ratio);
            await RunFlightAsync(flight).ConfigureAwait(false);
        });
    }

    private async Task RunFlightAsync(Flight flight)
    {
        try
        {
            // Acquiring the single build permit is the point at which an
            // already-queued flight becomes allowed to finish a successful
            // pair even if another ratio exhausts the failure epoch later.
            var decision = GetStartDecision(flight, acquireStartPermit: true);
            if (decision != FlightStartDecision.Active)
            {
                CompleteControlTerminal(flight, decision);
                return;
            }

            try { _options.BeforeFlightStart?.Invoke(); }
            catch (Exception exception) { CaptureAssetCallbackFault(exception); }
            using var attempt = Retry is null ? null : new MapRetry.Attempt();
            flight.Attempt = attempt;
            await ProcessFlightAsync(flight).ConfigureAwait(false);
        }
        finally
        {
            // Cleanup is observed before the next FIFO flight is scheduled.
            ClearTemporaryCharges(flight.Ratio, nextWaiterStarted: false);
            Flight? next = null;
            lock (_gate)
            {
                if (_buildQueue.Count != 0)
                    next = _buildQueue.Dequeue();
                else
                    _buildRunnerActive = false;
            }
            if (next is not null) StartFlight(next, nextWaiter: true);
        }
    }

    private void ReportNextWaiterStarted(SpritePixelRatio ratio)
    {
        SpriteAssetMemorySnapshot snapshot;
        lock (_gate) snapshot = SnapshotLocked(SpriteAssetBuildPhase.Cleanup, ratio, false, nextWaiterStarted: true);
        InvokeMemoryObserver(snapshot);
    }

    private FlightStartDecision GetStartDecision(Flight flight, bool acquireStartPermit = false)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry) || !ReferenceEquals(entry.Flight, flight))
                return FlightStartDecision.Stale;
            if (_controlState == SpriteAssetManagerControlState.Disposed)
                return FlightStartDecision.Disposed;
            if (_controlState == SpriteAssetManagerControlState.EpochExhausted && !flight.Started)
                return FlightStartDecision.EpochExhausted;
            if (acquireStartPermit) flight.Started = true;
            return FlightStartDecision.Active;
        }
    }

    private bool CanStart(Flight flight) => GetStartDecision(flight) == FlightStartDecision.Active;

    private void CompleteControlTerminal(Flight flight, FlightStartDecision decision)
    {
        TaskCompletionSource<SpriteLoadResult>? tcs = null;
        SpriteLoadResult? result = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry) || !ReferenceEquals(entry.Flight, flight)) return;
            _entries.Remove(flight.Ratio);
            tcs = entry.FlightTcs;
            result = decision == FlightStartDecision.EpochExhausted
                ? SpriteLoadResult.EpochExhausted(flight.Identity)
                : SpriteLoadResult.Disposed(flight.Identity);
        }
        tcs?.TrySetResult(result);
    }

    private bool EnsureFlightCanContinue(Flight flight)
    {
        var decision = GetStartDecision(flight);
        if (decision == FlightStartDecision.Active) return true;
        CompleteControlTerminal(flight, decision);
        return false;
    }

    private enum FlightStartDecision
    {
        Active,
        EpochExhausted,
        Disposed,
        Stale,
    }

    private async Task ProcessFlightAsync(Flight flight)
    {
        var jsonIdentity = new SpriteAssetIdentity(flight.Identity, SpriteArtifactKind.Json);
        var pngIdentity = new SpriteAssetIdentity(flight.Identity, SpriteArtifactKind.Png);
        StyleAssetResult? jsonResult;
        try
        {
            if (!TryReservePhase(flight, jsonFound: 4L * 1024 * 1024, metadata: 0, pngFound: 0, working: 0,
                    SpriteAssetBuildPhase.JsonResolver) || !EnsureFlightCanContinue(flight))
            {
                return;
            }
            var request = _context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, flight.Ratio);
            _demandDiagnostics?.RecordSpriteJsonResolverStart();
            jsonResult = flight.Demand is null
                ? await _resolver.ResolveAsync(request, _lifetime.Token).ConfigureAwait(false)
                : await flight.Demand.Fetch(flight.Attempt!, _lifetime.Token,
                    token => _resolver.ResolveAsync(request, token).AsTask()).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            CompleteCanceled(flight, disposed: true);
            return;
        }
        catch (OperationCanceledException)
        {
            CompleteCanceled(flight, disposed: false);
            return;
        }
        catch (Exception exception)
        {
            CompleteFailure(flight, jsonIdentity, FailureInfoFromException(exception), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        if (!EnsureFlightCanContinue(flight)) return;

        if (jsonResult is null)
        {
            CompleteFailure(flight, jsonIdentity, new FailureInfo("resolver returned null"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }
        if (jsonResult is StyleAssetResult.NotFound)
        {
            CompleteFailure(flight, jsonIdentity, new FailureInfo("sprite asset not found"), StyleAssetRetryDisposition.Terminal, true);
            return;
        }
        if (jsonResult is StyleAssetResult.Failure jsonFailure)
        {
            CompleteFailure(flight, jsonIdentity, jsonFailure.Reason, jsonFailure.RetryDisposition, false);
            return;
        }
        if (jsonResult is not StyleAssetResult.Found)
        {
            CompleteFailure(flight, jsonIdentity, new FailureInfo("resolver returned an unsupported result"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        var jsonBytes = ((StyleAssetResult.Found)jsonResult).Bytes;
        if (jsonBytes.Length > _options.MaxJsonBytes)
        {
            ClearFoundCharge(flight.Ratio, isJson: true);
            jsonResult = null;
            jsonBytes = ReadOnlyMemory<byte>.Empty;
            CompleteFailure(flight, jsonIdentity, new FailureInfo("sprite JSON exceeds the byte limit"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        if (!EnsureFlightCanContinue(flight))
        {
            jsonResult = null;
            jsonBytes = ReadOnlyMemory<byte>.Empty;
            return;
        }

        // The resolver-owned Found payload is now admitted and retained only
        // for this flight. Keep the fixed reservation visible to the observer
        // until parsing has consumed the bytes.
        if (!TryReservePhase(flight, jsonFound: 4L * 1024 * 1024, metadata: 0, pngFound: 0, working: 0,
                SpriteAssetBuildPhase.JsonResolver, foundRetained: true) || !EnsureFlightCanContinue(flight))
        {
            jsonResult = null;
            jsonBytes = ReadOnlyMemory<byte>.Empty;
            return;
        }

        SpriteIndexModel index;
        try
        {
            if (!EnsureFlightCanContinue(flight))
            {
                jsonResult = null;
                jsonBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
            if (!TryReservePhase(flight, jsonFound: 4L * 1024 * 1024, metadata: 0, pngFound: 0, working: 8L * 1024 * 1024,
                    SpriteAssetBuildPhase.JsonParse, foundRetained: true) || !EnsureFlightCanContinue(flight))
            {
                jsonResult = null;
                jsonBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
            InvokeTestHook(_options.JsonDecodeStarted);
            _demandDiagnostics?.RecordSpriteJsonParseStart();
            index = _indexDecoder.Decode(jsonBytes, flight.Ratio, _options.IndexOptions);
            if (!TryReservePhase(flight, jsonFound: 0, metadata: index.MetadataChargeBytes, pngFound: 0, working: 0,
                    SpriteAssetBuildPhase.JsonParse) || !EnsureFlightCanContinue(flight))
            {
                jsonResult = null;
                jsonBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
        }
        catch (Exception exception) when (exception is SpriteIndexDecodeException or OverflowException or ArgumentException)
        {
            ClearTemporaryCharges(flight.Ratio);
            CompleteFailure(flight, jsonIdentity, new FailureInfo(SafeMessage(exception), exception), StyleAssetRetryDisposition.Terminal, false);
            return;
        }
        jsonResult = null;
        jsonBytes = ReadOnlyMemory<byte>.Empty;

        if (!EnsureFlightCanContinue(flight)) return;

        StyleAssetResult? pngResult;
        try
        {
            if (!TryReservePhase(flight, jsonFound: 0, metadata: index.MetadataChargeBytes, pngFound: 16L * 1024 * 1024,
                    working: 0, SpriteAssetBuildPhase.PngResolver) || !EnsureFlightCanContinue(flight))
            {
                return;
            }
            var request = _context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, flight.Ratio);
            _demandDiagnostics?.RecordSpritePngResolverStart();
            pngResult = flight.Demand is null
                ? await _resolver.ResolveAsync(request, _lifetime.Token).ConfigureAwait(false)
                : await flight.Demand.Fetch(flight.Attempt!, _lifetime.Token,
                    token => _resolver.ResolveAsync(request, token).AsTask(), png: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            CompleteCanceled(flight, disposed: true);
            return;
        }
        catch (OperationCanceledException)
        {
            CompleteCanceled(flight, disposed: false);
            return;
        }
        catch (Exception exception)
        {
            CompleteFailure(flight, pngIdentity, FailureInfoFromException(exception), StyleAssetRetryDisposition.Terminal, false);
            return;
        }
        if (!EnsureFlightCanContinue(flight)) return;
        if (pngResult is null)
        {
            CompleteFailure(flight, pngIdentity, new FailureInfo("resolver returned null"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }
        if (pngResult is StyleAssetResult.NotFound)
        {
            CompleteFailure(flight, pngIdentity, new FailureInfo("sprite asset not found"), StyleAssetRetryDisposition.Terminal, true);
            return;
        }
        if (pngResult is StyleAssetResult.Failure pngFailure)
        {
            CompleteFailure(flight, pngIdentity, pngFailure.Reason, pngFailure.RetryDisposition, false);
            return;
        }
        if (pngResult is not StyleAssetResult.Found)
        {
            CompleteFailure(flight, pngIdentity, new FailureInfo("resolver returned an unsupported result"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        var pngBytes = ((StyleAssetResult.Found)pngResult).Bytes;
        if (pngBytes.Length > _options.MaxPngBytes)
        {
            ClearFoundCharge(flight.Ratio, isJson: false);
            pngResult = null;
            pngBytes = ReadOnlyMemory<byte>.Empty;
            CompleteFailure(flight, pngIdentity, new FailureInfo("sprite PNG exceeds the byte limit"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        if (!EnsureFlightCanContinue(flight))
        {
            pngResult = null;
            pngBytes = ReadOnlyMemory<byte>.Empty;
            return;
        }

        if (!TryReservePhase(flight, jsonFound: 0, metadata: index.MetadataChargeBytes, pngFound: 16L * 1024 * 1024, working: 0,
                SpriteAssetBuildPhase.PngResolver, foundRetained: true) || !EnsureFlightCanContinue(flight))
        {
            pngResult = null;
            pngBytes = ReadOnlyMemory<byte>.Empty;
            return;
        }

        SpriteDecodedPng decoded;
        SpriteAtlas atlas;
        try
        {
            if (!EnsureFlightCanContinue(flight))
            {
                pngResult = null;
                pngBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
            if (!TryReservePhase(flight, jsonFound: 0, metadata: index.MetadataChargeBytes, pngFound: 16L * 1024 * 1024,
                    working: 33L * 1024 * 1024, SpriteAssetBuildPhase.PngDecode, foundRetained: true)
                || !EnsureFlightCanContinue(flight))
            {
                pngResult = null;
                pngBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
            InvokeTestHook(_options.PngDecodeStarted);
            _demandDiagnostics?.RecordSpritePngDecodeStart();
            decoded = _pngDecoder.Decode(pngBytes, _options.PngOptions);
            if (!EnsureFlightCanContinue(flight))
            {
                pngResult = null;
                pngBytes = ReadOnlyMemory<byte>.Empty;
                return;
            }
            _demandDiagnostics?.RecordSpriteAtlasBuildStart();
            atlas = BuildAtlas(index, decoded, flight.Ratio, _options.PngOptions.MaxSliceBytes);
        }
        catch (Exception exception) when (exception is SpritePngDecodeException or OverflowException or ArgumentException)
        {
            CompleteFailure(flight, pngIdentity, new FailureInfo(SafeMessage(exception), exception), StyleAssetRetryDisposition.Terminal, false);
            return;
        }

        if (!EnsureFlightCanContinue(flight))
        {
            pngResult = null;
            pngBytes = ReadOnlyMemory<byte>.Empty;
            return;
        }

        var retained = ComputeRetainedCharge(atlas, index.MetadataChargeBytes);
        if (retained > SpriteAssetManagerOptions.DefaultMaxRetainedBytesPerRatio)
        {
            CompleteFailure(flight, pngIdentity, new FailureInfo("sprite atlas retained bytes exceed the ratio limit"), StyleAssetRetryDisposition.Terminal, false);
            return;
        }
        pngResult = null;
        pngBytes = ReadOnlyMemory<byte>.Empty;
        if (!TryReservePhase(flight, jsonFound: 0, metadata: 0, pngFound: 0, working: 0,
                SpriteAssetBuildPhase.Cleanup) || !EnsureFlightCanContinue(flight))
        {
            return;
        }
        CompleteReady(flight, atlas, retained, index.DuplicateNameCount);
    }

    private void CompleteReady(Flight flight, SpriteAtlas atlas, long retained, int duplicateNameCount)
    {
        SpriteLoadResult result;
        TaskCompletionSource<SpriteLoadResult>? tcs;
        Action? invalidate;
        SpriteAssetMemorySnapshot? readySnapshot = null;
        SpriteAssetDiagnostic? warning = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry) || !ReferenceEquals(entry.Flight, flight)) return;
            if (_controlState == SpriteAssetManagerControlState.Disposed)
            {
                ReleaseRetainedLocked(flight.Ratio, entry);
                _entries.Remove(flight.Ratio);
                result = SpriteLoadResult.Disposed(flight.Identity);
                tcs = entry.FlightTcs;
                invalidate = null;
            }
            else
            {
                entry.RetainedCharge = retained;
                _totalRetainedCharge = checked(_totalRetainedCharge + retained);
                entry.State = EntryState.Ready;
                entry.Retry = null;
                entry.Atlas = atlas;
                if (duplicateNameCount > 0)
                    warning = new SpriteAssetDiagnostic(
                        new StyleDiagnostic(StyleErrorCode.DuplicateProperty, "sprite",
                            $"Duplicate sprite names were replaced by later entries (count: {duplicateNameCount}).",
                            RecoveryScope.Property, DiagnosticDisposition.DefaultProperty),
                        new SpriteAssetIdentity(flight.Identity, SpriteArtifactKind.Json), null, null, null);
                entry.Flight = null;
                result = SpriteLoadResult.Ready(flight.Identity, atlas);
                _demandDiagnostics?.RecordSpriteAtlasReadyPublish();
                tcs = entry.FlightTcs;
                entry.FlightTcs = null;
                invalidate = _options.InvalidateCallback;
                entry.CallbackCaptured = invalidate is not null;
                readySnapshot = SnapshotLocked(SpriteAssetBuildPhase.ReadyRetained, flight.Ratio,
                    foundRetained: false, nextWaiterStarted: false);
            }
        }
        if (readySnapshot is not null) InvokeMemoryObserver(readySnapshot);
        if (warning is not null) InvokeDiagnostic(warning);
        InvokeCallback(invalidate, isDispose: false);
        tcs?.TrySetResult(result);
    }

    private void CompleteCanceled(Flight flight, bool disposed)
    {
        TaskCompletionSource<SpriteLoadResult>? tcs = null;
        SpriteLoadResult? result = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry) || !ReferenceEquals(entry.Flight, flight)) return;
            _entries.Remove(flight.Ratio);
            tcs = entry.FlightTcs;
            result = disposed || _controlState == SpriteAssetManagerControlState.Disposed
                ? SpriteLoadResult.Disposed(flight.Identity)
                : _controlState == SpriteAssetManagerControlState.EpochExhausted
                    ? SpriteLoadResult.EpochExhausted(flight.Identity)
                    : SpriteLoadResult.Canceled(flight.Identity);
        }
        tcs?.TrySetResult(result);
    }

    private void CompleteFailure(
        Flight flight,
        SpriteAssetIdentity assetIdentity,
        FailureInfo failure,
        StyleAssetRetryDisposition disposition,
        bool notFound)
    {
        SpriteLoadResult? result = null;
        TaskCompletionSource<SpriteLoadResult>? tcs = null;
        SpriteAssetDiagnostic? diagnostic = null;
        Action? invalidate = null;
        bool startDispatcher = false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry) || !ReferenceEquals(entry.Flight, flight)) return;
            if (_controlState == SpriteAssetManagerControlState.Disposed)
            {
                _entries.Remove(flight.Ratio);
                result = SpriteLoadResult.Disposed(flight.Identity);
                tcs = entry.FlightTcs;
            }
            else if (_controlState == SpriteAssetManagerControlState.EpochExhausted)
            {
                _entries.Remove(flight.Ratio);
                result = SpriteLoadResult.EpochExhausted(flight.Identity);
                tcs = entry.FlightTcs;
            }
            else if (_nextFailureEpoch == ulong.MaxValue)
            {
                _entries.Remove(flight.Ratio);
                result = SpriteLoadResult.EpochExhausted(flight.Identity);
                tcs = entry.FlightTcs;
            }
            else
            {
                if (flight.Attempt is { } attempt && disposition == StyleAssetRetryDisposition.Transient)
                {
                    (entry.Retry ??= new(Retry!)).Schedule(attempt, _lifetime.Token,
                        () => InvokeCallback(_options.InvalidateCallback, isDispose: false));
                    if (attempt.Deferred is not null)
                    {
                        entry.Flight = null;
                        return;
                    }
                }
                else entry.Retry = null;
                var epoch = checked(++_nextFailureEpoch);
                entry.State = notFound || disposition == StyleAssetRetryDisposition.Terminal
                    ? EntryState.TerminalFailure
                    : EntryState.TransientFailure;
                tcs = entry.FlightTcs;
                entry.Flight = null;
                entry.FlightTcs = null;
                entry.AssetIdentity = assetIdentity;
                entry.Failure = failure;
                entry.RetryDisposition = disposition;
                entry.IsNotFound = notFound;
                entry.FailureEpoch = epoch;
                result = notFound
                    ? SpriteLoadResult.NotFound(assetIdentity, epoch)
                    : SpriteLoadResult.Failed(assetIdentity, failure, disposition, epoch);
                diagnostic = new SpriteAssetDiagnostic(
                    new StyleDiagnostic(StyleErrorCode.InvalidValue, "sprite", failure.Message, RecoveryScope.Feature, DiagnosticDisposition.SkipLabel),
                    assetIdentity, failure, disposition, epoch, notFound);
                _demandDiagnostics?.RecordSpriteFailurePublish();
                invalidate = _options.InvalidateCallback;
                entry.CallbackCaptured = invalidate is not null;
                if (epoch == ulong.MaxValue)
                    startDispatcher = TransitionEpochExhaustedLocked();
            }
        }
        if (diagnostic is not null) InvokeDiagnostic(diagnostic);
        InvokeCallback(invalidate, isDispose: false);
        tcs?.TrySetResult(result!);
        StartDispatcher(startDispatcher);
    }

    private SpriteLoadResult EntryResult(Entry entry, SpriteAtlasIdentity identity) => entry.State switch
    {
        EntryState.Ready when entry.Atlas is not null => SpriteLoadResult.Ready(identity, entry.Atlas),
        EntryState.TerminalFailure when entry.AssetIdentity is not null && entry.IsNotFound => SpriteLoadResult.NotFound(entry.AssetIdentity, entry.FailureEpoch!.Value),
        EntryState.TerminalFailure or EntryState.TransientFailure when entry.AssetIdentity is not null => SpriteLoadResult.Failed(entry.AssetIdentity, entry.Failure!, entry.RetryDisposition!.Value, entry.FailureEpoch!.Value),
        _ => SpriteLoadResult.EpochExhausted(identity),
    };

    private Flight CreatePendingLocked(SpritePixelRatio ratio, SpriteAtlasIdentity identity,
        TaskCompletionSource<SpriteLoadResult>? previous = null)
    {
        var flight = new Flight(ratio, identity, previous);
        if (Retry is { } owner) flight.Demand = new(owner);
        _entries.Add(ratio, new Entry(flight));
        return flight;
    }

    private SpriteAtlasIdentity IdentityFor(SpritePixelRatio ratio) => ratio switch
    {
        SpritePixelRatio.OneX => _oneIdentity,
        SpritePixelRatio.TwoX => _twoIdentity,
        _ => throw new ArgumentOutOfRangeException(nameof(ratio), ratio, "The sprite pixel ratio is not defined."),
    };

    private static SpriteAtlas BuildAtlas(SpriteIndexModel index, SpriteDecodedPng png, SpritePixelRatio ratio, long maxSliceBytes)
    {
        var entries = new Dictionary<string, SpriteImageSlice>(StringComparer.Ordinal);
        long aggregate = 0;
        foreach (var item in index.Entries.Values)
        {
            var right = checked(item.X + item.Width);
            var bottom = checked(item.Y + item.Height);
            if (item.X < 0 || item.Y < 0 || right > png.Width || bottom > png.Height)
                throw new SpritePngDecodeException("Sprite entry rectangle is outside the PNG.");
            var length = checked(item.Width * item.Height * 4);
            aggregate = checked(aggregate + length);
            if (aggregate > maxSliceBytes)
                throw new SpritePngDecodeException("Sprite slice bytes exceed the aggregate limit.");
            var slice = new byte[length];
            for (var y = 0; y < item.Height; y++)
            {
                var source = checked(((item.Y + y) * png.Width + item.X) * 4);
                png.PremultipliedRgba.Span.Slice(source, item.Width * 4).CopyTo(slice.AsSpan(y * item.Width * 4));
            }
            entries.Add(item.Name, new SpriteImageSlice(
                item.Name, ratio, item.PixelRatio, item.Width, item.Height, slice, item.IsSdf,
                item.Content, item.StretchX, item.StretchY, item.TextFitWidth, item.TextFitHeight));
        }
        return new SpriteAtlas(ratio, png.Width, png.Height, entries);
    }

    private static long ComputeRetainedCharge(SpriteAtlas atlas, long metadata)
    {
        long slices = 0;
        foreach (var slice in atlas.Entries.Values) slices = checked(slices + slice.PremultipliedRgba.Length);
        return checked(metadata + slices);
    }

    private bool TryReservePhase(
        Flight flight,
        long jsonFound,
        long metadata,
        long pngFound,
        long working,
        SpriteAssetBuildPhase phase,
        bool foundRetained = false)
    {
        if (_options.BeforePhaseReserve is not null)
        {
            try { _options.BeforePhaseReserve(phase); }
            catch (Exception exception)
            {
                CaptureAssetCallbackFault(exception);
                return false;
            }
        }
        SpriteAssetMemorySnapshot snapshot;
        lock (_gate)
        {
            if (!_entries.TryGetValue(flight.Ratio, out var entry)
                || !ReferenceEquals(entry.Flight, flight)
                || _controlState == SpriteAssetManagerControlState.Disposed
                || (_controlState == SpriteAssetManagerControlState.EpochExhausted && !flight.Started))
            {
                return false;
            }
            _jsonFoundCharge = jsonFound;
            _metadataCharge = metadata;
            _pngFoundCharge = pngFound;
            _workingCharge = working;
            snapshot = SnapshotLocked(phase, flight.Ratio, foundRetained, nextWaiterStarted: false);
        }
        InvokeMemoryObserver(snapshot);
        return true;
    }

    private void InvokeTestHook(Action? hook)
    {
        if (hook is null) return;
        try { hook(); }
        catch (Exception exception) { CaptureAssetCallbackFault(exception); }
    }

    private void ClearFoundCharge(SpritePixelRatio ratio, bool isJson)
    {
        SpriteAssetMemorySnapshot snapshot;
        lock (_gate)
        {
            if (isJson) _jsonFoundCharge = 0; else _pngFoundCharge = 0;
            snapshot = SnapshotLocked(SpriteAssetBuildPhase.Cleanup, ratio, foundRetained: false, nextWaiterStarted: false);
        }
        InvokeMemoryObserver(snapshot);
    }

    private void ClearTemporaryCharges(SpritePixelRatio ratio, bool nextWaiterStarted = false)
    {
        SpriteAssetMemorySnapshot snapshot;
        lock (_gate)
        {
            _jsonFoundCharge = 0;
            _metadataCharge = 0;
            _pngFoundCharge = 0;
            _workingCharge = 0;
            snapshot = SnapshotLocked(SpriteAssetBuildPhase.Cleanup, ratio, foundRetained: false, nextWaiterStarted);
        }
        InvokeMemoryObserver(snapshot);
    }

    private void ReleaseRetainedLocked(SpritePixelRatio ratio, Entry entry)
    {
        if (entry.RetainedCharge == 0) return;
        if (_totalRetainedCharge < entry.RetainedCharge)
            throw new InvalidOperationException("Sprite retained charge invariant was violated.");
        _totalRetainedCharge = checked(_totalRetainedCharge - entry.RetainedCharge);
        entry.RetainedCharge = 0;
    }

    private SpriteAssetMemorySnapshot SnapshotLocked(SpriteAssetBuildPhase phase, SpritePixelRatio ratio, bool foundRetained, bool nextWaiterStarted) =>
        new(phase, ratio, foundRetained, _jsonFoundCharge, _metadataCharge, _pngFoundCharge, _workingCharge,
            _entries.Values.Sum(entry => entry.RetainedCharge), _jsonFoundCharge + _metadataCharge + _pngFoundCharge + _workingCharge + _totalRetainedCharge, nextWaiterStarted);

    private void ReportMemoryLocked(SpriteAssetBuildPhase phase, SpritePixelRatio ratio, bool foundRetained, bool nextWaiterStarted)
    {
        var observer = _options.MemoryObserver;
        if (observer is null) return;
        // This helper is only called under the manager gate. Capture and dispatch
        // is deferred by QueueMemoryNotification to keep callbacks outside it.
        var snapshot = SnapshotLocked(phase, ratio, foundRetained, nextWaiterStarted);
        _ = Task.Run(() => InvokeMemoryObserver(snapshot));
    }

    private void InvokeMemoryObserver(SpriteAssetMemorySnapshot snapshot)
    {
        try { _options.MemoryObserver?.Invoke(snapshot); }
        catch (Exception exception) { CaptureAssetCallbackFault(exception); }
    }

    private void TransitionToDisposedLocked()
    {
        _controlState = SpriteAssetManagerControlState.Disposed;
    }

    private bool TransitionEpochExhaustedLocked()
    {
        if (_controlState != SpriteAssetManagerControlState.Active) return false;
        _controlState = SpriteAssetManagerControlState.EpochExhausted;
        _controlSequence++;
        _controlQueue.Enqueue(ControlWork.ForDiagnostic(new SpriteAssetDiagnostic(
            new StyleDiagnostic(StyleErrorCode.InvalidValue, "sprite", "sprite failure epoch exhausted", RecoveryScope.Feature, DiagnosticDisposition.SkipLabel),
            null, null, null, null)));
        _controlQueue.Enqueue(ControlWork.ForEvent(new SpriteAssetManagerControlEventEnvelope(
            SpriteAssetManagerControlEventKind.EpochExhausted, _controlSequence, _revision)));
        return MarkDispatcherStartLocked();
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
                if (work.Diagnostic is not null) InvokeDiagnostic(work.Diagnostic);
                else if (work.Envelope is not null) InvokeControl(work.Envelope);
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

    private void InvokeDiagnostic(SpriteAssetDiagnostic diagnostic)
    {
        try { _options.DiagnosticSink?.RecordState(diagnostic); }
        catch (Exception exception) { CaptureAssetCallbackFault(exception); }
    }

    private void InvokeControl(SpriteAssetManagerControlEventEnvelope envelope)
    {
        try { _options.ControlCallback?.Invoke(envelope); }
        catch (Exception exception) { CaptureAssetCallbackFault(exception); }
    }

    private void InvokeCallback(Action? callback, bool isDispose)
    {
        if (callback is null) return;
        try { callback(); }
        catch (Exception exception)
        {
            if (isDispose) CaptureDisposeCallbackFault(exception); else CaptureAssetCallbackFault(exception);
        }
    }

    private void CaptureAssetCallbackFault(Exception exception)
    {
        lock (_gate) _assetCallbackFault ??= new SpriteCallbackFault(SafeMessage(exception), exception);
    }

    private void CaptureDisposeCallbackFault(Exception exception)
    {
        lock (_gate) _disposeCallbackFault ??= new SpriteCallbackFault(SafeMessage(exception), exception);
    }

    private static FailureInfo FailureInfoFromException(Exception exception) =>
        new(SafeMessage(exception), exception is OperationCanceledException ? null : exception);

    private static string SafeMessage(Exception exception)
    {
        try
        {
            var message = exception.Message;
            return !string.IsNullOrWhiteSpace(message) && message == message.Trim() ? message : "resolver exception";
        }
        catch { return "resolver exception"; }
    }

    private sealed class Flight
    {
        internal MapRetry.Demand? Demand;
        internal Flight(SpritePixelRatio ratio, SpriteAtlasIdentity identity, TaskCompletionSource<SpriteLoadResult>? previous)
        {
            Ratio = ratio;
            Identity = identity;
            Source = previous ?? new TaskCompletionSource<SpriteLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal SpritePixelRatio Ratio { get; }
        internal SpriteAtlasIdentity Identity { get; }
        internal TaskCompletionSource<SpriteLoadResult> Source { get; }
        internal bool Started;
        internal MapRetry.Attempt? Attempt;
        internal Task<SpriteLoadResult> Task => Source.Task;
    }

    private enum EntryState { Pending, Ready, TerminalFailure, TransientFailure }

    // Carry saved failures, not the old manager's tasks, cancellation or callbacks.
    internal void InheritRetries(SpriteAssetManager previous)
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
                    AssetIdentity = prior.AssetIdentity,
                });
                retry.Resume(_lifetime.Token, () => InvokeCallback(_options.InvalidateCallback, isDispose: false));
            }
        }
    }

    private sealed class Entry
    {
        internal Entry(SpriteAtlasIdentity identity) => Identity = identity;
        internal Entry(Flight flight)
        {
            Retry = flight.Demand;
            Flight = flight;
            FlightTcs = flight.Source;
            Identity = flight.Identity;
            State = EntryState.Pending;
        }
        internal EntryState State;
        internal bool Seen;
        internal MapRetry.Demand? Retry;
        internal Flight? Flight;
        internal TaskCompletionSource<SpriteLoadResult>? FlightTcs;
        internal SpriteAtlas? Atlas;
        internal SpriteAssetIdentity? AssetIdentity;
        internal FailureInfo? Failure;
        internal StyleAssetRetryDisposition? RetryDisposition;
        internal bool IsNotFound;
        internal ulong? FailureEpoch;
        internal long RetainedCharge;
        internal bool CallbackCaptured;
        internal SpriteAtlasIdentity Identity;
    }

    private sealed record PendingCompletion(TaskCompletionSource<SpriteLoadResult> Source, SpriteAtlasIdentity Identity);

    private sealed record ControlWork(
        SpriteAssetManagerControlEventEnvelope? Envelope,
        SpriteAssetDiagnostic? Diagnostic,
        TaskCompletionSource? Delivered)
    {
        internal static ControlWork ForEvent(SpriteAssetManagerControlEventEnvelope envelope, TaskCompletionSource? delivered = null) => new(envelope, null, delivered);
        internal static ControlWork ForDiagnostic(SpriteAssetDiagnostic diagnostic) => new(null, diagnostic, null);
    }
}
