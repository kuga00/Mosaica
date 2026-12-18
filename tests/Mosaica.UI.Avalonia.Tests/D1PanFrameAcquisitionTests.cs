using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanAcquisition_FaultAbandonsOnlyItsBufferAndCleansPlanAndPermit(bool afterFrame)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            ResolvedLabelFramePlan<SkiaPreparedTile>? plan = null;
            using var release = new ManualResetEventSlim();
            using var singleRelease = new ManualResetEventSlim();
            var singleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? task = null;
            Task? singleTask = null;
            AdapterFrameCandidate? reservedCandidate = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                Func<bool>? invalidate = null;
                adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-fault", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                if (!afterFrame)
                {
                    var transferGate = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    transferGate.SetValue(control, true);
                    try
                    {
                        Assert.True(invalidate!());
                        await Eventually(() => (reservedCandidate ??= adapter.TryAcquireFrameCandidate()) is not null);
                    }
                    finally { transferGate.SetValue(control, false); }
                }
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var session = adapter.SessionForTesting;
                session.AfterCompositePointPlanForTesting = value => plan = value;
                var fault = new InvalidOperationException("Injected acquisition fault");
                void Fail()
                {
                    entered.TrySetResult();
                    release.Wait();
                    throw fault;
                }
                if (afterFrame) adapter.AfterFrameAcquiredForTesting = Fail;
                else session.BeforeCompositePointPlanForTesting = Fail;
                Assert.True(adapter.RequestPanBuffer(new LngLat(0.1, 0)));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                task = AcquisitionTask(control);
                Assert.NotNull(task);
                var runtime = session.RuntimeForTesting!;
                if (!afterFrame)
                {
                    control.BeforeSingleGenerationForTesting = _ =>
                    {
                        singleEntered.TrySetResult();
                        if (!singleRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    };
                    var start = typeof(MapControl).GetMethod("TryStartSeparatedFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Assert.True((bool)start.Invoke(control, [reservedCandidate])!);
                    reservedCandidate = null; // The real worker now owns it.
                    singleTask = control.SeparatedFrameTaskForTesting;
                    await singleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                release.Set();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!afterFrame)
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.False(singleTask!.IsCompleted);
                    Assert.Null(adapter.FaultForTesting); // Drain is held by the running Single.
                    singleRelease.Set();
                    await singleTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return adapter.FaultForTesting is not null;
                });
                Assert.Same(fault, adapter.FaultForTesting);
                Assert.Null(adapter.PanBufferGenerationForTesting);
                Assert.Equal(0, runtime.ActiveFramePermitCount);
                Assert.Equal(runtime.FramePermitGateAcquireCount, runtime.FramePermitGateReleaseCount);
                if (afterFrame) Assert.True(Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(plan).IsDisposed);
                else Assert.Null(plan);
                var request = adapter.GetAcquisitionRequest();
                for (var i = 0; i < 3; i++)
                {
                    control.InvalidateVisual();
                    using var frame = window.CaptureRenderedFrame();
                    Assert.Equal(request, adapter.GetAcquisitionRequest());
                    Assert.Null(AcquisitionTask(control));
                }
                session.BeforeCompositePointPlanForTesting = null;
                session.AfterCompositePointPlanForTesting = null;
                adapter.AfterFrameAcquiredForTesting = null;
                Assert.True(adapter.RequestPanBuffer(new LngLat(0.2, 0)));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return adapter.PanBufferGenerationForTesting is null;
                });
                Assert.Equal(WebMercator.Project(new LngLat(0.2, 0)), control.PanPreviewImageForTesting!.Viewport.Camera.CenterWorld);
            }
            finally
            {
                release.Set();
                singleRelease.Set();
                if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
                if (singleTask is not null) await singleTask.WaitAsync(TimeSpan.FromSeconds(5));
                reservedCandidate?.Frame.Dispose();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanAcquisition_NewerSequenceRejectsIssuedFrameAndKeepsBufferForLatest()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var release = new ManualResetEventSlim();
            using var latestRelease = new ManualResetEventSlim();
            var latestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? task = null;
            Task? latestWorker = null;
            Task? latestAcquisition = null;
            var priorCapture = control.BeforePanBufferCaptureForTesting;
            var priorHandoff = control.PanHandoffForTesting;
            Action? restoreAcquisitionHook = null;
            var uiThread = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-sequence", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var count = 0;
                var priorAcquisitionHook = adapter.AfterFrameAcquiredForTesting;
                restoreAcquisitionHook = () => adapter.AfterFrameAcquiredForTesting = priorAcquisitionHook;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    if (Interlocked.Increment(ref count) != 1) return;
                    Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                    entered.TrySetResult();
                    release.Wait();
                };
                Assert.True(adapter.RequestPanBuffer(new LngLat(0.1, 0)));
                var generation = adapter.PanBufferGenerationForTesting;
                var oldImage = control.PanPreviewImageForTesting;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                task = AcquisitionTask(control);
                Assert.NotNull(task);
                // The frame has already been acquired but cannot return to
                // UI admission until release. Advance the request first.
                var issuedWork = typeof(MapControl).GetField("_frameAcquisition", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                Assert.Same(task, issuedWork.GetType().GetProperty("Task", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(issuedWork));
                var sequenceBeforeAdvance = adapter.SessionForTesting.InvalidationSequence;
                adapter.SessionForTesting.QueueInvalidationForTesting(generation!.Value);
                await Eventually(() => adapter.SessionForTesting.InvalidationSequence > sequenceBeforeAdvance);
                var captures = new List<long>();
                control.BeforePanBufferCaptureForTesting = lifetime =>
                {
                    lock (captures) captures.Add(lifetime.Frame.InvalidationSequence);
                    if (lifetime.Frame.InvalidationSequence <= sequenceBeforeAdvance) return;
                    Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                    latestEntered.TrySetResult();
                    if (!latestRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("latest capture not released");
                };
                var handoffObserved = new TaskCompletionSource<(long? Before, long? After)>(TaskCreationOptions.RunContinuationsAsynchronously);
                control.PanHandoffForTesting = async finish =>
                {
                    await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var before = adapter.PanBufferGenerationForTesting;
                        finish();
                        handoffObserved.TrySetResult((before, adapter.PanBufferGenerationForTesting));
                    });
                };
                // Both generation and handoff hooks are installed before
                // the issued frame is allowed to reach the UI.
                release.Set();
                Assert.True(SpinWait.SpinUntil(() => task.IsCompleted, TimeSpan.FromSeconds(5)),
                    "issued acquisition did not finish without UI dispatch");
                Assert.True(task.IsCompletedSuccessfully, $"issued acquisition task ended as {task.Status}");
                Assert.Null(issuedWork.GetType().GetProperty("Error", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(issuedWork));
                var candidate = Assert.IsType<AdapterFrameCandidate>(issuedWork.GetType()
                    .GetField("_candidate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(issuedWork));
                var issuedIdentity = Assert.IsType<AdapterFrameIdentity>(issuedWork.GetType()
                    .GetProperty("IssuedIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(issuedWork));
                Assert.Equal(issuedIdentity, candidate.Identity);
                var staleSequence = candidate.Identity.InvalidationSequence;
                Assert.True(staleSequence < adapter.SessionForTesting.InvalidationSequence,
                    "issued frame must be obsolete before UI admission");
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                await Eventually(() =>
                {
                    using var heldFrame = window.CaptureRenderedFrame();
                    return latestEntered.Task.IsCompleted;
                });
                latestAcquisition = AcquisitionTask(control);
                latestWorker = control.PanBufferGenerationTaskForTesting;
                Assert.NotNull(latestWorker);
                Assert.False(latestWorker.IsCompleted);
                using (var heldFrame = window.CaptureRenderedFrame()) Assert.NotNull(heldFrame);
                Assert.False(latestRelease.IsSet);
                Assert.Equal(1, candidate.Frame.DisposeCountForTesting);
                Assert.Equal(generation, adapter.PanBufferGenerationForTesting);
                Assert.Same(oldImage, control.PanPreviewImageForTesting);
                latestRelease.Set();
                await latestWorker.WaitAsync(TimeSpan.FromSeconds(5));
                var completedHandoff = await handoffObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(generation, completedHandoff.Before);
                Assert.Null(completedHandoff.After);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return adapter.PanBufferGenerationForTesting is null;
                });
                lock (captures)
                {
                    Assert.NotEmpty(captures);
                    Assert.All(captures, value => Assert.True(value > staleSequence));
                }
            }
            finally
            {
                release.Set();
                latestRelease.Set();
                try
                {
                    if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
                    latestAcquisition ??= AcquisitionTask(control);
                    if (latestAcquisition is not null) await latestAcquisition.WaitAsync(TimeSpan.FromSeconds(5));
                    latestWorker ??= control.PanBufferGenerationTaskForTesting;
                    if (latestWorker is not null) await latestWorker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    // Restored before disposal so no callback keeps a test gate alive.
                    control.BeforePanBufferCaptureForTesting = priorCapture;
                    control.PanHandoffForTesting = priorHandoff;
                    restoreAcquisitionHook?.Invoke();
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanAcquisition_IneligibleOldPixelsAreNotSubmittedWhileAcquisitionIsBlocked(bool zoom)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? task = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-no-preview", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    entered.TrySetResult();
                    release.Wait();
                };
                Assert.True(adapter.RequestPanBuffer(new LngLat(0.1, 0)));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                task = AcquisitionTask(control);
                Assert.NotNull(task);
                var oldImage = control.PanPreviewImageForTesting!;
                var accepted = control.AdapterFrameIdentityForTesting;
                var submissions = 0;
                control.PanPreviewCustomSinkForTesting = operation => { submissions++; operation.Dispose(); };
                control.CustomSinkForTesting = operation => { submissions++; operation.Dispose(); };
                if (zoom)
                {
                    model.SetCamera(new MapCamera(new LngLat(0, 0), 3));
                    await Eventually(() => adapter.SnapshotForTesting?.Camera.Zoom == 3);
                }
                else
                {
                    var distance = (oldImage.Viewport.Metrics.LogicalSize.Width + 320) / 2 + 30;
                    window.MouseMove(new Point(170 + distance, 160));
                    Assert.False(control.PanPreviewIntersectsForTesting);
                }
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.False(task.IsCompleted);
                Assert.Equal(0, submissions);
                Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                control.PanPreviewCustomSinkForTesting = null;
                control.CustomSinkForTesting = null;
                adapter.AfterFrameAcquiredForTesting = null;
                release.Set();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                window.MouseUp(zoom ? new Point(170, 160)
                    : new Point(170 + (oldImage.Viewport.Metrics.LogicalSize.Width + 320) / 2 + 30, 160), MouseButton.Left);
                await Eventually(() =>
                {
                    control.InvalidateVisual();
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
            }
            finally
            {
                release.Set();
                if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
                control.PanPreviewCustomSinkForTesting = null;
                control.CustomSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanAcquisition_ReleaseHoldDoesNotAdoptOrCompositeAnIncompleteFrame()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            setup.Sources[1].HoldOneTile();
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? work = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: false, ItemCount: > 0 };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 170));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                typeof(MapControl).GetField("_panPreviewHeldForBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(control, true);
                var ui = Environment.CurrentManagedThreadId;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    if (Environment.CurrentManagedThreadId != ui) release.Wait();
                };
                var identity = control.AdapterFrameIdentityForTesting;
                var composites = control.PanPreviewCompositedIncompleteForTesting;
                window.MouseUp(new Point(160, 170), MouseButton.Left);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                Assert.NotEqual(ui, await entered.Task);
                var held = control.PanPreviewImageForTesting;
                Assert.NotNull(typeof(MapControl).GetField("_panReleaseSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                work = AcquisitionTask(control);
                release.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                Assert.Equal(composites, control.PanPreviewCompositedIncompleteForTesting);
                Assert.Same(held, control.PanPreviewImageForTesting);
                adapter.AfterFrameAcquiredForTesting = null;
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting && control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
            }
            finally
            {
                release.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("press")]
    [InlineData("zoom")]
    [InlineData("detach")]
    [InlineData("stop")]
    public async Task PanAcquisition_AbandonedBufferReleasesExactlyOnceAndDoesNotClearANewerGeneration(string change)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? work = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-abandon", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var ui = Environment.CurrentManagedThreadId;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    entered.TrySetResult();
                    if (Environment.CurrentManagedThreadId != ui) release.Wait();
                };
                Assert.True(adapter.RequestPanBuffer(new LngLat(0.1, 0)));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                work = AcquisitionTask(control);
                Assert.NotNull(work);
                // Keep admission closed while the worker publishes its result.
                var transfer = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                transfer.SetValue(control, true);
                release.Set();
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                var slot = typeof(MapControl).GetField("_frameAcquisition", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                var candidate = (AdapterFrameCandidate)slot.GetType().GetField("_candidate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(slot)!;
                var generation = adapter.PanBufferGenerationForTesting;
                Assert.NotNull(generation);
                Assert.Equal(0, candidate.Frame.DisposeCountForTesting);
                switch (change)
                {
                    case "release": window.MouseUp(new Point(170, 160), MouseButton.Left); break;
                    case "press":
                        window.MouseUp(new Point(170, 160), MouseButton.Left);
                        window.MouseDown(new Point(170, 160), MouseButton.Left);
                        break;
                    case "zoom": model.SetCamera(new MapCamera(new LngLat(0, 0), 3)); break;
                    case "detach": window.Content = null; break;
                    case "stop": await model.StopAsync(); break;
                }
                await Eventually(() => candidate.Frame.DisposeCountForTesting == 1
                    && adapter.PanBufferGenerationForTesting != generation);
                transfer.SetValue(control, false);
                adapter.AfterFrameAcquiredForTesting = null;
                if (change is "release" or "press" or "zoom")
                {
                    Assert.True(adapter.RequestPanBuffer(new LngLat(0.2, 0)));
                    var newer = adapter.PanBufferGenerationForTesting;
                    Assert.NotEqual(generation, newer);
                    adapter.CompletePanBufferCandidate(generation!.Value);
                    Assert.Equal(newer, adapter.PanBufferGenerationForTesting);
                }
                Assert.Equal(1, candidate.Frame.DisposeCountForTesting);
            }
            finally
            {
                release.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, false);
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanAcquisition_UnresolvedOrNullResultDoesNotInvalidateItself(bool incomplete)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            if (incomplete) setup.Sources[1].HoldOneTile();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { } identity
                        && identity.IsComplete != incomplete && identity.ItemCount > 0;
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                if (incomplete)
                {
                    var request = adapter.GetAcquisitionRequest()!.Value;
                    adapter.SessionForTesting.QueueInvalidationForTesting(request.Generation);
                    await Eventually(() => adapter.SessionForTesting.InvalidationSequence > request.Sequence);
                }
                var settled = adapter.GetAcquisitionRequest();
                // A capture may still show the previous frame. Let the first
                // acquisition finish and be consumed before probing for repeats.
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Assert.Equal(settled, adapter.GetAcquisitionRequest());
                    return AcquisitionSettled(control, adapter);
                });
                // Repeated explicit renders are not new source/asset progress.
                for (var i = 0; i < 5; i++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.Equal(settled, adapter.GetAcquisitionRequest());
                    Assert.Null(AcquisitionTask(control));
                }
                if (incomplete) Assert.False(control.AdapterFrameIdentityForTesting!.Value.IsComplete);
            }
            finally
            {
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanAcquisition_DiscardedBufferRetriesOnceWithoutLosingItsGeneration(bool discardRetry)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var firstRelease = new ManualResetEventSlim();
            using var secondRelease = new ManualResetEventSlim();
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            Task? work = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-retry", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var original = control.PanPreviewImageForTesting;
                var bufferCenter = new LngLat(160, 0);
                var ui = Environment.CurrentManagedThreadId;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    var call = Interlocked.Increment(ref calls);
                    if (call == 1)
                    {
                        first.TrySetResult();
                        if (Environment.CurrentManagedThreadId != ui) firstRelease.Wait();
                    }
                    if (call == 2)
                    {
                        second.TrySetResult();
                        if (Environment.CurrentManagedThreadId != ui) secondRelease.Wait();
                    }
                };
                Assert.True(adapter.RequestPanBuffer(bufferCenter));
                var generation = adapter.PanBufferGenerationForTesting;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return first.Task.IsCompleted;
                });
                work = AcquisitionTask(control);
                var sequence = adapter.SessionForTesting.InvalidationSequence;
                firstRelease.Set();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return second.Task.IsCompleted;
                });
                Assert.True(adapter.SessionForTesting.InvalidationSequence > sequence);
                Assert.Equal(generation, adapter.PanBufferGenerationForTesting);
                Assert.Same(original, control.PanPreviewImageForTesting);
                if (!discardRetry)
                {
                    // The pointer returns over B while its retry is being built.
                    typeof(MapControl).GetField("_panPreviewVisualCenter", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(control, (LngLat?)bufferCenter);
                }
                work = AcquisitionTask(control);
                var retrySequence = adapter.SessionForTesting.InvalidationSequence;
                secondRelease.Set();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return adapter.PanBufferGenerationForTesting is null;
                });
                Assert.Equal(2, Volatile.Read(ref calls));
                Assert.Equal(retrySequence, adapter.SessionForTesting.InvalidationSequence);
                if (discardRetry)
                {
                    Assert.Same(original, control.PanPreviewImageForTesting);
                    Assert.True(adapter.RequestPanBuffer(new LngLat(161, 0)));
                }
                else
                {
                    Assert.NotSame(original, control.PanPreviewImageForTesting);
                    Assert.Equal(WebMercator.Project(bufferCenter), control.PanPreviewImageForTesting!.Viewport.Camera.CenterWorld);
                }
            }
            finally
            {
                firstRelease.Set();
                secondRelease.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    private static Task? AcquisitionTask(MapControl control)
    {
        var work = typeof(MapControl).GetField("_frameAcquisition", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(control);
        return work?.GetType().GetProperty("Task", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(work) as Task;
    }

    private static bool AcquisitionSettled(MapControl control, AvaloniaMapPresentationAdapter adapter) =>
        AcquisitionTask(control) is null
        && Equals(typeof(MapControl).GetField("_lastAcquisition", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(control), adapter.GetAcquisitionRequest());

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanAcquisition_BlockedPlanDoesNotBlockMovedPixelsAndReleasesPermitOnItsThread()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var clock = new InertiaClock();
            var control = new MapControl(animationFrameScheduler: null, coordinatorOptions: null, timeProvider: clock);
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? work = null;
            var ui = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-move", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var session = adapter.SessionForTesting;
                var priorPermits = session.RuntimeForTesting!.FramePermitGateReleaseCount;
                session.FrameBuildPermitCaptureForTesting = permit =>
                {
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    if (Environment.CurrentManagedThreadId != ui) release.Wait();
                    Assert.Equal(Environment.CurrentManagedThreadId, permit.OwnerThreadId);
                };
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 170));
                session.QueueInvalidationForTesting(session.Generation);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                Assert.NotEqual(ui, await entered.Task);
                work = AcquisitionTask(control);
                Assert.NotNull(work);
                Assert.False(work.IsCompleted);
                int row;
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame)) row = RedRowCenterAtX(pixels, 160);
                var visual = control.PanPreviewVisualCenterForTesting;
                window.MouseMove(new Point(160, 190));
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame)) Assert.InRange(RedRowCenterAtX(pixels, 160) - row, 19, 21);
                Assert.NotEqual(visual, control.PanPreviewVisualCenterForTesting);
                Assert.False(work.IsCompleted);
                clock.Advance(170);
                window.MouseUp(new Point(160, 190), MouseButton.Left);
                var finalCamera = model.Snapshot.Camera;
                release.Set();
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(session.RuntimeForTesting.FramePermitGateReleaseCount > priorPermits);
                Assert.Equal(0, session.RuntimeForTesting.ActiveFramePermitCount);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                Assert.Equal(finalCamera, model.Snapshot.Camera);
            }
            finally
            {
                release.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PanAcquisition_FinalRequestRemainsResponsiveAndAdmitsOnlyTheCurrentGesture(bool pressAgain, bool holdAdmission)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? work = null;
            var ui = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("acquire-final", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 170));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                adapter.SessionForTesting.FrameBuildPermitCaptureForTesting = _ =>
                {
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    if (Environment.CurrentManagedThreadId != ui) release.Wait();
                };
                window.MouseUp(new Point(160, 170), MouseButton.Left);
                var finalCamera = model.Snapshot.Camera;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                Assert.NotEqual(ui, await entered.Task);
                work = AcquisitionTask(control);
                Assert.NotNull(work);
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.True(control.PanPreviewActiveForTesting);
                if (pressAgain)
                {
                    window.MouseDown(new Point(160, 170), MouseButton.Left);
                    var before = control.PanPreviewVisualCenterForTesting;
                    window.MouseMove(new Point(160, 185));
                    using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                    Assert.NotEqual(before, control.PanPreviewVisualCenterForTesting);
                    Assert.False(work.IsCompleted);
                }
                var transfer = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                if (holdAdmission) transfer.SetValue(control, true);
                release.Set();
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                if (holdAdmission)
                {
                    var request = adapter.GetAcquisitionRequest();
                    for (var i = 0; i < 3; i++)
                    {
                        using var retained = window.CaptureRenderedFrame();
                        Assert.Same(work, AcquisitionTask(control));
                        Assert.Equal(request, adapter.GetAcquisitionRequest());
                    }
                    transfer.SetValue(control, false);
                    control.RequestAdapterInvalidate();
                }
                if (pressAgain) window.MouseUp(new Point(160, 185), MouseButton.Left);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                if (pressAgain) Assert.NotEqual(finalCamera, model.Snapshot.Camera);
                else Assert.Equal(finalCamera, model.Snapshot.Camera);
            }
            finally
            {
                typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, false);
                release.Set();
                if (work is not null) await work.WaitAsync(TimeSpan.FromSeconds(5));
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }
}
