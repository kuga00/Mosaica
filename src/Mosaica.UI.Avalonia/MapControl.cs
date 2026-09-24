using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Avalonia.Threading;

namespace Mosaica.UI.Avalonia;

/// <summary>Avalonia map control for the Stage1 camera and display adapter.</summary>
public sealed partial class MapControl : global::Avalonia.Controls.Control, IAsyncDisposable
{
    private readonly MapController _controller;
    private readonly CameraRefreshCoalescer _interactiveRefresh;
    private bool _cameraBatch;
    private bool _disposed;
    private Task? _disposeTask;
    private Task? _adapterControlDisposeTask;
    private Exception? _disposeFault;
    private bool _runtimeBindingTransition;
    private static readonly AsyncLocal<Func<bool>?> StyleControllerDispatchObserver = new();
    private static readonly AsyncLocal<Func<Action, Action>?> RuntimeInvalidatePostWrapperObserver = new();
    private static readonly AsyncLocal<Func<Task>?> DisposeControllerObserver = new();
    private static readonly AsyncLocal<Action?> InvalidateVisualObserver = new();
    private static readonly AsyncLocal<Action?> ReadyAdmissionBeforeCommitObserver = new();
    private string? _sourceStyleDiagnostic;
    private TileVisibilitySnapshot? _tileVisibilitySnapshot;
    private long _appliedTileVisibilityRevision = -1;
    private bool _isPanning;
    private IPointer? _activePointer;
    private Point _previousPointer;
    private PanPreviewImage? _panPreviewImage;
    private PanPreviewImage? _panPreviewRetainedBase;
    private LngLat? _panPreviewCenter;
    private bool _panPreviewCaptureAttempted;
    private int _invalidateRequestCount;
    private int _renderPassCount;

    private const double WheelZoomStep = 0.25;

    static MapControl()
    {
        AffectsRender<MapControl>(CenterProperty, ZoomProperty, StyleProperty, SourceProperty);
        AttributionDisplayModeProperty.Changed.AddClassHandler<MapControl>(
            static (control, _) => control.OnAttributionDisplayModeChanged());
        CenterProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnCenterChanged(args));
        ZoomProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnZoomChanged(args));
        MinimumZoomProperty.Changed.AddClassHandler<MapControl>(
            static (control, args) => control.OnMinimumZoomChanged(args));
        MaximumZoomProperty.Changed.AddClassHandler<MapControl>(
            static (control, args) => control.OnMaximumZoomChanged(args));
        StyleProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnStyleChanged(args));
        StyleRuntimeBindingProperty.Changed.AddClassHandler<MapControl>(
            static (control, args) => control.OnStyleRuntimeBindingChanged(args));
        SourceProperty.Changed.AddClassHandler<MapControl>(static (control, args) => control.OnSourceChanged(args));
        IsTileVisibilityDiagnosticsEnabledProperty.Changed.AddClassHandler<MapControl>(
            static (control, args) => control.OnTileVisibilityDiagnosticsEnabledChanged(args));
    }

    public MapControl()
        : this(animationFrameScheduler: null, coordinatorOptions: null, timeProvider: null)
    {
    }

    internal MapControl(IAnimationFrameScheduler? animationFrameScheduler)
        : this(animationFrameScheduler, coordinatorOptions: null, timeProvider: null)
    {
    }

    internal MapControl(
        IAnimationFrameScheduler? animationFrameScheduler,
        TileLoadCoordinatorOptions? coordinatorOptions)
        : this(animationFrameScheduler, coordinatorOptions, timeProvider: null)
    {
    }

    internal MapControl(
        IAnimationFrameScheduler? animationFrameScheduler,
        TileLoadCoordinatorOptions? coordinatorOptions,
        TimeProvider? timeProvider)
    {
        var camera = new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero);
        _controller = new MapController(
            new ViewportSnapshot(camera, new ViewportMetrics(new SizeD(0, 0), 1)),
            renderer: null,
            coordinatorOptions,
            readyNotification: OnReadyNotification,
            timeProvider: timeProvider,
            tileVisibilityNotification: OnTileVisibilityNotification,
            runtimeInvalidate: OnRuntimeInvalidate);
        _interactiveRefresh = new CameraRefreshCoalescer(
            animationFrameScheduler ?? new AvaloniaAnimationFrameScheduler(this),
            _controller.Refresh);
        Focusable = true;
    }

    public static readonly StyledProperty<LngLat> CenterProperty =
        AvaloniaProperty.Register<MapControl, LngLat>(
            nameof(Center), coerce: static (control, value) => ((MapControl)control).CoerceCenter(value));

    /// <summary>Gets or sets the minimum camera zoom accepted by this control.</summary>
    public static readonly StyledProperty<double> MinimumZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(MinimumZoom),
            defaultValue: 0,
            coerce: static (control, value) => ((MapControl)control).CoerceMinimumZoom(value));

    /// <summary>Gets or sets the maximum camera zoom accepted by this control.</summary>
    public static readonly StyledProperty<double> MaximumZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(MaximumZoom),
            defaultValue: TileId.MaxZoomLevel,
            coerce: static (control, value) => ((MapControl)control).CoerceMaximumZoom(value));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(Zoom), defaultValue: 0, coerce: static (control, value) => ((MapControl)control).CoerceZoom(value));

    public static readonly StyledProperty<CompiledStyle?> StyleProperty =
        AvaloniaProperty.Register<MapControl, CompiledStyle?>(
            nameof(Style), coerce: static (control, value) => ((MapControl)control).CoerceLegacyProperty(value));

    public static readonly StyledProperty<StyleRuntimeBinding?> StyleRuntimeBindingProperty =
            AvaloniaProperty.Register<MapControl, StyleRuntimeBinding?>(
                nameof(StyleRuntimeBinding),
                coerce: static (control, value) => ((MapControl)control).CoerceLegacyProperty(value));

    internal static Func<bool>? StyleControllerDispatchForTesting
    {
        get => StyleControllerDispatchObserver.Value;
        set => StyleControllerDispatchObserver.Value = value;
    }

    internal static Func<Action, Action>? RuntimeInvalidatePostWrapperForTesting
    {
        get => RuntimeInvalidatePostWrapperObserver.Value;
        set => RuntimeInvalidatePostWrapperObserver.Value = value;
    }

    internal static Func<Task>? DisposeControllerForTesting
    {
        get => DisposeControllerObserver.Value;
        set => DisposeControllerObserver.Value = value;
    }

    internal static Action? InvalidateVisualObserverForTesting
    {
        get => InvalidateVisualObserver.Value;
        set => InvalidateVisualObserver.Value = value;
    }

    internal static Action? ReadyAdmissionBeforeCommitObserverForTesting
    {
        get => ReadyAdmissionBeforeCommitObserver.Value;
        set => ReadyAdmissionBeforeCommitObserver.Value = value;
    }

    public static readonly StyledProperty<IMvtTileSource?> SourceProperty =
        AvaloniaProperty.Register<MapControl, IMvtTileSource?>(
            nameof(Source), coerce: static (control, value) => ((MapControl)control).CoerceLegacyProperty(value));

    public static readonly StyledProperty<AttributionDisplayMode> AttributionDisplayModeProperty =
        AvaloniaProperty.Register<MapControl, AttributionDisplayMode>(
            nameof(AttributionDisplayMode),
            defaultValue: AttributionDisplayMode.Default,
            coerce: static (_, value) => Enum.IsDefined(value)
                ? value
                : throw new ArgumentOutOfRangeException(nameof(value)));

    public static readonly DirectProperty<MapControl, AttributionSnapshot?> CurrentAttributionProperty =
        AvaloniaProperty.RegisterDirect<MapControl, AttributionSnapshot?>(
            nameof(CurrentAttribution),
            static control => control.CurrentAttribution);

    /// <summary>Enables the opt-in tile visibility diagnostic capture and poll.</summary>
    public static readonly StyledProperty<bool> IsTileVisibilityDiagnosticsEnabledProperty =
        AvaloniaProperty.Register<MapControl, bool>(
            nameof(IsTileVisibilityDiagnosticsEnabled), defaultValue: false);

    public static readonly DirectProperty<MapControl, string?> SourceStyleDiagnosticProperty =
        AvaloniaProperty.RegisterDirect<MapControl, string?>(
            nameof(SourceStyleDiagnostic),
            static control => control.SourceStyleDiagnostic);

    /// <summary>Read-only current tile visibility diagnostic snapshot.</summary>
    public static readonly DirectProperty<MapControl, TileVisibilitySnapshot?>
        TileVisibilitySnapshotProperty =
            AvaloniaProperty.RegisterDirect<MapControl, TileVisibilitySnapshot?>(
                nameof(TileVisibilitySnapshot),
                static control => control.TileVisibilitySnapshot);

    public LngLat Center
    {
        get => GetValue(CenterProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(CenterProperty, value);
        }
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(ZoomProperty, value);
        }
    }

    public double MinimumZoom
    {
        get => GetValue(MinimumZoomProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(MinimumZoomProperty, value);
        }
    }

    public double MaximumZoom
    {
        get => GetValue(MaximumZoomProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(MaximumZoomProperty, value);
        }
    }

    public CompiledStyle? Style
    {
        get => GetValue(StyleProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(StyleProperty, value);
        }
    }

    public StyleRuntimeBinding? StyleRuntimeBinding
    {
        get => GetValue(StyleRuntimeBindingProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(StyleRuntimeBindingProperty, value);
        }
    }

    public IMvtTileSource? Source
    {
        get => GetValue(SourceProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(SourceProperty, value);
        }
    }

    public AttributionDisplayMode AttributionDisplayMode
    {
        get => GetValue(AttributionDisplayModeProperty);
        set
        {
            EnsureUiThread();
            if (_disposed) return;
            SetValue(AttributionDisplayModeProperty, value);
        }
    }

    public AttributionSnapshot? CurrentAttribution => _currentAttribution;

    public event EventHandler<AttributionSnapshotChangedEventArgs>? AttributionSnapshotChanged;

    /// <summary>Gets or sets whether tile visibility diagnostics are enabled.</summary>
    /// <remarks>
    /// Disabled by default. Enabling updates <see cref="TileVisibilitySnapshot"/>.
    /// Read the notification delivery notes before subscribing.
    /// </remarks>
    public bool IsTileVisibilityDiagnosticsEnabled
    {
        get => GetValue(IsTileVisibilityDiagnosticsEnabledProperty);
        set
        {
            EnsureUiThread();
            if (_disposed)
            {
                return;
            }

            SetValue(IsTileVisibilityDiagnosticsEnabledProperty, value);
        }
    }

    public string? SourceStyleDiagnostic => _sourceStyleDiagnostic;

    /// <summary>Gets the current diagnostic snapshot, or <see langword="null"/> when off.</summary>
    /// <remarks>
    /// <para>
    /// <b>Notifications may arrive during rendering.</b> Some observations
    /// are made inside <see cref="Render"/>, which delivers notifications
    /// synchronously on the UI thread. Modifying a control directly
    /// in the handler can invalidate a visual during rendering, causing
    /// Avalonia to throw <see cref="InvalidOperationException"/>.
    /// </para>
    /// <para>
    /// Defer display updates to the next dispatcher turn.
    /// Use <c>Dispatcher.UIThread.Post(..., DispatcherPriority.Background)</c>.
    /// </para>
    /// <para>
    /// Keep handlers short and do not call map APIs directly from them.
    /// The map may still be updating internal state. Lengthy handlers block
    /// that work and calling back into the map causes reentrancy.
    /// </para>
    /// </remarks>
    public TileVisibilitySnapshot? TileVisibilitySnapshot => _tileVisibilitySnapshot;

    public event EventHandler<MapCameraChangedEventArgs>? CameraChanged;

    internal MapController Controller
    {
        get
        {
            ClaimLegacyForTesting();
            return _controller;
        }
    }
    internal ViewportSnapshot Viewport => _controller.Viewport;
    internal IReadOnlyList<TilePlacement> Placements => _controller.Placements;
    internal long Epoch => _controller.Epoch;
    internal long SubmitCount => _controller.SubmitCount;
    internal int InvalidateRequestCount => Volatile.Read(ref _invalidateRequestCount);

    internal void ApplyReadyNotificationForTesting(MapController.ReadyNotification notification) =>
        ApplyReadyNotification(notification);

    internal void RuntimeInvalidateForTesting(long generation) => OnRuntimeInvalidate(generation);
    internal int RenderPassCountForTesting => Volatile.Read(ref _renderPassCount);
    internal bool IsAnimationFramePendingForTesting => _interactiveRefresh.IsFramePending;
    internal Exception? DisposeFaultForTesting => _disposeFault;
    internal void UpdatePresentationViewportForTesting(SizeD logicalSize, double deviceScale) =>
        UpdatePresentationViewport(logicalSize, deviceScale);

    /// <summary>Sets Center and Zoom as one camera transaction.</summary>
    internal void SetCamera(LngLat center, double zoom)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        ClaimLegacyForTesting(synchronizeCamera: false);
        ApplyCamera(center, zoom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        EnsureUiThread();
        var arranged = base.ArrangeOverride(finalSize);
        UpdatePresentationViewport(new SizeD(arranged.Width, arranged.Height), GetRenderScaling());
        return arranged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        base.OnAttachedToVisualTree(e);
        if (AttachPresentationAdapter())
        {
            UpdatePresentationViewport(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
            RequestInvalidate();
            return;
        }
        _interactiveRefresh.CancelWithoutRefresh();
        _controller.Attach();
        UpdateViewportMetrics(
            new SizeD(Bounds.Width, Bounds.Height),
            GetRenderScaling());
        RequestInvalidate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        StopPointerInteraction(refreshCoverage: false);
        if (DetachPresentationAdapter())
        {
            RequestInvalidate();
            base.OnDetachedFromVisualTree(e);
            return;
        }
        _controller.Detach();
        RequestInvalidate();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _renderPassCount);
        UpdatePresentationViewport(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
        base.Render(context);
        // Drawing a background also keeps the control hit-testable in headless
        // and desktop composition paths.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (TryRenderPresentationAdapter(context))
        {
            RenderAdapterOverlay(context);
            RenderAttributionOverlay(context);
            return;
        }

        var renderAttempt = _controller.BeginUiRenderAttempt();
        var plan = _controller.TryCreateMapFramePlan(renderAttempt);
        if (plan is null)
        {
            return;
        }

        FrameDrawOwnership.Transfer(
            plan.Operation,
            context.Custom,
            plan.DisposeLeases);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        EnsureUiThread();
        if (TryActivateAttributionAt(e.GetPosition(this)))
        {
            e.Handled = true;
            return;
        }
        if (_disposed || _isPanning || !e.Pointer.IsPrimary || !CanStartPointerInput())
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isPanning = true;
        _activePointer = e.Pointer;
        _previousPointer = point.Position;
        _panPreviewCaptureAttempted = false;
        e.Pointer.Capture(this);
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        EnsureUiThread();
        if (_disposed
            || !_isPanning
            || !ReferenceEquals(_activePointer, e.Pointer))
        {
            return;
        }

        var current = e.GetPosition(this);
        var viewport = GetInputViewport();
        var projector = new ScreenProjector(viewport);
        var previousWorld = projector.Unproject(
            new ScreenPoint(_previousPointer.X, _previousPointer.Y));
        var currentWorld = projector.Unproject(
            new ScreenPoint(current.X, current.Y));
        var oldCenter = viewport.Camera.CenterWorld;
        var newCenterWorld = new WorldXY(
            oldCenter.X + previousWorld.X - currentWorld.X,
            oldCenter.Y + previousWorld.Y - currentWorld.Y);

        var requestedCenter = WebMercator.Unproject(newCenterWorld);
        if (_presentationMode == MapPresentationMode.AdapterLive
            && _panPreviewImage is null
            && !_panPreviewCaptureAttempted)
        {
            _panPreviewCaptureAttempted = true;
            TryCapturePanPreview();
        }
        if (_panPreviewImage is not null)
        {
            _panPreviewCenter = requestedCenter;
            MaybeRequestPanBuffer();
            RequestInvalidate();
        }
        else if (!RequestAdapterCamera(requestedCenter, viewport.Camera.Zoom))
        {
            ApplyCamera(requestedCenter, viewport.Camera.Zoom, refreshCoverage: false);
        }
        _previousPointer = current;
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EnsureUiThread();
        if (_disposed
            || !_isPanning
            || !ReferenceEquals(_activePointer, e.Pointer))
        {
            return;
        }

        StopPointerInteraction(refreshCoverage: true);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EnsureUiThread();
        if (_isPanning)
        {
            StopPointerInteraction(refreshCoverage: false);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (ApplyWheelDelta(e.Delta.Y, e.GetPosition(this)))
        {
            e.Handled = true;
        }
    }

    internal bool ApplyWheelForTesting(double delta, Point pointer) =>
        ApplyWheelDelta(delta, pointer);

    private bool ApplyWheelDelta(double delta, Point pointer)
    {
        EnsureUiThread();
        if (_disposed || !double.IsFinite(delta) || delta == 0)
        {
            return false;
        }

        if (_presentationMode == MapPresentationMode.AdapterLive)
        {
            var accepted = _presentationAdapter!.RequestRelativeZoom(
                delta * WheelZoomStep, new ScreenPoint(pointer.X, pointer.Y));
            if (accepted) ClearPanPreview();
            return accepted;
        }

        var viewport = GetInputViewport();
        var requestedZoom = viewport.Camera.Zoom + delta * WheelZoomStep;
        // Clamp before constructing the provisional projector. The anchor is
        // solved against the effective zoom, not the out-of-range request.
        var effectiveZoom = CoerceZoom(requestedZoom);
        if (effectiveZoom == viewport.Camera.Zoom)
        {
            return false;
        }

        var screen = new ScreenPoint(pointer.X, pointer.Y);
        var oldProjector = new ScreenProjector(viewport);
        var worldBefore = oldProjector.Unproject(screen);
        var provisional = new ViewportSnapshot(
            new CameraState(
                viewport.Camera.CenterWorld,
                effectiveZoom,
                viewport.Camera.BearingDegrees,
                viewport.Camera.PaddingLogical),
            viewport.Metrics);
        var provisionalProjector = new ScreenProjector(provisional);
        var worldAtProvisional = provisionalProjector.Unproject(screen);
        var oldCenter = viewport.Camera.CenterWorld;
        var newCenterWorld = new WorldXY(
            oldCenter.X + worldBefore.X - worldAtProvisional.X,
            oldCenter.Y + worldBefore.Y - worldAtProvisional.Y);

        var requestedCenter = WebMercator.Unproject(newCenterWorld);
        ClearPanPreview();
        ApplyCamera(requestedCenter, effectiveZoom, refreshCoverage: false);
        return true;
    }

    /// <summary>
    /// Asynchronously shuts down the controller.  The control is deliberately
    /// UI-thread-affine: callers must invoke this method from the Avalonia UI
    /// thread, and repeated/concurrent calls on that thread share one
    /// controller shutdown task.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        EnsureUiThread();

        if (_disposeTask is { } existing)
        {
            return new ValueTask(existing);
        }

        StopPointerInteraction(refreshCoverage: false);
        _disposed = true;

        NotifyPresentationControlDisposed();

        var shutdown = DisposeControllerAsync();
        _disposeTask = shutdown;
        return new ValueTask(shutdown);
    }

    private async Task DisposeControllerAsync()
    {
        try
        {
            if (DisposeControllerObserver.Value is { } observer)
            {
                await observer().ConfigureAwait(false);
            }
            else
            {
                await _controller.DisposeAsync().ConfigureAwait(false);
            }
            if (_adapterControlDisposeTask is { } adapterCleanup)
            {
                await adapterCleanup.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // A control is a UI lifetime boundary. Controller/coordinator
            // cleanup faults are retained for diagnostics, but never escape
            // the public DisposeAsync completion or stop the caller-owned
            // resource cleanup that follows it.
            Interlocked.CompareExchange(ref _disposeFault, exception, null);
        }
    }

    private void OnReadyNotification(MapController.ReadyNotification notification)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyReadyNotification(notification);
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyReadyNotification(notification));
    }

    private void OnTileVisibilityNotification(TileVisibilityNotification notification)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyTileVisibilityNotification(notification);
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyTileVisibilityNotification(notification));
    }

    private void ApplyTileVisibilityNotification(TileVisibilityNotification notification)
    {
        if (_disposed)
        {
            return;
        }

        if (notification.Revision <= _appliedTileVisibilityRevision)
        {
            return;
        }

        if (!_controller.IsCurrentTileVisibilityNotification(notification))
        {
            return;
        }

        _appliedTileVisibilityRevision = notification.Revision;
        SetAndRaise(
            TileVisibilitySnapshotProperty,
            ref _tileVisibilitySnapshot,
            notification.Snapshot);

        // Deliberately no invalidation here. The diagnostic reports what the map
        // did; it does not change what the map looks like. Requesting a frame
        // would make the report drive the rendering it is trying to observe, and
        // each frame would publish another report.
    }

    private void ApplyReadyNotification(MapController.ReadyNotification notification)
    {
        if (_disposed)
        {
            return;
        }

        // Preserve the legacy no-diagnostics ready path exactly: it has no
        // canonical admission token and should only perform the existing
        // current-notification check plus one production invalidation.
        if (_controller.LabelPathCollectorForTesting is null)
        {
            if (!_controller.IsCurrentReadyNotification(notification))
            {
                return;
            }

            RequestInvalidate();
            return;
        }

        // Admission is the first production linearization point.  Only an
        // accepted notification receives an invalidation sequence.  The
        // interval before RequestInvalidate is intentional: retirement may
        // win it and seal the uncommitted entry without a sequence.
        if (!_controller.TryAcceptReadyNotification(notification, out var admission))
        {
            return;
        }

        ReadyAdmissionBeforeCommitObserverForTesting?.Invoke();
        RequestInvalidate(admission?.Identity ?? notification.Invalidation, admission);
    }

    private void OnCenterChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed || _cameraBatch)
        {
            return;
        }

        if (!NotifyAdapterCameraPropertyChanged())
        {
            CommitCamera();
        }
    }

    private void OnZoomChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed || _cameraBatch)
        {
            return;
        }

        if (!NotifyAdapterCameraPropertyChanged())
        {
            CommitCamera();
        }
    }

    private void OnMinimumZoomChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        var minimum = args.GetNewValue<double>();
        var effectiveZoom = Math.Clamp(Zoom, minimum, MaximumZoom);
        if (effectiveZoom == Zoom)
        {
            return;
        }

        // A range transaction supersedes an interactive callback before the
        // camera state is changed.  The coalescer may retain the physical
        // callback, but its generation is stale and it cannot submit it.
        _interactiveRefresh.CancelWithoutRefresh();
        ApplyCamera(Center, effectiveZoom);
    }

    private void OnMaximumZoomChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        var maximum = args.GetNewValue<double>();
        var effectiveZoom = Math.Clamp(Zoom, MinimumZoom, maximum);
        if (effectiveZoom == Zoom)
        {
            return;
        }

        _interactiveRefresh.CancelWithoutRefresh();
        ApplyCamera(Center, effectiveZoom);
    }

    private void OnStyleChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        ClaimLegacyProperty(args.GetNewValue<CompiledStyle?>());

        _interactiveRefresh.CancelWithoutRefresh();
        var style = args.GetNewValue<CompiledStyle?>();
        if (!_runtimeBindingTransition
            && _controller.StyleRuntimeBinding is { } binding
            && !ReferenceEquals(binding.Context.Style, style))
        {
            _runtimeBindingTransition = true;
            try
            {
                SetValue(StyleRuntimeBindingProperty, null);
            }
            finally
            {
                _runtimeBindingTransition = false;
            }
        }

        if (StyleControllerDispatchForTesting?.Invoke() != false)
        {
            _controller.SetStyle(style);
        }
        UpdateSourceStyleDiagnostic();
        RequestInvalidate();
    }

    private void OnStyleRuntimeBindingChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed || _runtimeBindingTransition)
        {
            return;
        }

        ClaimLegacyProperty(args.GetNewValue<StyleRuntimeBinding?>());

        var binding = args.GetNewValue<StyleRuntimeBinding?>();
        _interactiveRefresh.CancelWithoutRefresh();
        _controller.SetStyleRuntimeBinding(binding);
        if (binding is not null && !ReferenceEquals(Style, binding.Context.Style))
        {
            _runtimeBindingTransition = true;
            try
            {
                SetValue(StyleProperty, binding.Context.Style);
            }
            finally
            {
                _runtimeBindingTransition = false;
            }
        }

        UpdateSourceStyleDiagnostic();
        RequestInvalidate();
    }

    private void OnSourceChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        ClaimLegacyProperty(args.GetNewValue<IMvtTileSource?>());

        _interactiveRefresh.CancelWithoutRefresh();
        var source = args.GetNewValue<IMvtTileSource?>();

        // A source controls data-zoom selection only.  It must never change
        // the continuous camera zoom, which is owned by this control's range.
        _controller.SetSource(source);

        UpdateSourceStyleDiagnostic();
        RequestInvalidate();
    }

    private void OnTileVisibilityDiagnosticsEnabledChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        _controller.SetTileVisibilityDiagnosticsEnabled(
            args.GetNewValue<bool>());
        RequestInvalidate();
    }

    private void UpdateSourceStyleDiagnostic() =>
        SetAndRaise(
            SourceStyleDiagnosticProperty,
            ref _sourceStyleDiagnostic,
            _controller.SourceStyleDiagnostic);

    private void CommitCamera(bool refreshCoverage = true)
    {
        var oldCamera = _controller.Viewport.Camera;
        var newCamera = CreateCamera(Center, Zoom);
        if (oldCamera == newCamera)
        {
            return;
        }

        if (refreshCoverage)
        {
            // Programmatic camera commits supersede any interactive burst that
            // may still have an animation-frame callback armed.
            _interactiveRefresh.CancelWithoutRefresh();
        }

        _controller.SetCamera(newCamera, refreshCoverage);
        RequestInvalidate();
        if (!refreshCoverage)
        {
            _interactiveRefresh.Commit(newCamera);
        }

        CameraChanged?.Invoke(
            this,
            new MapCameraChangedEventArgs(
                WebMercator.Unproject(oldCamera.CenterWorld),
                oldCamera.Zoom,
                Center,
                Zoom));
    }

    private void ApplyCamera(LngLat center, double zoom, bool refreshCoverage = true)
    {
        var coercedCenter = CoerceCenter(center);
        var coercedZoom = CoerceZoom(zoom);
        var oldCamera = _controller.Viewport.Camera;
        var newCamera = CreateCamera(coercedCenter, coercedZoom);
        if (oldCamera == newCamera)
        {
            return;
        }

        _cameraBatch = true;
        try
        {
            SetValue(CenterProperty, coercedCenter);
            SetValue(ZoomProperty, coercedZoom);
        }
        finally
        {
            _cameraBatch = false;
        }

        // Property callbacks are intentionally suppressed during the batch;
        // commit side effects and event delivery happen exactly once here.
        CommitCamera(refreshCoverage);
    }

    private void UpdateViewportMetrics(SizeD logicalSize, double deviceScale)
    {
        if (_disposed)
        {
            return;
        }

        var old = _controller.Viewport.Metrics;
        var metrics = new ViewportMetrics(logicalSize, deviceScale);
        if (old == metrics)
        {
            return;
        }

        _interactiveRefresh.CancelWithoutRefresh();
        _controller.SetViewportMetrics(metrics);
        RequestInvalidate();
    }

    private void UpdatePresentationViewport(SizeD logicalSize, double deviceScale)
    {
        if (!RequestAdapterViewport(logicalSize, deviceScale))
        {
            UpdateViewportMetrics(logicalSize, deviceScale);
        }
    }

    private double GetRenderScaling()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
    }

    private LngLat CoerceCenter(LngLat value)
    {
        _ = WebMercator.Project(value); // validates finite/projectable longitude
        return new LngLat(
            value.Longitude,
            Math.Clamp(value.Latitude, -WebMercator.MaxLatitudeDegrees, WebMercator.MaxLatitudeDegrees));
    }

    private double CoerceZoom(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"Zoom must be finite, but was {value}.", nameof(value));
        }

        return Math.Clamp(value, MinimumZoom, MaximumZoom);
    }

    private double CoerceMinimumZoom(double value)
    {
        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant
            && value != GetValue(MinimumZoomProperty))
        {
            throw new InvalidOperationException("Zoom bounds are fixed in adapter mode.");
        }
        if (!double.IsFinite(value)
            || value < 0
            || value > TileId.MaxZoomLevel
            || value > MaximumZoom)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinimumZoom),
                value,
                $"MinimumZoom must be finite and in [0, MaximumZoom] (MaximumZoom={MaximumZoom}).");
        }

        return value;
    }

    private double CoerceMaximumZoom(double value)
    {
        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant
            && value != GetValue(MaximumZoomProperty))
        {
            throw new InvalidOperationException("Zoom bounds are fixed in adapter mode.");
        }
        if (!double.IsFinite(value)
            || value < 0
            || value > TileId.MaxZoomLevel
            || value < MinimumZoom)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumZoom),
                value,
                $"MaximumZoom must be finite and in [MinimumZoom, {TileId.MaxZoomLevel}] (MinimumZoom={MinimumZoom}).");
        }

        return value;
    }

    private static CameraState CreateCamera(LngLat center, double zoom) =>
        new(WebMercator.Project(center), zoom, 0, Insets.Zero);

    private void RequestInvalidate(
        UiInvalidationTraceId? acceptedInvalidation = null,
        UiInvalidationAdmissionToken? admission = null,
        long? requestSequence = null,
        bool sequenceCommitted = false)
    {
        var sequence = requestSequence ?? Interlocked.Increment(ref _invalidateRequestCount);
        if (acceptedInvalidation is { } invalidation && !sequenceCommitted)
        {
            _controller.RecordUiInvalidationRequest(invalidation, sequence, admission);
        }

        InvalidateVisualObserverForTesting?.Invoke();
        InvalidateVisual();
    }

    private void OnRuntimeInvalidate(long generation)
    {
        if (_disposed || !_controller.IsCurrentRuntimeGeneration(generation))
        {
            return;
        }

        void Apply()
        {
            if (_disposed || !_controller.IsCurrentRuntimeGeneration(generation))
            {
                return;
            }

            RequestInvalidate();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Apply();
        }
        else
        {
            var callback = RuntimeInvalidatePostWrapperForTesting?.Invoke(Apply) ?? Apply;
            Dispatcher.UIThread.Post(callback);
        }
    }

    private static void EnsureUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException("MapControl properties and lifecycle must be used on the UI thread.");
        }
    }

    private void StopPointerInteraction(bool refreshCoverage)
    {
        if (_panPreviewImage is not null)
        {
            if (_panPreviewCenter is { } center)
            {
                if (_presentationAdapter?.RequestCamera(new MapCamera(center, Zoom)) != true)
                    ClearPanPreview();
            }
            else
            {
                ClearPanPreview();
            }
        }
        var pointer = _activePointer;
        _isPanning = false;
        _activePointer = null;
        _previousPointer = default;

        if (refreshCoverage)
        {
            _interactiveRefresh.Release();
        }
        else
        {
            _interactiveRefresh.CancelWithoutRefresh();
        }

        if (pointer is not null && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
    }
}
