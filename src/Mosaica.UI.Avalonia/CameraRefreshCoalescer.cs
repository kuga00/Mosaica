using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// Merges interactive camera changes into frame-sized coverage submissions.
/// Camera/property/event/invalidation work remains synchronous; only the
/// coverage refresh is coalesced.
/// </summary>
internal sealed class CameraRefreshCoalescer
{
    private readonly IAnimationFrameScheduler _scheduler;
    private readonly Action _refresh;
    private bool _burstActive;
    private bool _dirty;
    private bool _callbackOutstanding;
    private CameraState _latest;
    private CameraState _lastSubmitted;
    private long _generation;

    internal CameraRefreshCoalescer(
        IAnimationFrameScheduler scheduler,
        Action refresh)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
    }

    // This tracks the physical scheduler callback, including a callback from
    // a superseded generation that cannot be cancelled by Avalonia.
    internal bool IsFramePending => _callbackOutstanding;

    internal void Commit(CameraState camera)
    {
        _latest = camera;

        if (!_burstActive)
        {
            _burstActive = true;
            _dirty = false;
            SubmitLatest();
            ArmFrame();
            return;
        }

        _dirty = _latest != _lastSubmitted;
    }

    internal void Release()
    {
        InvalidateGeneration();
        if (_burstActive && _latest != _lastSubmitted)
        {
            SubmitLatest();
        }

        ClearBurst();
    }

    internal void CancelWithoutRefresh()
    {
        InvalidateGeneration();
        ClearBurst();
    }

    private void ArmFrame()
    {
        if (_callbackOutstanding)
        {
            return;
        }

        _callbackOutstanding = true;
        var generation = _generation;
        try
        {
            _scheduler.RequestFrame(_ => OnFrame(generation));
        }
        catch
        {
            _callbackOutstanding = false;
            throw;
        }
    }

    private void OnFrame(long generation)
    {
        // The physical callback has fired, even when its logical generation
        // is stale. A newer burst may now arm its own callback safely.
        _callbackOutstanding = false;
        if (generation != _generation)
        {
            // A scheduler cannot cancel an Avalonia callback. Generation
            // invalidation makes such callbacks inert, but an active newer
            // burst still needs one callback to close/coalesce itself.
            if (_burstActive)
            {
                ArmFrame();
            }

            return;
        }

        if (!_burstActive)
        {
            return;
        }

        if (_dirty && _latest != _lastSubmitted)
        {
            SubmitLatest();
            _dirty = false;
            ArmFrame();
            return;
        }

        // A callback with no newer camera closes the burst. The next input
        // starts a fresh first-immediate sequence.
        ClearBurst();
    }

    private void SubmitLatest()
    {
        _refresh();
        _lastSubmitted = _latest;
    }

    private void InvalidateGeneration()
    {
        checked { _generation++; }
    }

    private void ClearBurst()
    {
        _burstActive = false;
        _dirty = false;
        _latest = default;
    }
}
