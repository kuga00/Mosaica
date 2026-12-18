using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task C1_CachedSingleCancelsBeforeLabelsAndReleasesSlotBeforePan() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
        Func<bool>? invalidate = null;
        adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var panEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AcceptedFrameLifetime? single = null; Task? task = null; Task? pan = null;
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var workerThread = 0; var labels = 0;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("c1-cached", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            model.AddOverlay(new MapMarker("force-single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
            await model.StartAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting; });
            var previous = control.AdapterFrameLifetimeForTesting;
            var used = control.SeparatedPixelsForTesting;
            var cache = adapter.SessionForTesting.TileLayerContextForTesting!;
            var generated = cache.DiagnosticsForTesting.GeneratedImages;
            Assert.True(generated > 0);
            control.BeforeSingleGenerationForTesting = lifetime => { single = lifetime; workerThread = Environment.CurrentManagedThreadId; };
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (Environment.CurrentManagedThreadId != workerThread) return;
                if (stage == "DrawLabels") labels++;
                if (stage == "BeginFrame" && entered.TrySetResult() && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            Assert.True(invalidate!());
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
            task = control.SeparatedFrameTaskForTesting;
            var reservation = single!.ImageReservation!;
            window.MouseDown(new Point(160, 160), MouseButton.Left);
            var heldAfterPress = control.SeparatedPixelsForTesting - reservation.Pixels;
            Assert.Same(task, control.SeparatedFrameTaskForTesting);
            Assert.False(task!.IsCompleted);
            Assert.True(reservation.Pixels > 0);
            release.Set();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => !control.SeparatedFramePendingForTesting);
            Assert.Equal(0, labels);
            Assert.Equal(generated, cache.DiagnosticsForTesting.GeneratedImages); // Warm cache, no preparation-miss shortcut.
            Assert.False(single.HasReadyImages);
            Assert.True(single.IsFrameDisposedForTesting);
            Assert.Equal(0, reservation.Pixels);
            Assert.True(heldAfterPress >= used); // Press also owns the completed preview copy.
            Assert.Equal(heldAfterPress, control.SeparatedPixelsForTesting);
            Assert.Same(previous, control.AdapterFrameLifetimeForTesting);
            Assert.Null(adapter.FaultForTesting);
            MultiSourceMapFrame.RenderStageObserverForTesting = prior;
            control.BeforePanBufferCaptureForTesting = _ =>
            {
                Assert.True(single.IsFrameDisposedForTesting);
                Assert.Equal(0, reservation.Pixels);
                Assert.False(control.SeparatedFramePendingForTesting);
                panEntered.TrySetResult();
            };
            window.MouseMove(new Point(160 + (control.PanPreviewImageForTesting!.Viewport.Metrics.LogicalSize.Width - 320) / 4 + 10, 160));
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); pan ??= control.PanBufferGenerationTaskForTesting; return panEntered.Task.IsCompleted; });
        }
        finally
        {
            release.Set();
            if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
            if (pan is not null) await pan.WaitAsync(TimeSpan.FromSeconds(5));
            MultiSourceMapFrame.RenderStageObserverForTesting = prior;
            await model.DisposeAsync(); await control.DisposeAsync(); window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task C1_PanCancellationKeepsPreviewAndOnlyCleanupFaultIsRecorded(bool cleanupFault) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var priorCleanup = MultiSourceMapFrame.CleanupStageObserverForTesting;
        var workerThread = 0; var labels = 0;
        var failure = new InvalidOperationException("c1 cleanup");
        Task? task = null;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("c1-pan", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            await model.StartAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
            window.MouseDown(new Point(160, 160), MouseButton.Left);
            window.MouseMove(new Point(170, 160));
            using (var image = window.CaptureRenderedFrame()) { }
            control.BeforePanBufferCaptureForTesting = _ => workerThread = Environment.CurrentManagedThreadId;
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (Environment.CurrentManagedThreadId != workerThread) return;
                if (stage == "DrawLabels") labels++;
                if (stage == "BeginFrame" && entered.TrySetResult() && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            window.MouseMove(new Point(160 + (control.PanPreviewImageForTesting!.Viewport.Metrics.LogicalSize.Width - 320) / 4 + 10, 170));
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
            task = control.PanBufferGenerationTaskForTesting;
            var lifetime = control.PanBufferLifetimeForTesting!;
            var preview = control.PanPreviewImageForTesting!;
            var visual = control.PanPreviewVisualCenterForTesting;
            var accepted = control.AdapterFrameIdentityForTesting;
            Assert.Null(adapter.FaultForTesting);
            var work = typeof(MapControl).GetField("_panBufferWork", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            work.GetType().GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(work, null);
            MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
            {
                if (cleanupFault && stage == "DisposeLabelPlan" && Environment.CurrentManagedThreadId == workerThread) throw failure;
            };
            Assert.Same(task, control.PanBufferGenerationTaskForTesting);
            release.Set();
            await task!.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => !control.PanBufferGenerationPendingForTesting);
            Assert.Equal(0, labels);
            Assert.Same(preview, control.PanPreviewImageForTesting);
            Assert.Equal(visual, control.PanPreviewVisualCenterForTesting);
            Assert.True(preview.HasImage);
            Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
            Assert.Equal(0, lifetime.ReferenceCountForTesting);
            Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            if (cleanupFault) Assert.Same(failure, adapter.FaultForTesting);
            else Assert.Null(adapter.FaultForTesting);
        }
        finally
        {
            release.Set();
            if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
            MultiSourceMapFrame.RenderStageObserverForTesting = prior;
            MultiSourceMapFrame.CleanupStageObserverForTesting = priorCleanup;
            await model.DisposeAsync(); await control.DisposeAsync(); window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C1_PreviewCancellationReachesProgressAndRejectsLifetimeRetry(bool progress)
    {
        var setup = CreatePixelContent("c1-retry", "#ff0000", "credit", PixelLineTileAtY(0));
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero), new ViewportMetrics(new SizeD(64, 64), 1));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "c1-retry"), setup.Sources[0])]);
        session.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var branch in session.BranchesForTesting)
            foreach (var target in branch.CurrentSubmission.Targets)
                await branch.CurrentSubmission.Handle!.WaitForOutcomeAsync(target.Tile, timeout.Token);
        var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        var lifetime = new AcceptedFrameLifetime(frame);
        using var owner = lifetime.AcquireOwnerReference();
        using var previousSurface = SKSurface.Create(new SKImageInfo(64, 64));
        using var previous = PanPreviewImage.CreateForTesting(previousSurface.Snapshot(), viewport);
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var obsolete = false; var labels = 0; var begins = 0;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "BeginFrame") { begins++; obsolete = true; }
            if (stage == "DrawLabels") labels++;
        };
        try
        {
            Assert.Throws<ObsoleteFrameRenderException>(() =>
            {
                using var result = progress
                    ? PanPreviewImage.CaptureProgress(lifetime, previous, viewport, default, default, isObsolete: () => obsolete)
                    : PanPreviewImage.Capture(lifetime, null, isObsolete: () => obsolete);
            });
            Assert.Equal(0, labels);
            Assert.False(lifetime.HasReadyImages);
            obsolete = false;
            Assert.Throws<ObsoleteFrameRenderException>(() => owner.GetBufferedImage());
            Assert.Throws<ObsoleteFrameRenderException>(() => owner.GetBufferedImage(() => false));
            Assert.Equal(1, begins);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = prior; }
    }
}
