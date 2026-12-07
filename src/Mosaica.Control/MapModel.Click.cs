namespace Mosaica.Control;

public sealed class MapClickedEventArgs : EventArgs
{
    internal MapClickedEventArgs(Mosaica.Core.LngLat location, IReadOnlyList<MapOverlay> overlays)
        => (Location, Overlays) = (location, overlays);

    public Mosaica.Core.LngLat Location { get; }
    public IReadOnlyList<MapOverlay> Overlays { get; }
}

public sealed partial class MapModel
{
    private Action<IReadOnlyList<MapOverlay>>? _prepareOwnedOverlays;
    private Func<double, double, double, IReadOnlyList<MapOverlay>>? _hitTestDisplayed;

    internal void BindOwnedOverlays(Action<IReadOnlyList<MapOverlay>> prepare,
        Func<double, double, double, IReadOnlyList<MapOverlay>> hitTestDisplayed)
        => (_prepareOwnedOverlays, _hitTestDisplayed) = (prepare, hitTestDisplayed);

    /// <summary>Hits overlays in the last proven displayed map, ordered topmost first, in control logical pixels.</summary>
    public IReadOnlyList<MapOverlay> HitTest(double x, double y, double tolerance = 0)
    {
        if (!double.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x));
        if (!double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(y));
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 512)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        EnsureNotDisposed();
        return _hitTestDisplayed?.Invoke(x, y, tolerance) ?? Array.Empty<MapOverlay>();
    }

    /// <summary>A confirmed primary click or tap on a proven displayed map.</summary>
    public event EventHandler<MapClickedEventArgs>? Clicked;

    internal void PublishClick(MapClickedEventArgs args, Func<bool> current, Action<Exception> recordFault)
    {
        if (Clicked is not { } handlers) return;
        foreach (EventHandler<MapClickedEventArgs> callback in handlers.GetInvocationList())
        {
            if (!current()) return;
            try { callback(this, args); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { recordFault(ex); }
        }
    }
}
