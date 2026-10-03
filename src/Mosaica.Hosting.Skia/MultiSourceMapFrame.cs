using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

internal sealed class MultiSourceMapFrame : IDisposable
{
    private static readonly AsyncLocal<MultiSourceMapFrame?> CurrentRender = new();
    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    internal static Action<string>? CleanupStageObserverForTesting { get; set; }
    internal static Action? ConstructorObserverForTesting { get; set; }
    internal static Action? AdoptPresentationObserverForTesting { get; set; }
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly SourceLayerFrameItem<SkiaPreparedTile>[] _items;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly ResolvedLabelFramePlan<SkiaPreparedTile> _labelPlan;
    private readonly LabelPathDiagnosticCollector? _diagnostics;
    private readonly LabelPathPresentationLease? _presentationLease;
    private LabelPathPresentationScope? _presentationScope;
    private readonly TaskCompletionSource<ExceptionDispatchInfo?> _cleanupCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _renderActive;
    private bool _disposeRequested;
    private bool _cleanupClaimed;
    private bool _presentationAdoptionStarted;
    private int _disposed;
    private int _disposeCount;

    internal MultiSourceMapFrame(
        long generation,
        long submissionRevision,
        long invalidationSequence,
        bool isComplete,
        ViewportSnapshot viewport,
        SkiaTileRenderer renderer,
        IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> items,
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> leases,
        ResolvedLabelFramePlan<SkiaPreparedTile> labelPlan,
        HostingFrameId hostingFrame,
        R0SubmissionCapture? requestCorrelation,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        CompositePointFrameBuildAttempt attempt)
    {
        ConstructorObserverForTesting?.Invoke();
        Generation = generation;
        SubmissionRevision = submissionRevision;
        InvalidationSequence = invalidationSequence;
        IsComplete = isComplete;
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));
        _leases = leases?.ToArray() ?? throw new ArgumentNullException(nameof(leases));
        _labelPlan = labelPlan ?? throw new ArgumentNullException(nameof(labelPlan));
        HostingFrame = hostingFrame;
        RequestCorrelationForTesting = requestCorrelation;
        _diagnostics = diagnostics;
        _presentationLease = presentationLease;
        FrameBuildAttemptForTesting = attempt ?? throw new ArgumentNullException(nameof(attempt));
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal long InvalidationSequence { get; }
    internal bool IsComplete { get; }
    internal ViewportSnapshot Viewport { get; }
    internal IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> Items => _items;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal int LeaseCountForTesting => _leases.Length;
    internal HostingFrameId HostingFrame { get; }
    internal R0SubmissionCapture? RequestCorrelationForTesting { get; }
    internal ResolvedLabelFramePlan<SkiaPreparedTile> LabelPlanForTesting => _labelPlan;
    internal LabelPathPresentationLease? PresentationLeaseForTesting => _presentationLease;
    internal CompositePointFrameBuildAttempt FrameBuildAttemptForTesting { get; }

    internal void AdoptPresentationLifetime(LabelPathPresentationTerminalCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_presentationScope is not null || _presentationAdoptionStarted)
            {
                throw new InvalidOperationException("Presentation lifetime was already adopted.");
            }
            if (!ReferenceEquals(capability.Lease, _presentationLease))
            {
                throw new InvalidOperationException("Presentation lease does not match the captured frame lifetime.");
            }
            _presentationAdoptionStarted = true;
        }

        LabelPathPresentationScope? adopted = null;
        try
        {
            AdoptPresentationObserverForTesting?.Invoke();
            adopted = capability.AdoptPresentationLifetime()
                ?? throw new InvalidOperationException("Presentation lifetime was already moved.");
            lock (_gate)
            {
                _presentationAdoptionStarted = false;
                if (!_disposeRequested)
                {
                    _presentationScope = adopted;
                    adopted = null;
                }
            }
        }
        catch
        {
            lock (_gate) _presentationAdoptionStarted = false;
            throw;
        }

        if (adopted is not null)
        {
            adopted.CompletePresentation(LabelPresentationTerminalReason.DisposedBeforeExecution);
            throw new ObjectDisposedException(nameof(MultiSourceMapFrame));
        }
    }

    internal void Render(SkiaRenderSurface surface)
    {
        if (surface is null)
        {
            LabelPathPresentationScope? presentation;
            lock (_gate) presentation = _presentationScope;
            presentation?.AbortPresentation(LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels);
            throw new ArgumentNullException(nameof(surface));
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_renderActive)
            {
                throw new InvalidOperationException("This frame is already rendering.");
            }
            _renderActive = true;
        }

        var priorRender = CurrentRender.Value;
        CurrentRender.Value = this;
        SkiaRenderFrame? frame = null;
        ExceptionDispatchInfo? primary = null;
        var labelsStarted = false;
        var terminal = LabelPresentationTerminalReason.None;
        LabelPathPresentationScope? presentationScope;
        lock (_gate)
        {
            presentationScope = _presentationScope;
        }
        RecordDrawEvent(R0InternalEventKind.SkiaDrawStarted);
        var clock = new R0RenderClock(RequestCorrelationForTesting?.EventQueue);
        GeometryTimingCapture? geometryTiming = RequestCorrelationForTesting is { } captured
            ? new GeometryTimingCapture(captured.EventQueue.RecordProducerFailure)
            : null;
        var placementCount = RequestCorrelationForTesting is not null ? _labelPlan.Placements.Count : 0;
        var totalStart = clock.Read();
        long? beginTicks = null, geometryTicks = null, labelsTicks = null, terminalTicks = null;
        bool? noOp = null;
        var beginStart = clock.Read();
        long? geometryStart = null, labelsStart = null;
        try
        {
            RenderStageObserverForTesting?.Invoke("BeginFrame");
            frame = _renderer.BeginFrame(surface, Viewport);
            beginTicks = clock.Elapsed(beginStart);
            beginStart = null;
            noOp = frame.IsNoOp;
            if (!frame.IsNoOp)
            {
                geometryStart = clock.Read();
                foreach (var item in _items)
                {
                    RenderStageObserverForTesting?.Invoke("DrawTileLayerSlice");
                    _renderer.DrawTileLayerSlice(
                        frame,
                        item.Lease,
                        item.Placement,
                        item.DocumentLayerIndex,
                        geometryTiming);
                }
                geometryTicks = clock.Elapsed(geometryStart);
                geometryStart = null;

                labelsStart = clock.Read();
                labelsStarted = true;
                RenderStageObserverForTesting?.Invoke("DrawLabels");
                if (_presentationLease is { } presentationLease)
                {
                    _diagnostics?.RecordFrame(
                        presentationLease,
                        LabelDiagnosticOutcome.Reached,
                        LabelDiagnosticReason.CommandBuilt,
                        count: _labelPlan.Placements.Count,
                        detail: "composite label plan handed to Skia");
                }
                _renderer.DrawLabels(frame, _labelPlan, _diagnostics, _presentationLease);
                labelsTicks = clock.Elapsed(labelsStart);
                labelsStart = null;
                terminal = _labelPlan.Placements.Count == 0
                    ? LabelPresentationTerminalReason.NoLabelPlacements
                    : LabelPresentationTerminalReason.RenderCompleted;
            }
            else
            {
                terminal = LabelPresentationTerminalReason.NoOpSurface;
            }
        }
        catch (Exception exception)
        {
            primary = ExceptionDispatchInfo.Capture(exception);
            terminal = labelsStarted
                ? LabelPresentationTerminalReason.LabelDrawFailed
                : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
        }
        finally
        {
            // Capture even partially executed stages, before entering the existing terminal sequence.
            if (beginStart is not null) beginTicks = clock.Elapsed(beginStart);
            if (geometryStart is not null) geometryTicks = clock.Elapsed(geometryStart);
            if (labelsStart is not null) labelsTicks = clock.Elapsed(labelsStart);
            var terminalStart = clock.Read();
            if (frame is not null)
            {
                try { frame.Dispose(); }
                catch (Exception exception) { primary ??= ExceptionDispatchInfo.Capture(exception); }
            }
            if (terminal != LabelPresentationTerminalReason.None)
            {
                try
                {
                    if (terminal is LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels
                        or LabelPresentationTerminalReason.LabelDrawFailed)
                    {
                        presentationScope?.AbortPresentation(terminal);
                    }
                    else
                    {
                        presentationScope?.CompletePresentation(terminal);
                    }
                }
                catch (Exception exception)
                {
                    primary ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            CurrentRender.Value = priorRender;
            var ownsCleanup = false;
            lock (_gate)
            {
                _renderActive = false;
                if (_disposeRequested && !_cleanupClaimed)
                {
                    _cleanupClaimed = true;
                    ownsCleanup = true;
                }
            }
            if (ownsCleanup)
            {
                primary ??= RunCleanupAndPublish();
            }
            terminalTicks = clock.Elapsed(terminalStart);
        }

        var totalTicks = clock.Elapsed(totalStart);
        var geometrySnapshot = geometryTiming?.Snapshot(geometryTicks, _items.Length);
        R0RenderTiming? timing = totalTicks is { } total
            ? new R0RenderTiming(beginTicks, geometryTicks, labelsTicks, terminalTicks,
                total, _items.Length, placementCount, IsComplete, noOp, primary is not null,
                geometrySnapshot?.Valid ?? false, geometrySnapshot?.PrepareTicks,
                geometrySnapshot?.DrawTicks, geometrySnapshot?.CleanupTicks,
                geometrySnapshot?.PrepareCount ?? 0, geometrySnapshot?.DrawCount ?? 0, geometrySnapshot?.CleanupCount ?? 0)
            : null;
        RecordDrawEvent(primary is null
            ? R0InternalEventKind.SkiaDrawCompleted
            : R0InternalEventKind.DrawFault, timing);
        primary?.Throw();
    }

    private void RecordDrawEvent(R0InternalEventKind kind, R0RenderTiming? timing = null)
    {
        if (RequestCorrelationForTesting is not { } correlation)
            return;

        R0InternalEvent.TryWriteIfEnabled(
            correlation.EventQueue,
            kind,
            correlation.RequestKey,
            correlation.Generation,
            correlation.SubmissionRevision,
            HostingFrame.PresentationRevision,
            HostingFrame,
            timing);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Increment(ref _disposeCount);
        var ownsCleanup = false;
        var waitForCleanup = false;
        lock (_gate)
        {
            _disposeRequested = true;
            if (!_renderActive && !_cleanupClaimed)
            {
                _cleanupClaimed = true;
                ownsCleanup = true;
            }
            else if (_renderActive && CurrentRender.Value != this)
            {
                waitForCleanup = true;
            }
        }

        var failure = ownsCleanup
            ? RunCleanupAndPublish()
            : waitForCleanup
                ? _cleanupCompletion.Task.GetAwaiter().GetResult()
                : null;
        failure?.Throw();
    }

    private ExceptionDispatchInfo? RunCleanupAndPublish()
    {
        ExceptionDispatchInfo? first = null;
        IDisposable? category = null;
        void Continue(Action action)
        {
            try { action(); }
            catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
        }
        try
        {
            Continue(() =>
                category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                    PreparedTileLeaseReleaseCategory.FrameOwnership));

            Continue(() => CleanupStageObserverForTesting?.Invoke("DisposeLabelPlan"));
            Continue(_labelPlan.Dispose);
            for (var index = _leases.Length - 1; index >= 0; index--)
            {
                var lease = _leases[index];
                Continue(() => CleanupStageObserverForTesting?.Invoke("DisposeTileLease"));
                Continue(lease.Dispose);
            }
            Continue(() =>
            {
                CleanupStageObserverForTesting?.Invoke("CompletePresentation");
                LabelPathPresentationScope? presentation;
                lock (_gate) presentation = _presentationScope;
                presentation?.CompletePresentation(
                    LabelPresentationTerminalReason.DisposedBeforeExecution);
            });
            Continue(() => category?.Dispose());
            return first;
        }
        finally
        {
            _cleanupCompletion.TrySetResult(first);
        }
    }
}
