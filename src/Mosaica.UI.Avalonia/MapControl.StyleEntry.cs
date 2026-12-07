using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    public static readonly StyledProperty<Uri?> StyleUriProperty =
        AvaloniaProperty.Register<MapControl, Uri?>(nameof(StyleUri));
    public static readonly StyledProperty<MapStyleLoadOptions?> StyleLoadOptionsProperty =
        AvaloniaProperty.Register<MapControl, MapStyleLoadOptions?>(nameof(StyleLoadOptions));

    public Uri? StyleUri { get => GetValue(StyleUriProperty); set => SetValue(StyleUriProperty, value); }
    public MapStyleLoadOptions? StyleLoadOptions
    {
        get => GetValue(StyleLoadOptionsProperty);
        set => SetValue(StyleLoadOptionsProperty, value);
    }

    private StyleEntryInput? _styleEntryInput;
    private MapStyleRequest? _styleRequest;
    private Guid? _latestStyleEntryRequest;
    private bool _styleInputApplied;
    private readonly HashSet<Task> _styleEntryTasks = [];
    private MapModel? _styleEntryModel;
    private OwnedMapContent? _styleEntryContent;
    internal StyleEntryFailure? LatestStyleEntryFailure { get; private set; }
    internal MapModel? StyleEntryModelForTesting => _styleEntryModel;
    internal AvaloniaMapPresentationAdapter? StyleEntryAdapterForTesting => _presentationAdapter;
    internal bool IsDesiredStyleEntryContent(MapContent content) => ReferenceEquals(_styleEntryModel?.Snapshot.Content, content);
    internal Func<Uri?, Task>? BeforeStyleEntryPublicationForTesting { get; set; }
    internal int StyleEntryPendingWorkForTesting { get { lock (_styleEntryTasks) return _styleEntryTasks.Count; } }

    public void SetMapStyle(MapStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        EnsureUiThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        SetStyleEntryInput(new(style, null, null));
    }

    private void OnStyleUriChanged()
    {
        if (_disposed) return;
        if (StyleUri is { } uri) SetStyleEntryInput(new(null, uri, StyleLoadOptions));
        else if (_styleEntryInput?.Uri is not null) SetStyleEntryInput(null);
    }

    private void OnStyleLoadOptionsChanged()
    {
        if (!_disposed && _styleEntryInput?.Uri is { } uri)
            SetStyleEntryInput(new(null, uri, StyleLoadOptions));
    }

    private void SetStyleEntryInput(StyleEntryInput? input)
    {
        CancelStyleRequest(clearLoadState: false);
        _styleEntryInput = input;
        _styleInputApplied = false;
        if (!StartStyleRequestIfReady(Bounds.Size)) ClearLoadNotification();
    }

    private bool StartStyleRequestIfReady(Size size)
    {
        if (_disposed || _styleInputApplied || _styleRequest is not null || _styleEntryInput is not { } input
            || !this.IsAttachedToVisualTree() || size.Width <= 0 || size.Height <= 0) return false;
        var request = new MapStyleRequest(input);
        _styleRequest = request;
        _latestStyleEntryRequest = request.Id;
        LoadState = MapLoadState.Loading;
        LoadFailures = [];
        QueueLoadNotification(request.Id, MapLoadState.Loading, []);
        TrackStyleTask(PrepareStyleEntryAsync(request));
        return true;
    }

    private void CancelStyleRequest(bool clearLoadState = true)
    {
        var request = _styleRequest;
        _styleRequest = null;
        _latestStyleEntryRequest = null;
        _loadContent = null;
        if (clearLoadState) ClearLoadNotification();
        if (request is null) return;
        try { request.Cancel.Cancel(); }
        catch (AggregateException) { /* The generation is already invalidated. */ }
    }

    private bool IsCurrentStyleRequest(MapStyleRequest request) => !_disposed &&
        this.IsAttachedToVisualTree() && ReferenceEquals(request, _styleRequest);

    private async Task PrepareStyleEntryAsync(MapStyleRequest request)
    {
        OwnedMapContent? candidate = null;
        Exception? fault = null;
        try
        {
            var token = request.Cancel.Token;
            candidate = await Task.Run(async () =>
            {
                var input = request.Input;
                var style = input.Style ?? await MapStyle.LoadAsync(input.Uri!, input.Options, token).ConfigureAwait(false);
                return await style.BuildContentAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!MapStyle.IsFatal(ex)) { fault = ex; }

        try
        {
            if (BeforeStyleEntryPublicationForTesting is { } beforePublication)
                await beforePublication(request.Input.Uri).ConfigureAwait(false);
            var outcome = await Dispatcher.UIThread.InvokeAsync(() => FinishStyleEntry(request, candidate, fault));
            candidate = outcome.Unused;
            if (outcome.Start is { } start)
            {
                try { await start.ConfigureAwait(false); }
                catch (Exception ex) when (!MapStyle.IsFatal(ex))
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (request.Id == _latestStyleEntryRequest && !_disposed && this.IsAttachedToVisualTree())
                            RecordStyleEntryFailure(request.Id, ex, MapLoadFailureKind.Rendering);
                    });
                }
            }
        }
        finally
        {
            if (candidate is not null) await CloseStyleContentAsync(candidate).ConfigureAwait(false);
            request.Cancel.Dispose();
        }
    }

    private (OwnedMapContent? Unused, Task? Start) FinishStyleEntry(MapStyleRequest request,
        OwnedMapContent? candidate, Exception? fault)
    {
        if (!IsCurrentStyleRequest(request)) return (candidate, null);
        _styleRequest = null;
        // Do not repeatedly retry a failure on subsequent layout passes.
        _styleInputApplied = true;
        if (fault is not null)
        {
            RecordStyleEntryFailure(request.Id, fault, MapLoadFailureKind.Style);
            return (candidate, null);
        }
        if (candidate is null) return (null, null);

        try
        {
            var model = _styleEntryModel;
            if (model is null)
            {
                var viewport = new MapViewport(Bounds.Width, Bounds.Height, GetRenderScaling());
                var camera = new MapCamera(Center, Zoom);
                model = new MapModel(CreatePresentationAdapter(), camera, viewport);
                _styleEntryModel = model;
                _styleAppliedCamera = camera;
                model.AdapterApplyFailed += (_, snapshot) => ObserveMapLoadResult(snapshot, MapLoadState.Failed,
                    [new(MapLoadFailureKind.Rendering)], () => ReferenceEquals(model.Snapshot, snapshot));
            }
            _loadContent = candidate.Content;
            model.SetContent(candidate.Content);
            var previous = _styleEntryContent;
            _styleEntryContent = candidate;
            LatestStyleEntryFailure = null;
            if (previous is not null) TrackStyleTask(Task.Run(() => CloseStyleContentAsync(previous)));
            return (null, model.Snapshot.IsRunning ? null : model.StartAsync().AsTask());
        }
        catch (Exception ex) when (!MapStyle.IsFatal(ex))
        {
            RecordStyleEntryFailure(request.Id, ex, MapLoadFailureKind.Rendering);
            return (ReferenceEquals(_styleEntryContent, candidate) ? null : candidate, null);
        }
    }

    private void RecordStyleEntryFailure(Guid id, Exception fault, MapLoadFailureKind fallback)
    {
        var detail = StyleEntryFailure.From(id, fault);
        LatestStyleEntryFailure = detail;
        if (fault is OperationCanceledException) return;
        var classification = fault switch
        {
            MapStylePreparationFailure preparation => preparation.Kind,
            MapStyleLoadException { SourceFailure: { } plan } => plan.Kind,
            _ => fallback,
        };
        QueueLoadNotification(id, MapLoadState.Failed, [new(classification, detail.SourceId)]);
    }

    private void TrackStyleTask(Task task)
    {
        lock (_styleEntryTasks) _styleEntryTasks.Add(task);
        _ = task.ContinueWith(finished =>
        {
            lock (_styleEntryTasks) _styleEntryTasks.Remove(finished);
            if (finished.IsFaulted) Interlocked.CompareExchange(ref _disposeFault, finished.Exception, null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task DisposeStyleEntryAsync()
    {
        Task[] tasks;
        lock (_styleEntryTasks) tasks = _styleEntryTasks.ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception ex) { Interlocked.CompareExchange(ref _disposeFault, ex, null); }
        var model = Interlocked.Exchange(ref _styleEntryModel, null);
        if (model is not null)
        {
            try { await model.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Interlocked.CompareExchange(ref _disposeFault, ex, null); }
        }
        if (Interlocked.Exchange(ref _styleEntryContent, null) is { } content)
            await CloseStyleContentAsync(content).ConfigureAwait(false);
    }

    private async Task CloseStyleContentAsync(OwnedMapContent content)
    {
        try { await content.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Interlocked.CompareExchange(ref _disposeFault, ex, null); }
    }

    private sealed record StyleEntryInput(MapStyle? Style, Uri? Uri, MapStyleLoadOptions? Options);
    private sealed class MapStyleRequest(StyleEntryInput input)
    {
        internal StyleEntryInput Input { get; } = input;
        internal CancellationTokenSource Cancel { get; } = new();
        internal Guid Id { get; } = Guid.NewGuid();
    }

    internal sealed record StyleEntryFailure(Guid Request, string? SourceId, Exception Cause)
    {
        private static StyleEntryFailure Create(Guid id, Exception error) => error switch
        {
            MapStylePreparationFailure preparation => new(id, preparation.SourceId, preparation.InnerException ?? preparation),
            MapStyleLoadException { SourceFailure: { } plan } => new(id, plan.SourceId, plan.InnerException ?? plan),
            MapStyleLoadException style => new(id, null, style.Cause),
            _ => new(id, null, error),
        };

        internal static StyleEntryFailure From(Guid id, Exception error) => Create(id, error);
    }
}
