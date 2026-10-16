using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

// A separate display for diagnostics. Not part of the map image cache or label placement.
internal sealed class FixedLabelOnMapControl : global::Avalonia.Controls.Control, IDisposable
{
    private readonly MapControl _map;
    private readonly WorldXY _anchor;
    private readonly Bitmap[] _bitmaps;
    private readonly string[] _contentKeys;
    private readonly Size _referenceSize;
    private readonly Vector[] _offsets;
    private bool _disposed;
    private Point _position;
    private Point _press;
    private Point _atPress;
    private IPointer? _pointer;

    internal FixedLabelOnMapControl(MapControl map, LngLat anchor, string imagePath, int labelCount = 1)
        : this(map, anchor, new[] { imagePath }, labelCount)
    {
    }

    internal FixedLabelOnMapControl(MapControl map, LngLat anchor, IReadOnlyList<string> imagePaths, int labelCount,
        IReadOnlyList<string>? contentKeys = null)
    {
        if (labelCount is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(labelCount));
        if (imagePaths.Count != 1 && (labelCount == 0 || imagePaths.Count != labelCount))
            throw new ArgumentException("画像は共通の1枚、または表示数と同じ枚数を指定してください。", nameof(imagePaths));
        if (contentKeys is not null && (contentKeys.Count != imagePaths.Count || contentKeys.Any(k => k is null)))
            throw new ArgumentException("各画像に対応する内容キーを指定してください。", nameof(contentKeys));
        foreach (var path in imagePaths)
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new ArgumentException("固定文字画像には存在する絶対パスを指定してください。", nameof(imagePaths));
        _map = map;
        _anchor = WebMercator.Project(anchor);
        _contentKeys = (contentKeys ?? imagePaths).ToArray();
        var loaded = new List<Bitmap>();
        try
        {
            foreach (var path in imagePaths) loaded.Add(new Bitmap(path));
            _bitmaps = loaded.ToArray();
        }
        catch
        {
            foreach (var bitmap in loaded) bitmap.Dispose();
            throw;
        }
        _referenceSize = _bitmaps[0].Size;
        var columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(labelCount)));
        var rows = (labelCount + columns - 1) / columns;
        _offsets = Enumerable.Range(0, labelCount).Select(i => new Vector(
            (i % columns - (columns - 1) / 2.0) * 140,
            (i / columns - (rows - 1) / 2.0) * 60)).ToArray();
        IsHitTestVisible = false;
        ClipToBounds = true;
        _map.PropertyChanged += OnMapPropertyChanged;
        _map.SizeChanged += OnSizeChanged;
        // MapControl's public camera can remain unchanged while a pressed preview moves.
        // This only observes input and does not touch capture, handled, the camera or requests.
        _map.AddHandler(PointerPressedEvent, OnPress, RoutingStrategies.Tunnel, handledEventsToo: true);
        _map.AddHandler(PointerMovedEvent, OnMove, RoutingStrategies.Tunnel, handledEventsToo: true);
        _map.AddHandler(PointerReleasedEvent, OnRelease, RoutingStrategies.Tunnel, handledEventsToo: true);
        _map.AddHandler(PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Direct, handledEventsToo: true);
        ProjectAnchor();
    }

    internal Point ImagePositionForTesting => _position;
    internal bool IsDraggingForTesting => _pointer is not null;

    // Diagnostics only, UI thread only. Format, font and scale are fixed; the key is the text content alone.
    // Keeps the old image until the new one is created. Not a general product cache.
    internal bool ReplaceTextImage(int index, string contentKey, Func<Bitmap> createImage)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(contentKey);
        ArgumentNullException.ThrowIfNull(createImage);
        if ((uint)index >= (uint)_offsets.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (_bitmaps.Length != _offsets.Length)
            throw new InvalidOperationException("1枚を複数か所で共有する比較では個別差し替えできません。");
        if (string.Equals(_contentKeys[index], contentKey, StringComparison.Ordinal)) return false;
        var replacement = createImage() ?? throw new InvalidOperationException("文字画像の生成結果がありません。");
        if (_bitmaps.Any(image => ReferenceEquals(image, replacement)))
            throw new InvalidOperationException("生成関数は新たに所有権を渡せる画像を返してください。");
        var previous = _bitmaps[index];
        _bitmaps[index] = replacement;
        _contentKeys[index] = contentKey;
        // Keep the initial reference size so the other eight images do not move when the width of image 0 changes.
        InvalidateVisual();
        previous.Dispose();
        return true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Reuses only the held bitmaps. No label placement or collision checks.
        // The spacing is a fixed DIP grid for comparison, not a geographic label placement.
        for (var i = 0; i < _offsets.Length; i++)
        {
            var bitmap = _bitmaps.Length == 1 ? _bitmaps[0] : _bitmaps[i];
            var centering = new Vector((_referenceSize.Width - bitmap.Size.Width) / 2,
                (_referenceSize.Height - bitmap.Size.Height) / 2);
            context.DrawImage(bitmap, new Rect(_position + _offsets[i] + centering, bitmap.Size));
        }
    }

    private void OnMapPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_pointer is null && (e.Property == MapControl.CenterProperty || e.Property == MapControl.ZoomProperty))
            ProjectAnchor();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_pointer is null) ProjectAnchor();
    }

    private void ProjectAnchor()
    {
        var camera = new CameraState(WebMercator.Project(_map.Center), _map.Zoom, 0, Insets.Zero);
        var viewport = new ViewportSnapshot(camera,
            new ViewportMetrics(new SizeD(_map.Bounds.Width, _map.Bounds.Height), 1));
        var point = new ScreenProjector(viewport).Project(new RenderInputPoint.World(_anchor));
        _position = new Point(point.X - _referenceSize.Width / 2, point.Y - _referenceSize.Height / 2);
        InvalidateVisual();
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || !e.GetCurrentPoint(_map).Properties.IsLeftButtonPressed) return;
        _press = e.GetPosition(_map);
        _atPress = _position;
        _pointer = e.Pointer;
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (_pointer != e.Pointer) return;
        _position = _atPress + (e.GetPosition(_map) - _press);
        InvalidateVisual();
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (_pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        OnMove(sender, e);
        _pointer = null;
        // Projected on the next public Center/Zoom change. Do not go back to the old camera from before the release.
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_pointer != e.Pointer) return;
        _pointer = null;
        ProjectAnchor();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _map.PropertyChanged -= OnMapPropertyChanged;
        _map.SizeChanged -= OnSizeChanged;
        _map.RemoveHandler(PointerPressedEvent, OnPress);
        _map.RemoveHandler(PointerMovedEvent, OnMove);
        _map.RemoveHandler(PointerReleasedEvent, OnRelease);
        _map.RemoveHandler(PointerCaptureLostEvent, OnCaptureLost);
        foreach (var bitmap in _bitmaps) bitmap.Dispose();
    }
}
