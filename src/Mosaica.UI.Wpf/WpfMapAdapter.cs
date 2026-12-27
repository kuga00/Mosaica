using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using MapFrameInvalidatedEventArgs = Mosaica.Control.MapFrameInvalidatedEventArgs;

namespace Mosaica.UI.Wpf;

internal sealed class WpfMapAdapter : IMapPresentationAdapter, IMapWheelStepInputAdapter
{
    private readonly WpfMap _view;
    private readonly Dispatcher _dispatcher;
    private readonly MultiSourceMapSession _session;
    private MapSnapshot? _applied;
    private MapContent? _configuredContent;
    private RenderRequest? _pending;
    private RenderedMap? _visible;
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
    internal bool IsDrawing => Volatile.Read(ref _drawing) != 0;

    internal void RequestCamera(MapCamera camera) =>
        CameraRequested?.Invoke(this, new MapCameraRequestedEventArgs(camera, ++_inputSequence));

    internal void RequestViewport(MapViewport viewport) =>
        ViewportRequested?.Invoke(this, new MapViewportRequestedEventArgs(viewport, ++_inputSequence));

    internal WheelStepResult? SubmitWheel(WheelStepRequest request) =>
        WheelStepInput.Submit(++_inputSequence, request);

    public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        await _dispatcher.InvokeAsync(() => Apply(snapshot), DispatcherPriority.Normal, cancellationToken).Task
            .ConfigureAwait(false);
    }

    private void Apply(MapSnapshot snapshot)
    {
        if (_disposed || !snapshot.IsRunning || snapshot.Content is not { } content) return;

        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        // Only the dispatcher changes the session. Retiring branches must wait for capture.
        if (!_acquiring) Configure(viewport, content);
        _applied = snapshot;
        _applyPending = _acquiring;
        if (!_running)
        {
            _running = true;
            _session.FrameInvalidated += OnInvalidated;
            _session.Start();
        }

        if (_visible is { } visible && ReferenceEquals(visible.Content, content))
            _view.MoveBitmap(ImageTransform(visible.Viewport, viewport));

        _view.SetAttribution(string.Join(" · ", snapshot.Attribution.Entries.Select(entry => entry.DisplayText)));
        RequestFrame();
    }

    private void Configure(ViewportSnapshot viewport, MapContent content)
    {
        _session.SetViewport(viewport);
        if (!ReferenceEquals(_configuredContent, content))
        {
            var bindings = content.Sources.Select(source => new MultiSourceBranchBinding(
                new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId), source.Source)).ToArray();
            _session.SetContentWithCorrelation(content.Style.Style, content.RuntimeBinding, bindings,
                default, OwnedMapContent.Find(content));
            _configuredContent = content;
        }
    }

    private void OnInvalidated(object? sender, MultiSourceFrameInvalidatedEventArgs args)
    {
        if (!_running || Interlocked.Exchange(ref _notificationPosted, 1) != 0) return;
        _dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _notificationPosted, 0);
            RequestFrame();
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
        if (!_running || _applied is not { Content: { } content } snapshot
            || snapshot.Viewport.Width == 0 || snapshot.Viewport.Height == 0
            || _applyPending || _session.GetFrameRequest() is not { } key)
            return null;

        return new RenderRequest(content, snapshot.Viewport, key.Generation, key.Submission, key.Sequence);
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
                _view.ReportFault(error);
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
                frame = await Task.Run(() => _session.TryAcquireRequestedFrame(request.Generation, request.Submission));
            }
            finally
            {
                _acquiring = false;
                if (_running)
                {
                    if (_applyPending && _applied is { Content: { } content } latest)
                    {
                        Configure(MapInputInteraction.SnapshotViewport(latest), content);
                        _applyPending = false;
                    }
                    _pending = CurrentRequest();
                }
            }
            if (!_running || frame is null) return null;

            var metrics = frame.Viewport.Metrics;
            if (metrics.LogicalSize.Width != request.Size.Width
                || metrics.LogicalSize.Height != request.Size.Height || metrics.DeviceScale != request.Size.DeviceScale)
                return null;

            var drawing = Task.Run(() => Draw(frame, request.Content));
            handedOff = true;
            return await drawing;
        }
        finally
        {
            if (!handedOff) frame?.Dispose();
        }
    }

    private RenderedMap Draw(MultiSourceMapFrame frame, MapContent content)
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
                return new RenderedMap(MapBitmap.Freeze(pixels, scale * 96, scale * 96), content,
                    frame.Viewport, frame.Generation, frame.SubmissionRevision, frame.InvalidationSequence, frame.IsComplete);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _drawing, 0);
        }
    }

    private void Present(RenderedMap image)
    {
        if (_applied is not { } snapshot || !ReferenceEquals(snapshot.Content, image.Content)
            || (_visible is { } previous && image.Sequence <= previous.Sequence))
            return;

        var viewport = MapInputInteraction.SnapshotViewport(snapshot);
        if (image.Viewport.Metrics != viewport.Metrics || !OverlapsViewport(image, viewport)) return;

        // Returning to A must not let a late frame from B displace the complete map at A.
        if (image.Viewport != viewport && _visible is { Complete: true } aligned
            && ReferenceEquals(aligned.Content, image.Content) && aligned.Viewport == viewport)
            return;

        // A partial frame can contain only background while tiles are loading.
        // Keep the complete map visible wherever its transformed image still overlaps.
        if (!image.Complete && _visible is { Complete: true } visible
            && ReferenceEquals(visible.Content, image.Content)
            && visible.Viewport.Metrics == viewport.Metrics
            && OverlapsViewport(visible, viewport))
            return;

        _visible = image;
        _view.PresentBitmap(image.Bitmap, ImageTransform(image.Viewport, viewport));
        var complete = image.Complete && image.Viewport == viewport
            && image.Generation == _session.Generation && image.Submission == _session.SubmissionRevision;
        _view.ReportFrame(snapshot, complete, image.Sequence);
        FrameInvalidated?.Invoke(this, new MapFrameInvalidatedEventArgs(snapshot.Revision, (ulong)image.Sequence));
    }

    private static bool OverlapsViewport(RenderedMap image, ViewportSnapshot viewport)
    {
        var placement = ImageTransform(image.Viewport, viewport);
        var size = viewport.Metrics.LogicalSize;
        return placement.OffsetX < size.Width && placement.OffsetY < size.Height
            && placement.OffsetX + placement.M11 * image.Bitmap.Width > 0
            && placement.OffsetY + placement.M22 * image.Bitmap.Height > 0;
    }

    private static Matrix ImageTransform(ViewportSnapshot source, ViewportSnapshot destination)
    {
        var ratio = Math.Pow(2, destination.Camera.Zoom - source.Camera.Zoom);
        var center = source.Camera.CenterWorld;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var nearestX = center.X + worldWidth * Math.Round((destination.Camera.CenterWorld.X - center.X) / worldWidth);
        var screen = new ScreenProjector(destination).Project(new RenderInputPoint.World(new WorldXY(nearestX, center.Y)));
        return new Matrix(ratio, 0, 0, ratio,
            screen.X - ratio * source.Metrics.LogicalSize.Width / 2,
            screen.Y - ratio * source.Metrics.LogicalSize.Height / 2);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        var worker = await _dispatcher.InvokeAsync(() =>
        {
            _running = false;
            _session.FrameInvalidated -= OnInvalidated;
            _pending = null;
            _applyPending = false;
            _applied = null;
            _configuredContent = null;
            _visible = null;
            _retried = null;
            return _worker;
        }).Task.ConfigureAwait(false);
        await worker.ConfigureAwait(false);
        _session.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() => _disposed = true).Task.ConfigureAwait(false);
        await _session.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record RenderRequest(MapContent Content, MapViewport Size, long Generation, long Submission, long Sequence);
    private sealed record RenderedMap(BitmapSource Bitmap, MapContent Content, ViewportSnapshot Viewport,
        long Generation, long Submission, long Sequence, bool Complete);
}
