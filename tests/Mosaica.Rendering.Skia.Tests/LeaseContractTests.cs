using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class LeaseContractTests
{
    [Fact]
    public async Task CoordinatorLeaseDrawsThroughRendererOverload()
    {
        var source = new FakeSource();
        var renderer = new SkiaTileRenderer();
        var options = new TileLoadCoordinatorOptions(1, 1, 2)
        {
            Decoder = static _ => SkiaTestFixtures.LineTile(),
        };
        await using var coordinator = new TileLoadCoordinator<SkiaPreparedTile>(
            source, renderer, options);
        var tile = new TileId(0, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(new TilePlacement(tile, 0), 0)],
            SkiaTestFixtures.LineStyle());
        await handle.WaitForOutcomeAsync(tile);
        using var lease = handle.TryAcquire(tile).Lease!;

        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        renderer.DrawTile(frame, lease, new TilePlacement(tile, 0));

        Assert.NotEmpty(canvas.DrawnStrokeWidths);
    }

    [Fact]
    public async Task DisposedLeaseFailsBeforeCanvasMutation()
    {
        var source = new FakeSource();
        var renderer = new SkiaTileRenderer();
        await using var coordinator = new TileLoadCoordinator<SkiaPreparedTile>(
            source,
            renderer,
            new TileLoadCoordinatorOptions(1, 1, 2)
            {
                Decoder = static _ => SkiaTestFixtures.LineTile(),
            });
        var tile = new TileId(0, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            SkiaTestFixtures.LineStyle());
        await handle.WaitForOutcomeAsync(tile);
        var lease = handle.TryAcquire(tile).Lease!;
        lease.Dispose();

        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawTile(
            frame,
            lease,
            new TilePlacement(tile, 0)));
        Assert.Empty(canvas.DrawnStrokeWidths);
    }

    [Fact]
    public async Task DrawPinKeepsNativeTileAliveAcrossConcurrentLeaseDispose()
    {
        var source = new FakeSource();
        var renderer = new SkiaTileRenderer();
        await using var coordinator = new TileLoadCoordinator<SkiaPreparedTile>(
            source,
            renderer,
            new TileLoadCoordinatorOptions(1, 1, 2)
            {
                Decoder = static _ => SkiaTestFixtures.LineTile(),
            });
        var tile = new TileId(0, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            SkiaTestFixtures.LineStyle());
        await handle.WaitForOutcomeAsync(tile);
        using var lease = handle.TryAcquire(tile).Lease!;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canvas = new TestCanvasAdapter
        {
            BeforeDraw = () =>
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            },
        };
        var drawTask = Task.Run(() =>
        {
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(20, 20)));
            renderer.DrawTile(frame, lease, new TilePlacement(tile, 0));
        });
        await entered.Task;
        var newer = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            SkiaTestFixtures.LineStyle());
        lease.Dispose();
        release.SetResult();

        await drawTask;
        await newer.WaitForOutcomeAsync(tile);
        Assert.NotEmpty(canvas.DrawnStrokeWidths);
    }

    private sealed class FakeSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(
            "s",
            new TileUriTemplate("https://example.com/{z}/{x}/{y}.pbf"),
            TileScheme.Xyz,
            new TilePyramidSpec(0, 14, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, [1]));
    }
}
