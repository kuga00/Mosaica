using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

// Opt-in, local-only investigation; never substitutes fabricated glyphs.
public sealed class MinimalTextDrawExperiment
{
    [Fact]
    public void FixedRealGlyphDrawOnly()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_TEXT_EXPERIMENT");
        if (string.IsNullOrEmpty(directory)) return;
        var payload = File.ReadAllBytes(Path.Combine(directory, "assets", "0-255.pbf"));
        Assert.Equal("BF33B3F3EA01BFE41F8B089C7605F63B9FD2A166B6DC54041B449DB0FE72BB87",
            Convert.ToHexString(SHA256.HashData(payload)));
        var range = new GlyphPbfDecoder().Decode(payload, "0-255", GlyphBitmapLayout.Create(3, 3));
        var letters = "Tokyo".Distinct().Select(c => range.Glyphs[(uint)c]).ToArray();
        foreach (var g in letters)
        {
            Assert.NotEmpty(g.Bitmap.ToArray());
            Assert.Equal((int)g.Width + 6, g.BitmapWidth);
            Assert.Equal((int)g.Height + 6, g.BitmapHeight);
            Assert.Equal(g.BitmapWidth * g.BitmapHeight, g.Bitmap.Length);
        }
        var full = Environment.GetEnvironmentVariable("MOSAICA_TEXT_EXPERIMENT_FULL") == "1";
        Save(full ? "metrics-full.json" : "metrics.json", new { range.FontstackName, paddingX = 3, paddingY = 3,
            profile = new { baseSize = 24, radius = 8, cutoff = .75, gamma = .105 },
            glyphs = letters.Select(g => new { g.Id, g.Width, g.Height, g.Left, g.Top, g.Advance,
                g.BitmapWidth, g.BitmapHeight, bytes = g.Bitmap.Length,
                sha = Convert.ToHexString(SHA256.HashData(g.Bitmap.Span)) }) });
        foreach (var count in full ? new[] { 1, 100, 500 } : new[] { 1 })
        {
            var word = full ? "Tokyo" : "T";
            var color = StyleCompiler.Compile("""{"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[{"id":"l","type":"line","source":"s","source-layer":"r","paint":{"line-color":"#000000"}}]}""").Layers[0].Line!.Color;
            var placements = Enumerable.Range(0, count).Select(i =>
            {
                double x = 0;
                var commands = word.Select(c =>
                {
                    var g = range.Glyphs[(uint)c];
                    var command = new LabelGlyphDrawCommand(c, g.Bitmap, g.BitmapWidth, g.BitmapHeight,
                        g.Width, g.Height, g.Left, g.Top, g.Advance, x, 0, 0);
                    x += g.Advance;
                    return command;
                }).ToArray();
                return new LabelPlacementResult("fixed-" + i, new ScreenPoint(20 + i % 20 * 48, 40 + i / 20 * 28),
                    24, 0, color, color, 1, 0, 0, commands);
            }).ToArray();
            var rectangles = placements.SelectMany(p => p.Glyphs.Select(g =>
            {
                var r = SkiaTileRenderer.ComputeGlyphDestination(g, 1, 3, 3);
                return new SKRect(r.Left + (float)p.ScreenPosition.X, r.Top + (float)p.ScreenPosition.Y,
                    r.Right + (float)p.ScreenPosition.X, r.Bottom + (float)p.ScreenPosition.Y);
            })).ToArray();
            Assert.All(rectangles, r => Assert.True(r.Left >= 0 && r.Top >= 0 && r.Right <= 1024 && r.Bottom <= 768));
            using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(placements, Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
            var viewport = SkiaTestFixtures.Viewport(new SizeD(1024, 768));
            var renderer = new SkiaTileRenderer();
            var rows = new List<object>();
            foreach (var draw in new[] { false, true })
            for (var iteration = 0; iteration < (full ? 14 : 1); iteration++)
            {
                var total = Stopwatch.StartNew();
                var segment = Stopwatch.StartNew();
                var surface = SkiaRenderSurface.CreateOwned(new SizeD(1024, 768), 1);
                var createMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                surface.OwnedSurface!.Canvas.Clear(new SKColor(240, 240, 240));
                var clearMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                var frame = renderer.BeginFrame(surface, viewport);
                var beginMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                if (draw) renderer.DrawLabels(frame, plan);
                var drawMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                frame.Dispose();
                var endMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                var image = surface.OwnedSurface.Snapshot();
                var snapshotMs = segment.Elapsed.TotalMilliseconds;
                segment.Restart();
                surface.Dispose();
                var surfaceDisposeMs = segment.Elapsed.TotalMilliseconds;
                var totalMs = total.Elapsed.TotalMilliseconds;
                // PNG/readback are outside timing; retained snapshot has independent lifetime.
                if (iteration == 0)
                {
                    using var bitmap = SKBitmap.FromImage(image);
                    var changed = 0;
                    for (var y = 0; y < bitmap.Height; y++)
                    for (var x = 0; x < bitmap.Width; x++)
                        if (bitmap.GetPixel(x, y) != new SKColor(240, 240, 240)) changed++;
                    if (draw)
                    {
                        Assert.True(changed > 0);
                        foreach (var r in rectangles)
                        {
                            var ink = false;
                            for (var y = (int)r.Top; y < Math.Ceiling(r.Bottom); y++)
                            for (var x = (int)r.Left; x < Math.Ceiling(r.Right); x++)
                                ink |= bitmap.GetPixel(x, y) != new SKColor(240, 240, 240);
                            Assert.True(ink);
                        }
                    }
                    else Assert.Equal(0, changed);
                    using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                    using var file = new FileStream(Path.Combine(directory, $"{word}-{count}-{draw}.png"), FileMode.CreateNew);
                    png.SaveTo(file);
                    rows.Add(new { kind = "pixels", draw, changed });
                }
                segment.Restart();
                image.Dispose();
                var snapshotDisposeMs = segment.Elapsed.TotalMilliseconds;
                rows.Add(new { draw, iteration, phase = iteration == 0 ? "cold" : iteration <= 3 ? "warmup" : "warm",
                    createMs, clearMs, beginMs, drawMs, endMs, snapshotMs, surfaceDisposeMs, snapshotDisposeMs,
                    totalMs = totalMs + snapshotDisposeMs });
            }
            Save($"{word}-{count}-raw.json", new { word, labels = count, submittedGlyphs = count * word.Length,
                bitmapBearing = count * word.Length, inViewport = count * word.Length, width = 1024, height = 768, rows });
        }
        void Save(string name, object value)
        {
            using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
            JsonSerializer.Serialize(file, value, new JsonSerializerOptions { WriteIndented = true });
        }
    }
}
