using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mosaica.Control;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal static class SkiaMarkerAdornments
{
    internal const int MaximumDecodedBytes = 32 * 1024 * 1024;
    // A public icon owns only its encoded bytes. The lookup must not root pixels.
    private static readonly ConditionalWeakTable<MapMarkerIcon, WeakReference<Image>> Images = new();
    private static readonly ConditionalWeakTable<MapMarkerText, Text> Texts = new();
    private static readonly object Gate = new();
    internal static readonly AsyncLocal<IReadOnlyList<string>?> FontCandidatesForTesting = new();
    internal static readonly AsyncLocal<Action?> DecodeStartedForTesting = new();

    internal static IReadOnlyDictionary<MapMarkerIcon, Image> Prepare(IReadOnlyList<MapOverlay> overlays)
    {
        var needed = new Dictionary<MapMarkerIcon, (string Id, SKImageInfo Info)>(ReferenceEqualityComparer.Instance);
        var texts = new Dictionary<MapMarkerText, string>(ReferenceEqualityComparer.Instance);
        lock (Gate)
        {
            long bytes = 0;
            foreach (var item in overlays)
            {
                if (item is not MapMarker marker) continue;
                if (marker.Icon is { } icon && !needed.ContainsKey(icon))
                {
                    var info = FindImage(icon)?.Info ?? ReadPng(icon, marker.Id);
                    bytes = checked(bytes + (long)info.Width * info.Height * 4);
                    if (bytes > MaximumDecodedBytes) throw Invalid(marker.Id, "decoded PNG budget exceeded");
                    needed.Add(icon, (marker.Id, info));
                }
                if (marker.Text is { } text && !Texts.TryGetValue(text, out _)) texts.TryAdd(text, marker.Id);
            }

            // Publish the prepared objects only after the entire candidate is valid.
            var prepared = new Dictionary<MapMarkerIcon, Image>(ReferenceEqualityComparer.Instance);
            var fonts = new List<(MapMarkerText Key, Text Value)>();
            foreach (var (text, id) in texts) fonts.Add((text, PrepareText(text, id)));
            foreach (var (icon, entry) in needed)
                prepared.Add(icon, FindImage(icon) ?? Decode(icon, entry.Id, entry.Info));
            foreach (var (key, value) in prepared) Images.AddOrUpdate(key, new(value));
            foreach (var (key, value) in fonts) Texts.Add(key, value);
            return prepared;
        }
    }

    private static Image? FindImage(MapMarkerIcon icon) =>
        Images.TryGetValue(icon, out var reference) && reference.TryGetTarget(out var image) ? image : null;

    internal static IReadOnlyDictionary<MapMarkerIcon, Image>? CaptureImages(IReadOnlyList<MapOverlay>? overlays)
    {
        Dictionary<MapMarkerIcon, Image>? images = null;
        if (overlays is not null)
            foreach (var overlay in overlays)
                if (overlay is MapMarker { Icon: { } icon } && FindImage(icon) is { } image)
                    (images ??= new(ReferenceEqualityComparer.Instance)).TryAdd(icon, image);
        return images;
    }

    private static ArgumentException Invalid(string id, string reason) =>
        new($"Marker '{id}': {reason}.", "overlay");

    private static SKImageInfo ReadPng(MapMarkerIcon icon, string id)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        var png = icon.Encoded;
        if (!png.StartsWith(signature) || png.Length < 33
            || !png.Slice(12, 4).SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(png.Slice(8, 4)) != 13)
            throw Invalid(id, "expected a static PNG");
        var w = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(20, 4));
        if (w is < 1 or > 512 || h is < 1 or > 512) throw Invalid(id, "PNG dimensions exceed the allowed range");
        bool ended = false, hasPixels = false;
        for (var offset = 8; offset <= png.Length - 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(offset, 4));
            if (length > png.Length - offset - 12) throw Invalid(id, "PNG is truncated");
            var tag = png.Slice(offset + 4, 4);
            if (tag.SequenceEqual("acTL"u8) || tag.SequenceEqual("fcTL"u8) || tag.SequenceEqual("fdAT"u8))
                throw Invalid(id, "animated PNG is not supported");
            hasPixels |= tag.SequenceEqual("IDAT"u8);
            offset += 12 + (int)length;
            if (tag.SequenceEqual("IEND"u8)) { ended = length == 0 && offset == png.Length; break; }
        }
        if (!ended || !hasPixels) throw Invalid(id, "PNG is incomplete");
        return new((int)w, (int)h, SKColorType.Rgba8888, SKAlphaType.Premul);
    }

    private static Image Decode(MapMarkerIcon icon, string id, SKImageInfo info)
    {
        using var data = SKData.CreateCopy(icon.Encoded);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png
            || codec.Info.Width != info.Width || codec.Info.Height != info.Height)
            throw Invalid(id, "invalid PNG");
        DecodeStartedForTesting.Value?.Invoke();
        var pixels = new byte[info.BytesSize];
        if (codec.GetPixels(info, pixels) != SKCodecResult.Success) throw Invalid(id, "PNG could not be decoded");
        var visible = false;
        for (int i = 3; i < pixels.Length && !visible; i += 4) visible = pixels[i] != 0;
        return new(info, pixels, visible);
    }

    internal static IReadOnlyList<string> DefaultFontCandidates =>
        (OperatingSystem.IsWindows() ? ["Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic", "Segoe UI"]
            : OperatingSystem.IsLinux() ? ["Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic", "DejaVu Sans"]
            : OperatingSystem.IsMacOS() ? ["Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic", "Hiragino Sans", "Helvetica"]
            : new[] { "Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic" });

    private static Text PrepareText(MapMarkerText text, string id)
    {
        foreach (var family in FontCandidatesForTesting.Value ?? DefaultFontCandidates)
        {
            using var face = Open(family);
            if (face is null) continue;
            bool covered = true;
            foreach (var rune in text.Value.EnumerateRunes())
                if (face.GetGlyph(rune.Value) == 0) { covered = false; break; }
            if (!covered) continue;
            using var font = new SKFont(face, (float)text.FontSize);
            font.MeasureText(face.GetGlyphs(text.Value), out var ink);
            return new(family, ink);
        }
        throw Invalid(id, "no supported overlay font covers the text");
    }

    internal static SKTypeface? Open(string family)
    {
        var face = SKFontManager.Default.MatchFamily(family);
        if (face is null || string.Equals(face.FamilyName, family, StringComparison.OrdinalIgnoreCase)) return face;
        face.Dispose();
        return null;
    }

    internal static string? PreparedFamilyForTesting(MapMarkerText text) => Texts.TryGetValue(text, out var value) ? value.Family : null;

    internal static void Draw(SKCanvas canvas, ProjectedMarker projected, out SKRect? iconRect, out SKRect? textRect,
        IReadOnlyDictionary<MapMarkerIcon, Image>? preparedImages)
    {
        iconRect = null;
        textRect = null;
        var marker = (MapMarker)projected.Source;
        var x = (float)projected.Center.X;
        var y = (float)projected.Center.Y;
        float right = x + (float)(projected.Radius + marker.StrokeWidth / 2);
        if (marker.Icon is { } icon && (preparedImages is null ? FindImage(icon)
            : preparedImages.GetValueOrDefault(icon)) is { } image)
        {
            var rect = SKRect.Create(x - (float)icon.Width / 2, y - (float)icon.Height / 2, (float)icon.Width, (float)icon.Height);
            right = Math.Max(right, rect.Right);
            if (image.Visible)
            {
                var pin = new PixelPin(image.Pixels);
                var transferred = false;
                try
                {
                    using var bitmap = new SKBitmap();
                    transferred = bitmap.InstallPixels(image.Info, pin.Address, image.Info.RowBytes,
                        static (_, context) => ((PixelPin)context).Dispose(), pin);
                    if (!transferred)
                        throw new InvalidOperationException("Prepared marker image could not be drawn.");
                    bitmap.SetImmutable();
                    canvas.DrawBitmap(bitmap, rect);
                }
                finally { if (!transferred) pin.Dispose(); }
                iconRect = rect;
            }
        }
        if (marker.Text is not { Color.Alpha: > 0 } text || !Texts.TryGetValue(text, out var layout) || layout.Ink.IsEmpty) return;
        using var face = Open(layout.Family) ?? throw new InvalidOperationException("Prepared marker font is unavailable.");
        using var font = new SKFont(face, (float)text.FontSize);
        using var paint = new SKPaint { Color = new(text.Color.Red, text.Color.Green, text.Color.Blue, text.Color.Alpha), IsAntialias = true };
        var baseline = y - layout.Ink.MidY;
        var origin = right + 4 - layout.Ink.Left;
        canvas.DrawText(text.Value, origin, baseline, font, paint);
        textRect = new(layout.Ink.Left + origin, layout.Ink.Top + baseline, layout.Ink.Right + origin, layout.Ink.Bottom + baseline);
    }

    internal sealed record Image(SKImageInfo Info, byte[] Pixels, bool Visible);
    private sealed record Text(string Family, SKRect Ink);
    private sealed class PixelPin(byte[] pixels) : IDisposable
    {
        private IntPtr _handle = GCHandle.ToIntPtr(GCHandle.Alloc(pixels, GCHandleType.Pinned));
        internal IntPtr Address => GCHandle.FromIntPtr(_handle).AddrOfPinnedObject();
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (value != IntPtr.Zero) GCHandle.FromIntPtr(value).Free();
        }
    }
}
