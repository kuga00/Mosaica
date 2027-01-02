using Mosaica.Control;

namespace Mosaica.Hosting.Skia;

internal sealed record MapStyleRequest(MapStyle? Style, Uri? Uri, MapStyleLoadOptions? Options)
{
    internal async ValueTask<OwnedMapContent> PrepareAsync(CancellationToken token)
    {
        var style = Style ?? await MapStyle.LoadAsync(Uri!, Options, token).ConfigureAwait(false);
        return await style.BuildContentAsync(token).ConfigureAwait(false);
    }
}

// Entry points and posted actions are serialized by the hosting UI dispatcher.
internal sealed class MapStyleEntry(
    MapModel model, Action<Action> post, Func<bool> canStart, Func<ValueTask> startModel, Action<Exception> reportFault,
    Func<MapStyleRequest, CancellationToken, ValueTask<OwnedMapContent>>? prepare = null)
{
    private sealed class Request(MapStyleRequest input)
    {
        internal MapStyleRequest Input { get; } = input;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task CancellationFinished { get; set; } = Task.CompletedTask;
        internal bool PreparationFinished { get; set; }
        internal OwnedMapContent? Prepared { get; set; }
        internal MapContent? Applied { get; set; }
    }

    private readonly Queue<Action> _notifications = new();
    private readonly HashSet<Task> _work = [];
    private MapStyleRequest? _pending;
    private Request? _current;
    private OwnedMapContent? _owned;
    private MapCamera _camera = model.Camera;
    private MapLoadState? _notifiedState;
    private IReadOnlyList<MapLoadFailure> _notifiedFailures = [];
    private bool _drainScheduled;
    private bool _closing;
    private Task? _close;

    internal MapStyle? AppliedStyle => _closing ? null : _owned?.Style;

    internal void SetStyle(MapStyle? style) => SetRequest(style is null ? null : new(style, null, null));
    internal void SetStyle(Uri? uri, MapStyleLoadOptions? options) =>
        SetRequest(uri is null ? null : new(null, uri, options));

    private void SetRequest(MapStyleRequest? input)
    {
        if (_closing) return;
        CancelRequest();
        _pending = input;
        Resume();
        if (_current is null) ClearStatus();
    }

    internal void Resume()
    {
        if (_closing || !canStart()) return;
        if (_pending is { } input)
        {
            _pending = null;
            var request = new Request(input);
            _current = request;
            model.SetLoadStatus(MapLoadState.Loading, []);
            QueueLoad(request, MapLoadState.Loading, []);
            Track(PrepareAsync(request, input));
        }
        else if (_current is { Prepared: { } candidate } request)
        {
            request.Prepared = null;
            Track(ApplyAsync(request, candidate));
        }
    }

    // The view left the screen. An unfinished request starts over at the next Resume.
    // An applied style stays and reports its load result again when it is drawn again.
    internal void Suspend()
    {
        if (_closing) return;
        var request = _current;
        var pending = _pending;
        if (request is { PreparationFinished: false } or { Prepared: not null }) pending = request.Input;
        CancelRequest();
        _pending = pending;
        if (request?.Applied is { } content)
            _current = new Request(request.Input) { PreparationFinished = true, Applied = content };
        ClearStatus();
    }

    private async Task PrepareAsync(Request request, MapStyleRequest input)
    {
        OwnedMapContent? candidate = null;
        Exception? failure = null;
        try
        {
            var token = request.Cancellation.Token;
            candidate = await Task.Run(async () => await (prepare is null
                ? input.PrepareAsync(token) : prepare(input, token)).ConfigureAwait(false), token).ConfigureAwait(false);
        }
        catch (Exception error) when (!MapStyle.IsFatal(error)) { failure = error; }

        try
        {
            await OnUiAsync(() =>
            {
                request.PreparationFinished = true;
                if (!IsCurrent(request)) return;
                if (failure is not null)
                    RecordFailure(request, failure, MapLoadFailureKind.Style);
                else
                {
                    request.Prepared = candidate;
                    candidate = null;
                    Resume();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (candidate is not null) await CloseContentAsync(candidate).ConfigureAwait(false);
            await IgnoreFaultAsync(request.CancellationFinished).ConfigureAwait(false);
            request.Cancellation.Dispose();
        }
    }

    private async Task ApplyAsync(Request request, OwnedMapContent candidate)
    {
        try
        {
            if (!model.Snapshot.IsRunning) _camera = model.Camera;
            model.SetContent(candidate.Content);
            request.Applied = candidate.Content;
            var previous = _owned;
            _owned = candidate;
            if (previous is not null) Track(Task.Run(() => CloseContentAsync(previous)));
            await startModel().ConfigureAwait(false);
        }
        catch (Exception error) when (!MapStyle.IsFatal(error))
        {
            if (request.Applied is null) await CloseContentAsync(candidate).ConfigureAwait(false);
            await OnUiAsync(() => RecordFailure(request, error, MapLoadFailureKind.Rendering)).ConfigureAwait(false);
        }
    }

    private void CancelRequest()
    {
        _pending = null;
        var request = _current;
        _current = null;
        if (request is null) return;
        if (!request.PreparationFinished) request.CancellationFinished = request.Cancellation.CancelAsync();
        if (request.Prepared is { } prepared)
        {
            request.Prepared = null;
            Track(Task.Run(() => CloseContentAsync(prepared)));
        }
    }

    private void RecordFailure(Request request, Exception error, MapLoadFailureKind fallback)
    {
        if (!IsCurrent(request) || error is OperationCanceledException) return;
        if (error is MapStylePreparationFailure { UndefinedSources: { } undefinedSources })
        {
            QueueLoad(request, MapLoadState.Failed, undefinedSources);
            return;
        }
        var (kind, source) = error switch
        {
            MapStylePreparationFailure preparation => (preparation.Kind, preparation.SourceId),
            MapStyleLoadException { SourceFailure: { } plan } => (plan.Kind, plan.SourceId),
            _ => (fallback, null),
        };
        var problem = kind == MapLoadFailureKind.Rendering
            ? MapLoadProblem.Unspecified : MapLoadProblemClassifier.Classify(error);
        QueueLoad(request, MapLoadState.Failed, [new(kind, source, problem)]);
    }

    internal void ReportDraw(MapSnapshot snapshot, IReadOnlyList<MapLoadFailure>? failures, Func<bool> isCurrent)
    {
        if (failures is null) return;
        ReportResult(snapshot, failures.Count == 0 ? MapLoadState.Loaded : MapLoadState.PartiallyLoaded,
            failures, isCurrent);
    }

    internal void ReportDrawFailure(MapSnapshot snapshot, Func<bool> isCurrent, IReadOnlyList<MapLoadFailure>? failures = null) =>
        ReportResult(snapshot, MapLoadState.Failed, failures ?? [new(MapLoadFailureKind.Rendering)], isCurrent);

    private void ReportResult(MapSnapshot snapshot, MapLoadState state, IReadOnlyList<MapLoadFailure> failures,
        Func<bool> isCurrent)
    {
        if (_current is not { Applied: { } content } request || !ReferenceEquals(content, snapshot.Content)) return;
        QueueLoad(request, state, failures, () => ReferenceEquals(content, model.Snapshot.Content) && isCurrent());
    }

    internal void ObserveCamera(MapCamera camera)
    {
        if (_closing || camera == _camera) return;
        var args = new MapCameraChangedEventArgs(_camera, camera);
        _camera = camera;
        Enqueue(() => model.PublishCameraChanged(args, () => !_closing, ObserveFault));
    }

    private bool IsCurrent(Request request) => !_closing && ReferenceEquals(_current, request);

    private void QueueLoad(Request request, MapLoadState state, IReadOnlyList<MapLoadFailure> failures,
        Func<bool>? isPresentationCurrent = null)
    {
        IReadOnlyList<MapLoadFailure> reasons = failures.Count == 0 ? [] : Array.AsReadOnly(failures.ToArray());
        Enqueue(() =>
        {
            if (!IsCurrentNotification()) return;
            model.SetLoadStatus(state, reasons);
            if (_notifiedState == state && SameFailures(_notifiedFailures, reasons)) return;
            _notifiedState = state;
            _notifiedFailures = reasons;
            model.PublishLoadStateChanged(new(state, reasons), IsCurrentNotification, ObserveFault);
        });

        bool IsCurrentNotification() => IsCurrent(request) && (isPresentationCurrent?.Invoke() ?? true);
    }

    private static bool SameFailures(IReadOnlyList<MapLoadFailure> first, IReadOnlyList<MapLoadFailure> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => pair.First.Kind == pair.Second.Kind
            && pair.First.SourceId == pair.Second.SourceId && pair.First.Problem == pair.Second.Problem);

    private void Enqueue(Action notification)
    {
        _notifications.Enqueue(notification);
        if (_drainScheduled) return;
        _drainScheduled = true;
        post(() =>
        {
            try { while (_notifications.TryDequeue(out var next)) next(); }
            finally { _drainScheduled = false; }
        });
    }

    private bool ObserveFault(Exception error)
    {
        if (MapStyle.IsFatal(error)) return false;
        if (!_closing)
        {
            try { reportFault(error); }
            catch (Exception fault) when (!MapStyle.IsFatal(fault)) { }
        }
        return true;
    }

    private Task OnUiAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task;
    }

    private void Track(Task task)
    {
        lock (_work) _work.Add(task);
        _ = task.ContinueWith(done =>
        {
            lock (_work) _work.Remove(done);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ClearStatus()
    {
        _notifiedState = null;
        _notifiedFailures = [];
        model.SetLoadStatus(null, []);
    }

    internal Task CloseAsync()
    {
        if (_closing) return _close!;
        _closing = true;
        CancelRequest();
        ClearStatus();
        _notifications.Clear();
        Task[] work;
        lock (_work) work = _work.ToArray();
        return _close = FinishCloseAsync(work);
    }

    private async Task FinishCloseAsync(Task[] work)
    {
        await IgnoreFaultAsync(Task.WhenAll(work)).ConfigureAwait(false);
        await IgnoreFaultAsync(model.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_owned is { } owned) await CloseContentAsync(owned).ConfigureAwait(false);
    }

    private static Task CloseContentAsync(OwnedMapContent content) => IgnoreFaultAsync(content.DisposeAsync().AsTask());

    private static async Task IgnoreFaultAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (!MapStyle.IsFatal(error)) { }
    }
}
