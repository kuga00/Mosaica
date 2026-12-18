using System.Buffers;
using System.Text;

namespace Mosaica.Control;

/// <summary>PNG artwork for a map marker.</summary>
public sealed class MapMarkerIcon
{
    private readonly byte[] _png;
    internal const int MaximumPngBytes = 1024 * 1024;

    /// <summary>Copies up to 1 MiB of nonempty PNG data. Specify each display dimension in the range 1 to 256 logical pixels.</summary>
    /// <param name="png">The PNG image data, up to 1 MiB. The data is copied.</param>
    /// <param name="width">The display width in logical pixels, from 1 to 256.</param>
    /// <param name="height">The display height in logical pixels, from 1 to 256.</param>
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
    /// <summary>Display width in logical pixels.</summary>
    public double Width { get; }
    /// <summary>Display height in logical pixels.</summary>
    public double Height { get; }
}

/// <summary>A single line of text for a map marker.</summary>
public sealed class MapMarkerText
{
    /// <summary>Creates a nonblank label of up to 128 Unicode scalar values with a font size from 4 to 48.</summary>
    /// <param name="value">The label text, one line of up to 128 characters.</param>
    /// <param name="color">The text color.</param>
    /// <param name="fontSize">The font size, from 4 to 48.</param>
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

    /// <summary>Text displayed with the marker.</summary>
    public string Value { get; }
    /// <summary>Text color.</summary>
    public MapOverlayColor Color { get; }
    /// <summary>Size used to draw the label in logical pixels.</summary>
    public double FontSize { get; }
}
