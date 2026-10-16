using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Mosaica.Demo.Avalonia;

// Temporary, for isolating a problem. Starts no map session and no label placement.
internal sealed class FixedLabelPreviewWindow : Window
{
    internal FixedLabelPreviewWindow(string imagePath)
    {
        if (!Path.IsPathFullyQualified(imagePath) || !File.Exists(imagePath))
            throw new ArgumentException("固定文字画像には存在する絶対パスを指定してください。", nameof(imagePath));
        var bitmap = new Bitmap(imagePath);
        Title = "Mosaica — 固定文字画像1枚のドラッグ確認";
        Width = 900;
        Height = 600;
        var panel = new DockPanel();
        var instruction = new TextBlock
        {
            Text = "千代田区の固定画像1枚だけ。白い領域を左ドラッグ。地図・ズーム・通信・文字更新なし。まず表示倍率100%で確認。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12),
        };
        DockPanel.SetDock(instruction, Dock.Top);
        panel.Children.Add(instruction);
        panel.Children.Add(new FixedLabelDragControl(bitmap));
        Content = panel;
        Closed += (_, _) => bitmap.Dispose();
    }
}

internal sealed class FixedLabelDragControl(Bitmap bitmap) : global::Avalonia.Controls.Control
{
    private Point _imagePosition = new(200, 150);
    private Point _pressPosition;
    private Point _imageAtPress;
    private IPointer? _dragPointer;
    internal Point ImagePositionForTesting => _imagePosition;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.White, new Rect(Bounds.Size));
        // Only moves the same image without resizing it. Input coordinates stay in Avalonia DIPs.
        context.DrawImage(bitmap, new Rect(_imagePosition, bitmap.Size));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _dragPointer is not null) return;
        _pressPosition = e.GetPosition(this);
        _imageAtPress = _imagePosition;
        _dragPointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _dragPointer) return;
        UpdatePosition(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _dragPointer || e.InitialPressMouseButton != MouseButton.Left) return;
        UpdatePosition(e.GetPosition(this));
        _dragPointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == _dragPointer) _dragPointer = null;
    }

    private void UpdatePosition(Point position)
    {
        _imagePosition = _imageAtPress + (position - _pressPosition);
        InvalidateVisual();
    }
}
