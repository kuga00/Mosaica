using System.Windows;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf;

internal sealed partial class WpfMap
{
    private bool CanStart() => _attached && ActualWidth > 0 && ActualHeight > 0;

    // Loaded and Unloaded can repeat or arrive in the wrong order. Only the place in the tree counts.
    private void UpdateAttachment()
    {
        if (_closing) return;
        var wasAttached = _attached;
        _attached = PresentationSource.FromVisual(this) is not null;
        if (_attached)
        {
            UpdateSize();
            return;
        }
        if (!wasAttached) return;
        // Suspending forgets the load result. Only a restart draws the map, and reports it, again.
        _mustStop = true;
        _styleEntry.Suspend();
        EndInput();
        FollowAttachment();
    }

    private void EndInput()
    {
        InvalidateClicks();
        StopGlide();
        CancelTouch(releaseCaptures: true);
        _linkTouches.Clear();
        _input.CancelDoubleClick();
        _input.ResetWheel();
        if (_input.IsPanning) EndPan();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    // One change at a time: the map can leave or return while it is still stopping or starting.
    private async void FollowAttachment()
    {
        if (_followingAttachment) return;
        _followingAttachment = true;
        try
        {
            while (!_closing)
            {
                if (_model.Snapshot.IsRunning)
                {
                    if (_attached && !_mustStop) return;
                    _mustStop = false;
                    await ChangeRunState(_model.StopAsync);
                    // A stopping model ignores size changes, so a map that is already back reads its size again.
                    if (_attached) UpdateSize();
                }
                else if (CanStart() && _model.Snapshot.Content is not null)
                {
                    _mustStop = false;
                    await ChangeRunState(_model.StartAsync);
                }
                else
                    return;
            }
        }
        catch (Exception error) when (!MapStyle.IsFatal(error)) { ReportFault(error); }
        finally { _followingAttachment = false; }
    }

    // Called from inside a model callback, the model would return at once instead of waiting for the change.
    private static Task ChangeRunState(Func<CancellationToken, ValueTask> change)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => change(default).AsTask());
    }
}
