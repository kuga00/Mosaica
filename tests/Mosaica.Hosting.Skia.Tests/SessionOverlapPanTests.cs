using System.Collections.Concurrent;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed partial class SessionOverlapPanTests
{
    private static readonly TileId A = new(14, 8192, 8192), B = new(14, 8193, 8192), C = new(14, 8194, 8192);

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("off")]
    [InlineData("multi")]
    public async Task SymbolPanOutsideOptInSingleSourceConditionsStillRecreates(string condition)
    {
        await using var fixture = await Fixture.Create(retained: condition != "off", multiple: condition == "multi",
            visibleText: true, pointPayload: true);
        var runtime = fixture.Session.RuntimeForTesting;
        var branches = fixture.Session.BranchesForTesting.ToArray();
        var requested = At(192);
        fixture.Session.SetViewport(requested);
        Assert.NotSame(runtime, fixture.Session.RuntimeForTesting);
        Assert.All(fixture.Session.BranchesForTesting, branch => Assert.DoesNotContain(branch, branches));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task VisibleTextReversePreservesTilesAndReplansCurrentLabels(bool visibleText, bool holdInitial)
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 16L * 1024 * 1024,
            residency: true, visibleText: visibleText, pointPayload: true);
        var session = fixture.Session;
        using var changed = new SemaphoreSlim(0);
        session.FrameInvalidated += (_, _) => changed.Release();
        SourceTileBranch? originalBranch = null;
        object? originalCoordinator = null;
        SkiaPreparedTile? originalRaw = null;
        MultiSourceMapFrame? saved = null;
        object? priorPlan = null;
        var stage = 0;
        try
        {
        foreach (var left in new[] { 128, 640, 128 })
        {
            fixture.ReleaseC.TrySetResult();
            session.SetViewport(At(left));
            await fixture.Ready();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            MultiSourceMapFrame? ready = null;
            while (ready is null)
            {
                var candidate = session.TryAcquireFrame();
                if (candidate is not null)
                {
                    if (candidate.IsComplete && candidate.Viewport == At(left)
                        && (!visibleText || candidate.LabelPlanForTesting.Placements.Count > 0)) ready = candidate;
                    else candidate.Dispose();
                }
                if (ready is null) await changed.WaitAsync(timeout.Token);
            }
            var frame = ready;
            try
            {
            var branch = Assert.Single(session.BranchesForTesting);
            originalBranch ??= branch; originalCoordinator ??= branch.Coordinator;
            var item = frame.Items.First(item => item.Placement.Tile == (left == 128 ? A : B));
            using var pin = item.Lease.AcquireDrawPin();
            if (left == 128 && originalRaw is not null) Assert.Same(originalRaw, pin.Raw);
            originalRaw ??= pin.Raw;
            Assert.Same(originalBranch, branch);
            Assert.Same(originalCoordinator, branch.Coordinator);
            if (priorPlan is not null) Assert.NotSame(priorPlan, frame.LabelPlanForTesting);
            priorPlan = frame.LabelPlanForTesting;
            using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
            frame.RenderSeparated(geometry, labels);
            using var labelImage = labels.OwnedSurface!.Snapshot();
            using var labelPixels = SKBitmap.FromImage(labelImage);
            Assert.Equal(visibleText, labelPixels.Pixels.Any(pixel => pixel.Alpha > 0));
            using var geometryImage = geometry.OwnedSurface!.Snapshot();
            using var geometryPixels = SKBitmap.FromImage(geometryImage);
            Assert.Equal(new SKColor(85, 0, 170, 192), geometryPixels.GetPixel(136, 40));
            Assert.Equal(1, fixture.Fetches[A]);
            Assert.Equal(stage == 0 ? 2 : 3, fixture.Decodes);
            Assert.Equal(stage == 0 ? 2 : 3, session.TileLayerContextForTesting!.DiagnosticsForTesting.GeneratedImages);
            if (visibleText)
            {
                Assert.Equal(2, frame.LabelPlanForTesting.Placements.Count);
                // Point anchors are local(272,176), viewport top=128.
                Assert.Contains(frame.LabelPlanForTesting.Placements, placement =>
                    Math.Abs(placement.ScreenPosition.X - (512 + 272 - left)) < 1e-6);
                if (saved is not null)
                {
                    Assert.Equal(At(128), saved.Viewport);
                    Assert.Contains(saved.LabelPlanForTesting.Placements, placement =>
                        Math.Abs(placement.ScreenPosition.X - 656) < 1e-6);
                }
                var expectedX = 512 + 272 - left;
                Assert.Contains(Enumerable.Range(Math.Max(0, expectedX - 24), 48)
                    .SelectMany(x => Enumerable.Range(24, 48).Select(y => labelPixels.GetPixel(x, y))), color => color.Alpha > 0);
            }
            if (stage == 0 && holdInitial) saved = frame;
            stage++;
            }
            finally { if (!ReferenceEquals(saved, frame)) frame.Dispose(); }
        }
        }
        finally { saved?.Dispose(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewlyRequestedReverseFrameReusesResidentImages(bool residency, bool holdInitial)
    {
        await using var fixture = await Fixture.Create(retained: true, budget: 16L * 1024 * 1024,
            residency: residency, varyingPayload: true);
        var session = fixture.Session;
        const long imageBytes = 1024 * 1024;
        MultiSourceMapFrame? initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        try
        {
            var first = Capture(initial);
            Draw(initial, 128, (A, 128), (B, 256));
            var context = session.TileLayerContextForTesting!;
            Assert.Equal((2, 2L * 1024 * 1024), context.DiagnosticsForTesting);
            var oldImages = ResidentImages(context);
            Assert.Equal(2, oldImages.Length);
            Assert.Equal(1, fixture.Fetches[A]);
            Assert.Equal(2, fixture.Decodes);
            if (!holdInitial) { initial.Dispose(); initial = null; }
            fixture.ReleaseC.TrySetResult();
            session.SetViewport(At(640));
            await fixture.Ready();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            if (!residency && !holdInitial) await WaitForPreparedRelease(first.Raw, A);
            SkiaPreparedTile middleRaw;
            SKImage middleImage;
            using (var middle = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()))
            {
                Assert.True(middle.IsComplete);
                middleRaw = Capture(middle, C).Raw;
                Draw(middle, 640, (B, 256), (C, 320));
                Assert.Equal((3, (!residency && !holdInitial ? 2L : 3L) * 1024 * 1024), context.DiagnosticsForTesting);
                Assert.Equal(3, fixture.Decodes);
                middleImage = Assert.Single(ResidentImages(context).Except(oldImages));
                Assert.NotEqual(IntPtr.Zero, middleImage.Handle);
            }
            Assert.Equal(!residency && !holdInitial, oldImages.Any(image => image.Handle == IntPtr.Zero));
            session.SetViewport(At(128));
            await fixture.Ready();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            using var returned = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(returned.IsComplete);
            Assert.Equal(At(128), returned.Viewport);
            Assert.NotSame(initial, returned);
            var last = Capture(returned);
            var hit = residency;
            Assert.Equal(hit ? 1 : 2, fixture.Fetches[A]);
            Assert.Equal(hit ? 3 : 4, fixture.Decodes);
            Assert.Equal(hit, first.Key == last.Key);
            Assert.Equal(hit, ReferenceEquals(first.Raw, last.Raw));
            // Images of already-disposed prepared tiles were removed in the middle selection.
            Assert.Equal(!residency && !holdInitial, oldImages.Any(image => image.Handle == IntPtr.Zero));
            Draw(returned, 128, (A, hit ? 128 : 192), (B, 256));
            var retained = hit ? 3L : !residency && !holdInitial ? 2L : residency && holdInitial ? 4L : 3L;
            var generated = hit ? 3 : 4;
            Assert.Equal(generated, context.DiagnosticsForTesting.GeneratedImages);
            // Before deferred release, only the displaced C image may still add one image.
            Assert.InRange(context.DiagnosticsForTesting.RetainedBytes, retained * imageBytes,
                (retained + (residency ? 0 : 1)) * imageBytes);
            Assert.Equal(!hit && !holdInitial, oldImages.Any(image => image.Handle == IntPtr.Zero));
            if (!residency)
            {
                await WaitForPreparedRelease(middleRaw, C);
                Draw(returned, 128, (A, 192), (B, 256));
                Assert.Equal(IntPtr.Zero, middleImage.Handle);
            }
            else Assert.NotEqual(IntPtr.Zero, middleImage.Handle);
            Assert.Equal((generated, retained * imageBytes), context.DiagnosticsForTesting);

            if (!residency && holdInitial)
            {
                Assert.False(first.Raw.IsDisposed);
                initial!.Dispose();
                initial = null;
                await WaitForPreparedRelease(first.Raw, A);
                Draw(returned, 128, (A, 192), (B, 256));
                Assert.Single(oldImages, image => image.Handle == IntPtr.Zero);
                Assert.Equal((generated, 2 * imageBytes), context.DiagnosticsForTesting);
            }
            Assert.True(context.PathCountsForTesting.Admitted >= 3);
            Assert.Equal(0, context.PathCountsForTesting.Fallback);
        }
        finally { initial?.Dispose(); }

        static async Task WaitForPreparedRelease(SkiaPreparedTile raw, TileId tile)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!raw.IsDisposed)
            {
                try { await Task.Delay(10, timeout.Token); }
                catch (OperationCanceledException) { throw new TimeoutException($"Prepared tile {tile} was not released before the next selection."); }
            }
        }

        static (PreparedTileKey Key, SkiaPreparedTile Raw) Capture(MultiSourceMapFrame frame, TileId? tile = null)
        {
            var item = frame.Items.Single(item => item.Placement.Tile == (tile ?? A) && item.DocumentLayerIndex == 0);
            using var pin = item.Lease.AcquireDrawPin();
            return (pin.Raw.Key, pin.Raw);
        }
        static SKImage[] ResidentImages(TileLayerPresentationContext context)
        {
            // Read existing images only; do not acquire old leases or generate images to observe retention.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var owner = typeof(TileLayerPresentationContext).GetField("_images", flags)!.GetValue(context)!;
            var images = (System.Collections.IDictionary)owner.GetType().GetField("_images", flags)!.GetValue(owner)!;
            return images.Values.Cast<SharedTileImage>().Select(image => image.Image).ToArray();
        }
        static void Draw(MultiSourceMapFrame frame, int left, params (TileId Tile, int Marker)[] markers)
        {
            using var geometry = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            using var labels = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            geometry.Canvas.Clear(SKColors.Transparent);
            labels.Canvas.Clear(SKColors.Transparent);
            frame.RenderSeparated(geometry, labels);
            using var image = geometry.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            // Same transparent RGBA oracle as the existing separated-frame fixture:
            // red128 then blue128 -> premul(64,0,128,192), SKColor(85,0,170,192).
            foreach (var (tile, marker) in markers)
            {
                var origin = (tile.X - A.X) * 512 - left;
                Assert.Equal(new SKColor(85, 0, 170, 192), pixels.GetPixel(origin + marker + 8, 40));
                Assert.Equal(0, pixels.GetPixel(origin + marker + 8, 0).Alpha);
                // The two A payloads have disjoint known marker regions.
                if (tile == A) Assert.Equal(0, pixels.GetPixel(origin + (marker == 128 ? 192 : 128) + 8, 40).Alpha);
            }
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(6, true)]
    public async Task WorkingSetRetiresOnlyUnusedImagesWithinFourImageBudget(int capacity, bool keepOffscreen)
    {
        await using var fixture = await Fixture.Create();
        using var initial = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        fixture.ReleaseC.TrySetResult();
        fixture.Session.SetViewport(At(640));
        await fixture.Ready();
        using var final = Assert.IsType<MultiSourceMapFrame>(fixture.Session.TryAcquireFrame());
        Assert.True(initial.IsComplete);
        Assert.True(final.IsComplete);
        VerifyWorkingSet(initial, final, fixture.Context, capacity, keepOffscreen);
    }

    private static void VerifyWorkingSet(MultiSourceMapFrame initial, MultiSourceMapFrame final,
        StyleDocumentContext context, int capacity, bool keepOffscreen)
    {
        const long bytes = 512L * 512 * 4;
        var renderer = new SkiaTileRenderer();
        var info = new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType, maxRetainedPixelBytes: capacity * bytes);
        var keepsA = keepOffscreen && capacity == 6;
        SKImage[]? oldA = null, sharedB = null, oldC = null;
        foreach (var (frame, tiles, left, expectedGenerated) in new[]
            { (initial, new[] { A, B }, 128, 4), (final, new[] { B, C }, 640, 6), (initial, new[] { A, B }, 128, keepsA ? 6 : 8) })
        {
            var items = frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
            if (keepOffscreen) owner.PrepareBoundedWorkingSet(items, retainOffscreen: true);
            else owner.RetainOnly(items);
            var first = ReferenceEquals(frame, initial) && oldA is null;
            // New C images have not been generated: its two current slots are reserved already.
            if (ReferenceEquals(frame, final)) Assert.Equal(4, owner.GeneratedImageCount);
            Assert.Equal(first ? 0 : keepsA ? (oldC is null ? 4 : 6) * bytes : 2 * bytes, owner.RetainedPixelBytes);
            if (!first && !keepsA && oldC is null) Assert.All(oldA!, image => Assert.Equal(IntPtr.Zero, image.Handle));
            if (!first && !keepsA && oldC is not null) Assert.All(oldC, image => Assert.Equal(IntPtr.Zero, image.Handle));
            using var actual = SKSurface.Create(info);
            actual.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(actual.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
                frame.RenderWithRetainedTilesForTesting(surface, owner, bounded: keepOffscreen);
            Assert.Equal(expectedGenerated, owner.GeneratedImageCount);
            Assert.Equal(keepsA && !first ? 6 * bytes : 4 * bytes, owner.RetainedPixelBytes);
            SKImage[] Images(TileId tile) => new[] { 0, 1 }.Select(layer =>
            {
                var item = frame.Items.Single(item => item.Placement.Tile == tile && item.DocumentLayerIndex == layer);
                return owner.GetOrCreate(item.Lease, item.Placement, layer);
            }).ToArray();
            var bImages = Images(B);
            if (sharedB is null) sharedB = bImages;
            else for (var layer = 0; layer < 2; layer++)
            {
                Assert.Same(sharedB[layer], bImages[layer]);
                Assert.NotEqual(IntPtr.Zero, bImages[layer].Handle);
            }
            if (first) oldA = Images(A);
            if (ReferenceEquals(frame, final)) oldC = Images(C);
            if (keepsA && !first && ReferenceEquals(frame, initial))
                for (var layer = 0; layer < 2; layer++) Assert.Same(oldA![layer], Images(A)[layer]);
            using var p0 = renderer.PrepareTile("s", tiles[0], Geometry(), context.Style, default);
            using var p1 = renderer.PrepareTile("s", tiles[1], Geometry(), context.Style, default);
            using var direct = SKSurface.Create(info);
            direct.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            using (var render = renderer.BeginFrame(surface, At(left)))
                foreach (var layer in new[] { 0, 1 })
                {
                    renderer.DrawTileLayerSlice(render, p0, new(tiles[0], 0), layer);
                    renderer.DrawTileLayerSlice(render, p1, new(tiles[1], 0), layer);
                }
            using var ai = actual.Snapshot(); using var di = direct.Snapshot();
            using var ap = SKBitmap.FromImage(ai); using var dp = SKBitmap.FromImage(di);
            Assert.Equal(dp.Pixels, ap.Pixels);
            Assert.Equal(new SKColor(127, 63, 191, 255), ap.GetPixel(136, 40));
            Assert.Equal(SKColors.White, ap.GetPixel(136, 0));
        }
        owner.RetainOnly([]);
        Assert.Equal(0, owner.RetainedPixelBytes);
        Assert.All(sharedB!, image => Assert.Equal(IntPtr.Zero, image.Handle));
        Assert.All(oldA!, image => Assert.Equal(IntPtr.Zero, image.Handle));
        Assert.All(oldC!, image => Assert.Equal(IntPtr.Zero, image.Handle));
        Assert.All(initial.Items.Concat(final.Items), item =>
        {
            Assert.False(item.Lease.IsDisposed);
            using var pin = item.Lease.AcquireDrawPin();
            pin.Raw.ThrowIfDisposed();
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingPanKeepsCAndOnlyLatestMonitorPublishesItsCompletion(bool sameCoverage)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var oldMonitorEntered = new ManualResetEventSlim();
        using var releaseOldMonitor = new ManualResetEventSlim();
        using var releasePan = new ManualResetEventSlim();
        MultiSourceMapFrame? latest = null;
        var initialGeneration = session.Generation;
        var transitions = sameCoverage ? 34 : 2;
        var finalGeneration = initialGeneration + transitions;
        var oldTracked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new ConcurrentQueue<long>();
        var pan = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = 0;
        session.BeforeBranchMonitorAdmissionForTesting = generation =>
        {
            if (sameCoverage) return; // Shared snapshot has one task, not a superseded middle task.
            if (generation != initialGeneration + 1) return;
            oldMonitorEntered.Set();
            if (!releaseOldMonitor.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("middle monitor");
        };
        session.AfterBranchMonitorTrackingForTesting = generation =>
        {
            if (generation == (sameCoverage ? finalGeneration : initialGeneration + 1)) oldTracked.TrySetResult();
        };
        session.FrameInvalidated += (_, args) =>
        {
            notifications.Enqueue(args.Generation);
            if (args.Generation != finalGeneration) return;
            if (Interlocked.Increment(ref deliveries) == 1)
            {
                pan.TrySetResult(args.Sequence);
                if (!releasePan.Wait(TimeSpan.FromSeconds(10)))
                    completion.TrySetException(new TimeoutException("final pan event"));
            }
            else completion.TrySetResult(args.Sequence);
        };
        try
        {
            var branch = Assert.Single(session.BranchesForTesting);
            var runtime = session.RuntimeForTesting;
            var preparer = session.PreparerForTesting;
            var pass = session.LabelPassForTesting;
            var revision = session.SubmissionRevision;
            session.SetViewport(At(640));
            var middle = branch.CurrentSubmission;
            Assert.Equal(new[] { new TilePlacement(B, 0), new TilePlacement(C, 0) }, middle.Targets);
            var cToken = await fixture.CToken.Task.WaitAsync(timeout.Token);
            var oldWait = middle.Handle!.WaitForOutcomeAsync(C, timeout.Token).AsTask();
            Assert.False(oldWait.IsCompleted);
            if (sameCoverage)
                for (var index = 0; index < 32; index++)
                {
                    session.SetViewport(At(index % 2 == 0 ? 704 : 640));
                    Assert.Same(branch, Assert.Single(session.BranchesForTesting));
                    Assert.Same(runtime, session.RuntimeForTesting);
                    Assert.Same(preparer, session.PreparerForTesting);
                    Assert.Same(pass, session.LabelPassForTesting);
                    Assert.Same(middle, branch.CurrentSubmission);
                    Assert.Same(middle.Handle, branch.CurrentSubmission.Handle);
                    Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
                    Assert.Equal(1, fixture.Fetches[C]);
                    Assert.False(cToken.IsCancellationRequested);
                    Assert.False(oldWait.IsCompleted);
                }
            var finalLeft = sameCoverage ? 704 : 1152;
            session.SetViewport(At(finalLeft));
            var current = branch.CurrentSubmission;
            Assert.Same(branch, Assert.Single(session.BranchesForTesting));
            Assert.Same(runtime, session.RuntimeForTesting);
            Assert.Same(preparer, session.PreparerForTesting);
            Assert.Same(pass, session.LabelPassForTesting);
            if (sameCoverage)
            {
                Assert.Same(middle, current);
                Assert.Same(middle.Handle, current.Handle);
            }
            else Assert.NotSame(middle.Handle, current.Handle);
            Assert.Equal(finalGeneration, session.Generation);
            Assert.Equal(revision + transitions, session.SubmissionRevision);
            var d = new TileId(14, 8195, 8192);
            var expectedTiles = sameCoverage ? new[] { B, C } : new[] { C, d };
            Assert.Equal(expectedTiles.Select(tile => new TilePlacement(tile, 0)), current.Targets);
            if (sameCoverage) Assert.False(oldWait.IsCompleted);
            else Assert.Equal(TileLoadOutcomeKind.Superseded, (await oldWait.WaitAsync(timeout.Token)).Kind);
            Assert.False(cToken.IsCancellationRequested);
            Assert.Equal(1, fixture.Fetches[C]);
            var c = current.Handle!.TryAcquire(C);
            try { Assert.False(c.Outcome.IsTerminal); Assert.Null(c.Lease); }
            finally { c.Lease?.Dispose(); }
            if (!sameCoverage) Assert.True(oldMonitorEntered.Wait(TimeSpan.FromSeconds(10)));
            if (sameCoverage) Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
            else Assert.True(session.LiveBranchMonitorCountForTesting >= 2);
            var panSequence = await pan.Task.WaitAsync(timeout.Token);
            notifications.Clear(); // The final pan handler is blocked; later deliveries must be current.
            // Only different coverage has an old snapshot/task to retire before C arrives.
            if (!sameCoverage)
            {
                releaseOldMonitor.Set();
                await oldTracked.Task.WaitAsync(timeout.Token);
            }
            fixture.ReleaseC.TrySetResult();
            if (sameCoverage)
                Assert.Equal(TileLoadOutcomeKind.Ready, (await oldWait.WaitAsync(timeout.Token)).Kind);
            await fixture.Ready();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(timeout.Token);
            if (sameCoverage)
            {
                await oldTracked.Task.WaitAsync(timeout.Token);
                Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
            }
            releasePan.Set();
            Assert.True(await completion.Task.WaitAsync(timeout.Token) > panSequence);
            Assert.All(notifications, generation => Assert.Equal(finalGeneration, generation));
            latest = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(latest.IsComplete);
            Assert.Equal(At(finalLeft), latest.Viewport);
            Assert.Equal(new[] { (expectedTiles[0], 0), (expectedTiles[1], 0), (expectedTiles[0], 1), (expectedTiles[1], 1) },
                latest.Items.Select(item => (item.Placement.Tile, item.DocumentLayerIndex)));
            var work = branch.Coordinator.CaptureWorkDiagnostics(current.Handle);
            Assert.NotNull(work);
            var allTiles = sameCoverage ? new[] { A, B, C } : new[] { A, B, C, d };
            Assert.Equal(allTiles.Length, work.FetchStartCount);
            Assert.Equal(allTiles.Length, work.DecodeStartCount);
            Assert.Equal(allTiles.Length, work.PrepareStartCount);
            Assert.Equal(allTiles.Length, fixture.Decodes);
            Assert.Equal(allTiles.Length, fixture.Fetches.Count);
            Assert.All(allTiles, tile => Assert.Equal(1, fixture.Fetches[tile]));
            VerifyLatestPixels(latest, fixture.Context, sameCoverage);
        }
        finally
        {
            releaseOldMonitor.Set(); releasePan.Set(); fixture.ReleaseC.TrySetResult(); latest?.Dispose();
        }
    }

    private static void VerifyLatestPixels(MultiSourceMapFrame frame, StyleDocumentContext context, bool sameCoverage)
    {
        var renderer = new SkiaTileRenderer();
        var info = new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        using var actual = SKSurface.Create(info);
        actual.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(actual.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
            frame.RenderWithRetainedTilesForTesting(surface, owner);
        Assert.Equal(4, owner.GeneratedImageCount);
        var d = new TileId(14, 8195, 8192);
        var first = sameCoverage ? B : C;
        var second = sameCoverage ? C : d;
        using var pc = renderer.PrepareTile("s", first, Geometry(), context.Style, default);
        using var pd = renderer.PrepareTile("s", second, Geometry(), context.Style, default);
        using var expected = SKSurface.Create(info);
        expected.Canvas.Clear(SKColors.White);
        using (var surface = SkiaRenderSurface.Borrow(expected.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
        using (var render = renderer.BeginFrame(surface, At(sameCoverage ? 704 : 1152)))
            foreach (var layer in new[] { 0, 1 })
            {
                renderer.DrawTileLayerSlice(render, pc, new(first, 0), layer);
                renderer.DrawTileLayerSlice(render, pd, new(second, 0), layer);
            }
        using var ai = actual.Snapshot(); using var ei = expected.Snapshot();
        using var ap = SKBitmap.FromImage(ai); using var ep = SKBitmap.FromImage(ei);
        Assert.Equal(ep.Pixels, ap.Pixels);
        var sampleX = sameCoverage ? 72 : 136;
        Assert.Equal(new SKColor(127, 63, 191, 255), ap.GetPixel(sampleX, 40));
        Assert.Equal(SKColors.White, ap.GetPixel(sampleX, 0));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedMonitorRetargetsAfterProgressBeforeAdmission(bool failPreflight)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var releasePan = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var middleGeneration = session.Generation + 1;
        var finalGeneration = middleGeneration + 1;
        var pan = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tracked = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        session.BeforeBranchMonitorAdmissionForTesting = generation =>
        {
            if (generation != middleGeneration) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("shared admission");
        };
        session.AfterBranchMonitorTrackingForTesting = generation =>
        {
            if (generation == finalGeneration) tracked.TrySetResult(generation);
        };
        session.FrameInvalidated += (_, args) =>
        {
            if (args.Generation != finalGeneration) return;
            if (Interlocked.Increment(ref count) == 1)
            {
                pan.TrySetResult(args.Sequence);
                if (!releasePan.Wait(TimeSpan.FromSeconds(10)))
                    completion.TrySetException(new TimeoutException("shared pan"));
            }
            else completion.TrySetResult(args.Sequence);
        };
        try
        {
            session.SetViewport(At(640));
            await fixture.CRequested.Task.WaitAsync(timeout.Token);
            var snapshot = Assert.Single(session.BranchesForTesting).CurrentSubmission;
            var monitor = session.BranchMonitoringCompletionForTesting;
            fixture.ReleaseC.TrySetResult();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            await fixture.Ready(); // All tiles ready, but the one monitor has not admitted its notification.
            if (failPreflight)
            {
                var error = new InvalidOperationException("shared preflight");
                session.SubmissionFailureForTesting = () => error;
                Assert.Same(error, Assert.Throws<InvalidOperationException>(() => session.SetViewport(At(704))));
                Assert.Equal(middleGeneration, session.Generation);
                Assert.Equal(At(640), session.ViewportForTesting);
                session.SubmissionFailureForTesting = null;
            }
            session.SetViewport(At(704));
            Assert.Same(snapshot, Assert.Single(session.BranchesForTesting).CurrentSubmission);
            Assert.False(monitor.IsCompleted);
            Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
            var panSequence = await pan.Task.WaitAsync(timeout.Token);
            release.Set();
            await monitor.WaitAsync(timeout.Token);
            Assert.Equal(finalGeneration, await tracked.Task.WaitAsync(timeout.Token));
            Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
            releasePan.Set();
            Assert.True(await completion.Task.WaitAsync(timeout.Token) > panSequence);
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(frame.IsComplete);
            Assert.Equal(At(704), frame.Viewport);
        }
        finally { release.Set(); releasePan.Set(); fixture.ReleaseC.TrySetResult(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PendingOverlapPreflightFailureKeepsMiddleRequest(bool cacheFailure, bool sameCoverage = false)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        session.SetViewport(At(640));
        await fixture.CRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var branch = Assert.Single(session.BranchesForTesting);
        var middle = branch.CurrentSubmission;
        var revision = session.SubmissionRevision;
        var generation = session.Generation;
        var error = new InvalidOperationException("pending preflight");
        if (cacheFailure) session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = _ => throw error;
        else session.SubmissionFailureForTesting = () => error;
        var finalLeft = sameCoverage ? 704 : 1152;
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => session.SetViewport(At(finalLeft))));
        Assert.Same(middle, branch.CurrentSubmission);
        Assert.Equal(At(640), session.ViewportForTesting);
        Assert.Equal(revision, session.SubmissionRevision);
        Assert.Equal(generation, session.Generation);
        if (sameCoverage) Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
        session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = null;
        session.SubmissionFailureForTesting = null;
        session.SetViewport(At(finalLeft));
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        if (sameCoverage) Assert.Same(middle, branch.CurrentSubmission);
        fixture.ReleaseC.TrySetResult();
        await fixture.Ready();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PendingOverlapStopOrDisposeDrainsAllMonitors(bool stop, bool sameCoverage = false)
    {
        var fixture = await Fixture.Create();
        try
        {
            fixture.Session.SetViewport(At(640));
            var token = await fixture.CToken.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (sameCoverage)
                for (var index = 0; index < 32; index++)
                {
                    fixture.Session.SetViewport(At(index % 2 == 0 ? 704 : 640));
                    Assert.Equal(1, fixture.Session.LiveBranchMonitorCountForTesting);
                }
            fixture.Session.SetViewport(At(sameCoverage ? 704 : 1152));
            var currentMonitor = fixture.Session.BranchMonitoringCompletionForTesting;
            if (stop) fixture.Session.Stop();
            await fixture.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(currentMonitor.IsCompletedSuccessfully);
            Assert.Equal(0, fixture.Session.LiveBranchMonitorCountForTesting);
            Assert.True(token.IsCancellationRequested);
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalNonReadyStillRecreatesBranch(bool sameCoverage)
    {
        await using var fixture = await Fixture.Create(failC: true);
        fixture.Session.SetViewport(At(640));
        var branch = Assert.Single(fixture.Session.BranchesForTesting);
        fixture.ReleaseC.TrySetResult();
        var outcome = await branch.Handle!.WaitForOutcomeAsync(C).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(outcome.IsTerminal);
        Assert.NotEqual(TileLoadOutcomeKind.Ready, outcome.Kind);
        fixture.Session.SetViewport(At(sameCoverage ? 704 : 1152));
        Assert.NotSame(branch, Assert.Single(fixture.Session.BranchesForTesting));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OverlapPanAddsOnlyCAndItsMonitorDeliversAfterThePanEvent()
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var releasePan = new ManualResetEventSlim();
        MultiSourceMapFrame? initial = null, next = null;
        try
        {
            initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            var branch = Assert.Single(session.BranchesForTesting);
            var old = branch.CurrentSubmission;
            var runtime = session.RuntimeForTesting;
            var preparer = session.PreparerForTesting;
            var pass = session.LabelPassForTesting;
            var generation = session.Generation;
            var revision = session.SubmissionRevision;
            object bRaw;
            using (var pin = initial.Items.First(item => item.Placement.Tile == B).Lease.AcquireDrawPin()) bRaw = pin.Raw;
            var first = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var eventCount = 0;
            session.FrameInvalidated += (_, args) =>
            {
                if (args.Generation != generation + 1) return;
                if (Interlocked.Increment(ref eventCount) == 1)
                {
                    first.TrySetResult(args.Sequence);
                    if (!releasePan.Wait(TimeSpan.FromSeconds(10)))
                        second.TrySetException(new TimeoutException("pan delivery barrier"));
                }
                else second.TrySetResult(args.Sequence);
            };
            session.SetViewport(At(640));
            Assert.Same(branch, Assert.Single(session.BranchesForTesting));
            Assert.Same(runtime, session.RuntimeForTesting);
            Assert.Same(preparer, session.PreparerForTesting);
            Assert.Same(pass, session.LabelPassForTesting);
            Assert.NotSame(old.Handle, branch.Handle);
            Assert.Equal(generation + 1, session.Generation);
            Assert.Equal(revision + 1, session.SubmissionRevision);
            Assert.Equal(new[] { new TilePlacement(B, 0), new TilePlacement(C, 0) }, branch.Targets);
            var acquired = branch.Handle!.TryAcquire(B);
            try
            {
                Assert.Equal(TileLoadOutcomeKind.Ready, acquired.Outcome.Kind);
                Assert.NotNull(acquired.Lease);
                using var pin = acquired.Lease.AcquireDrawPin();
                Assert.Same(bRaw, pin.Raw);
            }
            finally { acquired.Lease?.Dispose(); }
            await fixture.CRequested.Task.WaitAsync(timeout.Token);
            var panSequence = await first.Task.WaitAsync(timeout.Token);
            fixture.ReleaseC.TrySetResult();
            await fixture.Ready();
            releasePan.Set();
            Assert.True(await second.Task.WaitAsync(timeout.Token) > panSequence);
            await session.BranchMonitoringCompletionForTesting.WaitAsync(timeout.Token);
            next = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(next.IsComplete);
            Assert.Equal(At(640), next.Viewport);
            Assert.Equal(new[] { (B, 0), (C, 0), (B, 1), (C, 1) },
                next.Items.Select(item => (item.Placement.Tile, item.DocumentLayerIndex)));
            var work = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!);
            Assert.NotNull(work);
            Assert.Equal(3, work.FetchStartCount);
            Assert.Equal(3, work.DecodeStartCount);
            Assert.Equal(3, work.PrepareStartCount);
            Assert.Equal(3, fixture.Decodes);
            Assert.Equal(3, fixture.Fetches.Count);
            Assert.All(new[] { A, B, C }, tile => Assert.Equal(1, fixture.Fetches[tile]));

            // All awaits finished. Short-lived image owner stays on this thread.
            var renderer = new SkiaTileRenderer();
            var info = new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
            SKImage? previousB = null;
            foreach (var (frame, tiles, expectedCount) in new[] { (initial, new[] { A, B }, 4), (next, new[] { B, C }, 6) })
            {
                using var actual = SKSurface.Create(info);
                actual.Canvas.Clear(SKColors.White);
                using (var surface = SkiaRenderSurface.Borrow(actual.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
                    frame.RenderWithRetainedTilesForTesting(surface, owner);
                Assert.Equal(expectedCount, owner.GeneratedImageCount);
                var bItem = frame.Items.First(item => item.Placement.Tile == B && item.DocumentLayerIndex == 0);
                var bImage = owner.GetOrCreate(bItem.Lease, bItem.Placement, 0);
                if (previousB is not null) Assert.Same(previousB, bImage);
                previousB = bImage;
                using var pa = renderer.PrepareTile("s", tiles[0], Geometry(), fixture.Context.Style, default);
                using var pb = renderer.PrepareTile("s", tiles[1], Geometry(), fixture.Context.Style, default);
                using var direct = SKSurface.Create(info);
                direct.Canvas.Clear(SKColors.White);
                using (var surface = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
                using (var render = renderer.BeginFrame(surface, frame.Viewport))
                    foreach (var layer in new[] { 0, 1 })
                    {
                        renderer.DrawTileLayerSlice(render, pa, new(tiles[0], 0), layer);
                        renderer.DrawTileLayerSlice(render, pb, new(tiles[1], 0), layer);
                    }
                using var actualImage = actual.Snapshot();
                using var expectedImage = direct.Snapshot();
                using var actualPixels = SKBitmap.FromImage(actualImage);
                using var expectedPixels = SKBitmap.FromImage(expectedImage);
                Assert.Equal(expectedPixels.Pixels, actualPixels.Pixels);
                Assert.Equal(new SKColor(127, 63, 191, 255), actualPixels.GetPixel(136, 40));
                Assert.Equal(SKColors.White, actualPixels.GetPixel(136, 0));
            }
            Assert.All(initial.Items, item => Assert.False(item.Lease.IsDisposed));
        }
        finally
        {
            releasePan.Set();
            fixture.ReleaseC.TrySetResult();
            next?.Dispose();
            initial?.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlapFailureBeforeSubmitPreservesOldRequestAndRetries(bool afterCacheAdmission)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        var branch = Assert.Single(session.BranchesForTesting);
        var old = branch.CurrentSubmission;
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var failure = new InvalidOperationException("overlap preflight");
        if (afterCacheAdmission) session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = _ => throw failure;
        else session.SubmissionFailureForTesting = () => failure;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.SetViewport(At(640))));
        Assert.Same(old, branch.CurrentSubmission);
        Assert.Equal(At(128), session.ViewportForTesting);
        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
        session.SubmissionFailureForTesting = null;
        session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = null;
        fixture.ReleaseC.TrySetResult();
        session.SetViewport(At(640));
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.NotSame(old, branch.CurrentSubmission);
        await fixture.Ready();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlapPanRejectsBarrierStoppedOldCapture(bool pendingSameCoverage)
    {
        await using var fixture = await Fixture.Create();
        var session = fixture.Session;
        if (pendingSameCoverage)
        {
            session.SetViewport(At(640));
            await fixture.CRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var finalLeft = pendingSameCoverage ? 704 : 640;
        using var captured = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        session.AfterBranchCaptureForTesting = () =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            captured.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("old capture");
        };
        var old = Task.Run(session.TryAcquireFrame);
        try
        {
            Assert.True(captured.Wait(TimeSpan.FromSeconds(10)));
            session.SetViewport(At(finalLeft));
        }
        finally { release.Set(); fixture.ReleaseC.TrySetResult(); }
        using var rejected = await old.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(rejected);
        await fixture.Ready();
        using var current = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal(At(finalLeft), current.Viewport);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleBranchesStillRecreate(bool pending)
    {
        // Single-source pending same coverage is now covered by PendingPanKeepsC... above.
        await using var fixture = await Fixture.Create(multiple: true, waitReady: !pending);
        var oldRuntime = fixture.Session.RuntimeForTesting;
        fixture.Session.SetViewport(pending ? At(192) : At(640));
        Assert.NotSame(oldRuntime, fixture.Session.RuntimeForTesting);
        fixture.ReleaseC.TrySetResult();
        fixture.ReleaseInitial.TrySetResult();
        await fixture.Ready();
    }

    private static ViewportSnapshot At(int left)
    {
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        return new(new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
    }

    private static DecodedVectorTile Geometry() => MvtDecoder.Decode(Convert.FromHexString(
        "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));

    private sealed class Fixture : IMvtTileSource, IStyleAssetResolver, IAsyncDisposable
    {
        public MultiSourceMapSession Session { get; private set; } = null!;
        public StyleDocumentContext Context { get; private set; } = null!;
        public TaskCompletionSource CRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<CancellationToken> CToken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseC { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInitial { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<TileId, int> Fetches { get; } = new();
        private int _decodes;
        public int Decodes => Volatile.Read(ref _decodes);
        public MvtTileSourceDescriptor Descriptor { get; private init; } = new("s", new TilePyramidSpec(14, 14, false));
        public TaskCompletionSource DetailRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDetail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LateGlyphRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLateGlyph { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _failC;
        private bool _varyingPayload;
        private bool _visibleText;
        private bool _pointPayload;
        private bool _allowFirstDetail;
        private int _detailFetches;
        public static async Task<Fixture> Create(bool multiple = false, bool waitReady = true, bool failC = false,
            bool retained = false, long budget = 64L * 1024 * 1024, bool symbol = false,
            bool residency = false, bool varyingPayload = false, bool visibleText = false,
            bool pointPayload = false, bool zoomTiles = false, bool holdDetail = false,
            bool zoomLabels = false, bool zoomChangesBinding = false, bool allowFirstDetail = false)
        {
            const string json = """
                {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
                 {"id":"red","type":"fill","source":"s","source-layer":"land",
                  "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
                 {"id":"blue","type":"fill","source":"s","source-layer":"land",
                  "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
                """;
            // Each binding must name a distinct declared source; duplicating "s" is not valid input.
            var document = multiple
                ? json.Replace("\"sources\":{", "\"sources\":{\"t\":{\"type\":\"vector\",\"tiles\":[\"unused\"]},", StringComparison.Ordinal)
                    .Replace("\"layers\":[", "\"layers\":[{\"id\":\"tfill\",\"type\":\"fill\",\"source\":\"t\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#00ff00\"}},", StringComparison.Ordinal)
                : json;
            if (symbol) document = document.Replace("\"layers\":[", "\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"land\",\"layout\":{\"text-field\":\"\"}},", StringComparison.Ordinal);
            if (visibleText) document = document.Replace("\"version\":8,", "\"version\":8,\"glyphs\":\"offline/{fontstack}/{range}.pbf\",", StringComparison.Ordinal)
                .Replace("\"layers\":[", "\"layers\":[{\"id\":\"place\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"places\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"Test\"],\"text-size\":24,\"text-allow-overlap\":true}},", StringComparison.Ordinal);
            if (zoomLabels) document = document.Replace("\"text-size\":24", "\"text-size\":[\"interpolate\",[\"linear\"],[\"zoom\"],14,16,15,48]", StringComparison.Ordinal)
                .Replace("\"layers\":[", "\"layers\":[{\"id\":\"late\",\"type\":\"symbol\",\"minzoom\":14.2,\"source\":\"s\",\"source-layer\":\"places\",\"layout\":{\"text-field\":\"Ā\",\"text-font\":[\"Test\"],\"text-size\":24,\"text-allow-overlap\":true}},", StringComparison.Ordinal);
            if (zoomChangesBinding) document = document.Replace("\"source-layer\":\"land\"", "\"source-layer\":\"land\",\"maxzoom\":14.2", StringComparison.Ordinal);
            var fixture = new Fixture { Context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(document), new StyleBaseLocation("base")), _failC = failC, _varyingPayload = varyingPayload, _visibleText = visibleText, _pointPayload = pointPayload,
                Descriptor = new("s", new TilePyramidSpec(14, zoomTiles ? 15 : 14, false)),
                _allowFirstDetail = allowFirstDetail };
            if (!holdDetail) fixture.ReleaseDetail.TrySetResult();
            fixture.Session = new MultiSourceMapSession(At(128), coordinatorOptions: new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = payload => { Interlocked.Increment(ref fixture._decodes); return varyingPayload || pointPayload ? MvtDecoder.Decode(payload) : Geometry(); },
                MaxOffscreenReadyTiles = zoomTiles ? 64 : residency ? 2 : 0
            }, enableRetainedTilePresentation: retained, retainedTilePixelBudget: budget);
            try
            {
                var bindings = new List<MultiSourceBranchBinding>
                    { new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), fixture) };
                if (multiple) bindings.Add(new(new CompositeSourceIdentity(Guid.NewGuid(), "t"),
                    new CapturedDescriptorTileSource(fixture, new MvtTileSourceDescriptor("t", fixture.Descriptor.Pyramid))));
                fixture.Session.SetContent(fixture.Context.Style, new StyleRuntimeBinding(fixture.Context, fixture), bindings);
                fixture.Session.Start();
                if (waitReady)
                {
                    fixture.ReleaseInitial.TrySetResult();
                    await fixture.Ready();
                    await fixture.Session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task Ready()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var branch in Session.BranchesForTesting)
            {
                var submission = branch.CurrentSubmission;
                foreach (var tile in submission.Targets.Select(item => item.Tile).Distinct())
                    Assert.Equal(TileLoadOutcomeKind.Ready,
                        (await submission.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            }
        }
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            var fetch = Fetches.AddOrUpdate(tile, 1, static (_, count) => count + 1);
            if (tile.Z == 15 && (!_allowFirstDetail || Interlocked.Increment(ref _detailFetches) != 1))
            {
                DetailRequested.TrySetResult();
                await ReleaseDetail.Task.WaitAsync(cancellationToken);
            }
            if (tile == C)
            {
                CToken.TrySetResult(cancellationToken);
                CRequested.TrySetResult();
                await ReleaseC.Task.WaitAsync(cancellationToken);
                if (_failC) throw new InvalidOperationException("C source failure");
            }
            else await ReleaseInitial.Task.WaitAsync(cancellationToken);
            if (_pointPayload) return MvtFetchResult.FromData(tile, Convert.FromHexString(
                "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"
                + "1A180A06706C6163657312091801220509A004E0022880047802"));
            if (!_varyingPayload) return MvtFetchResult.FromData(tile, [1]);
            // Public MVT: extent512, rectangle32x32 at y160. Zigzag x values
            // encode known, non-overlapping A128/A-new192/B256/C320 marker regions.
            var x = tile == A ? (fetch == 1 ? "8002" : "8003") : tile == B ? "8004" : "8005";
            return MvtFetchResult.FromData(tile, Convert.FromHexString(
                "1A1E0A046C616E6412111803220D09" + x + "C0021A400000407F000F2880047802"));
        }
        public async ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            if (!_visibleText) return StyleAssetResult.FromNotFound();
            if (request.Range == "256-511")
            {
                LateGlyphRequested.TrySetResult();
                await ReleaseLateGlyph.Task.WaitAsync(cancellationToken);
                return StyleAssetResult.FromFound(MultiSourceMapSessionTests.GlyphPbf(256));
            }
            return StyleAssetResult.FromFound(MultiSourceMapSessionTests.GlyphPbf(65));
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public async ValueTask DisposeAsync()
        {
            ReleaseC.TrySetResult(); ReleaseInitial.TrySetResult();
            ReleaseDetail.TrySetResult(); ReleaseLateGlyph.TrySetResult();
            await Session.DisposeAsync();
        }
    }
}
