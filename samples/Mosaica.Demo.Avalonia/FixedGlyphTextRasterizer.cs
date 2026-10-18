using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Demo.Avalonia;

// Diagnostics only. 18px, black, no halo, scale 1, fixed origin, and only the four glyphs already loaded.
// No text shaping, collision, async work or product cache. Uses the existing DrawLabels.
internal sealed class FixedGlyphTextRasterizer
{
    private readonly Dictionary<uint, GlyphRecord> _glyphs = new();
    private readonly SkiaTileRenderer _renderer = new();
    private readonly StyleColor _color = StyleCompiler.Compile("""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
         "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads"}]}
        """).Layers[0].Line!.Color;
    internal int BuildCount { get; private set; }
    internal int FontReadCount { get; private set; }

    internal FixedGlyphTextRasterizer(string directory)
    {
        foreach (var start in "千代田区".Select(c => c / 256 * 256).Distinct())
        {
            var range = $"{start}-{start + 255}";
            var payload = File.ReadAllBytes(Path.Combine(directory, $"noto-sans-regular-{range}.pbf"));
            FontReadCount++;
            var decoded = new GlyphPbfDecoder().Decode(payload, range, GlyphBitmapLayout.Create(3, 3));
            foreach (var c in "千代田区".Where(c => c / 256 * 256 == start)) _glyphs[c] = decoded.Glyphs[c];
        }
    }

    internal Bitmap CreateBitmap(string text)
    {
        using var stream = new MemoryStream(CreatePng(text));
        return new Bitmap(stream);
    }

    internal byte[] CreatePng(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4 || text.Any(c => !_glyphs.ContainsKey(c)))
            throw new ArgumentException("取得済み4文字だけ、長さ1〜4の固定試作です。", nameof(text));
        var commands = new List<LabelGlyphDrawCommand>();
        double cursor = 0;
        foreach (var c in text)
        {
            var g = _glyphs[c];
            commands.Add(new LabelGlyphDrawCommand(c, g.Bitmap, g.BitmapWidth, g.BitmapHeight,
                g.Width, g.Height, g.Left, g.Top, g.Advance, cursor, 0, 0));
            cursor += g.Advance * .75;
        }
        var size = new SizeD(160, 96);
        using var surface = SkiaRenderSurface.CreateOwned(size, 1);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var frame = _renderer.BeginFrame(surface, new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero), new ViewportMetrics(size, 1))))
        using (var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            [new LabelPlacementResult(text, new ScreenPoint(32, 32), 18, 0, _color, _color, 1, 0, 0, commands)],
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>()))
            _renderer.DrawLabels(frame, plan);
        surface.Canvas.Flush();
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        var left = image.Width;
        var top = image.Height;
        var right = 0;
        var bottom = 0;
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
                if (pixels.GetPixelColor(x, y).Alpha != 0)
                {
                    left = Math.Min(left, x); top = Math.Min(top, y);
                    right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1);
                }
        if (right <= left || bottom <= top) throw new InvalidOperationException("文字画像が空です。");
        using var cropped = image.Subset(new SKRectI(left, top, right, bottom));
        using var encoded = cropped.Encode(SKEncodedImageFormat.Png, 100);
        var result = encoded.ToArray();
        BuildCount++;
        return result;
    }
}
