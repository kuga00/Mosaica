using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileSubregionImagesTests
{
    private static readonly TilePlacement Placement = new(new TileId(14, 9000, 7000), 0);
    private static TileSubregionLayout Layout(int column = 2, int row = 5, double zoom = 17, double dpi = 1)
        => new(zoom, 14, dpi, column, row);

    [Fact]
    public void AToBToAReusesImagesAndConnectsGenerationToPresentation()
    {
        using var prepared = Prepare();
        using var lease = Lease(prepared);
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 16_000_000);
        var a = Layout(dpi: 1.5);
        var b = Layout(3, dpi: 1.5);
        using var first = cache.Acquire(lease, Placement, [0], a);
        using var second = cache.Acquire(lease, Placement, [0], b);
        using var again = cache.Acquire(lease, Placement, new List<int> { 0 }, Layout(dpi: 1.5));
        Assert.Same(first.Image, again.Image);
        Assert.Equal(2, cache.GeneratedImageCount);
        Assert.Equal(a.PixelBytes + b.PixelBytes, cache.RetainedPixelBytes);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(3 * 64, 5.5 * 64), new TileGeometryContext(Placement, 512));
        var viewport = new ViewportSnapshot(new CameraState(center, 17, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(800, 600), 1.5));
        using var surface = SKSurface.Create(new SKImageInfo(1200, 900, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        surface.Canvas.Clear(SKColors.Transparent);
        SkiaTileSubregionPresentation.Draw(surface.Canvas, viewport,
            [new(again.Image, Placement, a), new(second.Image, Placement, b)]);
        using var snapshot = surface.Snapshot();
        using var pixels = SKBitmap.FromImage(snapshot);
        for (var x = 597; x <= 603; x++) Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(x, 450));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("placement")]
    [InlineData("layers")]
    [InlineData("layer-subset")]
    [InlineData("zoom")]
    [InlineData("dpi")]
    [InlineData("column")]
    [InlineData("row")]
    public void KeyChangesDoNotReuseStaleImage(string change)
    {
        using var prepared = Prepare();
        using var other = Prepare(); // Same PreparedTileKey, distinct prepared incarnation.
        using var lease = Lease(prepared);
        using var otherLease = Lease(other);
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Bgra8888, 64_000_000);
        using var first = cache.Acquire(lease, Placement, [0], Layout());
        var layout = change switch
        {
            "zoom" => Layout(zoom: 17.25), "dpi" => Layout(dpi: 1.5),
            "column" => Layout(3), "row" => Layout(row: 4), _ => Layout()
        };
        using var second = cache.Acquire(change == "prepared" ? otherLease : lease,
            change == "placement" ? new TilePlacement(Placement.Tile, 1) : Placement,
            change == "layers" ? [1] : change == "layer-subset" ? [0, 1] : [0], layout);
        Assert.NotSame(first.Image, second.Image);
        Assert.Equal(2, cache.GeneratedImageCount);
        using var original = cache.Acquire(lease, Placement, [0], Layout());
        Assert.Same(first.Image, original.Image);
    }

    [Fact]
    public void LayerInputIsCopiedBeforePinCallbackAndHitsUseValueEquality()
    {
        using var prepared = Prepare();
        var layers = new List<int> { 0 };
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            layers[0] = 1;
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { });
        }, static _ => { });
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 4_000_000);
        using var first = cache.Acquire(lease, Placement, layers, Layout());
        using var bitmap = SKBitmap.FromImage(first.Image);
        Assert.Equal(new SKColor(255, 0, 0, 128), bitmap.GetPixel(200, 200));
        using var same = cache.Acquire(lease, Placement, [0], Layout());
        Assert.Same(first.Image, same.Image);
        Assert.Equal(1, cache.GeneratedImageCount);
        using var changed = cache.Acquire(lease, Placement, layers, Layout());
        Assert.NotSame(first.Image, changed.Image);
        Assert.Equal(2, cache.GeneratedImageCount);
    }

    [Fact]
    public void LruRetirementAndOwnerDisposalPreserveOutstandingReferences()
    {
        using var prepared = Prepare();
        using var lease = Lease(prepared);
        var a = Layout();
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 2 * a.PixelBytes);
        var first = cache.Acquire(lease, Placement, [0], a);
        var second = cache.Acquire(lease, Placement, [0], Layout(3));
        var aImage = first.Image;
        var bImage = second.Image;
        using (var touch = cache.Acquire(lease, Placement, [0], a)) Assert.Same(aImage, touch.Image);
        var third = cache.Acquire(lease, Placement, [0], Layout(4)); // B retires, A was most recent.
        Assert.Equal(2, cache.Count);
        Assert.Equal(2 * a.PixelBytes, cache.RetainedPixelBytes);
        Assert.NotEqual(IntPtr.Zero, bImage.Handle);
        second.Dispose();
        Assert.Equal(IntPtr.Zero, bImage.Handle);
        using (var hit = cache.Acquire(lease, Placement, [0], a)) Assert.Same(aImage, hit.Image);
        Assert.Equal(3, cache.GeneratedImageCount);
        cache.Dispose();
        Assert.Equal(0, cache.RetainedPixelBytes);
        Assert.NotEqual(IntPtr.Zero, aImage.Handle);
        var cImage = third.Image;
        first.Dispose(); third.Dispose();
        Assert.Equal(IntPtr.Zero, aImage.Handle);
        Assert.Equal(IntPtr.Zero, cImage.Handle);
        prepared.ThrowIfDisposed(); // Cache never owns the prepared paths.
        Assert.Throws<ObjectDisposedException>(() => cache.Acquire(lease, Placement, [0], a));
    }

    [Fact]
    public void OversizeImagesAreCallerOwnedAndDoNotRetireExistingCacheEntry()
    {
        using var prepared = Prepare();
        using var lease = Lease(prepared);
        var a = Layout();
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, a.PixelBytes);
        using var first = cache.Acquire(lease, Placement, [0], a);
        var temporary = cache.Acquire(lease, Placement, [0], Layout(dpi: 1.5));
        var image = temporary.Image;
        Assert.Equal(a.PixelBytes, cache.RetainedPixelBytes);
        Assert.Equal(1, cache.Count);
        temporary.Dispose();
        Assert.Equal(IntPtr.Zero, image.Handle);
        using var same = cache.Acquire(lease, Placement, [0], a);
        Assert.Same(first.Image, same.Image);
        Assert.Equal(2, cache.GeneratedImageCount);
    }

    [Theory]
    [InlineData("hit")]
    [InlineData("miss")]
    [InlineData("oversize")]
    [InlineData("generation-and-pin")]
    public void PinReleaseFailureDoesNotLeakUnreturnedReferenceOrChangeCache(string mode)
    {
        using var prepared = Prepare();
        var pins = 0;
        var failRelease = false;
        var pinError = new InvalidOperationException("pin");
        var generationError = new InvalidOperationException("generation");
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            pins++;
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { pins--; if (failRelease) throw pinError; });
        }, static _ => { });
        var a = Layout();
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, a.PixelBytes * 2);
        var first = cache.Acquire(lease, Placement, [0], a);
        var existing = first.Image;
        SKImage? candidate = null;
        SharedTileImage.Reference? returned = null;
        failRelease = true;
        var error = Record.Exception(() => returned = cache.Acquire(lease, Placement, [0],
            mode == "hit" ? a : mode == "oversize" ? Layout(dpi: 2) : Layout(3),
            new SkiaTileRasterTestHooks { AfterSnapshot = image =>
            {
                candidate = image;
                if (mode == "generation-and-pin") throw generationError;
            } }));
        Assert.Same(mode == "generation-and-pin" ? generationError : pinError, error);
        Assert.Null(returned);
        Assert.Equal(0, pins);
        Assert.Equal(1, cache.Count);
        Assert.Equal(a.PixelBytes, cache.RetainedPixelBytes);
        if (mode == "hit") Assert.Null(candidate);
        else { Assert.NotNull(candidate); Assert.Equal(IntPtr.Zero, candidate.Handle); }
        failRelease = false;
        using (var hit = cache.Acquire(lease, Placement, [0], a)) Assert.Same(existing, hit.Image);
        cache.Dispose();
        Assert.NotEqual(IntPtr.Zero, existing.Handle);
        first.Dispose();
        Assert.Equal(IntPtr.Zero, existing.Handle); // Would stay live if the failed hit leaked a reference.
    }

    [Theory]
    [InlineData("acquire", true)]
    [InlineData("acquire", false)]
    [InlineData("release", true)]
    [InlineData("release", false)]
    [InlineData("snapshot", false)]
    [InlineData("snapshot-primary", false)]
    public void CallbackDisposalCannotResurrectCacheOrLeakUnreturnedImages(string stage, bool hit)
    {
        using var prepared = Prepare();
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 4_000_000);
        var armed = false;
        var pins = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            pins++;
            if (armed && stage == "acquire") cache.Dispose();
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, () =>
            {
                pins--;
                if (armed && stage == "release") cache.Dispose();
            });
        }, static _ => { });
        var old = cache.Acquire(lease, Placement, [0], Layout());
        var existing = old.Image;
        SKImage? candidate = null;
        SharedTileImage.Reference? returned = null;
        var primary = new InvalidOperationException("snapshot-primary");
        armed = true;
        var error = Record.Exception(() => returned = cache.Acquire(lease, Placement, [0], hit ? Layout() : Layout(3),
            new SkiaTileRasterTestHooks { AfterSnapshot = image =>
            {
                candidate = image;
                if (stage.StartsWith("snapshot")) cache.Dispose();
                if (stage == "snapshot-primary") throw primary;
            } }));
        if (stage == "snapshot-primary") Assert.Same(primary, error);
        else Assert.IsType<ObjectDisposedException>(error);
        Assert.Null(returned);
        Assert.Equal(0, pins);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.RetainedPixelBytes);
        if (stage == "acquire" || hit) Assert.Null(candidate);
        else { Assert.NotNull(candidate); Assert.Equal(IntPtr.Zero, candidate.Handle); }
        Assert.NotEqual(IntPtr.Zero, existing.Handle);
        cache.Dispose(); // Repeated dispose cannot be relied on to clear resurrected entries.
        Assert.Equal(0, cache.Count);
        old.Dispose();
        Assert.Equal(IntPtr.Zero, existing.Handle);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void FailedHitDoesNotTouchRecencyAndThreadAndLeaseGuardsDoNotMutateCache()
    {
        using var prepared = Prepare();
        var fail = false;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { if (fail) throw new InvalidOperationException("pin"); }),
            static _ => { });
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 2 * Layout().PixelBytes);
        using var a = cache.Acquire(lease, Placement, [0], Layout());
        var b = cache.Acquire(lease, Placement, [0], Layout(3));
        var bImage = b.Image;
        using (var touch = cache.Acquire(lease, Placement, [0], Layout())) Assert.Same(a.Image, touch.Image);
        fail = true;
        Assert.Throws<InvalidOperationException>(() => cache.Acquire(lease, Placement, [0], Layout(3)));
        fail = false;
        using var c = cache.Acquire(lease, Placement, [0], Layout(4));
        b.Dispose();
        Assert.Equal(IntPtr.Zero, bImage.Handle); // Failed hit did not promote B above A.
        using (var stillA = cache.Acquire(lease, Placement, [0], Layout())) Assert.Same(a.Image, stillA.Image);
        Assert.Equal(3, cache.GeneratedImageCount);
        Exception? otherThreadError = null;
        var thread = new Thread(() => otherThreadError = Record.Exception(() => cache.Acquire(lease, Placement, [0], Layout())));
        thread.Start(); thread.Join();
        Assert.IsType<InvalidOperationException>(otherThreadError);
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cache.Acquire(lease, Placement, [0], Layout()));
        Assert.Equal(2 * Layout().PixelBytes, cache.RetainedPixelBytes);
        Assert.Equal(3, cache.GeneratedImageCount);
    }

    [Fact]
    public void MismatchedDataZoomOrTileFailsBeforeGeneration()
    {
        using var prepared = Prepare();
        using var lease = Lease(prepared);
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 4_000_000);
        Assert.Throws<ArgumentException>(() => cache.Acquire(lease, Placement, [0], new TileSubregionLayout(17, 13, 1, 2, 5)));
        Assert.Throws<ArgumentException>(() => cache.Acquire(lease, new TilePlacement(new TileId(14, 9001, 7000), 0), [0], Layout()));
        Assert.Equal(0, cache.GeneratedImageCount);
        Assert.Equal(0, cache.RetainedPixelBytes);
    }

    [Fact]
    public void DisposedPreparedAndInvalidGroupAreRejectedEvenAfterCacheHit()
    {
        using var prepared = Prepare();
        using var lease = Lease(prepared);
        using var cache = new SkiaTileSubregionImages(new SkiaTileRenderer(), SKColorType.Rgba8888, 4_000_000);
        using var first = cache.Acquire(lease, Placement, [0], Layout());
        foreach (var layers in new int[][] { [], [1, 0], [0, 0], [-1], [99] })
            Assert.ThrowsAny<ArgumentException>(() => cache.Acquire(lease, Placement, layers, Layout()));
        Assert.Equal(1, cache.GeneratedImageCount);
        prepared.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cache.Acquire(lease, Placement, [0], Layout()));
        Assert.NotEqual(IntPtr.Zero, first.Image.Handle);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void SerializedOwnerRejectsUngatedUseAndPermitsSequentialWorkerChanges()
    {
        using var prepared=Prepare();using var lease=Lease(prepared);
        var gate=new object();
        var owner=SkiaTileSubregionImages.CreateForSerializedAccess(new SkiaTileRenderer(),SKColorType.Rgba8888,gate,4_000_000);
        Assert.Throws<InvalidOperationException>(()=>owner.Acquire(lease,Placement,[0],Layout()));
        Assert.Throws<InvalidOperationException>(()=>owner.Dispose());
        SKImage? image=null;Exception? failure=null;
        void Work()
        {
            try
            {
                lock(gate)
                {
                    using var reference=owner.Acquire(lease,Placement,[0],Layout());
                    if(image is null)image=reference.Image;else Assert.Same(image,reference.Image);
                }
            }
            catch(Exception error){failure=error;}
        }
        var first=new Thread(Work);first.Start();first.Join();
        var second=new Thread(Work);second.Start();second.Join();
        Assert.Null(failure);Assert.Equal(1,owner.GeneratedImageCount);
        lock(gate)owner.Dispose();
        Assert.NotNull(image);Assert.Equal(IntPtr.Zero,image.Handle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedOnlyHitAndMissDoNotGenerateOrTouchLru(bool hit)
    {
        using var prepared=Prepare();using var lease=Lease(prepared);
        using var owner=new SkiaTileSubregionImages(new SkiaTileRenderer(),SKColorType.Rgba8888,2*Layout().PixelBytes);
        Assert.Null(owner.TryAcquireCached(lease,Placement,[0],Layout()));Assert.Equal(0,owner.GeneratedImageCount);
        var a=owner.Acquire(lease,Placement,[0],Layout());var image=a.Image;
        using var b=owner.Acquire(lease,Placement,[0],Layout(3));
        var bytes=owner.RetainedPixelBytes;
        using(var cached=owner.TryAcquireCached(lease,Placement,[0],hit?Layout():Layout(4)))
        {if(hit){Assert.NotNull(cached);Assert.Same(image,cached.Image);}else Assert.Null(cached);}
        Assert.Equal(2,owner.GeneratedImageCount);Assert.Equal(bytes,owner.RetainedPixelBytes);
        using var c=owner.Acquire(lease,Placement,[0],Layout(4));
        a.Dispose();Assert.Equal(IntPtr.Zero,image.Handle); // A stays oldest even after a successful cached read.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedOnlyPinReleaseFaultCannotLeakUnreturnedReference(bool hit)
    {
        using var prepared=Prepare();var fail=false;var pins=0;
        var fault=new InvalidOperationException("cached-pin");
        using var lease=new PreparedTileLease<SkiaPreparedTile>(prepared.Key,_=>
        {pins++;return new LeaseDrawPin<SkiaPreparedTile>(prepared,()=>{pins--;if(fail)throw fault;});},static _=>{});
        using var owner=new SkiaTileSubregionImages(new SkiaTileRenderer(),SKColorType.Rgba8888,4_000_000);
        var reference=owner.Acquire(lease,Placement,[0],Layout());var image=reference.Image;
        fail=true;
        Assert.Same(fault,Record.Exception(()=>owner.TryAcquireCached(lease,Placement,[0],hit?Layout():Layout(3))));
        Assert.Equal(0,pins);Assert.Equal(1,owner.GeneratedImageCount);
        owner.Dispose();Assert.NotEqual(IntPtr.Zero,image.Handle);
        reference.Dispose();Assert.Equal(IntPtr.Zero,image.Handle);
    }

    private static PreparedTileLease<SkiaPreparedTile> Lease(SkiaPreparedTile prepared)
        => new(prepared.Key, _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }), static _ => { });

    [Theory]
    [InlineData(14, 1)]
    [InlineData(14.5, 1)]
    [InlineData(15, 1)]
    [InlineData(15, 2)]
    public void FillPattern_WorldPhaseAndSinglePeriod(double zoom, int dpi)
    {
        var renderer = new SkiaTileRenderer();
        var tilePixels = 512 << ((int)zoom - 14);
        var magnification = Math.Pow(2, zoom - Math.Floor(zoom));
        foreach (var x in new[] { 9000, 9001 })
        {
            var placement = new TilePlacement(new TileId(14, x, 7000), 0);
            using var prepared = PatternTile(placement);
            using var lease = Lease(prepared);
            using var missing = SkiaTileLayerRaster.Create(renderer, lease, placement, 0, zoom, dpi, SKColorType.Rgba8888);
            using var blank = SKBitmap.FromImage(missing);
            Assert.Equal(0, blank.GetPixel(0, 10).Alpha);
            Assert.Equal(0, blank.GetPixel(20, 10).Alpha);
            // Asymmetric five-pixel repeat, including fully transparent texels.
            var bytes = new byte[5 * dpi * 4];
            for (int i = 0; i < dpi; i++) bytes[i * 4] = bytes[i * 4 + 3] = 255;
            prepared.TypedDrawables.Single().BindPattern(new SpriteImageSlice("stripe",
                SpriteAssetManager.SelectPixelRatio(dpi), dpi, 5 * dpi, 1, bytes, false));
            using var image = SkiaTileLayerRaster.Create(renderer, lease, placement, 0, zoom, dpi, SKColorType.Rgba8888);
            using var full = SKBitmap.FromImage(image);
            for (int i = 0; i < full.Width - 1; i++)
            {
                var phase = (x * tilePixels * dpi + (i + .5) / magnification - .5) % (5 * dpi);
                var distance = Math.Min(5 * dpi - phase, Math.Max(0, phase - (dpi - 1)));
                var expected = 128 * Math.Max(0, 1 - distance);
                Assert.InRange(Math.Abs(full.GetPixel(i, 10).Alpha - expected), 0, 2);
            }
            if (zoom != 15) continue;
            var region = Layout(1, 1, zoom, dpi);
            using var part = SkiaTileLayerRaster.CreateSubregionGroup(renderer, lease, placement, [0], region, SKColorType.Rgba8888);
            using var pixels = SKBitmap.FromImage(part);
            for (int i = 0; i < 512 * dpi; i++)
                Assert.Equal(full.GetPixel(512 * dpi + i, 512 * dpi + 10),
                    pixels.GetPixel(TileSubregionLayout.Gutter + i, TileSubregionLayout.Gutter + 10));
        }
    }

    [Fact]
    public void FillPattern_AsymmetricRepeatContinuesAcrossFourTileCorners()
    {
        var renderer = new SkiaTileRenderer();
        var bytes = new byte[5 * 3 * 4];
        for (int i = 0; i < 15; i++)
        {
            bytes[4 * i + i % 3] = 255;
            bytes[4 * i + 3] = 255;
        }
        // Offset one cell so both axes affect the expected color.
        bytes[0] = 0;
        bytes[1] = 255;
        var slice = new SpriteImageSlice("stripe", SpritePixelRatio.OneX, 1, 5, 3, bytes, false);
        foreach (var x in new[] { 9000, 9001 })
        foreach (var y in new[] { 7000, 7001 })
        {
            var placement = new TilePlacement(new TileId(14, x, y), 0);
            using var prepared = PatternTile(placement);
            prepared.TypedDrawables.Single().BindPattern(slice);
            using var lease = Lease(prepared);
            using var image = SkiaTileLayerRaster.Create(renderer, lease, placement, 0, 14, 1, SKColorType.Rgba8888);
            using var pixels = SKBitmap.FromImage(image);
            for (int i = 0; i < 10; i++)
            for (int j = 0; j < 6; j++)
            {
                var px = x == 9000 ? 511 - i : i;
                var py = y == 7000 ? 511 - j : j;
                var offset = 4 * (((y * 512 + py) % 3) * 5 + (x * 512 + px) % 5);
                Assert.Equal(new SKColor(bytes[offset], bytes[offset + 1], bytes[offset + 2], 128),
                    pixels.GetPixel(px, py));
            }
        }
    }

    private static SkiaPreparedTile PatternTile(TilePlacement placement)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"pattern","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-pattern":"stripe","fill-color":"#00ff00","fill-opacity":0.5}}]}
            """);
        var path = new SKPath();
        path.AddRect(new SKRect(0, 0, 512, 512));
        return new SkiaPreparedTile(new PreparedTileKey("s", placement.Tile, default, style.Revision, RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers.Single(), [new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon, [path], null, null)])])]);
    }

    private static SkiaPreparedTile Prepare()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)"}},
            {"id":"blue","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(0,0,255,0.5)"}}]}
            """);
        return new SkiaPreparedTile(new PreparedTileKey("s", Placement.Tile, default, style.Revision, RenderBackendKind.Skia),
            style.Layers.Select(layer =>
            {
                var path = new SKPath(); path.AddRect(new SKRect(0, 0, 512, 512));
                return new SkiaPreparedDrawable(layer, [new SkiaExtentBatch(512,
                    [new SkiaPreparedFeature(MvtGeometryKind.Polygon, [path], null, null)])]);
            }).ToList());
    }
}
