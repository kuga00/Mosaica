using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // Independent of the complete pan-buffer slot: never block a formal frame
    // behind a preview which may itself be waiting for pixels.
    private PanBufferWork? _temporaryWork;
    private readonly object _temporaryGate = new();
    private PanBufferWork? _waitingTemporary;
    internal MultiSourceMapFrame? WaitingTemporaryFrameForTesting => _waitingTemporary?.Candidate.Frame;
    private Size _temporaryPreviewBounds;
    private double _temporaryPreviewScale;
    internal Action<AcceptedFrameLifetime>? BeforeTemporaryCaptureForTesting { get; set; }
    internal bool TemporaryPreviewPendingForTesting => _temporaryWork is not null || _waitingTemporary is not null;

    private void OnTemporaryShutdown(object? sender, EventArgs args) => CancelTemporaryPreview();

    private void RemoveWaitingTemporaryLocked()
    {
        _waitingTemporary = null;
        _separatedImageBudget.Released -= TemporaryCapacityReleased;
        SeparatedDispatcher.ShutdownStarted -= OnTemporaryShutdown;
    }

    private void CancelTemporaryPreview()
    {
        PanBufferWork? active, pending;
        lock (_temporaryGate)
        {
            active = _temporaryWork;
            pending = _waitingTemporary;
            if (pending is not null) RemoveWaitingTemporaryLocked();
        }
        active?.Invalidate();
        pending?.Candidate.Frame.Dispose();
    }

    private void DiscardPreviewPixels()
    {
        Interlocked.Exchange(ref _panPreviewDisplayEligibility, null)?.Invalidate();
        // Revoke both draw paths immediately, but retain the geometry needed
        // to finish the in-flight buffer and replay a deferred drag center.
        if (_isPanning && _panPreviewCandidateIdentity is not null
            && (_panBufferWork is not null || _pendingPanCenter is not null
                || _presentationAdapter?.PanBufferGeneration is not null))
        {
            if (_compositionPacket is not null)
                InvalidateCompositionSelection(PresentationInvalidation.Input, _compositionHold?.Input);
            return;
        }
        _panPreviewCandidateIdentity = null;
        var old = _panPreviewImage;
        SetPanPreviewImage(null);
        old?.Dispose();
        _panPreviewRetainedBase?.Dispose();
        _panPreviewRetainedBase = null;
        InvalidateCompositionSelection(PresentationInvalidation.Input, _compositionHold?.Input);
    }

    private bool TemporaryCurrent(PanBufferWork work) =>
        !_disposed && this.IsAttachedToVisualTree() && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(_presentationAdapter, work.Adapter) && Bounds.Size == work.Bounds
        && GetRenderScaling() == work.Scale && work.IsValid
        && ReferenceEquals(work.TemporaryEpoch, _panInteractionEpoch)
        && work.Adapter.IsSeparatedFrameCurrent(work.Candidate.Identity)
        && work.Adapter.IsFrameCurrentForPreview(work.Candidate.Identity, work.Candidate.Frame.Viewport.Camera);

    private void QueueTemporaryPreview(AdapterFrameCandidate candidate)
    {
        if (_panPreviewImage is { } old && (!old.IsDisplayEligible
            || (!_isPanning && !PanPreviewIntersects(old, _panPreviewVisualCenter ?? Center))
            || (_panPreviewCandidateIdentity is { } previous && !CanRenderCandidatePreview(previous, old.Viewport.Camera))))
            DiscardPreviewPixels();
        var id = candidate.Identity;
        bool Same(AdapterFrameIdentity other) => id.SessionGeneration == other.SessionGeneration
            && id.SubmissionRevision == other.SubmissionRevision && id.SnapshotRevision == other.SnapshotRevision
            && id.InvalidationSequence == other.InvalidationSequence;
        if (_presentationAdapter is not { } adapter || id.Richness <= 0
            || !adapter.IsSeparatedFrameCurrent(id) || !adapter.IsFrameCurrentForPreview(id, candidate.Frame.Viewport.Camera)
            || (_temporaryWork is { IsValid: true } active && Same(active.Candidate.Identity))
            || (_waitingTemporary is { } pending && Same(pending.Candidate.Identity))
            || (_panPreviewCandidateIdentity is { } shown && Same(shown)))
        {
            candidate.Frame.Dispose();
            return;
        }
        CancelTemporaryPreview();
        var work = new PanBufferWork(adapter, candidate, new AcceptedFrameLifetime(candidate.Frame), Bounds.Size, GetRenderScaling())
        { Temporary = new PanPreviewDisplayEligibility(), TemporaryEpoch = _panInteractionEpoch, CapacityVersion = -1 };
        lock (_temporaryGate)
        {
            _waitingTemporary = work;
            SeparatedDispatcher.ShutdownStarted += OnTemporaryShutdown;
        }
        if (SeparatedDispatcher.HasShutdownStarted) CancelTemporaryPreview();
        else DrainTemporaryPreview();
    }

    private void TemporaryCapacityReleased()
    {
        if (Volatile.Read(ref _waitingTemporary) is { } work)
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(work, _waitingTemporary)) DrainTemporaryPreview();
            });
    }

    private void DrainTemporaryPreview()
    {
        if (_temporaryWork?.Task?.IsCompleted == true) _temporaryWork = null;
        if (_waitingTemporary is not { } work || _temporaryWork is not null || _separatedFrameWork is { IsLateAssembly: true }) return;
        var metrics = work.Candidate.Frame.Viewport.Metrics;
        if (!TemporaryCurrent(work)
            || !RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width, metrics.LogicalSize.Height,
                metrics.DeviceScale, out var pixels)
            || pixels > RetainedImageBudget.MaxImagePixels || pixels > _separatedImageBudget.Limit / 3)
        {
            CancelTemporaryPreview();
            return;
        }
        var version = _separatedImageBudget.ReleaseVersion;
        if (work.CapacityVersion == version) return;
        lock (_temporaryGate)
        {
            if (!ReferenceEquals(_waitingTemporary, work)) return;
            if (work.CapacityVersion < 0) _separatedImageBudget.Released += TemporaryCapacityReleased;
            work.CapacityVersion = version;
            work.TemporaryReservation = _separatedImageBudget.TryReserve(3 * pixels);
            if (work.TemporaryReservation is null) return;
            _temporaryWork = work;
            RemoveWaitingTemporaryLocked();
        }
        var trace = _frameTraceCollector is null ? null
            : CreateFrameTraceContext(work.Candidate.Identity, kind: FrameTraceKind.Preview);
        StartPanWork(work, work.Lifetime.AcquireOwnerReference(), trace);
    }

    private void FinishTemporaryPreview(PanBufferWork work)
    {
        if (!ReferenceEquals(_temporaryWork, work) || !work.IsValid) return;
        if (work.Error is { } error) { work.Adapter.RecordRenderStageFault(error); return; }
        var id = work.Candidate.Identity;
        bool? current = null, intersects = null;
        bool published = false;
        try
        {
            AfterCandidatePreviewCaptureForTesting?.Invoke(id);
            var center = _panPreviewVisualCenter ?? work.Candidate.Snapshot.Camera.Center;
            current = TemporaryCurrent(work);
            if (current != true) return;
            published = work.TryAdopt(image => (intersects = PanPreviewIntersects(image, center)).Value, image =>
            {
                var previous = _panPreviewImage;
                var previousBase = _panPreviewRetainedBase;
                Interlocked.Exchange(ref _panPreviewDisplayEligibility, work.Temporary)?.Invalidate();
                _temporaryPreviewBounds = work.Bounds;
                _temporaryPreviewScale = work.Scale;
                SetPanPreviewImage(image);
                _panPreviewRetainedBase = null;
                _panPreviewCandidateIdentity = id;
                _panPreviewHeldForBuffer = false;
                _panPreviewVisualCenter = center;
                previous?.Dispose();
                previousBase?.Dispose();
            });
        }
        finally
        {
            try { CandidatePreviewCaptureResultForTesting?.Invoke(new(id, current, intersects, published)); }
            catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
        }
    }

    private void RenderWhileWaitingForPreview(DrawingContext context)
    {
        if (_panPreviewImage is { IsDisplayEligible: true } previous
            && PanPreviewIntersects(previous, _panPreviewVisualCenter ?? Center)
            && (_panPreviewCandidateIdentity is not { } id || CanRenderCandidatePreview(id, previous.Viewport.Camera)))
            RenderPanPreview(context);
        else if (!IsCompositionHoldDisplayed)
            InvalidateCompositionSelection(PresentationInvalidation.Input);
    }
}
