using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FaultedFrameTests
{
    [Fact]
    public void TileRestoreFailure_FaultsFrameAndSurface_AndFrameDisposeStillRestores()
    {
        var canvas = new ThrowingCanvasAdapter { ThrowOnTileRestore = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, viewport);
        using var prepared = CreatePreparedTile();

        Assert.Throws<InvalidOperationException>(() =>
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0)));
        Assert.True(frame.IsFaulted);
        Assert.True(surface.IsFaulted);
        Assert.NotNull(surface.FaultCause);
        Assert.Contains(SKPaintStyle.Stroke, canvas.DrawStyles);
        Assert.True(canvas.Operations.LastIndexOf("concat") < canvas.Operations.LastIndexOf("clip"));

        // Frame.Dispose is still required to restore the frame checkpoint, even
        // though the tile-local restore already faulted the frame.
        frame.Dispose();
        Assert.Contains(1, canvas.RestoredCounts);
    }

    private static SkiaPreparedTile CreatePreparedTile()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads"}]}
            """);
        var path = new SKPath();
        path.MoveTo(0, 0);
        path.LineTo(10, 10);
        var linePaint = style.Layers[0].Line!;
        var feature = new SkiaPreparedFeature(
            Mosaica.Core.Mvt.MvtGeometryKind.LineString,
            [path],
            new SkiaPaintDescriptor(linePaint.Color, linePaint.Opacity, linePaint.Width),
            null);
        var batch = new SkiaExtentBatch(512, [feature]);
        var drawable = new SkiaPreparedDrawable(style.Layers[0], [batch]);
        return new SkiaPreparedTile(
            new PreparedTileKey("s", new TileId(0, 0, 0), default, style.Revision, RenderBackendKind.Skia),
            [drawable]);
    }

    private sealed class ThrowingCanvasAdapter : ICanvasAdapter
    {
        private int _saveCount = 1;

        public bool ThrowOnTileRestore { get; init; }
        public List<int> RestoredCounts { get; } = [];
        public List<SKPaintStyle> DrawStyles { get; } = [];
        public List<string> Operations { get; } = [];
        public int Save() { Operations.Add("save"); return _saveCount++; }
        public void RestoreToCount(int count)
        {
            RestoredCounts.Add(count);
            Operations.Add("restore");
            if (ThrowOnTileRestore && count == 2)
            {
                throw new InvalidOperationException("injected tile restore failure");
            }

            _saveCount = count;
        }

        public void Translate(float x, float y) { }
        public void Scale(float scale) { }
        public void RotateDegrees(float degrees) { }
        public void ClipRect(float left, float top, float right, float bottom) => Operations.Add("clip");
        public void DrawPath(SKPath path, SKPaint paint) => DrawStyles.Add(paint.Style);
        public void Concat(SKMatrix matrix) => Operations.Add("concat");
        public SKMatrix TotalMatrix => SKMatrix.Identity;
        public bool IsClipRect => true;
        public SKRectI DeviceClipBounds => new(0, 0, 100, 100);
        public int SaveCount => _saveCount;
    }
}
