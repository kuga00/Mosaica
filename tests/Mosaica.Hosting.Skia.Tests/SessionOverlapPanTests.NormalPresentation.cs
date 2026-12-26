using Mosaica.Core;
using Mosaica.Control;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class SessionOverlapPanTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(.001, "RasterLayout")]
    [InlineData(8, "RasterLayout")]
    [InlineData(2, "Budget")]
    public async Task UnsupportedRasterLayoutPreservesPreviouslyCachedScene(double dpi, string reason)
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 3L * 1024 * 1024);
        fixture.ReleaseC.TrySetResult();
        var context = fixture.Session.TileLayerContextForTesting!;
        using var initial = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        using (var target = SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics)) initial.Render(target);
        var saved = context.DiagnosticsForTesting;
        using var scene = context.TryAcquireCompleteScene(initial);
        Assert.NotNull(scene);
        var old = At(128);
        var view = new ViewportSnapshot(old.Camera, new ViewportMetrics(new SizeD(80, 60), dpi));
        fixture.Session.SetViewport(view);
        await fixture.Ready();
        await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
        using var rejected = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        var retired = false;
        context.BeforeRetirementForTesting = () => retired = true;
        using (var target = SkiaRenderSurface.CreateOwned(view.Metrics)) rejected.Render(target);
        Assert.False(retired);
        Assert.Equal(saved, context.DiagnosticsForTesting);
        Assert.Contains($"lastRejection={reason};", context.AdmissionDiagnosticForTesting);
        Assert.Null(context.TryAcquireCompleteScene(rejected));
        using var oldTarget = SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics);
        oldTarget.Canvas.Clear(SKColors.White);
        scene!.Draw(oldTarget.Canvas, initial.Viewport);
        using var image = oldTarget.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(136, 40));
        using var reacquired = context.TryAcquireCompleteScene(initial);
        Assert.NotNull(reacquired);
        Assert.Equal(saved, context.DiagnosticsForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DpiTransitionsKeepHeldSceneDrawableUntilReplacementAndReleaseReservations()
    {
        await using var fixture=await Fixture.Create(retained:true);
        fixture.ReleaseC.TrySetResult();
        var context=fixture.Session.TileLayerContextForTesting!;
        SkiaTileImageScene? previous=null;
        ViewportSnapshot? previousView=null;
        byte[]? previousPixels=null;
        try
        {
            foreach(var dpi in new[]{1d,1.75,1.25,1})
            {
                var view=new ViewportSnapshot(At(128).Camera,new ViewportMetrics(new SizeD(801,601),dpi));
                fixture.Session.SetViewport(view);
                await fixture.Ready();
                await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
                using var frame=Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
                Assert.True(frame.IsComplete);
                if(previous is not null)
                {
                    using var oldTarget=SkiaRenderSurface.CreateOwned(previousView!.Metrics);
                    previous.Draw(oldTarget.Canvas,previousView);
                    using var oldImage=oldTarget.OwnedSurface!.Snapshot(); using var oldBitmap=SKBitmap.FromImage(oldImage);
                    Assert.Equal(previousPixels,oldBitmap.Bytes);
                    Assert.Throws<ArgumentException>(()=>previous.Draw(oldTarget.Canvas,view));
                }
                using var geometry=SkiaRenderSurface.CreateOwned(view.Metrics);
                using var labels=SkiaRenderSurface.CreateOwned(view.Metrics);
                frame.RenderSeparated(geometry,labels);
                var current=context.TryAcquireCompleteScene(frame);
                Assert.NotNull(current);
                try
                {
                    Assert.Equal(previous is null?1:2,context.SceneProtectionForTesting.Scenes);
                    // Generation/cache retirement cannot invalidate the still-held old scene.
                    if(previous is not null)
                    {
                        using var oldTarget=SkiaRenderSurface.CreateOwned(previousView!.Metrics);
                        previous.Draw(oldTarget.Canvas,previousView);
                        using var oldImage=oldTarget.OwnedSurface!.Snapshot(); using var oldBitmap=SKBitmap.FromImage(oldImage);
                        Assert.Equal(previousPixels,oldBitmap.Bytes);
                    }
                    using var target=SkiaRenderSurface.CreateOwned(view.Metrics);
                    current!.Draw(target.Canvas,view);
                    using var image=target.OwnedSurface!.Snapshot(); using var bitmap=SKBitmap.FromImage(image);
                    using var expectedImage=geometry.OwnedSurface!.Snapshot(); using var expected=SKBitmap.FromImage(expectedImage);
                    Assert.Equal(expected.Bytes,bitmap.Bytes);
                    previous?.Dispose(); previous=current; current=null;
                    previousView=view; previousPixels=bitmap.Bytes;
                    Assert.Equal(1,context.SceneProtectionForTesting.Scenes);
                }
                finally { current?.Dispose(); }
            }
        }
        finally { previous?.Dispose(); }
        Assert.Equal((0L,0),context.SceneProtectionForTesting);
        Assert.Equal((4L,0L),context.PathCountsForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1.25, false, 14)] [InlineData(1.25, true, 14)]
    [InlineData(1.75, false, 14)] [InlineData(1.75, true, 14)]
    [InlineData(1, false, 14.137)] [InlineData(1, true, 14.25)]
    [InlineData(1.75, false, 14.25)] [InlineData(1.75, true, 14.137)]
    public async Task FractionalPhysicalWindowAdmitsNormalAndSeparatedImagesAndReusesScene(double dpi, bool separated, double zoom)
    {
        await using var fixture=await Fixture.Create(retained:true);
        fixture.ReleaseC.TrySetResult();
        var context=fixture.Session.TileLayerContextForTesting!;
        var initialCount=0;
        foreach(var left in new[]{128,136,128})
        {
            var original=At(left);
            var requested=new ViewportSnapshot(new CameraState(original.Camera.CenterWorld,zoom,0,Insets.Zero),
                new ViewportMetrics(new SizeD(801,601),dpi));
            fixture.Session.SetViewport(requested);
            await fixture.Ready();
            await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            using var frame=Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
            Assert.True(frame.IsComplete);
            using var geometry=SkiaRenderSurface.CreateOwned(requested.Metrics);
            using var labels=SkiaRenderSurface.CreateOwned(requested.Metrics);
            if(separated) frame.RenderSeparated(geometry,labels);
            else frame.Render(geometry);
            Assert.Equal(0L,context.PathCountsForTesting.Fallback);
            Assert.True(context.PathCountsForTesting.Admitted>0);
            Assert.Equal(new SizeD(Math.Ceiling(801*dpi),Math.Ceiling(601*dpi)),geometry.BackingSize);
            var generated=context.DiagnosticsForTesting.GeneratedImages;
            Assert.True(generated>0);
            if(initialCount==0) initialCount=generated;
            else Assert.Equal(initialCount,generated);
            using var scene=context.TryAcquireCompleteScene(frame);
            Assert.NotNull(scene);
            using var target=SkiaRenderSurface.CreateOwned(requested.Metrics);
            scene!.Draw(target.Canvas,requested);
            using var expectedImage=geometry.OwnedSurface!.Snapshot(); using var expected=SKBitmap.FromImage(expectedImage);
            using var actualImage=target.OwnedSurface!.Snapshot(); using var actual=SKBitmap.FromImage(actualImage);
            Assert.Equal(expected.Bytes,actual.Bytes);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CompleteSceneAcquisitionIsNonGeneratingBoundedAndIndependentOfContextRetirement()
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Null(context.TryAcquireCompleteScene(frame));
        Assert.Equal((0L, 0), context.SceneProtectionForTesting);
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        var generated = context.DiagnosticsForTesting.GeneratedImages;
        using var scene = Assert.IsType<SkiaTileImageScene>(context.TryAcquireCompleteScene(frame));
        using var second = Assert.IsType<SkiaTileImageScene>(context.TryAcquireCompleteScene(frame));
        Assert.Equal((4L * SkiaTileLayerImages.ImagePixelBytes,2),context.SceneProtectionForTesting);
        Assert.Null(context.TryAcquireCompleteScene(frame));
        Assert.Equal(generated, context.DiagnosticsForTesting.GeneratedImages);
        await session.DisposeAsync();
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        surface.Canvas.Clear(SKColors.White);
        scene.Draw(surface.Canvas, frame.Viewport);
        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(snapshot);
        Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(136, 40));
        Assert.Null(context.TryAcquireCompleteScene(frame));
        scene.Dispose(); second.Dispose();
        Assert.Equal((0L, 0), context.SceneProtectionForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task GroupSceneBudgetFailureRollsBackAndOwnerRetirementKeepsAcquiredSceneDrawable()
        => await WithPresentationFrames((initial, final, style) =>
        {
            using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888,
                2*SkiaTileLayerImages.ImagePixelBytes,3*SkiaTileLayerImages.ImagePixelBytes);
            using(var target=SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics)) context.Present(initial,target);
            Assert.Equal((2,2*SkiaTileLayerImages.ImagePixelBytes),context.DiagnosticsForTesting);
            using var scene=Assert.IsType<SkiaTileImageScene>(context.TryAcquireCompleteScene(initial));
            Assert.Null(context.TryAcquireCompleteScene(initial)); // 2+2 MiB cannot fit 3 MiB.
            Assert.Equal((2*SkiaTileLayerImages.ImagePixelBytes,1),context.SceneProtectionForTesting);
            using(var target=SkiaRenderSurface.CreateOwned(final.Viewport.Metrics)) context.Present(final,target);
            Assert.Null(context.TryAcquireCompleteScene(initial)); // A was retired; partially acquired refs are rolled back.
            Assert.Equal((2*SkiaTileLayerImages.ImagePixelBytes,1),context.SceneProtectionForTesting);
            context.Dispose();
            using var actual=SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics);
            actual.Canvas.Clear(SKColors.White); scene.Draw(actual.Canvas,initial.Viewport);
            using var expected=SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics);
            expected.Canvas.Clear(SKColors.White);
            foreach(var placement in initial.Items.Select(i=>i.Placement).Distinct())
            {
                var item=initial.Items.First(i=>i.Placement==placement);
                using var pin=item.Lease.AcquireDrawPin();
                DrawTileGroupReference(expected.Canvas,new SkiaTileRenderer(),pin.Raw,placement,initial.Viewport);
            }
            using var ai=actual.OwnedSurface!.Snapshot(); using var ei=expected.OwnedSurface!.Snapshot();
            using var ap=SKBitmap.FromImage(ai); using var ep=SKBitmap.FromImage(ei);
            Assert.Equal(ep.Bytes,ap.Bytes);
            scene.Dispose(); Assert.Equal((0L,0),context.SceneProtectionForTesting);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CompleteSceneAcquisitionDoesNotWaitForContextGate()
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        var gate = typeof(TileLayerPresentationContext).GetField("_gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(context)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (gate) { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var acquire = Task.Run(() => context.TryAcquireCompleteScene(frame));
            using var result = await acquire.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(result);
            Assert.False(holder.IsCompleted);
            Assert.Equal((0L, 0), context.SceneProtectionForTesting);
        }
        finally { release.Set(); await holder; }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TileSceneSharesPixelsWithinBoundAndSurvivesCacheRetirement()
    {
        await using var fixture = await Fixture.Create(retained: true);
        using var frame = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        var items = frame.Items.Select(i => new SkiaTileLayerLeasePresentationItem(
            i.Lease, i.Placement, i.DocumentLayerIndex)).ToArray();
        using var images = new SkiaTileLayerImages(new SkiaTileRenderer(), SKColorType.Rgba8888);
        var budget = new TileSceneBudget(8 * SkiaTileLayerImages.ImagePixelBytes, 2);
        foreach (var item in items) images.GetOrCreate(item.Lease, item.Placement, item.DocumentLayerIndex);
        var generated = images.GeneratedImageCount;
        using var scene = Assert.IsType<SkiaTileImageScene>(images.TryAcquireScene(items, budget));
        using var second = Assert.IsType<SkiaTileImageScene>(images.TryAcquireScene(items, budget));
        Assert.Equal((8L * SkiaTileLayerImages.ImagePixelBytes, 2), budget.Used);
        Assert.Null(images.TryAcquireScene(items, budget));
        Assert.Equal(generated, images.GeneratedImageCount);
        var borrowed = images.GetOrCreate(items[0].Lease, items[0].Placement, items[0].DocumentLayerIndex);
        images.RetainOnly([]);
        Assert.Equal(0, images.RetainedPixelBytes);
        images.Dispose();
        Assert.NotEqual(IntPtr.Zero, borrowed.Handle);
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        surface.Canvas.Clear(SKColors.White);
        scene.Draw(surface.Canvas, frame.Viewport);
        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(snapshot);
        AssertColorWithinRgbRounding(new SKColor(127, 64, 192, 255), pixels.GetPixel(136, 40));
        Assert.Equal(SKColors.White, pixels.GetPixel(136, 0));
        using var queued = scene.AcquireReference();
        scene.Dispose(); scene.Dispose();
        Assert.NotEqual(IntPtr.Zero, borrowed.Handle);
        second.Dispose(); second.Dispose();
        Assert.Equal((4L * SkiaTileLayerImages.ImagePixelBytes, 1), budget.Used);
        surface.Canvas.Clear(SKColors.White);
        queued.Draw(surface.Canvas, frame.Viewport);
        using (var queuedPixels = SKBitmap.FromImage(surface.OwnedSurface!.Snapshot()))
            AssertColorWithinRgbRounding(new SKColor(127, 64, 192, 255), queuedPixels.GetPixel(136, 40));
        queued.Dispose(); queued.Dispose();
        Assert.Equal(IntPtr.Zero, borrowed.Handle);
        Assert.Equal((0L, 0), budget.Used);
        Assert.Throws<ObjectDisposedException>(() => scene.Draw(surface.Canvas, frame.Viewport));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TileSceneMissingImageRollsBackEveryReferenceAndReservation()
    {
        await using var fixture = await Fixture.Create(retained: true);
        using var frame = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        var items = frame.Items.Select(i => new SkiaTileLayerLeasePresentationItem(
            i.Lease, i.Placement, i.DocumentLayerIndex)).ToArray();
        using var images = new SkiaTileLayerImages(new SkiaTileRenderer(), SKColorType.Rgba8888);
        var borrowed = images.GetOrCreate(items[0].Lease, items[0].Placement, items[0].DocumentLayerIndex);
        var budget = new TileSceneBudget();
        Assert.Null(images.TryAcquireScene(items, budget));
        Assert.Equal((0L, 0), budget.Used);
        Assert.Equal(1, images.GeneratedImageCount);
        images.Dispose();
        Assert.Equal(IntPtr.Zero, borrowed.Handle);
        using var tiny = new SkiaTileLayerImages(new SkiaTileRenderer(), SKColorType.Rgba8888);
        Assert.Null(tiny.TryAcquireScene(items, new TileSceneBudget(1, 2)));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewEqualViewportPreservesPreparationAndIssuesNewFrame(bool pending)
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        if (pending)
        {
            session.SetViewport(At(640));
            await fixture.CRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var branch = Assert.Single(session.BranchesForTesting);
        using var old = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        var item = old.Items.First();
        using var oldPin = item.Lease.AcquireDrawPin();
        var view = old.Viewport;
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        session.SetViewportWithCorrelation(view, default, renewPresentation: true);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.Equal(generation + 1, session.Generation);
        Assert.Equal(revision + 1, session.SubmissionRevision);
        using var next = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal(session.Generation, next.Generation);
        Assert.Equal(session.SubmissionRevision, next.SubmissionRevision);
        Assert.True(next.InvalidationSequence > old.InvalidationSequence);
        using var nextPin = next.Items.First(i => i.Placement == item.Placement).Lease.AcquireDrawPin();
        Assert.Same(oldPin.Raw, nextPin.Raw);
        Assert.Equal(view, old.Viewport);
        using (var surface = SkiaRenderSurface.CreateOwned(view.Metrics)) old.Render(surface);
        generation = session.Generation;
        revision = session.SubmissionRevision;
        session.SetViewport(view);
        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
        if (pending)
        {
            fixture.ReleaseC.TrySetResult();
            await fixture.Ready();
            MultiSourceMapFrame? completed = null;
            for (var attempt = 0; attempt < 100 && completed is null; attempt++)
            {
                var frame = session.TryAcquireFrame();
                if (frame?.IsComplete == true) completed = frame;
                else { frame?.Dispose(); await Task.Delay(10); }
            }
            using (completed)
            {
                Assert.NotNull(completed);
                Assert.Equal(generation, completed.Generation);
                Assert.True(completed.InvalidationSequence > next.InvalidationSequence);
            }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PartialRetainedFrameReusesArrivedTileAndAddsOnlyLaterArrival()
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using (var initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()))
        {
            CheckNormalPixels(initial, fixture.Context, 128, [A, B]);
        }
        Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
        session.SetViewport(At(640));
        await fixture.CRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var branch = Assert.Single(session.BranchesForTesting);
        var request = branch.CurrentSubmission;
        var cWait = request.Handle!.WaitForOutcomeAsync(C, CancellationToken.None).AsTask();
        using (var partial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()))
        {
            Assert.False(partial.IsComplete);
            Assert.Equal(new[] { B }, partial.Items.Select(item => item.Placement.Tile).Distinct());
            Check(partial, 640, false);
            // B is current; A's prepared has been disposed and is no longer reusable.
            Assert.Equal((2, 1L * 1024 * 1024), context.DiagnosticsForTesting);
            using var g = SkiaRenderSurface.CreateOwned(partial.Viewport.Metrics);
            using var l = SkiaRenderSurface.CreateOwned(partial.Viewport.Metrics);
            Assert.Throws<ObsoleteFrameRenderException>(() => partial.RenderSeparated(g, l, static () => true));
            Assert.Equal((2, 1L * 1024 * 1024), context.DiagnosticsForTesting);
        }
        var next = At(640);
        var metersPerPixel = 2 * WebMercator.WorldExtentMeters / (16384 * 512.0);
        session.SetViewport(new ViewportSnapshot(new CameraState(new WorldXY(
            next.Camera.CenterWorld.X + .25 * metersPerPixel, next.Camera.CenterWorld.Y), 14, 0, Insets.Zero), next.Metrics));
        Assert.Same(request, branch.CurrentSubmission);
        using (var partial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()))
        {
            Assert.False(partial.IsComplete);
            Check(partial, 640.25, false);
            Assert.Equal((2, 1L * 1024 * 1024), context.DiagnosticsForTesting);
        }
        Assert.False(cWait.IsCompleted);
        Assert.False(fixture.ReleaseC.Task.IsCompleted);
        Assert.Equal(1, fixture.Fetches[C]);
        fixture.ReleaseC.TrySetResult();
        await cWait.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Ready();
        MultiSourceMapFrame? arrived = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (arrived is null && DateTime.UtcNow < deadline)
        {
            arrived = session.TryAcquireFrame();
            if (arrived is null) await Task.Delay(10);
        }
        using var final = Assert.IsType<MultiSourceMapFrame>(arrived);
        Assert.True(final.IsComplete);
        Check(final, 640.25, true);
        Assert.Equal((3, 2L * 1024 * 1024), context.DiagnosticsForTesting);

        void Check(MultiSourceMapFrame frame, double left, bool complete)
        {
            using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            geometry.Canvas.Clear(SKColors.Transparent);
            labels.Canvas.Clear(SKColors.Transparent);
            var admitted = context.PathCountsForTesting.Admitted;
            frame.RenderSeparated(geometry, labels);
            Assert.Equal(admitted + 1, context.PathCountsForTesting.Admitted);
            Assert.Equal(0, context.PathCountsForTesting.Fallback);
            using var image = geometry.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            // Marker local x=256..288, y=160..192; top world pixel=128.
            var markerB = (int)Math.Floor(512 + 264 - left);
            var markerC = (int)Math.Floor(1024 + 264 - left);
            // SrcOver red(alpha128) then blue(alpha128): premul(64,0,128,192),
            // exposed by SKColor as unpremultiplied (85,0,170,192).
            Assert.Equal(new SKColor(85, 0, 170, 192), pixels.GetPixel(markerB, 40));
            if (complete)
                Assert.Equal(new SKColor(85, 0, 170, 192), pixels.GetPixel(markerC, 40));
            else
            {
                // Scan the entire interior C world region, including its future
                // marker and the position where a shifted old tile would show up.
                var start = (int)Math.Ceiling(1024 - left) + 2;
                for (var y = 2; y < pixels.Height - 2; y++)
                for (var x = start; x < pixels.Width - 2; x++) Assert.Equal(0, pixels.GetPixel(x, y).Alpha);
            }
            using var labelImage = labels.OwnedSurface!.Snapshot();
            using var labelPixels = SKBitmap.FromImage(labelImage);
            Assert.All(labelPixels.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task AllInitialTilesBlockedProducesNoFrameAndNoTileImages()
    {
        await using var fixture = await Fixture.Create(retained: true, waitReady: false);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (fixture.Fetches.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.NotEmpty(fixture.Fetches);
        Assert.False(fixture.ReleaseInitial.Task.IsCompleted);
        Assert.Null(fixture.Session.TryAcquireFrame());
        var context = fixture.Session.TileLayerContextForTesting!;
        Assert.Equal((0L, 0L), context.PathCountsForTesting);
        Assert.Equal((0, 0L), context.DiagnosticsForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("budget")]
    [InlineData("raster-bound")]
    [InlineData("image-budget")]
    public async Task SeparatedRenderFallsBackBeforeGeneratingTileImages(string condition)
    {
        await using var fixture = await Fixture.Create(retained: true,
            budget: condition == "budget" ? 0 : condition == "image-budget" ? 3L * 1024 * 1024 : 64L * 1024 * 1024);
        if (condition != "budget")
        {
            var original = At(128);
            fixture.Session.SetViewport(new ViewportSnapshot(new CameraState(original.Camera.CenterWorld,
                14, 0, Insets.Zero),
                new ViewportMetrics(original.Metrics.LogicalSize, condition == "image-budget" ? 2 : 8)));
            await fixture.Ready();
        }
        using var frame = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        geometry.Canvas.Clear(SKColors.White);
        labels.Canvas.Clear(SKColors.Transparent);
        frame.RenderSeparated(geometry, labels);
        var context = fixture.Session.TileLayerContextForTesting!;
        Assert.Equal((0L, 1L), context.PathCountsForTesting);
        Assert.Equal((0, 0L), context.DiagnosticsForTesting);
        using var image = geometry.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Contains(pixels.Pixels, color => color != SKColors.White);
        using var labelImage = labels.OwnedSurface!.Snapshot();
        using var labelPixels = SKBitmap.FromImage(labelImage);
        Assert.All(labelPixels.Pixels, color => Assert.Equal(0, color.Alpha));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SeparatedRenderReusesOverlappingTilesAndKeepsLabelTargetTransparent()
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        var previousTiles = Check();
        var original = At(128);
        var metersPerPixel = 2 * WebMercator.WorldExtentMeters / (16384 * 512.0);
        foreach (var delta in new[] { .25, -.75, 0 })
        {
            session.SetViewport(new ViewportSnapshot(new CameraState(
                new WorldXY(original.Camera.CenterWorld.X + delta * metersPerPixel,
                    original.Camera.CenterWorld.Y), 14, 0, Insets.Zero), original.Metrics));
            await fixture.Ready();
            previousTiles = Check();
            Assert.Equal(2, context.DiagnosticsForTesting.GeneratedImages);
        }
        fixture.ReleaseC.TrySetResult();
        session.SetViewport(At(640));
        await fixture.Ready();
        var targets = Assert.Single(session.BranchesForTesting).CurrentSubmission.Targets
            .Select(target => target.Tile).ToHashSet();
        var retiredTiles = previousTiles.Where(tile => !targets.Contains(tile.Key.Tile)).ToArray();
        Assert.NotEmpty(retiredTiles);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (retiredTiles.Any(tile => !tile.IsDisposed))
                await Task.Delay(10, timeout.Token);
        }
        Check();
        Assert.Equal((3, 2L * 1024 * 1024), context.DiagnosticsForTesting);

        SkiaPreparedTile[] Check()
        {
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            geometry.Canvas.Clear(SKColors.White);
            labels.Canvas.Clear(SKColors.Transparent);
            var before = context.PathCountsForTesting;
            frame.RenderSeparated(geometry, labels);
            Assert.Equal(before.Admitted + 1, context.PathCountsForTesting.Admitted);
            Assert.Equal(0, context.PathCountsForTesting.Fallback);
            using var gi = geometry.OwnedSurface!.Snapshot();
            using var gp = SKBitmap.FromImage(gi);
            Assert.Equal(new SKColor(127, 63, 191, 255), gp.GetPixel(136, 40));
            Assert.Equal(SKColors.White, gp.GetPixel(136, 0));
            // This Hosting fixture contains only interior markers; its common
            // edge is independently background (the filled-edge oracle is in Skia tests).
            var projector = new ScreenProjector(frame.Viewport);
            var rightTile = frame.Items.Select(item => item.Placement).Distinct().OrderBy(p => p.UnwrappedX).Last();
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(rightTile, 512));
            var edge = (int)Math.Floor(projector.Project(new RenderInputPoint.World(world)).X);
            Assert.Equal(SKColors.White, gp.GetPixel(edge - 1, 128));
            Assert.Equal(SKColors.White, gp.GetPixel(edge, 128));
            using var li = labels.OwnedSurface!.Snapshot();
            using var lp = SKBitmap.FromImage(li);
            Assert.All(lp.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
            return frame.Items.Select(item =>
            {
                using var pin = item.Lease.AcquireDrawPin();
                return pin.Raw;
            }).Distinct().ToArray();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparatedRetainedRenderRestoresContextAfterObsolescenceOrFault(bool fault)
    {
        await using var fixture = await Fixture.Create(retained: true);
        var context = fixture.Session.TileLayerContextForTesting!;
        var events = new RetainedRenderEventQueue();
        var start = At(128);
        var shift = 2 * WebMercator.WorldExtentMeters / (16384 * 512.0) / 8;
        var correlated = new ViewportSnapshot(new CameraState(
            new WorldXY(start.Camera.CenterWorld.X + shift, start.Camera.CenterWorld.Y), 14, 0, Insets.Zero), start.Metrics);
        fixture.Session.SetViewportWithCorrelation(correlated, new R0SubmissionCorrelation(
            new R0RequestKey(1, new MapCamera(WebMercator.Unproject(correlated.Camera.CenterWorld), 14),
                new MapViewport(768, 256, 1)), events, new R0SubmissionOrigin(1, 1)));
        await fixture.Ready();
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var labelsStarted = 0;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "DrawLabels") labelsStarted++;
        };
        try
        {
            using var frame = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
            using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            geometry.Canvas.Clear(SKColors.Transparent);
            labels.Canvas.Clear(SKColors.Transparent);
            // The probe observes the first completed independent tile image,
            // so cancellation/fault occurs before its DrawImage and before the next tile.
            bool Probe()
            {
                if (context.DiagnosticsForTesting.GeneratedImages == 0) return false;
                if (fault) throw new InvalidOperationException("retained probe fault");
                return true;
            }
            if (fault)
                Assert.Equal("retained probe fault", Assert.Throws<InvalidOperationException>(() =>
                    frame.RenderSeparated(geometry, labels, Probe)).Message);
            else Assert.Throws<ObsoleteFrameRenderException>(() => frame.RenderSeparated(geometry, labels, Probe));
            Assert.Equal(1, context.DiagnosticsForTesting.GeneratedImages);
            Assert.Equal(0, labelsStarted);
            Assert.Single(events.Values, item => item.Kind == (fault ? R0InternalEventKind.DrawFault : R0InternalEventKind.SkiaDrawAborted));
            Assert.DoesNotContain(events.Values, item => item.Kind == R0InternalEventKind.SkiaDrawCompleted);
            Assert.Empty(events.Errors);
            // TryAcquireFrame consumes a presentation attempt; request a new
            // camera frame instead of pretending the consumed one is reissued.
            var original = At(128);
            var quarterPixel = 2 * WebMercator.WorldExtentMeters / (16384 * 512.0) / 4;
            fixture.Session.SetViewport(new ViewportSnapshot(new CameraState(
                new WorldXY(original.Camera.CenterWorld.X + quarterPixel, original.Camera.CenterWorld.Y),
                14, 0, Insets.Zero), original.Metrics));
            await fixture.Ready();
            using var fresh = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
            using var nextGeometry = SkiaRenderSurface.CreateOwned(fresh.Viewport.Metrics);
            using var nextLabels = SkiaRenderSurface.CreateOwned(fresh.Viewport.Metrics);
            nextGeometry.Canvas.Clear(SKColors.White);
            nextLabels.Canvas.Clear(SKColors.Transparent);
            fresh.RenderSeparated(nextGeometry, nextLabels);
            Assert.Equal(2, context.DiagnosticsForTesting.GeneratedImages);
            Assert.Equal(1, labelsStarted);
            using var image = nextGeometry.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(136, 40));
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = prior; }
    }

    private sealed class RetainedRenderEventQueue : IR0InternalEventQueue
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<R0InternalEvent> Values = new();
        internal readonly System.Collections.Concurrent.ConcurrentQueue<Exception> Errors = new();
        public bool TryWrite(in R0InternalEvent value) { Values.Enqueue(value); return true; }
        public void RecordProducerFailure(Exception exception) => Errors.Enqueue(exception);
        public void RecordRequestCorrelationLoss(long count) => Errors.Enqueue(new InvalidOperationException($"Correlation loss: {count}"));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalRenderAdmitsFractionalOriginAndOddViewportWithoutRegeneratingTiles(bool oddViewport)
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        var original = At(128);
        // Establish the window size before the first raster. A resize is not
        // a same-coverage pan and is deliberately outside this reuse contract.
        if (oddViewport)
        {
            session.SetViewport(new ViewportSnapshot(original.Camera,
                new ViewportMetrics(new SizeD(769, 256), 1)));
            await fixture.Ready();
        }
        using var initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        using (var surface = SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics))
        {
            surface.Canvas.Clear(SKColors.White);
            initial.Render(surface);
        }
        Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
        var metersPerPixel = 2 * WebMercator.WorldExtentMeters / (16384 * 512.0);
        var admitted = context.PathCountsForTesting.Admitted;
        foreach (var delta in new[] { .25, .5, .75, -.25, -.5, -.75, 0 })
        {
            session.SetViewport(new ViewportSnapshot(
                new CameraState(new WorldXY(original.Camera.CenterWorld.X + delta * metersPerPixel,
                    original.Camera.CenterWorld.Y), 14, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(oddViewport ? 769 : 768, 256), 1)));
            await fixture.Ready();
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(frame.IsComplete);
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            surface.Canvas.Clear(SKColors.White);
            frame.Render(surface);
            Assert.Equal(++admitted, context.PathCountsForTesting.Admitted);
            Assert.Equal(0, context.PathCountsForTesting.Fallback);
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            // These samples are well inside the independent known marker/background,
            // not sampled from the direct renderer or a fractional outline.
            Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(136, 40));
            Assert.Equal(SKColors.White, pixels.GetPixel(136, 0));
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalRenderRejectsHoleClipOrColorSpaceBeforeRetiringExistingImages(bool colorSpace)
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 4L * 1024 * 1024);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(initial, fixture.Context, 128, [A, B]);
        fixture.ReleaseC.TrySetResult();
        session.SetViewport(At(640));
        await fixture.Ready();
        using var final = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        var retirementEntries = 0;
        context.BeforeRetirementForTesting = () => retirementEntries++;
        using var linear = SKColorSpace.CreateSrgbLinear();
        using var surface = colorSpace
            ? SkiaRenderSurface.TryCreateOwnedRaster(768, 256, linear)!
            : SkiaRenderSurface.CreateOwned(final.Viewport.Metrics);
        Assert.NotNull(surface);
        surface.Canvas.Clear(SKColors.White);
        var previous = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
        var legacy = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = legacy.Add;
        try
        {
            if (colorSpace)
            {
                using var pixels = surface.OwnedSurface!.PeekPixels();
                Assert.NotNull(pixels.Info.ColorSpace);
                final.Render(surface);
                Assert.NotEmpty(legacy);
            }
            else
            {
                surface.Canvas.ClipRect(new SKRect(100, 40, 200, 100), SKClipOperation.Difference);
                Assert.False(surface.Canvas.IsClipRect);
                Assert.Equal(new SKRectI(0, 0, 768, 256), surface.Canvas.DeviceClipBounds);
                var error = Assert.Throws<InvalidOperationException>(() => final.Render(surface));
                Assert.Equal("A borrowed canvas must start with a rectangular clip.", error.Message);
            }
            Assert.Equal(0, retirementEntries);
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
        }
        finally { MultiSourceMapFrame.GeometryRasterPathObserverForTesting = previous; }
        CheckNormalPixels(initial, fixture.Context, 128, [A, B]);
        Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("borrowed", "BorrowedSurface")]
    [InlineData("matrix", "Matrix")]
    [InlineData("clip", "ClipBounds")]
    [InlineData("backing", "BackingSize")]
    public async Task NormalRetainedRenderRejectsIncompatibleOwnedOrBorrowedTarget(string mismatch, string reason)
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 4L * 1024 * 1024);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(initial, fixture.Context, 128, [A, B]);
        using var scene = Assert.IsType<SkiaTileImageScene>(context.TryAcquireCompleteScene(initial));
        var cached = context.DiagnosticsForTesting;
        Assert.True(cached.GeneratedImages > 0 && cached.RetainedBytes > 0);
        var protection = context.SceneProtectionForTesting;
        fixture.ReleaseC.TrySetResult();
        session.SetViewport(At(640));
        await fixture.Ready();
        using var final = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        var metrics = final.Viewport.Metrics;
        var physical = metrics.PhysicalSize;
        using var surface = SkiaRenderSurface.CreateOwned(mismatch == "backing"
            ? new ViewportMetrics(new SizeD(metrics.LogicalSize.Width + 32, metrics.LogicalSize.Height), metrics.DeviceScale)
            : metrics);
        surface.Canvas.Clear(SKColors.White);
        if (mismatch == "matrix") surface.Canvas.Translate(1, 0);
        if (mismatch == "clip") surface.Canvas.ClipRect(new SKRect(0, 0, (float)physical.Width - 1, (float)physical.Height));
        if (mismatch == "backing")
        {
            surface.Canvas.ClipRect(new SKRect(0, 0, (float)physical.Width, (float)physical.Height));
            Assert.NotEqual(physical, surface.BackingSize);
            Assert.True(surface.Canvas.IsClipRect);
            Assert.Equal(new SKRectI(0, 0, (int)physical.Width, (int)physical.Height), surface.Canvas.DeviceClipBounds);
        }
        using var borrowed = mismatch == "borrowed"
            ? SkiaRenderSurface.Borrow(surface.Canvas, surface.BackingSize, new PhysicalPoint(0, 0))
            : null;
        var counts = context.PathCountsForTesting;
        var retirements = 0;
        context.BeforeRetirementForTesting = () => retirements++;
        try
        {
            var error = Record.Exception(() => final.Render(borrowed ?? surface));
            // Read admission counters first: a downstream exception alone must
            // not stand in for rejection at the retained boundary.
            Assert.Equal((counts.Admitted, counts.Fallback + 1), context.PathCountsForTesting);
            Assert.Contains($"lastRejection={reason};", context.AdmissionDiagnosticForTesting);
            Assert.Equal(0, retirements);
            Assert.Equal(cached, context.DiagnosticsForTesting);
            Assert.Equal(protection, context.SceneProtectionForTesting);
            if (mismatch == "borrowed")
            {
                Assert.Null(error);
                using var actual = surface.OwnedSurface!.Snapshot();
                using var bitmap = SKBitmap.FromImage(actual);
                Assert.Contains(bitmap.Pixels, color => color != SKColors.White);
            }
            else
            {
                Assert.Equal(mismatch == "matrix" ? "A borrowed canvas must start with an identity matrix."
                    : "A borrowed canvas clip must cover the complete backing surface.",
                    Assert.IsType<InvalidOperationException>(error).Message);
            }
            using var old = SkiaRenderSurface.CreateOwned(initial.Viewport.Metrics);
            old.Canvas.Clear(SKColors.White);
            scene.Draw(old.Canvas, initial.Viewport);
            using var image = old.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(new SKColor(127, 63, 191, 255), pixels.GetPixel(136, 40));
        }
        finally { context.BeforeRetirementForTesting = null; }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NormalRenderConcurrentSessionDisposeWaitsForDrawAndDrainsImages()
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var contended = new ManualResetEventSlim();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        Exception? drawError = null;
        Task? disposal = null;
        context.ContentionForTesting = contended.Set;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage != "BeginFrame") return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("normal render disposal");
        };
        var draw = new Thread(() =>
        {
            try { CheckNormalPixels(frame, fixture.Context, 128, [A, B]); }
            catch (Exception error) { drawError = error; }
        });
        draw.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            disposal = Task.Run(async () => await session.DisposeAsync());
            Assert.True(contended.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(disposal.IsCompleted); // A real failed TryEnter proves disposal reached the context.
        }
        finally
        {
            release.Set();
            Assert.True(draw.Join(TimeSpan.FromSeconds(10)));
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            if (disposal is not null) await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Null(drawError);
        Assert.Equal(0, context.DiagnosticsForTesting.RetainedBytes);
        Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
        Assert.Equal(0, session.BranchCount);
        CheckNormalPixels(frame, fixture.Context, 128, [A, B], grouped: false);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NormalRenderAdmittedFaultDoesNotFallBackAndNextDrawRecovers()
    {
        await using var fixture = await Fixture.Create(retained: true);
        using var frame = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        var previousStage = MultiSourceMapFrame.RenderStageObserverForTesting;
        var previousPath = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
        var legacy = new List<string>();
        var injected = new InvalidOperationException("admitted draw fault");
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = legacy.Add;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "DrawLabels") throw injected; // Geometry already drawn; fallback would draw it twice.
        };
        try
        {
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() =>
                CheckNormalPixels(frame, fixture.Context, 128, [A, B])));
            Assert.Empty(legacy);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previousStage;
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = previousPath;
        }
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        Assert.Equal((2, 2L * 1024 * 1024), fixture.Session.TileLayerContextForTesting!.DiagnosticsForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NormalRenderOptInReusesSessionImagesAndOldFrameFallsBackAfterSessionEnds()
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 4L * 1024 * 1024);
        var session = fixture.Session;
        var context = Assert.IsType<TileLayerPresentationContext>(session.TileLayerContextForTesting);
        using var initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(initial, fixture.Context, 128, [A, B]);
        Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
        fixture.ReleaseC.TrySetResult();
        session.SetViewport(At(640));
        await fixture.Ready();
        using var final = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(final, fixture.Context, 640, [B, C]);
        Assert.Equal((3, 3L * 1024 * 1024), context.DiagnosticsForTesting);
        initial.Dispose();
        CheckNormalPixels(final, fixture.Context, 640, [B, C]);
        Assert.Equal((3, 2L * 1024 * 1024), context.DiagnosticsForTesting);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((3, 0L), context.DiagnosticsForTesting);
        Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
        CheckNormalPixels(final, fixture.Context, 640, [B, C], grouped: false);
        Assert.Equal((3, 0L), context.DiagnosticsForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("default")]
    [InlineData("budget")]
    [InlineData("borrowed")]
    [InlineData("matrix")]
    [InlineData("clip")]
    [InlineData("raster-bound")]
    [InlineData("image-budget")]
    [InlineData("multiple")]
    public async Task NormalRenderUnsupportedConditionsDoNotTouchTileImages(string condition)
    {
        await using var fixture = await Fixture.Create(multiple: condition == "multiple",
            retained: condition != "default", budget: condition == "budget" ? 0 : condition == "image-budget" ? 3L * 1024 * 1024 : 4L * 1024 * 1024);
        var session = fixture.Session;
        if (condition is "raster-bound" or "image-budget")
        {
            var old = At(128);
            session.SetViewport(new ViewportSnapshot(new CameraState(old.Camera.CenterWorld,
                14, 0, Insets.Zero),
                new ViewportMetrics(old.Metrics.LogicalSize,
                    condition == "image-budget" ? 2 : 8)));
            await fixture.Ready();
        }
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        var previous = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
        var legacyPaths = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = legacyPaths.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            surface.Canvas.Clear(SKColors.White);
            if (condition == "matrix") surface.Canvas.Translate(1, 0);
            if (condition == "clip") surface.Canvas.ClipRect(new SKRect(0, 0, 400, 200));
            if (condition == "borrowed")
            {
                using var borrowed = SkiaRenderSurface.Borrow(surface.Canvas, surface.BackingSize, new PhysicalPoint(0, 0));
                frame.Render(borrowed);
            }
            else if (condition is "matrix" or "clip")
            {
                // Existing BeginFrame rejects this surface before reaching geometry in either mode.
                var error = Assert.Throws<InvalidOperationException>(() => frame.Render(surface));
                Assert.Equal(condition == "matrix" ? "A borrowed canvas must start with an identity matrix."
                    : "A borrowed canvas clip must cover the complete backing surface.", error.Message);
            }
            else frame.Render(surface);
            if (condition is not ("matrix" or "clip")) Assert.NotEmpty(legacyPaths);
            if (condition == "default") Assert.Null(session.TileLayerContextForTesting);
            else Assert.Equal((0, 0L), session.TileLayerContextForTesting!.DiagnosticsForTesting);
            if (condition is not ("default" or "multiple"))
            {
                var reason = condition switch
                {
                    "budget" => "Budget", "borrowed" => "BorrowedSurface", "matrix" => "Matrix",
                    "clip" => "ClipBounds", "raster-bound" => "RasterLayout", "image-budget" => "Budget",
                    _ => throw new InvalidOperationException(condition)
                };
                var diagnostic = session.TileLayerContextForTesting!.AdmissionDiagnosticForTesting;
                Assert.Contains($"lastRejection={reason};", diagnostic);
                Assert.Contains("admitted=0 fallback=1", diagnostic);
            }
        }
        finally { MultiSourceMapFrame.GeometryRasterPathObserverForTesting = previous; }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalRenderSessionDisposeReentryRejectsBeforeStateChangeAndRecovers(bool propagate)
    {
        await using var fixture = await Fixture.Create(retained: true);
        var session = fixture.Session;
        var context = session.TileLayerContextForTesting!;
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        var generation = session.Generation;
        var branch = Assert.Single(session.BranchesForTesting);
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        InvalidOperationException? rejection = null;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage != "BeginFrame") return;
            rejection = Assert.Throws<InvalidOperationException>(() => session.DisposeAsync());
            Assert.True(session.IsRunningForTesting);
            Assert.Equal(generation, session.Generation);
            Assert.Same(branch, Assert.Single(session.BranchesForTesting));
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
            if (propagate) throw rejection;
        };
        try
        {
            if (propagate)
            {
                var failure = Assert.Throws<InvalidOperationException>(() => CheckNormalPixels(frame, fixture.Context, 128, [A, B]));
                Assert.Same(rejection, failure);
            }
            else CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
        Assert.NotNull(rejection);
        CheckNormalPixels(frame, fixture.Context, 128, [A, B]);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(session.IsRunningForTesting);
        Assert.Equal(0, session.BranchCount);
        Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
        Assert.Equal(0, context.DiagnosticsForTesting.RetainedBytes);
        CheckNormalPixels(frame, fixture.Context, 128, [A, B], grouped: false);
    }

    private static void CheckNormalPixels(MultiSourceMapFrame frame, Style.StyleDocumentContext style, int left, TileId[] tiles,
        bool grouped = true)
    {
        using var actual = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        actual.Canvas.Clear(SKColors.White);
        frame.Render(actual);
        var renderer = new SkiaTileRenderer();
        using var expected = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        expected.Canvas.Clear(SKColors.White);
        using var p0 = renderer.PrepareTile("s", tiles[0], Geometry(), style.Style, default);
        using var p1 = renderer.PrepareTile("s", tiles[1], Geometry(), style.Style, default);
        if (grouped)
        {
            DrawTileGroupReference(expected.Canvas, renderer, p0, new(tiles[0],0), frame.Viewport);
            DrawTileGroupReference(expected.Canvas, renderer, p1, new(tiles[1],0), frame.Viewport);
        }
        else using (var render = renderer.BeginFrame(expected, At(left)))
            foreach (var layer in new[] { 0, 1 })
            {
                renderer.DrawTileLayerSlice(render, p0, new(tiles[0], 0), layer);
                renderer.DrawTileLayerSlice(render, p1, new(tiles[1], 0), layer);
            }
        using var ai = actual.OwnedSurface!.Snapshot(); using var ei = expected.OwnedSurface!.Snapshot();
        using var ap = SKBitmap.FromImage(ai); using var ep = SKBitmap.FromImage(ei);
        Assert.Equal(ep.Pixels, ap.Pixels);
        // Group uses one transparent RGBA intermediate; direct-on-white fallback retains its own oracle.
        var expectedColor = grouped ? new SKColor(127, 63, 191, 255) : new SKColor(127, 64, 192, 255);
        AssertColorWithinRgbRounding(expectedColor, ap.GetPixel(136, 40));
        Assert.Equal(SKColors.White, ap.GetPixel(136, 0));
    }

    private static void AssertColorWithinRgbRounding(SKColor expected, SKColor actual)
    {
        Assert.InRange((int)actual.Red, expected.Red - 1, expected.Red + 1);
        Assert.InRange((int)actual.Green, expected.Green - 1, expected.Green + 1);
        Assert.InRange((int)actual.Blue, expected.Blue - 1, expected.Blue + 1);
        Assert.Equal(expected.Alpha, actual.Alpha);
    }

    private static void DrawTileGroupReference(SKCanvas target, SkiaTileRenderer renderer,
        SkiaPreparedTile prepared, TilePlacement placement, ViewportSnapshot viewport)
    {
        using var raster = SKSurface.Create(new SKImageInfo(512,512,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        raster.Canvas.Clear(SKColors.Transparent);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(placement,512));
        var tileView = new ViewportSnapshot(new CameraState(center,placement.Tile.Z,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        using(var surface = SkiaRenderSurface.Borrow(raster.Canvas,new SizeD(512,512),new PhysicalPoint(0,0)))
        using(var render = renderer.BeginFrame(surface,tileView))
            foreach(var layer in new[]{0,1}) renderer.DrawTileLayerSlice(render,prepared,placement,layer);
        using var image = raster.Snapshot();
        var origin = new ScreenProjector(viewport).Project(new RenderInputPoint.World(
            TileGrid.TileLocalToWorld(new TileLocalPoint(0,0),new TileGeometryContext(placement,512))));
        target.DrawImage(image,(float)origin.X,(float)origin.Y);
    }
}
