using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Core;
using Mosaica.Control;
using Mosaica.Hosting.Skia;
using System.Runtime.ExceptionServices;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // A slot stays occupied even after invalidation until the worker AND its
    // UI handoff have finished. It is not a queue of camera requests.
    private PanBufferWork? _panBufferWork;
    private AdapterFrameCandidate? _pendingProgressCandidate;
    private object? _pendingProgressEpoch;
    private int _panDrainPostFailed;
    private int _pendingProgressCancellation;
    internal Action<AcceptedFrameLifetime>? BeforeProgressCaptureForTesting { get; set; }
    internal Action? BeforePanWorkerCleanupForTesting { get; set; }
    internal Action? AfterPanOwnerCleanupForTesting { get; set; }
    internal Func<Action, Task>? PanHandoffForTesting { get; set; }
    internal Action<Action>? PanDrainPostForTesting { get; set; }
    internal bool ProgressCandidatePendingForTesting => _pendingProgressCandidate is not null;

    private sealed class ProgressCapture(
        PanPreviewImage basis, PanPreviewImage preview, PanPreviewImage? retainedBase,
        object epoch, MapCamera requestCamera, MapViewport requestViewport,
        LngLat visualCenter, ViewportSnapshot output, Point previousOffset, Point candidateOffset)
    {
        internal PanPreviewImage? Basis = basis; // One independent working reference.
        internal PanPreviewImage Preview { get; } = preview;
        internal PanPreviewImage? RetainedBase { get; } = retainedBase;
        internal object Epoch { get; } = epoch;
        internal MapCamera RequestCamera { get; } = requestCamera;
        internal MapViewport RequestViewport { get; } = requestViewport;
        internal LngLat VisualCenter { get; } = visualCenter;
        internal ViewportSnapshot Output { get; } = output;
        internal Point PreviousOffset { get; } = previousOffset;
        internal Point CandidateOffset { get; } = candidateOffset;
    }
    internal bool PanBufferGenerationPendingForTesting => _panBufferWork is not null;
    internal Task? PanBufferGenerationTaskForTesting => _panBufferWork?.Task;
    internal AcceptedFrameLifetime? PanBufferLifetimeForTesting => _panBufferWork?.Lifetime;
    internal Action<AcceptedFrameLifetime>? BeforePanBufferCaptureForTesting { get; set; }

    private sealed class PanBufferWork(
        AvaloniaMapPresentationAdapter adapter, AdapterFrameCandidate candidate,
        AcceptedFrameLifetime lifetime, Size bounds, double scale)
    {
        private readonly object _gate = new();
        private PanPreviewImage? _result;
        private bool _invalid;
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal AdapterFrameCandidate Candidate { get; } = candidate;
        internal AcceptedFrameLifetime Lifetime { get; } = lifetime;
        internal Size Bounds { get; } = bounds;
        internal double Scale { get; } = scale;
        internal Task? Task { get; set; }
        internal Exception? Error { get; set; }
        internal ProgressCapture? Progress { get; init; }
        internal PanPreviewDisplayEligibility? Temporary { get; init; }
        internal RetainedImageBudget.Reservation? TemporaryReservation;
        internal object? TemporaryEpoch { get; init; }
        internal ResumedDrag? Resumed { get; init; }
        internal long CapacityVersion;
        internal bool IsValid { get { lock (_gate) return !_invalid; } }

        internal void Store(PanPreviewImage image)
        {
            lock (_gate)
            {
                if (!_invalid) { _result = image; return; }
            }
            image.Dispose();
        }

        internal bool TryAdopt(Func<PanPreviewImage, bool> canAdopt, Action<PanPreviewImage> adopt)
        {
            lock (_gate)
            {
                if (_invalid || _result is null || !canAdopt(_result)) return false;
                var image = _result;
                _result = null;
                adopt(image);
                return true;
            }
        }

        internal void Invalidate()
        {
            PanPreviewImage? image;
            lock (_gate)
            {
                _invalid = true;
                image = _result;
                _result = null;
            }
            image?.Dispose();
        }

        internal void OnDispatcherShutdown(object? sender, EventArgs args) => Invalidate();
    }

    private void InvalidatePanBufferGeneration(MapSnapshot? reappliedSnapshot = null, bool preserveSingle = false,
        bool preserveReleasePresentation = false, PanInertiaRun? handoffRun = null)
    {
        if (!_panReleaseRequestInProgress && !preserveReleasePresentation) RevokeInertiaPacketEligibility(handoffRun);
        InvalidateFrameAcquisition();
        RetireTilePreview(invalidateDisplay: !preserveReleasePresentation);
        Volatile.Read(ref _panBufferWork)?.Invalidate();
        CancelTemporaryPreview();
        InvalidateSeparatedFrameGeneration(reappliedSnapshot, preserveSingle);
        if (Dispatcher.UIThread.CheckAccess()) ClearPendingProgress();
        else Interlocked.Exchange(ref _pendingProgressCancellation, 1);
    }

    private void ClearPendingProgress()
    {
        var pending = _pendingProgressCandidate;
        _pendingProgressCandidate = null;
        _pendingProgressEpoch = null;
        pending?.Frame.Dispose();
    }

    private bool ProgressEligible(AdapterFrameCandidate candidate) =>
        !_disposed && this.IsAttachedToVisualTree() && !_isPanning && _panReleaseSnapshot is null
        && _presentationMode == MapPresentationMode.AdapterLive
        && _presentationAdapter?.IsSeparatedFrameCurrent(candidate.Identity) == true
        && _panPreviewImage is { IsDisplayEligible: true } preview
        && PanPreviewMatches(candidate.Frame.Viewport)
        && PanPreviewPolicy.CanCompositeProgress((_panPreviewRetainedBase ?? preview).Viewport, candidate.Frame.Viewport);

    private void QueueProgressCapture(AdapterFrameCandidate candidate)
    {
        ClearPendingProgress();
        _pendingProgressCandidate = candidate;
        _pendingProgressEpoch = _panInteractionEpoch;
        DrainPanWork();
    }

    private void DrainPanWork()
    {
        if (_separatedFrameWork is not null) return;
        if (Interlocked.Exchange(ref _pendingProgressCancellation, 0) != 0) ClearPendingProgress();
        if (Interlocked.Exchange(ref _panDrainPostFailed, 0) != 0)
        {
            ClearPendingProgress();
            _presentationAdapter?.RecordRenderStageFault(new InvalidOperationException("Pan completion dispatch failed."));
        }
        if (_panBufferWork is { } active)
        {
            if (active.Task?.IsCompleted != true) return;
            _panBufferWork = null;
        }
        if (_pendingProgressCandidate is not { } candidate) return;
        if (!ReferenceEquals(_pendingProgressEpoch, _panInteractionEpoch) || !ProgressEligible(candidate))
        { ClearPendingProgress(); return; }
        if (_adapterTransferInProgress || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active })
        { _adapterPendingRender = true; return; }
        _pendingProgressCandidate = null;
        _pendingProgressEpoch = null;
        AcceptedFrameReference? owner = null;
        PanPreviewImage? basis = null;
        var frameOwned = false;
        try
        {
            var preview = _panPreviewImage!;
            basis = _panPreviewRetainedBase ?? preview;
            if (!basis.TryAcquire()) { basis = null; throw new ObjectDisposedException(nameof(PanPreviewImage)); }
            var lifetime = new AcceptedFrameLifetime(candidate.Frame);
            owner = lifetime.AcquireOwnerReference();
            frameOwned = true;
            var visualCenter = _panPreviewVisualCenter ?? candidate.Snapshot.Camera.Center;
            var source = candidate.Frame.Viewport;
            var output = new ViewportSnapshot(new CameraState(WebMercator.Project(visualCenter),
                source.Camera.Zoom, source.Camera.BearingDegrees, source.Camera.PaddingLogical), source.Metrics);
            var progress = new ProgressCapture(basis, preview, _panPreviewRetainedBase, _panInteractionEpoch,
                candidate.Snapshot.Camera, candidate.Snapshot.Viewport, visualCenter, output,
                PanPreviewOffset(basis.Viewport, visualCenter), PanPreviewOffset(source, visualCenter));
            var work = new PanBufferWork(_presentationAdapter!, candidate, lifetime, Bounds.Size, GetRenderScaling()) { Progress = progress };
            StartPanWork(work, owner, null);
            owner = null;
            basis = null;
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            ExceptionDispatchInfo? failure = ExceptionDispatchInfo.Capture(error);
            FrameRenderObsolescence.Cleanup(ref failure, () => owner?.Dispose());
            FrameRenderObsolescence.Cleanup(ref failure, () => basis?.Dispose());
            if (!frameOwned) FrameRenderObsolescence.Cleanup(ref failure, candidate.Frame.Dispose);
            _presentationAdapter?.RecordRenderStageFault(failure!.SourceException);
        }
    }

    private void StartPanWork(PanBufferWork work, AcceptedFrameReference owner, FrameTraceContext? trace)
    {
        if (work.Temporary is null)
        {
            if (_panBufferWork is not null) throw new InvalidOperationException("Pan worker slot is occupied.");
            _panBufferWork = work;
        }
        Dispatcher.UIThread.ShutdownStarted += work.OnDispatcherShutdown;
        if (work.Temporary is not null && SeparatedDispatcher.HasShutdownStarted) work.Invalidate();
        work.Task = GeneratePanBufferAsync(work, owner, trace);
        _ = work.Task.ContinueWith(_ =>
        {
            try
            {
                void Complete()
                {
                    if (work.Temporary is not null)
                    {
                        if (!ReferenceEquals(_temporaryWork, work)) return;
                        DrainTemporaryPreview();
                    }
                    else
                    {
                        if (!ReferenceEquals(_panBufferWork, work)) return;
                        DrainPanWork();
                    }
                    if (!_disposed && this.IsAttachedToVisualTree()) RequestAdapterInvalidate();
                }
                if (work.Temporary is null && PanDrainPostForTesting is { } post) post(Complete);
                else Dispatcher.UIThread.Post(Complete);
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            { Interlocked.Exchange(ref _panDrainPostFailed, 1); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void StartPanBufferGeneration(AdapterFrameCandidate candidate, FrameTraceContext? trace, ResumedDrag? resumed = null)
    {
        // Both arms of the existing complete-preview branch use this path:
        // a recentered pan-buffer candidate, or a current equal-viewport frame.
        var lifetime = new AcceptedFrameLifetime(candidate.Frame);
        var owner = lifetime.AcquireOwnerReference();
        var work = new PanBufferWork(_presentationAdapter!, candidate, lifetime, Bounds.Size, GetRenderScaling())
        { Resumed = resumed };
        StartPanWork(work, owner, trace);
    }

    private async Task GeneratePanBufferAsync(
        PanBufferWork work, AcceptedFrameReference owner, FrameTraceContext? trace)
    {
        try
        {
            try
            {
                await Task.Run(() =>
                {
                    try
                    {
                        // Keep the owner alive: Capture acquires its own short
                        // presentation reference before reading the frame.
                        if (work.Temporary is { } eligibility)
                        {
                            if (work.IsValid) BeforeTemporaryCaptureForTesting?.Invoke(work.Lifetime);
                            if (work.IsValid)
                            {
                                var image = PanPreviewImage.Capture(work.Lifetime, work.Candidate.Snapshot, trace,
                                    eligibility, () => !work.IsValid, reserved: work.TemporaryReservation);
                                work.TemporaryReservation = null; // transferred to the image
                                try
                                {
                                    owner.Dispose();
                                    image.ImageReservation!.ReduceTo((long)image.Image.Width * image.Image.Height);
                                    work.Store(image);
                                    image = null;
                                }
                                finally { image?.Dispose(); }
                            }
                        }
                        else if (work.Progress is { } progress)
                        {
                            if (work.IsValid) BeforeProgressCaptureForTesting?.Invoke(work.Lifetime);
                            if (work.IsValid) work.Store(PanPreviewImage.CaptureProgress(work.Lifetime,
                                progress.Basis!, progress.Output, progress.PreviousOffset, progress.CandidateOffset, trace, () => !work.IsValid));
                        }
                        else
                        {
                            if (work.IsValid) BeforePanBufferCaptureForTesting?.Invoke(work.Lifetime);
                            if (work.IsValid)
                            {
                                work.CapacityVersion = _separatedImageBudget.ReleaseVersion;
                                var image = PanPreviewImage.Capture(work.Lifetime, work.Candidate.Snapshot, trace,
                                    isObsolete: () => !work.IsValid,
                                    sharedBudget: work.Resumed is null ? null : _separatedImageBudget);
                                try
                                {
                                    if (work.Resumed is not null)
                                    {
                                        owner.Dispose(); // Release the buffered intermediate before shrinking the reservation.
                                        image.ImageReservation!.ReduceTo((long)image.Image.Width * image.Image.Height);
                                    }
                                    work.Store(image);
                                    image = null;
                                }
                                finally { image?.Dispose(); }
                            }
                        }
                    }
                    finally { owner.Dispose(); }
                }).ConfigureAwait(false);
            }
            catch (ObsoleteFrameRenderException) { /* Normal retirement; cleanup faults still propagate. */ }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                work.Error = error;
            }
            void Finish()
            {
                if (work.Temporary is not null) FinishTemporaryPreview(work);
                else if (work.Progress is null) FinishPanBufferGeneration(work, trace);
                else FinishProgressCapture(work);
            }
            if (PanHandoffForTesting is { } handoff) await handoff(Finish).ConfigureAwait(false);
            else await Dispatcher.UIThread.InvokeAsync(Finish);
        }
        catch (OperationCanceledException)
        {
            // A dispatcher shutting down aborts pending operations. No result
            // is left solely owned by a callback which can no longer run.
        }
        catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
        {
            work.Adapter.RecordRenderStageFault(error);
        }
        finally
        {
            // Covers aborted/rejected dispatcher handoff, invalidation during
            // capture, and a queued callback overtaken by control disposal.
            ExceptionDispatchInfo? cleanupFailure = null;
            // Independent cleanup: one failing resource must not prevent the remaining releases.
            FrameRenderObsolescence.Cleanup(ref cleanupFailure, () =>
            {
                owner.Dispose();
                if (work.Temporary is null) AfterPanOwnerCleanupForTesting?.Invoke();
            });
            FrameRenderObsolescence.Cleanup(ref cleanupFailure, work.Invalidate);
            FrameRenderObsolescence.Cleanup(ref cleanupFailure, () => work.TemporaryReservation?.Dispose());
            FrameRenderObsolescence.Cleanup(ref cleanupFailure, () =>
            {
                if (work.Progress is { } progress) Interlocked.Exchange(ref progress.Basis, null)?.Dispose();
            });
            FrameRenderObsolescence.Cleanup(ref cleanupFailure, () => Dispatcher.UIThread.ShutdownStarted -= work.OnDispatcherShutdown);
            if (work.Temporary is null)
                FrameRenderObsolescence.Cleanup(ref cleanupFailure, () => BeforePanWorkerCleanupForTesting?.Invoke());
            if (cleanupFailure is not null)
            {
                if (AvaloniaMapPresentationAdapter.IsProcessFatal(cleanupFailure.SourceException)) cleanupFailure.Throw();
                work.Adapter.RecordRenderStageFault(cleanupFailure.SourceException);
            }
        }
    }

    private void FinishProgressCapture(PanBufferWork work)
    {
        if (!ReferenceEquals(_panBufferWork, work)) return;
        var progress = work.Progress!;
        if (work.Error is { } error) work.Adapter.RecordRenderStageFault(error);
        var current = work.Adapter.SnapshotForPanRelease;
        if (work.Error is not null || !work.IsValid || _disposed || _isPanning || _panReleaseSnapshot is not null
            || !this.IsAttachedToVisualTree() || _presentationMode != MapPresentationMode.AdapterLive
            || !ReferenceEquals(_presentationAdapter, work.Adapter) || !ReferenceEquals(progress.Epoch, _panInteractionEpoch)
            || !work.Adapter.IsSeparatedFrameCurrent(work.Candidate.Identity)
            || Bounds.Size != work.Bounds || GetRenderScaling() != work.Scale || Zoom != progress.Output.Camera.Zoom
            || current?.Camera != progress.RequestCamera || current.Viewport != progress.RequestViewport
            || (_panPreviewVisualCenter ?? progress.RequestCamera.Center) != progress.VisualCenter
            || !ReferenceEquals(_panPreviewImage, progress.Preview) || !ReferenceEquals(_panPreviewRetainedBase, progress.RetainedBase)
            || !progress.Preview.IsDisplayEligible || progress.Basis?.IsDisplayEligible != true) return;
        work.TryAdopt(image => PanPreviewIntersects(image, progress.VisualCenter), image =>
        {
            if (_panPreviewRetainedBase is null)
                _panPreviewRetainedBase = Interlocked.Exchange(ref progress.Basis, null);
            SetPanPreviewImage(image);
            progress.Preview.Dispose();
            PanPreviewCompositedIncompleteForTesting++;
        });
    }

    private void FinishPanBufferGeneration(PanBufferWork work, FrameTraceContext? trace)
    {
        if (!ReferenceEquals(_panBufferWork, work)) return;
        var keepDisplay = false;
        try
        {
            var candidate = work.Candidate;
            var viewport = candidate.Frame.Viewport;
            var inertia = _panInertia;
            if (work.Resumed is { } resumed && !IsResumedBufferCurrent(resumed, candidate))
            {
                // An invalidation can overtake rasterization without changing
                // the requested center. Let the latest tuple request it again.
                if (IsResumedDragCurrent(resumed)) resumed.NeedsFreshSubmission = true;
                return;
            }
            if (work.Resumed is { } waiting && work.Error is PanResumeCapacityException)
            {
                WaitForResumedCapacity(waiting, work.CapacityVersion);
                return;
            }
            if (inertia is { BufferStarted: { } started } && CanUseInertiaPanBuffer(inertia)
                && inertia.BufferGeneration == candidate.Identity.SessionGeneration && work.Error is null)
            {
                inertia.BufferDuration = _animationClock.GetElapsedTime(started, _animationClock.GetTimestamp());
                inertia.BufferStarted = null;
            }
            bool IsCurrent() => !_disposed && this.IsAttachedToVisualTree()
                && _isPanning && _presentationMode == MapPresentationMode.AdapterLive
                && ReferenceEquals(_presentationAdapter, work.Adapter)
                && (inertia is null ? _panPreviewImage is not null
                    : CanUseInertiaPanBuffer(inertia) && inertia.BufferGeneration == candidate.Identity.SessionGeneration)
                && Bounds.Size == work.Bounds
                && GetRenderScaling() == work.Scale && Zoom == viewport.Camera.Zoom
                && viewport.Camera.BearingDegrees == 0 && viewport.Camera.PaddingLogical == Insets.Zero
                && (work.Resumed is { } current
                    ? IsResumedBufferCurrent(current, candidate)
                    : work.Adapter.IsFrameCurrent(candidate.Identity));
            if (work.Error is { } error)
            {
                if (trace is { } failedTrace)
                    RecordFrameTrace(failedTrace.Event(FrameTraceStage.Image, FrameTraceReason.ImageAbsent,
                        error: FrameTraceClassification.Classify(error)));
                work.Adapter.RecordRenderStageFault(error);
            }
            PanPreviewImage? previous = null;
            if (!work.TryAdopt(replacement => IsCurrent()
                    && (PanPreviewIntersects(replacement, _panPreviewVisualCenter ?? Center)
                        // A deferred drag still needs a current basis to submit the next
                        // center. Offscreen pixels are never presented by RenderPanPreview.
                        || (_panPreviewCandidateIdentity is not null && _pendingPanCenter is not null
                            && work.Adapter.IsSeparatedFrameCurrent(candidate.Identity))), replacement =>
                {
                    previous = _panPreviewImage;
                    SetPanPreviewImage(replacement);
                })) return;
            if (_panPreviewHeldForBuffer || _panPreviewCandidateIdentity is not null)
            {
                _panPreviewCandidateIdentity = null;
                _panPreviewHeldForBuffer = false;
                Interlocked.Exchange(ref _panPreviewDisplayEligibility, null)?.Invalidate();
            }
            // Visual center is deliberately unchanged. The new source
            // viewport plus that center gives the same grabbed world point.
            previous?.Dispose();
            if (inertia is not null) ReleaseInertiaTileBasis(inertia);
            keepDisplay = work.Error is null && CanKeepTilePreviewDisplay(work, GetInputViewport());
        }
        finally
        {
            // Ownership can retire at generation completion; queued display
            // remains valid through compatible handoff until real invalidation.
            RetireTilePreview(invalidateDisplay: !keepDisplay);
            work.Invalidate();
            work.Adapter.CompletePanBufferCandidate(work.Candidate.Identity.SessionGeneration);
            if (work.Resumed is { } live && IsResumedDragCurrent(live) && work.Error is null)
                QueueResumedPanBuffer(live);
            // The shared slot is reclaimed only after the async Task's final cleanup.
        }
    }
}
