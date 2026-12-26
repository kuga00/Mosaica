using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    /// <summary>Identifies the StyleUri property for Avalonia bindings.</summary>
    public static readonly StyledProperty<Uri?> StyleUriProperty =
        AvaloniaProperty.Register<MapControl, Uri?>(nameof(StyleUri));
    /// <summary>Identifies the StyleLoadOptions property for Avalonia bindings.</summary>
    public static readonly StyledProperty<MapStyleLoadOptions?> StyleLoadOptionsProperty =
        AvaloniaProperty.Register<MapControl, MapStyleLoadOptions?>(nameof(StyleLoadOptions));

    /// <summary>Style document URI to load. Set to null to clear a URI-based style request.</summary>
    public Uri? StyleUri { get => GetValue(StyleUriProperty); set => SetValue(StyleUriProperty, value); }
    /// <summary>Options for loading StyleUri. Replacing the options reloads the style only while a URI-based request is active.</summary>
    public MapStyleLoadOptions? StyleLoadOptions
    {
        get => GetValue(StyleLoadOptionsProperty);
        set => SetValue(StyleLoadOptionsProperty, value);
    }

    /// <summary>The last style applied to the map, or null before the first application or after disposal begins.</summary>
    /// <remarks>Read this property on the UI thread. The style retains its original layer and source names.
    /// The value describes the last applied style and may differ from the currently displayed map.</remarks>
    public MapStyle? AppliedMapStyle
    {
        get
        {
            EnsureUiThread();
            return _appliedMapStyle;
        }
    }

    private MapStyle? _appliedMapStyle;
    private StyleEntryInput? _styleEntryInput;
    private MapStyleRequest? _styleRequest;
    private Guid? _latestStyleEntryRequest;
    private bool _styleInputApplied;
    private readonly HashSet<Task> _styleEntryTasks = [];
    private MapModel? _styleEntryModel;
    private IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? _registeredMarkerImages;
    internal IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? RegisteredMarkerImagesForTesting =>
        _registeredMarkerImages;
    private OwnedMapContent? _styleEntryContent;
    private Size? _styleEntryArrangedSize;
    internal StyleEntryFailure? LatestStyleEntryFailure { get; private set; }
    internal MapModel? StyleEntryModelForTesting => _styleEntryModel;
    internal AvaloniaMapPresentationAdapter? StyleEntryAdapterForTesting => _presentationAdapter;
    internal bool IsDesiredStyleEntryContent(MapContent content) => ReferenceEquals(_styleEntryModel?.Snapshot.Content, content);
    internal Func<Uri?, Task>? BeforeStyleEntryPublicationForTesting { get; set; }
    internal int StyleEntryPendingWorkForTesting { get { lock (_styleEntryTasks) return _styleEntryTasks.Count; } }
    internal bool StyleEntryWaitingForViewportForTesting => _styleRequest?.Prepared is not null;

    /// <summary>The map owned by this control. The caller does not start or dispose it.</summary>
    public MapModel Map
    {
        get
        {
            EnsureUiThread();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return GetOrCreateStyleEntryModel(_styleEntryArrangedSize ?? Bounds.Size);
        }
    }

    private MapModel GetOrCreateStyleEntryModel(Size size)
    {
        if (_styleEntryModel is { } existing) return existing;
        var viewport = new MapViewport(size.Width, size.Height, GetRenderScaling());
        var camera = new MapCamera(Center, Zoom);
        var model = new MapModel(CreatePresentationAdapter(), camera, viewport);
        model.BindOwnedOverlays(overlays =>
        {
            EnsureUiThread();
            _registeredMarkerImages = SkiaMarkerAdornments.Prepare(overlays);
        }, HitTestDisplayedOverlays);
        model.AdapterApplyFailed += (_, snapshot) => ObserveMapLoadResult(snapshot, MapLoadState.Failed,
            [new(MapLoadFailureKind.Rendering)], () => ReferenceEquals(model.Snapshot, snapshot));
        model.SetLoadStatus(LoadState, LoadFailures);
        _styleEntryModel = model;
        _styleAppliedCamera = camera;
        return model;
    }

    /// <summary>Applies a parsed style on the UI thread, replacing the current style request.</summary>
    /// <param name="style">The style to show, from <see cref="MapStyle.LoadAsync"/>, <see cref="MapStyle.LoadFileAsync"/> or <see cref="MapStyle.Parse"/>.</param>
    /// <exception cref="ArgumentNullException">The style is null.</exception>
    /// <exception cref="ObjectDisposedException">The control has been disposed.</exception>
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
        if (!StartStyleRequestIfReady(_styleEntryArrangedSize ?? Bounds.Size)) ClearLoadNotification();
    }

    private void ResumeOrStartStyleEntry(Size size)
    {
        _styleEntryArrangedSize = size;
        if (size.Width <= 0 || size.Height <= 0) return;
        if (_styleRequest is { Prepared: { } candidate } request && IsCurrentStyleRequest(request))
        {
            request.Prepared = null;
            var result = FinishStyleEntry(request, candidate, null);
            if (result.Unused is { } unused) TrackStyleTask(CloseStyleContentAsync(unused));
            if (result.Start is { } start) TrackStyleTask(ObserveStyleStartAsync(request.Id, start));
        }
        else StartStyleRequestIfReady(size);
    }

    private bool StartStyleRequestIfReady(Size size)
    {
        if (_disposed || _styleInputApplied || _styleRequest is not null || _styleEntryInput is not { } input
            || !this.IsAttachedToVisualTree() || size.Width <= 0 || size.Height <= 0) return false;
        var request = new MapStyleRequest(input);
        _styleRequest = request;
        _latestStyleEntryRequest = request.Id;
        SetStyleLoadStatus(MapLoadState.Loading, []);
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
        if (request.Prepared is { } prepared)
        {
            request.Prepared = null;
            TrackStyleTask(CloseStyleContentAsync(prepared));
            return;
        }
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
                await ObserveStyleStartAsync(request.Id, start).ConfigureAwait(false);
        }
        finally
        {
            if (candidate is not null) await CloseStyleContentAsync(candidate).ConfigureAwait(false);
            request.Cancel.Dispose();
        }
    }

    private async Task ObserveStyleStartAsync(Guid requestId, Task start)
    {
        try { await start.ConfigureAwait(false); }
        catch (Exception ex) when (!MapStyle.IsFatal(ex))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (requestId == _latestStyleEntryRequest && !_disposed && this.IsAttachedToVisualTree())
                    RecordStyleEntryFailure(requestId, ex, MapLoadFailureKind.Rendering);
            });
        }
    }

    private (OwnedMapContent? Unused, Task? Start) FinishStyleEntry(MapStyleRequest request,
        OwnedMapContent? candidate, Exception? fault)
    {
        if (!IsCurrentStyleRequest(request)) return (candidate, null);
        var size = _styleEntryArrangedSize ?? Bounds.Size;
        if (fault is null && candidate is not null && _styleEntryModel?.Snapshot.IsRunning != true
            && (size.Width <= 0 || size.Height <= 0))
        {
            request.Prepared = candidate;
            return (null, null);
        }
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
            var model = GetOrCreateStyleEntryModel(size);
            if (!model.Snapshot.IsRunning)
            {
                var camera = new MapCamera(Center, Zoom);
                model.SetViewport(new(size.Width, size.Height, GetRenderScaling()));
                model.SetCamera(camera);
                _styleAppliedCamera = camera;
            }
            _loadContent = candidate.Content;
            model.SetContent(candidate.Content);
            _appliedMapStyle = candidate.Style;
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
        if (fault is MapStylePreparationFailure { UndefinedSources: { } undefinedSources })
        {
            QueueLoadNotification(id, MapLoadState.Failed, undefinedSources);
            return;
        }
        var classification = fault switch
        {
            MapStylePreparationFailure preparation => preparation.Kind,
            MapStyleLoadException { SourceFailure: { } plan } => plan.Kind,
            _ => fallback,
        };
        var problem = classification == MapLoadFailureKind.Rendering
            ? MapLoadProblem.Unspecified : MapLoadProblemClassifier.Classify(fault);
        QueueLoadNotification(id, MapLoadState.Failed, [new(classification, detail.SourceId, problem)]);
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
        _registeredMarkerImages = null;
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
        internal OwnedMapContent? Prepared { get; set; }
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
