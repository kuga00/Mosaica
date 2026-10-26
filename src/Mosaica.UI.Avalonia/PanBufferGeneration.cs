using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    // A slot stays occupied even after invalidation until the worker AND its
    // UI handoff have finished. It is not a queue of camera requests.
    private PanBufferWork? _panBufferWork;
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

    private void InvalidatePanBufferGeneration()
    {
        RetireTilePreview();
        Volatile.Read(ref _panBufferWork)?.Invalidate();
        InvalidateSeparatedFrameGeneration();
    }

    private void StartPanBufferGeneration(AdapterFrameCandidate candidate, FrameTraceContext? trace)
    {
        // Both arms of the existing complete-preview branch use this path:
        // a recentered pan-buffer candidate, or a current equal-viewport frame.
        var lifetime = new AcceptedFrameLifetime(candidate.Frame);
        var owner = lifetime.AcquireOwnerReference();
        var work = new PanBufferWork(_presentationAdapter!, candidate, lifetime, Bounds.Size, GetRenderScaling());
        _panBufferWork = work;
        Dispatcher.UIThread.ShutdownStarted += work.OnDispatcherShutdown;
        work.Task = GeneratePanBufferAsync(work, owner, trace);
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
                        if (work.IsValid)
                            BeforePanBufferCaptureForTesting?.Invoke(work.Lifetime);
                        if (work.IsValid)
                            work.Store(PanPreviewImage.Capture(work.Lifetime, work.Candidate.Snapshot, trace));
                    }
                    finally { owner.Dispose(); }
                }).ConfigureAwait(false);
            }
            catch (Exception error) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(error))
            {
                work.Error = error;
            }
            await Dispatcher.UIThread.InvokeAsync(() => FinishPanBufferGeneration(work, trace));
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
            work.Invalidate();
            Dispatcher.UIThread.ShutdownStarted -= work.OnDispatcherShutdown;
        }
    }

    private void FinishPanBufferGeneration(PanBufferWork work, FrameTraceContext? trace)
    {
        if (!ReferenceEquals(_panBufferWork, work)) return;
        var keepDisplay = false;
        try
        {
            var candidate = work.Candidate;
            var viewport = candidate.Frame.Viewport;
            bool IsCurrent() => !_disposed && this.IsAttachedToVisualTree()
                && _isPanning && _presentationMode == MapPresentationMode.AdapterLive
                && ReferenceEquals(_presentationAdapter, work.Adapter)
                && _panPreviewImage is not null && Bounds.Size == work.Bounds
                && GetRenderScaling() == work.Scale && Zoom == viewport.Camera.Zoom
                && viewport.Camera.BearingDegrees == 0 && viewport.Camera.PaddingLogical == Insets.Zero
                && work.Adapter.IsFrameCurrent(candidate.Identity);
            if (work.Error is { } error)
            {
                if (trace is { } failedTrace)
                    RecordFrameTrace(failedTrace.Event(FrameTraceStage.Image, FrameTraceReason.ImageAbsent,
                        error: FrameTraceClassification.Classify(error)));
                work.Adapter.RecordRenderStageFault(error);
            }
            PanPreviewImage? previous = null;
            if (!work.TryAdopt(replacement => IsCurrent()
                    && PanPreviewIntersects(replacement, _panPreviewVisualCenter ?? Center), replacement =>
                {
                    previous = _panPreviewImage;
                    SetPanPreviewImage(replacement);
                })) return;
            if (_panPreviewHeldForBuffer)
            {
                _panPreviewHeldForBuffer = false;
                Interlocked.Exchange(ref _panPreviewDisplayEligibility, null)?.Invalidate();
            }
            // Visual center is deliberately unchanged. The new source
            // viewport plus that center gives the same grabbed world point.
            previous!.Dispose();
            keepDisplay = work.Error is null && CanKeepTilePreviewDisplay(work, GetInputViewport());
        }
        finally
        {
            // Ownership can retire at generation completion; queued display
            // remains valid through compatible handoff until real invalidation.
            RetireTilePreview(invalidateDisplay: !keepDisplay);
            work.Invalidate();
            work.Adapter.CompletePanBufferCandidate(work.Candidate.Identity.SessionGeneration);
            _panBufferWork = null;
            if (!_disposed && this.IsAttachedToVisualTree()
                && ReferenceEquals(_presentationAdapter, work.Adapter))
                RequestAdapterInvalidate();
        }
    }
}
