using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

[CollectionDefinition("SharedHookSerial", DisableParallelization = true)]
public sealed class SharedHookSerialCollection;

// CPU presentation proof and explicitly filtered micro-measurement. No GPU or production-path switch.
[Collection("SharedHookSerial")]
public sealed class CpuSkiaAbPresentationTests(ITestOutputHelper output)
{
    [ExistingAbGlyphFact]
    public void OneAndOneThousandGlyphZoomKeepsEveryExpectedCellPopulated()
        => DenseGlyphZoom(measure: false);

    [ExistingAbGlyphFact]
    public void MeasureOneAndOneThousandGlyphZoomPresentation()
        => DenseGlyphZoom(measure: true);

    [ExistingAbGlyphFact]
    public void MeasureGlyphCountScalingThroughTenThousand()
        => DenseGlyphZoom(measure: true, tenThousand: true);

    private void DenseGlyphZoom(bool measure, bool tenThousand = false)
    {
        var width = tenThousand ? 4000 : 1600;
        var height = tenThousand ? 3600 : 900;
        var columns = tenThousand ? 100 : 40;
        var cx = width / 2d; var cy = height / 2d;
        var run = Environment.GetEnvironmentVariable("MOSAICA_AB_RUN");
        if (measure) Assert.Contains(run, new[] { "1", "2", "3" });
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap, glyph.BitmapWidth,
            glyph.BitmapHeight, glyph.Width, glyph.Height, glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent","paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var renderer = new SkiaTileRenderer();
        var views = (tenThousand ? new[] { 2d, 1.75 } : new[] { 2d, 1.875, 1.75, 1.875, 2d }).Select(z => new ViewportSnapshot(
            new CameraState(WorldAtPixel(2048, 2048), z, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(width, height), 1))).ToArray();
        var measuredIndices = tenThousand ? new[] { 1 } : Enumerable.Range(0, 5).ToArray();
        int[] counts = tenThousand ? run switch
        {
            "1" => [0, 100, 1000, 2500, 5000, 7500, 10000],
            "2" => [10000, 7500, 5000, 2500, 1000, 100, 0],
            _ => [2500, 0, 7500, 100, 5000, 1000, 10000],
        } : measure && run == "2" ? [1000, 1] : [1, 1000];
        var oldResources = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var oldLookup = SkiaTileRenderer.SdfLookupForTesting;
        var oldProfile = SkiaTileRenderer.SdfProfileForTesting;
        var resources = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        try
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resources.Add;
            SkiaTileRenderer.SdfLookupForTesting = null;
            SkiaTileRenderer.SdfProfileForTesting = null; // Same default profile in validation and timing.
            foreach (var count in counts)
            {
                var anchors = Enumerable.Range(0, count)
                    .Select(i => new ScreenPoint(96 + 34 * (i % columns), 48 + 32 * (i / columns))).ToArray();
                var scales = views.Select(v => Math.Pow(2, v.Camera.Zoom - 2)).ToArray();
                var projected = views.Select((view, index) => anchors.Select(p =>
                {
                    var expected = new ScreenPoint(cx + (p.X - cx) * scales[index],
                        cy + (p.Y - cy) * scales[index]);
                    var actual = new ScreenProjector(view).Project(new RenderInputPoint.World(
                        WorldAtPixel(2048 + p.X - cx, 2048 + p.Y - cy)));
                    Assert.InRange(Math.Abs(expected.X - actual.X), 0, .000001);
                    Assert.InRange(Math.Abs(expected.Y - actual.Y), 0, .000001);
                    return expected;
                }).ToArray()).ToArray();
                var plans = projected.Select(points => new ResolvedLabelFramePlan<SkiaPreparedTile>(
                    points.Select(p => new LabelPlacementResult("fixed", p, 18, 0, color, color, 1, 0, 0, commands)).ToArray(),
                    Array.Empty<LeaseDrawPin<SkiaPreparedTile>>())).ToArray();
                try
                {
                    // Validate all integer cells before drawing; shared grid boundaries are computed once algebraically.
                    var aCells = scales.Select((s, i) => Cells(s, projected[i], true)).ToArray();
                    var bCells = scales.Select((s, i) => Cells(s, projected[i], false)).ToArray();
                    var builds = 0;
                    resources.Clear();
                    var buildStart = Stopwatch.GetTimestamp();
                    using var text = count == 0 ? null : Render(SKColors.Transparent, canvas => DrawLabels(canvas, 0));
                    var buildTicks = count == 0 ? 0 : Stopwatch.GetTimestamp() - buildStart;
                    builds = count == 0 ? 0 : 1;
                    if (count != 0) Assert.Equal((long)count, Assert.Single(resources).GlyphDrawSubmitCount);
                    else Assert.Empty(resources);
                    var identity = text;
                    SKColor[]? initialA = null, initialB = null;
                    Validate();
                    if (measure)
                    {
                        var aTimes = Enumerable.Range(0, views.Length).Select(_ => new long[100]).ToArray();
                        var bTimes = Enumerable.Range(0, views.Length).Select(_ => new long[100]).ToArray();
                        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = null;
                        try
                        {
                            for (var cycle = 0; cycle < (tenThousand ? 20 : 50); cycle++) Cycle(cycle, false);
                            for (var cycle = 0; cycle < 100; cycle++) Cycle(cycle, true);
                        }
                        finally { SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resources.Add; }
                        Validate();
                        output.WriteLine(FormattableString.Invariant($"zoom run={run} N={count} A_build_ms={Ms(buildTicks):F6} retained_pixel_bytes={(count == 0 ? 0 : (long)width * height * 4)} warm_per_index={(tenThousand ? 20 : 50)} samples_per_index=100"));
                        foreach (var i in measuredIndices)
                        {
                            Report("A", i, aTimes[i]); Report("B", i, bTimes[i]);
                        }
                        output.WriteLine(FormattableString.Invariant($"zoom run={run} N={count} all{measuredIndices.Length * 100}_samples_total_A_ms={Ms(aTimes.Sum(t => t.Sum())):F6} all{measuredIndices.Length * 100}_samples_total_B_ms={Ms(bTimes.Sum(t => t.Sum())):F6}"));

                        void Cycle(int cycle, bool sample)
                        {
                            foreach (var i in measuredIndices)
                            {
                                if (cycle % 2 == 0) { Timed(true, i); Timed(false, i); }
                                else { Timed(false, i); Timed(true, i); }
                            }
                            void Timed(bool a, int index)
                            {
                                var start = Stopwatch.GetTimestamp();
                                using var image = Frame(a, index);
                                var ticks = Stopwatch.GetTimestamp() - start;
                                if (sample) (a ? aTimes : bTimes)[index][cycle] = ticks;
                            }
                        }
                        void Report(string path, int index, long[] times)
                        {
                            var sorted = times.OrderBy(t => t).ToArray();
                            output.WriteLine(FormattableString.Invariant($"zoom run={run} N={count} index={index} z={views[index].Camera.Zoom} path={path} median_ms={(Ms(sorted[49]) + Ms(sorted[50])) / 2:F6} p95_ms={Ms(sorted[94]):F6} max_ms={Ms(sorted[^1]):F6} total_ms={Ms(times.Sum()):F6}"));
                        }
                    }

                    SKImage Frame(bool a, int index) => Render(SKColors.White, canvas =>
                    {
                        if (count == 0) return;
                        if (!a) { DrawLabels(canvas, index); return; }
                        var save = canvas.Save();
                        try
                        {
                            canvas.Translate((float)cx, (float)cy); canvas.Scale((float)scales[index]); canvas.Translate((float)-cx, (float)-cy);
                            canvas.DrawImage(text!, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                        }
                        finally { canvas.RestoreToCount(save); }
                    });

                    void Validate()
                    {
                    for (var i = 0; i < views.Length; i++)
                    {
                        var s = scales[i];
                        Assert.Equal(count, plans[i].Placements.Count);
                        using var a = Frame(true, i);
                        resources.Clear();
                        using var b = Frame(false, i);
                        if (count != 0) Assert.Equal((long)count, Assert.Single(resources).GlyphDrawSubmitCount);
                        else
                        {
                            Assert.Empty(resources);
                            AssertWhite(a); AssertWhite(b);
                        }
                        Assert.Null(Inspect(a, aCells[i])); Assert.Null(Inspect(b, bCells[i]));
                        if (!tenThousand) { initialA ??= Pixels(a); initialB ??= Pixels(b); }
                        if (!tenThousand && i == views.Length - 1)
                        {
                            Assert.True(initialA.SequenceEqual(Pixels(a)));
                            Assert.True(initialB.SequenceEqual(Pixels(b)));
                        }
                        if (count == 1 || (tenThousand && count == 100))
                        {
                            using var empty = Render(SKColors.White, _ => { });
                            using var shiftedA = Render(SKColors.White, c => c.DrawImage(a, 64, 0));
                            using var shiftedB = Render(SKColors.White, c => c.DrawImage(b, 64, 0));
                            Assert.NotNull(Inspect(empty, aCells[i])); Assert.NotNull(Inspect(empty, bCells[i]));
                            Assert.NotNull(Inspect(shiftedA, aCells[i])); Assert.NotNull(Inspect(shiftedB, bCells[i]));
                            if (s != 1)
                            {
                                using var stale = Render(SKColors.White, c => c.DrawImage(text!, 0, 0));
                                Assert.NotNull(Inspect(stale, aCells[i])); Assert.NotNull(Inspect(stale, bCells[i]));
                            }
                        }
                        Assert.Same(identity, text); Assert.Equal(count == 0 ? 0 : 1, builds); Assert.Equal(1, fontReads);
                        output.WriteLine($"zoom-cell proof N={count} zoom={views[i].Camera.Zoom} cells={aCells[i].Length}/{bCells[i].Length} submit={count} imageBuilds={builds}; A scaled / B 18px; gates passed");
                    }
                    }
                }
                finally { foreach (var plan in plans) plan.Dispose(); }

                void DrawLabels(SKCanvas canvas, int index)
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas, views[index].Metrics.PhysicalSize, new(0, 0));
                    using var frame = renderer.BeginFrame(surface, views[index]);
                    renderer.DrawLabels(frame, plans[index]);
                }
            }
        }
        finally
        {
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = oldResources;
            SkiaTileRenderer.SdfLookupForTesting = oldLookup;
            SkiaTileRenderer.SdfProfileForTesting = oldProfile;
        }

        static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;

        (int L, int T, int R, int B, int MinX, int MinY, int MaxX, int MaxY)[] Cells(
            double s, ScreenPoint[] points, bool scaled)
        {
            var result = new (int L, int T, int R, int B, int MinX, int MinY, int MaxX, int MaxY)[points.Length];
            if (points.Length == 0) return result;
            var offsetX = scaled ? 8.5 * s : 8.5;
            var offsetY = scaled ? 14 * s : 14;
            var centerX = points[0].X + offsetX; var centerY = points[0].Y + offsetY;
            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i]; var col = i % columns; var row = i / columns;
                var cell = (
                    L: (int)Math.Ceiling(centerX + (col - .5) * 34 * s),
                    T: (int)Math.Ceiling(centerY + (row - .5) * 32 * s),
                    R: (int)Math.Ceiling(centerX + (col + .5) * 34 * s),
                    B: (int)Math.Ceiling(centerY + (row + .5) * 32 * s),
                    MinX: (int)Math.Floor(p.X - 2),
                    MinY: (int)Math.Floor(p.Y + (scaled ? 6 * s - 2 : 4)),
                    MaxX: (int)Math.Ceiling(p.X + (scaled ? 17 * s + 2 : 20)),
                    MaxY: (int)Math.Ceiling(p.Y + (scaled ? 22 * s + 2 : 25)));
                Assert.InRange(cell.L, 0, width - 1); Assert.InRange(cell.R, cell.L + 1, width);
                Assert.InRange(cell.T, 0, height - 1); Assert.InRange(cell.B, cell.T + 1, height);
                Assert.InRange(cell.MinX, cell.L + 1, cell.R - 2);
                Assert.InRange(cell.MaxX, cell.MinX, cell.R - 2);
                Assert.InRange(cell.MinY, cell.T + 1, cell.B - 2);
                Assert.InRange(cell.MaxY, cell.MinY, cell.B - 2);
                if (col > 0) Assert.Equal(result[i - 1].R, cell.L);
                if (row > 0) Assert.Equal(result[i - columns].B, cell.T);
                result[i] = cell;
            }
            return result;
        }
        static string? Inspect(SKImage image,
            (int L, int T, int R, int B, int MinX, int MinY, int MaxX, int MaxY)[] cells)
        {
            using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
            for (var i = 0; i < cells.Length; i++)
            {
                var c = cells[i]; var dark = false;
                for (var y = c.T; y < c.B; y++) for (var x = c.L; x < c.R; x++)
                {
                    var pixel = pixels.GetPixelColor(x, y);
                    if (pixel == SKColors.White) continue;
                    if (x == c.L || x == c.R - 1 || y == c.T || y == c.B - 1)
                        return $"cell {i}: ink touches boundary at {x},{y}";
                    if (x < c.MinX || x > c.MaxX || y < c.MinY || y > c.MaxY)
                        return $"cell {i}: ink outside fixed rectangle at {x},{y}";
                    dark |= pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200;
                }
                if (!dark) return $"cell {i}: no dark ink";
            }
            return null;
        }
        static void AssertWhite(SKImage image)
        {
            using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
            for (var y = 0; y < image.Height; y++) for (var x = 0; x < image.Width; x++)
                Assert.Equal(SKColors.White, pixels.GetPixelColor(x, y));
        }
        SKImage Render(SKColor background, Action<SKCanvas> draw)
        {
            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("CPU surface creation failed.");
            surface.Canvas.Clear(background); draw(surface.Canvas); surface.Canvas.Flush();
            return surface.Snapshot();
        }
        static SKColor[] Pixels(SKImage image)
        {
            using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
            var result = new SKColor[image.Width * image.Height];
            for (var y = 0; y < image.Height; y++) for (var x = 0; x < image.Width; x++)
                result[y * image.Width + x] = pixels.GetPixelColor(x, y);
            return result;
        }
    }

    [ExistingAbGlyphFact]
    public void ProductionLabelEntrypointsShareOnlyWithinEachCall()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var glyph = new GlyphPbfDecoder().Decode(File.ReadAllBytes(Path.Combine(directory,
            "noto-sans-regular-21248-21503.pbf")), "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent","paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var renderer = new SkiaTileRenderer();
        var view = new ViewportSnapshot(new CameraState(WorldAtPixel(2240, 1760), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1600, 640), 1));
        var oldLookup = SkiaTileRenderer.SdfLookupForTesting;
        var oldResources = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var lookups = new List<SkiaSdfLookupSnapshot>();
        var resources = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        try
        {
            SkiaTileRenderer.SdfLookupForTesting = lookups.Add;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resources.Add;
            using var plan = Plan(Enumerable.Range(0, 1000).Select(i => Make(
                new ScreenPoint(96 + 34 * (i % 40), 8 + 24 * (i / 40)))));
            using var reference = Draw(plan, 0);
            Assert.Equal(1000, lookups.Count);
            var expected = Pixels(reference);
            foreach (var mode in new[] { 1, 2 }) for (var call = 0; call < 2; call++)
            {
                lookups.Clear(); resources.Clear();
                using var image = Draw(plan, mode);
                Assert.Single(lookups);
                Assert.Equal(1000L, Assert.Single(resources).GlyphDrawSubmitCount);
                Assert.True(expected.SequenceEqual(Pixels(image)));
                using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
                foreach (var placement in plan.Placements)
                {
                    var dark = false;
                    for (var y = 0; y < 24; y++) for (var x = 0; x < 32; x++)
                    {
                        var c = pixels.GetPixelColor((int)placement.ScreenPosition.X - 8 + x,
                            (int)placement.ScreenPosition.Y + y);
                        if (c == SKColors.White) continue;
                        Assert.InRange(x, 1, 30); Assert.InRange(y, 1, 22);
                        dark |= c.Red < 200 && c.Green < 200 && c.Blue < 200;
                    }
                    Assert.True(dark);
                }
            }
            using var mixed = Plan([Make(), Make(size: 20)]);
            using var mixedReference = Draw(mixed, 0);
            foreach (var mode in new[] { 1, 2 })
            {
                lookups.Clear();
                using var image = Draw(mixed, mode);
                Assert.Equal(2, lookups.Count);
                Assert.True(Pixels(mixedReference).SequenceEqual(Pixels(image)));
            }
            foreach (var invalid in new[] { Make(new ScreenPoint(double.NaN, 8)), Make(rotation: double.MaxValue),
                Make(glyphs: [new LabelGlyphDrawCommand(0x5343, glyph.Bitmap, glyph.BitmapWidth + 1,
                    glyph.BitmapHeight, glyph.Width, glyph.Height, glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0)]) })
            {
                using var bad = Plan([Make(), invalid]);
                var baseline = Record.Exception(() => { using var image = Draw(bad, 0); });
                Assert.NotNull(baseline);
                foreach (var mode in new[] { 1, 2 })
                {
                    var error = Record.Exception(() => { using var image = Draw(bad, mode); });
                    Assert.NotNull(error);
                    Assert.Equal(baseline.GetType(), error.GetType()); Assert.Equal(baseline.Message, error.Message);
                }
            }
        }
        finally
        {
            SkiaTileRenderer.SdfLookupForTesting = oldLookup;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = oldResources;
        }
        LabelPlacementResult Make(ScreenPoint? point = null, double size = 18, double rotation = 0,
            IReadOnlyList<LabelGlyphDrawCommand>? glyphs = null) => new("fixed", point ?? new ScreenPoint(96, 8),
                size, rotation, color, color, 1, 0, 0, glyphs ?? commands);
        ResolvedLabelFramePlan<SkiaPreparedTile> Plan(IEnumerable<LabelPlacementResult> placements) =>
            new(placements.ToArray(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        SKImage Draw(ResolvedLabelFramePlan<SkiaPreparedTile> input, int mode)
        {
            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(1600, 640), 1);
            surface.Canvas.Clear(SKColors.White);
            using (var frame = renderer.BeginFrame(surface, view))
            {
                if (mode == 0) renderer.DrawLabelsWithLookupSharingForTesting(frame, input, false);
                else if (mode == 1) renderer.DrawLabels(frame, input);
                else renderer.DrawLabels(frame, input, null, null);
            }
            surface.Canvas.Flush(); return surface.OwnedSurface!.Snapshot();
        }
        static SKColor[] Pixels(SKImage image)
        {
            using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
            var result = new SKColor[image.Width * image.Height];
            for (var y = 0; y < image.Height; y++) for (var x = 0; x < image.Width; x++)
                result[y * image.Width + x] = pixels.GetPixelColor(x, y);
            return result;
        }
    }

    [ExistingAbGlyphFact]
    public void CompareLookupSharingInsideLabelDrawing()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var glyph = new GlyphPbfDecoder().Decode(File.ReadAllBytes(Path.Combine(directory,
            "noto-sans-regular-21248-21503.pbf")), "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var colors = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[
            {"id":"a","type":"line","source":"s","source-layer":"absent","paint":{"line-color":"#000000"}},
            {"id":"b","type":"line","source":"s","source-layer":"absent","paint":{"line-color":"#ff0000"}}]}
            """).Layers.Select(l => l.Line!.Color).ToArray();
        var renderer = new SkiaTileRenderer();
        var oldHook = SkiaTileRenderer.SdfLookupForTesting;
        var oldResources = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        var oldProfile = SkiaTileRenderer.SdfProfileForTesting;
        var lookupEvents = new List<SkiaSdfLookupSnapshot>();
        var resourceEvents = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var views = new[] { 0, 16, 64, 16, 0 }.Select(shift => View(shift, 1)).ToArray();
        try
        {
            SkiaTileRenderer.SdfProfileForTesting = null;
            SkiaTileRenderer.SdfLookupForTesting = lookupEvents.Add;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resourceEvents.Add;
            foreach (var count in new[] { 1, 1000 })
            {
                var plans = new[] { 0, 16, 64, 16, 0 }.Select(shift => Plan(Enumerable.Range(0, count)
                    .Select(i => Make(new ScreenPoint(96 + 34 * (i % 40) - shift, 8 + 24 * (i / 40)))))).ToArray();
                try
                {
                    for (var i = 0; i < 5; i++)
                    {
                        lookupEvents.Clear(); resourceEvents.Clear();
                        using var reference = Draw(plans[i], views[i], false);
                        Assert.Equal(count, lookupEvents.Count);
                        Assert.Equal((long)count, Assert.Single(resourceEvents).GlyphDrawSubmitCount);
                        lookupEvents.Clear(); resourceEvents.Clear();
                        using var shared = Draw(plans[i], views[i], true);
                        Assert.Single(lookupEvents);
                        Assert.Equal((long)count, Assert.Single(resourceEvents).GlyphDrawSubmitCount);
                        Assert.True(Pixels(reference).SequenceEqual(Pixels(shared)));
                        using var pixels = shared.PeekPixels();
                        Assert.NotNull(pixels);
                        foreach (var placement in plans[i].Placements)
                        {
                            var dark = false;
                            for (var y = 0; y < 24; y++) for (var x = 0; x < 32; x++)
                            {
                                var c = pixels.GetPixelColor((int)placement.ScreenPosition.X - 8 + x,
                                    (int)placement.ScreenPosition.Y + y);
                                if (c == SKColors.White) continue;
                                Assert.InRange(x, 1, 30); Assert.InRange(y, 1, 22);
                                dark |= c.Red < 200 && c.Green < 200 && c.Blue < 200;
                            }
                            Assert.True(dark);
                        }
                    }
                    lookupEvents.Clear(); resourceEvents.Clear();
                    using (var again = Draw(plans[0], views[0], true)) Assert.Single(lookupEvents);
                    if (count == 1000)
                    {
                        SkiaTileRenderer.SdfLookupForTesting = null;
                        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = null;
                        var oldTimes = new long[100]; var sharedTimes = new long[100];
                        for (var cycle = 0; cycle < 10; cycle++) Cycle(cycle, false);
                        for (var cycle = 0; cycle < 20; cycle++) Cycle(cycle, true);
                        Report("unshared", oldTimes); Report("call-shared", sharedTimes);
                        SkiaTileRenderer.SdfLookupForTesting = lookupEvents.Add;
                        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resourceEvents.Add;
                        void Cycle(int cycle, bool measure)
                        {
                            for (var i = 0; i < 5; i++)
                            {
                                if (cycle % 2 == 0) { Run(false, i); Run(true, i); }
                                else { Run(true, i); Run(false, i); }
                            }
                            void Run(bool share, int index)
                            {
                                var tick = Stopwatch.GetTimestamp();
                                using var image = Draw(plans[index], views[index], share);
                                var elapsed = Stopwatch.GetTimestamp() - tick;
                                if (measure) (share ? sharedTimes : oldTimes)[cycle * 5 + index] = elapsed;
                            }
                        }
                    }
                }
                finally { foreach (var plan in plans) plan.Dispose(); }
            }

            // Fields that vary per placement are tested within one call.
            foreach (var variant in new[] {
                Make(size: 19), Make(fill: colors[1]), Make(halo: colors[1]),
                Make(opacity: .5), Make(haloWidth: 1), Make(haloBlur: 1) })
            {
                using var plan = Plan([Make(), variant]);
                lookupEvents.Clear();
                using var reference = Draw(plan, views[0], false);
                lookupEvents.Clear();
                using var shared = Draw(plan, views[0], true);
                Assert.Equal(2, lookupEvents.Count);
                Assert.True(Pixels(reference).SequenceEqual(Pixels(shared)));
            }
            // DPI/profile are call-wide: output equivalence and fresh values, not key-field proof.
            using var singlePlan = Plan([Make()]);
            var baseLookup = LookupAt(1, SkiaSdfTextProfile.Default);
            var dpiLookup = LookupAt(2, SkiaSdfTextProfile.Default);
            Assert.NotEqual(baseLookup.PhysicalScale, dpiLookup.PhysicalScale);
            var profileLookup = LookupAt(1, new SkiaSdfTextProfile(24, 8, .70, .105));
            Assert.NotEqual(baseLookup.FillCenter, profileLookup.FillCenter);
            var restored = LookupAt(1, SkiaSdfTextProfile.Default);
            Assert.True(baseLookup.FillLookup.SequenceEqual(restored.FillLookup));

            foreach (var invalid in new[] {
                Make(new ScreenPoint(double.NaN, 8)), Make(rotation: double.MaxValue), Make(opacity: 2),
                Make(glyphs: [new LabelGlyphDrawCommand(0x5343, glyph.Bitmap, glyph.BitmapWidth + 1,
                    glyph.BitmapHeight, glyph.Width, glyph.Height, glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0)]) })
            {
                using var plan = Plan([Make(), invalid]);
                var a = Record.Exception(() => { using var image = Draw(plan, views[0], false); });
                var b = Record.Exception(() => { using var image = Draw(plan, views[0], true); });
                Assert.NotNull(a); Assert.NotNull(b);
                Assert.Equal(a.GetType(), b.GetType()); Assert.Equal(a.Message, b.Message);
            }
            output.WriteLine("correctness: 1/1000 x5 cameras pixel-equal; lookup1000/1; next call1; six per-placement key contrasts; DPI/profile cross-call contrasts; invalid-input exceptions matched");

            SkiaSdfLookupSnapshot LookupAt(double dpi, SkiaSdfTextProfile profile)
            {
                SkiaTileRenderer.SdfProfileForTesting = profile;
                lookupEvents.Clear();
                using var a = Draw(singlePlan, View(0, dpi), false);
                lookupEvents.Clear();
                using var b = Draw(singlePlan, View(0, dpi), true);
                var snapshot = Assert.Single(lookupEvents);
                Assert.True(Pixels(a).SequenceEqual(Pixels(b)));
                return snapshot;
            }
        }
        finally
        {
            SkiaTileRenderer.SdfLookupForTesting = oldHook;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = oldResources;
            SkiaTileRenderer.SdfProfileForTesting = oldProfile;
        }

        ViewportSnapshot View(int shift, double dpi) => new(new CameraState(WorldAtPixel(2240 + shift, 1760),
            2, 0, Insets.Zero), new ViewportMetrics(new SizeD(1600, 640), dpi));
        LabelPlacementResult Make(ScreenPoint? position = null, double size = 18, StyleColor? fill = null,
            StyleColor? halo = null, double opacity = 1, double haloWidth = 0, double haloBlur = 0,
            double rotation = 0, IReadOnlyList<LabelGlyphDrawCommand>? glyphs = null) =>
            new("fixed", position ?? new ScreenPoint(96, 8), size, rotation, fill ?? colors[0], halo ?? colors[0],
                opacity, haloWidth, haloBlur, glyphs ?? commands);
        ResolvedLabelFramePlan<SkiaPreparedTile> Plan(IEnumerable<LabelPlacementResult> placements) =>
            new(placements.ToArray(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        SKImage Draw(ResolvedLabelFramePlan<SkiaPreparedTile> plan, ViewportSnapshot view, bool share)
        {
            using var surface = SkiaRenderSurface.CreateOwned(view.Metrics.LogicalSize, view.Metrics.DeviceScale);
            surface.Canvas.Clear(SKColors.White);
            using (var frame = renderer.BeginFrame(surface, view)) renderer.DrawLabelsWithLookupSharingForTesting(frame, plan, share);
            surface.Canvas.Flush(); return surface.OwnedSurface!.Snapshot();
        }
        static SKColor[] Pixels(SKImage image)
        {
            using var pixels = image.PeekPixels(); Assert.NotNull(pixels);
            var result = new SKColor[image.Width * image.Height];
            for (var y = 0; y < image.Height; y++) for (var x = 0; x < image.Width; x++)
                result[y * image.Width + x] = pixels.GetPixelColor(x, y);
            return result;
        }
        void Report(string mode, long[] times)
        {
            var sorted = times.OrderBy(t => t).ToArray();
            double Ms(long t) => t * 1000d / Stopwatch.Frequency;
            output.WriteLine(FormattableString.Invariant($"B lookup_mode={mode} samples=100 warm=50 median_ms={(Ms(sorted[49])+Ms(sorted[50]))/2:F6} p95_ms={Ms(sorted[94]):F6} max_ms={Ms(sorted[^1]):F6} total_ms={Ms(times.Sum()):F6}"));
        }
    }

    [Fact]
    public void MeasureRepeatedLookupBuildVersusSharedSnapshot()
    {
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent","paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var repeated = new SkiaSdfLookupSnapshot[1000];
        var shared = new SkiaSdfLookupSnapshot[1000];
        var previous = SkiaTileRenderer.SdfLookupForTesting;
        long observed = 0;
        try
        {
            SkiaTileRenderer.SdfLookupForTesting = _ => observed++;
            var expected = Batch(false);
            Assert.Equal(1000L, observed);
            observed = 0;
            Assert.Equal(expected, Batch(true));
            Assert.Equal(1L, observed);
            Assert.True(expected > 0);
            Validate();
            SkiaTileRenderer.SdfLookupForTesting = null;
            var repeatTimes = new long[100]; var shareTimes = new long[100];
            var repeatChecks = new long[100]; var shareChecks = new long[100];
            var repeatCalls = 0; var shareCalls = 0;
            for (var i = 0; i < 50; i++) Pair(i, false);
            Assert.Equal(50, repeatCalls); Assert.Equal(50, shareCalls);
            for (var i = 0; i < 100; i++) Pair(i, true);
            Assert.Equal(150, repeatCalls); Assert.Equal(150, shareCalls);
            Assert.All(repeatChecks, c => Assert.Equal(expected, c));
            Assert.All(shareChecks, c => Assert.Equal(expected, c));
            Validate();
            Report("repeat1000", repeatTimes); Report("build1-share1000", shareTimes);
            output.WriteLine($"warm_batches=50 samples=100 placements_per_batch=1000 checksum={expected}; generation+stores+consumer, not full rendering");

            void Pair(int index, bool measure)
            {
                if (index % 2 == 0) { Run(false); Run(true); }
                else { Run(true); Run(false); }
                void Run(bool reuse)
                {
                    var tick = Stopwatch.GetTimestamp();
                    var checksum = Batch(reuse);
                    var elapsed = Stopwatch.GetTimestamp() - tick;
                    if (reuse) shareCalls++; else repeatCalls++;
                    if (!measure) return;
                    (reuse ? shareTimes : repeatTimes)[index] = elapsed;
                    (reuse ? shareChecks : repeatChecks)[index] = checksum;
                }
            }
        }
        finally { SkiaTileRenderer.SdfLookupForTesting = previous; }

        long Batch(bool reuse)
        {
            var items = reuse ? shared : repeated;
            SkiaSdfLookupSnapshot? single = reuse ? Build() : null;
            for (var i = 0; i < items.Length; i++) items[i] = reuse ? single! : Build();
            long checksum = 0;
            foreach (var item in items) checksum += item.FillLookup.Count + item.FillLookup[192];
            return checksum;
        }
        SkiaSdfLookupSnapshot Build() => SkiaTileRenderer.BuildLookup(18, 1, color, color, 1, 0, 0, SkiaSdfTextProfile.Default);
        void Validate()
        {
            var baseline = repeated[0];
            Assert.Equal(256, baseline.FillLookup.Count);
            foreach (var item in repeated.Concat(shared))
            {
                Assert.Equal(baseline.FontScale, item.FontScale);
                Assert.Equal(baseline.PhysicalScale, item.PhysicalScale);
                Assert.Equal(baseline.FillCenter, item.FillCenter);
                Assert.Equal(baseline.FillGamma, item.FillGamma);
                Assert.Equal(baseline.FillCombinedAlpha, item.FillCombinedAlpha);
                Assert.Equal(baseline.HaloCombinedAlpha, item.HaloCombinedAlpha);
                Assert.Null(item.HaloCenter); Assert.Null(item.HaloGamma); Assert.Null(item.HaloLookup);
                Assert.True(baseline.FillLookup.SequenceEqual(item.FillLookup));
            }
            Assert.Equal(1000, repeated.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(shared, item => Assert.Same(shared[0], item));
        }
        void Report(string path, long[] ticks)
        {
            var sorted = ticks.OrderBy(t => t).ToArray();
            double Ms(long t) => t * 1000d / Stopwatch.Frequency;
            output.WriteLine(FormattableString.Invariant($"lookup path={path} median_ms={(Ms(sorted[49])+Ms(sorted[50]))/2:F6} p95_ms={Ms(sorted[94]):F6} max_ms={Ms(sorted[^1]):F6} total_ms={Ms(ticks.Sum()):F6}"));
        }
    }

    [ExistingAbGlyphFact]
    public void ObserveRepeatedLabelPreparationForOneAndOneThousandPlacements()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent",
             "paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var view = new ViewportSnapshot(new CameraState(WorldAtPixel(2240, 1760), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1600, 640), 1));
        var oldLookup = SkiaTileRenderer.SdfLookupForTesting;
        var oldAtlas = SkiaTileRenderer.GlyphAtlasSnapshotForTesting;
        var oldResources = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        try
        {
            foreach (var count in new[] { 1, 1000 })
            {
                var local = (from row in Enumerable.Range(0, 25) from col in Enumerable.Range(0, 40)
                             select new ScreenPoint(16 + 34 * col, 24 * row)).Take(count).ToArray();
                using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
                    local.Select((p, i) => new LabelPlacementResult($"千-{i}", new ScreenPoint(80 + p.X, 8 + p.Y),
                        18, 0, color, color, 1, 0, 0, commands)).ToArray(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
                var samePlan = plan;
                var lookups = new List<SkiaSdfLookupSnapshot>();
                var atlases = new List<SkiaGlyphAtlasSnapshot>();
                var resources = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
                SkiaTileRenderer.SdfLookupForTesting = lookups.Add;
                SkiaTileRenderer.GlyphAtlasSnapshotForTesting = atlases.Add;
                SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = resources.Add;
                for (var call = 1; call <= 2; call++)
                {
                    lookups.Clear(); atlases.Clear(); resources.Clear();
                    Assert.Same(samePlan, plan);
                    Assert.Equal(count, plan.Placements.Count);
                    using var surface = SkiaRenderSurface.CreateOwned(new SizeD(1600, 640), 1);
                    surface.Canvas.Clear(SKColors.White);
                    using (var frame = renderer.BeginFrame(surface, view)) renderer.DrawLabels(frame, plan);
                    surface.Canvas.Flush();
                    using var image = surface.OwnedSurface!.Snapshot();
                    using var pixels = image.PeekPixels();
                    Assert.NotNull(pixels);
                    foreach (var p in local)
                    {
                        var dark = false;
                        for (var y = 0; y < 24; y++)
                            for (var x = 0; x < 32; x++)
                            {
                                var pixel = pixels.GetPixelColor(80 + (int)p.X - 8 + x, 8 + (int)p.Y + y);
                                if (pixel == SKColors.White) continue;
                                Assert.InRange(x, 1, 30); Assert.InRange(y, 1, 22);
                                dark |= pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200;
                            }
                        Assert.True(dark);
                    }
                    var snapshot = Assert.Single(resources);
                    Assert.Equal((long)count, snapshot.GlyphDrawSubmitCount);
                    Assert.Equal(0L, snapshot.IconDrawSubmitCount);
                    output.WriteLine($"placements={count} call={call} lookup_notifications={lookups.Count} atlas_build_notifications={atlases.Count} "
                        + $"atlas_pages={atlases.Sum(a => a.PageCount)} atlas_allocated_pixels={atlases.Sum(a => a.AllocatedPixels)} "
                        + $"paint_request/create/reuse/dispose={snapshot.GlyphPaintRequestCount}/{snapshot.GlyphPaintCreateCount}/{snapshot.GlyphPaintReuseHitCount}/{snapshot.GlyphPaintDisposeCount} "
                        + $"filter_request/create/reuse/dispose={snapshot.GlyphFilterRequestCount}/{snapshot.GlyphFilterCreateCount}/{snapshot.GlyphFilterReuseHitCount}/{snapshot.GlyphFilterDisposeCount} "
                        + $"glyph_submits={snapshot.GlyphDrawSubmitCount}");
                }
            }
        }
        finally
        {
            SkiaTileRenderer.SdfLookupForTesting = oldLookup;
            SkiaTileRenderer.GlyphAtlasSnapshotForTesting = oldAtlas;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = oldResources;
        }
    }

    [ExistingAbGlyphFact]
    public void MeasureTextOnlyCpuAbScalingThroughOneThousandGlyphs()
    {
        var run = Environment.GetEnvironmentVariable("MOSAICA_AB_RUN");
        Assert.Contains(run, new[] { "1", "2", "3" });
        int[] order = run switch
        {
            "1" => [0, 1, 10, 100, 250, 500, 750, 1000],
            "2" => [1000, 750, 500, 250, 100, 10, 1, 0],
            _ => [250, 0, 750, 10, 500, 1, 1000, 100],
        };
        output.WriteLine($"text-only-1000 run={run} execution_order={string.Join(',', order)}");
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent",
             "paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var views = new[] { 640, 656, 704, 656, 640 }.Select(left => new ViewportSnapshot(
            new CameraState(WorldAtPixel(1440 + 800 + left - 640, 1440 + 320), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(1600, 640), 1))).ToArray();
        var shifts = new[] { 0, 16, 64, 16, 0 };
        foreach (var count in order)
        {
            var local = (from row in Enumerable.Range(0, 25) from col in Enumerable.Range(0, 40)
                         select new ScreenPoint(16 + 34 * col, 24 * row)).Take(count).ToArray();
            for (var a = 0; a < local.Length; a++)
            {
                Assert.InRange(local[a].X - 8, 0, 1440 - 32);
                Assert.InRange(local[a].Y, 0, 600 - 24);
                for (var b = a + 1; b < local.Length; b++)
                    Assert.True(Math.Abs(local[a].X - local[b].X) >= 32 || Math.Abs(local[a].Y - local[b].Y) >= 24);
            }
            var plans = views.Select((view, index) =>
            {
                foreach (var p in local)
                {
                    var actual = new ScreenProjector(view).Project(
                        new RenderInputPoint.World(WorldAtPixel(1440 + 80 + p.X, 1440 + 8 + p.Y)));
                    Assert.InRange(Math.Abs(actual.X - (80 + p.X - shifts[index])), 0, .000001);
                    Assert.InRange(Math.Abs(actual.Y - (8 + p.Y)), 0, .000001);
                }
                return Plan(new ScreenPoint(80 - shifts[index], 8));
            }).ToArray();
            try
            {
                var builds = 0;
                var start = Stopwatch.GetTimestamp();
                using var text = count == 0 ? null : Build();
                var buildTicks = count == 0 ? 0 : Stopwatch.GetTimestamp() - start;
                var identity = text;
                SKColor[]? firstA = null, firstB = null;
                var maxChanged = 0; var maxSupport = 0; var maxChannel = 0;
                var detailedObservation = false;
                Validate();
                var aTicks = new long[100]; var bTicks = new long[100];
                var aFrames = 0; var bFrames = 0;
                for (var cycle = 0; cycle < 10; cycle++) Cycle(cycle, false);
                Assert.Equal(50, aFrames); Assert.Equal(50, bFrames);
                for (var cycle = 0; cycle < 20; cycle++) Cycle(cycle, true);
                Assert.Equal(150, aFrames); Assert.Equal(150, bFrames);
                Validate();
                Assert.Same(identity, text);
                Assert.Equal(count == 0 ? 0 : 1, builds);
                Assert.Equal(1, fontReads);
                output.WriteLine(FormattableString.Invariant($"run={run} glyphs={count} A_build_ms={Milliseconds(buildTicks):F6} A_retained_pixel_bytes={(count == 0 ? 0 : 3456000)} warm_frames=50 samples=100 validation_frames=10 A_text_draws={(count == 0 ? 0 : 160)} B_label_passes={(count == 0 ? 0 : 160)}"));
                Report("A", aTicks); Report("B", bTicks);
                output.WriteLine($"run={run} glyphs={count} validation_max_changed={maxChanged} validation_max_support_changed={maxSupport} validation_max_RGBA={maxChannel}");

                void Cycle(int cycle, bool measure)
                {
                    for (var i = 0; i < 5; i++)
                    {
                        if (cycle % 2 == 0) { Draw(true, i); Draw(false, i); }
                        else { Draw(false, i); Draw(true, i); }
                    }
                    void Draw(bool a, int i)
                    {
                        var tick = Stopwatch.GetTimestamp();
                        using var image = Frame(a, i);
                        var elapsed = Stopwatch.GetTimestamp() - tick;
                        if (a) aFrames++; else bFrames++;
                        if (measure) (a ? aTicks : bTicks)[cycle * 5 + i] = elapsed;
                    }
                }

                SKImage Frame(bool a, int i) => RenderWide(canvas =>
                {
                    if (count == 0) return;
                    if (a) canvas.DrawImage(text!, 80 - shifts[i], 8);
                    else
                    {
                        using var surface = SkiaRenderSurface.Borrow(canvas, views[i].Metrics.PhysicalSize, new(0, 0));
                        using var frame = renderer.BeginFrame(surface, views[i]);
                        renderer.DrawLabels(frame, plans[i]);
                    }
                });

                void Validate()
                {
                    for (var i = 0; i < 5; i++)
                    {
                        Assert.Equal(count, plans[i].Placements.Count);
                        using var a = Frame(true, i); using var b = Frame(false, i);
                        var ar = Region(a, 80 - shifts[i]); var br = Region(b, 80 - shifts[i]);
                        firstA ??= ar; firstB ??= br;
                        Assert.True(firstA.SequenceEqual(ar));
                        var difference = ObserveWide(firstB, br, run!, count, i, shifts[i], false);
                        maxChanged = Math.Max(maxChanged, difference.Changed);
                        maxSupport = Math.Max(maxSupport, difference.Support);
                        maxChannel = Math.Max(maxChannel, difference.MaxChannel);
                        if (difference.Support != 0 && !detailedObservation)
                        {
                            ObserveWide(firstB, br, run!, count, i, shifts[i]);
                            detailedObservation = true;
                        }
                        if (count == 0)
                        {
                            Assert.All(ar, p => Assert.Equal(SKColors.White, p));
                            Assert.All(br, p => Assert.Equal(SKColors.White, p));
                        }
                        foreach (var p in local)
                        {
                            CheckCell(ar, p); CheckCell(br, p);
                            Assert.True(SimilarDarkBounds(CellPixels(firstB, p), CellPixels(br, p)));
                        }
                    }
                }

                SKImage Build()
                {
                    using var surface = SkiaRenderSurface.CreateOwned(new SizeD(1440, 600), 1);
                    surface.Canvas.Clear(SKColors.Transparent);
                    using (var frame = renderer.BeginFrame(surface, new ViewportSnapshot(views[0].Camera,
                        new ViewportMetrics(new SizeD(1440, 600), 1))))
                    using (var plan = Plan(new ScreenPoint(0, 0))) renderer.DrawLabels(frame, plan);
                    surface.Canvas.Flush(); builds++;
                    return surface.OwnedSurface!.Snapshot();
                }

                void Report(string path, long[] ticks)
                {
                    var sorted = ticks.OrderBy(t => t).ToArray();
                    output.WriteLine(FormattableString.Invariant($"run={run} glyphs={count} path={path} median_ms={(Milliseconds(sorted[49]) + Milliseconds(sorted[50])) / 2:F6} p95_ms={Milliseconds(sorted[94]):F6} max_ms={Milliseconds(sorted[^1]):F6} total_ms={Milliseconds(ticks.Sum()):F6}"));
                }
            }
            finally { foreach (var plan in plans) plan.Dispose(); }

            ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint origin) => new(
                local.Select((p, i) => new LabelPlacementResult($"千-{i}", new ScreenPoint(origin.X + p.X, origin.Y + p.Y),
                    18, 0, color, color, 1, 0, 0, commands)).ToArray(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        }

        static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
        static SKColor[] Region(SKImage image, int left)
        {
            using var pixels = image.PeekPixels();
            Assert.NotNull(pixels);
            var result = new SKColor[1440 * 600];
            for (var y = 0; y < 600; y++)
                for (var x = 0; x < 1440; x++) result[y * 1440 + x] = pixels.GetPixelColor(left + x, 8 + y);
            return result;
        }
        static void CheckCell(SKColor[] region, ScreenPoint p)
        {
            var dark = false;
            for (var y = 0; y < 24; y++)
                for (var x = 0; x < 32; x++)
                {
                    var pixel = region[((int)p.Y + y) * 1440 + (int)p.X - 8 + x];
                    if (pixel == SKColors.White) continue;
                    Assert.InRange(x, 1, 30); Assert.InRange(y, 1, 22);
                    dark |= pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200;
                }
            Assert.True(dark);
        }
        static SKColor[] CellPixels(SKColor[] region, ScreenPoint p)
        {
            var cell = new SKColor[32 * 24];
            for (var y = 0; y < 24; y++)
                for (var x = 0; x < 32; x++) cell[y * 32 + x] = region[((int)p.Y + y) * 1440 + (int)p.X - 8 + x];
            return cell;
        }

        static SKImage RenderWide(Action<SKCanvas> draw)
        {
            using var surface = SKSurface.Create(new SKImageInfo(1600, 640, SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("CPU surface creation failed.");
            surface.Canvas.Clear(SKColors.White);
            draw(surface.Canvas);
            surface.Canvas.Flush();
            return surface.Snapshot();
        }
        (int Changed, int Support, int MaxChannel) ObserveWide(SKColor[] a, SKColor[] b,
            string number, int n, int camera, int shift, bool details = true)
        {
            Assert.Equal(1440 * 600, a.Length); Assert.Equal(a.Length, b.Length);
            var changed = 0; var support = 0; var max = 0;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] == b[i]) continue;
                changed++;
                if ((a[i] != SKColors.White) != (b[i] != SKColors.White)) support++;
                max = Math.Max(max, new[] { Math.Abs(a[i].Red - b[i].Red), Math.Abs(a[i].Green - b[i].Green),
                    Math.Abs(a[i].Blue - b[i].Blue), Math.Abs(a[i].Alpha - b[i].Alpha) }.Max());
            }
            if (details) output.WriteLine($"wide observation run={number} N={n} camera={camera} shift={shift} regionWidth=1440 changed={changed} supportChanged={support} maxRGBA={max}");
            return (changed, support, max);
        }
    }

    [ExistingAbGlyphFact]
    public void MeasureTextOnlyCpuAbScalingThroughOneHundredGlyphs()
    {
        var run = Environment.GetEnvironmentVariable("MOSAICA_AB_RUN");
        Assert.Contains(run, new[] { "1", "2", "3" });
        int[] order = run switch
        {
            "1" => [0, 1, 2, 4, 8, 16, 32, 50, 75, 100],
            "2" => [100, 75, 50, 32, 16, 8, 4, 2, 1, 0],
            _ => [16, 0, 75, 2, 32, 1, 100, 8, 50, 4],
        };
        output.WriteLine($"text-only run={run} execution_order={string.Join(',', order)}");
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[{"id":"c","type":"line","source":"s","source-layer":"absent",
             "paint":{"line-color":"#000000"}}]}
            """).Layers[0].Line!.Color;
        var views = new[] { 640, 656, 704, 656, 640 }.Select(Viewport).ToArray();
        var shifts = new[] { 0, 16, 64, 16, 0 };
        foreach (var count in order)
        {
            var local = (from row in Enumerable.Range(0, 10) from col in Enumerable.Range(0, 10)
                         select new ScreenPoint(16 + 60 * col, 24 * row)).Take(count).ToArray();
            for (var a = 0; a < local.Length; a++)
            {
                Assert.InRange(local[a].X - 8, 0, 640 - 32);
                Assert.InRange(local[a].Y, 0, 240 - 24);
                for (var b = a + 1; b < local.Length; b++)
                    Assert.True(Math.Abs(local[a].X - local[b].X) >= 32 || Math.Abs(local[a].Y - local[b].Y) >= 24);
            }
            var plans = views.Select((view, index) =>
            {
                foreach (var p in local)
                {
                    var actual = new ScreenProjector(view).Project(
                        new RenderInputPoint.World(WorldAtPixel(640 + 64 + p.X, 640 + 8 + p.Y)));
                    Assert.InRange(Math.Abs(actual.X - (64 + p.X - shifts[index])), 0, .000001);
                    Assert.InRange(Math.Abs(actual.Y - (8 + p.Y)), 0, .000001);
                }
                return Plan(new ScreenPoint(64 - shifts[index], 8));
            }).ToArray();
            try
            {
                var builds = 0;
                var start = Stopwatch.GetTimestamp();
                using var text = count == 0 ? null : Build();
                var buildTicks = count == 0 ? 0 : Stopwatch.GetTimestamp() - start;
                var identity = text;
                SKColor[]? firstA = null, firstB = null;
                var maxChanged = 0; var maxSupport = 0; var maxChannel = 0;
                var detailedObservation = false;
                Validate();
                var aTicks = new long[100]; var bTicks = new long[100];
                var aFrames = 0; var bFrames = 0;
                for (var cycle = 0; cycle < 10; cycle++) Cycle(cycle, false);
                Assert.Equal(50, aFrames); Assert.Equal(50, bFrames);
                for (var cycle = 0; cycle < 20; cycle++) Cycle(cycle, true);
                Assert.Equal(150, aFrames); Assert.Equal(150, bFrames);
                Validate();
                Assert.Same(identity, text);
                Assert.Equal(count == 0 ? 0 : 1, builds);
                Assert.Equal(1, fontReads);
                output.WriteLine(FormattableString.Invariant($"run={run} glyphs={count} A_build_ms={Milliseconds(buildTicks):F6} A_retained_pixel_bytes={(count == 0 ? 0 : 614400)} warm_frames=50 samples=100 validation_frames=10 A_text_draws={(count == 0 ? 0 : 160)} B_label_passes={(count == 0 ? 0 : 160)}"));
                Report("A", aTicks); Report("B", bTicks);
                output.WriteLine($"run={run} glyphs={count} validation_max_changed={maxChanged} validation_max_support_changed={maxSupport} validation_max_RGBA={maxChannel}");

                void Cycle(int cycle, bool measure)
                {
                    for (var i = 0; i < 5; i++)
                    {
                        if (cycle % 2 == 0) { Draw(true, i); Draw(false, i); }
                        else { Draw(false, i); Draw(true, i); }
                    }
                    void Draw(bool a, int i)
                    {
                        var tick = Stopwatch.GetTimestamp();
                        using var image = Frame(a, i);
                        var elapsed = Stopwatch.GetTimestamp() - tick;
                        if (a) aFrames++; else bFrames++;
                        if (measure) (a ? aTicks : bTicks)[cycle * 5 + i] = elapsed;
                    }
                }

                SKImage Frame(bool a, int i) => Render(canvas =>
                {
                    if (count == 0) return;
                    if (a) canvas.DrawImage(text!, 64 - shifts[i], 8);
                    else
                    {
                        using var surface = SkiaRenderSurface.Borrow(canvas, views[i].Metrics.PhysicalSize, new(0, 0));
                        using var frame = renderer.BeginFrame(surface, views[i]);
                        renderer.DrawLabels(frame, plans[i]);
                    }
                });

                void Validate()
                {
                    for (var i = 0; i < 5; i++)
                    {
                        Assert.Equal(count, plans[i].Placements.Count);
                        using var a = Frame(true, i); using var b = Frame(false, i);
                        var ar = Region(a, 64 - shifts[i]); var br = Region(b, 64 - shifts[i]);
                        firstA ??= ar; firstB ??= br;
                        Assert.True(firstA.SequenceEqual(ar));
                        var difference = ObserveSupportDifference(firstB, br, run!, count, i, shifts[i], false);
                        maxChanged = Math.Max(maxChanged, difference.Changed);
                        maxSupport = Math.Max(maxSupport, difference.Support);
                        maxChannel = Math.Max(maxChannel, difference.MaxChannel);
                        if (difference.Support != 0 && !detailedObservation)
                        {
                            ObserveSupportDifference(firstB, br, run!, count, i, shifts[i]);
                            detailedObservation = true;
                        }
                        if (count == 0)
                        {
                            Assert.All(ar, p => Assert.Equal(SKColors.White, p));
                            Assert.All(br, p => Assert.Equal(SKColors.White, p));
                        }
                        foreach (var p in local)
                        {
                            CheckCell(ar, p); CheckCell(br, p);
                            Assert.True(SimilarDarkBounds(CellPixels(firstB, p), CellPixels(br, p)));
                        }
                    }
                }

                SKImage Build()
                {
                    using var surface = SkiaRenderSurface.CreateOwned(new SizeD(640, 240), 1);
                    surface.Canvas.Clear(SKColors.Transparent);
                    using (var frame = renderer.BeginFrame(surface, new ViewportSnapshot(views[0].Camera,
                        new ViewportMetrics(new SizeD(640, 240), 1))))
                    using (var plan = Plan(new ScreenPoint(0, 0))) renderer.DrawLabels(frame, plan);
                    surface.Canvas.Flush(); builds++;
                    return surface.OwnedSurface!.Snapshot();
                }

                void Report(string path, long[] ticks)
                {
                    var sorted = ticks.OrderBy(t => t).ToArray();
                    output.WriteLine(FormattableString.Invariant($"run={run} glyphs={count} path={path} median_ms={(Milliseconds(sorted[49]) + Milliseconds(sorted[50])) / 2:F6} p95_ms={Milliseconds(sorted[94]):F6} max_ms={Milliseconds(sorted[^1]):F6} total_ms={Milliseconds(ticks.Sum()):F6}"));
                }
            }
            finally { foreach (var plan in plans) plan.Dispose(); }

            ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint origin) => new(
                local.Select((p, i) => new LabelPlacementResult($"千-{i}", new ScreenPoint(origin.X + p.X, origin.Y + p.Y),
                    18, 0, color, color, 1, 0, 0, commands)).ToArray(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        }

        static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
        static SKColor[] Region(SKImage image, int left)
        {
            using var pixels = image.PeekPixels();
            Assert.NotNull(pixels);
            var result = new SKColor[640 * 240];
            for (var y = 0; y < 240; y++)
                for (var x = 0; x < 640; x++) result[y * 640 + x] = pixels.GetPixelColor(left + x, 8 + y);
            return result;
        }
        static void CheckCell(SKColor[] region, ScreenPoint p)
        {
            var dark = false;
            for (var y = 0; y < 24; y++)
                for (var x = 0; x < 32; x++)
                {
                    var pixel = region[((int)p.Y + y) * 640 + (int)p.X - 8 + x];
                    if (pixel == SKColors.White) continue;
                    Assert.InRange(x, 1, 30); Assert.InRange(y, 1, 22);
                    dark |= pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200;
                }
            Assert.True(dark);
        }
        static SKColor[] CellPixels(SKColor[] region, ScreenPoint p)
        {
            var cell = new SKColor[32 * 24];
            for (var y = 0; y < 24; y++)
                for (var x = 0; x < 32; x++) cell[y * 32 + x] = region[((int)p.Y + y) * 640 + (int)p.X - 8 + x];
            return cell;
        }
    }

    [Fact]
    public void CoarseTextTimingGateAllowsNearWhiteChangeButRejectsLossAndLargeShift()
    {
        var baseline = Enumerable.Repeat(SKColors.White, 32 * 24).ToArray();
        for (var y = 6; y <= 16; y++)
            for (var x = 8; x <= 18; x++) baseline[y * 32 + x] = SKColors.Black;
        baseline[4 * 32 + 10] = new SKColor(254, 254, 254);
        var nearWhite = (SKColor[])baseline.Clone(); nearWhite[4 * 32 + 10] = SKColors.White;
        Assert.True(SimilarDarkBounds(baseline, nearWhite));
        Assert.False(SimilarDarkBounds(baseline, Enumerable.Repeat(SKColors.White, 32 * 24).ToArray()));
        foreach (var (dx, dy) in new[] { (2, 0), (-2, 0), (0, 2), (0, -2) })
        {
            var shifted = Enumerable.Repeat(SKColors.White, 32 * 24).ToArray();
            for (var y = 6; y <= 16; y++)
                for (var x = 8; x <= 18; x++) shifted[(y + dy) * 32 + x + dx] = SKColors.Black;
            Assert.False(SimilarDarkBounds(baseline, shifted));
        }
        foreach (var side in new[] { 0, 1, 2, 3 })
        {
            var clipped = (SKColor[])baseline.Clone();
            for (var y = 6; y <= 16; y++)
                for (var x = 8; x <= 18; x++)
                    if ((side == 0 && x <= 9) || (side == 1 && x >= 17)
                        || (side == 2 && y <= 7) || (side == 3 && y >= 15)) clipped[y * 32 + x] = SKColors.White;
            Assert.False(SimilarDarkBounds(baseline, clipped));
        }
    }

    private static bool SimilarDarkBounds(SKColor[] initial, SKColor[] current)
    {
        if (initial.Length != 32 * 24 || current.Length != initial.Length) return false;
        var a = Bounds(initial); var b = Bounds(current);
        return a.Length != 0 && b.Length != 0 && a.Zip(b).All(pair => Math.Abs(pair.First - pair.Second) <= 1);
        static int[] Bounds(SKColor[] pixels)
        {
            var dark = Enumerable.Range(0, pixels.Length).Where(i => pixels[i].Red < 128
                && pixels[i].Green < 128 && pixels[i].Blue < 128).ToArray();
            return dark.Length == 0 ? [] : [dark.Min(i => i % 32), dark.Min(i => i / 32), dark.Max(i => i % 32), dark.Max(i => i / 32)];
        }
    }

    private (int Changed, int Support, int MaxChannel) ObserveSupportDifference(SKColor[] initial, SKColor[] current,
        string run, int count, int cameraIndex, int shift, bool details = true)
    {
        Assert.Equal(640 * 240, initial.Length);
        Assert.Equal(initial.Length, current.Length);
        var changed = new List<int>();
        var support = new List<int>();
        var appeared = 0; var disappeared = 0; var alphaChanges = 0; var nonGrayChanges = 0; var max = 0;
        for (var i = 0; i < initial.Length; i++)
        {
            var a = initial[i]; var b = current[i];
            if (a == b) continue;
            changed.Add(i);
            max = Math.Max(max, new[] { Math.Abs(a.Red - b.Red), Math.Abs(a.Green - b.Green),
                Math.Abs(a.Blue - b.Blue), Math.Abs(a.Alpha - b.Alpha) }.Max());
            if (a.Alpha != b.Alpha) alphaChanges++;
            if (a.Red != a.Green || a.Green != a.Blue || b.Red != b.Green || b.Green != b.Blue)
                nonGrayChanges++;
            if ((a != SKColors.White) == (b != SKColors.White)) continue;
            support.Add(i);
            if (a == SKColors.White) appeared++; else disappeared++;
        }
        Assert.Equal(support.Count, appeared + disappeared);
        if (!details) return (changed.Count, support.Count, max);
        output.WriteLine($"support observation run={run} glyphs={count} camera={cameraIndex} shift={shift} "
            + $"initialRegion=(64,8,640,240) currentRegion=({64-shift},8,640,240) "
            + $"firstInitialAnchor=(80,8) firstCurrentAnchor=({80-shift},8)");
        output.WriteLine($"changed={changed.Count} supportChanged={support.Count} whiteToInk={appeared} inkToWhite={disappeared} "
            + $"maxRGBA={max} diffLocalBox={Box(changed)} supportLocalBox={Box(support)} alphaChanges={alphaChanges} nonGrayChanges={nonGrayChanges}");
        Describe("initialB", initial); Describe("currentB", current);
        foreach (var i in support.Take(20))
            output.WriteLine($"local=({i%640},{i/640}) initialScreen=({64+i%640},{8+i/640}) "
                + $"currentScreen=({64-shift+i%640},{8+i/640}) initialRGBA={Rgba(initial[i])} currentRGBA={Rgba(current[i])}");
        output.WriteLine($"supportExamplesOmitted={Math.Max(0, support.Count - 20)}; support=not-exact-opaque-white; dark=RGB-all-below-128");
        return (changed.Count, support.Count, max);

        void Describe(string name, SKColor[] pixels)
        {
            var ink = Enumerable.Range(0, pixels.Length).Where(i => pixels[i] != SKColors.White).ToArray();
            var dark = Enumerable.Range(0, pixels.Length).Where(i => pixels[i].Red < 128
                && pixels[i].Green < 128 && pixels[i].Blue < 128).ToArray();
            output.WriteLine($"{name} nonWhite={ink.Length} localBox={Box(ink)} dark={dark.Length} darkLocalBox={Box(dark)}");
        }
        static string Rgba(SKColor c) => $"({c.Red},{c.Green},{c.Blue},{c.Alpha})";
        static string Box(IEnumerable<int> indices)
        {
            var p = indices.ToArray();
            return p.Length == 0 ? "empty" : $"({p.Min(i => i%640)},{p.Min(i => i/640)})-({p.Max(i => i%640)},{p.Max(i => i/640)})";
        }
    }

    [ExistingAbGlyphFact]
    public void MeasureCpuAbFixedDragWithZeroOneAndNineGlyphs()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var start = Stopwatch.GetTimestamp();
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var readTicks = Stopwatch.GetTimestamp() - start;
        start = Stopwatch.GetTimestamp();
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var decodeTicks = Stopwatch.GetTimestamp() - start;
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"text-color","type":"line","source":"s","source-layer":"absent",
              "paint":{"line-color":"#000000"}}]}
            """);
        var color = style.Layers[1].Line!.Color;
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        try
        {
            start = Stopwatch.GetTimestamp();
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
            }
            var prepareTicks = Stopwatch.GetTimestamp() - start;
            output.WriteLine(FormattableString.Invariant(
                $"one-off read_ms={Ms(readTicks):F6} decode_ms={Ms(decodeTicks):F6} prepare3_ms={Ms(prepareTicks):F6}; includes first-use/JIT, not cold-performance proof"));
            foreach (var count in new[] { 0, 1, 9 })
            {
                var local = count == 0 ? Array.Empty<ScreenPoint>() : count == 1
                    ? new[] { new ScreenPoint(32, 48) }
                    : (from y in new[] { 16, 40, 64 } from x in new[] { 16, 48, 80 }
                       select new ScreenPoint(x, y)).ToArray();
                var lefts = new[] { 640, 656, 704, 656, 640 };
                var views = lefts.Select(Viewport).ToArray();
                var selections = views.Select(v => SkiaTileLayerSelection.Select(v, new[] { 0 }, prepared)).ToArray();
                var plans = lefts.Select(left => Plan(new ScreenPoint(1024 - left, 64))).ToArray();
                try
                {
                    using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
                    start = Stopwatch.GetTimestamp();
                    var retained = selections[0].Select(i => owner.GetOrCreate(i.Prepared, i.Placement, 0)).ToArray();
                    var backgroundBuildTicks = Stopwatch.GetTimestamp() - start;
                    start = Stopwatch.GetTimestamp();
                    using var textImage = count == 0 ? null : BuildText();
                    var textBuildTicks = count == 0 ? 0 : Stopwatch.GetTimestamp() - start;
                    SKColor[]? initialA = null, initialB = null;
                    Validate();
                    var samplesA = new long[100];
                    var samplesB = new long[100];
                    var framesA = 0;
                    var framesB = 0;
                    for (var cycle = 0; cycle < 10; cycle++) RunCycle(cycle, false);
                    Assert.Equal(50, framesA);
                    Assert.Equal(50, framesB);
                    for (var cycle = 0; cycle < 20; cycle++) RunCycle(cycle, true);
                    Assert.Equal(150, framesA);
                    Assert.Equal(150, framesB);
                    Validate();
                    Assert.Equal(2, owner.GeneratedImageCount);
                    Assert.Equal(2L * 512 * 512 * 4, owner.RetainedPixelBytes);
                    for (var i = 0; i < retained.Length; i++)
                        Assert.Same(retained[i], owner.GetOrCreate(selections[0][i].Prepared, selections[0][i].Placement, 0));
                    output.WriteLine(FormattableString.Invariant(
                        $"glyphs={count} A_background_build_ms={Ms(backgroundBuildTicks):F6} A_text_build_ms={Ms(textBuildTicks):F6} A_retained_background_pixel_bytes={owner.RetainedPixelBytes} A_retained_text_pixel_bytes={(count == 0 ? 0 : 128 * 96 * 4)}; not total memory"));
                    Report("A", samplesA);
                    Report("B", samplesB);
                    output.WriteLine($"glyphs={count} warm_frames_per_path=50 measured_frames_per_path=100 validation_frames_per_path=10 "
                        + $"A_actual_background_image_draws={(framesA + 10) * 2} A_actual_text_image_draws={(count == 0 ? 0 : framesA + 10)} "
                        + $"B_actual_slice_draws={(framesB + 10) * 2} B_actual_label_passes={(count == 0 ? 0 : framesB + 10)}");

                    void RunCycle(int cycle, bool measure)
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            if (cycle % 2 == 0) { Run(true, i); Run(false, i); }
                            else { Run(false, i); Run(true, i); }
                        }
                        void Run(bool a, int i)
                        {
                            var tick = Stopwatch.GetTimestamp();
                            using var image = Frame(a, i);
                            var elapsed = Stopwatch.GetTimestamp() - tick;
                            // Image disposal, counters and sample storage are outside the timed interval.
                            if (a) framesA++; else framesB++;
                            if (measure) (a ? samplesA : samplesB)[cycle * 5 + i] = elapsed;
                        }
                    }

                    SKImage Frame(bool a, int i) => Render(canvas =>
                    {
                        if (a)
                        {
                            SkiaTileLayerPresentation.Draw(canvas, views[i], owner, selections[i]);
                            if (textImage is not null) canvas.DrawImage(textImage, 1024 - lefts[i] - 32, 16);
                        }
                        else
                        {
                            using var surface = SkiaRenderSurface.Borrow(canvas, views[i].Metrics.PhysicalSize, new(0, 0));
                            using var frame = renderer.BeginFrame(surface, views[i]);
                            foreach (var item in selections[i]) renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                            if (count != 0) renderer.DrawLabels(frame, plans[i]);
                        }
                    });

                    void Validate()
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            Assert.Equal(count, plans[i].Placements.Count);
                            Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1) },
                                selections[i].Select(s => s.Placement.Tile).ToArray());
                            Assert.All(selections[i], s => Assert.Same(prepared[s.Placement.Tile], s.Prepared));
                            using var a = Frame(true, i);
                            using var b = Frame(false, i);
                            CheckMeaning(a, lefts[i]); CheckMeaning(b, lefts[i]);
                            var regionA = TextRegion(a, 1024 - lefts[i] - 32, 16);
                            var regionB = TextRegion(b, 1024 - lefts[i] - 32, 16);
                            initialA ??= regionA; initialB ??= regionB;
                            Assert.True(initialA.SequenceEqual(regionA));
                            Assert.True(SameNonWhiteSupport(initialB, regionB));
                            if (count == 0)
                            {
                                Assert.All(regionA, p => Assert.Equal(SKColors.White, p));
                                Assert.All(regionB, p => Assert.Equal(SKColors.White, p));
                            }
                            foreach (var position in local)
                            {
                                Cell(regionA, (int)position.X - 8, (int)position.Y);
                                Cell(regionB, (int)position.X - 8, (int)position.Y);
                            }
                            Assert.Equal(2, owner.GeneratedImageCount);
                        }
                    }

                    SKImage BuildText()
                    {
                        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 96), 1);
                        surface.Canvas.Clear(SKColors.Transparent);
                        using (var frame = renderer.BeginFrame(surface, new ViewportSnapshot(views[0].Camera,
                            new ViewportMetrics(new SizeD(128, 96), 1))))
                        using (var plan = Plan(new ScreenPoint(32, 48))) renderer.DrawLabels(frame, plan);
                        surface.Canvas.Flush();
                        return surface.OwnedSurface!.Snapshot();
                    }

                    void Report(string path, long[] ticks)
                    {
                        var ordered = ticks.OrderBy(t => t).ToArray();
                        var median = (Ms(ordered[49]) + Ms(ordered[50])) / 2;
                        output.WriteLine(FormattableString.Invariant(
                            $"glyphs={count} path={path} samples={ticks.Length} median_ms={median:F6} p95_ms={Ms(ordered[94]):F6} max_ms={Ms(ordered[^1]):F6} total_ms={Ms(ticks.Sum()):F6}"));
                    }
                }
                finally { foreach (var plan in plans) plan.Dispose(); }

                ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint anchor) => new(
                    local.Select((p, i) => new LabelPlacementResult($"fixed-千-{i}",
                        new ScreenPoint(anchor.X + p.X - 32, anchor.Y + p.Y - 48),
                        18, 0, color, color, 1, 0, 0, commands)).ToArray(),
                    Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
            }
        }
        finally { foreach (var tile in prepared.Values) tile.Dispose(); }

        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    }

    [ExistingAbGlyphFact]
    public void FixedGlyphZoomStopKeepsOldImageUntilCurrentTextImageIsReady()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"text-color","type":"line","source":"s","source-layer":"absent",
              "paint":{"line-color":"#000000"}}]}
            """);
        var color = style.Layers[1].Line!.Color;
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
            }
            var baseline = Viewport(640);
            var view = new ViewportSnapshot(new CameraState(baseline.Camera.CenterWorld, 2.5, 0, Insets.Zero),
                baseline.Metrics);
            var scale = Math.Pow(2, 0.5);
            var anchor = new ScreenPoint(384, (704 - 768) * scale + 128);
            var projected = new ScreenProjector(view).Project(new RenderInputPoint.World(WorldAtPixel(1024, 704)));
            Assert.InRange(Math.Abs(projected.X - anchor.X), 0, 0.000001);
            Assert.InRange(Math.Abs(projected.Y - anchor.Y), 0, 0.000001);
            var items = SkiaTileLayerSelection.Select(baseline, new[] { 0 }, prepared);
            Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1) },
                items.Select(i => i.Placement.Tile).ToArray());
            Assert.Equal(items.Select(i => i.Placement).ToArray(), TileCoverage.ComputeNorthUp(
                view.Camera.CenterWorld, view.Camera.Zoom, view.Metrics, new TilePyramidSpec(2, 2, false)));
            Assert.True((752 - 768) * scale + 128 > 100);
            foreach (var tileX in new[] { 1, 2 })
            {
                var markerLeft = (tileX * 512 + 256 - 1024) * scale + 384;
                Assert.True(markerLeft + 32 * scale <= 300 || markerLeft >= 450);
            }

            var textBuilds = 0;
            using var oldImage = BuildText(new SizeD(128, 96), new ScreenPoint(32, 48));
            var presented = oldImage;
            SKImage? completed = null;
            Assert.Null(completed);
            using var beforeGeneration = Present();
            var oldPixels = Inspect(beforeGeneration, "old/unbuilt", scale);
            Assert.Equal(1, textBuilds);

            // Viewport-sized only to isolate integer image composition at (0,0).
            // This is not the production text-cache shape or a memory benchmark.
            using var currentImage = BuildText(new SizeD(768, 256), anchor);
            completed = currentImage;
            Assert.NotSame(oldImage, completed);
            Assert.Same(oldImage, presented);
            using var completedButNotAdopted = Present();
            Assert.True(oldPixels.SequenceEqual(Inspect(completedButNotAdopted, "old/completed", scale)));
            Assert.Equal(2, textBuilds);

            presented = completed;
            Assert.Same(currentImage, presented);
            using var adopted = Present();
            var adoptedPixels = Inspect(adopted, "new/adopted", 1);
            using var direct = Render(canvas =>
            {
                DrawBackground(canvas);
                using var surface = SkiaRenderSurface.Borrow(canvas, view.Metrics.PhysicalSize, new(0, 0));
                using var frame = renderer.BeginFrame(surface, view);
                using var plan = Plan(anchor);
                Assert.Equal(18d, plan.Placements[0].TextSizeLogical);
                renderer.DrawLabels(frame, plan);
            });
            Assert.True(SameNonWhiteSupport(adoptedPixels, Inspect(direct, "B/direct", 1)));
            using var repeated = Present();
            Assert.Same(currentImage, presented);
            Assert.True(adoptedPixels.SequenceEqual(Inspect(repeated, "new/repeated", 1)));
            Assert.Equal(2, textBuilds);
            Assert.Equal(1, fontReads);

            SKImage BuildText(SizeD size, ScreenPoint position)
            {
                using var surface = SkiaRenderSurface.CreateOwned(size, 1);
                surface.Canvas.Clear(SKColors.Transparent);
                var textView = new ViewportSnapshot(view.Camera, new ViewportMetrics(size, 1));
                using (var frame = renderer.BeginFrame(surface, textView))
                using (var plan = Plan(position))
                {
                    Assert.Equal(18d, plan.Placements[0].TextSizeLogical);
                    renderer.DrawLabels(frame, plan);
                }
                surface.Canvas.Flush();
                var image = surface.OwnedSurface!.Snapshot();
                textBuilds++;
                return image;
            }

            SKImage Present() => Render(canvas =>
            {
                DrawBackground(canvas);
                if (ReferenceEquals(presented, oldImage))
                {
                    var save = canvas.Save();
                    try
                    {
                        canvas.Translate(384, 128);
                        canvas.Scale((float)scale);
                        canvas.Translate(-384, -128);
                        canvas.DrawImage(presented, 352, 16,
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                    }
                    finally { canvas.RestoreToCount(save); }
                }
                else
                {
                    Assert.NotNull(completed);
                    Assert.Same(completed, presented);
                    canvas.DrawImage(presented, 0, 0);
                }
            });

            void DrawBackground(SKCanvas canvas)
            {
                using var surface = SkiaRenderSurface.Borrow(canvas, view.Metrics.PhysicalSize, new(0, 0));
                using var frame = renderer.BeginFrame(surface, view);
                foreach (var item in items)
                {
                    Assert.Same(prepared[item.Placement.Tile], item.Prepared);
                    renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                }
            }

            SKColor[] Inspect(SKImage image, string phase, double glyphScale)
            {
                using var pixels = image.PeekPixels();
                Assert.NotNull(pixels);
                var region = new List<SKColor>();
                var ink = new List<(int X, int Y)>();
                for (var y = 0; y < 100; y++)
                    for (var x = 300; x < 450; x++)
                    {
                        var pixel = pixels.GetPixelColor(x, y);
                        region.Add(pixel);
                        if (pixel == SKColors.White) continue;
                        ink.Add((x, y));
                        Assert.InRange(x, 301, 448);
                        Assert.InRange(y, 1, 98);
                        Assert.InRange((double)x, anchor.X - 4 * glyphScale, anchor.X + 28 * glyphScale);
                        Assert.InRange((double)y, anchor.Y, anchor.Y + 32 * glyphScale);
                    }
                Assert.NotEmpty(ink);
                Assert.Contains(region, p => p.Red < 200 && p.Green < 200 && p.Blue < 200);
                output.WriteLine($"{phase} ink={ink.Count} screenInkBox=({ink.Min(p => p.X)},{ink.Min(p => p.Y)})-({ink.Max(p => p.X)},{ink.Max(p => p.Y)})");
                return region.ToArray();
            }

            ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint position) => new(
                [new LabelPlacementResult("fixed-千", position, 18, 0, color, color, 1, 0, 0, commands)],
                Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        }
        finally { foreach (var tile in prepared.Values) tile.Dispose(); }
    }

    [ExistingAbGlyphFact]
    public void FixedGlyphZoomReusesScaledImageOrRedrawsAtCurrentAnchor()
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var glyph = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3)).Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"text-color","type":"line","source":"s","source-layer":"absent",
              "paint":{"line-color":"#000000"}}]}
            """);
        var color = style.Layers[1].Line!.Color;
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
            }
            var baseline = Viewport(640);
            using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
            var items = SkiaTileLayerSelection.Select(baseline, new[] { 0 }, prepared);
            Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1) },
                items.Select(i => i.Placement.Tile).ToArray());
            var retained = items.Select(item => (Item: item,
                Image: owner.GetOrCreate(item.Prepared, item.Placement, 0),
                Origin: new ScreenProjector(baseline).Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
                    new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512)))))).ToArray();
            using var textSurface = SkiaRenderSurface.CreateOwned(new SizeD(128, 96), 1);
            textSurface.Canvas.Clear(SKColors.Transparent);
            var textViewport = new ViewportSnapshot(baseline.Camera,
                new ViewportMetrics(new SizeD(128, 96), 1));
            using (var frame = renderer.BeginFrame(textSurface, textViewport))
            using (var plan = Plan(new ScreenPoint(32, 48)))
                renderer.DrawLabels(frame, plan);
            textSurface.Canvas.Flush();
            using var textImage = textSurface.OwnedSurface!.Snapshot();
            var textBuilds = 1;
            var directTextCalls = 0;
            SKColor[]? initialA = null, initialB = null;
            foreach (var zoom in new[] { 2.0, 2.25, 2.5, 2.25, 2.0 })
            {
                var view = new ViewportSnapshot(new CameraState(baseline.Camera.CenterWorld, zoom, 0, Insets.Zero),
                    baseline.Metrics);
                var scale = Math.Pow(2, zoom - 2);
                var anchor = new ScreenPoint(384, (704 - 768) * scale + 128);
                var projected = new ScreenProjector(view).Project(new RenderInputPoint.World(WorldAtPixel(1024, 704)));
                Assert.InRange(Math.Abs(projected.X - anchor.X), 0, 0.000001);
                Assert.InRange(Math.Abs(projected.Y - anchor.Y), 0, 0.000001);
                Assert.Equal(items.Select(i => i.Placement).ToArray(), TileCoverage.ComputeNorthUp(
                    view.Camera.CenterWorld, zoom, view.Metrics, new TilePyramidSpec(2, 2, false)));
                // The inspection rectangle [300,450) x [0,100) contains no geometry.
                Assert.True((752 - 768) * scale + 128 > 100);
                foreach (var tileX in new[] { 1, 2 })
                {
                    var markerLeft = (tileX * 512 + 256 - 1024) * scale + 384;
                    Assert.True(markerLeft + 32 * scale <= 300 || markerLeft >= 450);
                }
                var drawnTextImage = textImage;
                using var imageA = Render(canvas =>
                {
                    var save = canvas.Save();
                    try
                    {
                        canvas.Translate(384, 128);
                        canvas.Scale((float)scale);
                        canvas.Translate(-384, -128);
                        foreach (var entry in retained)
                            canvas.DrawImage(entry.Image, (float)entry.Origin.X, (float)entry.Origin.Y,
                                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                        Assert.Same(textImage, drawnTextImage);
                        canvas.DrawImage(drawnTextImage, 352, 16,
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                    }
                    finally { canvas.RestoreToCount(save); }
                });
                using var imageB = Render(canvas =>
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas, view.Metrics.PhysicalSize, new(0, 0));
                    using var frame = renderer.BeginFrame(surface, view);
                    foreach (var item in items)
                    {
                        Assert.Same(prepared[item.Placement.Tile], item.Prepared);
                        renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                    }
                    using var plan = Plan(anchor);
                    Assert.Equal(18d, plan.Placements[0].TextSizeLogical);
                    renderer.DrawLabels(frame, plan); // No zoom transform on this canvas.
                    directTextCalls++;
                });
                var a = Inspect(imageA, "A", scale);
                var b = Inspect(imageB, "B", 1);
                initialA ??= a; initialB ??= b;
                if (zoom == 2)
                {
                    Assert.True(initialA.SequenceEqual(a));
                    Assert.True(initialB.SequenceEqual(b));
                }
                foreach (var entry in retained)
                    Assert.Same(entry.Image, owner.GetOrCreate(entry.Item.Prepared, entry.Item.Placement, 0));
                Assert.Equal(2, owner.GeneratedImageCount);
                Assert.Equal(1, textBuilds);
                Assert.Equal(1, fontReads);

                SKColor[] Inspect(SKImage image, string path, double glyphScale)
                {
                    using var pixels = image.PeekPixels();
                    Assert.NotNull(pixels);
                    var region = new List<SKColor>();
                    var ink = new List<(int X, int Y)>();
                    for (var y = 0; y < 100; y++)
                        for (var x = 300; x < 450; x++)
                        {
                            var pixel = pixels.GetPixelColor(x, y);
                            region.Add(pixel);
                            if (pixel == SKColors.White) continue;
                            ink.Add((x, y));
                            Assert.InRange(x, 301, 448);
                            Assert.InRange(y, 1, 98);
                            Assert.InRange((double)x, anchor.X - 4 * glyphScale, anchor.X + 28 * glyphScale);
                            Assert.InRange((double)y, anchor.Y, anchor.Y + 32 * glyphScale);
                        }
                    Assert.NotEmpty(ink);
                    Assert.Contains(region, p => p.Red < 200 && p.Green < 200 && p.Blue < 200);
                    output.WriteLine(FormattableString.Invariant(
                        $"{path} zoom={zoom} anchor=({anchor.X:R},{anchor.Y:R}) ink={ink.Count} screenInkBox=({ink.Min(p => p.X)},{ink.Min(p => p.Y)})-({ink.Max(p => p.X)},{ink.Max(p => p.Y)})"));
                    return region.ToArray();
                }
            }
            Assert.Equal(5, directTextCalls);

            ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint anchor) => new(
                [new LabelPlacementResult("fixed-千", anchor, 18, 0, color, color, 1, 0, 0, commands)],
                Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        }
        finally { foreach (var tile in prepared.Values) tile.Dispose(); }
    }

    [ExistingAbGlyphFact]
    public void OneFixedGlyphImageAndDirectTextFollowTheSameDrag() => FixedGlyphDrag(1);

    [ExistingAbGlyphFact]
    public void NineFixedGlyphImagesAndDirectTextFollowTheSameDrag() => FixedGlyphDrag(9);

    private void FixedGlyphDrag(int placementCount)
    {
        var localAnchors = placementCount == 1
            ? new[] { new ScreenPoint(32, 48) }
            : (from y in new[] { 16, 40, 64 }
               from x in new[] { 16, 48, 80 }
               select new ScreenPoint(x, y)).ToArray();
        Assert.Equal(placementCount, localAnchors.Length);
        var cells = localAnchors.Select(p => ((int)p.X - 8, (int)p.Y)).ToArray();
        foreach (var (x, y) in cells)
        {
            Assert.InRange(x, 0, 128 - 32);
            Assert.InRange(y, 0, 96 - 24);
        }
        for (var i = 0; i < cells.Length; i++)
            for (var j = i + 1; j < cells.Length; j++)
                Assert.True(cells[i].Item1 + 32 <= cells[j].Item1 || cells[j].Item1 + 32 <= cells[i].Item1
                    || cells[i].Item2 + 24 <= cells[j].Item2 || cells[j].Item2 + 24 <= cells[i].Item2);
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var payload = File.ReadAllBytes(Path.Combine(directory, "noto-sans-regular-21248-21503.pbf"));
        var fontReads = 1;
        var decoded = new GlyphPbfDecoder().Decode(payload, "21248-21503", GlyphBitmapLayout.Create(3, 3));
        var glyph = decoded.Glyphs[0x5343];
        var commands = new[] { new LabelGlyphDrawCommand(0x5343, glyph.Bitmap,
            glyph.BitmapWidth, glyph.BitmapHeight, glyph.Width, glyph.Height,
            glyph.Left, glyph.Top, glyph.Advance, 0, 0, 0) };
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"text-color","type":"line","source":"s","source-layer":"absent",
              "paint":{"line-color":"#000000"}}]}
            """);
        var color = style.Layers[1].Line!.Color;
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        var textBuilds = 0;
        var directTextCalls = 0;
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
            }
            using var images = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
            using var textSurface = SkiaRenderSurface.CreateOwned(new SizeD(128, 96), 1);
            textSurface.Canvas.Clear(SKColors.Transparent);
            var textViewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 96), 1));
            using (var frame = renderer.BeginFrame(textSurface, textViewport))
            using (var plan = Plan(new ScreenPoint(32, 48)))
                renderer.DrawLabels(frame, plan);
            textSurface.Canvas.Flush();
            using var textImage = textSurface.OwnedSurface!.Snapshot();
            textBuilds++;
            using (var textPixels = textImage.PeekPixels())
            {
                Assert.NotNull(textPixels);
                var ink = 0;
                for (var y = 0; y < 96; y++)
                    for (var x = 0; x < 128; x++)
                    {
                        var pixel = textPixels.GetPixelColor(x, y);
                        if (pixel.Alpha == 0) continue;
                        ink++;
                        Assert.InRange(x, 2, 125);
                        Assert.InRange(y, 2, 93); // Non-empty transparent margins: not clipped.
                        Assert.Equal((byte)0, pixel.Red);
                        Assert.Equal((byte)0, pixel.Green);
                        Assert.Equal((byte)0, pixel.Blue);
                    }
                Assert.True(ink > 0);
            }

            SKColor[]? initialA = null;
            SKColor[]? initialB = null;
            var allAEqual = true;
            var allBSupportEqual = true;
            foreach (var left in new[] { 640, 656, 704, 656, 640 })
            {
                var viewport = Viewport(left);
                var items = SkiaTileLayerSelection.Select(viewport, new[] { 0 }, prepared);
                Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1) },
                    items.Select(i => i.Placement.Tile).ToArray());
                Assert.All(items, i => Assert.Same(prepared[i.Placement.Tile], i.Prepared));
                var anchor = new ScreenPoint(1024 - left, 704 - 640);
                var projected = new ScreenProjector(viewport).Project(new RenderInputPoint.World(WorldAtPixel(1024, 704)));
                Assert.InRange(Math.Abs(projected.X - anchor.X), 0, 0.000001);
                Assert.InRange(Math.Abs(projected.Y - anchor.Y), 0, 0.000001);
                foreach (var local in localAnchors)
                {
                    var globalX = 1024 + local.X - 32;
                    var globalY = 704 + local.Y - 48;
                    var screen = new ScreenProjector(viewport).Project(
                        new RenderInputPoint.World(WorldAtPixel(globalX, globalY)));
                    Assert.InRange(Math.Abs(screen.X - (globalX - left)), 0, 0.000001);
                    Assert.InRange(Math.Abs(screen.Y - (globalY - 640)), 0, 0.000001);
                }
                var regionLeft = (int)anchor.X - 32;
                const int regionTop = 16;
                Assert.InRange(regionLeft, 0, 768 - 128);
                Assert.Equal(112, regionTop + 96); // Ends exactly before the horizontal band.
                foreach (var tileX in new[] { 1, 2 })
                {
                    var markerLeft = tileX * 512 + 256 - left;
                    Assert.True(markerLeft + 32 <= regionLeft || markerLeft >= regionLeft + 128);
                }
                var drawnTextImage = textImage;
                using var imageA = Render(canvas =>
                {
                    SkiaTileLayerPresentation.Draw(canvas, viewport, images, items);
                    Assert.Same(textImage, drawnTextImage);
                    canvas.DrawImage(drawnTextImage, regionLeft, regionTop);
                });
                using var imageB = Render(canvas =>
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas, viewport.Metrics.PhysicalSize, new(0, 0));
                    using var frame = renderer.BeginFrame(surface, viewport);
                    foreach (var item in items)
                        renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                    using var plan = Plan(anchor);
                    renderer.DrawLabels(frame, plan);
                    directTextCalls++;
                });
                var a = TextRegion(imageA, regionLeft, regionTop);
                var b = TextRegion(imageB, regionLeft, regionTop);
                Assert.Contains(a, pixel => pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200);
                Assert.Contains(b, pixel => pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200);
                initialA ??= a;
                initialB ??= b;
                foreach (var (x, y) in cells)
                {
                    var cellA = Cell(a, x, y);
                    var cellB = Cell(b, x, y);
                    Assert.True(Cell(initialA, x, y).SequenceEqual(cellA));
                    Assert.True(SameNonWhiteSupport(Cell(initialB, x, y), cellB));
                }
                allAEqual &= initialA.SequenceEqual(a);
                allBSupportEqual &= SameNonWhiteSupport(initialB, b);
                DescribeTextDifference("A", left, regionLeft, regionTop, initialA, a);
                DescribeTextDifference("B", left, regionLeft, regionTop, initialB, b);
                Assert.Equal(2, images.GeneratedImageCount);
                Assert.Equal(1, textBuilds);
                Assert.Equal(1, fontReads);
            }
            Assert.Equal(5, directTextCalls);
            Assert.True(allAEqual, "A within-path translated pixels differ; see observations.");
            // B rerasterizes: this fixed integer-drag proof checks position/support,
            // not luminance equivalence. Full color differences remain in observations.
            Assert.True(allBSupportEqual, "B within-path translated glyph support differs; see observations.");

            ResolvedLabelFramePlan<SkiaPreparedTile> Plan(ScreenPoint anchor)
            {
                var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
                    localAnchors.Select((local, index) => new LabelPlacementResult($"fixed-千-{index}",
                        new ScreenPoint(anchor.X + local.X - 32, anchor.Y + local.Y - 48),
                        18, 0, color, color, 1, 0, 0, commands)).ToArray(),
                    Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
                Assert.Equal(placementCount, plan.Placements.Count);
                return plan;
            }
        }
        finally { foreach (var tile in prepared.Values) tile.Dispose(); }
    }

    private static SKColor[] Cell(SKColor[] region, int left, int top)
    {
        var pixels = new SKColor[32 * 24];
        for (var y = 0; y < 24; y++)
            for (var x = 0; x < 32; x++)
            {
                var pixel = region[(top + y) * 128 + left + x];
                pixels[y * 32 + x] = pixel;
                if (pixel == SKColors.White) continue;
                Assert.InRange(x, 1, 30);
                Assert.InRange(y, 1, 22);
            }
        Assert.Contains(pixels, pixel => pixel.Red < 200 && pixel.Green < 200 && pixel.Blue < 200);
        return pixels;
    }

    [Fact]
    public void NonWhiteSupportComparisonRejectsEmptyAndOnePixelShiftButNotShadeChanges()
    {
        var original = Enumerable.Repeat(SKColors.White, 25).ToArray();
        original[1 * 5 + 1] = SKColors.Black;
        original[2 * 5 + 2] = new SKColor(243, 243, 243);
        var shades = (SKColor[])original.Clone();
        shades[1 * 5 + 1] = new SKColor(12, 12, 12);
        shades[2 * 5 + 2] = new SKColor(245, 245, 245);
        Assert.False(original.SequenceEqual(shades));
        Assert.True(SameNonWhiteSupport(original, shades));
        Assert.False(SameNonWhiteSupport(original, Enumerable.Repeat(SKColors.White, 25).ToArray()));
        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var shifted = Enumerable.Repeat(SKColors.White, 25).ToArray();
            for (var y = 0; y < 5; y++)
                for (var x = 0; x < 5; x++)
                    if (original[y * 5 + x] != SKColors.White)
                        shifted[(y + dy) * 5 + x + dx] = original[y * 5 + x];
            Assert.False(SameNonWhiteSupport(original, shifted));
        }
    }

    private static bool SameNonWhiteSupport(SKColor[] initial, SKColor[] current) =>
        initial.Select(pixel => pixel != SKColors.White)
            .SequenceEqual(current.Select(pixel => pixel != SKColors.White));

    private void DescribeTextDifference(string path, int left, int regionLeft, int regionTop,
        SKColor[] initial, SKColor[] current)
    {
        var changed = new List<int>();
        var max = 0;
        long sum = 0;
        var whiteTransition = 0;
        var blackTransition = 0;
        var intermediate = 0;
        var other = 0;
        var alphaChanges = 0;
        for (var i = 0; i < current.Length; i++)
        {
            var a = initial[i]; var b = current[i];
            if (a == b) continue;
            changed.Add(i);
            var dr = Math.Abs(a.Red - b.Red);
            var dg = Math.Abs(a.Green - b.Green);
            var db = Math.Abs(a.Blue - b.Blue);
            var da = Math.Abs(a.Alpha - b.Alpha);
            max = Math.Max(max, Math.Max(da, Math.Max(dr, Math.Max(dg, db))));
            sum += (long)dr + dg + db;
            if (da != 0) alphaChanges++;
            bool Gray(SKColor c) => c.Red == c.Green && c.Green == c.Blue && c.Alpha == 255;
            if (!Gray(a) || !Gray(b)) other++;
            else if ((a.Red == 255) != (b.Red == 255)) whiteTransition++;
            else if ((a.Red == 0) != (b.Red == 0)) blackTransition++;
            else intermediate++;
        }
        Assert.Equal(changed.Count, whiteTransition + blackTransition + intermediate + other);
        string Box(IEnumerable<int> positions)
        {
            var p = positions.ToArray();
            return p.Length == 0 ? "empty" :
                $"({p.Min(i => i % 128)},{p.Min(i => i / 128)})-({p.Max(i => i % 128)},{p.Max(i => i / 128)})";
        }
        var nonWhite = Enumerable.Range(0, current.Length).Where(i => current[i] != SKColors.White).ToArray();
        var dark = Enumerable.Range(0, current.Length).Where(i => current[i].Red < 128).ToArray();
        long weight = 0, weightedX = 0, weightedY = 0;
        foreach (var i in nonWhite)
        {
            var w = 255 - current[i].Red;
            weight += w; weightedX += (long)(i % 128) * w; weightedY += (long)(i / 128) * w;
        }
        output.WriteLine($"{path} left={left} screenRegion=({regionLeft},{regionTop},128,96) "
            + $"anchor=({1024-left},64) changed={changed.Count} maxRGBA={max} sumRGB={sum} "
            + $"diffLocalBox={Box(changed)} whiteTransitions={whiteTransition} blackTransitions={blackTransition} "
            + $"intermediate={intermediate} other={other} alphaChanges={alphaChanges}");
        output.WriteLine(FormattableString.Invariant($"nonWhite={nonWhite.Length} localBox={Box(nonWhite)} dark={dark.Length} darkLocalBox={Box(dark)} weight={weight} localCentroid=({(double)weightedX / weight:R},{(double)weightedY / weight:R})"));
        foreach (var i in changed.OrderByDescending(i => Math.Abs(initial[i].Red - current[i].Red)).Take(5))
            output.WriteLine($"local=({i%128},{i/128}) screen=({regionLeft+i%128},{regionTop+i/128}) {initial[i]} -> {current[i]}");
    }

    private static SKColor[] TextRegion(SKImage image, int left, int top)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var result = new SKColor[128 * 96];
        for (var y = 0; y < 96; y++)
            for (var x = 0; x < 128; x++)
                result[y * 128 + x] = pixels.GetPixelColor(left + x, top + y);
        return result;
    }

    private sealed class ExistingAbGlyphFactAttribute : FactAttribute
    {
        public ExistingAbGlyphFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")))
                Skip = "Set MOSAICA_REAL_LABEL_PREVIEW_DIR to the folder of the existing PBF glyph files.";
        }
    }

    [Fact]
    public void ZoomStopKeepsOldTileSetUntilBothCurrentScaleImagesAreReady()
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        var completed = new List<SKImage>();
        var prepareCalls = 0;
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
                prepareCalls++;
            }
            using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
            var baseline = Viewport(640);
            var items = SkiaTileLayerSelection.Select(baseline, new[] { 0 }, prepared);
            var oldSet = items.Select(i => owner.GetOrCreate(i.Prepared, i.Placement, 0)).ToArray();
            var presentedSet = oldSet;
            var directCalls = 0;
            foreach (var zoom in new[] { 2.0, 2.25, 2.5, 3.0 })
            {
                var view = new ViewportSnapshot(new CameraState(baseline.Camera.CenterWorld,
                    zoom, 0, Insets.Zero), baseline.Metrics);
                Assert.Equal(items.Select(i => i.Placement).ToArray(), TileCoverage.ComputeNorthUp(
                    view.Camera.CenterWorld, zoom, view.Metrics, new TilePyramidSpec(2, 2, false)));
                Assert.All(items, i => Assert.Equal(0, i.Placement.Wrap));
                using var preview = PresentSet(view, false);
                using var direct = Render(canvas =>
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas, view.Metrics.PhysicalSize, new(0, 0));
                    using var frame = renderer.BeginFrame(surface, view);
                    foreach (var item in items)
                    {
                        Assert.Same(prepared[item.Placement.Tile], item.Prepared);
                        renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                        directCalls++;
                    }
                });
                CheckBand(preview, Math.Pow(2, zoom - 2));
                CheckBand(direct, Math.Pow(2, zoom - 2));
            }

            var finalView = new ViewportSnapshot(new CameraState(baseline.Camera.CenterWorld,
                3, 0, Insets.Zero), baseline.Metrics);
            foreach (var item in items)
            {
                using var surface = SkiaRenderSurface.CreateOwned(new SizeD(1024, 1024), 1);
                surface.Canvas.Clear(SKColors.Transparent);
                var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(item.Placement, 512));
                var tileView = new ViewportSnapshot(new CameraState(center, 3, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(1024, 1024), 1));
                using (var frame = renderer.BeginFrame(surface, tileView))
                    renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                surface.Canvas.Flush();
                completed.Add(surface.OwnedSurface!.Snapshot());
                Assert.Same(oldSet, presentedSet);
                for (var index = 0; index < oldSet.Length; index++)
                {
                    Assert.Same(oldSet[index], presentedSet[index]);
                    Assert.NotEqual(IntPtr.Zero, oldSet[index].Handle);
                    Assert.Same(oldSet[index], owner.GetOrCreate(items[index].Prepared, items[index].Placement, 0));
                }
                using var stillOld = PresentSet(finalView, false);
                CheckBand(stillOld, 2);
            }

            Assert.Equal(2, completed.Count);
            presentedSet = completed.ToArray();
            Assert.NotSame(oldSet, presentedSet);
            for (var index = 0; index < presentedSet.Length; index++)
            {
                Assert.Same(completed[index], presentedSet[index]);
                Assert.DoesNotContain(presentedSet[index], oldSet);
                Assert.Equal(1024, presentedSet[index].Width);
                Assert.Equal(1024, presentedSet[index].Height);
                Assert.NotEqual(IntPtr.Zero, presentedSet[index].Handle);
            }
            using var final = PresentSet(finalView, true);
            CheckBand(final, 2);
            Assert.Equal(2, owner.GeneratedImageCount);
            Assert.Equal(3, prepareCalls);
            Assert.Equal(8, directCalls);

            SKImage PresentSet(ViewportSnapshot view, bool currentImages) => Render(canvas =>
            {
                Assert.Same(currentImages ? completed[0] : oldSet[0], presentedSet[0]);
                Assert.Same(currentImages ? completed[1] : oldSet[1], presentedSet[1]);
                var projection = new ScreenProjector(currentImages ? view : baseline);
                var save = canvas.Save();
                try
                {
                    if (!currentImages)
                    {
                        canvas.Translate(384, 128);
                        canvas.Scale((float)Math.Pow(2, view.Camera.Zoom - 2));
                        canvas.Translate(-384, -128);
                    }
                    for (var index = 0; index < items.Count; index++)
                    {
                        var origin = projection.Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
                            new TileLocalPoint(0, 0), new TileGeometryContext(items[index].Placement, 512))));
                        canvas.DrawImage(presentedSet[index], (float)origin.X, (float)origin.Y,
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                    }
                }
                finally { canvas.RestoreToCount(save); }
            });
        }
        finally
        {
            foreach (var image in completed) image.Dispose();
            foreach (var tile in prepared.Values) tile.Dispose();
        }
    }

    private static void CheckBand(SKImage image, double scale)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        double Y(double global) => (global - 768) * scale + 128;
        foreach (var x in new[] { 380, 388 })
        {
            Assert.InRange(Y(740), 0, 255);
            Assert.True(Y(752) - Y(740) >= 12);
            Assert.Equal(SKColors.Red, pixels.GetPixelColor(x, 128));
            Assert.Equal(SKColors.White, pixels.GetPixelColor(x, (int)Math.Floor(Y(740))));
        }
        if (scale == 2)
        {
            // Marker bottom touches y=0: zero-area contact is not visible overlap.
            Assert.Equal(0, Y(704));
            Assert.True(Y(672) < 0);
        }
    }

    [Fact]
    public void ZoomPreviewImagesAndDirectDrawingFollowTheSameFixedCenter()
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":1,
                       "fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        var prepareCalls = 0;
        var directCalls = 0;
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
                prepareCalls++;
            }
            using var images = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
            var baseline = Viewport(640);
            var items = SkiaTileLayerSelection.Select(baseline, new[] { 0 }, prepared);
            var projector = new ScreenProjector(baseline);
            var retained = items.Select(item =>
            {
                var origin = projector.Project(new RenderInputPoint.World(TileGrid.TileLocalToWorld(
                    new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512))));
                return (Item: item, Image: images.GetOrCreate(item.Prepared, item.Placement, 0), Origin: origin);
            }).ToArray();

            foreach (var zoom in new[] { 2.0, 2.25, 2.5, 2.25, 2.0 })
            {
                var viewport = new ViewportSnapshot(
                    new CameraState(baseline.Camera.CenterWorld, zoom, 0, Insets.Zero), baseline.Metrics);
                var coverage = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld, zoom,
                    viewport.Metrics, new TilePyramidSpec(2, 2, false));
                Assert.Equal(items.Select(i => i.Placement).ToArray(), coverage);
                Assert.All(coverage, p => Assert.Equal(0, p.Wrap));
                var scale = Math.Pow(2, zoom - 2);
                using var imageA = Render(canvas =>
                {
                    var save = canvas.Save();
                    try
                    {
                        canvas.Translate(384, 128);
                        canvas.Scale((float)scale);
                        canvas.Translate(-384, -128);
                        foreach (var entry in retained)
                            canvas.DrawImage(entry.Image, (float)entry.Origin.X, (float)entry.Origin.Y,
                                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
                    }
                    finally { canvas.RestoreToCount(save); }
                });
                using var imageB = Render(canvas =>
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas,
                        viewport.Metrics.PhysicalSize, new PhysicalPoint(0, 0));
                    using var frame = renderer.BeginFrame(surface, viewport);
                    foreach (var item in items)
                    {
                        Assert.Same(prepared[item.Placement.Tile], item.Prepared);
                        renderer.DrawTileLayerSlice(frame, item.Prepared, item.Placement, 0);
                        directCalls++;
                    }
                });
                CheckZoomMeaning(imageA, scale);
                CheckZoomMeaning(imageB, scale);
                foreach (var entry in retained)
                    Assert.Same(entry.Image, images.GetOrCreate(entry.Item.Prepared, entry.Item.Placement, 0));
                Assert.Equal(2, images.GeneratedImageCount);
                Assert.Equal(3, prepareCalls);
            }
            Assert.Equal(10, directCalls);
            Assert.Equal(2, retained.Length);
            Assert.DoesNotContain(retained, entry => entry.Item.Placement.Tile.X == 3);
        }
        finally { foreach (var tile in prepared.Values) tile.Dispose(); }
    }

    private static void CheckZoomMeaning(SKImage image, double scale)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        double X(double global) => (global - 1024) * scale + 384;
        double Y(double global) => (global - 768) * scale + 128;
        void Check(double x, double y, SKColor expected)
        {
            Assert.InRange(x, 0, 767);
            Assert.InRange(y, 0, 255);
            Assert.Equal(expected, pixels.GetPixelColor((int)Math.Floor(x), (int)Math.Floor(y)));
        }
        foreach (var tileX in new[] { 1, 2 })
        {
            var left = tileX * 512 + 256;
            var inside = X(left + 8);
            var outside = X(left - 4);
            var markerY = Y(696); // Global marker spans y672..704; visible at all tested zooms.
            Assert.True(inside - X(left) >= 8 && X(left + 32) - inside >= 8);
            Assert.True(X(left) - outside >= 4);
            Assert.True(markerY - Y(672) >= 8 && Y(704) - markerY >= 8);
            Check(inside, markerY, SKColors.Red);
            Check(outside, markerY, SKColors.White);
            Assert.True(220 - Y(784) > 8); // Below the band and both markers.
            Check(inside, 220, SKColors.White);
        }
        foreach (var x in new[] { X(1024) - 4, X(1024) + 4 })
        {
            Assert.True(Y(768) - Y(752) >= 8 && Y(784) - Y(768) >= 8);
            Assert.True(Y(752) - Y(740) >= 8);
            Check(x, Y(768), SKColors.Red);
            Check(x, Y(740), SKColors.White);
        }
    }

    [Fact]
    public void ImageAndDirectPathsSharePreparedTilesAndFollowTheSameCamera()
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":1,
                       "fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        var prepared = new Dictionary<TileId, SkiaPreparedTile>();
        var prepareCalls = 0;
        var directCalls = 0;
        try
        {
            for (var x = 1; x <= 3; x++)
            {
                var tile = new TileId(2, x, 1);
                prepared.Add(tile, renderer.PrepareTile("s", tile, Geometry(), style, default));
                prepareCalls++;
            }

            // Declared inside try: images are disposed before the prepared owners below.
            using var images = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
            var identities = new Dictionary<TileId, SKImage>();
            foreach (var left in new[] { 640, 656, 704, 656, 640 })
            {
                var viewport = Viewport(left);
                var coverage = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld,
                    viewport.Camera.Zoom, viewport.Metrics, new TilePyramidSpec(2, 2, false));
                Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1) },
                    coverage.Select(p => p.Tile).ToArray());
                Assert.All(coverage, p => Assert.Equal(0, p.Wrap));
                var selected = SkiaTileLayerSelection.Select(viewport, new[] { 0 }, prepared);
                Assert.Equal(coverage, selected.Select(i => i.Placement).ToArray());
                var projector = new ScreenProjector(viewport);
                foreach (var item in selected)
                {
                    Assert.Same(prepared[item.Placement.Tile], item.Prepared);
                    Assert.Equal(0, item.DocumentLayerIndex);
                    var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
                        new TileGeometryContext(item.Placement, 512));
                    var origin = projector.Project(new RenderInputPoint.World(world));
                    var x = (float)origin.X;
                    var y = (float)origin.Y;
                    Assert.True(float.IsFinite(x) && float.IsFinite(y));
                    Assert.Equal(MathF.Truncate(x), x);
                    Assert.Equal(MathF.Truncate(y), y);
                    Assert.Equal(item.Placement.Tile.X * 512 - left, x);
                    Assert.Equal(-128, y);
                }

                using var imageA = Render(canvas =>
                    SkiaTileLayerPresentation.Draw(canvas, viewport, images, selected));
                using var imageB = Render(canvas =>
                {
                    using var surface = SkiaRenderSurface.Borrow(canvas,
                        viewport.Metrics.PhysicalSize, new PhysicalPoint(0, 0));
                    using var frame = renderer.BeginFrame(surface, viewport);
                    foreach (var item in selected)
                    {
                        renderer.DrawTileLayerSlice(frame, item.Prepared,
                            item.Placement, item.DocumentLayerIndex);
                        directCalls++;
                    }
                });
                CheckMeaning(imageA, left);
                CheckMeaning(imageB, left);

                Assert.Equal(2, images.GeneratedImageCount);
                foreach (var item in selected)
                {
                    var retained = images.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
                    if (identities.TryGetValue(item.Placement.Tile, out var first)) Assert.Same(first, retained);
                    else identities.Add(item.Placement.Tile, retained);
                }
                Assert.Equal(2, images.GeneratedImageCount); // Inspection must be hits, not generation.
                Assert.Equal(3, prepareCalls);
                Assert.All(prepared.Values, tile => Assert.False(tile.IsDisposed));
            }
            Assert.Equal(10, directCalls);
            Assert.Equal(2, identities.Count);
            Assert.DoesNotContain(new TileId(2, 3, 1), identities.Keys);
            Assert.Equal(2L * 512 * 512 * 4, images.RetainedPixelBytes);
        }
        finally
        {
            foreach (var tile in prepared.Values) tile.Dispose();
        }
    }

    private static SKImage Render(Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(768, 256,
            SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("CPU surface creation failed.");
        surface.Canvas.Clear(SKColors.White);
        draw(surface.Canvas);
        surface.Canvas.Flush();
        return surface.Snapshot();
    }

    private static void CheckMeaning(SKImage image, int left)
    {
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        foreach (var tileX in new[] { 1, 2 })
        {
            // Expected positions come from the fixture's global tile coordinates,
            // not the projector or either presentation implementation.
            var insideX = tileX * 512 + 264 - left;
            var outsideX = tileX * 512 + 255 - left;
            Assert.Equal(SKColors.Red, pixels.GetPixelColor(insideX, 40));
            Assert.Equal(SKColors.White, pixels.GetPixelColor(outsideX, 40));
            Assert.Equal(SKColors.White, pixels.GetPixelColor(insideX, 0));
        }
        var seam = 1024 - left;
        foreach (var x in new[] { seam - 1, seam })
        {
            Assert.Equal(SKColors.Red, pixels.GetPixelColor(x, 120));
            Assert.Equal(SKColors.White, pixels.GetPixelColor(x, 100));
        }
    }

    private static ViewportSnapshot Viewport(int left) => new(
        new CameraState(WorldAtPixel(left + 384, 768), 2, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(768, 256), 1));

    private static WorldXY WorldAtPixel(double x, double y) => new(
        (x / 2048 - 0.5) * 2 * WebMercator.WorldExtentMeters,
        (0.5 - y / 2048) * 2 * WebMercator.WorldExtentMeters);

    private static DecodedVectorTile Geometry() => new([
        new DecodedLayer("land", 2, 512,
            [Rectangle(0, 240, 512, 272), Rectangle(256, 160, 288, 192)]),
    ]);

    private static DecodedFeature Rectangle(int left, int top, int right, int bottom) => new(
        null, new MvtPolygonGeometry([
            new MvtPolygon([
                new TileLocalPoint(left, top), new TileLocalPoint(right, top),
                new TileLocalPoint(right, bottom), new TileLocalPoint(left, bottom),
            ], MvtPolygon.NoHoles),
        ]), new Dictionary<string, MvtValue>());
}
