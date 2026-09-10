using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Mosaica.Control;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

/// <summary>Observes the public routed input path without replacing MapControl pan or attribution handling.</summary>
internal sealed class SampleMapClickRouter : IDisposable
{
    private const double MaximumMovement = 4d;
    private readonly MapControl _control;
    private readonly Func<MapSnapshot?> _snapshot;
    private readonly Action<string> _selected;
    private readonly Action? _hitTestObserver;
    private IPointer? _pointer;
    private Point _press;
    private double _maximumDistanceSquared;
    private bool _releaseRouting;
    private bool _disposed;

    internal SampleMapClickRouter(
        MapControl control,
        Func<MapSnapshot?> snapshot,
        Action<string> selected,
        Action? hitTestObserver = null)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _selected = selected ?? throw new ArgumentNullException(nameof(selected));
        _hitTestObserver = hitTestObserver;
        control.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, true);
        control.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, true);
        control.AddHandler(InputElement.PointerReleasedEvent, OnTunnelReleased, RoutingStrategies.Tunnel, true);
        control.AddHandler(InputElement.PointerReleasedEvent, OnBubbleReleased, RoutingStrategies.Bubble, true);
        control.PointerCaptureLost += OnCaptureLost;
        control.DetachedFromVisualTree += OnDetached;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed || !e.Pointer.IsPrimary) return;
        var point = e.GetCurrentPoint(_control);
        if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        _pointer = e.Pointer;
        _press = point.Position;
        _maximumDistanceSquared = 0;
        _releaseRouting = false;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pointer is not null && !ReferenceEquals(_pointer, e.Pointer))
        {
            Clear();
            return;
        }

        ObserveMovement(e);
    }

    private void OnTunnelReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pointer is not null && !ReferenceEquals(_pointer, e.Pointer))
        {
            Clear();
            return;
        }
        if (_pointer is null) return;
        ObserveMovement(e);
        _releaseRouting = true;
    }

    private void OnBubbleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_disposed || !_releaseRouting || !ReferenceEquals(_pointer, e.Pointer)) return;
        var point = e.GetPosition(_control);
        var isClick = e.Handled && _maximumDistanceSquared <= MaximumMovement * MaximumMovement;
        Clear();
        if (!isClick) return;
        _hitTestObserver?.Invoke();
        var hit = _snapshot()?.HitTest(new ScreenPoint(point.X, point.Y), MaximumMovement);
        _selected(hit?.Id ?? "none");
    }

    private void ObserveMovement(PointerEventArgs e)
    {
        if (!ReferenceEquals(_pointer, e.Pointer)) return;
        var current = e.GetPosition(_control);
        var dx = current.X - _press.X;
        var dy = current.Y - _press.Y;
        _maximumDistanceSquared = Math.Max(_maximumDistanceSquared, dx * dx + dy * dy);
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_releaseRouting && ReferenceEquals(_pointer, e.Pointer)) Clear();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Clear();

    private void Clear()
    {
        _pointer = null;
        _releaseRouting = false;
        _maximumDistanceSquared = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
        _control.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _control.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _control.RemoveHandler(InputElement.PointerReleasedEvent, OnTunnelReleased);
        _control.RemoveHandler(InputElement.PointerReleasedEvent, OnBubbleReleased);
        _control.PointerCaptureLost -= OnCaptureLost;
        _control.DetachedFromVisualTree -= OnDetached;
    }
}
