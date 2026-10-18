using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Mosaica.Demo.Avalonia;

// Manual tests only. No timer or map operations. Replaces only image 0, using the given factory.
internal sealed class FixedTextReplacementPanel : Border
{
    private readonly TextBlock _status = new() { Text = "対象: 9枚の左上 / 現在: 千", Foreground = Brushes.Black };
    private bool _longText;
    internal Button ToggleButton { get; } = new()
    {
        // This sample has no default theme, so the button look is set explicitly.
        Template = new FuncControlTemplate<Button>((_, _) => new Border
        {
            Background = Brushes.White, BorderBrush = Brushes.Black, BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6),
            Child = new TextBlock { Text = "1件の文字を切替（千 ⇔ 千代田区）", Foreground = Brushes.Black }
        })
    };

    internal FixedTextReplacementPanel(FixedLabelOnMapControl label, byte[] shortImage, byte[] longImage)
        : this(label, text =>
        {
            using var stream = new MemoryStream(text == "千代田区" ? longImage : shortImage);
            return new Bitmap(stream);
        }, "生成済みPNG")
    {
    }

    internal FixedTextReplacementPanel(FixedLabelOnMapControl label, Func<string, Bitmap> createImage, string sourceDescription)
    {
        _status.Text = $"{sourceDescription} / 左上の現在: 千";
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(12);
        Padding = new Thickness(8);
        Background = Brushes.White;
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(ToggleButton);
        panel.Children.Add(_status);
        Child = panel;
        ToggleButton.Click += (_, _) =>
        {
            var nextLong = !_longText;
            var key = nextLong ? "千代田区" : "千";
            try
            {
                label.ReplaceTextImage(0, key, () => createImage(key));
                _longText = nextLong;
                _status.Text = $"{sourceDescription} / 左上の現在: {key}";
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _status.Text = $"切替失敗（前の画像を保持）: {exception.GetType().Name}";
            }
        };
    }
}
