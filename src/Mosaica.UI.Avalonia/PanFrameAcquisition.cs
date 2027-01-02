using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private FrameAcquisition? _frameAcquisition;
    private AvaloniaMapPresentationAdapter.AcquisitionRequest? _lastAcquisition;
    private object? _lastAcquisitionEpoch;
    private (long Generation, long Submission, object Epoch)? _acquisitionRetry;
    private volatile bool _panFinalFramePending;
    private MapCamera? _panFinalCamera;
    private bool _acquisitionDisplayUnavailable;
    private AvaloniaMapPresentationAdapter.AcquisitionRequest? _failedAcquisition;
    private object? _failedAcquisitionEpoch;

    // The worker owns its result until Take. Shutdown or cancellation can
    // dispose a published result without waiting for a dispatcher callback.
    private sealed class FrameAcquisition(
        AvaloniaMapPresentationAdapter adapter,
        AvaloniaMapPresentationAdapter.AcquisitionRequest request,
        object epoch, Size bounds, double scale, bool panning, long? bufferGeneration)
    {
        private readonly object _gate = new();
        private AdapterFrameCandidate? _candidate;
        private bool _invalid;
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal AvaloniaMapPresentationAdapter.AcquisitionRequest Request { get; } = request;
        internal object Epoch { get; } = epoch;
        internal Size Bounds { get; } = bounds;
        internal double Scale { get; } = scale;
        internal bool Panning { get; } = panning;
        internal long? BufferGeneration { get; } = bufferGeneration;
        internal Task? Task { get; set; }
        internal Exception? Error { get; set; }
        internal bool RejectedBeforeSession { get; set; }
        internal bool IssuedComplete { get; private set; }
        internal AdapterFrameIdentity? IssuedIdentity { get; private set; }
        internal bool IsValid { get { lock (_gate) return !_invalid; } }

        internal void Store(AdapterFrameCandidate? candidate)
        {
            lock (_gate)
            {
                IssuedComplete = candidate?.Identity.IsComplete == true;
                IssuedIdentity = candidate?.Identity;
                if (!_invalid) { _candidate = candidate; return; }
            }
            candidate?.Frame.Dispose();
        }

        internal AdapterFrameCandidate? Take()
        {
            lock (_gate)
            {
                var candidate = _candidate;
                _candidate = null;
                return candidate;
            }
        }

        internal void Invalidate(bool abandonBuffer)
        {
            AdapterFrameCandidate? candidate;
            lock (_gate)
            {
                _invalid = true;
                candidate = _candidate;
                _candidate = null;
            }
            try { candidate?.Frame.Dispose(); }
            finally { if (abandonBuffer) Adapter.AbandonPanBuffer(BufferGeneration); }
        }

        internal void Shutdown(object? sender, EventArgs args) => Invalidate(abandonBuffer: true);
    }

    private void InvalidateFrameAcquisition()
    {
        _panFinalFramePending = false;
        if (Volatile.Read(ref _frameAcquisition) is { } work)
        {
            Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
            work.Invalidate(abandonBuffer: true);
        }
        if (_presentationAdapter is { } adapter)
            adapter.AbandonPanBuffer(adapter.PanBufferGeneration);
    }

    private bool CanDisplayAcquisitionPreview()
    {
        if (!_isPanning && !_panFinalFramePending) return false;
        if (_disposed || !this.IsAttachedToVisualTree() || _panPreviewMovementDisabled) return false;
        var target = GetInputViewport();
        if (_isPanning && _tilePreviewScene is not null
            && _panBufferWork is { IsValid: true } tileWork && ReferenceEquals(_tilePreviewWork, tileWork)
            && _tilePreviewEligibility?.IsCompatible(target) == true
            && RetainedImageTransform.TryCreate(tileWork.Candidate.Frame.Viewport, target, out var tileTransform)
            && tileTransform.Destination.Contains(new Rect(Bounds.Size))) return true;
        if (_panPreviewImage is not { IsDisplayEligible: true, HasImage: true } preview
            || (Volatile.Read(ref _suppressRetainedFrameForPanPreview) != 0 && !_panPreviewHeldForBuffer)
            || preview.Viewport.Camera.Zoom != Zoom
            || preview.Viewport.Metrics.DeviceScale != GetRenderScaling()
            || preview.Viewport.Metrics.LogicalSize.Width < Bounds.Width
            || preview.Viewport.Metrics.LogicalSize.Height < Bounds.Height
            || preview.Viewport.Camera.BearingDegrees != 0
            || preview.Viewport.Camera.PaddingLogical != Insets.Zero
            || !PanPreviewIntersects(preview, _panPreviewVisualCenter ?? Center)) return false;
        return _panPreviewCandidateIdentity is not { } identity
            || CanRenderCandidatePreview(identity, preview.Viewport.Camera);
    }

    // True includes a pending/null result: callers must not race an acquisition
    // from Render, even if the visible preview becomes ineligible meanwhile.
    private bool TryAcquirePanFrame(out AdapterFrameCandidate? candidate, bool panBufferOnly = false, ResumedDrag? resumed = null)
    {
        candidate = null;
        _acquisitionDisplayUnavailable = false;
        var adapter = _presentationAdapter!;
        var request = adapter.GetAcquisitionRequest();
        // Inertia can drain and acquire pan requests even while there are
        // no usable pixels on screen.
        var inertiaPanBuffer = panBufferOnly && _panInertia is { } run && CanUseInertiaPanBuffer(run)
            && adapter.PanBufferGeneration is not null;
        var resumedPanBuffer = resumed is not null;
        if (_frameAcquisition is { } work)
        {
            if (work.Task?.IsCompleted != true)
            {
                if (!inertiaPanBuffer && !resumedPanBuffer && !CanDisplayAcquisitionPreview())
                {
                    work.Invalidate(abandonBuffer: true);
                    _acquisitionDisplayUnavailable = true;
                }
                return true;
            }
            if (work.Error is { } error)
            {
                _frameAcquisition = null;
                Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
                try { work.Invalidate(abandonBuffer: true); }
                finally { work.Adapter.RecordRenderStageFault(error); }
                _failedAcquisition = work.Request;
                _failedAcquisitionEpoch = work.Epoch;
                // Do not retry a failed acquisition without a new request.
                if (!work.Request.IsSameFrame(request)) return TryAcquirePanFrame(out candidate, panBufferOnly, resumed);
                _acquisitionDisplayUnavailable = !CanDisplayAcquisitionPreview();
                return true;
            }
            // Apply has not published a coherent session/snapshot tuple yet.
            // Do not consume a final result while that admission is closed.
            if (request is null && ReferenceEquals(adapter, work.Adapter) && adapter.IsInputEnabled)
                return true;
            // Keep one final result while admission or the raster slot is busy.
            if (work.IsValid && (_isPanning && _panBufferWork is not null
                || (_isPanning || inertiaPanBuffer) && work.IssuedIdentity is not null
                    && _separatedFrameWork is { IsLateAssembly: true }))
                return true;
            _frameAcquisition = null;
            Dispatcher.UIThread.ShutdownStarted -= work.Shutdown;
            // Apply blocked this request before the session saw it: it can be tried again.
            if (work.RejectedBeforeSession && work.Request.IsSameFrame(_lastAcquisition)) _lastAcquisition = null;
            var result = work.Take();
            if (result is not null) result = adapter.RefreshRasterSnapshot(result);
            var current = work.IsValid && ReferenceEquals(adapter, work.Adapter)
                && ReferenceEquals(work.Epoch, _panInteractionEpoch) && work.Panning == _isPanning
                && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale
                && request is { } latest && latest.Generation == work.Request.Generation
                && latest.Submission == work.Request.Submission
                && result is not null && (_isPanning && adapter.IsPanBufferCandidate(result)
                    ? latest.Snapshot.SameMapPosition(work.Request.Snapshot)
                    : adapter.IsRasterSnapshotCurrent(work.Request.Snapshot) && adapter.IsFrameCurrent(result.Identity))
                && latest.Sequence == result.Identity.InvalidationSequence
                && result.Frame.Viewport.Camera.Zoom == Zoom
                && result.Frame.Viewport.Metrics.DeviceScale == work.Scale
                && result.Frame.Viewport.Metrics.LogicalSize.Width >= Bounds.Width
                && result.Frame.Viewport.Metrics.LogicalSize.Height >= Bounds.Height
                && (inertiaPanBuffer || resumedPanBuffer || PanPreviewViewportIntersects(result.Frame.Viewport, _panPreviewVisualCenter ?? Center));
            if (current)
            {
                candidate = result;
                return true;
            }
            result?.Frame.Dispose();
            // A completed candidate has consumed the sequence. A single retry
            // belongs to the request, not to each newly allocated sequence.
            if (work.IssuedComplete && request is { } retryRequest
                && ReferenceEquals(adapter, work.Adapter)
                && work.IssuedIdentity is { } issued
                && retryRequest.Generation == issued.SessionGeneration
                && retryRequest.Submission == issued.SubmissionRevision
                && retryRequest.Sequence == issued.InvalidationSequence)
            {
                var retry = (retryRequest.Generation, retryRequest.Submission, _panInteractionEpoch);
                if (_acquisitionRetry != retry)
                {
                    _acquisitionRetry = retry;
                    if (adapter.RetryAcquisition(retryRequest)) return true;
                }
                if (_isPanning) adapter.AbandonPanBuffer(work.BufferGeneration);
            }
            request = adapter.GetAcquisitionRequest();
        }
        if (request?.IsSameFrame(_failedAcquisition) == true
            && ReferenceEquals(_failedAcquisitionEpoch, _panInteractionEpoch))
        {
            _acquisitionDisplayUnavailable = !CanDisplayAcquisitionPreview();
            return true;
        }
        if (!inertiaPanBuffer && !resumedPanBuffer && !CanDisplayAcquisitionPreview()) return false;
        if (request is not { } next) return true;
        if (panBufferOnly && adapter.PanBufferGeneration != next.Generation) return true;
        if (next.IsSameFrame(_lastAcquisition) && ReferenceEquals(_lastAcquisitionEpoch, _panInteractionEpoch)) return true;
        // One acquisition at a time: a running held job owns the slot.
        if (_heldFrameAcquisition is not null) return true;
        _lastAcquisition = next;
        _lastAcquisitionEpoch = _panInteractionEpoch;
        var acquisition = new FrameAcquisition(adapter, next, _panInteractionEpoch, Bounds.Size,
            GetRenderScaling(), _isPanning, adapter.PanBufferGeneration);
        _frameAcquisition = acquisition;
        Dispatcher.UIThread.ShutdownStarted += acquisition.Shutdown;
        acquisition.Task = Task.Run(() =>
        {
            try
            {
                if (!acquisition.IsValid) return;
                var result = adapter.TryAcquireRequestedCandidate(acquisition.Request, out var rejectedBeforeSession,
                    panBufferOnly || resumed is not null || DirectAdapterFramesForTesting ? null
                        : (frame, snapshot) => OfferLateFrame(acquisition, frame, snapshot));
                acquisition.RejectedBeforeSession = rejectedBeforeSession;
                acquisition.Store(result);
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                acquisition.Error = error;
            }
        });
        _ = acquisition.Task.ContinueWith(_ =>
        {
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && this.IsAttachedToVisualTree()
                        && ReferenceEquals(_frameAcquisition, acquisition)) RequestAdapterInvalidate();
                });
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                try { acquisition.Invalidate(abandonBuffer: true); }
                finally { adapter.RecordRenderStageFault(error); }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return true;
    }

    internal void ResumeFrameAcquisition()
    {
        if (_resumedDrag is not null) RequestAdapterInvalidateSafe();
        if (_frameAcquisition?.Task?.IsCompleted == true) RequestAdapterInvalidateSafe();
        ResumeWheelFrameAcquisition();
    }

    private bool PanPreviewViewportIntersects(ViewportSnapshot viewport, LngLat center)
    {
        var offset = PanPreviewOffset(viewport, center);
        var size = viewport.Metrics.LogicalSize;
        // Preserve the addition order because rounding can change edge intersection.
        return offset.X + (size.Width + Bounds.Width) / 2 > 0
            && offset.X - (size.Width - Bounds.Width) / 2 < Bounds.Width
            && offset.Y + (size.Height + Bounds.Height) / 2 > 0
            && offset.Y - (size.Height - Bounds.Height) / 2 < Bounds.Height;
    }
}
