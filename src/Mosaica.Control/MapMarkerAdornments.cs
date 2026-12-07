using System.Buffers;
using System.Text;

namespace Mosaica.Control;

public sealed class MapMarkerIcon
{
    private readonly byte[] _png;
    internal const int MaximumPngBytes = 1024 * 1024;

    public MapMarkerIcon(ReadOnlySpan<byte> png, double width, double height)
    {
        if (png.IsEmpty || png.Length > MaximumPngBytes) throw new ArgumentOutOfRangeException(nameof(png));
        if (!double.IsFinite(width) || width is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(width));
        if (!double.IsFinite(height) || height is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(height));
        _png = png.ToArray();
        Width = width;
        Height = height;
    }

    internal ReadOnlySpan<byte> Encoded => _png;
    public double Width { get; }
    public double Height { get; }
}

public sealed class MapMarkerText
{
    public MapMarkerText(string value, MapOverlayColor color, double fontSize = 14)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!double.IsFinite(fontSize) || fontSize is < 4 or > 48)
            throw new ArgumentOutOfRangeException(nameof(fontSize));
        var count = 0;
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done
                || Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029 || ++count > 128)
                throw new ArgumentException("Marker text must be one line of at most 128 Unicode characters.", nameof(value));
            remaining = remaining[consumed..];
        }
        Value = value;
        Color = color;
        FontSize = fontSize;
    }

    public string Value { get; }
    public MapOverlayColor Color { get; }
    public double FontSize { get; }
}
