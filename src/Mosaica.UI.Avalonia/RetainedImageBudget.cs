namespace Mosaica.UI.Avalonia;

// This bounds accepted worker images (Single/Separated) and their pan captures.
// Legacy direct-render resources and Skia internals are deliberately excluded;
// this is not a process-wide memory guarantee.
internal sealed class RetainedImageBudget(long limit = 6 * RetainedImageBudget.MaxImagePixels)
{
    // One backing image; the default ledger admits old accepted 2N + generation 4N.
    internal const long MaxImagePixels = 24_000_000;
    private readonly object _gate = new();
    private long _used;
    private long _releaseVersion;
    internal event Action? Released;
    internal Action? ReclaimOptionalTouchDraw { get; init; }
    internal long Limit { get; } = limit > 0 ? limit : throw new ArgumentOutOfRangeException(nameof(limit));
    internal long Used { get { lock (_gate) return _used; } }
    internal long ReleaseVersion { get { lock (_gate) return _releaseVersion; } }

    internal static bool TryCountPixels(double width, double height, double scale, out long pixels)
    {
        pixels = 0;
        var w = Math.Ceiling(width * scale);
        var h = Math.Ceiling(height * scale);
        if (!double.IsFinite(w) || !double.IsFinite(h) || scale <= 0
            || w < 1 || h < 1 || w > int.MaxValue || h > int.MaxValue) return false;
        pixels = checked((long)w * (long)h);
        return true;
    }

    internal Reservation? TryReserve(long pixels)
    {
        if (pixels <= 0 || pixels > Limit) return null;
        lock (_gate)
        {
            if (pixels > Limit - _used) return null;
            _used += pixels;
            return new Reservation(this, pixels);
        }
    }

    // Only normal presentation calls use this path. Releasing the cache may
    // itself return pixels and notify subscribers, so do it outside _gate.
    internal Reservation? TryReserveForPresentation(long pixels)
    {
        var reservation = TryReserve(pixels);
        if (reservation is not null || pixels <= 0 || pixels > Limit || ReclaimOptionalTouchDraw is not { } reclaim)
            return reservation;
        reclaim();
        return TryReserve(pixels);
    }

    private void Return(long pixels)
    {
        lock (_gate)
        {
            _used -= pixels;
            _releaseVersion++;
        }
        // Notification is a hint, never part of native resource cleanup.
        // A subscriber cannot prevent reservation/slot retirement.
        foreach (var handler in Released?.GetInvocationList() ?? [])
        {
            try { ((Action)handler)(); }
            catch (Exception e) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(e)) { }
        }
    }

    internal sealed class Reservation : IDisposable
    {
        private readonly object _gate = new();
        private RetainedImageBudget? _budget;
        private long _pixels;
        internal RetainedImageBudget Budget { get; }
        internal long Pixels { get { lock (_gate) return _pixels; } }
        internal Reservation(RetainedImageBudget budget, long pixels) { Budget = budget; _budget = budget; _pixels = pixels; }
        internal void ReduceTo(long pixels)
        {
            RetainedImageBudget? budget;
            long returned;
            lock (_gate)
            {
                if (_budget is null) throw new ObjectDisposedException(nameof(Reservation));
                if (pixels <= 0 || pixels > _pixels) throw new ArgumentOutOfRangeException(nameof(pixels));
                returned = _pixels - pixels;
                _pixels = pixels;
                budget = _budget;
            }
            if (returned != 0) budget.Return(returned);
        }
        public void Dispose()
        {
            RetainedImageBudget? budget;
            long pixels;
            lock (_gate)
            {
                budget = _budget; _budget = null;
                pixels = _pixels; _pixels = 0;
            }
            if (budget is not null) budget.Return(pixels);
        }
    }
}
