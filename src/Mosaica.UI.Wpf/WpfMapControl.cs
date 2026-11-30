using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Wpf;

/// <summary>
/// Internal WPF presentation shell.  It deliberately exposes no public WPF
/// product contract; the public contract remains <see cref="MapModel"/>.
/// </summary>
internal sealed class WpfMapControl : FrameworkElement, IAsyncDisposable
{
    private static readonly Brush MapBackgroundBrush = CreateMapBackgroundBrush();
    private readonly object _gate = new();
    private readonly WpfMapPresentationAdapter _adapter;
    private readonly MapModel _model;
    private readonly WpfInputEventBridge _inputBridge;
    private WpfAcceptedPresentation? _accepted;
    private bool _disposed;
    private int _disposeStarted;
    private Exception? _fault;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly AsyncLocal<WpfMapControl?> DisposeContext = new();

    internal WpfMapControl()
        : this(null) { }

    internal WpfMapControl(Func<WpfSkiaBackBuffer>? bufferFactory)
    {
        Focusable = true;
        ClipToBounds = true;
        _adapter = new WpfMapPresentationAdapter(Dispatcher, this, bufferFactory: bufferFactory);
        _model = new MapModel(
            _adapter,
            new MapCamera(new LngLat(0, 0), 0),
            new MapViewport(0, 0, 1));
        _inputBridge = new WpfInputEventBridge(
            () => !_disposed && _adapter.IsAttachedForTesting,
            CaptureMouse,
            ReleaseMouseCapture,
            TryActivateAttributionFromInput,
            () => _model.Snapshot,
            _adapter.RequestCamera,
            _adapter.RequestViewport,
            RecordFault, _adapter.ReadWheelVersion, _adapter.RequestWheelSteps);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        LostMouseCapture += OnLostMouseCapture;
        MouseWheel += OnMouseWheel;
    }

    internal MapModel ModelForTesting => _model;
    internal WpfMapPresentationAdapter AdapterForTesting => _adapter;
    internal WpfAcceptedPresentation? AcceptedForTesting => _accepted;
    internal Exception? FaultForTesting => _fault ?? _adapter.FaultForTesting;
    internal Task DisposeCompletionForTesting => _disposeCompletion.Task;

    internal void SetContentForTesting(MapContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        VerifyDispatcher();
        _model.SetContent(content);
    }

    internal ValueTask StartForTesting(CancellationToken cancellationToken = default) =>
        _model.StartAsync(cancellationToken);

    internal ValueTask StopForTesting(CancellationToken cancellationToken = default) =>
        _model.StopAsync(cancellationToken);

    internal void CommitPresentationForTesting(WpfAcceptedPresentation accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        VerifyDispatcher();
        if (_disposed) return;
        _accepted = accepted;
        InvalidateVisual();
        try { PresentationCommittedForTesting?.Invoke(accepted); }
        catch (Exception exception) { _fault ??= exception; }
    }

    internal void RequestInvalidateForTesting()
    {
        if (_disposed) return;
        if (Dispatcher.CheckAccess()) InvalidateVisual();
        else Dispatcher.BeginInvoke(InvalidateVisual, System.Windows.Threading.DispatcherPriority.Render);
    }

    internal bool TryActivateAttributionForTesting(Point point, ulong revision)
    {
        VerifyDispatcher();
        if (_disposed || _accepted is not { } accepted || accepted.Revision != revision) return false;
        if (!WpfAttributionPresentation.TryGetTarget(accepted.AttributionLayout, point, revision, out var target)) return false;
        // The proof keeps browser launching out of scope.  The request is
        // observable internally and is intentionally not sent to user code.
        InvokeAttributionSafely(target.Uri, revision);
        return true;
    }

    internal Action<Uri, ulong>? AttributionActivationRequestedForTesting { get; set; }
    internal event Action<WpfAcceptedPresentation>? PresentationCommittedForTesting;

    internal bool IsDraggingForTesting => _inputBridge.IsDraggingForTesting;
    internal ulong InputSequenceForTesting => _adapter.InputSequenceForTesting;

    internal bool RequestCameraForTesting(MapCamera camera) => _inputBridge.OnProgrammaticCamera(camera);
    internal bool RequestViewportForTesting(MapViewport viewport) => _inputBridge.OnProgrammaticViewport(viewport);
    internal bool ReduceMouseDownForTesting(Point point) => _inputBridge.OnMouseDown(point, allowCaptureFallback: true);
    internal bool ReduceMouseMoveForTesting(Point point, bool leftButtonPressed = true) =>
        _inputBridge.OnMouseMove(point, leftButtonPressed);
    internal bool ReduceMouseUpForTesting() => _inputBridge.OnMouseUp();
    internal bool ReduceMouseWheelForTesting(Point point, int delta) => _inputBridge.OnMouseWheel(point, delta);
    internal bool ReduceDpiChangedForTesting(double oldScale, double newScale) =>
        _inputBridge.OnDpiChanged(oldScale, newScale, ActualWidth, ActualHeight);
    internal bool ReduceDpiChangedForTesting(
        double oldScale,
        double newScale,
        double logicalWidth,
        double logicalHeight) =>
        _inputBridge.OnDpiChanged(oldScale, newScale, logicalWidth, logicalHeight);
    internal bool ReduceSizeChangedForTesting(double logicalWidth, double logicalHeight, double deviceScale) =>
        _inputBridge.OnSizeChanged(logicalWidth, logicalHeight, deviceScale);

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_disposed || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        drawingContext.DrawRectangle(MapBackgroundBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var accepted = _accepted;
        if (accepted?.Bitmap is { } bitmap)
        {
            drawingContext.DrawImage(bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
            WpfAttributionPresentation.Draw(drawingContext, accepted.AttributionLayout);
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_disposed) return;
        var scale = GetDpiScale();
        if (double.IsFinite(ActualWidth) && double.IsFinite(ActualHeight)
            && ActualWidth >= 0 && ActualHeight >= 0)
        {
            _inputBridge.OnSizeChanged(ActualWidth, ActualHeight, scale);
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_disposed) return;
        _inputBridge.OnDpiChanged(
            NormalizeDpiScaleForTesting(oldDpi.DpiScaleX),
            NormalizeDpiScaleForTesting(newDpi.DpiScaleX),
            ActualWidth,
            ActualHeight);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (_disposed) return;
        _inputBridge.ResetWheel();
        _adapter.SetAttached(true);
        _inputBridge.OnSizeChanged(
            Math.Max(0, ActualWidth), Math.Max(0, ActualHeight), GetDpiScale());
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (_disposed) return;
        _inputBridge.OnCaptureLost();
        _adapter.SetAttached(false);
        _ = _model.StopAsync();
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        _ = sender;
        args.Handled = _inputBridge.OnMouseDown(args.GetPosition(this));
    }

    private void OnMouseMove(object sender, MouseEventArgs args)
    {
        _ = sender;
        args.Handled = _inputBridge.OnMouseMove(
            args.GetPosition(this),
            args.LeftButton == MouseButtonState.Pressed);
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs args)
    {
        _ = sender;
        args.Handled = _inputBridge.OnMouseUp();
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs args)
    {
        _ = sender;
        _ = args;
        _inputBridge.OnCaptureLost();
    }

    internal void ResetWheelAfterStop() => _inputBridge.ResetWheel();

    private void OnMouseWheel(object sender, MouseWheelEventArgs args)
    {
        _ = sender;
        args.Handled = _inputBridge.OnMouseWheel(args.GetPosition(this), args.Delta);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) != 0)
        {
            return ReferenceEquals(DisposeContext.Value, this) || Dispatcher.CheckAccess()
                ? ValueTask.CompletedTask
                : new ValueTask(_disposeCompletion.Task);
        }
        return new ValueTask(DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        var previous = DisposeContext.Value;
        DisposeContext.Value = this;
        try
        {
            _disposed = true;
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
            MouseLeftButtonDown -= OnMouseLeftButtonDown;
            MouseMove -= OnMouseMove;
            MouseLeftButtonUp -= OnMouseLeftButtonUp;
            LostMouseCapture -= OnLostMouseCapture;
            MouseWheel -= OnMouseWheel;
            _inputBridge.OnCaptureLost();
            _inputBridge.Dispose();
            _accepted = null;
            try { await _model.DisposeAsync().ConfigureAwait(true); }
            catch (Exception exception) { _fault ??= exception; }
            if (_fault is null && _adapter.FaultForTesting is { } adapterFault)
                _fault = adapterFault;
            if (_fault is not null) throw _fault;
        }
        finally
        {
            DisposeContext.Value = previous;
            _disposeCompletion.TrySetResult();
        }
    }

    private double GetDpiScale()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return NormalizeDpiScaleForTesting(dpi.DpiScaleX);
        }
        catch { return 1; }
    }

    internal static double NormalizeDpiScaleForTesting(double scale) =>
        double.IsFinite(scale) && scale > 0 ? scale : 1;

    private bool TryActivateAttributionFromInput(Point point)
    {
        var accepted = _accepted;
        if (accepted is null
            || !WpfAttributionPresentation.TryGetTarget(
                accepted.AttributionLayout,
                point,
                accepted.Revision,
                out var target)) return false;
        InvokeAttributionSafely(target.Uri, accepted.Revision);
        return true;
    }

    private void InvokeAttributionSafely(Uri uri, ulong revision)
    {
        try { AttributionActivationRequestedForTesting?.Invoke(uri, revision); }
        catch (Exception exception) { _fault ??= exception; }
    }

    private void RecordFault(Exception exception) => _fault ??= exception;

    private static Brush CreateMapBackgroundBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(30, 42, 56));
        brush.Freeze();
        return brush;
    }

    private void VerifyDispatcher()
    {
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("WPF control access must be on its dispatcher.");
    }
}
