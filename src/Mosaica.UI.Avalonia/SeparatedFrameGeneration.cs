using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    private readonly RetainedImageBudget _separatedImageBudget = new();
    private SeparatedFrameWork? _separatedFrameWork;
    // Acquiring a session frame consumes its sequence. A capacity refusal
    // must keep that one unrendered candidate, not assume it can be reacquired.
    private AdapterFrameCandidate? _pairCapacityCandidate;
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
        long Submission, ulong Revision, MapCamera Camera, MapViewport Viewport, object? Content);

    private sealed class SeparatedFrameWork(
        AvaloniaMapPresentationAdapter adapter, AdapterFrameCandidate candidate,
        AcceptedFrameLifetime lifetime, AcceptedFrameReference owner, PairRequest request,
        Size bounds, double scale)
    {
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal AdapterFrameCandidate Candidate { get; } = candidate;
        internal AcceptedFrameLifetime Lifetime { get; } = lifetime;
        internal PairRequest Request { get; } = request;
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
        _separatedFrameWork is { } work ? (work.Task, work.Candidate.Snapshot.Camera) : null;
    internal bool SeparatedFramePendingForTesting => _separatedFrameWork is not null;
    internal long SeparatedPixelsForTesting => _separatedImageBudget.Used;
    internal Action<AcceptedFrameLifetime>? BeforeSeparatedGenerationForTesting { get; set; }
    internal ISeparatedFrameDispatcher SeparatedDispatcher { get; set; } = new SeparatedFrameDispatcher();

    private void OnPairDispatcherShutdown(object? sender, EventArgs args)
    {
        AdapterFrameCandidate? waiting;
        SeparatedFrameWork? ready = null;
        lock (_pairLifecycleGate)
        {
            _pairDispatcherTerminal = true;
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
        if (ready is not null) FinishSeparatedFrame(ready);
    }

    private void UpdatePairShutdownSubscriptionLocked()
    {
        var needed = !_pairDispatcherTerminal
            && (_separatedFrameWork is not null || _pairCapacityCandidate is not null);
        if (needed == _pairShutdownSubscribed) return;
        _pairShutdownSubscribed = needed;
        if (needed) SeparatedDispatcher.ShutdownStarted += OnPairDispatcherShutdown;
        else SeparatedDispatcher.ShutdownStarted -= OnPairDispatcherShutdown;
    }

    private void StorePairCapacityCandidate(AdapterFrameCandidate candidate)
    {
        AdapterFrameCandidate? retired;
        lock (_pairLifecycleGate)
        {
            retired = _pairDispatcherTerminal ? candidate
                : Interlocked.Exchange(ref _pairCapacityCandidate, candidate);
            UpdatePairShutdownSubscriptionLocked();
        }
        retired?.Frame.Dispose();
        // Subscribe before inspecting state, so shutdown cannot fall in a gap.
        if (SeparatedDispatcher.HasShutdownStarted) OnPairDispatcherShutdown(null, EventArgs.Empty);
    }

    private void InvalidateSeparatedFrameGeneration()
    {
        Interlocked.Exchange(ref _pairCapacityCandidate, null)?.Frame.Dispose();
        lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
        if (Volatile.Read(ref _separatedFrameWork) is not { } work) return;
        work.Invalid = true;
        if (work.Ready) FinishSeparatedFrame(work);
    }

    private bool TryResumeCapacityCandidate(global::Avalonia.Media.DrawingContext context)
    {
        var waiting = Volatile.Read(ref _pairCapacityCandidate);
        if (waiting is null) return false;
        var adapter = _presentationAdapter;
        if (adapter is null || !adapter.IsSeparatedFrameCurrent(waiting.Identity))
        {
            Interlocked.Exchange(ref _pairCapacityCandidate, null)?.Frame.Dispose();
            lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
            return false;
        }
        if (_pairCapacityVersion == _separatedImageBudget.ReleaseVersion)
        {
            RenderRetainedOrPanPreview(context);
            return true;
        }
        var candidate = Interlocked.Exchange(ref _pairCapacityCandidate, null);
        if (candidate is null) return false;
        if (TryStartSeparatedFrame(candidate))
        {
            RenderRetainedOrPanPreview(context);
            return true;
        }
        lock (_pairLifecycleGate) UpdatePairShutdownSubscriptionLocked();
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
    private bool TryStartSeparatedFrame(AdapterFrameCandidate candidate)
    {
        if (_pairDispatcherTerminal || SeparatedDispatcher.HasShutdownStarted)
        {
            OnPairDispatcherShutdown(null, EventArgs.Empty);
            candidate.Frame.Dispose();
            return true;
        }
        if (_adapterFrameOwner is null || _adapterAcceptedSnapshot is not { } accepted
            || _panPreviewImage is not null || _isPanning || !candidate.Identity.IsComplete
            || !CanAdmitAdapterFrame(candidate) || accepted.Overlays.Count != 0 || candidate.Snapshot.Overlays.Count != 0
            || !ReferenceEquals(accepted.Content, candidate.Snapshot.Content)
            || accepted.Viewport != candidate.Snapshot.Viewport
            || !accepted.VisibleSourceIds.SequenceEqual(candidate.Snapshot.VisibleSourceIds)
            || !RetainedImageTransform.TryCreate(_adapterFrameOwner.Frame.Viewport,
                candidate.Frame.Viewport, out _)) return false;
        var metrics = candidate.Frame.Viewport.Metrics;
        if (!RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width, metrics.LogicalSize.Height,
                metrics.DeviceScale, out var pixels) || pixels > RetainedImageBudget.MaxImagePixels
            || pixels > _separatedImageBudget.Limit / 4) return false;

        var request = new PairRequest(_presentationAdapter!, candidate.Identity.SessionGeneration,
            candidate.Identity.SubmissionRevision, candidate.Snapshot.Revision, candidate.Snapshot.Camera,
            candidate.Snapshot.Viewport, candidate.Snapshot.Content);
        if (_pairRequest != request)
        {
            _pairRequest = request;
            _pairAttempt = null;
            _pairFaultSuppressed = false;
            _pairCapacityVersion = null;
        }
        if (_pairFaultSuppressed || _pairAttempt is { } attempted && SamePairIdentity(attempted, candidate.Identity))
        {
            candidate.Frame.Dispose();
            return true;
        }
        if (_pairCapacityVersion == _separatedImageBudget.ReleaseVersion)
        {
            // A newer invalidation was acquired under the same request while
            // capacity is unchanged. Preserve its ownership instead of treating
            // capacity suppression like an already-rendered/faulted attempt.
            StorePairCapacityCandidate(candidate);
            return true;
        }
        if (!_pairBudgetSubscribed)
        {
            _separatedImageBudget.Released += OnSeparatedCapacityReleased;
            _pairBudgetSubscribed = true;
        }
        var releaseVersion = _separatedImageBudget.ReleaseVersion;
        var reservation = _separatedImageBudget.TryReserve(checked(4 * pixels));
        if (reservation is null)
        {
            _pairCapacityVersion = releaseVersion;
            StorePairCapacityCandidate(candidate);
            // A release between the failed reservation and publication must
            // not be swallowed by the generation-based wake suppression.
            if (_separatedImageBudget.ReleaseVersion != releaseVersion) OnSeparatedCapacityReleased();
            return true;
        }
        _pairCapacityVersion = null;
        _pairAttempt = candidate.Identity;
        var lifetime = new AcceptedFrameLifetime(candidate.Frame, _separatedImageBudget, reservation);
        var work = new SeparatedFrameWork(_presentationAdapter!, candidate, lifetime,
            lifetime.AcquireOwnerReference(), request, Bounds.Size, GetRenderScaling());
        lock (_pairLifecycleGate)
        {
            if (_pairDispatcherTerminal) work.Invalid = true;
            else _separatedFrameWork = work;
            UpdatePairShutdownSubscriptionLocked();
        }
        if (SeparatedDispatcher.HasShutdownStarted) OnPairDispatcherShutdown(null, EventArgs.Empty);
        work.Task = GenerateSeparatedFrameAsync(work);
        return true;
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

    private bool IsSeparatedWorkCurrent(SeparatedFrameWork work) => !_pairDispatcherTerminal && !work.Invalid && !_disposed
        && this.IsAttachedToVisualTree() && !_isPanning && _panPreviewImage is null
        && _presentationMode == MapPresentationMode.AdapterLive
        && ReferenceEquals(work.Adapter, _presentationAdapter) && Bounds.Size == work.Bounds
        && GetRenderScaling() == work.Scale && work.Adapter.IsSeparatedFrameCurrent(work.Candidate.Identity);

    private async Task GenerateSeparatedFrameAsync(SeparatedFrameWork work)
    {
        var published = false;
        try
        {
            try
            {
                await Task.Run(() =>
                {
                    BeforeSeparatedGenerationForTesting?.Invoke(work.Lifetime);
                    work.Lifetime.GenerateSeparatedImages(() => work.Invalid);
                }).ConfigureAwait(false);
            }
            catch (ObsoleteFrameRenderException) { work.Aborted = true; }
            catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { work.Error = e; }
            await SeparatedDispatcher.InvokeAsync(() =>
            {
                if (_pairDispatcherTerminal) return;
                if (!ReferenceEquals(_separatedFrameWork, work)) return;
                if (work.Error is { } error)
                {
                    if (_pairRequest == work.Request) _pairFaultSuppressed = true;
                    work.Adapter.RecordRenderStageFault(error);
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
            });
        }
        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e))
        {
            work.Invalid = true;
            if (_pairRequest == work.Request) _pairFaultSuppressed = true;
            work.Adapter.RecordRenderStageFault(e);
        }
        finally
        {
            if (!published)
            {
                try { work.ReleaseOwner(); }
                catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e))
                {
                    work.Error ??= e;
                    if (_pairRequest == work.Request) _pairFaultSuppressed = true;
                    work.Adapter.RecordRenderStageFault(work.Error);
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
                                if (!_pairDispatcherTerminal && !_disposed && ReferenceEquals(_presentationAdapter, work.Adapter)
                                    && this.IsAttachedToVisualTree() && work.Adapter.IsInputEnabled)
                                    RequestAdapterInvalidate();
                            });
                        }
                        catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
                    }
                }
            }
        }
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
                UpdatePairShutdownSubscriptionLocked();
            }
        }
    }
}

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
