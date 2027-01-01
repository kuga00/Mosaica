namespace Mosaica.Control;

/// <summary>Location and overlay hits for a map click or tap.</summary>
public sealed class MapClickedEventArgs : EventArgs
{
    internal MapClickedEventArgs(Mosaica.Core.LngLat location, IReadOnlyList<MapOverlay> overlays)
        => (Location, Overlays) = (location, overlays);

    /// <summary>Geographic coordinates on the map displayed at the time of the press.</summary>
    public Mosaica.Core.LngLat Location { get; }
    /// <summary>Overlays hit at the pressed position on the displayed map, topmost first.</summary>
    public IReadOnlyList<MapOverlay> Overlays { get; }
}

public sealed partial class MapModel
{
    private Action<IReadOnlyList<MapOverlay>>? _prepareOwnedOverlays;
    private Func<double, double, double, IReadOnlyList<MapOverlay>>? _hitTestDisplayed;

    internal void BindOwnedOverlays(Action<IReadOnlyList<MapOverlay>> prepare,
        Func<double, double, double, IReadOnlyList<MapOverlay>> hitTestDisplayed)
        => (_prepareOwnedOverlays, _hitTestDisplayed) = (prepare, hitTestDisplayed);

    /// <summary>Returns overlays under a point on the displayed map, topmost first.</summary>
    /// <remarks>Specify x and y in control logical pixels and a tolerance from 0 to 512 logical pixels. Call it on the UI thread.</remarks>
    /// <param name="x">Horizontal position from the left edge of the control, in logical pixels.</param>
    /// <param name="y">Vertical position from the top edge of the control, in logical pixels.</param>
    /// <param name="tolerance">Extra distance, in logical pixels from 0 to 512, within which an overlay still counts as hit.</param>
    /// <returns>The overlays at the point, topmost first. The list is empty when none is hit, when the point is outside the displayed map, or when no drawn frame matches the current size and scale, for example before the first frame or right after a resize.</returns>
    public IReadOnlyList<MapOverlay> HitTest(double x, double y, double tolerance = 0)
    {
        if (!double.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x));
        if (!double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(y));
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 512)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        EnsureNotDisposed();
        return _hitTestDisplayed?.Invoke(x, y, tolerance) ?? Array.Empty<MapOverlay>();
    }

    /// <summary>Raised for a primary click or tap on the displayed map.</summary>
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
