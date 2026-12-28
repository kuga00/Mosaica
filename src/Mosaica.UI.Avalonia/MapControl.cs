using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using Avalonia.Threading;

namespace Mosaica.UI.Avalonia;

// Fixed, value-only events shared with the compositor operations. These types
// deliberately have no fields capable of carrying user strings or locations.
internal enum FrameTraceStage : byte
{
    Request,
    Candidate,
    Current,
    Admission,
    Transfer,
    Image,
    RenderStart,
    Draw,
    Skip,
    RenderEnd,
    RenderException,
    PreviewDecision,
}

internal enum FrameTraceKind : byte
{
    Request,
    Accepted,
    Preview,
}

internal enum FrameTraceReason : byte
{
    None,
    CandidateAbsent,
    CandidateAcquired,
    TransferInProgress,
    Current,
    Stale,
    NotCheckedOverlay,
    Admitted,
    OverlayOnly,
    Disposed,
    NotAdapter,
    IncompleteEmpty,
    CompleteRetained,
    OlderRevision,
    SessionMismatch,
    InvalidationNotNewer,
    NotRicher,
    Started,
    TransferSuccess,
    TransferFailure,
    ImagePresent,
    ImageAbsent,
    Intersects,
    Outside,
    MissingSkia,
    OperationDisposed,
    NoDrawWork,
    Drawn,
    Completed,
    Failed,
    RecordFailure,
}

internal enum FrameTraceErrorKind : byte
{
    None,
    Cancelled,
    Disposed,
    Argument,
    InvalidOperation,
    Other,
}

internal enum FrameTracePreviewSelection : byte
{
    RetainedPreview,
    CompositeProgress,
    CandidateFallback,
}

internal enum FrameTracePreviewReason : byte
{
    Panning,
    CandidateAbsent,
    CandidateIncomplete,
    CandidateStale,
    CenterMismatch,
    RequestZoomMismatch,
    PreviewZoomMismatch,
    MetricsMismatch,
    BearingMismatch,
    PaddingMismatch,
    Suppressed,
    Offscreen,
    CompositeEligible,
}

internal readonly record struct FrameTracePreviewDecision(
    FrameTracePreviewSelection Selection,
    FrameTracePreviewReason Reason,
    double? RequestZoom,
    double? CandidateZoom,
    double? PreviewZoom,
    bool? PreviewIntersects,
    bool? HoldSuppressed,
    bool? CenterMatches,
    bool? RequestZoomMatches,
    bool? MetricsMatch,
    bool? PreviewZoomMatches,
    bool? BearingMatches,
    bool? PaddingMatches,
    bool? CandidateCurrent);

internal readonly record struct FrameTraceContext(
    long SessionId,
    long OperationId,
    FrameTraceKind Kind,
    ulong Revision,
    long Generation,
    long SubmissionRevision,
    long InvalidationSequence,
    int ItemCount,
    bool Complete)
{
    internal FrameTraceRecord Event(
        FrameTraceStage stage,
        FrameTraceReason reason,
        bool imagePresent = false,
        bool intersects = false,
        FrameTraceErrorKind error = FrameTraceErrorKind.None,
        FrameTraceIdentity? identityOverride = null) =>
        new(this, stage, reason, imagePresent, intersects, error, identityOverride);

    internal FrameTraceRecord PreviewDecision(FrameTracePreviewDecision decision) =>
        new(this, FrameTraceStage.PreviewDecision, FrameTraceReason.None,
            false, false, FrameTraceErrorKind.None, null, decision);
}

internal readonly record struct FrameTraceIdentity(
    ulong Revision,
    long Generation,
    long SubmissionRevision,
    long InvalidationSequence,
    int ItemCount,
    bool Complete)
{
    internal static FrameTraceIdentity From(AdapterFrameIdentity identity) => new(
        identity.SnapshotRevision,
        identity.SessionGeneration,
        identity.SubmissionRevision,
        identity.InvalidationSequence,
        identity.ItemCount,
        identity.IsComplete);
}

internal readonly record struct FrameTraceRecord(
    FrameTraceContext Context,
    FrameTraceStage Stage,
    FrameTraceReason Reason,
    bool ImagePresent,
    bool Intersects,
    FrameTraceErrorKind Error,
    FrameTraceIdentity? IdentityOverride,
    FrameTracePreviewDecision? PreviewDecision = null);

internal static class FrameTraceClassification
{
    internal static FrameTraceErrorKind Classify(Exception exception) =>
        exception switch
        {
            OperationCanceledException => FrameTraceErrorKind.Cancelled,
            ObjectDisposedException => FrameTraceErrorKind.Disposed,
            ArgumentException => FrameTraceErrorKind.Argument,
            InvalidOperationException => FrameTraceErrorKind.InvalidOperation,
            _ => FrameTraceErrorKind.Other,
        };
}

/// <summary>An interactive Avalonia map. Set <see cref="StyleUri"/> or call <see cref="SetMapStyle"/>, then use <see cref="Map"/> to add overlays and handle events.</summary>
/// <example>
/// <code language="xml"><![CDATA[
/// <mosaica:MapControl xmlns:mosaica="using:Mosaica.UI.Avalonia" x:Name="Map" Zoom="12" />
/// ]]></code>
/// <code language="csharp"><![CDATA[
/// Map.Center = new LngLat(139.767, 35.681);
/// Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
/// Map.Map.AddOverlay(new MapMarker("station", Map.Center, new MapOverlayColor(212, 50, 43, 255)));
/// Map.Map.Clicked += (_, e) => Console.WriteLine(e.Location);
/// ]]></code>
/// <code language="csharp"><![CDATA[
/// // Later, when the window closes, on the UI thread:
/// await Map.DisposeAsync();
/// ]]></code>
/// </example>
public sealed partial class MapControl : global::Avalonia.Controls.Control, IAsyncDisposable
{
    private static long _nextFrameTraceSessionId;
    private readonly MapController _controller;
    private readonly FrameTraceCollector? _frameTraceCollector;
    private readonly Action<FrameTraceRecord>? _frameTraceSink;
    private readonly CameraRefreshCoalescer _interactiveRefresh;
    private R0CorrelationCollector? _r0CorrelationCollector;
    private long _nextR0RequestSequence;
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
    private readonly MapInputInteraction _inputInteraction = new();
    private bool _isPanning => _inputInteraction.IsPanning;
    private object _panInteractionEpoch => _inputInteraction.Epoch;
    internal bool IsPanningForTesting => _inputInteraction.IsPanning;
    internal object PanInteractionEpochForTesting => _inputInteraction.Epoch;

    internal void SetPanFlagForTesting(bool panning)
    {
        EnsureUiThread();
        if (panning) _inputInteraction.ActivatePan();
        else _inputInteraction.EndPan();
    }
    private IPointer? _activePointer;
    private Point _previousPointer;
    // Input state must survive retirement of a temporary display image.
    private LngLat? _panInputCenter;
    private bool _panPreviewHeldForBuffer;
    private bool _panReleaseRequestInProgress;
    private MapSnapshot? _panReleaseSnapshot;
    private MapCamera? _panReleaseCamera;
    private PanPreviewImage? _panPreviewImage;
    private void SetPanPreviewImage(PanPreviewImage? value)
    {
        if (!ReferenceEquals(_panPreviewImage, value)) _presentationAdapter?.ClearPreviewDrawnMapping();
        RevokePreviewHoldRight(value);
        _panPreviewImage = value;
    }
    private PanPreviewImage? _panPreviewRetainedBase;
    private PanPreviewDisplayEligibility? _panPreviewDisplayEligibility;
    private AdapterFrameIdentity? _panPreviewCandidateIdentity;
    private LngLat? _panPreviewCenter;
    private LngLat? _panPreviewVisualCenter;
    private int _suppressRetainedFrameForPanPreview;
    private bool _panPreviewCaptureAttempted;
    private bool _panPreviewMovementDisabled;
    private int _invalidateRequestCount;
    private int _renderPassCount;

    internal Action<AdapterFrameIdentity>? AfterCandidatePreviewCaptureForTesting { get; set; }
    internal Action<CandidatePreviewCaptureResult>? CandidatePreviewCaptureResultForTesting { get; set; }
    internal Action? BeforeCandidatePreviewHandoffForTesting { get; set; }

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
        StyleUriProperty.Changed.AddClassHandler<MapControl>(static (control, _) => control.OnStyleUriChanged());
        StyleLoadOptionsProperty.Changed.AddClassHandler<MapControl>(static (control, _) => control.OnStyleLoadOptionsChanged());
        IsTileVisibilityDiagnosticsEnabledProperty.Changed.AddClassHandler<MapControl>(
            static (control, args) => control.OnTileVisibilityDiagnosticsEnabledChanged(args));
    }

    /// <summary>Creates a map control without a style.</summary>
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
        _separatedImageBudget = new()
        {
            // Drop only the optional compositor reference. A pinch that has
            // already borrowed an image owns a separate lease.
            ReclaimOptionalTouchDraw = () =>
            {
                var handler = Volatile.Read(ref _compositionHandler);
                handler?.ClearLastTouchDraw();
                // So is the UI's borrow of the frame a stopped inertia handed
                // over. First: releasing the stand-in posts the hold's end,
                // which may take the source away on the UI thread.
                ReclaimInertiaWheelSource();
                // A held stand-in is optional too: the next image must be reservable.
                handler?.ReleaseStandIn();
            },
        };
        var camera = new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero);
        _controller = new MapController(
            new ViewportSnapshot(camera, new ViewportMetrics(new SizeD(0, 0), 1)),
            renderer: null,
            coordinatorOptions,
            readyNotification: OnReadyNotification,
            timeProvider: timeProvider,
            tileVisibilityNotification: OnTileVisibilityNotification,
            runtimeInvalidate: OnRuntimeInvalidate);
        _frameTraceCollector = TryCreateFrameTraceCollector();
        _frameTraceSink = _frameTraceCollector is null ? null : RecordFrameTrace;
        _animationClock = timeProvider ?? TimeProvider.System;
        _animationScheduler = animationFrameScheduler ?? new AvaloniaAnimationFrameScheduler(this);
        _interactiveRefresh = new CameraRefreshCoalescer(
            _animationScheduler,
            _controller.Refresh);
        Focusable = true;
    }

    /// <summary>Identifies the Center property for Avalonia bindings.</summary>
    public static readonly StyledProperty<LngLat> CenterProperty =
        AvaloniaProperty.Register<MapControl, LngLat>(
            nameof(Center), coerce: static (control, value) => ((MapControl)control).CoerceCenter(value));

    /// <summary>
    /// Gets or sets the minimum camera zoom of this control. It can be set before or after
    /// <see cref="Map"/> is first read; wheel, double-click, pinch, <see cref="Zoom"/> and
    /// <see cref="MapModel.SetCamera"/> all stay inside the effective range. A value that is
    /// not finite or outside 0 to 30 throws
    /// <see cref="ArgumentOutOfRangeException"/>. When it exceeds <see cref="MaximumZoom"/>, the
    /// effective maximum becomes this value; the getters keep the requested values.
    /// </summary>
    public static readonly StyledProperty<double> MinimumZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(MinimumZoom),
            defaultValue: 0,
            coerce: static (control, value) => ((MapControl)control).CoerceMinimumZoom(value));

    /// <summary>
    /// Gets or sets the maximum camera zoom of this control. It can be set before or after
    /// <see cref="Map"/> is first read. A value that is not finite or outside
    /// 0 to 30 throws <see cref="ArgumentOutOfRangeException"/>.
    /// When it is below <see cref="MinimumZoom"/>, the effective maximum is
    /// <see cref="MinimumZoom"/>; the getter keeps the requested value.
    /// </summary>
    public static readonly StyledProperty<double> MaximumZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(MaximumZoom),
            defaultValue: TileId.MaxZoomLevel,
            coerce: static (control, value) => ((MapControl)control).CoerceMaximumZoom(value));

    /// <summary>Identifies the Zoom property for Avalonia bindings.</summary>
    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<MapControl, double>(
            nameof(Zoom), defaultValue: 0, coerce: static (control, value) => ((MapControl)control).CoerceZoom(value));

    internal static readonly StyledProperty<CompiledStyle?> StyleProperty =
        AvaloniaProperty.Register<MapControl, CompiledStyle?>(
            nameof(Style), coerce: static (control, value) => ((MapControl)control).CoerceLegacyProperty(value));

    internal static readonly StyledProperty<StyleRuntimeBinding?> StyleRuntimeBindingProperty =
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

    internal static readonly StyledProperty<IMvtTileSource?> SourceProperty =
        AvaloniaProperty.Register<MapControl, IMvtTileSource?>(
            nameof(Source), coerce: static (control, value) => ((MapControl)control).CoerceLegacyProperty(value));

    /// <summary>Identifies the AttributionDisplayMode property for Avalonia bindings.</summary>
    public static readonly StyledProperty<AttributionDisplayMode> AttributionDisplayModeProperty =
        AvaloniaProperty.Register<MapControl, AttributionDisplayMode>(
            nameof(AttributionDisplayMode),
            defaultValue: AttributionDisplayMode.Default,
            coerce: static (_, value) => Enum.IsDefined(value)
                ? value
                : throw new ArgumentOutOfRangeException(nameof(value)));

    /// <summary>Identifies the read-only CurrentAttribution property for Avalonia bindings.</summary>
    public static readonly DirectProperty<MapControl, AttributionSnapshot?> CurrentAttributionProperty =
        AvaloniaProperty.RegisterDirect<MapControl, AttributionSnapshot?>(
            nameof(CurrentAttribution),
            static control => control.CurrentAttribution);

    /// <summary>Enables the opt-in tile visibility diagnostic capture and poll.</summary>
    internal static readonly StyledProperty<bool> IsTileVisibilityDiagnosticsEnabledProperty =
        AvaloniaProperty.Register<MapControl, bool>(
            nameof(IsTileVisibilityDiagnosticsEnabled), defaultValue: false);

    internal static readonly DirectProperty<MapControl, string?> SourceStyleDiagnosticProperty =
        AvaloniaProperty.RegisterDirect<MapControl, string?>(
            nameof(SourceStyleDiagnostic),
            static control => control.SourceStyleDiagnostic);

    /// <summary>Read-only current tile visibility diagnostic snapshot.</summary>
    internal static readonly DirectProperty<MapControl, TileVisibilitySnapshot?>
        TileVisibilitySnapshotProperty =
            AvaloniaProperty.RegisterDirect<MapControl, TileVisibilitySnapshot?>(
                nameof(TileVisibilitySnapshot),
                static control => control.TileVisibilitySnapshot);

    /// <summary>Geographic position at the center of the map.</summary>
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

    /// <summary>Fractional zoom level constrained by the effective zoom range.</summary>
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

    /// <summary>Requested lower zoom limit from 0 to 30. It takes precedence over a smaller maximum.</summary>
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

    /// <summary>Requested upper zoom limit from 0 to 30. The effective limit is at least MinimumZoom.</summary>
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

    internal CompiledStyle? Style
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

    internal StyleRuntimeBinding? StyleRuntimeBinding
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

    internal IMvtTileSource? Source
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

    /// <summary>Selects built-in credits or attribution displayed by the application.</summary>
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

    /// <summary>The credits for the current map, or null when there are none yet. Watch <see cref="CurrentAttributionProperty"/> for changes. With <see cref="AttributionDisplayMode"/> set to <see cref="Mosaica.UI.Avalonia.AttributionDisplayMode.HostProvided"/>, show these credits in your app.</summary>
    public AttributionSnapshot? CurrentAttribution => _currentAttribution;

    internal event EventHandler<AttributionSnapshotChangedEventArgs>? AttributionSnapshotChanged;

    /// <summary>Gets or sets whether tile visibility diagnostics are enabled.</summary>
    /// <remarks>
    /// Disabled by default. Enabling updates <see cref="TileVisibilitySnapshot"/>.
    /// Read the notification delivery notes before subscribing.
    /// </remarks>
    internal bool IsTileVisibilityDiagnosticsEnabled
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

    internal string? SourceStyleDiagnostic => _sourceStyleDiagnostic;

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
    internal TileVisibilitySnapshot? TileVisibilitySnapshot => _tileVisibilitySnapshot;

    internal event EventHandler<LegacyMapCameraChangedEventArgs>? LegacyCameraChanged;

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
    internal R0CorrelationCollector? R0CorrelationCollectorForTesting =>
        Volatile.Read(ref _r0CorrelationCollector);
    internal bool IsR0CorrelationEnabled => Volatile.Read(ref _r0CorrelationCollector) is not null;
    internal long R0RequestSequenceForTesting => Interlocked.Read(ref _nextR0RequestSequence);

    internal void RecordR0RequestCorrelationLoss(long count = 1) =>
        Volatile.Read(ref _r0CorrelationCollector)?.RecordRequestCorrelationLoss(count);

    /// <summary>Enables bounded internal R0 correlation for an explicitly opted-in run.</summary>
    internal void EnableR0Correlation(Action<R0InternalEvent> sink, int capacity = R0CorrelationCollector.DefaultCapacity,
        TimeSpan? drainTimeout = null)
    {
        EnsureUiThread();
        if (_disposed) throw new ObjectDisposedException(nameof(MapControl));
        if (_r0CorrelationCollector is not null)
            throw new InvalidOperationException("R0 correlation is already enabled for this control.");

        _r0CorrelationCollector = new R0CorrelationCollector(sink, capacity, drainTimeout);
    }

    /// <summary>Enables the sample-only scalar bridge for an explicitly opted-in raw capture.</summary>
    internal SampleRawCaptureHandle EnableSampleRawCapture(
        Action<SampleRawEvent> sink,
        int capacity = R0CorrelationCollector.DefaultCapacity,
        TimeSpan? drainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        EnableR0Correlation(value => sink(SampleRawEvent.From(value)), capacity, drainTimeout);
        return new SampleRawCaptureHandle(
            Volatile.Read(ref _r0CorrelationCollector)
                ?? throw new InvalidOperationException("The R0 collector was not installed."));
    }

    internal bool TryCreateR0RequestKey(MapCamera camera, MapViewport viewport, out R0RequestKey requestKey)
    {
        if (Volatile.Read(ref _r0CorrelationCollector) is null)
        {
            requestKey = default;
            return false;
        }

        try
        {
            // R0RequestKey owns the same validation contract as its immutable payload.
            _ = new R0RequestKey(1, camera, viewport);
        }
        catch (ArgumentException)
        {
            // Instrumentation must not change how the regular input path reports invalid requests.
            requestKey = default;
            return false;
        }

        long sequence;
        while (true)
        {
            var current = Interlocked.Read(ref _nextR0RequestSequence);
            if (current == long.MaxValue)
            {
                requestKey = default;
                return false;
            }
            sequence = current + 1;
            if (Interlocked.CompareExchange(ref _nextR0RequestSequence, sequence, current) == current)
                break;
        }

        requestKey = new R0RequestKey(sequence, camera, viewport);
        return true;
    }

    internal void ApplyReadyNotificationForTesting(MapController.ReadyNotification notification) =>
        ApplyReadyNotification(notification);

    internal void RuntimeInvalidateForTesting(long generation) => OnRuntimeInvalidate(generation);
    internal int RenderPassCountForTesting => Volatile.Read(ref _renderPassCount);
    internal bool IsAnimationFramePendingForTesting => _interactiveRefresh.IsFramePending;
    internal Exception? DisposeFaultForTesting => _disposeFault;
    internal Action? FrameTraceRecordFailureForTesting { get; set; }
    internal FrameTraceRecord[] FrameTraceRecordsForTesting => _frameTraceCollector?.Snapshot() ?? [];

    internal void RecordFrameTraceForTesting(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        var collector = _frameTraceCollector;
        if (collector is null) return;
        var context = new FrameTraceContext(
            collector.SessionId,
            long.MaxValue,
            FrameTraceKind.Accepted,
            ulong.MaxValue,
            long.MinValue,
            long.MaxValue,
            long.MinValue,
            int.MaxValue,
            true);
        for (var index = 0; index < count; index++)
            RecordFrameTrace(context.Event(
                FrameTraceStage.RenderException,
                FrameTraceReason.Failed,
                imagePresent: true,
                intersects: true,
                error: FrameTraceErrorKind.InvalidOperation));
    }

    private static FrameTraceCollector? TryCreateFrameTraceCollector()
    {
        try
        {
            return string.Equals(
                    Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE"),
                    "1",
                    StringComparison.Ordinal)
                ? new FrameTraceCollector(Interlocked.Increment(ref _nextFrameTraceSessionId))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private FrameTraceContext? CreateFrameTraceContext(
        AdapterFrameIdentity identity,
        bool allocateOperation = true,
        FrameTraceKind kind = FrameTraceKind.Accepted)
    {
        var collector = _frameTraceCollector;
        if (collector is null) return null;
        return new FrameTraceContext(
            collector.SessionId,
            allocateOperation ? collector.NextOperationId() : 0,
            kind,
            identity.SnapshotRevision,
            identity.SessionGeneration,
            identity.SubmissionRevision,
            identity.InvalidationSequence,
            identity.ItemCount,
            identity.IsComplete);
    }

    private FrameTraceContext? CreateFrameTraceContext(PanPreviewImage preview)
    {
        var collector = _frameTraceCollector;
        if (collector is null) return null;
        var origin = preview.TraceContext;
        if (origin is { } existing)
            return existing with { OperationId = collector.NextOperationId() };
        if (_adapterFrameIdentity is { } identity)
            return CreateFrameTraceContext(identity, kind: FrameTraceKind.Preview);
        return new FrameTraceContext(
            collector.SessionId, collector.NextOperationId(), FrameTraceKind.Preview,
            0, 0, 0, 0, 0, false);
    }

    private void RecordFrameTrace(FrameTraceRecord traceEvent)
    {
        var collector = _frameTraceCollector;
        if (collector is null) return;
        try
        {
            FrameTraceRecordFailureForTesting?.Invoke();
            collector.Record(traceEvent);
        }
        catch
        {
            collector.RecordDrop();
        }
    }

    private void RecordFrameTracePreviewDecision(
        FrameTraceContext context,
        FrameTracePreviewDecision decision)
    {
        RecordFrameTrace(context.PreviewDecision(decision));
    }

    private Action<FrameTraceRecord>? FrameTraceSink => _frameTraceSink;

    private bool IsFrameCurrentWithTrace(AdapterFrameIdentity identity, FrameTraceContext? context)
    {
        var current = _presentationAdapter!.IsFrameCurrent(identity);
        if (context is { } traceContext)
            RecordFrameTrace(traceContext.Event(
                FrameTraceStage.Current,
                current ? FrameTraceReason.Current : FrameTraceReason.Stale));
        return current;
    }

    private static bool TraceRectIntersects(Size rectSize, Size viewportSize)
    {
        var width = Math.Max(0, Math.Min(rectSize.Width, viewportSize.Width));
        var height = Math.Max(0, Math.Min(rectSize.Height, viewportSize.Height));
        return width > 0 && height > 0;
    }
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

    /// <summary>Exposes the map to assistive technology as a named map control.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new MapControlAutomationPeer(this);

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        EnsureUiThread();
        var arranged = base.ArrangeOverride(finalSize);
        ArrangeCompositionPresentation(arranged);
        UpdatePresentationViewport(new SizeD(arranged.Width, arranged.Height), GetRenderScaling());
        ResumeOrStartStyleEntry(arranged);
        return arranged;
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        base.OnAttachedToVisualTree(e);
        _hitTopLevel = TopLevel.GetTopLevel(this);
        if (_hitTopLevel is { } hitTopLevel) hitTopLevel.ScalingChanged += OnHitScalingChanged;
        StartStyleRequestIfReady(Bounds.Size);
        if (!EndPanInertia(commit: false)) ResetWheelInput();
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

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHitScaling();
        _viewportSyncTicket++;
        _viewportSyncPending = false;
        _synchronizedViewportMetrics = null;
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        StopPointerInteraction(refreshCoverage: false);
        CancelStyleRequest();
        _styleEntryArrangedSize = null;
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

    private int _presentationRenderDepth;

    /// <summary>Draws the current map into the drawing context supplied by Avalonia.</summary>
    public override void Render(DrawingContext context)
    {
        EnsureUiThread();
        _presentationRenderDepth++;
        try { RenderCore(context); }
        finally
        {
            if (--_presentationRenderDepth == 0)
            {
                PostPendingPanCenterAfterRender();
                PostResumedPanBufferAfterRender();
            }
        }
    }

    private void RenderCore(DrawingContext context)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _renderPassCount);
        QueuePresentationViewportSync();
        base.Render(context);
        // Drawing a background also keeps the control hit-testable in headless
        // and desktop composition paths.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (TryRenderPresentationAdapter(context))
        {
            RenderAdapterOverlay(context);
            if (!HasCompositionPresentationForTesting) RenderAttributionOverlay(context);
            else QueueCompositionAttributionInvalidation();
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

    private IPointer? _doubleClickPointer;
    internal double WheelRemainderForTesting => _inputInteraction.WheelRemainderForTesting;

    internal void CancelDoubleClickCandidate()
    {
        var pointer = _doubleClickPointer;
        _doubleClickPointer = null;
        _inputInteraction.CancelDoubleClick();
        if (pointer is not null && ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
    }

    /// <inheritdoc/>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var syntheticAfterTouch = e.Pointer.Type == PointerType.Mouse
            && _touch.BlocksMouseDoubleClick(ToScreen(e.GetPosition(this)), TouchTime());
        if (!e.Pointer.IsPrimary || !_isPanning) _clickPress = null;
        if (HandleTouchPressed(e)) return;
        if (TouchOwnsInput && _presentationMode == MapPresentationMode.AdapterLive)
        { ConsumeTouch(e); return; }
        if (_presentationMode == MapPresentationMode.AdapterLive && e.Pointer.Type == PointerType.Mouse
            && e.ClickCount == 2 && _touch.BlocksMouseDoubleClick(ToScreen(e.GetPosition(this)), TouchTime()))
        { ConsumeTouch(e); return; }
        if (_touchDisplay is not null) CancelTouch(releaseContacts: false);
        else _touch.CancelTaps();
        var stoppedInertia = false;
        if (e.Pointer.IsPrimary)
        {
            ClearPressPresentationHold();
            var pointBeforeStop = e.GetCurrentPoint(this);
            stoppedInertia = EndPanInertia(commit: true, handToPress: e.Pointer.Type != PointerType.Mouse
                || (pointBeforeStop.Properties.IsLeftButtonPressed && e.ClickCount != 2));
        }
        base.OnPointerPressed(e);
        EnsureUiThread();
        CancelDoubleClickCandidate();
        if (TryActivateAttributionAt(e.GetPosition(this)))
        {
            if (e.Pointer.IsPrimary) ClearPressPresentationHold();
            if (e.Pointer.IsPrimary) ResetWheelInput();
            e.Handled = true;
            return;
        }
        if (_disposed || _isPanning || !e.Pointer.IsPrimary || !CanStartPointerInput())
        {
            if (e.Pointer.IsPrimary) ClearPressPresentationHold();
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (_presentationMode == MapPresentationMode.AdapterLive && e.Pointer.Type == PointerType.Mouse
            && point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed && e.ClickCount == 2)
        {
            _inputInteraction.BeginDoubleClick(new ScreenPoint(point.Position.X, point.Position.Y));
            _doubleClickPointer = e.Pointer;
            e.Pointer.Capture(this);
        }
        else
        {
            if (!syntheticAfterTouch && !stoppedInertia && point.Properties.IsLeftButtonPressed
                && !point.Properties.IsBarrelButtonPressed && !point.Properties.IsEraser && !point.Properties.IsInverted)
                _clickPress = BeginMapClick(e.Pointer, point.Position);
            _compositionHandler?.PressHold?.Activate(_compositionSelection?.Current.Stamp.Revision ?? 0);
            BeginPointerPan(e.Pointer, point.Position);
            e.Pointer.Capture(this);
        }
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    private void BeginPointerPan(IPointer pointer, Point origin)
    {
        ResetWheelInput();
        _inputInteraction.AdvancePanEpoch();
        ClearPendingPanCenter();
        PreserveReadyImageForSinglePan();
        // Without an accepted snapshot there are no old pixels to preserve;
        // a no-op click must not cancel the only Single building the first image.
        InvalidatePanBufferGeneration(preserveSingle: _adapterAcceptedSnapshot is null);
        _presentationAdapter?.ClearDrawnMappingForPan();
        _panPreviewMovementDisabled = !TryPrepareRetainedPreviewForPress();
        _inputInteraction.ActivatePan();
        _panInputCenter = null;
        _activePointer = pointer;
        _previousPointer = origin;
        if (pointer.Type == PointerType.Mouse && _presentationMode == MapPresentationMode.AdapterLive)
            BeginPanInertiaSamples();
        _panPreviewCaptureAttempted = false;
    }

    /// <inheritdoc/>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (HandleTouchMoved(e)) return;
        if (TouchOwnsInput && _presentationMode == MapPresentationMode.AdapterLive)
        { ConsumeTouch(e); return; }
        base.OnPointerMoved(e);
        EnsureUiThread();
        if (ReferenceEquals(_doubleClickPointer, e.Pointer) && _inputInteraction.DoubleClickOrigin is { } origin)
        {
            if (!ReferenceEquals(e.Pointer.Captured, this) || _disposed || !CanStartPointerInput())
            {
                CancelDoubleClickCandidate();
                return;
            }
            var position = e.GetPosition(this);
            if (_inputInteraction.IsWithinDoubleClickDragTolerance(new ScreenPoint(position.X, position.Y)))
            {
                e.PreventGestureRecognition();
                e.Handled = true;
                return;
            }
            _doubleClickPointer = null; // Keep the capture when handing it to the pan.
            _inputInteraction.CancelDoubleClick();
            BeginPointerPan(e.Pointer, new Point(origin.X, origin.Y));
        }
        if (_disposed
            || !_isPanning
            || !ReferenceEquals(_activePointer, e.Pointer))
        {
            return;
        }

        var current = e.GetPosition(this);
        if (current != _previousPointer) _clickPress = null;
        if (current != _previousPointer && !TryResumeDragPreview())
        {
            e.PreventGestureRecognition();
            e.Handled = true;
            return;
        }
        if (current != _previousPointer) ClearInertiaRelease();
        RecordPanInertiaSample(e.Pointer, _previousPointer, current);
        var viewport = GetInputViewport();
        var requestedCenter = MapInputInteraction.DragCenter(
            viewport, new ScreenPoint(_previousPointer.X, _previousPointer.Y),
            new ScreenPoint(current.X, current.Y), subtractBeforeAdding: false);
        _compositionHandler?.PressHold?.Move(new(_previousPointer.X, _previousPointer.Y), new(current.X, current.Y),
            new(requestedCenter, viewport.Camera.Zoom));
        _panInputCenter = requestedCenter;
        if (_presentationMode == MapPresentationMode.AdapterLive
            && _panPreviewImage is null
            && _adapterFrameOwner?.HasReadyImages == true
            && System.Threading.Volatile.Read(ref _suppressRetainedFrameForPanPreview) == 0
            && !_panPreviewCaptureAttempted && !_panPreviewMovementDisabled)
        {
            _panPreviewCaptureAttempted = true;
            // Keep reentrant input guarded while capturing, but a temporarily
            // unusable target is not a permanent refusal for this drag.
            _panPreviewCaptureAttempted = TryCapturePanPreview() != PanPreviewCaptureResult.Deferred;
            // A capture may have been deferred for earlier moves in this same
            // drag. Position its pixels at the input center before this delta,
            // rather than discarding the movement already sent to the camera.
            if (_panPreviewImage is not null)
                _panPreviewVisualCenter = WebMercator.Unproject(viewport.Camera.CenterWorld);
        }
        if (_panPreviewImage is not null && !_panPreviewMovementDisabled)
        {
            MovePanPreviewVisualCenter(_previousPointer, current);
            _panPreviewCenter = requestedCenter;
            if (_resumedDrag is { } resumed) QueueResumedPanBuffer(resumed);
            else MaybeRequestPanBuffer();
            RequestInvalidate();
        }
        else
        {
            ClearPendingPanCenter();
            if (!RequestAdapterCamera(requestedCenter, viewport.Camera.Zoom))
                ApplyCamera(requestedCenter, viewport.Camera.Zoom, refreshCoverage: false);
        }
        _previousPointer = current;
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (HandleTouchReleased(e)) return;
        if (TouchOwnsInput && _presentationMode == MapPresentationMode.AdapterLive)
        { ConsumeTouch(e); return; }
        base.OnPointerReleased(e);
        EnsureUiThread();
        if (ReferenceEquals(_doubleClickPointer, e.Pointer))
        {
            var point = e.GetCurrentPoint(this);
            if (point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased) return;
            var anchor = new ScreenPoint(point.Position.X, point.Position.Y);
            var adapter = !_disposed && ReferenceEquals(e.Pointer.Captured, this)
                && _presentationMode == MapPresentationMode.AdapterLive && CanStartPointerInput()
                && _inputInteraction.IsWithinDoubleClickDragTolerance(anchor) ? _presentationAdapter : null;
            CancelDoubleClickCandidate();
            if (adapter is { IsInputEnabled: true } && ReferenceEquals(adapter, _presentationAdapter))
            {
                ResetWheelInput();
                adapter.RequestWheelSteps(WheelStepRequest.ForDoubleClick((e.KeyModifiers & KeyModifiers.Shift) != 0, anchor));
            }
            e.Handled = true;
            return;
        }
        if (_disposed
            || !_isPanning
            || !ReferenceEquals(_activePointer, e.Pointer))
        {
            return;
        }

        var press = _clickPress;
        _clickPress = null;
        var isClick = press is not null && ReferenceEquals(press.Pointer, e.Pointer)
            && ReferenceEquals(e.Pointer.Captured, this) && e.GetPosition(this) == press.Point
            && e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased;
        if (!TryBeginPanInertia(e.Pointer))
        {
            StopPointerInteraction(refreshCoverage: true, ordinaryRelease: true);
            if (isClick) FinishMapClick(press!, 4);
        }
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch) HandleTouchCaptureLost(e.Pointer);
        if (ReferenceEquals(_clickPress?.Pointer, e.Pointer) && !ReferenceEquals(e.Pointer.Captured, this))
            _clickPress = null;
        base.OnPointerCaptureLost(e);
        EnsureUiThread();
        if (ReferenceEquals(_doubleClickPointer, e.Pointer) && !ReferenceEquals(e.Pointer.Captured, this))
        {
            CancelDoubleClickCandidate();
            return;
        }
        if (_isPanning && ReferenceEquals(_activePointer, e.Pointer) && !ReferenceEquals(e.Pointer.Captured, this))
        {
            StopPointerInteraction(refreshCoverage: false);
        }
    }

    /// <inheritdoc/>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (TouchOwnsInput && _presentationMode == MapPresentationMode.AdapterLive)
        { ConsumeTouch(e); return; }
        _touch.CancelTaps();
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

        CancelDoubleClickCandidate();
        if (_presentationMode == MapPresentationMode.AdapterLive)
        {
            StopTouchGlide();
            ClearPressPresentationHold();
            EndPanInertia(commit: true, handToWheel: true);
            var adapter = _presentationAdapter!;
            var outermost = !_inputInteraction.IsHandlingWheel;
            try
            {
                return _inputInteraction.HandleWheel(delta, new ScreenPoint(pointer.X, pointer.Y),
                    adapter.ReadWheelVersion, request =>
                    {
                        _panInputCenter = null;
                        return adapter.RequestWheelSteps(request);
                    });
            }
            finally
            {
                if (outermost) FinishDeferredWheelInvalidation();
                // A wheel that sent no input never takes the stopped frame.
                if (outermost && Volatile.Read(ref _inertiaWheelSource) is { Input: null } unbound)
                    ReleaseInertiaWheelSource(unbound);
            }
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
        EndCompositionPresentation(PresentationInvalidation.Dispose);
        _disposed = true;
        _appliedMapStyle = null;
        DetachHitScaling();
        CancelStyleRequest();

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
        finally
        {
            await DisposeStyleEntryAsync().ConfigureAwait(false);
            var correlationCollector = Interlocked.Exchange(ref _r0CorrelationCollector, null);
            try
            {
                if (correlationCollector is not null)
                    await correlationCollector.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref _disposeFault, exception, null);
            }
            finally
            {
                _frameTraceCollector?.Dump();
            }
        }
    }

    private sealed class FrameTraceCollector
    {
        private const int Capacity = 256;
        private readonly object _gate = new();
        private readonly FrameTraceRecord[] _ring = new FrameTraceRecord[Capacity];
        private int _next;
        private int _count;
        private long _nextOperationId;
        private long _overwritten;
        private long _dropped;
        private int _dumped;

        internal FrameTraceCollector(long sessionId) => SessionId = sessionId;

        internal long SessionId { get; }
        internal long NextOperationId() => Interlocked.Increment(ref _nextOperationId);

        internal void Record(FrameTraceRecord traceEvent)
        {
            try
            {
                lock (_gate)
                {
                    if (_dumped != 0)
                    {
                        _dropped++;
                        return;
                    }

                    _ring[_next] = traceEvent;
                    _next = (_next + 1) % Capacity;
                    if (_count == Capacity) _overwritten++;
                    else _count++;
                }
            }
            catch
            {
                RecordDrop();
            }
        }

        internal void RecordDrop()
        {
            try { Interlocked.Increment(ref _dropped); }
            catch { }
        }

        internal FrameTraceRecord[] Snapshot()
        {
            lock (_gate)
            {
                var result = new FrameTraceRecord[_count];
                var start = (_next - _count + Capacity) % Capacity;
                for (var index = 0; index < _count; index++)
                    result[index] = _ring[(start + index) % Capacity];
                return result;
            }
        }

        internal void Dump()
        {
            if (Interlocked.Exchange(ref _dumped, 1) != 0) return;

            // This is a point-in-time snapshot. A compositor callback may arrive
            // later and be counted as dropped without changing the already-written
            // header; therefore an absent RenderEnd in the dump is not proof that
            // the operation never executed.
            FrameTraceRecord[] snapshot;
            long overwritten;
            long dropped;
            try
            {
                lock (_gate)
                {
                    snapshot = new FrameTraceRecord[_count];
                    var start = (_next - _count + Capacity) % Capacity;
                    for (var index = 0; index < _count; index++)
                        snapshot[index] = _ring[(start + index) % Capacity];
                    overwritten = _overwritten;
                    dropped = _dropped;
                }
            }
            catch
            {
                RecordDrop();
                return;
            }

            try
            {
                var output = Console.Out;
                output.WriteLine($"FRAME_TRACE_BEGIN s={SessionId} n={snapshot.Length} over={overwritten} drop={dropped}");
                foreach (var traceEvent in snapshot)
                    output.WriteLine(FormatFrameTraceEvent(traceEvent));
                output.WriteLine($"FRAME_TRACE_END s={SessionId}");
            }
            catch
            {
                // stdout is best effort and must not change shutdown.
            }
        }

        private static string FormatFrameTraceEvent(FrameTraceRecord item)
        {
            var context = item.Context;
            if (item.PreviewDecision is { } decision)
            {
                var kind = context.Kind switch
                {
                    FrameTraceKind.Preview => "P",
                    FrameTraceKind.Accepted => "A",
                    _ => "Q",
                };
                return $"FRAME_TRACE s={context.SessionId} o={context.OperationId} k={kind} st=Dec sel={SelectionCode(decision.Selection)} r={ReasonCode(decision.Reason)} rev={context.Revision} rq={ZoomCode(decision.RequestZoom)} cz={ZoomCode(decision.CandidateZoom)} pv={ZoomCode(decision.PreviewZoom)} f=pi{BoolCode(decision.PreviewIntersects)},hs{BoolCode(decision.HoldSuppressed)},cm{BoolCode(decision.CenterMatches)},qz{BoolCode(decision.RequestZoomMatches)},mt{BoolCode(decision.MetricsMatch)},pz{BoolCode(decision.PreviewZoomMatches)},br{BoolCode(decision.BearingMatches)},pd{BoolCode(decision.PaddingMatches)},cu{BoolCode(decision.CandidateCurrent)}";
            }

            var identity = item.IdentityOverride;
            var revision = identity?.Revision ?? context.Revision;
            var generation = identity?.Generation ?? context.Generation;
            var submission = identity?.SubmissionRevision ?? context.SubmissionRevision;
            var invalidation = identity?.InvalidationSequence ?? context.InvalidationSequence;
            var itemCount = identity?.ItemCount ?? context.ItemCount;
            var complete = identity?.Complete ?? context.Complete;
            return $"FRAME_TRACE s={context.SessionId} o={context.OperationId} k={context.Kind} st={item.Stage} r={item.Reason} rev={revision} gen={generation} sub={submission} inv={invalidation} n={itemCount} c={(complete ? 1 : 0)} img={(item.ImagePresent ? 1 : 0)} hit={(item.Intersects ? 1 : 0)} err={item.Error}";
        }

        private static string SelectionCode(FrameTracePreviewSelection selection) => selection switch
        {
            FrameTracePreviewSelection.RetainedPreview => "keep",
            FrameTracePreviewSelection.CompositeProgress => "comp",
            _ => "fallback",
        };

        private static string ReasonCode(FrameTracePreviewReason reason) => reason switch
        {
            FrameTracePreviewReason.Panning => "pan",
            FrameTracePreviewReason.CandidateAbsent => "absent",
            FrameTracePreviewReason.CandidateIncomplete => "incomplete",
            FrameTracePreviewReason.CandidateStale => "stale",
            FrameTracePreviewReason.CenterMismatch => "center",
            FrameTracePreviewReason.RequestZoomMismatch => "reqzoom",
            FrameTracePreviewReason.PreviewZoomMismatch => "prevzoom",
            FrameTracePreviewReason.MetricsMismatch => "metrics",
            FrameTracePreviewReason.BearingMismatch => "bearing",
            FrameTracePreviewReason.PaddingMismatch => "padding",
            FrameTracePreviewReason.Suppressed => "suppressed",
            FrameTracePreviewReason.Offscreen => "offscreen",
            _ => "composite",
        };

        private static string BoolCode(bool? value) => value switch
        {
            true => "1",
            false => "0",
            _ => "?",
        };

        private static string ZoomCode(double? value) => value?.ToString("G", System.Globalization.CultureInfo.InvariantCulture) ?? "?";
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

        ApplyZoomRange();
    }

    private void OnMaximumZoomChanged(AvaloniaPropertyChangedEventArgs args)
    {
        EnsureUiThread();
        if (_disposed)
        {
            return;
        }

        ApplyZoomRange();
    }

    // Runs for every committed bound, including a cleared value or a change of the
    // effective priority. It first sends the committed pair to the model, which moves
    // its range and camera together in one snapshot, so the model always holds the
    // pair the getters show. Then it brings Zoom into the committed effective range;
    // in adapter mode the property follows the model without sending a camera input.
    private void ApplyZoomRange()
    {
        SubmitZoomRange(EffectiveZoomRange);
        var effectiveZoom = EffectiveZoomRange.Clamp(Zoom);
        if (effectiveZoom == Zoom)
        {
            return;
        }

        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant)
        {
            _cameraBatch = true;
            try
            {
                SetValue(ZoomProperty, effectiveZoom);
            }
            finally
            {
                _cameraBatch = false;
            }
            return;
        }

        // A range transaction supersedes an interactive callback before the
        // camera state is changed.  The coalescer may retain the physical
        // callback, but its generation is stale and it cannot submit it.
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

    private void CommitCamera(bool refreshCoverage = true, R0RequestKey? requestKey = null)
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

        var correlationQueue = Volatile.Read(ref _r0CorrelationCollector);
        if (requestKey is null && correlationQueue is not null
            && TryCreateR0RequestKey(
                new MapCamera(Center, Zoom),
                ToMapViewport(_controller.Viewport.Metrics),
                out var committedRequestKey))
        {
            requestKey = committedRequestKey;
        }

        _controller.SetCamera(newCamera, refreshCoverage, correlationQueue, requestKey);
        RequestInvalidate();
        if (!refreshCoverage)
        {
            _interactiveRefresh.Commit(newCamera);
        }

        LegacyCameraChanged?.Invoke(
            this,
            new LegacyMapCameraChangedEventArgs(
                WebMercator.Unproject(oldCamera.CenterWorld),
                oldCamera.Zoom,
                Center,
                Zoom));
    }

    private void ApplyCamera(LngLat center, double zoom, bool refreshCoverage = true)
    {
        var coercedCenter = CoerceCenter(center);
        var coercedZoom = CoerceZoom(zoom);
        var oldCamera = _presentationMode == MapPresentationMode.Unclaimed
            ? CreateCamera(Center, Zoom)
            : _controller.Viewport.Camera;
        var newCamera = CreateCamera(coercedCenter, coercedZoom);
        if (oldCamera == newCamera)
        {
            return;
        }

        R0RequestKey? requestKey = null;
        if (IsR0CorrelationEnabled && TryCreateR0RequestKey(
            new MapCamera(coercedCenter, coercedZoom),
            ToMapViewport(_controller.Viewport.Metrics),
            out var capturedRequestKey))
        {
            requestKey = capturedRequestKey;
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
        CommitCamera(refreshCoverage, requestKey);
    }

    private static MapViewport ToMapViewport(ViewportMetrics metrics) => new(
        metrics.LogicalSize.Width,
        metrics.LogicalSize.Height,
        metrics.DeviceScale);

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

    private ViewportMetrics? _synchronizedViewportMetrics;
    private MapPresentationMode _synchronizedViewportMode;
    private object? _synchronizedViewportAdapter;
    private bool _viewportSyncPending;
    private long _viewportSyncTicket;

    private bool IsPresentationViewportSynchronized(ViewportMetrics metrics) =>
        _synchronizedViewportMetrics == metrics && _synchronizedViewportMode == _presentationMode
        && ReferenceEquals(_synchronizedViewportAdapter, _presentationAdapter);

    // Render must not mutate viewport consumers: they can invalidate this visual.
    private void QueuePresentationViewportSync()
    {
        var metrics = new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
        if (_disposed || !this.IsAttachedToVisualTree() || _viewportSyncPending
            || IsPresentationViewportSynchronized(metrics)) return;
        var ticket = ++_viewportSyncTicket;
        _viewportSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (ticket != _viewportSyncTicket) return;
            try
            {
                if (_disposed || !this.IsAttachedToVisualTree()) return;
                var current = new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling());
                if (!IsPresentationViewportSynchronized(current))
                    UpdatePresentationViewport(current.LogicalSize, current.DeviceScale);
            }
            finally { if (ticket == _viewportSyncTicket) _viewportSyncPending = false; }
        }, DispatcherPriority.Background);
    }

    private void UpdatePresentationViewport(SizeD logicalSize, double deviceScale)
    {
        if (_disposed) return;
        ObserveHitViewport(logicalSize, deviceScale);
        var carryTouch = OwnsCapacityResizeMetrics(logicalSize, deviceScale);
        if (_synchronizedViewportMetrics != new ViewportMetrics(logicalSize, deviceScale))
        {
            carryTouch = carryTouch || CarryCapacityBlockedTouchAcrossResize(logicalSize, deviceScale);
            if (!carryTouch) CancelTouch(releaseContacts: false);
            ClearPressPresentationHold();
            CancelInertiaHandoff();
            ClearPendingPanCenter();
            InvalidateWheelFrameAcquisition();
            ClearWheelEarlyImage();
        }
        if (!carryTouch) ReframeCompositionMetrics(logicalSize, deviceScale);
        if (!RequestAdapterViewport(logicalSize, deviceScale, out var delivered))
        {
            UpdateViewportMetrics(logicalSize, deviceScale);
        }
        else if (!delivered)
        {
            // The adapter refused the size (it has not started yet). Leave it
            // unsynchronized so the next render pass sends it again.
            _synchronizedViewportMetrics = null;
            return;
        }
        _synchronizedViewportMetrics = new ViewportMetrics(logicalSize, deviceScale);
        _synchronizedViewportMode = _presentationMode;
        _synchronizedViewportAdapter = _presentationAdapter;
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

        return EffectiveZoomRange.Clamp(value);
    }

    /// <summary>
    /// The one effective range made from the requested bounds. The getters keep
    /// the requested values; when MinimumZoom exceeds MaximumZoom the effective
    /// maximum is MinimumZoom.
    /// </summary>
    internal MapZoomRange EffectiveZoomRange => MapZoomRange.Normalize(MinimumZoom, MaximumZoom);

    private double CoerceMinimumZoom(double value)
    {
        if (!MapZoomRange.IsPhysical(value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinimumZoom),
                value,
                $"MinimumZoom must be finite and in [0, {TileId.MaxZoomLevel}].");
        }

        if (value != GetValue(MinimumZoomProperty))
        {
            ValidateZoomRange(MapZoomRange.Normalize(value, MaximumZoom));
        }

        return value;
    }

    private double CoerceMaximumZoom(double value)
    {
        if (!MapZoomRange.IsPhysical(value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumZoom),
                value,
                $"MaximumZoom must be finite and in [0, {TileId.MaxZoomLevel}].");
        }

        if (value != GetValue(MaximumZoomProperty))
        {
            ValidateZoomRange(MapZoomRange.Normalize(MinimumZoom, value));
        }

        return value;
    }

    // Before a bound commits: asks the live adapter's model whether it would accept
    // the proposed range, without changing it. A rejection (attribution policy)
    // propagates from the setter and leaves the bound, the model and the camera unchanged.
    private void ValidateZoomRange(MapZoomRange range)
    {
        if (!_disposed && _presentationMode == MapPresentationMode.AdapterLive)
        {
            _presentationAdapter!.ValidateZoomRange(range);
        }
    }

    // After a bound commits: sends the committed pair to the live adapter's model.
    // The adapter records it even before a model is bound; a model that is created
    // later starts with it.
    private void SubmitZoomRange(MapZoomRange range)
    {
        if (!_disposed && _presentationMode == MapPresentationMode.AdapterLive)
        {
            _presentationAdapter!.SubmitZoomRange(range);
        }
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

    private void StopPointerInteraction(bool refreshCoverage, bool ordinaryRelease = false)
    {
        _clickPress = null;
        var resumedRelease = ordinaryRelease ? _resumedDrag : null;
        EndResumedDrag(keepPreview: ordinaryRelease);
        if (!ordinaryRelease || _compositionHandler?.PressHold is { HasMoved: false }) ClearPressPresentationHold();
        CancelDoubleClickCandidate();
        if (EndPanInertia(commit: false)) return;
        if (!ordinaryRelease) ClearInertiaRelease();
        if (!ordinaryRelease) ResetWheelInput();
        _panInertiaSamples.Clear();
        ClearPendingPanCenter();
        // Ending a pan changes acquisition rights, not necessarily the final
        // Single's immutable rendering inputs. Request outcome decides that.
        InvalidatePanBufferGeneration(preserveSingle: _isPanning && !_disposed,
            preserveReleasePresentation: ordinaryRelease);
        var finalInputCenter = _panInputCenter;
        var hadPreview = _panPreviewImage is not null && !_panPreviewMovementDisabled;
        if (hadPreview)
        {
            if ((finalInputCenter ?? _panPreviewCenter) is { } center)
            {
                var camera = new MapCamera(center, Zoom);
                HoldVisiblePreviewForPanRelease(camera);
                _panReleaseRequestInProgress = _panReleaseSnapshot is not null;
                try
                {
                    if ((ordinaryRelease ? _presentationAdapter?.RequestReleaseCamera(camera)
                        : _presentationAdapter?.RequestCamera(camera)) != true)
                        ClearPanPreview();
                }
                finally { _panReleaseRequestInProgress = false; }
            }
            else
            {
                ClearPanPreview();
            }
            if (_panPreviewCandidateIdentity is not null)
                ClearPanPreview();
        }
        if (!hadPreview && _presentationMode == MapPresentationMode.AdapterLive
            && finalInputCenter is { } finalCenter)
        {
            var camera = new MapCamera(finalCenter, Zoom);
            if (ordinaryRelease) _presentationAdapter?.RequestReleaseCamera(camera);
            else _presentationAdapter?.RequestCamera(camera);
        }
        var pointer = _activePointer;
        _inputInteraction.EndPan();
        _panFinalFramePending = hadPreview && _panPreviewImage is not null;
        _panFinalCamera = new MapCamera(finalInputCenter ?? _panPreviewCenter ?? Center, Zoom);
        // A round trip can release at the stopped camera without issuing a new frame.
        // RetryAcquisition checks the full request key before advancing the sequence.
        if (resumedRelease?.DiscardedRequest is { } discarded
            && ReferenceEquals(resumedRelease.Adapter, _presentationAdapter)
            && _panFinalCamera == discarded.Snapshot.Camera)
            resumedRelease.Adapter.RetryAcquisition(discarded);
        _panPreviewMovementDisabled = false;
        _panInputCenter = null;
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

    internal void ResetWheelInput()
    {
        _inputInteraction.ResetWheel();
        FinishDeferredWheelInvalidation();
    }

    internal void RevokeTemporaryPanPreviewForNewRequest() => RevokeTemporaryPanPreviewForNewRequest(null);

    private void RevokeTemporaryPanPreviewForNewRequest(PanInertiaRun? handoffRun)
    {
        RevokeInertiaPacketEligibility(handoffRun);
        RetireTilePreview();
        var eligibility = System.Threading.Volatile.Read(ref _panPreviewDisplayEligibility);
        if (eligibility is null) return;
        System.Threading.Interlocked.Exchange(ref _suppressRetainedFrameForPanPreview, 1);
        eligibility.Invalidate();
    }

    // inputSequence: only the input that is emitting itself (EmitInput) names
    // its sequence; retiring the preview then keeps that same input's hold.
    // Every other caller (Apply, pan-buffer ends) expires as before.
    internal void RetireTemporaryPanPreviewForNewRequest(MapSnapshot? reappliedSnapshot = null, bool preserveSingle = false,
        ulong? inputSequence = null) =>
        RetireTemporaryPanPreviewForNewRequest(reappliedSnapshot, preserveSingle, null, inputSequence);

    private void RetireTemporaryPanPreviewForNewRequest(MapSnapshot? reappliedSnapshot, bool preserveSingle,
        PanInertiaRun? handoffRun, ulong? inputSequence = null)
    {
        InvalidatePanBufferGeneration(reappliedSnapshot, preserveSingle, handoffRun: handoffRun);
        if (Dispatcher.UIThread.CheckAccess() && _panReleaseRequestInProgress) return;
        if (Dispatcher.UIThread.CheckAccess() && _panReleaseSnapshot is not null)
        {
            ClearPanPreviewCore(suppressAcceptedFrame: true, preserveSingle, handoffRun, keepHoldOfInput: inputSequence);
            return;
        }
        if (global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
            && (_panPreviewCandidateIdentity is not null || _panPreviewHeldForBuffer))
        {
            ClearPanPreviewCore(suppressAcceptedFrame: true, preserveSingle, handoffRun, keepHoldOfInput: inputSequence);
            return;
        }
        RevokeTemporaryPanPreviewForNewRequest(handoffRun);
    }

    internal void RetireTemporaryPanPreviewForAppliedSnapshot(MapSnapshot snapshot)
    {
        if (_touchBasis is not null && _presentationAdapter?.ReadTouchCameraBasis() is { } live
            && !OwnsAppliedTouchSnapshot(live))
            CancelTouch(releaseContacts: false);
        if (_resumedDrag is { } resumed)
        {
            if (MatchesResumedStop(resumed, snapshot))
            {
                InvalidatePanBufferGeneration(snapshot, preserveSingle: true);
                return; // Keep only the preview and latest intent, not the old acquisition.
            }
            EndResumedDrag();
        }
        CheckPressPresentationCompatibility(snapshot);
        if (_compositionHandler?.PressHold is { } press
            && _presentationAdapter?.SnapshotForTesting is { } previous && snapshot.Camera != previous.Camera
            && !press.OwnsAppliedCamera(snapshot.InputOriginSequence)) ClearPressPresentationHold();
        if (Volatile.Read(ref _inertiaRelease) is { } hold && !hold.Matches(snapshot)) ClearInertiaRelease(hold);
        var finalCameraPending = _panFinalFramePending && snapshot.Camera == _panFinalCamera;
        RetirePanPreviewForAppliedSnapshot(snapshot);
        if (finalCameraPending && _panPreviewImage is not null) _panFinalFramePending = true;
    }

    internal void RetireFailedPressInput(AvaloniaMapPresentationAdapter adapter, ulong sequence)
    {
        var handler = _compositionHandler;
        if (ReferenceEquals(_presentationAdapter, adapter)) handler?.RetireFailedPressInput(sequence);
    }

    private void RetirePanPreviewForAppliedSnapshot(MapSnapshot snapshot)
    {
        var prior = _panReleaseSnapshot;
        if (prior is not null && snapshot.IsRunning && snapshot.Camera == _panReleaseCamera
            && snapshot.Viewport == prior.Viewport && ReferenceEquals(snapshot.Content, prior.Content)
            && ReferenceEquals(snapshot.Overlays, prior.Overlays)
            && snapshot.VisibleSourceIds.SequenceEqual(prior.VisibleSourceIds)) return;
        if (prior is not null)
        {
            ClearPanPreview();
            return;
        }
        RetireTemporaryPanPreviewForNewRequest(snapshot);
    }

    private void HoldVisiblePreviewForPanRelease(MapCamera camera, bool holdOrdinaryPreview = false)
    {
        if (_panPreviewImage is not { IsDisplayEligible: true } preview
            || (!_panPreviewHeldForBuffer && _panPreviewCandidateIdentity is null && !holdOrdinaryPreview)
            || preview.Viewport.Camera.Zoom != camera.Zoom
            || !PanPreviewIntersects(preview, _panPreviewVisualCenter ?? camera.Center)
            || _presentationAdapter?.SnapshotForPanRelease is not { IsRunning: true } snapshot)
            return;
        if (_panPreviewCandidateIdentity is { } identity
            && !CanRenderCandidatePreview(identity, preview.Viewport.Camera)) return;

        try
        {
            // Keep pixels, not the old candidate's right to be accepted.
            var eligibility = new PanPreviewDisplayEligibility();
            var retained = preview.RetainPixels(eligibility);
            Interlocked.Exchange(ref _panPreviewDisplayEligibility, eligibility)?.Invalidate();
            preview.InvalidateDisplayEligibility();
            SetPanPreviewImage(retained);
            _panPreviewCandidateIdentity = null;
            _panPreviewHeldForBuffer = true;
            _panReleaseSnapshot = snapshot;
            _panReleaseCamera = camera;
            preview.Dispose();
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        {
            _presentationAdapter.RecordRenderStageFault(exception);
            ClearPanPreview();
        }
    }

    internal void RetainTemporaryPanPreviewForPanBuffer(bool keepDisjointBasis = false)
    {
        var handoff = Dispatcher.UIThread.CheckAccess() && _panInertia is { } run && CanUseInertiaPanBuffer(run)
            ? run : null;
        if (!global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
            || !_isPanning || _panPreviewImage is not { } preview
            || _panPreviewCandidateIdentity is not { } identity
            || !preview.IsDisplayEligible || preview.Viewport.Camera.Zoom != Zoom
            || !CanRenderCandidatePreview(identity, preview.Viewport.Camera)
            || !keepDisjointBasis && !PanPreviewIntersects(preview, _panPreviewVisualCenter ?? Center))
        {
            // An already-held same-zoom raster survives further buffer requests,
            // but ordinary camera/content requests still retire it.
            if (global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
                && _isPanning && _panPreviewHeldForBuffer
                && _panPreviewImage is { IsDisplayEligible: true } held
                && held.Viewport.Camera.Zoom == Zoom
                && (keepDisjointBasis || PanPreviewIntersects(held, _panPreviewVisualCenter ?? Center))) return;
            RetireTemporaryPanPreviewForNewRequest(null, false, handoff);
            return;
        }

        // During a deferred buffer request, a compatible offscreen preview
        // is still the basis for the captured drag. The draw path continues
        // to reject its pixels while the preview is outside the viewport.
        var eligibility = new PanPreviewDisplayEligibility();
        PanPreviewImage? retained = null;
        try
        {
            retained = preview.RetainPixels(eligibility);
            if (!preview.IsDisplayEligible
                || !CanRenderCandidatePreview(identity, preview.Viewport.Camera))
            {
                retained.Dispose();
                RetireTemporaryPanPreviewForNewRequest(null, false, handoff);
                return;
            }
            var previousEligibility = System.Threading.Interlocked.Exchange(
                ref _panPreviewDisplayEligibility, eligibility);
            previousEligibility?.Invalidate();
            preview.InvalidateDisplayEligibility();
            SetPanPreviewImage(retained);
            retained = null;
            _panPreviewCandidateIdentity = null;
            _panPreviewHeldForBuffer = true;
            System.Threading.Interlocked.Exchange(ref _suppressRetainedFrameForPanPreview, 1);
            preview.Dispose();
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        {
            retained?.Dispose();
            eligibility.Invalidate();
            _presentationAdapter?.RecordRenderStageFault(exception);
            RetireTemporaryPanPreviewForNewRequest();
        }
    }
}
