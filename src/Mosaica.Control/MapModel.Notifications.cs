namespace Mosaica.Control;

public sealed partial class MapModel
{
    private sealed record LoadStatus(MapLoadState? State, IReadOnlyList<MapLoadFailure> Failures);
    private LoadStatus _loadStatus = new(null, []);

    public MapLoadState? LoadState => Volatile.Read(ref _loadStatus).State;
    public IReadOnlyList<MapLoadFailure> LoadFailures => Volatile.Read(ref _loadStatus).Failures;
    public event EventHandler<MapLoadStateChangedEventArgs>? LoadStateChanged;
    public event EventHandler<MapCameraChangedEventArgs>? CameraChanged;

    internal void SetLoadStatus(MapLoadState? state, IReadOnlyList<MapLoadFailure> failures) =>
        Volatile.Write(ref _loadStatus, new(state, failures));

    internal void PublishLoadStateChanged(MapLoadStateChangedEventArgs args, Func<bool> isCurrent,
        Func<Exception, bool> observeFault) => PublishNotification(LoadStateChanged, args, isCurrent, observeFault);

    internal void PublishCameraChanged(MapCameraChangedEventArgs args, Func<bool> isCurrent,
        Func<Exception, bool> observeFault) => PublishNotification(CameraChanged, args, isCurrent, observeFault);

    private void PublishNotification<T>(EventHandler<T>? callbacks, T args, Func<bool> isCurrent,
        Func<Exception, bool> observeFault) where T : EventArgs
    {
        if (callbacks is null) return;
        foreach (EventHandler<T> callback in callbacks.GetInvocationList())
        {
            if (!isCurrent()) return;
            try { callback(this, args); }
            catch (Exception ex) when (observeFault(ex)) { }
        }
    }
}
