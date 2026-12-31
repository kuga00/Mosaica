using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private readonly RetainedImageBudget _separatedImageBudget;
    private SeparatedFrameWork? _separatedFrameWork;
    private SeparatedFrameWork? _readySingleWork;
    private ulong? _singlePendingInput;

    internal void BeginSingleInput(ulong sequence, bool viewportInput)
    {
        // Only the initial viewport has the bootstrap exception: a deferred
        // adapter must be able to draw its first image without delivering that
        // viewport result. Ordinary input also governs Single work acquired later.
        _singlePendingInput = viewportInput && _adapterAcceptedSnapshot is null ? null : sequence;
    }

    internal void ResolveSingleInput(HostingInputOriginResult result)
    {
        if (_singlePendingInput != result.InputSequence) return;
        _singlePendingInput = null;
        var work = _separatedFrameWork ?? _readySingleWork;
        if (work is { Lifetime.IsSeparated: false, IsLateAssembly: false }
            && (!IsSeparatedWorkCurrent(work)
                || result.Outcome == HostingInputOriginOutcome.Changed
                    && (work.Snapshot.Revision != result.Revision
                        || work.Snapshot.Camera != result.Camera
                        || work.Snapshot.Viewport != result.Viewport)))
            InvalidateSeparatedFrameGeneration();
        else if (_pairCapacityIsSingle && _pairCapacityCandidate is { } waiting
            && (!IsSingleCapacityCandidateCurrent()
                || result.Outcome == HostingInputOriginOutcome.Changed
                    && (waiting.Snapshot.Revision != result.Revision
                        || waiting.Snapshot.Camera != result.Camera
                        || waiting.Snapshot.Viewport != result.Viewport)))
            InvalidateSeparatedFrameGeneration();
        RequestAdapterInvalidateSafe();
    }
    private ImageGenerationState _imageGenerationState;
    private (long Pixels, Size Bounds, double Scale, object? Owner, object? Preview, object? Basis, object? Touch)? _rejectedSingleCapacity;
    internal event EventHandler? ImageGenerationStateChanged;
    internal ImageGenerationState ImageGenerationStatus => _imageGenerationState;
    internal bool ImageGenerationHasOldImage { get; private set; }
    internal string ImageGenerationSummary => _imageGenerationState == ImageGenerationState.CapacityRejected
        ? ImageGenerationHasOldImage ? "Image generation limit reached; showing previous image" : "Image generation limit reached; no previous image"
        : string.Empty;

    private void SetImageGenerationState(ImageGenerationState state)
    {
        var oldImage = _touchDisplay?.Raster is not null || _adapterFrameOwner?.HasReadyImages == true || _panPreviewImage?.HasImage == true;
        if (_imageGenerationState == state && ImageGenerationHasOldImage == oldImage) return;
        _imageGenerationState = state;
        ImageGenerationHasOldImage = oldImage;
        ImageGenerationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    // Acquiring a session frame consumes its sequence. A capacity refusal
    // must keep that one unrendered candidate, not assume it can be reacquired.
    private AdapterFrameCandidate? _pairCapacityCandidate;
    private bool _pairCapacityIsSingle;
    private PairRequest? _pairRequest;
    private AdapterFrameIdentity? _pairAttempt;
    private bool _pairFaultSuppressed;
    private long? _pairCapacityVersion;
    private int _pairBudgetNotificationPending;
    private bool _pairBudgetSubscribed;
    private readonly object _pairLifecycleGate = new();
    private volatile bool _pairDispatcherTerminal;
    private bool _pairShutdownSubscribed;

    private sealed record PairRequest(AvaloniaMapPresentationAdapter Adapter, long Generation,
        long Submission, ulong Revision, MapCamera Camera, MapViewport Viewport, object? Content,
        Size Bounds, double Scale);

    private sealed class SeparatedFrameWork(
        AvaloniaMapPresentationAdapter adapter, AcceptedFrameLifetime lifetime, AcceptedFrameReference owner,
        Size bounds, double scale, MapSnapshot snapshot, AdapterFrameCandidate? candidate = null, PairRequest? request = null)
    {
        internal bool IsLateAssembly { get; } = candidate is null;
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal AdapterFrameCandidate Candidate { get; } = candidate!;
        internal MapSnapshot Snapshot { get; } = snapshot;
        internal AcceptedFrameLifetime Lifetime { get; } = lifetime;
        internal PairRequest? Request { get; } = request;
        internal Size Bounds { get; } = bounds;
        internal double Scale { get; } = scale;
        internal AcceptedFrameReference? Owner = owner;
        internal Task? Task;
        internal volatile bool Invalid;
        internal volatile bool Ready;
        internal bool Aborted;
        internal Exception? Error;
        internal AcceptedFrameReference TakeOwner() => Interlocked.Exchange(ref Owner, null)
            ?? throw new InvalidOperationException("Separated frame ownership was already transferred.");
        internal void ReleaseOwner() => Interlocked.Exchange(ref Owner, null)?.Dispose();
    }

    internal Task? SeparatedFrameTaskForTesting => _separatedFrameWork?.Task;
    internal (Task? Task, MapCamera Camera)? SeparatedWorkForTesting =>
        _separatedFrameWork is { } work ? (work.Task, work.Snapshot.Camera) : null;
    internal bool SeparatedFramePendingForTesting => _separatedFrameWork is not null;
    internal long SeparatedPixelsForTesting => _separatedImageBudget.Used;
    internal Action<AcceptedFrameLifetime>? BeforeSeparatedGenerationForTesting { get; set; }
    internal Action<AcceptedFrameLifetime>? BeforeSingleGenerationForTesting { get; set; }
    internal Action<MultiSourceMapFrame>? LateFrameOfferedForTesting { get; set; }
    internal Action<Func<bool>>? BeforeLateAssemblyRenderForTesting { get; set; }
    // Explicit direct-render seam for tests of the legacy lazy raster. Never
    // enabled by an application, capacity decision or worker failure.
    internal bool DirectAdapterFramesForTesting { get; set; }
    internal ISeparatedFrameDispatcher SeparatedDispatcher { get; set; } = new SeparatedFrameDispatcher();

    private void OnPairDispatcherShutdown(object? sender, EventArgs args)
    {
        AdapterFrameCandidate? waiting;
        SeparatedFrameWork? ready = null;
        lock (_pairLifecycleGate)
        {
            _pairDispatcherTerminal = true;
            _singlePendingInput = null;
            waiting = Interlocked.Exchange(ref _pairCapacityCandidate, null);
            if (_separatedFrameWork is { } work)
            {
                work.Invalid = true;
                if (work.Ready) ready = work;
            }
            // No more resources may be registered after terminal.
            UpdatePairShutdownSubscriptionLocked();
        }
        waiting?.Frame.Dispose();
        if (Interlocked.Exchange(ref _readySingleWork, null) is { } held) FinishSeparatedFrame(held);
        if (ready is not null) FinishSeparatedFrame(ready);
    }

    private void UpdatePairShutdownSubscriptionLocked()
    {
        var needed = !_pairDispatcherTerminal
            && (_separatedFrameWork is not null || _readySingleWork is not null || _pairCapacityCandidate is not null);
        if (needed == _pairShutdownSubscribed) return;
        _pairShutdownSubscribed = needed;
        if (needed) SeparatedDispatcher.ShutdownStarted += OnPairDispatcherShutdown;
        else SeparatedDispatcher.ShutdownStarted -= OnPairDispatcherShutdown;
    }

    private void StorePairCapacityCandidate(AdapterFrameCandidate candidate, bool single)
    {
        AdapterFrameCandidate? retired;
        lock (_pairLifecycleGate)
        {
            retired = _pairDispatcherTerminal ? candidate
                : Interlocked.Exchange(ref _pairCapacityCandidate, candidate);
            if (!_pairDispatcherTerminal) _pairCapacityIsSingle = single;
            UpdatePairShutdownSubscriptionLocked();
        }
        retired?.Frame.Dispose();
        // Subscribe before inspecting state, so shutdown cannot fall in a gap.
        if (SeparatedDispatcher.HasShutdownStarted) OnPairDispatcherShutdown(null, EventArgs.Empty);
    }

    private void InvalidateSeparatedFrameGeneration(MapSnapshot? reappliedSnapshot = null, bool preserveSingle = false)
    {
        // A desired snapshot can be applied synchronously by a transfer hook
        // and again by its already queued ApplyAsync. The second, identical
        // apply must not cancel a Single which already consumed that sequence.
        var single = _separatedFrameWork ?? _readySingleWork;
        if (single is { Lifetime.IsSeparated: false }
            && (preserveSingle || reappliedSnapshot is not null && ReferenceEquals(single.Snapshot, reappliedSnapshot))
            && IsSeparatedWorkCurrent(single)) return;
        var keepWaitingSingle = IsSingleCapacityCandidateCurrent()
            && (preserveSingle || reappliedSnapshot is not null
                && ReferenceEquals(_pairCapacityCandidate!.Snapshot, reappliedSnapshot));
        if (single is null && keepWaitingSingle) return;
        if (_readySingleWork is { } held && !CanKeepLateSingle(held)) FinishSeparatedFrame(held);
        if (!keepWaitingSingle) Interlocked.Exchange(ref _pairCapacityCandidate, null)?.Frame.Dispose();
        lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
        if (Volatile.Read(ref _separatedFrameWork) is not { } work || CanKeepLateSingle(work)) return;
        work.Invalid = true;
        if (work.Ready && work.Task?.IsCompleted == true) FinishSeparatedFrame(work);
    }

    private bool TryResumeCapacityCandidate(global::Avalonia.Media.DrawingContext context, bool touchOnly = false)
    {
        var waiting = Volatile.Read(ref _pairCapacityCandidate);
        if (waiting is null) return false;
        var adapter = _presentationAdapter;
        if (adapter is null || !adapter.IsSeparatedFrameCurrent(waiting.Identity)
            || touchOnly && (_touchDisplay is not { } display || !IsCurrentTouchCandidate(display, waiting)))
        {
            Interlocked.Exchange(ref _pairCapacityCandidate, null)?.Frame.Dispose();
            lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
            return false;
        }
        if (_separatedFrameWork is { IsLateAssembly: true } late)
        {
            if (!_isPanning) late.Invalid = true;
            if (!touchOnly) RenderRetainedOrPanPreview(context);
            return true;
        }
        if (_pairCapacityVersion == _separatedImageBudget.ReleaseVersion)
        {
            if (!touchOnly) RenderRetainedOrPanPreview(context);
            return true;
        }
        var candidate = Interlocked.Exchange(ref _pairCapacityCandidate, null);
        if (candidate is null) return false;
        if (TryStartImageFrame(candidate, forceSingle: touchOnly))
        {
            if (!touchOnly) RenderRetainedOrPanPreview(context);
            return true;
        }
        lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
        if (touchOnly) { candidate.Frame.Dispose(); return true; }
        // A changed eligibility condition is still checked by normal admission.
        return AdoptAdapterFrame(context, candidate, CreateFrameTraceContext(candidate.Identity));
    }

    private static bool SamePairIdentity(AdapterFrameIdentity left, AdapterFrameIdentity right) =>
        left.SnapshotRevision == right.SnapshotRevision && left.SessionGeneration == right.SessionGeneration
        && left.SubmissionRevision == right.SubmissionRevision && left.InvalidationSequence == right.InvalidationSequence
        && left.IsComplete == right.IsComplete && left.ItemCount == right.ItemCount
        && left.LabelPlacementCount == right.LabelPlacementCount && left.BindingIds.SequenceEqual(right.BindingIds);

    // Returns true once this candidate belongs to the pair path, including a
    // non-destructive refusal. False means the legacy strategy is still chosen
    // BEFORE the frame has rendered anything.
    private bool TryStartSeparatedFrame(AdapterFrameCandidate candidate) => TryStartImageFrame(candidate, forceSingle: false);

    private bool TryStartImageFrame(AdapterFrameCandidate candidate, bool forceSingle)
    {
        if (DirectAdapterFramesForTesting) return false;
        if (_pairDispatcherTerminal || SeparatedDispatcher.HasShutdownStarted)
        {
            OnPairDispatcherShutdown(null, EventArgs.Empty);
            candidate.Frame.Dispose();
            return true;
        }
        var pair = !forceSingle && _adapterFrameOwner is not null && _adapterAcceptedSnapshot is { } accepted
            && _panPreviewImage is null && !_isPanning && candidate.Identity.IsComplete
            && CanAdmitAdapterFrame(candidate) && accepted.Overlays.Count == 0 && candidate.Snapshot.Overlays.Count == 0
            && ReferenceEquals(accepted.Content, candidate.Snapshot.Content)
            && accepted.Viewport == candidate.Snapshot.Viewport
            && accepted.VisibleSourceIds.SequenceEqual(candidate.Snapshot.VisibleSourceIds)
            && RetainedImageTransform.TryCreate(_adapterFrameOwner.Frame.Viewport, candidate.Frame.Viewport, out _);
        var metrics = candidate.Frame.Viewport.Metrics;
        if (!RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width, metrics.LogicalSize.Height,
                metrics.DeviceScale, out var pixels))
        { candidate.Frame.Dispose(); SetImageGenerationState(ImageGenerationState.CapacityRejected); return true; }
        pair &= pixels <= RetainedImageBudget.MaxImagePixels && pixels <= _separatedImageBudget.Limit / 4;

        var request = new PairRequest(_presentationAdapter!, candidate.Identity.SessionGeneration,
            candidate.Identity.SubmissionRevision, candidate.Snapshot.Revision, candidate.Snapshot.Camera,
            candidate.Snapshot.Viewport, candidate.Snapshot.Content, Bounds.Size, GetRenderScaling());
        if (_pairRequest != request)
        {
            _pairRequest = request;
            _pairAttempt = null;
            _pairFaultSuppressed = false;
            _pairCapacityVersion = null;
            if (_imageGenerationState != ImageGenerationState.CapacityRejected)
                SetImageGenerationState(ImageGenerationState.None);
        }
        if (_pairFaultSuppressed || _pairAttempt is { } attempted && SamePairIdentity(attempted, candidate.Identity))
        {
            candidate.Frame.Dispose();
            return true;
        }
        if (_panBufferWork is not null || _separatedFrameWork is not null)
        {
            if (!_isPanning && _separatedFrameWork is { IsLateAssembly: true } late
                && _presentationAdapter!.IsSeparatedFrameCurrent(candidate.Identity))
                late.Invalid = true;
            StorePairCapacityCandidate(candidate, single: !pair);
            return true;
        }
        var touchReservation = forceSingle ? TouchImageReservation() : null;
        var capacityKey = (pixels, Bounds.Size, GetRenderScaling(),
            (object?)_adapterFrameOwner?.ImageReservation, (object?)_panPreviewImage?.ImageReservation,
            (object?)_panPreviewRetainedBase?.ImageReservation, (object?)touchReservation);
        if (!pair && _rejectedSingleCapacity == capacityKey)
        { candidate.Frame.Dispose(); SetImageGenerationState(ImageGenerationState.CapacityRejected); return true; }
        if (!pair && (pixels > _separatedImageBudget.Limit / 2
            || RequiredHeldImagePixels(touchReservation) > _separatedImageBudget.Limit - 2 * pixels))
        {
            _pairFaultSuppressed = true;
            _pairCapacityVersion = null;
            _rejectedSingleCapacity = capacityKey;
            candidate.Frame.Dispose();
            SetImageGenerationState(ImageGenerationState.CapacityRejected);
            return true;
        }
        if (_pairCapacityVersion == _separatedImageBudget.ReleaseVersion)
        {
            // A newer invalidation was acquired under the same request while
            // capacity is unchanged. Preserve its ownership instead of treating
            // capacity suppression like an already-rendered/faulted attempt.
            StorePairCapacityCandidate(candidate, single: !pair);
            return true;
        }
        if (!_pairBudgetSubscribed)
        {
            _separatedImageBudget.Released += OnSeparatedCapacityReleased;
            _pairBudgetSubscribed = true;
        }
        var releaseVersion = _separatedImageBudget.ReleaseVersion;
        var requestedPixels = checked((pair ? 4 : 2) * pixels);
        var reservation = _separatedImageBudget.TryReserve(requestedPixels);
        if (reservation is null && _compositionHandler?.SetLateSingle(null) == true)
        {
            // Preserve the display's other retained images when reclaiming a late Single.
            releaseVersion = _separatedImageBudget.ReleaseVersion;
            reservation = _separatedImageBudget.TryReserve(requestedPixels);
        }
        if (reservation is null && !forceSingle)
            reservation = _separatedImageBudget.TryReserveForPresentation(requestedPixels);
        if (reservation is null)
        {
            _pairCapacityVersion = releaseVersion;
            StorePairCapacityCandidate(candidate, single: !pair);
            // A release between the failed reservation and publication must
            // not be swallowed by the generation-based wake suppression.
            if (_separatedImageBudget.ReleaseVersion != releaseVersion) OnSeparatedCapacityReleased();
            return true;
        }
        _pairCapacityVersion = null;
        _rejectedSingleCapacity = null;
        SetImageGenerationState(ImageGenerationState.None);
        _pairAttempt = candidate.Identity;
        var lifetime = new AcceptedFrameLifetime(candidate.Frame, _separatedImageBudget, reservation, pair);
        var work = new SeparatedFrameWork(_presentationAdapter!, lifetime, lifetime.AcquireOwnerReference(),
            Bounds.Size, GetRenderScaling(), candidate.Snapshot, candidate, request);
        StartImageFrameWork(work);
        return true;
    }

    private void StartImageFrameWork(SeparatedFrameWork work)
    {
        lock (_pairLifecycleGate)
        {
            if (_pairDispatcherTerminal) work.Invalid = true;
            else _separatedFrameWork = work;
            UpdatePairShutdownSubscriptionLocked();
        }
        if (SeparatedDispatcher.HasShutdownStarted) OnPairDispatcherShutdown(null, EventArgs.Empty);
        var completionDispatcher = SeparatedDispatcher;
        work.Task = GenerateSeparatedFrameAsync(work);
        _ = work.Task.ContinueWith(_ =>
        {
            if (work.Invalid || _disposed || _pairDispatcherTerminal) FinishSeparatedFrame(work);
            if (!work.Ready || work.Invalid && work.Lifetime.IsSeparated || _disposed || _pairDispatcherTerminal) return;
            try { completionDispatcher.Post(() => { if (!_disposed && !_pairDispatcherTerminal) RequestAdapterInvalidate(); }); }
            catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
        }, TaskScheduler.Default);
    }

    private bool IsSingleCapacityCandidateCurrent() => _pairCapacityIsSingle
        && _pairCapacityCandidate is { } candidate && _pairRequest is { } request
        && !_disposed && !_pairDispatcherTerminal && this.IsAttachedToVisualTree()
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(request.Adapter, _presentationAdapter)
        && request.Bounds == Bounds.Size && request.Scale == GetRenderScaling()
        && request.Adapter.IsSeparatedFrameCurrent(candidate.Identity);

    private long RequiredHeldImagePixels(RetainedImageBudget.Reservation? touch)
    {
        var reservations = new HashSet<RetainedImageBudget.Reservation>();
        void Add(RetainedImageBudget.Reservation? reservation)
        { if (reservation is not null && ReferenceEquals(reservation.Budget, _separatedImageBudget)) reservations.Add(reservation); }
        Add(_adapterFrameOwner?.ImageReservation);
        Add(_panPreviewImage?.ImageReservation);
        Add(_panPreviewRetainedBase?.ImageReservation);
        Add(_readySingleWork?.Lifetime.ImageReservation);
        Add(touch);
        return reservations.Sum(reservation => reservation.Pixels);
    }

    private void PreserveReadyImageForSinglePan()
    {
        var work = _separatedFrameWork ?? _readySingleWork;
        if (work is null || work.IsLateAssembly || work.Lifetime.IsSeparated || _panPreviewImage is not null
            || _adapterFrameOwner?.HasReadyImages != true || _adapterAcceptedSnapshot is not { } prior
            || !ReferenceEquals(prior.Content, work.Snapshot.Content)
            || !prior.Overlays.SequenceEqual(work.Snapshot.Overlays)
            || prior.Viewport.DeviceScale != work.Snapshot.Viewport.DeviceScale) return;
        using var pin = _adapterFrameOwner.TryAcquirePresentationReference();
        if (pin is null) return;
        try
        {
            var preview = PanPreviewImage.TryCaptureReady(pin, prior);
            if (preview is null) return;
            SetPanPreviewImage(preview);
            _panPreviewVisualCenter = work.Snapshot.Camera.Center;
        }
        catch (InvalidOperationException) { /* Preserve the accepted owner if capture capacity is unavailable. */ }
    }

    private void OnSeparatedCapacityReleased()
    {
        if (_pairDispatcherTerminal) return;
        if (Interlocked.Exchange(ref _pairBudgetNotificationPending, 1) != 0) return;
        try
        {
            SeparatedDispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _pairBudgetNotificationPending, 0);
                if (!_pairDispatcherTerminal && _pairCapacityVersion is not null && !_disposed && this.IsAttachedToVisualTree())
                    RequestAdapterInvalidate();
            });
        }
        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e))
        { Interlocked.Exchange(ref _pairBudgetNotificationPending, 0); }
    }

    private void OfferLateFrame(FrameAcquisition source, MultiSourceMapFrame frame, MapSnapshot snapshot) =>
        _ = DispatchLateFrameAsync(source, frame, snapshot);

    private async Task DispatchLateFrameAsync(FrameAcquisition source, MultiSourceMapFrame frame, MapSnapshot snapshot)
    {
        var dispatcher = SeparatedDispatcher;
        MultiSourceMapFrame? pending = frame;
        try
        {
            if (dispatcher.HasShutdownStarted) return;
            await dispatcher.InvokeAsync(() =>
            {
                if (Interlocked.Exchange(ref pending, null) is not { } offered) return;
                var taken = false;
                try
                {
                    LateFrameOfferedForTesting?.Invoke(offered);
                    taken = TryStartLateAssembly(source, offered, snapshot);
                }
                finally { if (!taken) offered.Dispose(); }
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
        finally { Interlocked.Exchange(ref pending, null)?.Dispose(); }
    }

    private bool TryStartLateAssembly(FrameAcquisition source, MultiSourceMapFrame frame, MapSnapshot snapshot)
    {
        if (_separatedFrameWork is not null || _readySingleWork is not null || _pairCapacityCandidate is not null
            || _panBufferWork is not null || _pendingProgressCandidate is not null
            || _temporaryWork is not null || _waitingTemporary is not null
            || _touchDisplay is not null || _touchAcquisition is not null || _panInertia is not null
            || _wheelFrameAcquisition is not null || _wheelAcquisitionTarget is not null
            || _heldFrameAcquisition is { } held && !ReferenceEquals(held, source)
            || _frameAcquisition is { } acquiring && !ReferenceEquals(acquiring, source)
            || _adapterTransferInProgress || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active }
            || DirectAdapterFramesForTesting || _compositionHandler is null
            || !CanShowLateAssembly(source.Adapter, snapshot, source.Bounds, source.Scale))
            return false;

        var metrics = frame.Viewport.Metrics;
        if (metrics.DeviceScale != source.Scale || metrics.LogicalSize.Width < source.Bounds.Width
            || metrics.LogicalSize.Height < source.Bounds.Height
            || !RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width, metrics.LogicalSize.Height,
                metrics.DeviceScale, out var pixels)
            || pixels > RetainedImageBudget.MaxImagePixels
            || _separatedImageBudget.TryReserve(checked(2 * pixels)) is not { } reservation)
            return false;

        var lifetime = new AcceptedFrameLifetime(frame, _separatedImageBudget, reservation, separated: false);
        StartImageFrameWork(new(source.Adapter, lifetime, lifetime.AcquireOwnerReference(), source.Bounds, source.Scale, snapshot));
        return true;
    }

    private bool CanShowLateAssembly(AvaloniaMapPresentationAdapter adapter, MapSnapshot basis, Size bounds, double scale) =>
        !_disposed && !_pairDispatcherTerminal && !SeparatedDispatcher.HasShutdownStarted && this.IsAttachedToVisualTree()
        && _presentationMode == MapPresentationMode.AdapterLive && ReferenceEquals(adapter, _presentationAdapter)
        && adapter.IsInputEnabled && Bounds.Size == bounds && GetRenderScaling() == scale
        && adapter.SnapshotForPanRelease is { IsRunning: true } current && SamePreviewInputs(basis, current)
        && !(_adapterFrameIdentity?.IsComplete == true && _adapterAcceptedSnapshot is { } accepted
            && accepted.Camera == basis.Camera && SamePreviewInputs(accepted, basis));

    private bool IsSeparatedWorkCurrent(SeparatedFrameWork work) => !work.IsLateAssembly && !_pairDispatcherTerminal && !work.Invalid && !_disposed
        && this.IsAttachedToVisualTree() && (!work.Lifetime.IsSeparated || !_isPanning && _panPreviewImage is null)
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(work.Adapter, _presentationAdapter) && Bounds.Size == work.Bounds
        && GetRenderScaling() == work.Scale
        && (work.Adapter.IsSeparatedFrameCurrent(work.Candidate.Identity)
            || !work.Lifetime.IsSeparated && CanPresentOlderIncompleteFrame(work.Adapter, work.Candidate));

    private bool CanPresentOlderIncompleteFrame(AvaloniaMapPresentationAdapter adapter, AdapterFrameCandidate candidate) =>
        !candidate.Identity.IsComplete && ReferenceEquals(adapter, _presentationAdapter)
        && (_adapterFrameOwner is null || _adapterFrameIdentity is { IsComplete: false }
            && ReferenceEquals(_adapterAcceptedSnapshot, candidate.Snapshot))
        && _compositionPacket is not { IsWheelPreview: true } && _wheelRetainedInputPacket is null
        && _panPreviewImage is null && _panPreviewRetainedBase is null && _compositionHold is null
        && _compositionHandler is not ({ HasLateSingle: true } or { HasStandIn: true } or { PressHold: not null })
        && !_isPanning && !TouchOwnsInput && _touchDisplay is null && !_touchFlick.IsGliding && _panInertia is null
        && Volatile.Read(ref _inertiaRelease) is null
        && adapter.IsFrameCurrentWithNewerData(candidate);

    private bool CanKeepLateSingle(SeparatedFrameWork work) => work.IsLateAssembly
        ? !work.Invalid && CanShowLateAssembly(work.Adapter, work.Snapshot, work.Bounds, work.Scale)
        : !_pairDispatcherTerminal && !work.Invalid && !_disposed && this.IsAttachedToVisualTree()
        && !work.Lifetime.IsSeparated && work.Candidate.Identity.IsComplete
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(work.Adapter, _presentationAdapter) && work.Adapter.IsInputEnabled
        && Bounds.Size == work.Bounds && GetRenderScaling() == work.Scale
        && work.Adapter.SnapshotForPanRelease is { IsRunning: true } snapshot
        && SamePreviewInputs(work.Snapshot, snapshot)
        && !(_adapterFrameIdentity?.IsComplete == true && _adapterAcceptedSnapshot is { } accepted
            && accepted.Camera == work.Snapshot.Camera && SamePreviewInputs(accepted, work.Snapshot));

    private void RetireIncompatibleLateSingles(MapSnapshot? snapshot, ViewportMetrics surface)
    {
        bool Compatible(SeparatedFrameWork work) =>
            snapshot is { IsRunning: true } && SamePreviewInputs(work.Snapshot, snapshot)
            && surface == new ViewportMetrics(new SizeD(work.Bounds.Width, work.Bounds.Height), work.Scale);
        if (_separatedFrameWork is { Lifetime.IsSeparated: false } running
            && (running.IsLateAssembly || running.Candidate.Identity.IsComplete) && !Compatible(running))
            running.Invalid = true;
        if (_readySingleWork is { Candidate.Identity.IsComplete: true } ready && !Compatible(ready)) FinishSeparatedFrame(ready);
        if (_compositionHandler?.RetireIncompatibleLateSingle(snapshot, surface) == true)
            RequestLateSingleDraw();
    }

    private void PublishLateSingle(SeparatedFrameWork work)
    {
        if (!CanKeepLateSingle(work) || _compositionHandler is not { } handler) return;
        var snapshot = work.Snapshot;
        var target = GetInputViewport();
        var source = work.Lifetime.Frame.Viewport;
        // A tile invalidation alone does not make an obsolete raster a camera fallback.
        if (work.Adapter.SnapshotForPanRelease?.Camera == snapshot.Camera && target.Camera == source.Camera) return;
        var markers = SkiaMarkerAdornments.CaptureImages(snapshot.Overlays);
        if (PresentationImages.TryCreate(work.Lifetime) is not { } images) return;
        var packet = new PresentationPacket(default, new(images), new(0, 0, images.Geometry.Width, images.Geometry.Height),
            default, source, snapshot, snapshot.Attribution,
            new(source.Camera.CenterWorld, source.Camera.Zoom, target.Metrics.LogicalSize, target.Metrics.DeviceScale))
        { VisualOnly = true, MarkerImages = markers };
        var frame = work.Lifetime.Frame;
        handler.SetLateSingle(new(packet, (frame.SubmissionRevision, frame.InvalidationSequence), frame.IsComplete),
            _panInertia is null ? target : null);
        RequestLateSingleDraw();
    }

    private void RefreshLateSingleTarget()
    {
        if (_compositionHandler?.UpdateLateSingleTarget(_panInertia is null ? GetInputViewport() : null) == true)
            RequestLateSingleDraw();
    }

    private void RequestLateSingleDraw() =>
        _compositionMapVisual?.SendHandlerMessage(LateSingleRedraw.Instance);

    private void RetireObsoleteReadyFrame(SeparatedFrameWork work)
    {
        try { PublishLateSingle(work); }
        finally { FinishSeparatedFrame(work); }
    }

    private async Task GenerateSeparatedFrameAsync(SeparatedFrameWork work)
    {
        var published = false;
        try
        {
            try
            {
                await Task.Run(() =>
                {
                    if (work.Lifetime.IsSeparated) BeforeSeparatedGenerationForTesting?.Invoke(work.Lifetime);
                    else BeforeSingleGenerationForTesting?.Invoke(work.Lifetime);
                    if (work.Lifetime.IsSeparated) work.Lifetime.GenerateSeparatedImages(() => work.Invalid);
                    else work.Lifetime.GenerateSingleImage(() => work.Invalid,
                        work.IsLateAssembly ? BeforeLateAssemblyRenderForTesting : null);
                }).ConfigureAwait(false);
            }
            catch (ObsoleteFrameRenderException)
            {
                if (work.IsLateAssembly) return;
                work.Aborted = true;
            }
            catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { work.Error = e; }
            await SeparatedDispatcher.InvokeAsync(() =>
            {
                if (_pairDispatcherTerminal) return;
                if (!ReferenceEquals(_separatedFrameWork, work)) return;
                if (work.Error is { } error)
                {
                    RecordImageWorkFault(work, error);
                    if (error is not OperationCanceledException && IsSeparatedWorkCurrent(work))
                        ObserveMapLoadResult(work.Snapshot, MapLoadState.Failed, [new(MapLoadFailureKind.Rendering)],
                            () => ReferenceEquals(_presentationAdapter, work.Adapter) && work.Adapter.IsLoadObservationCurrent(
                                work.Snapshot, work.Candidate.Identity.SessionGeneration,
                                work.Candidate.Identity.SubmissionRevision, work.Candidate.Identity.InvalidationSequence));
                }
                if (!work.Aborted && work.Error is null && IsSeparatedWorkCurrent(work))
                {
                    lock (_pairLifecycleGate)
                    {
                        if (!_pairDispatcherTerminal && !work.Invalid)
                        {
                            work.Ready = true;
                            published = true;
                        }
                    }
                    if (published && !_pairDispatcherTerminal) RequestAdapterInvalidate();
                }
                else if (!work.Aborted && work.Error is null)
                {
                    PublishLateSingle(work);
                }
            });
        }
        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e))
        {
            work.Invalid = true;
            RecordImageWorkFault(work, e);
        }
        finally
        {
            if (!published)
            {
                try { work.ReleaseOwner(); }
                catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e))
                {
                    work.Error ??= e;
                    RecordImageWorkFault(work, work.Error);
                }
                finally
                {
                    bool removed;
                    lock (_pairLifecycleGate)
                    {
                        removed = ReferenceEquals(Interlocked.CompareExchange(ref _separatedFrameWork, null, work), work);
                        UpdatePairShutdownSubscriptionLocked();
                    }
                    if (removed && !_disposed && !_pairDispatcherTerminal)
                    {
                        // The old job may be invalid while the newer request
                        // behind its slot is valid. Decide whether to wake that
                        // request from current UI lifecycle, not the old flag.
                        try
                        {
                            SeparatedDispatcher.Post(() =>
                            {
                                if (!_pairDispatcherTerminal && !_disposed && this.IsAttachedToVisualTree()
                                    && _presentationAdapter?.IsInputEnabled == true)
                                    RequestAdapterInvalidate();
                            });
                        }
                        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
                    }
                }
            }
        }
    }

    private void RecordImageWorkFault(SeparatedFrameWork work, Exception error)
    {
        if (work.IsLateAssembly) return;
        if (_pairRequest == work.Request) _pairFaultSuppressed = true;
        work.Adapter.RecordRenderStageFault(error);
    }

    private void FinishSeparatedFrame(SeparatedFrameWork work)
    {
        work.Invalid = true;
        try { work.ReleaseOwner(); }
        finally
        {
            lock (_pairLifecycleGate)
            {
                Interlocked.CompareExchange(ref _separatedFrameWork, null, work);
                Interlocked.CompareExchange(ref _readySingleWork, null, work);
                UpdatePairShutdownSubscriptionLocked();
            }
        }
    }
}

internal enum ImageGenerationState { None, CapacityRejected }

// Isolates dispatcher termination without stopping the shared UI thread in tests.
internal interface ISeparatedFrameDispatcher
{
    // Event accessors must only update subscriptions, without re-entering the
    // control or invoking callbacks. Subscription changes occur under its gate.
    bool HasShutdownStarted { get; }
    event EventHandler ShutdownStarted;
    Task InvokeAsync(Action action);
    void Post(Action action);
}

internal sealed class SeparatedFrameDispatcher : ISeparatedFrameDispatcher
{
    // Avalonia exposes shutdown events, but no public shutdown-state property.
    // Track it from the first MapControl, without retaining a control instance.
    private static bool _shutdownStarted;
    static SeparatedFrameDispatcher() => Dispatcher.UIThread.ShutdownStarted +=
        static (_, _) => Volatile.Write(ref _shutdownStarted, true);
    public bool HasShutdownStarted => Volatile.Read(ref _shutdownStarted);
    public event EventHandler ShutdownStarted
    {
        add => Dispatcher.UIThread.ShutdownStarted += value;
        remove => Dispatcher.UIThread.ShutdownStarted -= value;
    }
    public async Task InvokeAsync(Action action) => await Dispatcher.UIThread.InvokeAsync(action);
    public void Post(Action action) => Dispatcher.UIThread.Post(action);
}
