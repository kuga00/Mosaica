using Avalonia.Threading;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia;

public sealed partial class MapControl
{
    internal MapLoadState? LoadState { get; private set; }
    internal IReadOnlyList<MapLoadFailure> LoadFailures { get; private set; } = [];

    private readonly Queue<Action> _notifications = new();
    private bool _notificationDrainScheduled;
    private MapContent? _loadContent;
    private MapCamera? _styleAppliedCamera;
    private Exception? _notificationSubscriberFault;

    private void PostNotification(Action action)
    {
        _notifications.Enqueue(action);
        if (_notificationDrainScheduled) return;
        _notificationDrainScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            try { while (_notifications.TryDequeue(out var next)) next(); }
            finally { _notificationDrainScheduled = false; }
        });
    }

    private void ClearLoadNotification()
    {
        _loadContent = null;
        SetStyleLoadStatus(null, []);
    }

    private void SetStyleLoadStatus(MapLoadState? state, IReadOnlyList<MapLoadFailure> failures)
    {
        LoadState = state;
        LoadFailures = failures;
        _styleEntryModel?.SetLoadStatus(state, failures);
    }

    private void QueueLoadNotification(Guid request, MapLoadState state, IReadOnlyList<MapLoadFailure> failures,
        MapContent? content = null, Func<bool>? currentPresentation = null)
    {
        bool IsCurrent() => !_disposed && request == _latestStyleEntryRequest
            && (content is null || ReferenceEquals(content, _loadContent) && IsDesiredStyleEntryContent(content))
            && (currentPresentation?.Invoke() ?? true);
        PostNotification(() =>
        {
            if (!IsCurrent() || LoadState == MapLoadState.Failed) return;
            if (state != MapLoadState.Loading && LoadState == state && LoadFailures.Count == failures.Count
                && LoadFailures.Zip(failures).All(pair => pair.First.Kind == pair.Second.Kind
                    && pair.First.SourceId == pair.Second.SourceId
                    && pair.First.Problem == pair.Second.Problem)) return;
            SetStyleLoadStatus(state, failures.Count == 0 ? Array.Empty<MapLoadFailure>() : Array.AsReadOnly(failures.ToArray()));
            _styleEntryModel?.PublishLoadStateChanged(new MapLoadStateChangedEventArgs(state, LoadFailures),
                IsCurrent, ObserveNotificationFault);
        });
    }

    private bool ObserveNotificationFault(Exception error)
    {
        if (AvaloniaMapPresentationAdapter.IsProcessFatal(error)) return false;
        _notificationSubscriberFault ??= error;
        return true;
    }

    internal void ObserveStyleCamera(AvaloniaMapPresentationAdapter adapter, MapCamera camera)
    {
        if (_styleEntryModel is not { } model || _styleAppliedCamera is not { } previous || previous == camera) return;
        _styleAppliedCamera = camera;
        var args = new MapCameraChangedEventArgs(previous, camera);
        PostNotification(() => model.PublishCameraChanged(args,
            () => !_disposed && ReferenceEquals(_presentationAdapter, adapter), ObserveNotificationFault));
    }

    internal void ObserveMapLoadResult(MapSnapshot snapshot, MapLoadState state, IReadOnlyList<MapLoadFailure> failures,
        Func<bool> currentPresentation)
    {
        void Publish()
        {
            if (snapshot.Content is not { } content || !ReferenceEquals(content, _loadContent)
                || _latestStyleEntryRequest is not { } request) return;
            QueueLoadNotification(request, state, failures, content, currentPresentation);
        }
        if (Dispatcher.UIThread.CheckAccess()) Publish();
        else Dispatcher.UIThread.Post(Publish);
    }

    private MapLoadDrawTicket? CreateLoadDrawTicket(AdapterFrameCandidate candidate, AcceptedFrameLifetime lifetime)
    {
        if (_loadContent is null || !ReferenceEquals(candidate.Snapshot.Content, _loadContent)
            || _presentationAdapter is not { } adapter)
            return null;
        var identity = candidate.Identity;
        return new MapLoadDrawTicket((state, reasons) => ObserveMapLoadResult(candidate.Snapshot, state, reasons,
            () => ReferenceEquals(adapter, _presentationAdapter)
                && ReferenceEquals(lifetime, _adapterFrameOwner) && _adapterFrameIdentity == identity
                && adapter.IsLoadObservationCurrent(candidate.Snapshot, identity.SessionGeneration, identity.SubmissionRevision,
                    identity.InvalidationSequence)),
            candidate.Frame.LoadFailures);
    }
}

internal sealed class MapLoadDrawTicket(
    Action<MapLoadState, IReadOnlyList<MapLoadFailure>> report, IReadOnlyList<MapLoadFailure>? failures)
{
    private bool _committed;
    private bool _succeeded;
    private bool _failed;
    private bool _reported;
    private int _drawPosted;
    private PresentationPacket? _packet;

    internal void Bind(PresentationPacket packet) => _packet = packet;
    internal bool Matches(PresentationPacket packet) => ReferenceEquals(_packet, packet);
    internal void Commit() { _committed = true; TryReport(); }
    internal void Drawn() => PostDraw(true);
    internal void DrawFailed() => PostDraw(false);

    private void PostDraw(bool success)
    {
        if (success && failures is null) return;
        if (Interlocked.Exchange(ref _drawPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            _succeeded = success;
            _failed = !success;
            TryReport();
        });
    }

    private void TryReport()
    {
        if (!_committed || _reported || !(_succeeded || _failed)) return;
        _reported = true;
        if (_failed) report(MapLoadState.Failed, [new(MapLoadFailureKind.Rendering)]);
        else if (failures is not null) report(failures.Count == 0 ? MapLoadState.Loaded : MapLoadState.PartiallyLoaded, failures);
    }
}
