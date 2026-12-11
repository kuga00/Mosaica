namespace Mosaica.Control;

internal interface IMapZoomRangeInputAdapter
{
    MapZoomRangeInput ZoomRangeInput { get; }
}

/// <summary>
/// Carries the host control's effective zoom range to the model bound to its
/// adapter. The latest request is kept so a model created later starts with it.
/// </summary>
internal sealed class MapZoomRangeInput
{
    private readonly object _gate = new();
    private MapZoomRange _requested = MapZoomRange.Physical;
    private Func<MapZoomRange, ulong>? _send;
    private Action<MapZoomRange>? _validate;

    internal MapZoomRange Requested { get { lock (_gate) return _requested; } }

    /// <summary>Installs the model handles and returns the range the model starts with.</summary>
    internal MapZoomRange Bind(Func<MapZoomRange, ulong> send, Action<MapZoomRange> validate)
    {
        lock (_gate)
        {
            _send = send;
            _validate = validate;
            return _requested;
        }
    }

    internal void Unbind()
    {
        lock (_gate) { _send = null; _validate = null; }
    }

    /// <summary>
    /// Throws if the bound model would reject the range; changes nothing. The host
    /// calls it before it commits a bound, so a rejection leaves the bound unchanged.
    /// </summary>
    internal void Validate(MapZoomRange range)
    {
        Action<MapZoomRange>? validate;
        lock (_gate) validate = _validate;
        validate?.Invoke(range);
    }

    /// <summary>
    /// Sends the range to the bound model. If the model rejects it (for example
    /// an attribution policy rejection), the exception propagates and the
    /// previously requested range is kept.
    /// </summary>
    internal void Submit(MapZoomRange range)
    {
        Func<MapZoomRange, ulong>? send;
        lock (_gate) send = _send;
        send?.Invoke(range);
        lock (_gate) _requested = range;
    }
}
