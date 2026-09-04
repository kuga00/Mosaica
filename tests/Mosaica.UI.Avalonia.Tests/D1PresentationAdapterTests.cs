using System.Text;
using System.Collections;
using System.Reflection;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class D1PresentationAdapterTests
{
    [Fact]
    public void A1_D1_1KeepsPublicSurfaceAndAddsOnlyControlProjectReference()
    {
        PublicApiAllowlistTests allowlist = new();
        allowlist.ProductAssemblyExposesOnlyThePlannedMapControlSurface();

        var references = typeof(MapControl).Assembly.GetReferencedAssemblies();
        Assert.Single(references, item => item.Name == "Mosaica.Control");
        Assert.DoesNotContain(typeof(MapModel).Assembly.GetReferencedAssemblies(), item =>
            item.Name is "Avalonia" or "Avalonia.Base" or "SkiaSharp");
        Assert.Equal(
            typeof(IMapPresentationAdapter),
            typeof(MapControl).GetMethod(nameof(MapControl.CreatePresentationAdapter))!.ReturnType);
    }

    [Fact]
    public void A2_ModeExclusivityVacantRecreateAndCanonicalBoundsAreExact()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);
            control.Center = new LngLat(10, 20);
            Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

            var first = control.CreatePresentationAdapterForTesting();
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
            Assert.Throws<InvalidOperationException>(() => control.CreatePresentationAdapterForTesting());
            Assert.Throws<InvalidOperationException>(() => control.Source = new Source("s"));

            first.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            var tentative = new LngLat(11, 21);
            control.Center = tentative;
            var second = control.CreatePresentationAdapterForTesting();
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
            second.DisposeAsync().AsTask().GetAwaiter().GetResult();
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();

            var bounded = new MapControl { MinimumZoom = 1 };
            Assert.Throws<InvalidOperationException>(() => bounded.CreatePresentationAdapterForTesting());
            bounded.DisposeAsync().AsTask().GetAwaiter().GetResult();

            var legacy = new MapControl { Source = new Source("s") };
            Assert.Equal(MapPresentationMode.Legacy, legacy.PresentationModeForTesting);
            Assert.Throws<InvalidOperationException>(() => legacy.CreatePresentationAdapterForTesting());
            legacy.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Fact]
    public async Task A3_A4_ApplyMapsAtomicSnapshotToOneMultiSourceSessionAndCorrectsEqualRevision()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(1, 2), 3.5),
                    new MapViewport(128, 96, 1.25));
                var older = model.Snapshot;
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);

                Assert.Equal(model.Snapshot.Revision, adapter.AcceptedRevision);
                Assert.Equal(2, adapter.BranchCount);
                Assert.Same(adapter.SessionForTesting, adapter.SessionForTesting);
                Assert.Equal(model.Snapshot.Camera.Center, control.Center);
                Assert.Equal(model.Snapshot.Camera.Zoom, control.Zoom);
                Assert.Equal(model.Snapshot.Viewport.Width, adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
                Assert.Equal(model.Snapshot.Viewport.Height, adapter.SessionViewportForTesting.Metrics.LogicalSize.Height);
                Assert.Equal(model.Snapshot.Viewport.DeviceScale, adapter.SessionViewportForTesting.Metrics.DeviceScale);
                Assert.True(adapter.IsInputEnabled);

                await adapter.ApplyAsync(older, CancellationToken.None);
                Assert.Equal(model.Snapshot.Revision, adapter.AcceptedRevision);

                var revision = model.Snapshot.Revision;
                control.Center = new LngLat(5, 6);
                await Eventually(() => control.Center == model.Snapshot.Camera.Center);
                Assert.Equal(revision, adapter.AcceptedRevision);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.True(adapter.IsStoppedForTesting);
                Assert.False(adapter.IsInputEnabled);
                Assert.Equal(0, setup.Sources.Sum(static source => source.DisposeCalls));
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A4_AdapterOwnedSessionMatchesDirectMultiSourcePointAndLineNormalization()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var collector = new LabelPathDiagnosticCollector();
            var sink = new DiagnosticSink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            var setup = CreateLabelContent(sink);
            Assert.Equal(["a-point", "b-line", "b-point", "a-line"],
                setup.Content.Style.Style.Layers.Select(static layer => layer.Id).ToArray());
            Assert.Equal(["a", "b", "b", "a"],
                setup.Content.Style.Style.Layers.Select(static layer => layer.SourceId).ToArray());
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(128, 128, 1));
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.BranchCount == 2);

                var ownedSession = (object)adapter.SessionForTesting;
                var directSession = CloneDirectMultiSourceSession(ownedSession);
                try
                {
                    var owned = await CaptureNormalizedFrameAsync(ownedSession);
                    var direct = await CaptureNormalizedFrameAsync(directSession);
                    Assert.True(owned.IsComplete);
                    Assert.True(owned.HasSharedLinePhase);
                    Assert.Equal(direct.IsComplete, owned.IsComplete);
                    Assert.Equal(direct.Items, owned.Items);
                    Assert.Equal(direct.PointWinners, owned.PointWinners);
                    Assert.True(owned.PointWinners.Count > 0, "Expected a non-empty global collision winner set.");
                    Assert.Contains(owned.PointWinners, static identity => identity.StartsWith("b:b-point:", StringComparison.Ordinal));
                    Assert.DoesNotContain(owned.PointWinners, static identity => identity.StartsWith("a:a-point:", StringComparison.Ordinal));
                    Assert.Contains(owned.PointWinners, static identity => identity.StartsWith("a:a-line:", StringComparison.Ordinal));
                    Assert.False(string.IsNullOrWhiteSpace(owned.LinePhaseIdentity));
                }
                finally
                {
                    await DisposeReflectedAsync(directSession);
                }
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A6_A7_DeterministicAdmissionRejectsEveryStaleIdentityAndOwnsEveryFrameExactlyOnce()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var model = default(MapModel);
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var contentA = CreateContent("a");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
                model.SetContent(contentA.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var revisionA = model.Snapshot.Revision;
                var bindingsA = contentA.Content.Sources.Select(static source => source.ResourceKey.BindingId).ToArray();

                var old = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 1), old));
                Assert.Equal(0, old.DisposeCountForTesting);

                var contentB = CreateContent("b");
                model.SetContent(contentB.Content);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.SessionGenerationForTesting > 0);
                var revisionB = model.Snapshot.Revision;
                Assert.Same(old, control.AdapterDrawOperationForTesting);

                var emptyPartial = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 0, 0, 2), emptyPartial));
                Assert.Equal(1, emptyPartial.DisposeCountForTesting);

                var firstPartial = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 3), firstPartial));
                Assert.Equal(1, old.DisposeCountForTesting);

                var richerPartial = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 2, 1, 4), richerPartial));
                Assert.Equal(1, firstPartial.DisposeCountForTesting);

                var complete = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 2, 1, 5), complete));
                Assert.Equal(1, richerPartial.DisposeCountForTesting);

                var regression = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 9, 9, 6), regression));
                Assert.Equal(1, regression.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                var oldRevision = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 7, snapshotRevision: revisionA), oldRevision));
                Assert.Equal(1, oldRevision.DisposeCountForTesting);
                Assert.Equal(revisionB, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);

                var oldBinding = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 8, bindingIds: bindingsA), oldBinding));
                Assert.Equal(1, oldBinding.DisposeCountForTesting);

                adapter.SetAttached(false);
                var detachedQueued = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 9), detachedQueued));
                Assert.Equal(1, detachedQueued.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                adapter.SetAttached(true);
                var reattachedLatest = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 10), reattachedLatest));
                Assert.Equal(1, complete.DisposeCountForTesting);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Equal(1, reattachedLatest.DisposeCountForTesting);

                var postNullQueued = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 11,
                        snapshotRevision: revisionB, bindingIds: contentB.Content.Sources.Select(static source => source.ResourceKey.BindingId).ToArray()),
                    postNullQueued));
                Assert.Equal(1, postNullQueued.DisposeCountForTesting);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A6_StaleAndPostStopInvalidationsAreRejectedBeforeUiDelivery()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(64, 64, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                Assert.Contains(
                    typeof(FrameDrawOperation).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                    constructor => constructor.GetParameters().Length == 1
                        && constructor.GetParameters()[0].ParameterType.FullName == "Mosaica.Hosting.Skia.MultiSourceMapFrame");
                var delivered = new List<Mosaica.Control.MapFrameInvalidatedEventArgs>();
                adapter.FrameInvalidated += (_, args) => delivered.Add(args);
                var generation = adapter.SessionGenerationForTesting;

                adapter.DeliverInvalidationForTesting(generation - 1, 0, 1);
                adapter.DeliverInvalidationForTesting(generation, 0, 2);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Single(delivered);
                Assert.Equal(model.Snapshot.Revision, delivered[0].Revision);
                Assert.Equal(2UL, delivered[0].Sequence);

                await model.StopAsync();
                adapter.DeliverInvalidationForTesting(generation, 0, 3);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Single(delivered);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A5_ReverseInputUsesOneSequenceSuppressesApplyAndExhaustionNeverWraps()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(100, 80, 1));
                var cameraEvents = new List<MapCameraRequestedEventArgs>();
                var viewportEvents = new List<MapViewportRequestedEventArgs>();
                var afterThrow = 0;
                adapter.CameraRequested += (_, args) => cameraEvents.Add(args);
                adapter.CameraRequested += (_, _) => throw new InvalidOperationException("isolated");
                adapter.CameraRequested += (_, _) => afterThrow++;
                adapter.ViewportRequested += (_, args) => viewportEvents.Add(args);
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);
                cameraEvents.Clear();
                viewportEvents.Clear();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.Empty(cameraEvents);
                Assert.Empty(viewportEvents);
                var sequenceBeforeInput = adapter.InputSequenceForTesting;

                control.Center = new LngLat(1, 0);
                adapter.RequestViewport(new MapViewport(101, 81, 1));
                await Eventually(() => model.Snapshot.CenterLongitudeForTesting() == 1 && model.Snapshot.Viewport.Width == 101);
                Assert.Equal(sequenceBeforeInput + 1, cameraEvents.Single().InputSequence);
                Assert.Equal(sequenceBeforeInput + 2, viewportEvents.Single().InputSequence);
                Assert.Equal(1, afterThrow);
                Assert.IsType<InvalidOperationException>(adapter.FaultForTesting);

                adapter.SetInputSequenceForTesting(ulong.MaxValue - 1);
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(2, 0), 2)));
                Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(3, 0), 2)));
                Assert.Equal(ulong.MaxValue, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A7_A8_DetachDoesNotStopModelAndControlFirstDisposeIsIdempotent()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("s");
            var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
            model.SetContent(setup.Content);
            await model.StartAsync();
            await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    adapter.ApplyAsync(model.Snapshot, cancellation.Token).AsTask());
            }
            window.Content = null;
            Assert.True(model.Snapshot.IsRunning);
            Assert.False(adapter.IsInputEnabled);
            Assert.True(adapter.IsSessionRunningForTesting);

            await control.DisposeAsync();
            await control.DisposeAsync();
            await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await model.DisposeAsync();
            Assert.Equal(MapPresentationMode.Disposed, control.PresentationModeForTesting);
            Assert.Equal(0, setup.Sources.Sum(static source => source.DisposeCalls));
            window.Close();
        });
    }

    [Fact]
    public async Task A6_A7_ContentReplacementAndDetachRetainOnlyTheLatestAdmissibleFrame()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var first = CreateContent("a");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(first.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 1);
                control.InvalidateVisual();
                await Eventually(() => control.AdapterDrawOperationForTesting is not null);
                var oldGeneration = adapter.SessionGenerationForTesting;

                var replacement = CreateContent("b");
                model.SetContent(replacement.Content);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.BranchCount == 1);
                Assert.True(adapter.SessionGenerationForTesting > oldGeneration);
                await Eventually(() => control.AdapterDrawOperationForTesting is not null);
                var replacementRetained = control.AdapterDrawOperationForTesting;

                window.Content = null;
                Assert.True(model.Snapshot.IsRunning);
                Assert.True(adapter.IsSessionRunningForTesting);
                Assert.Same(replacementRetained, control.AdapterDrawOperationForTesting);
                var delivered = 0;
                adapter.FrameInvalidated += (_, _) => delivered++;
                adapter.DeliverInvalidationForTesting(oldGeneration, 0, 100);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(0, delivered);

                window.Content = control;
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.True(adapter.IsInputEnabled);
                Assert.NotNull(control.AdapterDrawOperationForTesting);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Equal(0, adapter.BranchCount);
                Assert.Null(control.AdapterDrawOperationForTesting);

                await adapter.DisposeAsync();
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A8_StopThenStartRebuildsTheSameContentWithANewSessionGeneration()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                var firstGeneration = adapter.SessionGenerationForTesting;

                await model.StopAsync();
                Assert.Equal(0, adapter.BranchCount);
                Assert.False(adapter.IsInputEnabled);
                var stoppedGeneration = adapter.CurrentSessionGenerationForTesting;

                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                Assert.True(adapter.SessionGenerationForTesting > firstGeneration);
                Assert.Equal(stoppedGeneration + 2, adapter.SessionGenerationForTesting);

                const ulong injectedSequence = 4_294_967_000;
                var deliveredInjectedEvent = 0;
                adapter.FrameInvalidated += (_, args) =>
                {
                    if (args.Revision == model.Snapshot.Revision && args.Sequence == injectedSequence)
                        deliveredInjectedEvent++;
                };
                adapter.DeliverInvalidationForTesting(firstGeneration, 0, (long)injectedSequence);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(0, deliveredInjectedEvent);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A8_EqualRevisionRunningCorrectionRebuildsRetiredContent()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                var firstGeneration = adapter.SessionGenerationForTesting;

                await model.StopAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.False(model.Snapshot.IsRunning);
                Assert.Equal(0, adapter.BranchCount);
                var stoppedGeneration = adapter.CurrentSessionGenerationForTesting;

                var revision = model.Snapshot.Revision;
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                Assert.Equal(revision, adapter.AcceptedRevision);
                Assert.True(adapter.SessionGenerationForTesting > firstGeneration);
                Assert.Equal(stoppedGeneration + 2, adapter.SessionGenerationForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A5_ViewportFeedbackEmitsOnlyForAChangedAcceptedOrTentativeValue()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(100, 80, 1));
                var events = new List<MapViewportRequestedEventArgs>();
                adapter.ViewportRequested += (_, args) => events.Add(args);
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                events.Clear();
                var initialSequence = adapter.InputSequenceForTesting;

                control.Arrange(new Rect(0, 0, 100, 80));
                control.Arrange(new Rect(0, 0, 100, 80));
                Assert.Empty(events);
                Assert.Equal(initialSequence, adapter.InputSequenceForTesting);

                control.Arrange(new Rect(0, 0, 120, 90));
                Assert.Single(events);
                Assert.Equal(new MapViewport(120, 90, 1), events[0].Viewport);
                var changedSequence = adapter.InputSequenceForTesting;
                control.Arrange(new Rect(0, 0, 120, 90));
                Assert.Single(events);
                Assert.Equal(changedSequence, adapter.InputSequenceForTesting);

                Assert.True(adapter.RequestViewport(new MapViewport(120, 90, 1.5)));
                Assert.Equal(2, events.Count);
                Assert.False(adapter.RequestViewport(new MapViewport(120, 90, 1.5)));
                Assert.Equal(2, events.Count);

                adapter.SetAttached(false);
                Assert.False(adapter.RequestViewport(new MapViewport(130, 95, 1.5)));
                Assert.Equal(2, events.Count);
                adapter.SetAttached(true);
                control.UpdatePresentationViewportForTesting(new SizeD(120, 90), 1.5);
                Assert.Equal(2, events.Count);
                var reattachSequence = adapter.InputSequenceForTesting;
                control.UpdatePresentationViewportForTesting(new SizeD(130, 95), 1.5);
                Assert.Equal(3, events.Count);
                Assert.Equal(reattachSequence + 1, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A5_ActualPointerWheelAndLifecycleSuppressionUseOneAdapterSequence()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var cameraEvents = new List<MapCameraRequestedEventArgs>();
                adapter.CameraRequested += (_, args) => cameraEvents.Add(args);
                var before = adapter.InputSequenceForTesting;

                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                window.MouseDown(new Point(50, 50), MouseButton.Left);
                window.MouseMove(new Point(55, 60));
                window.MouseUp(new Point(55, 60), MouseButton.Left);
                Assert.True(cameraEvents.Count >= 2);
                Assert.Equal(before + (ulong)cameraEvents.Count, adapter.InputSequenceForTesting);
                Assert.Equal(cameraEvents.Select(static item => item.InputSequence).Order().ToArray(),
                    cameraEvents.Select(static item => item.InputSequence).ToArray());

                await model.StopAsync();
                var stoppedSequence = adapter.InputSequenceForTesting;
                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                control.Center = new LngLat(2, 2);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);

                adapter.SetAttached(false);
                control.Center = new LngLat(3, 3);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);
                await adapter.DisposeAsync();
                control.Center = new LngLat(4, 4);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);
                Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A5_AllCenterZoomIngressPathsAreReverseOnlyAndBoundsRollback()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var setup = CreateContent("s");
            var snapshot = await CreateRunningSnapshotAsync(
                setup.Content,
                new MapCamera(new LngLat(10, 20), 3),
                new MapViewport(80, 80, 1));
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            await Eventually(() => adapter.IsInputEnabled);
            var acceptedViewport = adapter.SessionViewportForTesting;
            var events = new List<MapCameraRequestedEventArgs>();
            adapter.CameraRequested += (_, args) => events.Add(args);

            control.Center = new LngLat(11, 20);
            control.Zoom = 3.25;
            control.SetValue(MapControl.CenterProperty, new LngLat(12, 20));
            control.SetValue(MapControl.ZoomProperty, 3.5);

            var source = new CameraBindingSource
            {
                Center = control.Center,
                Zoom = control.Zoom,
            };
            using var centerBinding = control.Bind(
                MapControl.CenterProperty,
                new Binding(nameof(CameraBindingSource.Center)) { Source = source, Mode = BindingMode.OneWay });
            using var zoomBinding = control.Bind(
                MapControl.ZoomProperty,
                new Binding(nameof(CameraBindingSource.Zoom)) { Source = source, Mode = BindingMode.OneWay });
            source.Center = new LngLat(13, 20);
            source.Zoom = 3.75;

            var centerAnimation = control.SetValue(
                MapControl.CenterProperty, new LngLat(14, 20), BindingPriority.Animation);
            var zoomAnimation = control.SetValue(MapControl.ZoomProperty, 4.0, BindingPriority.Animation);

            Assert.Equal(8, events.Count);
            Assert.Equal(Enumerable.Range(1, 8).Select(index => (ulong)index),
                events.Select(static item => item.InputSequence));
            Assert.Equal(acceptedViewport, adapter.SessionViewportForTesting);

            centerAnimation!.Dispose();
            zoomAnimation!.Dispose();
            var beforeApply = adapter.InputSequenceForTesting;
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            Assert.Equal(beforeApply, adapter.InputSequenceForTesting);
            Assert.Equal(snapshot.Camera.Center, control.Center);
            Assert.Equal(snapshot.Camera.Zoom, control.Zoom);

            Assert.Throws<InvalidOperationException>(() => control.MinimumZoom = 1);
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.MaximumZoomProperty, 20d));
            Assert.Equal(0, control.MinimumZoom);
            Assert.Equal(TileId.MaxZoomLevel, control.MaximumZoom);
            await control.DisposeAsync();
        });
    }

    [Fact]
    public async Task A5_UnclaimedAndVacantCameraAreTentativeUntilFirstAuthoritativeApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var unclaimed = new MapControl();
            var originalSessionViewport = unclaimed.Viewport;
            unclaimed.Center = new LngLat(30, 10);
            unclaimed.Zoom = 5;
            Assert.Equal(MapPresentationMode.Unclaimed, unclaimed.PresentationModeForTesting);
            Assert.Equal(originalSessionViewport, unclaimed.Viewport);
            var firstAdapter = unclaimed.CreatePresentationAdapterForTesting();
            Assert.Equal(0UL, firstAdapter.InputSequenceForTesting);
            await firstAdapter.DisposeAsync();

            unclaimed.Center = new LngLat(40, 15);
            unclaimed.SetValue(MapControl.ZoomProperty, 6d);
            Assert.Equal(MapPresentationMode.AdapterVacant, unclaimed.PresentationModeForTesting);
            Assert.Throws<InvalidOperationException>(() => unclaimed.MinimumZoom = 1);
            Assert.Throws<InvalidOperationException>(() => unclaimed.SetValue(MapControl.MaximumZoomProperty, 20d));
            Assert.Equal(0, unclaimed.MinimumZoom);
            Assert.Equal(TileId.MaxZoomLevel, unclaimed.MaximumZoom);

            var secondAdapter = unclaimed.CreatePresentationAdapterForTesting();
            secondAdapter.SetAttached(true);
            var reverseEvents = 0;
            secondAdapter.CameraRequested += (_, _) => reverseEvents++;
            Assert.Equal(0UL, secondAdapter.InputSequenceForTesting);
            var snapshot = await CreateRunningSnapshotAsync(
                CreateContent("s").Content,
                new MapCamera(new LngLat(-5, 7), 2),
                new MapViewport(80, 80, 1));
            await secondAdapter.ApplyAsync(snapshot, CancellationToken.None);
            await Eventually(() => secondAdapter.IsInputEnabled);
            Assert.Equal(new LngLat(-5, 7), unclaimed.Center);
            Assert.Equal(2, unclaimed.Zoom);
            Assert.Equal(0, reverseEvents);
            Assert.Equal(0UL, secondAdapter.InputSequenceForTesting);
            await unclaimed.DisposeAsync();
        });
    }

    [Fact]
    public async Task A5_AttachedUnclaimedCameraRemainsTentativeUntilAuthoritativeApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                Assert.Null(control.Source);
                Assert.Null(control.Style);
                Assert.Null(control.StyleRuntimeBinding);
                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

                var controllerViewport = control.Viewport;
                var submitCount = control.SubmitCount;
                var invalidateCount = control.InvalidateRequestCount;
                var refreshPending = control.IsAnimationFramePendingForTesting;
                control.Center = new LngLat(30, 10);
                control.Zoom = 5;

                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);
                Assert.Equal(controllerViewport, control.Viewport);
                Assert.Equal(submitCount, control.SubmitCount);
                Assert.Equal(invalidateCount, control.InvalidateRequestCount);
                Assert.Equal(refreshPending, control.IsAnimationFramePendingForTesting);

                var adapter = control.CreatePresentationAdapterForTesting();
                var reverseEvents = 0;
                adapter.CameraRequested += (_, _) => reverseEvents++;
                Assert.Equal(0UL, adapter.InputSequenceForTesting);

                var authoritative = new MapCamera(new LngLat(-5, 7), 2);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    authoritative,
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                Assert.Equal(authoritative.Center, control.Center);
                Assert.Equal(authoritative.Zoom, control.Zoom);
                Assert.Equal(0, reverseEvents);
                Assert.Equal(0UL, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void A5_TentativeCameraSynchronizesWhenLegacyIsClaimed()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            try
            {
                var center = new LngLat(30, 10);
                control.Center = center;
                control.Zoom = 5;
                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

                control.Source = new Source("legacy");

                Assert.Equal(MapPresentationMode.Legacy, control.PresentationModeForTesting);
                Assert.Equal(WebMercator.Project(center), control.Viewport.Camera.CenterWorld);
                Assert.Equal(5, control.Viewport.Camera.Zoom);
            }
            finally
            {
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public async Task A5_InputHandlerReentryUsesTheSameSequenceAndThrowDoesNotStopLaterHandlers()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var snapshot = await CreateRunningSnapshotAsync(
                CreateContent("s").Content,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            var cameraSequences = new List<ulong>();
            var viewportSequences = new List<ulong>();
            var reentered = false;
            var afterThrow = 0;
            adapter.CameraRequested += (_, args) =>
            {
                cameraSequences.Add(args.InputSequence);
                if (!reentered)
                {
                    reentered = true;
                    Assert.True(adapter.RequestViewport(new MapViewport(81, 82, 1.25)));
                }
            };
            adapter.CameraRequested += (_, _) => throw new InvalidOperationException("isolated handler");
            adapter.CameraRequested += (_, _) => afterThrow++;
            adapter.ViewportRequested += (_, args) => viewportSequences.Add(args.InputSequence);

            Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 2)));
            Assert.Equal([1UL], cameraSequences);
            Assert.Equal([2UL], viewportSequences);
            Assert.Equal(2UL, adapter.InputSequenceForTesting);
            Assert.Equal(1, afterThrow);
            Assert.IsType<InvalidOperationException>(adapter.FaultForTesting);
            await control.DisposeAsync();
        });
    }

    [Fact]
    public async Task A8_AllDisposeWaitersShareCleanupAndCallbackReentryDoesNotDeadlock()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reentrantCompleted = false;
            adapter.BeforeSessionDisposeForTesting = async () =>
            {
                await adapter.DisposeAsync();
                reentrantCompleted = true;
                barrierEntered.TrySetResult();
                await releaseBarrier.Task;
            };

            var first = adapter.DisposeAsync().AsTask();
            await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = adapter.DisposeAsync().AsTask();
            var third = Task.Run(async () => await adapter.DisposeAsync());
            Assert.True(reentrantCompleted);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(third.IsCompleted);

            releaseBarrier.TrySetResult();
            await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            await adapter.DisposeAsync();
            await control.DisposeAsync();
        });
    }

    [Fact]
    public async Task A8_ControlAndModelDisposeWaitForTheSameAdapterCleanup()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(80, 80, 1));
            var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.BeforeSessionDisposeForTesting = () =>
            {
                barrierEntered.TrySetResult();
                return releaseBarrier.Task;
            };

            var controlDispose = control.DisposeAsync().AsTask();
            await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var modelDispose = model.DisposeAsync().AsTask();
            Assert.False(controlDispose.IsCompleted);
            Assert.False(modelDispose.IsCompleted);

            releaseBarrier.TrySetResult();
            await Task.WhenAll(controlDispose, modelDispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MapPresentationMode.Disposed, control.PresentationModeForTesting);
            await control.DisposeAsync();
            await model.DisposeAsync();
        });
    }

    [Fact]
    public async Task A8_StaleFrameIsDisposedExactlyOnceOutsideTheAdapterGateWithReentry()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                var disposeObserverCalls = 0;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    adapter.StopAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
                };
                adapter.RejectedFrameDisposeObserverForTesting = () =>
                {
                    disposeObserverCalls++;
                    Assert.False(adapter.IsGateEnteredForTesting);
                    Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 1)));
                    Assert.True(Task.Run(() => adapter.RequestViewport(new MapViewport(81, 81, 1)))
                        .Wait(TimeSpan.FromSeconds(5)));
                };

                await Eventually(() =>
                {
                    adapter.TryAcquireAndDisposeFrameForTesting();
                    return disposeObserverCalls == 1;
                });

                Assert.Equal(1, adapter.LastRejectedFrameDisposeCountForTesting);
                Assert.Equal(1, disposeObserverCalls);
                Assert.Equal(0, adapter.BranchCount);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task A8_ContentRetiredAfterFrameAcquisitionIsDisposedExactlyOnceOutsideTheAdapterGate()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var camera = new MapCamera(new LngLat(0, 0), 1);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    camera,
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                var disposeObserverCalls = 0;
                adapter.AfterFrameAcquiredForTesting = adapter.RetireAcceptedContentForTesting;
                adapter.RejectedFrameDisposeObserverForTesting = () =>
                {
                    disposeObserverCalls++;
                    Assert.False(adapter.IsGateEnteredForTesting);
                    Assert.Equal(camera.Center, control.Center);
                    Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 1)));
                    Assert.True(Task.Run(() => adapter.RequestViewport(new MapViewport(81, 81, 1)))
                        .Wait(TimeSpan.FromSeconds(5)));
                };

                await Eventually(() =>
                {
                    adapter.TryAcquireAndDisposeFrameForTesting();
                    return disposeObserverCalls == 1;
                });

                Assert.Equal(1, adapter.LastRejectedFrameDisposeCountForTesting);
                Assert.Equal(1, disposeObserverCalls);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void P2_LegacyPropertiesRejectNullAndNonNullSettersAfterAdapterClaim()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("s");

            Assert.Throws<InvalidOperationException>(() => control.Source = setup.Sources[0]);
            Assert.Throws<InvalidOperationException>(() => control.Style = setup.Content.Style.Style);
            Assert.Throws<InvalidOperationException>(() => control.StyleRuntimeBinding = setup.Content.RuntimeBinding);
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.SourceProperty, null));
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.StyleProperty, null));
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.StyleRuntimeBindingProperty, null));
            Assert.Null(control.Source);
            Assert.Null(control.Style);
            Assert.Null(control.StyleRuntimeBinding);
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);

            adapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Throws<InvalidOperationException>(() => control.Source = null);
            Assert.Throws<InvalidOperationException>(() => control.Style = null);
            Assert.Throws<InvalidOperationException>(() => control.StyleRuntimeBinding = null);
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    private static Setup CreateLabelContent(IRuntimeDiagnosticSink? diagnosticSink = null)
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a-point","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24}},
              {"id":"b-line","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"B","text-font":["Test"],"text-size":24}},
              {"id":"b-point","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"point","text-field":"B","text-font":["Test"],"text-size":24}},
              {"id":"a-line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"A","text-font":["Test"],"text-size":24}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: diagnosticSink);
        var payload = MixedMvtTile();
        var sources = new[] { new Source("a", payload), new Source("b", payload) };
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller,
            Inputs())).ToArray();
        return new Setup(new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            runtime,
            [MapAssetBinding.CreateCaller(
                AttributionResourceKind.Glyphs,
                "opaque/{fontstack}/{range}.pbf",
                "opaque/{fontstack}/{range}.pbf",
                AttributionResourceOriginKind.Caller,
                Inputs())],
            AttributionPolicy.RequireResolved), sources);
    }

    private static object CloneDirectMultiSourceSession(object template)
    {
        var type = template.GetType();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        object Field(string name) => type.GetField(name, flags)!.GetValue(template)!;
        var direct = Activator.CreateInstance(
            type,
            flags,
            binder: null,
            args: [Field("_viewport"), null, null, null, null],
            culture: null)!;
        var snapshots = (Array)Field("_bindings");
        var setContent = type.GetMethod("SetContent", flags)!;
        var bindingType = setContent.GetParameters()[2].ParameterType.GetGenericArguments()[0];
        var bindings = Array.CreateInstance(bindingType, snapshots.Length);
        for (var index = 0; index < snapshots.Length; index++)
        {
            var snapshot = snapshots.GetValue(index)!;
            var snapshotType = snapshot.GetType();
            var identity = snapshotType.GetProperty("Identity", flags)!.GetValue(snapshot);
            var source = snapshotType.GetProperty("OriginalSource", flags)!.GetValue(snapshot);
            bindings.SetValue(Activator.CreateInstance(bindingType, [identity, source]), index);
        }
        setContent.Invoke(
            direct,
            [Field("_style"), Field("_runtimeBinding"), bindings]);
        type.GetMethod("Start", flags)!.Invoke(direct, null);
        return direct;
    }

    private static async Task<NormalizedFrame> CaptureNormalizedFrameAsync(object session)
    {
        var type = session.GetType();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var monitoring = (Task)type.GetProperty("BranchMonitoringCompletionForTesting", flags)!.GetValue(session)!;
        await monitoring.WaitAsync(TimeSpan.FromSeconds(5));
        var acquire = type.GetMethod("TryAcquireFrame", flags)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var frame = acquire.Invoke(session, null);
            if (frame is null)
            {
                await Task.Delay(10, timeout.Token);
                continue;
            }
            try
            {
                var frameType = frame.GetType();
                var isComplete = (bool)frameType.GetProperty("IsComplete", flags)!.GetValue(frame)!;
                var items = ((IEnumerable)frameType.GetProperty("Items", flags)!.GetValue(frame)!)
                    .Cast<object>()
                    .Select(item =>
                    {
                        var itemType = item.GetType();
                        var layer = itemType.GetProperty("DocumentLayerIndex", flags)!.GetValue(item);
                        var key = itemType.GetProperty("Key", flags)!.GetValue(item)!;
                        var source = key.GetType().GetProperty("Source", flags)!.GetValue(key)!;
                        var sourceId = source.GetType().GetProperty("SourceId", flags)!.GetValue(source);
                        return $"{layer}:{sourceId}";
                    })
                    .ToArray();
                var plan = frameType.GetProperty("LabelPlanForTesting", flags)!.GetValue(frame)!;
                var placements = (IEnumerable)plan.GetType().GetProperty("Placements", flags)!.GetValue(plan)!;
                var winners = placements.Cast<object>()
                    .SelectMany(placement => ((IEnumerable)placement.GetType()
                        .GetProperty("DiagnosticLabels", flags)!.GetValue(placement)!).Cast<object>())
                    .Select(trace => trace.GetType().GetProperty("CompositeIdentity", flags)!.GetValue(trace))
                    .Where(static identity => identity is not null)
                    .Select(identity =>
                    {
                        var source = identity!.GetType().GetProperty("Source", flags)!.GetValue(identity)!;
                        var prepared = identity.GetType().GetProperty("Prepared", flags)!.GetValue(identity)!;
                        return $"{source.GetType().GetProperty("SourceId", flags)!.GetValue(source)}:" +
                               $"{prepared.GetType().GetProperty("StyleLayerId", flags)!.GetValue(prepared)}:" +
                               $"{prepared.GetType().GetProperty("FeatureStableOrdinal", flags)!.GetValue(prepared)}";
                    })
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                var lineToken = type.GetProperty("CurrentLinePhaseTokenForTesting", flags)!.GetValue(session);
                var lineTokenIdentity = lineToken is null
                    ? null
                    : Convert.ToString(lineToken.GetType().GetProperty("Identity", flags)?.GetValue(lineToken), System.Globalization.CultureInfo.InvariantCulture)
                        ?? lineToken.ToString();
                if (isComplete)
                {
                    return new NormalizedFrame(isComplete, items, winners, lineToken is not null, lineTokenIdentity);
                }
            }
            finally
            {
                ((IDisposable)frame).Dispose();
            }
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task DisposeReflectedAsync(object session)
    {
        var method = session.GetType().GetMethod("DisposeAsync", BindingFlags.Instance | BindingFlags.Public)!;
        await (ValueTask)method.Invoke(session, null)!;
    }

    private static byte[] MixedMvtTile() => MvtTile(
        "land", 512,
        MvtFeature(2, [MoveTo(1), ZigZag(10), ZigZag(64), LineTo(1), ZigZag(492), ZigZag(0)]),
        MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(400)]));

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features) { Tag(layer, 2, 2); Bytes(layer, feature); }
        Tag(layer, 5, 0); Varint(layer, extent);
        Tag(layer, 15, 0); Varint(layer, 2);
        var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0); Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>(); foreach (var value in geometry) Varint(packed, value);
        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static byte[] GlyphPbf(params uint[] ids)
    {
        var stack = new List<byte>();
        Tag(stack, 1, 2); Bytes(stack, Encoding.UTF8.GetBytes("Test"));
        foreach (var id in ids)
        {
            var glyph = new List<byte>();
            Tag(glyph, 1, 0); Varint(glyph, id);
            Tag(glyph, 2, 2); Bytes(glyph, [255, 255, 255, 255]);
            Tag(glyph, 3, 0); Varint(glyph, 2);
            Tag(glyph, 4, 0); Varint(glyph, 2);
            Tag(glyph, 7, 0); Varint(glyph, 2);
            Tag(stack, 3, 2); Bytes(stack, glyph.ToArray());
        }
        var root = new List<byte>(); Tag(root, 1, 2); Bytes(root, stack.ToArray());
        return root.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void Tag(List<byte> output, int field, int wireType) =>
        Varint(output, (ulong)((field << 3) | wireType));
    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (ulong)value.Length); output.AddRange(value);
    }
    private static void Varint(List<byte> output, ulong value)
    {
        while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; }
        output.Add((byte)value);
    }

    private static Setup CreateContent(params string[] ids)
    {
        var sourceJson = string.Join(',', ids.Select(id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layerJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}"));
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes($"{{\"version\":8,\"sources\":{{{sourceJson}}},\"layers\":[{layerJson}]}}"),
            new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var sources = ids.Select(id => new Source(id)).ToArray();
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller,
            Inputs())).ToArray();
        var content = new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            runtime,
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
        return new Setup(content, sources);
    }

    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];

    private static async Task<MapSnapshot> CreateRunningSnapshotAsync(
        MapContent content,
        MapCamera camera,
        MapViewport viewport)
    {
        await using var adapter = new SnapshotAdapter();
        await using var model = new MapModel(adapter, camera, viewport);
        model.SetContent(content);
        await model.StartAsync();
        return model.Snapshot;
    }

    private static FrameDrawOperation EmptyAdapterOperation() => new(
        new ViewportSnapshot(
            new CameraState(new WorldXY(0.5, 0.5), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(80, 80), 1)),
        Array.Empty<FrameDrawItem>(),
        Array.Empty<PreparedTileLease<SkiaPreparedTile>>());

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed record Setup(MapContent Content, Source[] Sources);
    private sealed record NormalizedFrame(
        bool IsComplete,
        IReadOnlyList<string> Items,
        IReadOnlyList<string> PointWinners,
        bool HasSharedLinePhase,
        string? LinePhaseIdentity);

    private sealed class DiagnosticSink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    private sealed class CameraBindingSource : INotifyPropertyChanged
    {
        private LngLat _center;
        private double _zoom;

        public LngLat Center
        {
            get => _center;
            set { _center = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Center))); }
        }

        public double Zoom
        {
            get => _zoom;
            set { _zoom = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Zoom))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Source(string id, byte[]? payload = null) : IMvtTileSource, IAsyncDisposable
    {
        internal int DisposeCalls;
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(payload is null
                ? MvtFetchResult.FromNoData(tile, NoDataReason.NotFound)
                : MvtFetchResult.FromData(tile, payload));
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class FoundGlyphResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(GlyphPbf(65, 66)));

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}

internal static class D1SnapshotTestExtensions
{
    internal static double CenterLongitudeForTesting(this MapSnapshot snapshot) => snapshot.Camera.Center.Longitude;
}
