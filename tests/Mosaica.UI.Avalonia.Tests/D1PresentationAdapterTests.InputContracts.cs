using System.Text;
using System.Collections.Concurrent;
using System.Collections;
using System.Reflection;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class AvaloniaOverlayPresentationTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_A8_OverlayOnlyUpdateReplacesPassWithoutFreshTileSubmissionAndRetainsMap()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, Camera(), new MapViewport(80, 80, 1));
            model.SetContent(CreateContent("source"));
            await model.StartAsync();
            await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
            Assert.Null(control.AdapterOverlayOperationForTesting);
            model.AddOverlay(new MapMarker("first", default, Red));
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);

            var retainedMap = await D1PresentationAdapterTests.AcquireContractOperation();
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(true, 1, 0, 1),
                retainedMap,
                model.Snapshot.Attribution));
            var first = control.AdapterOverlayOperationForTesting!;
            var generation = adapter.SessionGenerationForTesting;
            var submission = adapter.SessionSubmissionRevisionForTesting;

            model.UpdateOverlay(new MapMarker("first", new LngLat(1, 0), Red));
            await Eventually(() => control.AdapterOverlayOperationForTesting?.SnapshotRevision == model.Snapshot.Revision);

            Assert.NotSame(first, control.AdapterOverlayOperationForTesting);
            Assert.Equal(1, first.DisposeCountForTesting);
            Assert.Same(retainedMap, control.AdapterDrawOperationForTesting);
            Assert.Equal(0, retainedMap.DisposeCountForTesting);
            Assert.Equal(generation, adapter.SessionGenerationForTesting);
            Assert.Equal(submission, adapter.SessionSubmissionRevisionForTesting);

            await control.DisposeAsync();
        });
    }
}

public sealed partial class D1AttributionPresentationTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_A10_AttributionTracksBlankAndDisplayedFrameRevisionAcrossTransitions()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
            adapter.SetAttached(true);
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            var events = new List<AttributionSnapshot>();
            control.AttributionSnapshotChanged += (_, args) => events.Add(args.Current);

            model.SetContent(CreateContent("a", Entry("a", "credit-a")));
            await model.StartAsync();
            var a = model.Snapshot;
            await Eventually(() => control.CurrentAttribution?.Revision == a.Revision);
            Assert.Same(a.Attribution, control.CurrentAttribution);
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(true, 1, 0, 1),
                await D1PresentationAdapterTests.AcquireContractOperation(),
                a.Attribution));

            model.SetContent(CreateContent("b", Entry("b", "credit-b")));
            var b = model.Snapshot;
            await Eventually(() => adapter.AcceptedRevision == b.Revision);
            Assert.Same(a.Attribution, control.CurrentAttribution);
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(false, 1, 0, 2),
                await D1PresentationAdapterTests.AcquireContractOperation(),
                b.Attribution));
            Assert.Same(b.Attribution, control.CurrentAttribution);

            var eventCount = events.Count;
            await adapter.ApplyAsync(b, CancellationToken.None);
            Assert.Equal(eventCount, events.Count);

            model.SetContent(CreateContent("c", Entry("c", "credit-c")));
            var c = model.Snapshot;
            await Eventually(() => adapter.AcceptedRevision == c.Revision);
            Assert.Same(b.Attribution, control.CurrentAttribution);
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(true, 0, 0, 3),
                await D1PresentationAdapterTests.AcquireContractOperation(),
                c.Attribution));
            Assert.Same(c.Attribution, control.CurrentAttribution);

            await adapter.StopAsync(CancellationToken.None);
            Assert.Same(c.Attribution, control.CurrentAttribution);
            Assert.Null(control.AdapterDrawOperationForTesting);
            await adapter.ApplyAsync(c, CancellationToken.None);
            Assert.Same(c.Attribution, control.CurrentAttribution);
            Assert.Null(control.AdapterDrawOperationForTesting);

            model.SetContent(null);
            var empty = model.Snapshot;
            await Eventually(() => control.CurrentAttribution?.Revision == empty.Revision);
            Assert.Same(empty.Attribution, control.CurrentAttribution);
            Assert.Empty(empty.Attribution.Entries);
            Assert.Null(control.AdapterDrawOperationForTesting);
            var stale = await D1PresentationAdapterTests.AcquireContractOperation();
            Assert.False(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(true, 1, 0, 4, snapshotRevision: c.Revision),
                stale,
                c.Attribution));
            Assert.Equal(1, stale.DisposeCountForTesting);

            var retained = control.CurrentAttribution;
            eventCount = events.Count;
            await adapter.DisposeAsync();
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            Assert.Same(retained, control.CurrentAttribution);
            Assert.Equal(eventCount, events.Count);

            var recreated = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
            recreated.SetAttached(true);
            await recreated.ApplyAsync(c, CancellationToken.None);
            Assert.Same(c.Attribution, control.CurrentAttribution);
            Assert.Null(control.AdapterDrawOperationForTesting);
            await recreated.DisposeAsync();
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_A10_InvisibleVacantAndBlankPresentationsCannotActivateRetiredLinks()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            async Task Exercise(bool makeVacant)
            {
                var control = new MapControl();
                var window = new Window { Width = 140, Height = 80, Content = control };
                var adapter = control.CreatePresentationAdapterForTesting();
                window.Show();
                try
                {
                    adapter.SetAttached(true);
                    await using var model = new MapModel(
                        adapter,
                        new MapCamera(new LngLat(0, 0), 2),
                        new MapViewport(140, 80, 1));
                    model.SetContent(CreateContent("a", Entry("a", "credit", Link("credit"))));
                    await model.StartAsync();
                    await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                    Assert.True(control.AdmitAdapterFrameForTesting(
                        adapter.CreateFrameIdentityForTesting(true, 1, 0, long.MaxValue),
                        await D1PresentationAdapterTests.AcquireContractOperation(),
                        model.Snapshot.Attribution));
                    using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                    var oldTarget = Assert.Single(control.AttributionHitTargetsForTesting).Bounds.Center;
                    var launches = 0;
                    control.AttributionLauncherForTesting = _ =>
                    {
                        launches++;
                        return Task.FromResult(true);
                    };

                    if (makeVacant)
                    {
                        await adapter.DisposeAsync();
                        Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
                    }
                    else
                    {
                        model.SetContent(null);
                        await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                    }

                    Assert.Empty(control.AttributionHitTargetsForTesting);
                    Assert.False(control.TryActivateAttributionAtForTesting(oldTarget));
                    Assert.Equal(0, launches);
                }
                finally
                {
                    window.Close();
                    await control.DisposeAsync();
                }
            }

            await Exercise(makeVacant: true);
            await Exercise(makeVacant: false);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_A13_HostProvidedSuppressesOnlyBuiltInVisualAndRejectsInvalidMode()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
            window.Show();
            try
            {
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                model.SetContent(CreateContent("a", Entry("a", "credit", Link("credit"))));
                await model.StartAsync();
                await Eventually(() => control.CurrentAttribution is not null);
                var current = control.CurrentAttribution;
                var revision = model.Snapshot.Revision;

                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Single(control.AttributionHitTargetsForTesting);
                control.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Empty(control.AttributionHitTargetsForTesting);
                Assert.Same(current, control.CurrentAttribution);
                Assert.Equal(revision, model.Snapshot.Revision);

                var eventRevisions = new List<ulong>();
                control.AttributionSnapshotChanged += (_, args) => eventRevisions.Add(args.Current.Revision);
                model.SetContent(CreateContent("b", Entry("b", "new credit", Link("credit"))));
                var replacement = model.Snapshot;
                await Eventually(() => adapter.AcceptedRevision == replacement.Revision);
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 1, 0, long.MaxValue),
                    await D1PresentationAdapterTests.AcquireContractOperation(),
                    replacement.Attribution));
                Assert.Same(replacement.Attribution, control.CurrentAttribution);
                Assert.Contains(replacement.Revision, eventRevisions);
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Empty(control.AttributionHitTargetsForTesting);
                Assert.False(Enum.GetNames<AttributionDisplayMode>().Contains("Hidden", StringComparer.Ordinal));
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    control.AttributionDisplayMode = (AttributionDisplayMode)99);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }
}

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task LiveInput_AdmissionTraceKeepsReasonOrderAndOnlyChecksLiveCandidates() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var setting = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
            try
            {
                await using var control = new MapControl();
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(80, 80, 1));
                model.SetContent(CreateContent("s4-admission").Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var initial = model.Snapshot;
                var partial = adapter.CreateFrameIdentityForTesting(false, 2, 1, 10);
                await using var notAdapter = new MapControl();
                await using var disposed = new MapControl();
                var disposedAdapter = disposed.CreatePresentationAdapterForTesting();

                Check(notAdapter, partial, initial, FrameTraceReason.NotAdapter, FrameTraceReason.NotAdapter, 0);
                // During shutdown _disposed is already true, but the trace
                // collector hasn't been dumped and retired yet.
                var finishDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposedAdapter.BeforeSessionDisposeForTesting = () => finishDispose.Task;
                ValueTask shutdown = default;
                try
                {
                    shutdown = disposed.DisposeAsync();
                    Check(disposed, partial, initial, FrameTraceReason.Disposed, FrameTraceReason.Disposed, 0);
                }
                finally
                {
                    finishDispose.SetResult();
                    await shutdown;
                    disposedAdapter.BeforeSessionDisposeForTesting = null;
                }
                Check(control, partial with { SessionGeneration = partial.SessionGeneration - 1 },
                    initial, FrameTraceReason.Stale, FrameTraceReason.Stale, 1);
                Check(control, partial with { ItemCount = 0, LabelPlacementCount = 0 },
                    initial, FrameTraceReason.Current, FrameTraceReason.IncompleteEmpty, 1);
                Check(control, partial, initial, FrameTraceReason.Current, FrameTraceReason.Admitted, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(partial, await D1PresentationAdapterTests.AcquireContractOperation()));

                var overlayOnly = MapSnapshot.Create(initial.Revision + 1, initial.IsRunning, initial.Camera,
                    initial.Viewport, initial.Content, initial.VisibleSourceIds, initial.Attribution, initial.Overlays);
                Check(control, partial with { SnapshotRevision = overlayOnly.Revision }, overlayOnly,
                    FrameTraceReason.NotCheckedOverlay, FrameTraceReason.OverlayOnly, 0);
                Check(control, partial, initial, FrameTraceReason.Current, FrameTraceReason.InvalidationNotNewer, 1);
                Check(control, partial with { InvalidationSequence = 11 }, initial,
                    FrameTraceReason.Current, FrameTraceReason.NotRicher, 1);
                var complete = partial with { IsComplete = true, InvalidationSequence = 11 };
                Check(control, complete, initial, FrameTraceReason.Current, FrameTraceReason.Admitted, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(complete, await D1PresentationAdapterTests.AcquireContractOperation()));

                var revision = model.SetCamera(new MapCamera(new LngLat(12, 0), 1));
                await Eventually(() => adapter.AcceptedRevision == revision);
                var newer = adapter.CreateFrameIdentityForTesting(false, 3, 1, 12);
                Check(control, newer, model.Snapshot, FrameTraceReason.Current, FrameTraceReason.CompleteRetained, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(newer, await D1PresentationAdapterTests.AcquireContractOperation()));
            }
            finally
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", setting);
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public void LiveInput_A2_ModeExclusivityVacantRecreateAndCanonicalBoundsAreExact()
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

            first.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            var tentative = new LngLat(11, 21);
            control.Center = tentative;
            var second = control.CreatePresentationAdapterForTesting();
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
            second.DisposeAsync().AsTask().GetAwaiter().GetResult();
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();

            // C1: non-default bounds no longer block adapter mode; the adapter
            // records the effective range for the model it will be bound to.
            var bounded = new MapControl { MinimumZoom = 1 };
            var boundedAdapter = bounded.CreatePresentationAdapterForTesting();
            Assert.Equal(MapZoomRange.Normalize(1, TileId.MaxZoomLevel),
                ((IMapZoomRangeInputAdapter)boundedAdapter).ZoomRangeInput.Requested);
            boundedAdapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            bounded.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_A6_A7_DeterministicAdmissionRejectsEveryStaleIdentityAndOwnsEveryFrameExactlyOnce()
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

                var old = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 1), old));
                Assert.Equal(0, old.DisposeCountForTesting);

                var contentB = CreateContent("b");
                model.SetContent(contentB.Content);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.SessionGenerationForTesting > 0);
                var revisionB = model.Snapshot.Revision;
                Assert.Same(old, control.AdapterDrawOperationForTesting);

                var emptyPartial = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 0, 0, 2), emptyPartial));
                Assert.Equal(1, emptyPartial.DisposeCountForTesting);

                var firstPartial = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 3), firstPartial));
                Assert.Equal(1, old.DisposeCountForTesting);

                var richerPartial = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 2, 1, 4), richerPartial));
                Assert.Equal(1, firstPartial.DisposeCountForTesting);

                var complete = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 2, 1, 5), complete));
                Assert.Equal(1, richerPartial.DisposeCountForTesting);

                var regression = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 9, 9, 6), regression));
                Assert.Equal(1, regression.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                var oldRevision = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 7, snapshotRevision: revisionA), oldRevision));
                Assert.Equal(1, oldRevision.DisposeCountForTesting);
                Assert.Equal(revisionB, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);

                var oldBinding = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 8, bindingIds: bindingsA), oldBinding));
                Assert.Equal(1, oldBinding.DisposeCountForTesting);

                adapter.SetAttached(false);
                var detachedQueued = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 9), detachedQueued));
                Assert.Equal(1, detachedQueued.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                adapter.SetAttached(true);
                var reattachedLatest = await D1PresentationAdapterTests.AcquireContractOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 10), reattachedLatest));
                Assert.Equal(1, complete.DisposeCountForTesting);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Equal(1, reattachedLatest.DisposeCountForTesting);

                var postNullQueued = await D1PresentationAdapterTests.AcquireContractOperation();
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
    public async Task LiveInput_A6_FrameDrawOwnershipAlwaysInvokesCustomSinkOnSuccess()
    {
        var operation = await D1PresentationAdapterTests.AcquireContractOperation();
        var sink = new CapturingCustomSink();
        try
        {
            FrameDrawOwnership.Transfer(operation, sink.Accept, operation.Dispose);

            Assert.Equal(1, sink.AcceptCount);
            Assert.Equal(1, sink.CapturedCount);
            Assert.Equal(0, operation.DisposeCountForTesting);
        }
        finally
        {
            operation.Dispose();
        }
    }

    // Admission tests supply candidate metadata separately. Give every candidate
    // its own real frame so a rejection or replacement must release its owner.
    internal static async Task<FrameDrawOperation> AcquireContractOperation()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        BindContract(session, CreatePixelContent("candidate", "#ff0000", "credit"));
        session.Start();
        var frame = await CompleteContractFrame(session);
        return new FrameDrawOperation(frame);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(2, 10, 12)]
    public Task LiveInput_MapAndFollowingSiblingShareScaledCanvas(int dpi, int left, int top) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { AttributionDisplayMode = AttributionDisplayMode.HostProvided, Width = 64, Height = 64 };
            var adapter = control.CreatePresentationAdapterForTesting();
            var host = new Canvas();
            Canvas.SetLeft(control, left);
            Canvas.SetTop(control, top);
            host.Children.Add(control);
            host.Children.Add(new Border { Width = 6, Height = 6, Background = Brushes.Blue });
            var size = left == 0 ? 64 : 100;
            var window = new Window { Width = size, Height = size, Content = host };
            await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(64, 64, dpi));
            try
            {
                window.Show();
                window.SetRenderScaling(dpi);
                model.SetContent(CreatePixelContent("canvas", "#ff0000", "credit").Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    return ContainsColor(pixels, IsRed);
                });
                using var frame = window.CaptureRenderedFrame();
                using var bitmap = Decode(frame);
                Assert.Equal(size * dpi, bitmap.Width);
                Assert.Equal(size * dpi, bitmap.Height);
                Assert.True(IsBlue(bitmap.GetPixel(2 * dpi, 2 * dpi)));
                var x = (left + 32) * dpi;
                var y = (top + 32) * dpi;
                Assert.True(IsRed(bitmap.GetPixel(x, y)), $"center {bitmap.GetPixel(x, y)}, red rows {string.Join(",", RedRowsAtX(bitmap, x))}");
                Assert.False(IsRed(bitmap.GetPixel(x, y - 9 * dpi)));
                Assert.False(IsRed(bitmap.GetPixel(x, y + 9 * dpi)));
                if (left > 0)
                {
                    Assert.False(IsRed(bitmap.GetPixel((left - 1) * dpi, y)));
                    Assert.False(IsRed(bitmap.GetPixel((left + 65) * dpi, y)));
                }
                var before = control.RenderPassCountForTesting;
                var invalidations = control.InvalidateRequestCount;
                model.SetCamera(new MapCamera(new LngLat(0, 10), 0));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    return adapter.AcceptedRevision == model.Snapshot.Revision && !IsRed(pixels.GetPixel(x, y))
                        && ContainsColor(pixels, IsRed);
                });
                Assert.True(control.RenderPassCountForTesting > before);
                Assert.True(control.InvalidateRequestCount > invalidations);
            }
            finally { window.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public Task LiveInput_ZeroBoundsOrNoContentLeavesOnlyBackground(int size) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { Width = size, Height = size };
            var adapter = control.CreatePresentationAdapterForTesting();
            var extent = Math.Max(1, size);
            var window = new Window { Width = extent, Height = extent, Content = control, Background = Brushes.Blue };
            await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(extent, extent, 1));
            try
            {
                window.Show();
                if (size == 0) model.SetContent(CreatePixelContent("zero", "#ff0000", "credit").Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                using var capture = window.CaptureRenderedFrame();
                using var pixels = Decode(capture);
                Assert.Equal(size, control.Bounds.Width);
                Assert.Equal(size, control.Bounds.Height);
                Assert.Equal(extent, pixels.Width);
                Assert.Equal(extent, pixels.Height);
                Assert.True(IsBlue(pixels.GetPixel(0, 0)));
                Assert.False(ContainsColor(pixels, IsRed));
                Assert.Null(control.AdapterDrawOperationForTesting);
            }
            finally { window.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, 0.25)]
    [InlineData(-1, -0.25)]
    [InlineData(.5, .25)]
    [InlineData(-.5, -.25)]
    [InlineData(1, .1)]
    public Task LiveInput_AccumulatedWheelPreservesAnchorAtNativeAndControlLimits(double delta, double change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { MaximumZoom = 14 + Math.Abs(change) };
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, new MapCamera(default, 14), new MapViewport(100, 100, 1));
            model.SetContent(CreatePixelContent("native", "#ff0000", "credit", pyramid: new TilePyramidSpec(0, 14, true)).Content);
            await model.StartAsync();
            await Eventually(() => adapter.IsInputEnabled);
            var before = model.Snapshot;
            var sequence = adapter.InputSequenceForTesting;
            var pointer = new Point(32, 65);
            var anchor = new ScreenPoint(pointer.X, pointer.Y);
            var original = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(anchor);
            if (Math.Abs(delta) < 1)
            {
                Assert.True(control.ApplyWheelForTesting(delta, pointer));
                Assert.Same(before, model.Snapshot);
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
            }
            Assert.True(control.ApplyWheelForTesting(delta, pointer));
            var after = model.Snapshot;
            Assert.Equal(14 + change, after.Camera.Zoom, 10);
            Assert.Equal(sequence + 1, adapter.InputSequenceForTesting);
            var actual = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Unproject(anchor);
            Assert.Equal(original.X, actual.X, 6);
            Assert.Equal(original.Y, actual.Y, 6);
            if (change > 0)
            {
                control.ApplyWheelForTesting(1, pointer);
                Assert.Equal(after.Camera, model.Snapshot.Camera);
                Assert.Equal(after.Revision, model.Snapshot.Revision);
            }
            await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
            var targets = Assert.Single(adapter.SessionForTesting.BranchesForTesting).Targets;
            Assert.NotEmpty(targets);
            Assert.All(targets, p => Assert.Equal(Math.Min(14, (int)Math.Floor(after.Camera.Zoom)), p.Tile.Z));
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveInput_OverzoomReusesNativeTilesAndSwitchesPyramid()
    {
        static ViewportSnapshot At(double zoom) => new(new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        await using var session = new MultiSourceMapSession(At(14));
        var setup = CreatePixelContent("low", "#ff0000", "credit", pyramid: new TilePyramidSpec(0, 14, true));
        var source = Assert.Single(setup.Sources);
        // Leave the gate open so every fetch is counted, including fetches from a new branch.
        source.HoldAllTiles();
        source.ReleaseHeldTile();
        BindContract(session, setup);
        session.Start();
        using var initial = await CompleteContractFrame(session);
        var fetches = Volatile.Read(ref source.GatedFetches);
        Assert.True(fetches > 0);
        foreach (var zoom in new[] { 14.25, 16, 18, 16 })
        {
            session.SetViewport(At(zoom));
            using var frame = await CompleteContractFrame(session);
            Assert.Equal(zoom, frame.Viewport.Camera.Zoom);
            Assert.NotEmpty(frame.Items);
            Assert.All(frame.Items, item => Assert.Equal(14, item.Placement.Tile.Z));
            Assert.Equal(fetches, Volatile.Read(ref source.GatedFetches));
        }
        BindContract(session, CreatePixelContent("lower", "#0000ff", "credit", pyramid: new TilePyramidSpec(0, 10, true)));
        using var replacement = await CompleteContractFrame(session);
        Assert.Equal(16, replacement.Viewport.Camera.Zoom);
        Assert.NotEmpty(replacement.Items);
        Assert.All(replacement.Items, item => Assert.Equal(10, item.Placement.Tile.Z));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task LiveInput_ReadyThenStopDrainsMonitorAndRejectsLateNotice() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(128, 128, 1));
            var setup = CreatePixelContent("ready", "#ff0000", "credit");
            var source = Assert.Single(setup.Sources);
            source.HoldAllTiles();
            var session = adapter.SessionForTesting;
            var delivered = new ConcurrentQueue<Mosaica.Control.MapFrameInvalidatedEventArgs>();
            adapter.FrameInvalidated += (_, e) => delivered.Enqueue(e);
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && source.GatedFetches > 0);
                var generation = adapter.SessionGenerationForTesting;
                var submission = adapter.SessionSubmissionRevisionForTesting;
                var revision = model.Snapshot.Revision;
                await Eventually(() => !session.IsInvalidationDispatcherRunningForTesting);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                    global::Avalonia.Threading.DispatcherPriority.Background);
                var startupSequence = checked((ulong)session.InvalidationSequence);

                source.ReleaseHeldTile();
                await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !session.IsInvalidationDispatcherRunningForTesting
                    && session.LiveBranchMonitorCountForTesting == 0);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                    global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(submission, session.SubmissionRevision);
                Assert.Contains(delivered, notice => notice.Revision == revision && notice.Sequence > startupSequence);
                using var frame = await CompleteContractFrame(session);
                Assert.NotEmpty(frame.Items);
                Assert.Equal(submission, frame.SubmissionRevision);
                await adapter.StopAsync(CancellationToken.None);
                var invalidations = control.InvalidateRequestCount;
                var stopped = adapter.SessionSubmissionRevisionForTesting;
                adapter.DeliverInvalidationForTesting(generation, submission, 4_000_000_000);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                    global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.DoesNotContain(delivered, notice => notice.Sequence == 4_000_000_000UL);
                Assert.Equal(invalidations, control.InvalidateRequestCount);
                Assert.Equal(stopped, adapter.SessionSubmissionRevisionForTesting);
                Assert.Equal(0, adapter.SessionForTesting.LiveBranchMonitorCountForTesting);
            }
            finally { source.ReleaseHeldTile(); }
        });
}
