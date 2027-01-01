using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

/// <summary>A map view specified by a geographic center and a fractional zoom level.</summary>
public readonly record struct MapCamera
{
    /// <summary>Creates a camera with a Web Mercator center and a finite zoom from 0 to 30.</summary>
    /// <param name="center">The geographic position at the center of the map.</param>
    /// <param name="zoom">The zoom level, from 0 to 30.</param>
    /// <exception cref="ArgumentOutOfRangeException">The center cannot be projected or the zoom is outside the supported range.</exception>
    public MapCamera(LngLat center, double zoom)
    {
        var value = new MapCamera(center, zoom, skipValidation: true);
        Validate(value);
        Center = center;
        Zoom = zoom;
    }

    private MapCamera(LngLat center, double zoom, bool skipValidation)
    {
        Center = center;
        Zoom = zoom;
    }

    internal static void Validate(MapCamera value)
    {
        if (!double.IsFinite(value.Center.Longitude)
            || !double.IsFinite(value.Center.Latitude)
            || value.Center.Latitude < -WebMercator.MaxLatitudeDegrees
            || value.Center.Latitude > WebMercator.MaxLatitudeDegrees)
            throw new ArgumentOutOfRangeException(nameof(value), "Map camera center is outside the canonical range.");
        try { _ = WebMercator.Project(value.Center); }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException)
        { throw new ArgumentOutOfRangeException(nameof(value), "Map camera center is not projectable."); }
        if (!double.IsFinite(value.Zoom) || value.Zoom < 0 || value.Zoom > TileId.MaxZoomLevel)
            throw new ArgumentOutOfRangeException(nameof(value), "Map camera zoom is outside the canonical range.");
    }

    /// <summary>Geographic position at the center of the view.</summary>
    public LngLat Center { get; }
    /// <summary>Zoom level; increasing by one doubles the map scale.</summary>
    public double Zoom { get; }
}

internal readonly record struct MapViewport
{
    public MapViewport(double width, double height, double deviceScale)
    {
        Width = width;
        Height = height;
        DeviceScale = deviceScale;
        Validate(this);
    }

    internal static void Validate(MapViewport value)
    {
        if (!double.IsFinite(value.Width) || value.Width < 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport width is invalid.");
        if (!double.IsFinite(value.Height) || value.Height < 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport height is invalid.");
        if (!double.IsFinite(value.DeviceScale) || value.DeviceScale <= 0) throw new ArgumentOutOfRangeException(nameof(value), "Map viewport device scale is invalid.");
    }

    public double Width { get; }
    public double Height { get; }
    public double DeviceScale { get; }
}

/// <summary>Why a visible source has no resolved credit.</summary>
public enum AttributionSourceGapReason
{
    /// <summary>No credit was provided.</summary>
    Missing = 0,
    /// <summary>The credit could not be read.</summary>
    Unreadable = 1,
}

/// <summary>A source on the map for which no credit could be found.</summary>
public sealed class AttributionSourceGap
{
    internal AttributionSourceGap(string sourceId, AttributionSourceGapReason reason)
        => (SourceId, Reason) = (sourceId, reason);

    /// <summary>Style identifier of the affected source.</summary>
    public string SourceId { get; }
    /// <summary>Reason the credit is unavailable.</summary>
    public AttributionSourceGapReason Reason { get; }
}

/// <summary>The credits to show for the map. Show <see cref="Entries"/>, then <see cref="SupplementalEntry"/> if it is set, each with its links; the default display of <c>MapControl</c> shows the same.</summary>
public sealed class AttributionSnapshot
{
    internal AttributionSnapshot(ulong revision, AttributionResolution resolution)
    {
        Revision = revision;
        ComplianceState = resolution.ComplianceState;
        Entries = resolution.Entries;
        Issues = resolution.Issues;
        CoveredResources = resolution.CoveredResources;
    }

    internal static AttributionSnapshot Create(ulong revision, AttributionResolution resolution,
        AttributionEntry? supplementalEntry, IReadOnlyList<AttributionSourceGap>? sourceGaps) =>
        new(revision, resolution) { SupplementalEntry = supplementalEntry, SourceGaps = sourceGaps ?? [] };

    /// <summary>Identifies this set of credits. A snapshot with a different revision may have different credits.</summary>
    public ulong Revision { get; }
    internal AttributionComplianceState ComplianceState { get; }
    /// <summary>Credits declared by the style and its sources, in display order.</summary>
    public IReadOnlyList<AttributionEntry> Entries { get; }
    /// <summary>The extra credit given with <c>MapStyleLoadOptions.CustomAttribution</c>, or null. It is shown after <see cref="Entries"/> and does not replace them.</summary>
    public AttributionEntry? SupplementalEntry { get; private init; }
    /// <summary>Sources on the map whose credit is missing or could not be read. Nothing is shown for them; check the provider's terms and, if a credit is needed, add it with <c>MapStyleLoadOptions.CustomAttribution</c>.</summary>
    public IReadOnlyList<AttributionSourceGap> SourceGaps { get; private init; } = [];
    internal IReadOnlyList<AttributionIssue> Issues { get; }
    internal IReadOnlyList<AttributionResourceKey> CoveredResources { get; }
}

internal sealed class MapSnapshot
{
    private enum OverlayPlanState
    {
        Unmaterialized,
        Building,
        Ready,
        Failed,
    }

    private readonly object _overlayPlanGate = new();
    private ProjectedOverlayPlan? _overlayPlan;
    private ProjectedOverlayPlan? _reuseCandidate;
    private ExceptionDispatchInfo? _overlayPlanFailure;
    private TaskCompletionSource? _overlayPlanCompletion;
    private OverlayPlanState _overlayPlanState;

    internal MapSnapshot(ulong revision, bool isRunning, MapCamera camera, MapViewport viewport,
        MapContent? content, IReadOnlyList<string> visibleSourceIds, AttributionSnapshot attribution,
        ulong? inputOriginSequence = null)
    {
        Revision = revision;
        IsRunning = isRunning;
        Camera = camera;
        Viewport = viewport;
        Content = content;
        VisibleSourceIds = AttributionValidation.Snapshot(visibleSourceIds, nameof(visibleSourceIds));
        Attribution = attribution;
        InputOriginSequence = inputOriginSequence;
        Overlays = Array.AsReadOnly(Array.Empty<MapOverlay>());
        _overlayPlanState = OverlayPlanState.Unmaterialized;
    }

    // Keeps the physical range. Its shape is unchanged: tests find it by reflection.
    internal static MapSnapshot Create(ulong revision, bool isRunning, MapCamera camera, MapViewport viewport,
        MapContent? content, IReadOnlyList<string> visibleSourceIds, AttributionSnapshot attribution,
        IReadOnlyList<MapOverlay> overlays, ulong? inputOriginSequence = null) =>
        Create(revision, isRunning, camera, viewport, content, visibleSourceIds, attribution, overlays,
            inputOriginSequence, MapZoomRange.Physical);

    internal static MapSnapshot Create(ulong revision, bool isRunning, MapCamera camera, MapViewport viewport,
        MapContent? content, IReadOnlyList<string> visibleSourceIds, AttributionSnapshot attribution,
        IReadOnlyList<MapOverlay> overlays, ulong? inputOriginSequence, MapZoomRange zoomRange) =>
        new(revision, isRunning, camera, viewport, content, visibleSourceIds, attribution, inputOriginSequence)
        {
            Overlays = overlays ?? throw new ArgumentNullException(nameof(overlays)),
            ZoomRange = zoomRange,
        };

    // The range is required: every model rebuild must carry the previous range forward.
    internal static MapSnapshot CreateWithReuseCandidate(ulong revision, bool isRunning, MapCamera camera,
        MapViewport viewport, MapContent? content, IReadOnlyList<string> visibleSourceIds,
        AttributionSnapshot attribution, IReadOnlyList<MapOverlay> overlays, ProjectedOverlayPlan? reuseCandidate,
        MapZoomRange zoomRange, ulong? inputOriginSequence = null) =>
        CreateWithCandidate(revision, isRunning, camera, viewport, content, visibleSourceIds, attribution, overlays,
            reuseCandidate, zoomRange, inputOriginSequence);

    private static MapSnapshot CreateWithCandidate(ulong revision, bool isRunning, MapCamera camera,
        MapViewport viewport, MapContent? content, IReadOnlyList<string> visibleSourceIds,
        AttributionSnapshot attribution, IReadOnlyList<MapOverlay> overlays, ProjectedOverlayPlan? reuseCandidate,
        MapZoomRange zoomRange, ulong? inputOriginSequence)
    {
        var snapshot = new MapSnapshot(revision, isRunning, camera, viewport, content, visibleSourceIds, attribution,
            inputOriginSequence)
        {
            Overlays = overlays ?? throw new ArgumentNullException(nameof(overlays)),
            ZoomRange = zoomRange,
        };
        snapshot._reuseCandidate = reuseCandidate;
        return snapshot;
    }

    public ulong Revision { get; }
    public bool IsRunning { get; }
    public MapCamera Camera { get; }
    public MapViewport Viewport { get; }
    public MapContent? Content { get; }
    public IReadOnlyList<string> VisibleSourceIds { get; }
    public AttributionSnapshot Attribution { get; }
    public IReadOnlyList<MapOverlay> Overlays { get; private init; }
    /// <summary>The effective zoom range of the model that produced this snapshot.</summary>
    internal MapZoomRange ZoomRange { get; private init; } = MapZoomRange.Physical;
    internal ulong? InputOriginSequence { get; }

    internal bool SamePreviewInputs(MapSnapshot current) =>
        Viewport == current.Viewport && ReferenceEquals(Content, current.Content)
        && ReferenceEquals(Overlays, current.Overlays)
        && VisibleSourceIds.SequenceEqual(current.VisibleSourceIds);

    internal ProjectedOverlayPlan GetOverlayPlan()
    {
        while (true)
        {
            Task? completion = null;
            ProjectedOverlayPlan? candidate = null;
            lock (_overlayPlanGate)
            {
                switch (_overlayPlanState)
                {
                    case OverlayPlanState.Ready:
                        return _overlayPlan!;
                    case OverlayPlanState.Failed:
                        _overlayPlanFailure!.Throw();
                        throw new InvalidOperationException("Unreachable.");
                    case OverlayPlanState.Building:
                        completion = _overlayPlanCompletion!.Task;
                        break;
                    case OverlayPlanState.Unmaterialized:
                        _overlayPlanState = OverlayPlanState.Building;
                        candidate = _reuseCandidate;
                        _reuseCandidate = null;
                        _overlayPlanCompletion = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown overlay plan state.");
                }
            }

            if (completion is null)
            {
                return BuildOverlayPlan(candidate);
            }

            completion.GetAwaiter().GetResult();
        }
    }

    internal ProjectedOverlayPlan? TryGetMaterializedOverlayPlan()
    {
        lock (_overlayPlanGate)
        {
            return _overlayPlanState == OverlayPlanState.Ready ? _overlayPlan : null;
        }
    }

    private ProjectedOverlayPlan BuildOverlayPlan(ProjectedOverlayPlan? candidate)
    {
        ProjectedOverlayPlan? plan = null;
        ExceptionDispatchInfo? failure = null;
        try
        {
            plan = ProjectedOverlayPlan.Build(this, candidate);
        }
        catch (Exception exception)
        {
            failure = ExceptionDispatchInfo.Capture(exception);
        }

        TaskCompletionSource completion;
        Action<ProjectedOverlayPlanDiagnosticsSnapshot>? observer;
        lock (_overlayPlanGate)
        {
            completion = _overlayPlanCompletion!;
            observer = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
            if (failure is null)
            {
                _overlayPlan = plan!;
                _overlayPlanFailure = null;
                _overlayPlanState = OverlayPlanState.Ready;
            }
            else
            {
                _overlayPlan = null;
                _overlayPlanFailure = failure;
                _overlayPlanState = OverlayPlanState.Failed;
            }

            _overlayPlanCompletion = null;
            completion.TrySetResult();
        }

        if (observer is not null)
        {
            try
            {
                observer(failure is null
                    ? plan!.Diagnostics
                    : ProjectedOverlayPlanDiagnosticsSnapshot.Failed(failure.SourceException));
            }
            catch
            {
                // Diagnostics are strictly observational and cannot replace
                // the terminal plan result or sticky failure.
            }
        }

        if (failure is not null)
        {
            failure.Throw();
            throw new InvalidOperationException("Unreachable.");
        }

        return plan!;
    }

    public MapOverlay? HitTest(Mosaica.Rendering.ScreenPoint point, double tolerance = 0)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) throw new ArgumentOutOfRangeException(nameof(point));
        if (!double.IsFinite(tolerance) || tolerance < 0 || tolerance > 512) throw new ArgumentOutOfRangeException(nameof(tolerance));
        return ProjectedOverlayPlan.Create(this).HitTest(point, tolerance);
    }
}

internal sealed class MapSnapshotChangedEventArgs : EventArgs
{
    internal MapSnapshotChangedEventArgs(MapSnapshot previous, MapSnapshot current) { Previous = previous; Current = current; }
    public MapSnapshot Previous { get; }
    public MapSnapshot Current { get; }
}

internal sealed class MapFrameInvalidatedEventArgs : EventArgs
{
    public MapFrameInvalidatedEventArgs(ulong revision, ulong sequence) { Revision = revision; Sequence = sequence; }
    public ulong Revision { get; }
    public ulong Sequence { get; }
}

internal sealed class MapPresentationFaultedEventArgs : EventArgs
{
    internal MapPresentationFaultedEventArgs(ulong revision, Exception exception) { Revision = revision; Exception = exception ?? throw new ArgumentNullException(nameof(exception)); }
    public ulong Revision { get; }
    public Exception Exception { get; }
}

internal sealed class MapCameraRequestedEventArgs : EventArgs
{
    public MapCameraRequestedEventArgs(MapCamera camera, ulong inputSequence) { Camera = camera; InputSequence = inputSequence; }
    public MapCamera Camera { get; }
    public ulong InputSequence { get; }
}

/// <summary>Requests a relative zoom about a logical viewport point.</summary>
internal sealed class MapRelativeZoomRequestedEventArgs : EventArgs
{
    public MapRelativeZoomRequestedEventArgs(double zoomDelta, ScreenPoint anchor, ulong inputSequence)
    {
        if (!double.IsFinite(zoomDelta)) throw new ArgumentOutOfRangeException(nameof(zoomDelta));
        if (!double.IsFinite(anchor.X) || !double.IsFinite(anchor.Y))
            throw new ArgumentOutOfRangeException(nameof(anchor));
        ZoomDelta = zoomDelta;
        Anchor = anchor;
        InputSequence = inputSequence;
    }

    public double ZoomDelta { get; }
    public ScreenPoint Anchor { get; }
    public ulong InputSequence { get; }
}

/// <summary>Optional relative-zoom input supported by presentation adapters.</summary>
internal interface IMapRelativeZoomInputAdapter
{
    event EventHandler<MapRelativeZoomRequestedEventArgs>? RelativeZoomRequested;
}

internal enum MapInputOriginOutcome
{
    Changed,
    NoOp,
    Rejected,
    Superseded,
}

internal enum InputRejectionReason { Unspecified, ConditionalCameraVersionMismatch, ConditionalCameraCancelledBeforeSend }

internal readonly record struct MapInputOriginResult(
    ulong InputSequence,
    MapInputOriginOutcome Outcome,
    ulong Revision,
    MapCamera Camera,
    MapViewport Viewport,
    InputRejectionReason RejectionReason = InputRejectionReason.Unspecified)
{
    internal static MapInputOriginResult Changed(ulong inputSequence, MapSnapshot snapshot) =>
        new(inputSequence, MapInputOriginOutcome.Changed, snapshot.Revision, snapshot.Camera, snapshot.Viewport);

    internal static MapInputOriginResult NoOp(ulong inputSequence) =>
        new(inputSequence, MapInputOriginOutcome.NoOp, 0, default, default);

    internal static MapInputOriginResult Rejected(ulong inputSequence,
        InputRejectionReason reason = InputRejectionReason.Unspecified) =>
        new(inputSequence, MapInputOriginOutcome.Rejected, 0, default, default, reason);

    internal static MapInputOriginResult Superseded(ulong inputSequence, MapSnapshot snapshot) =>
        new(inputSequence, MapInputOriginOutcome.Superseded, snapshot.Revision, snapshot.Camera, snapshot.Viewport);
}

internal interface IMapInputOriginCapability
{
    bool IsInputOriginTrackingEnabled { get; }

    void OnInputOriginResult(MapInputOriginResult result);

    void OnInputOriginCallbackFailure(ulong inputSequence);
}

internal sealed class MapViewportRequestedEventArgs : EventArgs
{
    public MapViewportRequestedEventArgs(MapViewport viewport, ulong inputSequence) { Viewport = viewport; InputSequence = inputSequence; }
    public MapViewport Viewport { get; }
    public ulong InputSequence { get; }
}

internal interface IMapPresentationAdapter : IAsyncDisposable
{
    event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;
    event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
    ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
}
