using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using MapFrameInvalidatedEventArgs = Mosaica.Control.MapFrameInvalidatedEventArgs;

namespace Mosaica.UI.Wpf;

internal sealed class WpfMapAdapter : IMapPresentationAdapter, IMapWheelStepInputAdapter, IMapTouchCameraInputAdapter, IMapZoomRangeInputAdapter
{
    private readonly WpfMap _view;
    private readonly Dispatcher _dispatcher;
    private readonly MultiSourceMapSession _session;
    private readonly WpfOverlayLayer _overlays;
    private MapSnapshot? _applied;
    private MapContent? _configuredContent;
    private Submission? _submitted;
    private bool _panDeferred;
    private RenderRequest? _pending;
    private RenderedMap? _visible;
    private ViewportSnapshot? _displayedViewport;
    private CancellationToken _presentationToken;
    private RenderedMap? _deferredFill;
    private long? _fillSequence;
    private Task _worker = Task.CompletedTask;
    private (long Generation, long Submission)? _retried;
    private volatile bool _running;
    private bool _acquiring;
    private bool _applyPending;
    private bool _disposed;
    private int _notificationPosted;
    private int _drawing;
    private ulong _inputSequence;

    internal WpfMapAdapter(WpfMap view, MapCamera camera, MapViewport viewport)
    {
        _view = view;
        _dispatcher = view.Dispatcher;
        _overlays = new WpfOverlayLayer(view);
        _session = new MultiSourceMapSession(new ViewportSnapshot(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale)),
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                MaxOffscreenReadyTiles = RetainedTileCachePolicy.MaxOffscreenReadyTiles
            },
            enableRetainedTilePresentation: true,
            retainedTilePixelBudget: RetainedTileCachePolicy.TileImageBytes,
            retainedScenePixelBudget: RetainedTileCachePolicy.SceneProtectionBytes);
    }

    public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
    public MapWheelStepInput WheelStepInput { get; } = new();
    public MapTouchCameraInput TouchCameraInput { get; } = new();
    public MapZoomRangeInput ZoomRangeInput { get; } = new();
    internal bool IsDrawing => Volatile.Read(ref _drawing) != 0;
    internal FrameworkElement OverlayVisual => _overlays.Visual;
    internal void PrepareOverlays(IReadOnlyList<MapOverlay> overlays) => _overlays.Prepare(overlays);

    internal ViewportSnapshot? DisplayedViewport(MapSnapshot snapshot) =>
        _running && !_presentationToken.IsCancellationRequested
        && _visible is { } image && snapshot.Content is not null
        && _displayedViewport is { } viewport && image.Range.Visible.Metrics == viewport.Metrics
        && viewport.Metrics == new ViewportMetrics(new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
            snapshot.Viewport.DeviceScale)
            ? viewport : null;

    internal IReadOnlyList<MapOverlay> HitTestOverlays(SKRect clip, double x, double y, double tolerance) =>
        _overlays.HitTest(clip, x, y, tolerance);

    internal void RequestCamera(MapCamera camera) =>
        CameraRequested?.Invoke(this, new MapCameraRequestedEventArgs(camera, ++_inputSequence));

    internal void RequestViewport(MapViewport viewport) =>
        ViewportRequested?.Invoke(this, new MapViewportRequestedEventArgs(viewport, ++_inputSequence));

    internal WheelStepResult? SubmitWheel(WheelStepRequest request) =>
        WheelStepInput.Submit(++_inputSequence, request);

    internal TouchCameraResult? SubmitTouch(TouchCameraRequest request) =>
        TouchCameraInput.Submit(++_inputSequence, request);

    public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        await _dispatcher.InvokeAsync(() => Apply(snapshot, cancellationToken), DispatcherPriority.Normal, cancellationToken).Task
            .ConfigureAwait(false);
    }

    private void Apply(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_disposed || _view.IsClosing || !snapshot.IsRunning
            || !ReferenceEquals(snapshot.Content, _view.Snapshot.Content)) return;

        _presentationToken = cancellationToken;
        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        var content = snapshot.Content;
        if (content is null || _applied is { } applied && applied.Viewport != snapshot.Viewport)
        {
            _view.InvalidateClicks();
            _displayedViewport = null;
        }
        if (_visible is not { } shown || content is null || ReferenceEquals(shown.Content, content))
            _overlays.Update(snapshot, viewport, _view.IsPanning, cancellationToken);
        if (_applied is { } previous && SameMapInputs(previous, snapshot))
        {
            _applied = snapshot;
            // A move there and back can arrive as one unchanged camera. Properties may still hold the value between.
            _view.ObserveCamera(snapshot.Camera);
            return;
        }
        ApplyMap(snapshot, viewport, content);
        _view.ObserveCamera(snapshot.Camera);
    }

    internal static bool SameMapInputs(MapSnapshot first, MapSnapshot second) =>
        first.Camera == second.Camera && first.Viewport == second.Viewport
        && ReferenceEquals(first.Content, second.Content);

    private void ApplyMap(MapSnapshot snapshot, ViewportSnapshot viewport, MapContent? content)
    {
        if (_deferredFill is { } deferred && (deferred.Range.Visible != viewport || !ReferenceEquals(deferred.Content, content)))
            _deferredFill = null;
        if (_fillSequence is not null && _visible is { } basis && basis.Range.Visible.Metrics != viewport.Metrics)
            ClearFill();
        if (content is null)
        {
            _applied = snapshot;
            return;
        }

        // Only the dispatcher changes the session. Retiring branches must wait for capture.
        _panDeferred = _view.IsPanning && !_view.IsTouchSuppressed && CanMoveOnly(viewport, content);
        if (!_acquiring && !_panDeferred) Configure(snapshot, content);
        _applied = snapshot;
        _applyPending = _acquiring && !_panDeferred;
        if (!_running)
        {
            _session.FrameInvalidated += OnInvalidated;
            try { _session.Start(); }
            catch
            {
                _session.FrameInvalidated -= OnInvalidated;
                throw;
            }
            _running = true;
        }

        if (PlaceVisible(content, viewport)) _displayedViewport = viewport;

        if (_panDeferred) return;
        RequestFrame();
    }

    private bool PlaceVisible(MapContent? content, ViewportSnapshot viewport)
    {
        if (_visible is not { } visible || !ReferenceEquals(visible.Content, content)) return false;
        _view.MoveBitmap(ImageTransform(visible.Range.Draw, viewport));
        return true;
    }

    // The camera or size can change while the map is stopped. Its last picture must match them when it returns.
    internal void PlaceStopped(MapSnapshot snapshot)
    {
        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        if (PlaceVisible(snapshot.Content, viewport)) _overlays.Place(viewport);
    }

    internal void EndPan()
    {
        try
        {
            if (_applied is { } applied && (_visible is null || ReferenceEquals(_visible.Content, applied.Content)))
                _overlays.EndPan(applied);
            if (_panDeferred && _applied is { } latest)
                ApplyMap(latest, MapInputInteraction.SnapshotViewport(latest), latest.Content);
            if (!_view.IsPanning && _deferredFill is { } deferred)
            {
                _deferredFill = null;
                Present(deferred);
            }
        }
        catch (Exception error) { _view.ReportFault(error); }
    }

    private bool CanMoveOnly(ViewportSnapshot viewport, MapContent content)
    {
        if (_submitted is not { } last || !ReferenceEquals(content, _configuredContent)
            || last.Visible.Metrics != viewport.Metrics || last.Visible.Camera.Zoom != viewport.Camera.Zoom)
            return false;

        // Measure from the last request, even while its replacement image is still being drawn.
        return !PanBufferViewport.ShouldRequestWhileMoving(last.Visible, viewport, last.Draw.Metrics.LogicalSize);
    }

    private void Configure(MapSnapshot snapshot, MapContent content)
    {
        if (!ReferenceEquals(content, _view.Snapshot.Content)) return;
        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        var draw = PanBufferViewport.Create(snapshot);
        // A smaller margin can mask a resize. Frames for the old visible size cannot complete the new request.
        if (_submitted is { } last && last.Draw == draw && last.Visible.Metrics != viewport.Metrics)
            _session.SetViewportWithCorrelation(draw, default, renewPresentation: true);
        else
            _session.SetViewport(draw);
        if (!ReferenceEquals(_configuredContent, content))
        {
            var bindings = content.Sources.Select(source => new MultiSourceBranchBinding(
                new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId), source.Source)).ToArray();
            _session.SetContentWithCorrelation(content.Style.Style, content.RuntimeBinding, bindings,
                default, OwnedMapContent.Find(content));
            _configuredContent = content;
        }
        _submitted = new Submission(viewport, draw);
        // Returning to the same center may not issue a new frame for this revision.
        if (draw.Metrics != viewport.Metrics && _visible is { } visible
            && ReferenceEquals(visible.Content, content) && IsCurrentComplete(visible, viewport))
            _view.ReportFrame(CurrentMapSnapshot(snapshot), true, visible.Sequence);
    }

    private void OnInvalidated(object? sender, MultiSourceFrameInvalidatedEventArgs args)
    {
        if (Interlocked.Exchange(ref _notificationPosted, 1) != 0) return;
        _dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _notificationPosted, 0);
            if (_running) RequestFrame();
        }, DispatcherPriority.Render);
    }

    private void RequestFrame()
    {
        if (_acquiring) return; // Capture always re-reads the latest request before drawing.
        _pending = CurrentRequest();
        if (_pending is not null && _worker.IsCompleted)
            _worker = RenderLoopAsync();
    }

    private RenderRequest? CurrentRequest()
    {
        if (!_running || _view.IsClosing || _applied is not { Content: { } content } snapshot
            || snapshot.Viewport.Width == 0 || snapshot.Viewport.Height == 0
            || !ReferenceEquals(content, _view.Snapshot.Content) || !ReferenceEquals(content, _configuredContent)
            || _applyPending || _submitted is not { } submitted || _session.GetFrameRequest() is not { } key)
            return null;

        if (submitted.Draw.Metrics != submitted.Visible.Metrics && _visible is { Complete: true } visible
            && visible.Generation == key.Generation && visible.Submission == key.Submission
            && visible.Sequence == key.Sequence)
            return null;

        return new RenderRequest(snapshot, content, submitted, key.Generation, key.Submission, key.Sequence);
    }

    private async Task RenderLoopAsync()
    {
        while (_running && _pending is { } request)
        {
            try
            {
                var image = await AcquireAndDrawAsync(request);
                if (!_running) return;

                if (image is not null)
                {
                    if (_pending is { } pending
                        && pending.Generation == image.Generation && pending.Submission == image.Submission
                        && pending.Sequence <= image.Sequence)
                        _pending = null;
                    Present(image);
                }

                if (_pending == request)
                {
                    // Keep the request until the session can issue a frame. A
                    // subsequent invalidation also wakes this worker at the same camera.
                    var submission = (request.Generation, request.Submission);
                    if (_retried != submission)
                    {
                        _retried = submission;
                        if (!_session.RetryFrameRequest(request.Generation, request.Submission, request.Sequence))
                        {
                            _pending = CurrentRequest();
                            continue;
                        }
                    }
                    return;
                }
            }
            catch (Exception error)
            {
                if (_pending == request) _pending = null;
                if (!_view.IsClosing)
                {
                    if (error is not OperationCanceledException)
                        _view.ReportDrawFailure(request.Snapshot, () => IsCurrent(request));
                    _view.ReportFault(error);
                }
            }
        }
    }

    private async Task<RenderedMap?> AcquireAndDrawAsync(RenderRequest request)
    {
        MultiSourceMapFrame? frame = null;
        bool handedOff = false;
        try
        {
            _acquiring = true;
            try
            {
                FrameLoadObservation? failure = null;
                frame = await Task.Run(() => _session.TryAcquireRequestedFrameWithLoadObservation(
                    request.Generation, request.Submission, value => failure = value));
                if (failure is { } observation)
                    _view.ReportDrawFailure(request.Snapshot, () => IsCurrent(request)
                        && _session.InvalidationSequence == observation.Sequence, observation.Failures);
            }
            finally
            {
                _acquiring = false;
                if (_running)
                {
                    if (_applyPending && _applied is { Content: { } content } latest)
                    {
                        Configure(latest, content);
                        _applyPending = false;
                    }
                    _pending = CurrentRequest();
                }
            }
            if (!_running || frame is null) return null;

            if (frame.Viewport != request.Range.Draw) return null;

            var drawing = Task.Run(() => Draw(frame, request));
            handedOff = true;
            return await drawing;
        }
        finally
        {
            if (!handedOff) frame?.Dispose();
        }
    }

    private RenderedMap Draw(MultiSourceMapFrame frame, RenderRequest request)
    {
        Interlocked.Exchange(ref _drawing, 1);
        try
        {
            using (frame)
            {
                var metrics = frame.Viewport.Metrics;
                var scale = metrics.DeviceScale;
                using var target = SkiaRenderSurface.CreateOwned(metrics);
                target.Canvas.Clear(SKColors.Transparent);
                frame.Render(target);
                using var pixels = target.OwnedSurface!.PeekPixels();
                return new RenderedMap(MapBitmap.Freeze(pixels, scale * 96, scale * 96), request.Content,
                    request.Range, frame.Generation, frame.SubmissionRevision, frame.InvalidationSequence, frame.IsComplete,
                    BackgroundPaint.GetOpaqueFill(frame.Backgrounds), frame.LoadFailures);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _drawing, 0);
        }
    }

    private void Present(RenderedMap image)
    {
        // Unlike FrameAdmissionPolicy, WPF can show a slightly older, overlapping image during movement.
        if (_view.IsClosing || _applied is not { } snapshot || !ReferenceEquals(snapshot.Content, image.Content)
            || !ReferenceEquals(_view.Snapshot.Content, image.Content)
            || (_visible is { } previous && image.Sequence <= previous.Sequence)
            || (!image.Complete && image.Sequence <= _fillSequence))
            return;

        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        if (image.Range.Visible.Metrics != viewport.Metrics || !OverlapsViewport(image, viewport)) return;

        // Returning to A must not let a late frame from B displace the complete map at A.
        if (image.Range.Visible != viewport && _visible is { Complete: true } aligned
            && ReferenceEquals(aligned.Content, image.Content) && aligned.Range.Visible == viewport)
            return;

        // A partial frame can contain only background while tiles are loading.
        // Keep the complete map visible wherever its transformed image still overlaps.
        if (!image.Complete)
        {
            var visible = _visible;
            var previousUsable = visible is { Complete: true }
                && ReferenceEquals(visible.Content, image.Content)
                && OverlapsViewport(visible, viewport);
            var canFillBlank = previousUsable && SameMapInputs(snapshot, _view.Snapshot)
                && image.Range.Visible == viewport
                && PanPreviewPolicy.CanCompositeProgress(visible!.Range.Visible, viewport);
            var isMoving = canFillBlank && _view.IsPanning;
            var action = PanPreviewPolicy.ChoosePartial(previousUsable, isMoving, canFillBlank);
            switch (action)
            {
                case PanPreviewAction.FillBlank:
                case PanPreviewAction.KeepPrevious when canFillBlank:
                    if (TryFillBlank(image, visible!, viewport, action, () => _view.ReportDraw(snapshot,
                        image.LoadFailures, () => _fillSequence == image.Sequence && IsCurrentDraw())))
                        ReportPresented(snapshot, false, image.Sequence);
                    return;
                case PanPreviewAction.KeepPrevious:
                    return;
            }
        }

        var contentChanged = !ReferenceEquals(_visible?.Content, image.Content);
        if (contentChanged) _view.InvalidateClicks();
        _visible = image;
        _deferredFill = null;
        _fillSequence = null;
        var transform = ImageTransform(image.Range.Draw, viewport);
        _displayedViewport = viewport;
        _view.PresentBitmap(image.Bitmap, transform, image.OpaqueBackground,
            () => _view.ReportDraw(snapshot, image.LoadFailures, () => ReferenceEquals(_visible, image) && IsCurrentDraw()));
        var attribution = snapshot.Attribution;
        _view.SetAttribution(attribution);
        if (contentChanged) _overlays.Update(snapshot, viewport, _view.IsPanning, _presentationToken);
        ReportPresented(snapshot, IsCurrentComplete(image, viewport), image.Sequence);
        // Last, because this can run app code that changes or disposes the map.
        _view.PublishAttribution(attribution);

        bool IsCurrentDraw()
        {
            var current = _view.Snapshot;
            return !_view.IsClosing && ReferenceEquals(image.Content, current.Content)
                && snapshot.Viewport == current.Viewport && image.Generation == _session.Generation
                && image.Submission == _session.SubmissionRevision;
        }
    }

    private bool TryFillBlank(RenderedMap image, RenderedMap visible, ViewportSnapshot viewport,
        PanPreviewAction action, Action drawn)
    {
        var old = ImageTransform(visible.Range.Draw, viewport);
        var covered = new Rect(old.OffsetX, old.OffsetY, visible.Bitmap.Width, visible.Bitmap.Height);
        var size = viewport.Metrics.LogicalSize;
        if (covered.Contains(new Rect(0, 0, size.Width, size.Height))) return false;

        if (action == PanPreviewAction.KeepPrevious)
        {
            // The last partial frame may arrive before release and already have consumed its request.
            if (_deferredFill is null || image.Sequence > _deferredFill.Sequence) _deferredFill = image;
            return false;
        }

        var fill = ImageTransform(image.Range.Draw, viewport);
        _deferredFill = null;
        _fillSequence = image.Sequence;
        _view.FillBlank(image.Bitmap, new Rect(fill.OffsetX - old.OffsetX, fill.OffsetY - old.OffsetY,
            image.Bitmap.Width, image.Bitmap.Height), old, drawn);
        return true;
    }

    private void ClearFill()
    {
        _fillSequence = null;
        _view.ClearFill();
    }

    private void ReportPresented(MapSnapshot snapshot, bool complete, long sequence)
    {
        var presented = CurrentMapSnapshot(snapshot);
        _view.ReportFrame(presented, complete, sequence);
        if (!_view.IsClosing)
            FrameInvalidated?.Invoke(this, new MapFrameInvalidatedEventArgs(presented.Revision, (ulong)sequence));
    }

    private MapSnapshot CurrentMapSnapshot(MapSnapshot applied)
    {
        var current = _view.Snapshot;
        return SameMapInputs(applied, current) ? current : applied;
    }

    private bool IsCurrent(RenderRequest request) => !_view.IsClosing && SameMapInputs(request.Snapshot, _view.Snapshot)
        && request.Generation == _session.Generation && request.Submission == _session.SubmissionRevision;

    private bool IsCurrentComplete(RenderedMap image, ViewportSnapshot viewport) =>
        image.Complete && image.Range.Visible == viewport
        && image.Generation == _session.Generation && image.Submission == _session.SubmissionRevision;

    private static bool OverlapsViewport(RenderedMap image, ViewportSnapshot viewport)
    {
        var (scale, x, y) = PanImagePlacement.Scaled(image.Range.Draw, viewport);
        return PanImagePlacement.OverlapsViewport(x, y, scale * image.Bitmap.Width,
            scale * image.Bitmap.Height, viewport.Metrics.LogicalSize);
    }

    private static Matrix ImageTransform(ViewportSnapshot source, ViewportSnapshot destination)
    {
        var (scale, x, y) = PanImagePlacement.Scaled(source, destination);
        return new Matrix(scale, 0, 0, scale, x, y);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        var worker = await _dispatcher.InvokeAsync(() =>
        {
            _view.InvalidateClicks();
            _displayedViewport = null;
            _running = false;
            _session.FrameInvalidated -= OnInvalidated;
            _pending = null;
            _applyPending = false;
            _applied = null;
            _configuredContent = null;
            _submitted = null;
            _panDeferred = false;
            // The visible image stays for a map that returns to the screen.
            _deferredFill = null;
            ClearFill();
            _retried = null;
            return Task.WhenAll(_worker, _overlays.Stop());
        }).Task.ConfigureAwait(false);
        await worker.ConfigureAwait(false);
        _session.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
        {
            _disposed = true;
            _visible = null;
            _overlays.Clear();
        }).Task.ConfigureAwait(false);
        await _session.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record Submission(ViewportSnapshot Visible, ViewportSnapshot Draw);
    private sealed record RenderRequest(MapSnapshot Snapshot, MapContent Content, Submission Range, long Generation, long Submission, long Sequence);
    private sealed record RenderedMap(BitmapSource Bitmap, MapContent Content, Submission Range,
        long Generation, long Submission, long Sequence, bool Complete, StyleColor? OpaqueBackground,
        IReadOnlyList<MapLoadFailure>? LoadFailures);
}
