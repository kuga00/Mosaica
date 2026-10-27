using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

/// <summary>Test-only: one fill layer, fixed zoom 2/DPI 1, no symbols or I/O.</summary>
public sealed class TilePanReuseTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OffscreenRetentionReservesMissingImagesAndFailedPreparationDoesNotChangeRecency(bool stale)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), BudgetStyle(), default);
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }), static _ => { });
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Bgra8888,
            maxRetainedPixelBytes: 3 * SkiaTileLayerImages.ImagePixelBytes);
        SkiaTileLayerLeasePresentationItem Item(int wrap) => new(lease, new(tile, wrap), 0);
        var images = new List<SKImage>();
        void Prepare(params int[] wraps) => owner.PrepareBoundedWorkingSet(wraps.Select(Item).ToArray(), retainOffscreen: true);
        SKImage Image(int wrap)
        {
            Assert.True(owner.TryGetOrCreateSelected(lease, Item(wrap).Placement, 0, out var image));
            images.Add(image!);
            return image!;
        }
        Prepare(0, 1, 2);
        var a = Image(0); var b = Image(1); var c = Image(2);
        Prepare(1); // B most recent; A before C is deterministic canonical tie order.
        if (stale)
            Assert.Throws<OperationCanceledException>(() => owner.PrepareBoundedWorkingSet([Item(2)],
                () => throw new OperationCanceledException(), retainOffscreen: true));
        else
            Assert.Throws<ArgumentException>(() => owner.PrepareBoundedWorkingSet(
                [Item(2), Item(3) with { DocumentLayerIndex = 99 }], retainOffscreen: true));
        Prepare(3); // reserve missing D; retain B and A, evict C, before D exists.
        Assert.Equal(3, owner.GeneratedImageCount);
        Assert.Equal(2 * SkiaTileLayerImages.ImagePixelBytes, owner.RetainedPixelBytes);
        Assert.NotEqual(IntPtr.Zero, a.Handle);
        Assert.NotEqual(IntPtr.Zero, b.Handle);
        Assert.Equal(IntPtr.Zero, c.Handle);
        Image(3);
        Assert.Equal(3 * SkiaTileLayerImages.ImagePixelBytes, owner.RetainedPixelBytes);
        Prepare(0, 1);
        Assert.Same(a, Image(0)); Assert.Same(b, Image(1));
        Assert.Equal(4, owner.GeneratedImageCount);
        // A successful preparation persists even when subsequent drawing fails.
        Prepare(2);
        using var target = SKSurface.Create(new SKImageInfo(64, 64));
        var drawFault = new InvalidOperationException("draw");
        Assert.Same(drawFault, Record.Exception(() => SkiaTileLayerPresentation.Draw(target.Canvas,
            Viewport(512, 512, 64, 64), owner, [Item(2)], bounded: true,
            hooks: new SkiaTilePresentationTestHooks { BeforeDraw = () => throw drawFault })));
        SkiaTileLayerPresentation.Draw(target.Canvas, Viewport(512, 512, 64, 64), owner, [Item(2)], bounded: true);
        var recovered = Image(2);
        owner.Dispose();
        Assert.All(images, image => Assert.Equal(IntPtr.Zero, image.Handle));
        Assert.Equal(IntPtr.Zero, recovered.Handle);
        prepared.ThrowIfDisposed();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("stale")]
    [InlineData("draw")]
    [InlineData("dispose")]
    [InlineData("stale-dispose")]
    [InlineData("draw-dispose")]
    public void BoundedTemporaryImagesAreReleasedBeforeNextItemAndPreservePrimaryFault(string mode)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#000000"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var pins = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => { pins++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => pins--); }, static _ => { });
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888, maxRetainedPixelBytes: 0);
        SkiaTileLayerLeasePresentationItem[] items = [new(lease, new(tile, 0), 0), new(lease, new(tile, 0), 0)];
        owner.PrepareBoundedWorkingSet(items);
        using var target = SKSurface.Create(new SKImageInfo(64, 64));
        var images = new List<SKImage>();
        var stale = new OperationCanceledException("stale");
        var drawFault = new InvalidOperationException("draw");
        var disposeFault = new InvalidOperationException("dispose");
        var live = 0;
        var hooks = new SkiaTilePresentationTestHooks
        {
            AfterTemporaryCreated = image => { Assert.Equal(0, live); live++; images.Add(image); },
            BeforeDraw = () => { if (mode.StartsWith("draw")) throw drawFault; },
            AfterTemporaryDisposed = image =>
            {
                Assert.Equal(IntPtr.Zero, image.Handle);
                live--;
                if (mode.Contains("dispose")) throw disposeFault;
            }
        };
        void Draw() => SkiaTileLayerPresentation.Draw(target.Canvas, Viewport(512, 512, 64, 64), owner, items,
            () => { if (images.Count > 0 && mode.StartsWith("stale")) throw stale; },
            bounded: true, isInterruption: error => ReferenceEquals(error, stale), hooks: hooks);
        if (mode == "success") Draw();
        else
        {
            var expected = mode.StartsWith("draw") ? drawFault : mode.Contains("dispose") ? disposeFault : (Exception)stale;
            Assert.Same(expected, Record.Exception(Draw));
        }
        Assert.Equal(mode == "success" ? 2 : 1, images.Count);
        Assert.All(images, image => Assert.Equal(IntPtr.Zero, image.Handle));
        Assert.Equal(0, live);
        Assert.Equal(0, pins);
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.Equal(0, owner.GeneratedImageCount);
        // The same prepared lease remains usable after the failed presentation.
        SkiaTileLayerPresentation.Draw(target.Canvas, Viewport(512, 512, 64, 64), owner, items, bounded: true);
        Assert.Equal(0, pins);
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("surface")]
    [InlineData("pin")]
    [InlineData("diagnostics")]
    [InlineData("snapshot-surface")]
    public void TileLayerRasterReclaimsUntransferredSnapshotOnCleanupFault(string mode)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#000000"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var fault = new InvalidOperationException(mode);
        var pins = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => { pins++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { pins--; if (mode == "pin") throw fault; }); },
            static _ => { });
        SKImage? snapshot = null;
        SkiaRenderFrame? frame = null;
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var hooks = new SkiaTileRasterTestHooks
        {
            AfterSnapshot = image => { snapshot = image; if (mode.StartsWith("snapshot")) throw fault; },
            AfterSurfaceDisposed = () => { if (mode.Contains("surface")) throw new InvalidOperationException("surface"); },
            AfterDiagnostics = () => { if (mode == "diagnostics") throw fault; }
        };
        var observedFault = Record.Exception(() => SkiaTileLayerRaster.Create(renderer, lease, new(tile, 0),
            0, 2, 1, SKColorType.Rgba8888, diagnostics, observed => frame = observed, hooks));
        if (mode == "surface") Assert.Equal("surface", observedFault?.Message);
        else Assert.Same(fault, observedFault);
        Assert.NotNull(snapshot);
        Assert.Equal(IntPtr.Zero, snapshot.Handle);
        Assert.NotNull(frame);
        Assert.True(frame.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => frame.Surface.ThrowIfDisposed());
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(0, pins);
        using var recovery = SkiaTileLayerRaster.Create(renderer, prepared, new(tile, 0), 0, 2, 1, SKColorType.Rgba8888);
        Assert.NotEqual(IntPtr.Zero, recovery.Handle);
    }

    [Theory]
    [InlineData(0L, 0)]
    [InlineData(1048575L, 0)]
    [InlineData(1048576L, 1)]
    [InlineData(2097152L, 2)]
    [InlineData(4194304L, 2)]
    public void BoundedSelectionCountsDistinctKeysAndValidatesExcludedInputs(long budget, int expectedRetained)
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#000000"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }), static _ => { });
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888, maxRetainedPixelBytes: budget);
        var a = new SkiaTileLayerLeasePresentationItem(lease, new(tile, 0), 0);
        var b = new SkiaTileLayerLeasePresentationItem(lease, new(tile, 1), 0);
        SkiaTileLayerLeasePresentationItem[] items = [a, a, b];
        owner.PrepareBoundedWorkingSet(items);
        Assert.Equal(expectedRetained > 0, owner.TryGetOrCreateSelected(lease, a.Placement, 0, out var first));
        Assert.Equal(expectedRetained > 1, owner.TryGetOrCreateSelected(lease, b.Placement, 0, out _));
        Assert.Equal(expectedRetained * SkiaTileLayerImages.ImagePixelBytes, owner.RetainedPixelBytes);
        Assert.Throws<ArgumentException>(() => owner.PrepareBoundedWorkingSet([b, a with { DocumentLayerIndex = 99 }]));
        Assert.Equal(expectedRetained > 0, owner.TryGetOrCreateSelected(lease, a.Placement, 0, out var unchanged));
        Assert.Same(first, unchanged);
        using var target = SKSurface.Create(new SKImageInfo(64, 64));
        SkiaTileLayerPresentation.Draw(target.Canvas, Viewport(512, 512, 64, 64), owner, items, bounded: true);
        Assert.Equal(expectedRetained == 0 ? 3 : expectedRetained == 1 ? 1 : 0, owner.TemporaryImageCount);
        Assert.Equal(expectedRetained, owner.GeneratedImageCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void FractionalPanKeepsContinuousTileCoverageAndAddsOnlyMissingImage(bool translucent, bool whiteBackground,
        bool bounded = false)
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile(translucent ? """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"rgba(0,0,0,0.5019607843137255)","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """ : """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#000000","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        TileId[] tiles = [new(2, 1, 1), new(2, 2, 1), new(2, 1, 2), new(2, 2, 2)];
        var prepared = new List<SkiaPreparedTile>();
        var leases = new List<PreparedTileLease<SkiaPreparedTile>>();
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888,
            maxRetainedPixelBytes: bounded ? SkiaTileLayerImages.ImagePixelBytes : 64L * 1024 * 1024);
        try
        {
            foreach (var tile in tiles)
                prepared.Add(renderer.PrepareTile("s", tile,
                    new DecodedVectorTile([new DecodedLayer("land", 2, 512, [Rectangle(0, 0, 512, 512)])]), style, default));
            var items = prepared.Select(p => new SkiaTileLayerPresentationItem(p, new(p.Key.Tile, 0), 0)).ToArray();
            foreach (var p in prepared)
                leases.Add(new PreparedTileLease<SkiaPreparedTile>(p.Key,
                    _ => new LeaseDrawPin<SkiaPreparedTile>(p, static () => { }), static _ => { }));
            var leaseItems = leases.Select(l => new SkiaTileLayerLeasePresentationItem(l, new(l.Key.Tile, 0), 0)).ToArray();
            var originals = new Dictionary<TileId, SKImage>();
            // These are explicit complete item sets, not incomplete Hosting frames.
            Check(0, 0, 3);
            Assert.Equal(bounded ? 1 : 3, owner.GeneratedImageCount);
            Check(0, 0, 4);
            Assert.Equal(bounded ? 1 : 4, owner.GeneratedImageCount);
            foreach (var fraction in new[] { .25, .5, .75, -.25, -.5, -.75, 0 })
            {
                Check(fraction, 0, 4);
                Check(0, fraction, 4);
                Check(fraction, fraction, 4);
            }

            void Check(double dx, double dy, int count)
            {
                const int width = 513, height = 515;
                var viewport = new ViewportSnapshot(
                    new CameraState(WorldAtPixel(768 + dx + width / 2.0, 768 + dy + height / 2.0), 2, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(width, height), 1));
                using var raster = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                raster.Canvas.Clear(whiteBackground ? SKColors.White : SKColors.Transparent);
                if (bounded)
                {
                    var selected = leaseItems.Take(count).ToArray();
                    owner.PrepareBoundedWorkingSet(selected);
                    var temporaryBefore = owner.TemporaryImageCount;
                    using var surface = SkiaRenderSurface.Borrow(raster.Canvas, new SizeD(width, height), new PhysicalPoint(0, 0));
                    using (var frame = renderer.BeginFrame(surface, viewport))
                        SkiaTileLayerPresentation.Draw(raster.Canvas, viewport, owner, selected, bounded: true);
                    Assert.Equal(count - 1, owner.TemporaryImageCount - temporaryBefore);
                    Assert.Equal(SkiaTileLayerImages.ImagePixelBytes, owner.RetainedPixelBytes);
                }
                else SkiaTileLayerPresentation.Draw(raster.Canvas, viewport, owner, items.Take(count).ToArray());
                foreach (var item in items.Take(bounded ? 1 : count))
                {
                    var image = owner.GetOrCreate(item.Prepared, item.Placement, 0);
                    if (originals.TryGetValue(item.Placement.Tile, out var prior)) Assert.Same(prior, image);
                    else originals.Add(item.Placement.Tile, image);
                }
                Assert.Equal(bounded ? 1 : count, owner.GeneratedImageCount);
                using var snapshot = raster.Snapshot();
                using var pixels = snapshot.PeekPixels();
                Assert.NotNull(pixels);
                Assert.Equal(SKColorType.Rgba8888, pixels.Info.ColorType);
                Assert.Equal(SKAlphaType.Premul, pixels.Info.AlphaType);
                var bytes = new byte[pixels.RowBytes * height];
                System.Runtime.InteropServices.Marshal.Copy(pixels.GetPixels(), bytes, 0, bytes.Length);
                var seamSamples = 0;
                var intersectionSamples = 0;
                string? mismatch = null;
                for (var y = 2; y < height - 2; y++)
                for (var x = 2; x < width - 2; x++)
                {
                    var seamX = 256 - dx;
                    var seamY = 256 - dy;
                    // Before arrival, the bottom-right world quadrant is deliberately absent.
                    if (count == 3 && (Math.Abs(x + .5 - seamX) < 2 || Math.Abs(y + .5 - seamY) < 2)) continue;
                    var missing = count == 3 && x + .5 > seamX && y + .5 > seamY;
                    byte rgb = missing ? (whiteBackground ? (byte)255 : (byte)0)
                        : whiteBackground && translucent ? (byte)127 : (byte)0;
                    byte alpha = missing ? (whiteBackground ? (byte)255 : (byte)0)
                        : whiteBackground || !translucent ? (byte)255 : (byte)128;
                    var index = y * pixels.RowBytes + 4 * x;
                    if (bytes[index] != rgb || bytes[index + 1] != rgb || bytes[index + 2] != rgb || bytes[index + 3] != alpha)
                        mismatch ??= $"pan=({dx},{dy}) tiles={count} pixel=({x},{y}) expected=({rgb},{rgb},{rgb},{alpha}) actual=({bytes[index]},{bytes[index + 1]},{bytes[index + 2]},{bytes[index + 3]})";
                    if (Math.Abs(x + .5 - seamX) <= 2 || Math.Abs(y + .5 - seamY) <= 2) seamSamples++;
                    if (Math.Abs(x + .5 - seamX) <= 2 && Math.Abs(y + .5 - seamY) <= 2) intersectionSamples++;
                }
                Assert.True(mismatch is null, mismatch);
                if (count == 4) { Assert.True(seamSamples > 0); Assert.True(intersectionSamples > 0); }
                var projector = new ScreenProjector(viewport);
                var origins = items.Select(item =>
                {
                    var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512));
                    return projector.Project(new RenderInputPoint.World(world));
                }).ToArray();
                Assert.Equal((float)origins[0].X + 512, (float)origins[1].X);
                Assert.Equal((float)origins[0].Y + 512, (float)origins[2].Y);
            }
        }
        finally
        {
            owner.Dispose();
            foreach (var lease in leases) lease.Dispose();
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public void FractionalPanPreservesIndependentWorldBandsAndMarkers()
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"bands","type":"fill","source":"s","source-layer":"bands",
              "paint":{"fill-color":"#000000","fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"marker","type":"fill","source":"s","source-layer":"marker",
              "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        TileId[] tiles = [new(2, 1, 1), new(2, 2, 1), new(2, 1, 2), new(2, 2, 2)];
        var prepared = new List<SkiaPreparedTile>();
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Rgba8888);
        try
        {
            foreach (var tile in tiles)
            {
                var x = tile.X == 1 ? 504 : 0;
                var y = tile.Y == 1 ? 504 : 0;
                // Independent world bands [1016,1032) in each axis, clipped into each tile.
                prepared.Add(renderer.PrepareTile("s", tile, new DecodedVectorTile([
                    new DecodedLayer("bands", 2, 512, [Rectangle(x, 0, x + 8, 512), Rectangle(0, y, 512, y + 8)]),
                    new DecodedLayer("marker", 2, 512, [Rectangle(128, 128, 144, 144)])]), style, default));
            }
            var items = Enumerable.Range(0, 2).SelectMany(layer => prepared.Select(p =>
                new SkiaTileLayerPresentationItem(p, new(p.Key.Tile, 0), layer))).ToArray();
            var images = new Dictionary<(TileId, int), SKImage>();
            foreach (var delta in new[] { 0, .25, .5, .75, -.25, -.5, -.75, 0 })
            foreach (var direction in new[] { (1, 0), (0, 1), (1, 1) })
            {
                var left = 768 + delta * direction.Item1;
                var top = 768 + delta * direction.Item2;
                const int width = 513, height = 515;
                var viewport = new ViewportSnapshot(new CameraState(WorldAtPixel(left + width / 2.0,
                    top + height / 2.0), 2, 0, Insets.Zero), new ViewportMetrics(new SizeD(width, height), 1));
                using var raster = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                raster.Canvas.Clear(SKColors.White);
                SkiaTileLayerPresentation.Draw(raster.Canvas, viewport, owner, items);
                foreach (var item in items)
                {
                    var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
                    var key = (item.Placement.Tile, item.DocumentLayerIndex);
                    if (images.TryGetValue(key, out var old)) Assert.Same(old, image);
                    else images.Add(key, image);
                }
                Assert.Equal(8, owner.GeneratedImageCount);
                using var snapshot = raster.Snapshot();
                using var pixels = SKBitmap.FromImage(snapshot);
                var markerLeft = 1152 - left;
                var markerTop = 1152 - top;
                var redBounds = new List<(int X, int Y)>();
                for (var y = 2; y < height - 2; y++)
                for (var x = 2; x < width - 2; x++)
                {
                    var wx = x + .5 + left;
                    var wy = y + .5 + top;
                    var actual = pixels.GetPixel(x, y);
                    if (actual.Red > 200 && actual.Green < 50 && actual.Blue < 50) redBounds.Add((x, y));
                    var insideBand = wx > 1018 && wx < 1030 || wy > 1018 && wy < 1030;
                    var outsideBand = (wx < 1014 || wx > 1034) && (wy < 1014 || wy > 1034);
                    var insideMarker = wx > 1154 && wx < 1166 && wy > 1154 && wy < 1166;
                    var outsideMarker = wx < 1150 || wx > 1170 || wy < 1150 || wy > 1170;
                    if (insideMarker) Assert.Equal(SKColors.Red, actual);
                    else if (outsideMarker && insideBand) Assert.Equal(SKColors.Black, actual);
                    else if (outsideMarker && outsideBand) Assert.Equal(SKColors.White, actual);
                }
                Assert.NotEmpty(redBounds);
                Assert.InRange(Math.Abs(redBounds.Min(p => p.X) - markerLeft), 0, 1);
                Assert.InRange(Math.Abs(redBounds.Max(p => p.X) + 1 - (markerLeft + 16)), 0, 1);
                Assert.InRange(Math.Abs(redBounds.Min(p => p.Y) - markerTop), 0, 1);
                Assert.InRange(Math.Abs(redBounds.Max(p => p.Y) + 1 - (markerTop + 16)), 0, 1);
            }
        }
        finally
        {
            owner.Dispose();
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public void FractionalTileEdgesRemainSharedAcrossWrapAndOffscreenPlacements()
    {
        foreach (var dx in new[] { -.75, -.5, -.25, 0, .25, .5, .75 })
        foreach (var wrap in new[] { -1, 0, 1 })
        {
            var left = 1792 + wrap * 2048 + dx;
            var viewport = new ViewportSnapshot(new CameraState(WorldAtPixel(left + 513 / 2.0, 768 + 515 / 2.0),
                2, 0, Insets.Zero), new ViewportMetrics(new SizeD(513, 515), 1));
            var projector = new ScreenProjector(viewport);
            float X(int x, int worldCopy)
            {
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
                    new TileGeometryContext(new TilePlacement(new TileId(2, x, 1), worldCopy), 512));
                var actual = (float)projector.Project(new RenderInputPoint.World(world)).X;
                Assert.True(float.IsFinite(actual));
                return actual;
            }
            Assert.Equal(X(3, wrap) + 512, X(0, wrap + 1));
            Assert.Equal(X(1, wrap) + 512, X(2, wrap)); // Both origins outside this viewport.
        }
    }

    [Fact]
    public void SerializedImageOwnerRequiresItsGateEvenOnCreationThread()
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), BudgetStyle(), default);
        var gate = new object();
        var owner = SkiaTileLayerImages.CreateForSerializedAccess(renderer, SKColorType.Bgra8888, gate, 2 * 1024 * 1024);
        SKImage? image = null;
        try
        {
            Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(prepared, new(tile, 0), 0));
            Assert.Throws<InvalidOperationException>(() => owner.RetainOnly([]));
            Assert.Throws<InvalidOperationException>(owner.Dispose);
            lock (gate) image = owner.GetOrCreate(prepared, new(tile, 0), 0);
            Assert.NotEqual(IntPtr.Zero, image.Handle);
        }
        finally { lock (gate) owner.Dispose(); }
        Assert.NotNull(image);
        Assert.Equal(IntPtr.Zero, image.Handle);
        prepared.ThrowIfDisposed();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("disposed")]
    [InlineData("placement")]
    [InlineData("layer")]
    public void WorkingSetValidatesAllInputsBeforeRetirementAndReleasesOnlyImages(string invalid)
    {
        const long bytes = 512L * 512 * 4;
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), BudgetStyle(), default);
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        PreparedTileLease<SkiaPreparedTile> Lease() => new(prepared.Key,
            _ => { acquired++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => released++); },
            _ => leaseReleases++);
        using var lease = Lease();
        using var disposed = Lease();
        disposed.Dispose();
        var priorReleases = leaseReleases;
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Bgra8888);
        var red = owner.GetOrCreate(lease, placement, 0);
        var blue = owner.GetOrCreate(lease, placement, 1);
        var bad = invalid switch
        {
            "null" => new SkiaTileLayerLeasePresentationItem(null!, placement, 0),
            "disposed" => new(disposed, placement, 0),
            "placement" => new(lease, new(new TileId(2, 2, 1), 0), 0),
            _ => new(lease, placement, 999)
        };
        var failure = Record.Exception(() => owner.RetainOnly([new(lease, placement, 1), bad]));
        if (invalid == "null") Assert.IsType<ArgumentNullException>(failure);
        else if (invalid == "disposed") Assert.IsType<ObjectDisposedException>(failure);
        else Assert.IsType<ArgumentException>(failure);
        Assert.Equal(2 * bytes, owner.RetainedPixelBytes);
        Assert.Equal(2, owner.GeneratedImageCount);
        Assert.NotEqual(IntPtr.Zero, red.Handle);
        Assert.NotEqual(IntPtr.Zero, blue.Handle);
        Assert.Same(red, owner.GetOrCreate(lease, placement, 0));
        Assert.Same(blue, owner.GetOrCreate(lease, placement, 1));
        Assert.Equal(acquired, released);
        Assert.Equal(priorReleases, leaseReleases);
        Assert.False(lease.IsDisposed);
        Assert.Throws<ArgumentNullException>(() => owner.RetainOnly(null!));
        Exception? wrongThread = null;
        var thread = new Thread(() =>
        {
            try { owner.RetainOnly([]); }
            catch (Exception error) { wrongThread = error; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.IsType<InvalidOperationException>(wrongThread);
        Assert.Equal(2 * bytes, owner.RetainedPixelBytes);
        owner.RetainOnly([new(lease, placement, 1)]);
        Assert.Equal(IntPtr.Zero, red.Handle);
        Assert.NotEqual(IntPtr.Zero, blue.Handle);
        Assert.Equal(bytes, owner.RetainedPixelBytes);
        owner.RetainOnly([new(lease, placement, 1)]);
        Assert.Same(blue, owner.GetOrCreate(lease, placement, 1));
        Assert.Equal(2, owner.GeneratedImageCount);
        owner.RetainOnly([]);
        Assert.Equal(IntPtr.Zero, blue.Handle);
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.Equal(2, owner.GeneratedImageCount);
        prepared.ThrowIfDisposed();
        Assert.False(lease.IsDisposed);
        Assert.Equal(priorReleases, leaseReleases);
        Assert.Equal(acquired, released);
        owner.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owner.RetainOnly([]));
    }

    [Theory]
    [InlineData(SKColorType.Bgra8888)]
    [InlineData(SKColorType.Rgba8888)]
    public void TileLayerImageBudgetRejectsNewImagesButPreservesRetainedPresentation(SKColorType colorType)
    {
        const long imageBytes = 512L * 512 * 4; // Independent expected pixel accounting.
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var style = BudgetStyle();
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        using var other = renderer.PrepareTile("s", tile, Geometry(128), style, default);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var owner = new SkiaTileLayerImages(renderer, colorType, diagnostics, 2 * imageBytes);
        var red = owner.GetOrCreate(prepared, placement, 0);
        var blue = owner.GetOrCreate(prepared, placement, 1);
        using var initial = SKSurface.Create(new SKImageInfo(64, 64, colorType, SKAlphaType.Premul));
        initial.Canvas.Clear(SKColors.White);
        SkiaTileLayerPresentationItem[] items = [new(prepared, placement, 0), new(prepared, placement, 1)];
        SkiaTileLayerPresentation.Draw(initial.Canvas, Viewport(752, 656, 64, 64), owner, items);
        using var initialImage = initial.Snapshot();
        using var initialPixels = SKBitmap.FromImage(initialImage);
        Assert.NotEqual(SKColors.White, initialPixels.GetPixel(24, 24));
        using var before = SKBitmap.FromImage(red);
        var beforePixels = before.Pixels;
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(other.Key,
            _ => { acquired++; return new LeaseDrawPin<SkiaPreparedTile>(other, () => released++); },
            _ => leaseReleases++);
        Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(lease, placement, 0));
        Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(other, placement, 0));
        Assert.Equal(1, acquired);
        Assert.Equal(acquired, released);
        Assert.Equal(0, leaseReleases);
        Assert.False(lease.IsDisposed);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(2, owner.GeneratedImageCount);
        Assert.Equal(2 * imageBytes, owner.RetainedPixelBytes);
        Assert.Same(red, owner.GetOrCreate(prepared, placement, 0));
        Assert.Same(blue, owner.GetOrCreate(prepared, placement, 1));
        using var after = SKBitmap.FromImage(red);
        Assert.Equal(beforePixels, after.Pixels);
        using var result = SKSurface.Create(new SKImageInfo(64, 64, colorType, SKAlphaType.Premul));
        result.Canvas.Clear(SKColors.White);
        SkiaTileLayerPresentation.Draw(result.Canvas, Viewport(752, 656, 64, 64), owner, items);
        using var resultImage = result.Snapshot();
        using var pixels = SKBitmap.FromImage(resultImage);
        Assert.Equal(initialPixels.Pixels, pixels.Pixels);
        Assert.Equal(SKColors.White, pixels.GetPixel(63, 63));
        owner.Dispose();
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.Equal(IntPtr.Zero, red.Handle);
        Assert.Equal(IntPtr.Zero, blue.Handle);
        prepared.ThrowIfDisposed();
        other.ThrowIfDisposed();

        Assert.Throws<ArgumentOutOfRangeException>(() => new SkiaTileLayerImages(renderer, colorType, maxRetainedPixelBytes: -1));
        foreach (var budget in new[] { 0L, imageBytes - 1, 2 * imageBytes - 1 })
        {
            var counts = new SkiaRenderSurfaceDiagnostics();
            using var small = new SkiaTileLayerImages(renderer, colorType, counts, budget);
            if (budget >= imageBytes) small.GetOrCreate(prepared, placement, 0);
            var expectedCount = budget >= imageBytes ? 1 : 0;
            Assert.Throws<InvalidOperationException>(() => small.GetOrCreate(prepared, placement, 1));
            Assert.Equal(expectedCount, small.GeneratedImageCount);
            Assert.Equal(expectedCount, counts.OwnedSurfaceCreateCount);
            Assert.Equal(expectedCount * imageBytes, small.RetainedPixelBytes);
        }
    }

    [Fact]
    public void TileLayerImageBudgetDoesNotChargeFailedGeneration()
    {
        const long imageBytes = 512L * 512 * 4;
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), BudgetStyle(), default);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Bgra8888, diagnostics, imageBytes);
        var previous = SkiaTileRenderer.GeometryResourceFaultForTesting;
        var failure = new InvalidOperationException("budget generation failure");
        try
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
                point == SkiaGeometryDrawResourceFaultPoint.PaintCreate ? failure : null;
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(prepared, placement, 0)));
        }
        finally { SkiaTileRenderer.GeometryResourceFaultForTesting = previous; }
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.Equal(0, owner.GeneratedImageCount);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        var image = owner.GetOrCreate(prepared, placement, 0);
        Assert.Equal(imageBytes, owner.RetainedPixelBytes);
        Assert.Equal(1, owner.GeneratedImageCount);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(264, 168));
        owner.Dispose();
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.Equal(IntPtr.Zero, image.Handle);
    }

    private static CompiledStyle BudgetStyle() => StyleCompiler.Compile("""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
         "layers":[
          {"id":"red","type":"fill","source":"s","source-layer":"land",
           "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
          {"id":"blue","type":"fill","source":"s","source-layer":"land",
           "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
        """);

    [Fact]
    public async Task CoordinatorLeasesShareRetainedLayerImagesWithoutTransferringOwnership()
    {
        var tile = new TileId(14, 8192, 8192);
        var placement = new TilePlacement(tile, 0);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        await using var coordinator = new TileLoadCoordinator<SkiaPreparedTile>(
            new RetainedLayerSource(), renderer, new TileLoadCoordinatorOptions(1, 1, 2)
            { Decoder = static _ => Geometry(256) });
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(placement, 0)], style);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var outcome = await handle.WaitForOutcomeAsync(tile, timeout.Token);
        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        var firstResult = handle.TryAcquire(tile);
        Assert.Equal(TileLoadOutcomeKind.Ready, firstResult.Outcome.Kind);
        using var first = firstResult.Lease;
        Assert.NotNull(first);
        var secondResult = handle.TryAcquire(tile);
        Assert.Equal(TileLoadOutcomeKind.Ready, secondResult.Outcome.Kind);
        using var second = secondResult.Lease;
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        // No await from here through owner/canvas/lease disposal. Owner remains on its creation thread.
        using var referencePrepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(272.0 / 512 * span, -176.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1)); // left240/top144: entirely inside one tile.
        var info = new SKImageInfo(64, 64);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        using var direct = SKSurface.Create(info);
        direct.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTileLayerSlice(frame, referencePrepared, placement, 0);
            renderer.DrawTileLayerSlice(frame, referencePrepared, placement, 1);
        }
        using var directImage = direct.Snapshot();
        using var expected = SKBitmap.FromImage(directImage);
        SKImage[]? retained = null;
        foreach (var lease in new[] { first, second })
        {
            var selected = SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1],
                new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [tile] = lease });
            Assert.Empty(selected.MissingPlacements);
            Assert.Equal(new[] { (placement, 0), (placement, 1) },
                selected.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            Assert.All(selected.Items, item => Assert.Same(lease, item.Lease));
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(result.Canvas, viewport, owner, selected.Items);
            Assert.Equal(2, owner.GeneratedImageCount);
            SKImage[] images = [owner.GetOrCreate(lease, placement, 0), owner.GetOrCreate(lease, placement, 1)];
            if (retained is not null)
                for (var i = 0; i < 2; i++) Assert.Same(retained[i], images[i]);
            retained = images;
            using var resultImage = result.Snapshot();
            using var actual = SKBitmap.FromImage(resultImage);
            Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(24, 24));
            Assert.Equal(SKColors.White, actual.GetPixel(63, 63));
            Assert.Equal(expected.Pixels, actual.Pixels);
            Assert.False(lease.IsDisposed);
            if (ReferenceEquals(lease, first)) first.Dispose();
        }
        owner.Dispose();
        Assert.False(second.IsDisposed);
        using var afterOwner = SKSurface.Create(info);
        afterOwner.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(afterOwner.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTileLayerSlice(frame, second, placement, 0);
            renderer.DrawTileLayerSlice(frame, second, placement, 1);
        }
        using var afterImage = afterOwner.Snapshot();
        using var afterPixels = SKBitmap.FromImage(afterImage);
        Assert.Equal(expected.Pixels, afterPixels.Pixels);
    }

    private sealed class RetainedLayerSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
            => new(MvtFetchResult.FromData(tile, [1]));
    }

    [Fact]
    public void Zoom14LeaseSelectionMatchesDirectPanAndReusesImagesOnReturn()
    {
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        PreparedTileLease<SkiaPreparedTile> Lease(SkiaPreparedTile raw) => new(raw.Key,
            _ => { acquired++; return new LeaseDrawPin<SkiaPreparedTile>(raw, () => released++); },
            _ => leaseReleases++);
        using var la = Lease(pa);
        using var lb = Lease(pb);
        var ready = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [b] = lb };
        var raw = new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [b] = pb };
        var expectedItems = new[] { (new TilePlacement(a, 0), 0), (new TilePlacement(b, 0), 0),
            (new TilePlacement(a, 0), 1), (new TilePlacement(b, 0), 1) };
        var info = new SKImageInfo(768, 256);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        var retained = new Dictionary<(TileId, int), SKImage>();
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left, double zoom = 14, double dpi = 1) => new(
            new CameraState(new WorldXY((left + 384) / 512.0 * span, -256.0 / 512 * span), zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), dpi));
        foreach (var left in new[] { 128, 192, 128 })
        {
            var viewport = At(left);
            var before = acquired;
            var selected = SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1], ready);
            Assert.Empty(selected.MissingPlacements);
            Assert.Equal(expectedItems, selected.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            Assert.Equal(before + 2, acquired);
            Assert.Equal(acquired, released);
            foreach (var item in selected.Items) Assert.Same(ready[item.Placement.Tile], item.Lease);
            var rawSelected = SkiaTileLayerSelection.Select(viewport, [0, 1], raw);
            Assert.Equal(expectedItems, rawSelected.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(result.Canvas, viewport, owner, selected.Items);
            foreach (var item in selected.Items)
            {
                var key = (item.Placement.Tile, item.DocumentLayerIndex);
                var image = owner.GetOrCreate(item.Lease, item.Placement, item.DocumentLayerIndex);
                retained.TryAdd(key, image);
                Assert.Same(retained[key], image);
            }
            Assert.Equal(4, owner.GeneratedImageCount);
            using var direct = SKSurface.Create(info);
            direct.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
                foreach (var layer in new[] { 0, 1 })
                {
                    renderer.DrawTileLayerSlice(frame, pa, new(a, 0), layer);
                    renderer.DrawTileLayerSlice(frame, pb, new(b, 0), layer);
                }
            using var actualImage = result.Snapshot();
            using var referenceImage = direct.Snapshot();
            using var actual = SKBitmap.FromImage(actualImage);
            using var reference = SKBitmap.FromImage(referenceImage);
            foreach (var x in new[] { 264 - left, 648 - left })
            {
                Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(x, 40));
                Assert.Equal(SKColors.White, actual.GetPixel(x - 9, 40));
            }
            var differences = 0;
            for (var y = 0; y < info.Height; y++)
            for (var x = 0; x < info.Width; x++)
                if (actual.GetPixel(x, y) != reference.GetPixel(x, y)) differences++;
            Assert.Equal(0, differences);
            Assert.Equal(acquired, released);
        }
        foreach (var viewport in new[] { At(128, 14.5), At(128, dpi: 2), At(128, 31), At(128, -1) })
        {
            Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1], ready));
            Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [0, 1], raw));
            Assert.Equal(acquired, released);
        }
        var wrong = new TileId(2, 1, 1);
        using var wrongPrepared = renderer.PrepareTile("s", wrong, Geometry(256), style, default);
        using var wrongLease = Lease(wrongPrepared);
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.SelectAvailable(At(128), [0, 1],
            new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [wrong] = wrongLease }));
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(At(128), [0, 1],
            new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [wrong] = wrongPrepared }));
        Assert.Equal(acquired, released);
        Assert.Equal(4, owner.GeneratedImageCount);
        owner.Dispose();
        Assert.Equal(0, leaseReleases);
        Assert.False(la.IsDisposed);
        Assert.False(lb.IsDisposed);
    }

    [Fact]
    public void LeaseSelectionFeedsPresentationWithPartialThenCompleteTiles()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        var releaseOrder = new List<TileId>();
        PreparedTileLease<SkiaPreparedTile> Lease(SkiaPreparedTile raw) => new(raw.Key,
            _ => { acquired++; return new LeaseDrawPin<SkiaPreparedTile>(raw, () => { released++; releaseOrder.Add(raw.Key.Tile); }); },
            _ => leaseReleases++);
        using var la = Lease(pa);
        using var lb = Lease(pb);
        var ready = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la };
        var viewport = Viewport(640, 640);
        var info = new SKImageInfo(768, 256);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        SKImage[]? retainedA = null;
        foreach (var complete in new[] { false, true })
        {
            if (complete) ready.Add(b, lb);
            releaseOrder.Clear();
            var before = acquired;
            var selected = SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1], ready);
            Assert.Equal(before + (complete ? 2 : 1), acquired);
            Assert.Equal(acquired, released); // Selection keeps no pin alive.
            Assert.Equal(complete ? new[] { b, a } : new[] { a }, releaseOrder);
            Assert.Equal(complete ? Array.Empty<TilePlacement>() : new[] { new TilePlacement(b, 0) }, selected.MissingPlacements);
            var expectedTiles = complete ? new[] { a, b } : new[] { a };
            Assert.Equal(expectedTiles.Select(t => (new TilePlacement(t, 0), 0))
                .Concat(expectedTiles.Select(t => (new TilePlacement(t, 0), 1))).ToArray(),
                selected.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            foreach (var item in selected.Items) Assert.Same(ready[item.Placement.Tile], item.Lease);
            if (complete)
            {
                var strict = SkiaTileLayerSelection.Select(viewport, [0, 1], ready);
                Assert.Equal(selected.Items.ToArray(), strict.ToArray());
            }
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(result.Canvas, viewport, owner, selected.Items);
            Assert.Equal(complete ? 4 : 2, owner.GeneratedImageCount);
            SKImage[] imagesA = [owner.GetOrCreate(la, new(a, 0), 0), owner.GetOrCreate(la, new(a, 0), 1)];
            if (retainedA is not null)
                for (var i = 0; i < 2; i++) Assert.Same(retainedA[i], imagesA[i]);
            retainedA = imagesA;
            using var reference = SKSurface.Create(info);
            reference.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(reference.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
                foreach (var layer in new[] { 0, 1 })
                foreach (var tile in expectedTiles) // Explicit readiness subset, independent of selection output.
                    renderer.DrawTileLayerSlice(frame, tile == a ? pa : pb, new(tile, 0), layer);
            using var image = result.Snapshot();
            using var referenceImage = reference.Snapshot();
            using var actual = SKBitmap.FromImage(image);
            using var expected = SKBitmap.FromImage(referenceImage);
            Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(136, 40));
            Assert.Equal(complete ? new SKColor(127, 63, 191, 255) : SKColors.White, actual.GetPixel(520, 40));
            var differences = 0;
            for (var y = 0; y < info.Height; y++)
            for (var x = 0; x < info.Width; x++)
                if (actual.GetPixel(x, y) != expected.GetPixel(x, y)) differences++;
            Assert.Equal(0, differences);
            Assert.Equal(acquired, released);
        }
        owner.Dispose();
        Assert.Equal(0, leaseReleases);
        Assert.False(la.IsDisposed);
        Assert.False(lb.IsDisposed);
    }

    [Fact]
    public void LeaseSelectionReleasesPinsInReverseOrderOnEveryValidationFailure()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var c = new TileId(2, 3, 1); // Offscreen lease still participates in lifetime validation.
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"red","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(256), style, default);
        using var pc = renderer.PrepareTile("s", c, Geometry(256), style, default);
        var acquired = new List<TileId>();
        var released = new List<TileId>();
        var leaseReleases = 0;
        PreparedTileLease<SkiaPreparedTile> Lease(SkiaPreparedTile raw, PreparedTileKey? key = null) => new(key ?? raw.Key,
            _ => { acquired.Add(raw.Key.Tile); return new LeaseDrawPin<SkiaPreparedTile>(raw, () => released.Add(raw.Key.Tile)); },
            _ => leaseReleases++);
        using var la = Lease(pa);
        using var lb = Lease(pb);
        using var lc = Lease(pc);
        lc.Dispose();
        // Same TileId but different source: full PreparedTileKey, not just tile, must match.
        using var foreign = renderer.PrepareTile("foreign", b, Geometry(256), style, default);
        using var badKey = Lease(pb, foreign.Key);
        var viewport = Viewport(640, 640);
        var valid = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [b] = lb };
        void Check<T>(Action action, params TileId[] expectedAcquired) where T : Exception
        {
            acquired.Clear();
            released.Clear();
            Assert.Throws<T>(action);
            Assert.Equal(expectedAcquired, acquired);
            Assert.Equal(expectedAcquired.Reverse().ToArray(), released);
            Assert.Equal(1, leaseReleases); // Only explicit disposal of lc.
            Assert.False(la.IsDisposed);
            Assert.False(lb.IsDisposed);
        }
        Check<ObjectDisposedException>(() => SkiaTileLayerSelection.SelectAvailable(viewport, [0],
            new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [b] = lb, [c] = lc }), a, b);
        Check<ArgumentException>(() => SkiaTileLayerSelection.SelectAvailable(viewport, [0],
            new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [b] = badKey }), a, b);
        Check<ArgumentException>(() => SkiaTileLayerSelection.SelectAvailable(viewport, [9], valid), a, b);
        Check<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [0],
            new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la }), a);
        Check<ArgumentException>(() => SkiaTileLayerSelection.SelectAvailable(viewport, [0],
            new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>> { [a] = la, [c] = lb }), a, b);
        // Failure neither disposes nor poisons borrowed leases/prepared objects.
        Assert.Equal(2, SkiaTileLayerSelection.Select(viewport, [0], valid).Count);
        pa.ThrowIfDisposed();
        pb.ThrowIfDisposed();
    }

    [Fact]
    public void LeasePresentationReusesImagesAcrossLeasesAndPreservesPixelsAndOwnership()
    {
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var acquired = 0;
        var released = 0;
        var active = 0;
        var leaseReleases = 0;
        PreparedTileLease<SkiaPreparedTile> Lease() => new(prepared.Key,
            _ => { acquired++; active++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { released++; active--; }); },
            _ => leaseReleases++);
        using var first = Lease();
        using var second = Lease();
        var info = new SKImageInfo(64, 64);
        var viewport = Viewport(752, 656, 64, 64);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        SKImage[]? retained = null;
        foreach (var lease in new[] { first, second })
        {
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Lime };
            result.Canvas.DrawRect(0, 0, 2, 2, paint);
            SkiaTileLayerLeasePresentationItem[] items = [new(lease, placement, 0), new(lease, placement, 1)];
            var beforePins = acquired;
            var matrix = result.Canvas.TotalMatrix;
            var clip = result.Canvas.DeviceClipBounds;
            var saveCount = result.Canvas.SaveCount;
            SkiaTileLayerPresentation.Draw(result.Canvas, viewport, owner, items);
            Assert.Equal(beforePins + 2, acquired); // Both misses and subsequent hits take pins.
            Assert.Equal(acquired, released);
            Assert.Equal(0, active);
            Assert.Equal(2, owner.GeneratedImageCount); // 2 -> 2 across different leases.
            SKImage[] images = [owner.GetOrCreate(lease, placement, 0), owner.GetOrCreate(lease, placement, 1)];
            if (retained is not null)
                for (var i = 0; i < images.Length; i++) Assert.Same(retained[i], images[i]);
            retained = images;
            Assert.Equal(matrix, result.Canvas.TotalMatrix);
            Assert.Equal(clip, result.Canvas.DeviceClipBounds);
            Assert.Equal(saveCount, result.Canvas.SaveCount);
            result.Canvas.DrawRect(2, 0, 2, 2, paint); // Borrowed canvas is still usable.

            using var reference = SKSurface.Create(info);
            reference.Canvas.Clear(SKColors.White);
            reference.Canvas.DrawRect(0, 0, 4, 2, paint);
            using (var surface = SkiaRenderSurface.Borrow(reference.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
            {
                renderer.DrawTileLayerSlice(frame, prepared, placement, 0);
                renderer.DrawTileLayerSlice(frame, prepared, placement, 1);
            }
            using var actualImage = result.Snapshot();
            using var referenceImage = reference.Snapshot();
            using var actual = SKBitmap.FromImage(actualImage);
            using var expected = SKBitmap.FromImage(referenceImage);
            Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(24, 24));
            Assert.Equal(SKColors.White, actual.GetPixel(63, 63));
            Assert.Equal(SKColors.Lime, actual.GetPixel(0, 0));
            Assert.Equal(SKColors.Lime, actual.GetPixel(2, 0));
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
                Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
            Assert.False(lease.IsDisposed);
        }
        Assert.Equal(8, acquired);
        Assert.Equal(acquired, released);
        Assert.Equal(0, active);
        Assert.Equal(0, leaseReleases);
        using var rejected = SKSurface.Create(info);
        rejected.Canvas.Clear(SKColors.Lime);
        using var freshOwner = new SkiaTileLayerImages(renderer, info.ColorType);
        SkiaTileLayerLeasePresentationItem[] valid = [new(second, placement, 0)];
        SkiaTileLayerLeasePresentationItem[] mixed = [valid[0], new(second, new(new TileId(3, 1, 1), 0), 1)];
        Assert.Throws<ArgumentException>(() => SkiaTileLayerPresentation.Draw(rejected.Canvas, viewport, freshOwner, mixed));
        var dpi2 = new ViewportSnapshot(viewport.Camera, new ViewportMetrics(new SizeD(64, 64), 2));
        using var dpiSurface = SKSurface.Create(new SKImageInfo(128,128,info.ColorType,SKAlphaType.Premul));
        using var dpiOwner = new SkiaTileLayerImages(renderer, info.ColorType);
        SkiaTileLayerPresentation.Draw(dpiSurface.Canvas, dpi2, dpiOwner, valid);
        Assert.Equal(4 * SkiaTileLayerImages.ImagePixelBytes, dpiOwner.RetainedPixelBytes);
        var fractionalOrigin = new ViewportSnapshot(
            new CameraState(WorldAtPixel(784.25, 688), 2, 0, Insets.Zero), viewport.Metrics);
        using var fractionalSurface = SKSurface.Create(info);
        using var fractionalOwner = new SkiaTileLayerImages(renderer, info.ColorType);
        SkiaTileLayerPresentation.Draw(fractionalSurface.Canvas, fractionalOrigin, fractionalOwner,
            new SkiaTileLayerPresentationItem[] { new(prepared, placement, 0) });
        Assert.Equal(1, fractionalOwner.GeneratedImageCount);
        first.Dispose();
        SkiaTileLayerLeasePresentationItem[] disposed = [new(first, placement, 0)];
        Assert.Throws<ObjectDisposedException>(() => SkiaTileLayerPresentation.Draw(rejected.Canvas, viewport, freshOwner, disposed));
        Assert.Throws<ObjectDisposedException>(() => SkiaTileLayerPresentation.Draw(rejected.Canvas, viewport, owner, disposed));
        Assert.Equal(0, freshOwner.GeneratedImageCount);
        Assert.Equal(2, owner.GeneratedImageCount);
        Assert.Equal(9, acquired); // The added DPI2 draw holds one pin across classification/acquisition.
        using var rejectedImage = rejected.Snapshot();
        using var rejectedPixels = SKBitmap.FromImage(rejectedImage);
        Assert.All(rejectedPixels.Pixels, color => Assert.Equal(SKColors.Lime, color));
        owner.Dispose();
        Assert.Equal(1, leaseReleases); // Owner neither owns nor disposes leases.
        Assert.False(second.IsDisposed);
        using var pin = second.AcquireDrawPin();
        pin.Raw.ThrowIfDisposed();
    }

    [Fact]
    public void LeaseImageOwnerReusesPreparedAcrossLeasesAndReleasesEveryPin()
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        using var replacement = renderer.PrepareTile("s", tile, Geometry(128), style, default);
        var active = 0;
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        PreparedTileLease<SkiaPreparedTile> Lease(SkiaPreparedTile raw) => new(raw.Key,
            _ => { active++; acquired++; return new LeaseDrawPin<SkiaPreparedTile>(raw, () => { active--; released++; }); },
            _ => leaseReleases++);
        using var firstLease = Lease(prepared);
        using var secondLease = Lease(prepared);
        using var replacementLease = Lease(replacement);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Bgra8888, diagnostics);
        var previous = SkiaTileRenderer.GeometryResourceFaultForTesting;
        var fail = true;
        var draws = 0;
        var expected = new InvalidOperationException("owner lease generation failure");
        SKImage first;
        SKImage other;
        try
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
            {
                if (point != SkiaGeometryDrawResourceFaultPoint.PaintCreate) return null;
                Assert.Equal(1, active);
                draws++;
                return fail ? expected : null;
            };
            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(firstLease, placement, 0)));
            Assert.Equal(0, owner.GeneratedImageCount);
            Assert.Equal(1, acquired);
            Assert.Equal(1, released);
            Assert.Equal(0, active);
            fail = false;
            first = owner.GetOrCreate(firstLease, placement, 0);
            Assert.Same(first, owner.GetOrCreate(secondLease, placement, 0));
            Assert.Equal(3, acquired);
            Assert.Equal(3, released);
            Assert.Equal(1, owner.GeneratedImageCount);
            other = owner.GetOrCreate(replacementLease, placement, 0);
            Assert.NotSame(first, other);
            Assert.Equal(2, owner.GeneratedImageCount);
            using var a = SKBitmap.FromImage(first);
            using var b = SKBitmap.FromImage(other);
            Assert.Equal(new SKColor(255, 0, 0, 128), a.GetPixel(264, 168));
            Assert.Equal(0, b.GetPixel(264, 168).Alpha);
            Assert.Equal(128, b.GetPixel(136, 168).Alpha);
        }
        finally { SkiaTileRenderer.GeometryResourceFaultForTesting = previous; }
        Assert.True(draws >= 3);
        firstLease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owner.GetOrCreate(firstLease, placement, 0));
        Assert.Equal(4, acquired); // Disposed cached-hit attempt acquired no pin.
        Assert.Same(first, owner.GetOrCreate(secondLease, placement, 0));
        Assert.Equal(5, acquired);
        Assert.Equal(5, released);
        Assert.Equal(0, active);
        Assert.Equal(3, diagnostics.OwnedSurfaceCreateCount); // One failure, two images.
        Assert.Equal(3, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(2, diagnostics.SnapshotCount);
        owner.Dispose();
        Assert.Equal(IntPtr.Zero, first.Handle);
        Assert.Equal(IntPtr.Zero, other.Handle);
        Assert.Equal(1, leaseReleases); // Only explicit caller disposal, not owner disposal.
        Assert.False(secondLease.IsDisposed);
        Assert.False(replacementLease.IsDisposed);
        using var after = SkiaTileLayerRaster.Create(renderer, secondLease, placement, 0, 2, 1, SKColorType.Bgra8888);
        using var pixels = SKBitmap.FromImage(after);
        Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(264, 168));
        Assert.Equal(6, acquired);
        Assert.Equal(6, released);
    }

    [Fact]
    public void LeaseRasterKeepsPinDuringDrawAndReleasesOnSuccessAndFailure()
    {
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0);
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var active = 0;
        var acquired = 0;
        var released = 0;
        var leaseReleases = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => { acquired++; active++; return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { active--; released++; }); },
            _ => leaseReleases++);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var previous = SkiaTileRenderer.GeometryResourceFaultForTesting;
        var fail = false;
        var draws = 0;
        var expected = new InvalidOperationException("lease draw failure");
        SkiaRenderFrame? failedFrame = null;
        try
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
            {
                if (point != SkiaGeometryDrawResourceFaultPoint.PaintCreate) return null;
                Assert.Equal(1, active);
                draws++;
                return fail ? expected : null;
            };
            using (var image = SkiaTileLayerRaster.Create(renderer, lease, placement, 0, 2, 1, SKColorType.Bgra8888, diagnostics))
            using (var pixels = SKBitmap.FromImage(image))
                Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(264, 168));
            Assert.Equal(0, active);
            Assert.Equal(1, acquired);
            Assert.Equal(1, released);
            fail = true;
            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
                SkiaTileLayerRaster.Create(renderer, lease, placement, 0, 2, 1, SKColorType.Bgra8888,
                    diagnostics, frame => failedFrame = frame)));
            Assert.Equal(0, active);
            Assert.Equal(2, acquired);
            Assert.Equal(2, released);
            Assert.NotNull(failedFrame);
            Assert.True(failedFrame.IsDisposed);
            Assert.False(failedFrame.Surface.IsFrameActive);
            Assert.Throws<ObjectDisposedException>(() => failedFrame.Surface.ThrowIfDisposed());
            fail = false;
            using var retry = SkiaTileLayerRaster.Create(renderer, lease, placement, 0, 2, 1, SKColorType.Bgra8888, diagnostics);
            Assert.True(draws >= 3);
        }
        finally { SkiaTileRenderer.GeometryResourceFaultForTesting = previous; }
        Assert.Equal(0, active);
        Assert.Equal(3, acquired);
        Assert.Equal(3, released);
        Assert.Equal(0, leaseReleases);
        Assert.False(lease.IsDisposed);
        Assert.Equal(3, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(3, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(2, diagnostics.SnapshotCount);
        lease.Dispose();
        var rejected = new SkiaRenderSurfaceDiagnostics();
        Assert.Throws<ObjectDisposedException>(() =>
            SkiaTileLayerRaster.Create(renderer, lease, placement, 0, 2, 1, SKColorType.Bgra8888, rejected));
        Assert.Equal(0, rejected.OwnedSurfaceCreateCount);
        Assert.Equal(3, acquired);
        Assert.Equal(1, leaseReleases);
        prepared.ThrowIfDisposed();
    }

    [Fact]
    public void Zoom14RetainedLayersMatchDirectPanAndRejectMixedZoomBeforeDrawing()
    {
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        SkiaTileLayerPresentationItem[] items = [
            new(pa, new(a, 0), 0), new(pb, new(b, 0), 0),
            new(pa, new(a, 0), 1), new(pb, new(b, 0), 1),
        ];
        var info = new SKImageInfo(768, 256);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        var retained = new Dictionary<(TileId, int), SKImage>();
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left, double zoom = 14) => new(
            new CameraState(new WorldXY((left + 384) / 512.0 * span, -256.0 / 512 * span), zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        foreach (var left in new[] { 128, 192, 128 })
        {
            var viewport = At(left);
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(result.Canvas, viewport, owner, items);
            Assert.Equal(4, owner.GeneratedImageCount);
            foreach (var item in items)
            {
                var key = (item.Placement.Tile, item.DocumentLayerIndex);
                var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
                retained.TryAdd(key, image);
                Assert.Same(retained[key], image);
            }
            Assert.Equal(4, owner.GeneratedImageCount);
            using var direct = SKSurface.Create(info);
            direct.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
                foreach (var layer in new[] { 0, 1 })
                {
                    renderer.DrawTileLayerSlice(frame, pa, new TilePlacement(a, 0), layer);
                    renderer.DrawTileLayerSlice(frame, pb, new TilePlacement(b, 0), layer);
                }
            using var actualImage = result.Snapshot();
            using var referenceImage = direct.Snapshot();
            using var actual = SKBitmap.FromImage(actualImage);
            using var reference = SKBitmap.FromImage(referenceImage);
            foreach (var x in new[] { 256 + 8 - left, 512 + 128 + 8 - left })
            {
                Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(x, 40));
                Assert.Equal(SKColors.White, actual.GetPixel(x - 9, 40));
            }
            var differences = 0;
            for (var y = 0; y < 256; y++)
            for (var x = 0; x < 768; x++)
                if (actual.GetPixel(x, y) != reference.GetPixel(x, y)) differences++;
            output.WriteLine($"z14 retained left={left}: differentPixels={differences}, generated={owner.GeneratedImageCount}");
            Assert.Equal(0, differences);
        }
        using var rejected = SKSurface.Create(info);
        rejected.Canvas.Clear(SKColors.Lime);
        using var freshOwner = new SkiaTileLayerImages(renderer, info.ColorType);
        SkiaTileLayerPresentationItem[] mixed = [items[0], new(pa, new(new TileId(2, 1, 1), 0), 0)];
        Assert.Throws<ArgumentException>(() => SkiaTileLayerPresentation.Draw(rejected.Canvas, At(128), freshOwner, mixed));
        Assert.Equal(0, freshOwner.GeneratedImageCount);
        using var rejectedImage = rejected.Snapshot();
        using var rejectedPixels = SKBitmap.FromImage(rejectedImage);
        Assert.All(rejectedPixels.Pixels, pixel => Assert.Equal(SKColors.Lime, pixel));
        using var fractional = SKSurface.Create(info);
        using var fractionalOwner = new SkiaTileLayerImages(renderer, info.ColorType);
        SkiaTileLayerPresentation.Draw(fractional.Canvas, At(128, 14.5), fractionalOwner, items);
        Assert.Equal(items.Length, fractionalOwner.GeneratedImageCount);
    }

    [Fact]
    public void TileLayerRasterAtZoom14MatchesIndependentDirectRendering()
    {
        var tile = new TileId(14, 8192, 8192);
        var placement = new TilePlacement(tile, 0);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var info = new SKImageInfo(512, 512);
        using var image = SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 14, 1, info.ColorType);
        Assert.Equal(512, image.Width);
        Assert.Equal(512, image.Height);
        Assert.Equal(info.ColorType, image.Info.ColorType);
        Assert.Equal(SKAlphaType.Premul, image.Info.AlphaType);
        using var outputSurface = SKSurface.Create(info);
        outputSurface.Canvas.Clear(SKColors.White);
        outputSurface.Canvas.DrawImage(image, 0, 0);
        // This tile starts at world (0,0); its center is (+half span,-half span).
        // Do not use the raster helper's TileLocalToWorld to construct its reference.
        var halfSpan = WebMercator.WorldExtentMeters / 16384.0;
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(halfSpan, -halfSpan), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));
        using var directSurface = SKSurface.Create(info);
        directSurface.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(directSurface.Canvas, new SizeD(512, 512), new PhysicalPoint(0, 0)))
        using (var frame = renderer.BeginFrame(surface, viewport))
            renderer.DrawTileLayerSlice(frame, prepared, placement, 0);
        using var outputImage = outputSurface.Snapshot();
        using var directImage = directSurface.Snapshot();
        using var actual = SKBitmap.FromImage(outputImage);
        using var reference = SKBitmap.FromImage(directImage);
        Assert.Equal(new SKColor(255, 127, 127, 255), actual.GetPixel(264, 168));
        Assert.Equal(new SKColor(255, 127, 127, 255), actual.GetPixel(8, 248));
        Assert.Equal(SKColors.White, actual.GetPixel(0, 0));
        var differences = 0;
        for (var y = 0; y < 512; y++)
        for (var x = 0; x < 512; x++)
            if (actual.GetPixel(x, y) != reference.GetPixel(x, y)) differences++;
        output.WriteLine($"z14 raster: differentPixels={differences}/262144, size={image.Width}x{image.Height}, format={image.Info.ColorType}/{image.Info.AlphaType}");
        Assert.Equal(0, differences);
    }

    [Fact]
    public void PanWithLateTileArrivalReusesVisibleAndReturningImages()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var c = new TileId(2, 3, 1);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        using var pc = renderer.PrepareTile("s", c, Geometry(192), style, default);
        var all = new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [b] = pb, [c] = pc };
        var ready = new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [b] = pb };
        var info = new SKImageInfo(768, 256);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        var retained = new Dictionary<(TileId, int), SKImage>();
        var color = new SKColor(127, 63, 191, 255);
        foreach (var state in new[] { 0, 1, 2, 3 })
        {
            if (state == 2) ready.Add(c, pc);
            var left = state is 1 or 2 ? 1152 : 640;
            var viewport = Viewport(left, 640);
            TileId[] directTiles = state switch { 0 or 3 => [a, b], 1 => [b], _ => [b, c] };
            var selected = SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1], ready);
            Assert.Equal(state == 1 ? new[] { new TilePlacement(c, 0) } : Array.Empty<TilePlacement>(), selected.MissingPlacements);
            Assert.Equal(directTiles.Select(t => (new TilePlacement(t, 0), 0))
                .Concat(directTiles.Select(t => (new TilePlacement(t, 0), 1))).ToArray(),
                selected.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            using var outputSurface = SKSurface.Create(info);
            outputSurface.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(outputSurface.Canvas, viewport, owner, selected.Items);
            var expectedCount = state < 2 ? 4 : 6;
            Assert.Equal(expectedCount, owner.GeneratedImageCount);
            foreach (var item in selected.Items)
            {
                var key = (item.Placement.Tile, item.DocumentLayerIndex);
                retained.TryAdd(key, owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex));
            }
            // Check even offscreen A and C; inspection must not generate or replace anything.
            foreach (var (key, oldImage) in retained)
                Assert.Same(oldImage, owner.GetOrCreate(all[key.Item1], new TilePlacement(key.Item1, 0), key.Item2));
            Assert.Equal(expectedCount, owner.GeneratedImageCount);
            using var directSurface = SKSurface.Create(info);
            directSurface.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(directSurface.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
                foreach (var layer in new[] { 0, 1 })
                foreach (var tile in directTiles)
                    renderer.DrawTileLayerSlice(frame, all[tile], new TilePlacement(tile, 0), layer);
            using var outputImage = outputSurface.Snapshot();
            using var directImage = directSurface.Snapshot();
            using var actual = SKBitmap.FromImage(outputImage);
            using var reference = SKBitmap.FromImage(directImage);
            // Explicit world-pixel marker positions, independent of the production projector.
            Assert.Equal(color, actual.GetPixel(1024 + 128 + 8 - left, 40)); // B, all states
            if (state is 0 or 3) Assert.Equal(color, actual.GetPixel(512 + 256 + 8 - left, 40)); // A
            if (state is 1 or 2)
                Assert.Equal(state == 1 ? SKColors.White : color, actual.GetPixel(1536 + 192 + 8 - left, 40)); // C same world location
            var differences = 0;
            for (var y = 0; y < info.Height; y++)
            for (var x = 0; x < info.Width; x++)
                if (actual.GetPixel(x, y) != reference.GetPixel(x, y)) differences++;
            output.WriteLine($"pan readiness state={state}: left={left}, missing={selected.MissingPlacements.Count}, generated={owner.GeneratedImageCount}, differentPixels={differences}");
            Assert.Equal(0, differences);
        }
    }

    [Fact]
    public void AvailableTileLayersAddOnlyArrivingImagesWithoutDarkeningRetainedTiles()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        var ready = new Dictionary<TileId, SkiaPreparedTile> { [a] = pa };
        var viewport = Viewport(640, 640);
        var info = new SKImageInfo(768, 256);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        var retained = new Dictionary<(TileId, int), SKImage>();
        // Explicit readiness states drive the independent direct reference, not selection output.
        foreach (var state in new[] { 0, 1, 2 })
        {
            if (state == 1) ready.Add(b, pb);
            var selected = SkiaTileLayerSelection.SelectAvailable(viewport, [0, 1], ready);
            Assert.Equal(state == 0 ? new[] { new TilePlacement(b, 0) } : Array.Empty<TilePlacement>(),
                selected.MissingPlacements);
            var expectedTiles = state == 0 ? new[] { a } : new[] { a, b };
            Assert.Equal(expectedTiles.Select(t => (new TilePlacement(t, 0), 0))
                .Concat(expectedTiles.Select(t => (new TilePlacement(t, 0), 1))).ToArray(),
                selected.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
            using var outputSurface = SKSurface.Create(info);
            outputSurface.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(outputSurface.Canvas, viewport, owner, selected.Items);
            Assert.Equal(state == 0 ? 2 : 4, owner.GeneratedImageCount);
            foreach (var item in selected.Items)
            {
                var key = (item.Placement.Tile, item.DocumentLayerIndex);
                var image = owner.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
                retained.TryAdd(key, image);
                Assert.Same(retained[key], image);
            }
            Assert.Equal(state == 0 ? 2 : 4, owner.GeneratedImageCount);
            using var directSurface = SKSurface.Create(info);
            directSurface.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(directSurface.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var frame = renderer.BeginFrame(surface, viewport))
                foreach (var layer in new[] { 0, 1 })
                foreach (var tile in expectedTiles)
                    renderer.DrawTileLayerSlice(frame, tile == a ? pa : pb, new TilePlacement(tile, 0), layer);
            using var outputImage = outputSurface.Snapshot();
            using var directImage = directSurface.Snapshot();
            using var actual = SKBitmap.FromImage(outputImage);
            using var reference = SKBitmap.FromImage(directImage);
            Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(136, 40));
            Assert.Equal(state == 0 ? SKColors.White : new SKColor(127, 63, 191, 255), actual.GetPixel(520, 40));
            var differences = 0;
            for (var y = 0; y < info.Height; y++)
            for (var x = 0; x < info.Width; x++)
                if (actual.GetPixel(x, y) != reference.GetPixel(x, y)) differences++;
            output.WriteLine($"readiness state={state}: missing={selected.MissingPlacements.Count}, generated={owner.GeneratedImageCount}, differentPixels={differences}");
            Assert.Equal(0, differences);
        }
    }

    [Fact]
    public void TileLayerSelectionUsesExplicitCoverageOrderAndOnlyBorrowsPrepared()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var c = new TileId(2, 3, 1); // Valid input, outside the requested viewport.
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var pa = renderer.PrepareTile("s", a, Geometry(256), style, default);
        using var pb = renderer.PrepareTile("s", b, Geometry(128), style, default);
        using var pc = renderer.PrepareTile("s", c, Geometry(192), style, default);
        var ready = new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [b] = pb, [c] = pc };
        var viewport = Viewport(640, 640);
        var draws = 0;
        var previous = SkiaTileRenderer.LayerDrawObserverForTesting;
        IReadOnlyList<SkiaTileLayerPresentationItem> items;
        try
        {
            SkiaTileRenderer.LayerDrawObserverForTesting = _ => draws++;
            items = SkiaTileLayerSelection.Select(viewport, [1, 0], ready);
        }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = previous; }
        Assert.Equal(0, draws);
        Assert.Equal(new[] {
            (new TilePlacement(a, 0), 1), (new TilePlacement(b, 0), 1),
            (new TilePlacement(a, 0), 0), (new TilePlacement(b, 0), 0),
        }, items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
        foreach (var item in items) Assert.Same(ready[item.Placement.Tile], item.Prepared);
        Assert.DoesNotContain(items, i => i.Placement.Tile == c);
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [0, 1],
            new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [c] = pc }));
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [0],
            new Dictionary<TileId, SkiaPreparedTile> { [a] = pb, [b] = pb }));
        using var foreign = renderer.PrepareTile("other", c, Geometry(192), style, default);
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [0],
            new Dictionary<TileId, SkiaPreparedTile> { [a] = pa, [b] = pb, [c] = foreign }));
        Assert.Throws<ArgumentException>(() => SkiaTileLayerSelection.Select(viewport, [9], ready));
        pc.Dispose();
        Assert.Throws<ObjectDisposedException>(() => SkiaTileLayerSelection.Select(viewport, [0], ready));
        pa.ThrowIfDisposed();
        pb.ThrowIfDisposed();
        using var image = SkiaTileLayerRaster.Create(renderer, pa, new TilePlacement(a, 0), 0, 2, 1, SKColorType.Bgra8888);
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(264, 168));
    }

    [Fact]
    public void TileLayerPresentationPreservesOrderAndBorrowedCanvas()
    {
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 0); // Canonical world copy, not wrap +1.
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var info = new SKImageInfo(64, 64);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        using var forward = SKSurface.Create(info);
        using var reverse = SKSurface.Create(info);
        forward.Canvas.Clear(SKColors.White);
        reverse.Canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Lime, IsAntialias = false };
        forward.Canvas.DrawRect(0, 0, 2, 2, paint); // Must survive: Draw must not clear the borrowed canvas.
        SkiaTileLayerPresentationItem[] ordered = [new(prepared, placement, 0), new(prepared, placement, 1)];
        var viewport = Viewport(752, 656, 64, 64);
        var saveCount = forward.Canvas.SaveCount;
        var matrix = forward.Canvas.TotalMatrix;
        var clip = forward.Canvas.DeviceClipBounds;
        SkiaTileLayerPresentation.Draw(forward.Canvas, viewport, owner, ordered);
        SkiaTileLayerPresentation.Draw(reverse.Canvas, viewport, owner, ordered.Reverse().ToArray());
        Assert.Equal(2, owner.GeneratedImageCount);
        Assert.Equal(saveCount, forward.Canvas.SaveCount);
        Assert.Equal(matrix, forward.Canvas.TotalMatrix);
        Assert.Equal(clip, forward.Canvas.DeviceClipBounds);
        forward.Canvas.DrawRect(2, 0, 2, 2, paint); // Canvas remains usable after presentation.
        using var forwardImage = forward.Snapshot();
        using var reverseImage = reverse.Snapshot();
        using var a = SKBitmap.FromImage(forwardImage);
        using var b = SKBitmap.FromImage(reverseImage);
        Assert.Equal(new SKColor(127, 63, 191, 255), a.GetPixel(24, 24));
        Assert.Equal(new SKColor(191, 63, 127, 255), b.GetPixel(24, 24));
        Assert.Equal(SKColors.Lime, a.GetPixel(0, 0));
        Assert.Equal(SKColors.Lime, a.GetPixel(2, 0));
        var unsupported = new ViewportSnapshot(viewport.Camera, new ViewportMetrics(new SizeD(64, 64), 2));
        SkiaTileLayerPresentation.Draw(forward.Canvas, unsupported, owner, ordered);
        var fractional = new ViewportSnapshot(
            new CameraState(WorldAtPixel(784.25, 688), 2, 0, Insets.Zero), viewport.Metrics);
        SkiaTileLayerPresentation.Draw(forward.Canvas, fractional, owner, ordered);
        Assert.Equal(4, owner.GeneratedImageCount);
        prepared.ThrowIfDisposed();
    }

    [Fact]
    public void TileLayerImageOwnerRetriesSeparatesInputsAndOwnsOnlyImages()
    {
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 1);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        using var replacement = renderer.PrepareTile("s", tile, Geometry(128), style, default);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var owner = new SkiaTileLayerImages(renderer, SKColorType.Bgra8888, diagnostics);
        var failure = new InvalidOperationException("injected first generation failure");
        var previous = SkiaTileRenderer.GeometryResourceFaultForTesting;
        try
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
                point == SkiaGeometryDrawResourceFaultPoint.PaintCreate ? failure : null;
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => owner.GetOrCreate(prepared, placement, 0)));
        }
        finally { SkiaTileRenderer.GeometryResourceFaultForTesting = previous; }
        Assert.Equal(0, owner.GeneratedImageCount);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(0, diagnostics.SnapshotCount);

        var first = owner.GetOrCreate(prepared, placement, 0);
        Assert.Same(first, owner.GetOrCreate(prepared, placement, 0));
        Assert.Equal(1, owner.GeneratedImageCount);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount); // failure + one success, not two gets
        var second = owner.GetOrCreate(replacement, placement, 0);
        Assert.NotSame(first, second); // Same TileId and revision, different prepared object/content.
        using (var a = SKBitmap.FromImage(first))
        using (var b = SKBitmap.FromImage(second))
        {
            Assert.Equal(128, a.GetPixel(264, 168).Alpha);
            Assert.Equal(0, b.GetPixel(264, 168).Alpha);
            Assert.Equal(128, b.GetPixel(136, 168).Alpha);
        }
        var blue = owner.GetOrCreate(prepared, placement, 1);
        Assert.NotSame(first, blue);
        using (var pixels = SKBitmap.FromImage(blue))
            Assert.Equal(new SKColor(0, 0, 255, 128), pixels.GetPixel(264, 168));
        var wrapped = owner.GetOrCreate(prepared, new TilePlacement(tile, 5), 0);
        Assert.NotSame(first, wrapped);
        Assert.Equal(4, owner.GeneratedImageCount);
        Assert.Equal(5, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(5, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(4, diagnostics.SnapshotCount);
        owner.Dispose();
        foreach (var image in new[] { first, second, blue, wrapped }) Assert.Equal(IntPtr.Zero, image.Handle);
        owner.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owner.GetOrCreate(prepared, placement, 0));
        prepared.ThrowIfDisposed();
        replacement.ThrowIfDisposed();
        using var afterOwner = SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 2, 1, SKColorType.Bgra8888);
        using var afterPixels = SKBitmap.FromImage(afterOwner);
        Assert.Equal(new SKColor(255, 0, 0, 128), afterPixels.GetPixel(264, 168));
    }

    [Fact]
    public void TileLayerRasterReleasesFailedDrawAndLeavesPreparedReusable()
    {
        var tile = new TileId(2, 1, 1);
        var placement = new TilePlacement(tile, 1);
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var prepared = renderer.PrepareTile("s", tile, Geometry(256), style, default);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var expected = new InvalidOperationException("injected paint creation failure");
        SkiaRenderFrame? observedFrame = null;
        var previous = SkiaTileRenderer.GeometryResourceFaultForTesting;
        try
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = point =>
                point == SkiaGeometryDrawResourceFaultPoint.PaintCreate ? expected : null;
            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
                SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 2, 1, SKColorType.Bgra8888,
                    diagnostics, frame => observedFrame = frame)));
        }
        finally
        {
            SkiaTileRenderer.GeometryResourceFaultForTesting = previous;
        }
        Assert.NotNull(observedFrame);
        Assert.True(observedFrame.IsDisposed);
        Assert.False(observedFrame.Surface.IsFrameActive);
        Assert.Throws<ObjectDisposedException>(() => observedFrame.Surface.ThrowIfDisposed());
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(0, diagnostics.SnapshotCount);
        prepared.ThrowIfDisposed();
        using var image = SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 2, 1,
            SKColorType.Bgra8888, diagnostics);
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(264, 168));
        Assert.Equal(0, pixels.GetPixel(0, 0).Alpha);
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(2, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(1, diagnostics.SnapshotCount);
        prepared.ThrowIfDisposed();
        using var overzoom = SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 3, 1, SKColorType.Bgra8888);
        Assert.Equal(1024, overzoom.Width);
        Assert.Equal(1024, overzoom.Height);
        using var overzoomPixels = SKBitmap.FromImage(overzoom);
        Assert.Equal(new SKColor(255, 0, 0, 128), overzoomPixels.GetPixel(528, 336));
        foreach (var invalid in new[] { (double.NaN, 1.0), (-1.0, 1.0), (31.0, 1.0),
            (2.0, 1.0 / 1024), (2.0, 8.0) })
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, invalid.Item1, invalid.Item2,
                    SKColorType.Bgra8888, diagnostics));
        Assert.Equal(2, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(2, diagnostics.NativeSurfaceDisposeCount);
        Assert.Equal(1, diagnostics.SnapshotCount);
        using var highDpi = SkiaTileLayerRaster.Create(renderer, prepared, placement, 0, 2, 1.75, SKColorType.Bgra8888);
        Assert.Equal(896, highDpi.Width);
    }

    [Fact]
    public void SingleTranslucentRectangleMatchesThroughTransparentImage()
    {
        var info = new SKImageInfo(32, 32);
        using var direct = SKSurface.Create(info);
        using var intermediate = SKSurface.Create(info);
        using var composed = SKSurface.Create(info);
        using var paint = new SKPaint
        {
            Color = new SKColor(0, 0, 255, 128),
            IsAntialias = false,
            Style = SKPaintStyle.Fill,
            BlendMode = SKBlendMode.SrcOver,
        };
        var rectangle = new SKRect(8, 8, 24, 24);
        direct.Canvas.Clear(SKColors.White);
        direct.Canvas.DrawRect(rectangle, paint);
        intermediate.Canvas.Clear(SKColors.Transparent);
        intermediate.Canvas.DrawRect(rectangle, paint);
        using var image = intermediate.Snapshot();
        composed.Canvas.Clear(SKColors.White);
        composed.Canvas.DrawImage(image, 0, 0);
        using var directImage = direct.Snapshot();
        using var composedImage = composed.Snapshot();
        using var reference = SKBitmap.FromImage(directImage);
        using var actual = SKBitmap.FromImage(composedImage);
        Assert.Equal(new SKColor(127, 127, 255, 255), reference.GetPixel(16, 16));
        Assert.Equal(SKColors.White, reference.GetPixel(0, 0));
        var differences = 0;
        for (var y = 0; y < info.Height; y++)
        for (var x = 0; x < info.Width; x++)
            if (reference.GetPixel(x, y) != actual.GetPixel(x, y)) differences++;
        output.WriteLine($"Single rectangle: direct={reference.GetPixel(16, 16)}, viaImage={actual.GetPixel(16, 16)}, differentPixels={differences}/1024; format={info.ColorType}/{info.AlphaType}");
        Assert.Equal(0, differences);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TwoOverlappingTranslucentRectanglesMatchThroughTransparentImage(bool separateImages, bool rgbaIntermediate)
    {
        var info = new SKImageInfo(32, 32);
        var intermediateInfo = rgbaIntermediate
            ? new SKImageInfo(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
            : info;
        using var direct = SKSurface.Create(info);
        using var intermediate = SKSurface.Create(intermediateInfo);
        using var composed = SKSurface.Create(info);
        using var paint = new SKPaint
        {
            IsAntialias = false,
            Style = SKPaintStyle.Fill,
            BlendMode = SKBlendMode.SrcOver,
        };
        var rectangle = new SKRect(8, 8, 24, 24);
        direct.Canvas.Clear(SKColors.White);
        intermediate.Canvas.Clear(SKColors.Transparent);
        composed.Canvas.Clear(SKColors.White);
        foreach (var color in new[] { new SKColor(255, 0, 0, 128), new SKColor(0, 0, 255, 128) })
        {
            paint.Color = color;
            direct.Canvas.DrawRect(rectangle, paint);
            if (separateImages) intermediate.Canvas.Clear(SKColors.Transparent);
            intermediate.Canvas.DrawRect(rectangle, paint);
            if (separateImages)
            {
                using var layerImage = intermediate.Snapshot();
                composed.Canvas.DrawImage(layerImage, 0, 0);
            }
        }
        if (!separateImages)
        {
            using var image = intermediate.Snapshot();
            composed.Canvas.DrawImage(image, 0, 0);
        }
        using var directImage = direct.Snapshot();
        using var composedImage = composed.Snapshot();
        using var reference = SKBitmap.FromImage(directImage);
        using var actual = SKBitmap.FromImage(composedImage);
        Assert.Equal(new SKColor(127, 63, 191, 255), reference.GetPixel(16, 16));
        Assert.Equal(SKColors.White, reference.GetPixel(0, 0));
        var differences = 0;
        var maximum = 0;
        for (var y = 0; y < info.Height; y++)
        for (var x = 0; x < info.Width; x++)
        {
            var expected = reference.GetPixel(x, y);
            var observed = actual.GetPixel(x, y);
            if (expected == observed) continue;
            differences++;
            maximum = Math.Max(maximum, new[] {
                Math.Abs(expected.Red - observed.Red), Math.Abs(expected.Green - observed.Green),
                Math.Abs(expected.Blue - observed.Blue), Math.Abs(expected.Alpha - observed.Alpha),
            }.Max());
        }
        output.WriteLine($"Two rectangles: separateImages={separateImages}, direct={reference.GetPixel(16, 16)}, viaImage={actual.GetPixel(16, 16)}, differentPixels={differences}/1024, maxChannel={maximum}; format={info.ColorType}/{info.AlphaType}, intermediate={intermediateInfo.ColorType}/{intermediateInfo.AlphaType}");
        Assert.Equal(0, differences);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoLayerTileImagesMatchDocumentOrderedDirectRendering(bool matchIntermediateFormat)
        => CompareTwoLayers(false, matchIntermediateFormat);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TileLayerImagesMatchDocumentOrderedDirectRendering(bool matchIntermediateFormat)
        => CompareTwoLayers(true, matchIntermediateFormat);

    [Fact]
    public void TileLayerImagesWithoutOutlineMatchDocumentOrderedDirectRendering()
        => CompareTwoLayers(true, true, transparentOutline: true);

    private void CompareTwoLayers(bool separateLayers, bool matchIntermediateFormat, bool transparentOutline = false)
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var styleJson = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
               {"id":"lower","type":"fill","source":"s","source-layer":"land",
                "paint":{"fill-color":"#ff0000","fill-opacity":0.5}},
               {"id":"upper","type":"fill","source":"s","source-layer":"land",
                "paint":{"fill-color":"#0000ff","fill-opacity":0.5}}]}
            """;
        if (transparentOutline)
            styleJson = styleJson.Replace("\"fill-opacity\":0.5",
                "\"fill-opacity\":0.5,\"fill-outline-color\":\"rgba(0,0,0,0)\"");
        var style = StyleCompiler.Compile(styleJson);
        using var scene = new RetainedTiles(new Dictionary<TileId, DecodedVectorTile>
        {
            [a] = Geometry(256), [b] = Geometry(128),
        }, style, matchIntermediateFormat);
        SKImage? imageA = null;
        SKImage? imageB = null;
        var layerImages = new Dictionary<(TileId, int), SKImage>();
        var total = 0;
        foreach (var left in new[] { 640, 704, 640 })
        {
            var viewport = Viewport(left, 640);
            using var retained = separateLayers ? scene.PresentLayers(viewport) : scene.Present(viewport);
            using var direct = scene.DrawDocumentOrdered(viewport, separateLayers: separateLayers);
            using var reverse = scene.DrawDocumentOrdered(viewport, reverse: true, separateLayers: separateLayers);
            Assert.Equal(direct.Info.ColorType, retained.Info.ColorType);
            Assert.Equal(direct.Info.AlphaType, retained.Info.AlphaType);
            using var actual = SKBitmap.FromImage(retained);
            using var reference = SKBitmap.FromImage(direct);
            using var reversed = SKBitmap.FromImage(reverse);
            foreach (var x in new[] { 768 - left, 1152 - left })
            {
                var color = reference.GetPixel(x + 8, 40);
                Assert.True(color.Blue > color.Red && color.Red > color.Green,
                    $"Both layers must contribute, blue above red: {color}");
                var inverse = reversed.GetPixel(x + 8, 40);
                Assert.True(inverse.Red > inverse.Blue && inverse.Blue > inverse.Green);
                Assert.NotEqual(color, inverse);
                Assert.Equal(SKColors.White, reference.GetPixel(x - 2, 40));
                if (transparentOutline)
                    Assert.Equal(SKColors.White, reference.GetPixel(x - 1, 40));
                else
                    Assert.NotEqual(SKColors.White, reference.GetPixel(x - 1, 40));
                output.WriteLine($"left={left} marker={x}: inside direct={color} retained={actual.GetPixel(x + 8, 40)} reverse={inverse}; outline direct={reference.GetPixel(x - 1, 40)} retained={actual.GetPixel(x - 1, 40)}");
            }
            var seam = 1024 - left;
            var different = 0;
            var nearSeam = 0;
            var maximum = 0;
            var samples = new List<string>();
            for (var y = 0; y < actual.Height; y++)
            for (var x = 0; x < actual.Width; x++)
            {
                var expected = reference.GetPixel(x, y);
                var observed = actual.GetPixel(x, y);
                if (expected == observed) continue;
                different++;
                if (Math.Abs(x - seam) <= 1) nearSeam++;
                maximum = Math.Max(maximum, new[] {
                    Math.Abs(expected.Red - observed.Red), Math.Abs(expected.Green - observed.Green),
                    Math.Abs(expected.Blue - observed.Blue), Math.Abs(expected.Alpha - observed.Alpha),
                }.Max());
                if (samples.Count < 8) samples.Add($"({x},{y}) direct={expected} retained={observed}");
            }
            foreach (var x in new[] { seam - 1, seam })
            foreach (var y in new[] { 110, 111, 112, 128, 143, 144, 145 })
                output.WriteLine($"left={left} seam({x},{y}) direct={reference.GetPixel(x, y)} retained={actual.GetPixel(x, y)}");
            foreach (var point in new[] { (799 - left, 63), (1183 - left, 63), (1023 - left, 143) })
                output.WriteLine($"known-difference ({point.Item1},{point.Item2}) direct={reference.GetPixel(point.Item1, point.Item2)} retained={actual.GetPixel(point.Item1, point.Item2)}");
            output.WriteLine($"left={left} different={different} seamDifferences={nearSeam} outsideSeamDifferences={different - nearSeam} maxChannel={maximum}; {string.Join("; ", samples)}");
            total += different;
            if (separateLayers)
            {
                Assert.Empty(scene.Rasterizations); // no whole-tile image generated as a side effect
                Assert.Equal(4, scene.LayerRasterizations.Count);
                foreach (var tile in new[] { a, b })
                foreach (var layer in new[] { 0, 1 })
                {
                    var key = (tile, layer);
                    Assert.Equal(1, scene.LayerRasterizations[key]);
                    layerImages.TryAdd(key, scene.LayerImage(tile, layer));
                    Assert.Same(layerImages[key], scene.LayerImage(tile, layer));
                }
            }
            else
            {
                AssertCounts(scene, a, b);
                if (imageA is not null) Assert.Same(imageA, scene.Image(a));
                if (imageB is not null) Assert.Same(imageB, scene.Image(b));
                imageA ??= scene.Image(a);
                imageB ??= scene.Image(b);
            }
        }
        Assert.Equal(24, scene.DocumentSliceDraws); // 3 views * 2 orders * 2 layers * 2 tiles
        Assert.Equal(0, total);
    }

    [Fact]
    public void DefaultFillOutlineMatchesDirectRenderingAcrossRetainedTileBoundary()
        => CompareDefaultOutline(1);

    [Fact]
    public void HalfOpacityFillOutlineMatchesDirectRenderingAcrossRetainedTileBoundary()
        => CompareDefaultOutline(0.5);

    private void CompareDefaultOutline(double opacity)
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var style = StyleCompiler.Compile($$$"""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                        "paint":{"fill-color":"#ff0000","fill-opacity":{{{opacity.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}]}
            """);
        using var scene = new RetainedTiles(new Dictionary<TileId, DecodedVectorTile>
        {
            [a] = Geometry(256), [b] = Geometry(128),
        }, style);
        SKImage? imageA = null;
        SKImage? imageB = null;
        var totalDifferences = 0;
        foreach (var left in new[] { 640, 704, 640 })
        {
            var viewport = Viewport(left, 640);
            using var retained = scene.Present(viewport);
            // Real DrawTile calls on the very same prepared objects, with
            // the same order/viewport; no cached images or extra tile clips.
            using var direct = scene.DrawDirect(viewport);
            Assert.Equal(direct.Info.ColorType, retained.Info.ColorType);
            Assert.Equal(direct.Info.AlphaType, retained.Info.AlphaType);
            using var actual = SKBitmap.FromImage(retained);
            using var reference = SKBitmap.FromImage(direct);
            foreach (var marker in new[] { 768 - left, 1152 - left })
            {
                // Independent positions and existence of the omitted-default
                // outline: outside fill but inside its 1px antialiased stroke.
                Assert.Equal(SKColors.White, reference.GetPixel(marker - 2, 40));
                Assert.NotEqual(SKColors.White, reference.GetPixel(marker - 1, 40));
                if (opacity == 1)
                {
                    Assert.Equal(SKColors.Red, reference.GetPixel(marker + 8, 40));
                    Assert.Equal(SKColors.Red, actual.GetPixel(marker + 8, 40));
                }
                else
                {
                    var interior = reference.GetPixel(marker + 8, 40);
                    Assert.Equal((byte)255, interior.Red);
                    Assert.Equal((byte)255, interior.Alpha);
                    Assert.InRange(interior.Green, (byte)1, (byte)254);
                    Assert.Equal(interior.Green, interior.Blue);
                }
                Assert.Equal(SKColors.White, actual.GetPixel(marker - 2, 40));
                output.WriteLine($"opacity={opacity} left={left} marker={marker}: background direct={reference.GetPixel(marker - 2, 40)} retained={actual.GetPixel(marker - 2, 40)}; outline direct={reference.GetPixel(marker - 1, 40)} retained={actual.GetPixel(marker - 1, 40)}; interior direct={reference.GetPixel(marker + 8, 40)} retained={actual.GetPixel(marker + 8, 40)}");
            }
            var seam = 1024 - left;
            var different = 0;
            var seamDifferences = 0;
            var maximum = 0;
            var samples = new List<string>();
            for (var y = 0; y < actual.Height; y++)
            for (var x = 0; x < actual.Width; x++)
            {
                var expected = reference.GetPixel(x, y);
                var observed = actual.GetPixel(x, y);
                if (expected == observed) continue;
                different++;
                if (Math.Abs(x - seam) <= 1) seamDifferences++;
                maximum = Math.Max(maximum, new[] {
                    Math.Abs(expected.Red - observed.Red), Math.Abs(expected.Green - observed.Green),
                    Math.Abs(expected.Blue - observed.Blue), Math.Abs(expected.Alpha - observed.Alpha),
                }.Max());
                if (samples.Count < 8) samples.Add($"({x},{y}) direct={expected} retained={observed}");
            }
            // Explicitly observe shared-edge inside, outside, and outline rows.
            foreach (var x in new[] { seam - 1, seam })
            foreach (var y in new[] { 110, 111, 112, 128, 143, 144, 145 })
                output.WriteLine($"left={left} seam({x},{y}) direct={reference.GetPixel(x, y)} retained={actual.GetPixel(x, y)}");
            output.WriteLine($"left={left} different={different} seamDifferences={seamDifferences} maxChannel={maximum}; {string.Join("; ", samples)}");
            totalDifferences += different;
            AssertCounts(scene, a, b);
            if (imageA is not null) Assert.Same(imageA, scene.Image(a));
            if (imageB is not null) Assert.Same(imageB, scene.Image(b));
            imageA ??= scene.Image(a);
            imageB ??= scene.Image(b);
        }
        Assert.Equal(6, scene.DirectDraws);
        Assert.Equal(0, totalDifferences);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerticalAndDiagonalPanAddOnlyNewRowsAndColumns(bool diagonal)
    {
        // These explicit expected sets do not use the production coverage
        // function. The diagonal move shares one corner tile between views.
        TileId[] initial = diagonal
            ? [new(2, 1, 1), new(2, 2, 1), new(2, 1, 2), new(2, 2, 2)]
            : [new(2, 1, 1), new(2, 1, 2)];
        TileId[] advanced = diagonal
            ? [new(2, 2, 2), new(2, 3, 2), new(2, 2, 3), new(2, 3, 3)]
            : [new(2, 1, 2), new(2, 1, 3)];
        var all = initial.Union(advanced).ToArray();
        using var scene = new RetainedTiles(all.ToDictionary(t => t, GridGeometry));
        var retained = new Dictionary<TileId, SKImage>();
        var width = diagonal ? 768 : 256;
        Check(640, 640, initial);
        AssertCounts(scene, initial);
        Check(diagonal ? 656 : 640, 656, initial); // 16px: no new row/column
        AssertCounts(scene, initial);
        Check(diagonal ? 1152 : 640, 1152, advanced); // new row and, if diagonal, column + corner
        AssertCounts(scene, all);
        Check(640, 640, initial); // upward / upper-left return, no regeneration
        AssertCounts(scene, all);

        void Check(int left, int top, TileId[] visible)
        {
            using var image = scene.Present(Viewport(left, top, width, 768));
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(visible, scene.LastVisible);
            foreach (var tile in visible)
            {
                var x = tile.X * 512 + 160 + tile.X * 8 - left;
                var y = tile.Y * 512 + 160 + tile.Y * 8 - top;
                // Both axes have their own expected marker and adjacent edges.
                Assert.Equal(SKColors.White, pixels.GetPixel(x - 1, y + 8));
                Assert.Equal(SKColors.Red, pixels.GetPixel(x, y + 8));
                Assert.Equal(SKColors.Red, pixels.GetPixel(x + 31, y + 8));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 32, y + 8));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, y - 1));
                Assert.Equal(SKColors.Red, pixels.GetPixel(x + 8, y));
                Assert.Equal(SKColors.Red, pixels.GetPixel(x + 8, y + 31));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, y + 32));
                retained.TryAdd(tile, scene.Image(tile));
            }
            // Check every previously generated image, including the ones now
            // offscreen. A correct return must not be rescued by rebuilding.
            foreach (var (tile, oldImage) in retained) Assert.Same(oldImage, scene.Image(tile));

            var firstX = visible[0].X;
            var firstY = visible[0].Y;
            var seamY = (firstY + 1) * 512 - top;
            var bandX = firstX * 512 + 320 - left;
            foreach (var y in new[] { seamY - 1, seamY })
            {
                Assert.Equal(SKColors.White, pixels.GetPixel(bandX - 1, y));
                Assert.Equal(SKColors.Red, pixels.GetPixel(bandX, y));
                Assert.Equal(SKColors.Red, pixels.GetPixel(bandX + 31, y));
                Assert.Equal(SKColors.White, pixels.GetPixel(bandX + 32, y));
            }
            if (diagonal)
            {
                var seamX = (firstX + 1) * 512 - left;
                var bandY = firstY * 512 + 320 - top;
                foreach (var x in new[] { seamX - 1, seamX })
                {
                    Assert.Equal(SKColors.White, pixels.GetPixel(x, bandY - 1));
                    Assert.Equal(SKColors.Red, pixels.GetPixel(x, bandY));
                    Assert.Equal(SKColors.Red, pixels.GetPixel(x, bandY + 31));
                    Assert.Equal(SKColors.White, pixels.GetPixel(x, bandY + 32));
                    // The intersection of four tiles is background in this
                    // fixture; bands and markers must not shift into it.
                    Assert.Equal(SKColors.White, pixels.GetPixel(x, seamY - 1));
                    Assert.Equal(SKColors.White, pixels.GetPixel(x, seamY));
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutlineFreeLayerImagesRemainEquivalentDuringVerticalAndDiagonalPan(bool diagonal)
    {
        TileId[] initial = diagonal
            ? [new(2, 1, 1), new(2, 2, 1), new(2, 1, 2), new(2, 2, 2)]
            : [new(2, 1, 1), new(2, 1, 2)];
        TileId[] advanced = diagonal
            ? [new(2, 2, 2), new(2, 3, 2), new(2, 2, 3), new(2, 3, 3)]
            : [new(2, 1, 2), new(2, 1, 3)];
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
               {"id":"lower","type":"fill","source":"s","source-layer":"land",
                "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
               {"id":"upper","type":"fill","source":"s","source-layer":"land",
                "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        using var scene = new RetainedTiles(initial.Union(advanced).ToDictionary(t => t, _ => Geometry(256)),
            style, matchIntermediateFormat: true);
        var retained = new Dictionary<(TileId, int), SKImage>();
        var seen = new HashSet<TileId>();
        var differences = 0;
        Check(640, 640, initial);
        Check(diagonal ? 656 : 640, 656, initial);
        Check(diagonal ? 1152 : 640, 1152, advanced);
        Check(640, 640, initial);
        Assert.Equal(diagonal ? 32 : 16, scene.DocumentSliceDraws);
        Assert.Equal(0, differences);

        void Check(int left, int top, TileId[] visible)
        {
            var viewport = Viewport(left, top, diagonal ? 768 : 256, 768);
            using var image = scene.PresentLayers(viewport);
            using var direct = scene.DrawDocumentOrdered(viewport, separateLayers: true);
            using var pixels = SKBitmap.FromImage(image);
            using var reference = SKBitmap.FromImage(direct);
            foreach (var tile in visible)
            {
                // Independent world-pixel expectations, not the production projector.
                var x = tile.X * 512 + 256 - left;
                var y = tile.Y * 512 + 160 - top;
                Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(x + 8, y + 8));
                Assert.Equal(SKColors.White, pixels.GetPixel(x - 1, y + 8));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 32, y + 8));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, y - 1));
                Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, y + 32));
            }
            var stateDifferences = 0;
            for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
                if (pixels.GetPixel(x, y) != reference.GetPixel(x, y)) stateDifferences++;
            differences += stateDifferences;
            seen.UnionWith(visible);
            Assert.Empty(scene.Rasterizations);
            Assert.Equal(seen.Count * 2, scene.LayerRasterizations.Count);
            foreach (var tile in seen)
            foreach (var layer in new[] { 0, 1 })
            {
                var key = (tile, layer);
                Assert.Equal(1, scene.LayerRasterizations[key]);
                retained.TryAdd(key, scene.LayerImage(tile, layer));
                Assert.Same(retained[key], scene.LayerImage(tile, layer));
                Assert.Equal(direct.Info.ColorType, scene.LayerImage(tile, layer).Info.ColorType);
            }
            output.WriteLine($"diagonal={diagonal} left={left} top={top}: differentPixels={stateDifferences}, generatedImages={scene.LayerRasterizations.Count}");
        }
    }

    private static DecodedVectorTile GridGeometry(TileId tile) => new([
        new DecodedLayer("land", 2, 512, [
            Rectangle(0, 320, 512, 352), Rectangle(320, 0, 352, 512),
            Rectangle(160 + tile.X * 8, 160 + tile.Y * 8, 192 + tile.X * 8, 192 + tile.Y * 8),
        ]),
    ]);

    [Fact]
    public void SameScalePanAddsOnlyMissingTileAndReusesExistingImagesOnReturn()
    {
        var a = new TileId(2, 1, 1);
        var b = new TileId(2, 2, 1);
        var c = new TileId(2, 3, 1);
        using var scene = new RetainedTiles(new Dictionary<TileId, DecodedVectorTile>
        {
            [a] = Geometry(256), [b] = Geometry(128), [c] = Geometry(192),
        });

        // Expectations below are in the zoom-2 global 2048px grid, not
        // calculated by the production projector used for composition.
        using (var first = scene.Present(Viewport(640, 640)))
        using (var pixels = SKBitmap.FromImage(first))
        {
            Assert.Equal(new[] { a, b }, scene.LastVisible);
            AssertMarker(pixels, 128); // A: 1*512 + 256 - 640
            AssertMarker(pixels, 512); // B: 2*512 + 128 - 640
            AssertSeam(pixels, 384);   // A/B: 2*512 - 640
        }
        AssertCounts(scene, a, b);
        var imageA = scene.Image(a);
        var imageB = scene.Image(b);

        using (var moved = scene.Present(Viewport(704, 640)))
        using (var pixels = SKBitmap.FromImage(moved))
        {
            AssertMarker(pixels, 64);
            AssertMarker(pixels, 448);
            AssertSeam(pixels, 320);
            Assert.Same(imageA, scene.Image(a));
            Assert.Same(imageB, scene.Image(b));
        }
        AssertCounts(scene, a, b);

        using (var added = scene.Present(Viewport(1152, 640)))
        using (var pixels = SKBitmap.FromImage(added))
        {
            Assert.Equal(new[] { b, c }, scene.LastVisible);
            Assert.Equal(SKColors.Red, pixels.GetPixel(0, 40)); // B marker begins at left edge
            Assert.Equal(SKColors.Red, pixels.GetPixel(31, 40));
            Assert.Equal(SKColors.White, pixels.GetPixel(32, 40));
            AssertMarker(pixels, 576); // C: 3*512 + 192 - 1152
            AssertSeam(pixels, 384);
        }
        AssertCounts(scene, a, b, c);
        Assert.Same(imageA, scene.Image(a)); // offscreen A is retained, not evicted
        Assert.Same(imageB, scene.Image(b));
        var imageC = scene.Image(c);

        using (var returned = scene.Present(Viewport(640, 640)))
        using (var pixels = SKBitmap.FromImage(returned))
        {
            Assert.Equal(new[] { a, b }, scene.LastVisible);
            AssertMarker(pixels, 128);
            AssertMarker(pixels, 512);
            AssertSeam(pixels, 384);
        }
        AssertCounts(scene, a, b, c);
        Assert.Same(imageA, scene.Image(a));
        Assert.Same(imageB, scene.Image(b));
        Assert.Same(imageC, scene.Image(c));
    }

    private static void AssertCounts(RetainedTiles scene, params TileId[] tiles)
    {
        Assert.Equal(tiles.Length, scene.Rasterizations.Count);
        foreach (var tile in tiles) Assert.Equal(1, scene.Rasterizations[tile]);
    }

    private static void AssertMarker(SKBitmap pixels, int x)
    {
        Assert.Equal(SKColors.White, pixels.GetPixel(x - 1, 40));
        Assert.Equal(SKColors.Red, pixels.GetPixel(x, 40));
        Assert.Equal(SKColors.Red, pixels.GetPixel(x + 31, 40));
        Assert.Equal(SKColors.White, pixels.GetPixel(x + 32, 40));
        Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, 31));
        Assert.Equal(SKColors.Red, pixels.GetPixel(x + 8, 32));
        Assert.Equal(SKColors.Red, pixels.GetPixel(x + 8, 63));
        Assert.Equal(SKColors.White, pixels.GetPixel(x + 8, 64));
    }

    private static void AssertSeam(SKBitmap pixels, int seam)
    {
        foreach (var x in new[] { seam - 1, seam })
        {
            Assert.Equal(SKColors.White, pixels.GetPixel(x, 111));
            Assert.Equal(SKColors.Red, pixels.GetPixel(x, 112));
            Assert.Equal(SKColors.Red, pixels.GetPixel(x, 143));
            Assert.Equal(SKColors.White, pixels.GetPixel(x, 144));
        }
    }

    private static ViewportSnapshot Viewport(int left, int top, int width = 768, int height = 256) => new(
        new CameraState(WorldAtPixel(left + width / 2.0, top + height / 2.0), 2, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(width, height), 1));

    private static WorldXY WorldAtPixel(double x, double y) => new(
        (x / 2048 - 0.5) * 2 * WebMercator.WorldExtentMeters,
        (0.5 - y / 2048) * 2 * WebMercator.WorldExtentMeters);

    private static DecodedVectorTile Geometry(int markerX) => new([
        new DecodedLayer("land", 2, 512,
            [Rectangle(0, 240, 512, 272), Rectangle(markerX, 160, markerX + 32, 192)]),
    ]);

    private static DecodedFeature Rectangle(int left, int top, int right, int bottom) => new(
        null, new MvtPolygonGeometry([
            new MvtPolygon([
                new TileLocalPoint(left, top), new TileLocalPoint(right, top),
                new TileLocalPoint(right, bottom), new TileLocalPoint(left, bottom),
            ], MvtPolygon.NoHoles),
        ]), new Dictionary<string, MvtValue>());

    // Not a production cache. This small fixture has immutable source/content,
    // style, zoom and DPI for its entire lifetime; TileId is the only
    // varying input. Do not generalize this key to runtime style/LOD changes.
    private sealed class RetainedTiles(
        IReadOnlyDictionary<TileId, DecodedVectorTile> content, CompiledStyle? style = null,
        bool matchIntermediateFormat = false) : IDisposable
    {
        private readonly SkiaTileRenderer _renderer = new();
        // Fill-only input: the renderer also draws a default 1px outline
        // when outline-color is omitted. Stroke seams are a separate question.
        private readonly CompiledStyle _style = style ?? StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                        "paint":{"fill-color":"#ff0000","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """);
        private readonly Dictionary<TileId, (SkiaPreparedTile Prepared, SKImage Image)> _tiles = [];
        private readonly Dictionary<TileId, SkiaPreparedTile> _layerPrepared = [];
        private readonly Dictionary<(TileId, int), SKImage> _layerImages = [];
        private SkiaTileLayerImages? _retainedLayers;
        internal Dictionary<(TileId, int), int> LayerRasterizations { get; } = [];
        internal SKImage LayerImage(TileId tile, int layer) => _layerImages[(tile, layer)];
        internal Dictionary<TileId, int> Rasterizations { get; } = [];
        internal TileId[] LastVisible { get; private set; } = [];
        internal SKImage Image(TileId tile) => _tiles[tile].Image;
        internal int DirectDraws { get; private set; }
        internal int DocumentSliceDraws { get; private set; }

        internal SKImage DrawDocumentOrdered(ViewportSnapshot viewport, bool reverse = false, bool separateLayers = false)
        {
            var size = viewport.Metrics.PhysicalSize;
            using var raster = SKSurface.Create(new SKImageInfo((int)size.Width, (int)size.Height))!;
            raster.Canvas.Clear(SKColors.White);
            using var surface = SkiaRenderSurface.Borrow(raster.Canvas, size, new PhysicalPoint(0, 0));
            var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld,
                viewport.Camera.Zoom, viewport.Metrics, new TilePyramidSpec(2, 2, false));
            var layers = Enumerable.Range(0, _style.Layers.Count);
            if (reverse) layers = layers.Reverse();
            using (var frame = _renderer.BeginFrame(surface, viewport))
                foreach (var layer in layers)
                foreach (var placement in placements)
                {
                    _renderer.DrawTileLayerSlice(frame,
                        separateLayers ? _layerPrepared[placement.Tile] : _tiles[placement.Tile].Prepared, placement, layer);
                    DocumentSliceDraws++;
                }
            return raster.Snapshot();
        }

        internal SKImage PresentLayers(ViewportSnapshot viewport)
        {
            if (viewport.Camera.Zoom != 2 || viewport.Camera.BearingDegrees != 0
                || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
                throw new ArgumentException("This fixture only admits its fixed north-up zoom/DPI.");
            var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld,
                viewport.Camera.Zoom, viewport.Metrics, new TilePyramidSpec(2, 2, false));
            var size = viewport.Metrics.PhysicalSize;
            var outputInfo = new SKImageInfo((int)size.Width, (int)size.Height);
            using var output = SKSurface.Create(outputInfo)!;
            output.Canvas.Clear(SKColors.White);
            if (matchIntermediateFormat)
            {
                _retainedLayers ??= new SkiaTileLayerImages(_renderer, outputInfo.ColorType);
                foreach (var (tile, decoded) in content)
                {
                    if (!_layerPrepared.ContainsKey(tile))
                        _layerPrepared.Add(tile, _renderer.PrepareTile("s", tile, decoded, _style, default));
                }
                var items = SkiaTileLayerSelection.Select(viewport,
                    Enumerable.Range(0, _style.Layers.Count).ToArray(), _layerPrepared);
                SkiaTileLayerPresentation.Draw(output.Canvas, viewport, _retainedLayers, items);
                var actualGenerationCount = _retainedLayers.GeneratedImageCount;
                foreach (var item in items)
                {
                    var key = (item.Placement.Tile, item.DocumentLayerIndex);
                    var image = _retainedLayers.GetOrCreate(item.Prepared, item.Placement, item.DocumentLayerIndex);
                    if (_layerImages.TryAdd(key, image)) LayerRasterizations[key] = 1;
                    else Assert.Same(_layerImages[key], image);
                }
                Assert.Equal(actualGenerationCount, _retainedLayers.GeneratedImageCount); // Inspection must be all hits.
                Assert.Equal(_layerImages.Count, actualGenerationCount); // Actual generations equal unique materials.
                return output.Snapshot();
            }
            var projector = new ScreenProjector(viewport);
            foreach (var layer in Enumerable.Range(0, _style.Layers.Count))
            foreach (var placement in placements)
            {
                var key = (placement.Tile, layer);
                if (!_layerPrepared.TryGetValue(placement.Tile, out var prepared))
                {
                    prepared = _renderer.PrepareTile("s", placement.Tile, content[placement.Tile], _style, default);
                    _layerPrepared.Add(placement.Tile, prepared);
                }
                if (!_layerImages.ContainsKey(key))
                {
                        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), 1);
                        surface.Canvas.Clear(SKColors.Transparent);
                        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                            new TileGeometryContext(placement, 512));
                        var source = new ViewportSnapshot(new CameraState(center, 2, 0, Insets.Zero),
                            new ViewportMetrics(new SizeD(512, 512), 1));
                        using (var frame = _renderer.BeginFrame(surface, source))
                        {
                            LayerRasterizations[key] = LayerRasterizations.GetValueOrDefault(key) + 1;
                            _renderer.DrawTileLayerSlice(frame, prepared, placement, layer);
                        }
                        _layerImages.Add(key, surface.OwnedSurface!.Snapshot());
                }
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
                    new TileGeometryContext(placement, 512));
                var position = projector.Project(new RenderInputPoint.World(world));
                output.Canvas.DrawImage(LayerImage(placement.Tile, layer), (float)position.X, (float)position.Y);
            }
            return output.Snapshot();
        }

        internal SKImage DrawDirect(ViewportSnapshot viewport)
        {
            var size = viewport.Metrics.PhysicalSize;
            using var raster = SKSurface.Create(new SKImageInfo((int)size.Width, (int)size.Height))!;
            raster.Canvas.Clear(SKColors.White);
            using var surface = SkiaRenderSurface.Borrow(raster.Canvas, size, new PhysicalPoint(0, 0));
            var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld,
                viewport.Camera.Zoom, viewport.Metrics, new TilePyramidSpec(2, 2, false));
            using (var frame = _renderer.BeginFrame(surface, viewport))
                foreach (var placement in placements)
                {
                    _renderer.DrawTile(frame, _tiles[placement.Tile].Prepared, placement);
                    DirectDraws++;
                }
            return raster.Snapshot();
        }

        internal SKImage Present(ViewportSnapshot viewport)
        {
            if (viewport.Camera.Zoom != 2 || viewport.Camera.BearingDegrees != 0
                || viewport.Camera.PaddingLogical != Insets.Zero || viewport.Metrics.DeviceScale != 1)
                throw new ArgumentException("This fixture only admits its fixed north-up zoom/DPI.");
            var placements = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld,
                viewport.Camera.Zoom, viewport.Metrics, new TilePyramidSpec(2, 2, false));
            LastVisible = placements.Select(p => p.Tile).ToArray();
            var size = viewport.Metrics.PhysicalSize;
            using var output = SKSurface.Create(new SKImageInfo((int)size.Width, (int)size.Height))!;
            output.Canvas.Clear(SKColors.White);
            var projector = new ScreenProjector(viewport);
            foreach (var placement in placements)
            {
                if (!_tiles.ContainsKey(placement.Tile)) Build(placement);
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0),
                    new TileGeometryContext(placement, 512));
                var position = projector.Project(new RenderInputPoint.World(world));
                output.Canvas.DrawImage(Image(placement.Tile), (float)position.X, (float)position.Y);
            }
            return output.Snapshot();
        }

        private void Build(TilePlacement placement)
        {
            var prepared = _renderer.PrepareTile("s", placement.Tile, content[placement.Tile], _style, default);
            try
            {
                using var matchingRaster = matchIntermediateFormat ? SKSurface.Create(new SKImageInfo(512, 512)) : null;
                using var surface = matchingRaster is null
                    ? SkiaRenderSurface.CreateOwned(new SizeD(512, 512), 1)
                    : SkiaRenderSurface.Borrow(matchingRaster.Canvas, new SizeD(512, 512), new PhysicalPoint(0, 0));
                surface.Canvas.Clear(SKColors.Transparent);
                var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(placement, 512));
                var viewport = new ViewportSnapshot(new CameraState(center, 2, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(512, 512), 1));
                using (var frame = _renderer.BeginFrame(surface, viewport))
                {
                    Rasterizations[placement.Tile] = Rasterizations.GetValueOrDefault(placement.Tile) + 1;
                    _renderer.DrawTile(frame, prepared, placement);
                }
                _tiles.Add(placement.Tile, (prepared, (matchingRaster ?? surface.OwnedSurface!).Snapshot()));
            }
            catch { prepared.Dispose(); throw; }
        }

        public void Dispose()
        {
            _retainedLayers?.Dispose();
            if (!matchIntermediateFormat)
                foreach (var image in _layerImages.Values) image.Dispose();
            foreach (var prepared in _layerPrepared.Values) prepared.Dispose();
            _layerImages.Clear();
            _layerPrepared.Clear();
            foreach (var tile in _tiles.Values) { tile.Image.Dispose(); tile.Prepared.Dispose(); }
            _tiles.Clear();
        }
    }
}
