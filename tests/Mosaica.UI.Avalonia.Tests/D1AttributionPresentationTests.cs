using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed partial class D1AttributionPresentationTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_AttributionTracksBlankAndDisplayedFrameRevisionAcrossTransitions()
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
                EmptyAdapterOperation(),
                a.Attribution));

            model.SetContent(CreateContent("b", Entry("b", "credit-b")));
            var b = model.Snapshot;
            await Eventually(() => adapter.AcceptedRevision == b.Revision);
            Assert.Same(a.Attribution, control.CurrentAttribution);
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(false, 1, 0, 2),
                EmptyAdapterOperation(),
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
                EmptyAdapterOperation(),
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
            var stale = EmptyAdapterOperation();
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
    public async Task A10_InvisibleVacantAndBlankPresentationsCannotActivateRetiredLinks()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            async Task Exercise(bool makeVacant)
            {
                var control = new MapControl();
                var window = new Window { Width = 140, Height = 80, Content = control };
                window.Show();
                try
                {
                    var adapter = control.CreatePresentationAdapterForTesting();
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
                        EmptyAdapterOperation(),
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
    public async Task A11_DefaultOverlayStaysFrontmostAndRetainsStateAcrossSurfaceTransitions()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2.25),
                    new MapViewport(100, 80, 1));
                model.SetContent(CreateContent("a", Entry("a", "plain credit", Link("credit"))));
                await model.StartAsync();
                await Eventually(() => control.CurrentAttribution is not null
                    && control.AdapterDrawOperationForTesting is not null);

                // An opaque map overlay covers the whole viewport. Attribution
                // must remain visible above the composition child, not merely be
                // reported last by the old UI-only stage observer.
                model.AddOverlay(new MapMarker("under-credit", new LngLat(0, 0),
                    new MapOverlayColor(0, 255, 0, 255), diameter: 4096));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.CompositionPacketForTesting?.Overlay?.Overlays.Count == 1;
                });

                var stages = new List<string>();
                MapControl.AttributionRenderStageObserverForTesting = stages.Add;
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Contains("attribution", stages);
                AssertAttributionAboveMap(control, window);
                Assert.Single(control.AttributionHitTargetsForTesting);
                var current = control.CurrentAttribution;

                control.Center = new LngLat(1, 1);
                control.Zoom = 2.5;
                Assert.Equal("plain credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                stages.Clear();
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Contains("attribution", stages);
                AssertAttributionAboveMap(control, window);
                Assert.Single(control.AttributionHitTargetsForTesting);
                current = control.CurrentAttribution;

                window.Content = null;
                Assert.Same(current, control.CurrentAttribution);
                window.Content = control;
                Assert.Same(current, control.CurrentAttribution);
                stages.Clear();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Contains("attribution", stages);
                AssertAttributionAboveMap(control, window);
                Assert.Single(control.AttributionHitTargetsForTesting);

                control.Width = 0;
                control.Height = 0;
                control.Arrange(new Rect(0, 0, 0, 0));
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                control.Width = 100;
                control.Height = 80;
                control.Arrange(new Rect(0, 0, 100, 80));
                stages.Clear();
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Contains("attribution", stages);
                AssertAttributionAboveMap(control, window);
                Assert.Single(control.AttributionHitTargetsForTesting);
                Assert.Equal("plain credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_LoadingAndRecoverableSourceFailureRetainOverlayAndHitTargets()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 160, Height = 80, Content = control };
            window.Show();
            var blocking = new BlockingSource("b");
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(160, 80, 1));
                model.SetContent(CreateContent("a", Entry("a", "credit-a", Link("credit-a"))));
                await model.StartAsync();
                await Eventually(() => control.CurrentAttribution is not null
                    && control.AdapterDrawOperationForTesting is not null);
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var a = control.CurrentAttribution;
                var target = Assert.Single(control.AttributionHitTargetsForTesting).Bounds.Center;
                var launches = 0;
                control.AttributionLauncherForTesting = _ =>
                {
                    launches++;
                    return Task.FromResult(true);
                };

                model.SetContent(CreateContent("b", Entry("b", "credit-b", Link("credit-b")), blocking));
                await Eventually(() => blocking.FetchCount > 0 && adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Same(a, control.CurrentAttribution);
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal("credit-a", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                Assert.Single(control.AttributionHitTargetsForTesting);
                Assert.True(control.TryActivateAttributionAtForTesting(target));
                await Eventually(() => launches == 1);
            }
            finally
            {
                blocking.Release();
                window.Close();
                await control.DisposeAsync();
            }

            var errorControl = new MapControl();
            var errorWindow = new Window { Width = 160, Height = 80, Content = errorControl };
            errorWindow.Show();
            var throwing = new ThrowingSource("error");
            try
            {
                var adapter = errorControl.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(160, 80, 1));
                model.SetContent(CreateContent(
                    "error",
                    Entry("error", "error credit", Link("credit")),
                    throwing));
                await model.StartAsync();
                await Eventually(() => throwing.FetchCount > 0 && errorControl.CurrentAttribution is not null);
                using (var frame = errorWindow.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal("error credit", Assert.Single(errorControl.CurrentAttribution!.Entries).DisplayText);
                var errorTarget = Assert.Single(errorControl.AttributionHitTargetsForTesting);
                var launches = 0;
                errorControl.AttributionLauncherForTesting = _ =>
                {
                    launches++;
                    return Task.FromResult(true);
                };
                Assert.True(errorControl.TryActivateAttributionAtForTesting(errorTarget.Bounds.Center));
                await Eventually(() => launches == 1);
                Assert.True(adapter.IsSessionRunningForTesting);
            }
            finally
            {
                errorWindow.Close();
                await errorControl.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A15_P9_2_PendingContentRetainsAcceptedAtomicTupleUntilReplacement()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            var blocking = new BlockingSource("b");
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                model.SetContent(CreateContent("a", Entry("a", "credit-a")));
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.AdapterDrawOperationForTesting is not null);

                model.AddOverlay(new MapMarker(
                    "a-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                var acceptedA = model.Snapshot;
                await Eventually(() => adapter.AcceptedRevision == acceptedA.Revision
                    && control.AdapterDrawOperationForTesting is not null
                    && control.AdapterOverlayOperationForTesting is not null);

                var oldOperation = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                var oldIdentityNullable = control.AdapterFrameIdentityForTesting;
                Assert.True(oldIdentityNullable.HasValue);
                var oldIdentity = oldIdentityNullable.Value;
                var oldAttribution = Assert.IsType<AttributionSnapshot>(control.CurrentAttribution);
                var oldOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                var oldContent = adapter.SnapshotForTesting!.Content;
                Assert.NotNull(oldContent);
                var oldBindingId = Assert.Single(oldIdentity.BindingIds);
                Assert.Equal("a-overlay", Assert.Single(oldOverlay.CapturedOverlays).Id);
                Assert.Equal("credit-a", Assert.Single(oldAttribution.Entries).DisplayText);

                model.SetContent(CreateContent("b", Entry("b", "credit-b"), blocking));
                model.ReplaceOverlays([
                    new MapMarker(
                        "b-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                var pending = model.Snapshot;
                await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => adapter.SnapshotForTesting?.Revision == pending.Revision);

                // The session has rebound to B, but its candidate is blocked.
                // Every column of the accepted A tuple must remain together;
                // in particular B's attribution/overlay must not be mixed into
                // A's visible base/presentation.
                Assert.Same(oldOperation, control.AdapterDrawOperationForTesting);
                Assert.Same(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(oldAttribution, control.CurrentAttribution);
                Assert.Same(oldOverlay, control.AdapterOverlayOperationForTesting);
                Assert.Same(oldContent, acceptedA.Content);
                Assert.Equal(oldBindingId, Assert.Single(oldIdentity.BindingIds));
                Assert.Equal("a-overlay", Assert.Single(oldOverlay.CapturedOverlays).Id);
                Assert.Equal("credit-a", Assert.Single(oldAttribution.Entries).DisplayText);

                // Detach while B is still pending.  The operation is retired,
                // but reattach must rebuild from accepted A, never desired B.
                adapter.SetAttached(false);
                Assert.Null(control.AdapterOverlayOperationForTesting);
                adapter.SetAttached(true);
                Assert.Equal(
                    "a-overlay",
                    control.AdapterOverlayOperationForTesting?.CapturedOverlays.SingleOrDefault()?.Id);

                blocking.Release();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { } identity
                        && identity.SnapshotRevision == pending.Revision
                        && control.AdapterOverlayOperationForTesting?.CapturedOverlays.SingleOrDefault()?.Id == "b-overlay"
                        && ReferenceEquals(control.CurrentAttribution, pending.Attribution)
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-b";
                });

                var replacement = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var replacementIdentityNullable = control.AdapterFrameIdentityForTesting;
                Assert.True(replacementIdentityNullable.HasValue);
                var replacementIdentity = replacementIdentityNullable.Value;
                var replacementOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                Assert.NotSame(oldOperation, replacement);
                Assert.NotSame(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.NotEqual(oldBindingId, Assert.Single(replacementIdentity.BindingIds));
                Assert.NotSame(oldAttribution, control.CurrentAttribution);
                Assert.NotSame(oldOverlay, replacementOverlay);
                Assert.Equal("b-overlay", Assert.Single(replacementOverlay.CapturedOverlays).Id);
                Assert.Equal("credit-b", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
            }
            finally
            {
                blocking.Release();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_P9_2_InitialPendingContentHidesOverlayUntilCandidateAccepted()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            var blocking = new BlockingSource("initial");
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                model.SetContent(CreateContent("initial", Entry("initial", "credit-initial"), blocking));
                model.AddOverlay(new MapMarker(
                    "initial-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                await model.StartAsync();
                await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Null(control.AdapterFrameIdentityForTesting);
                Assert.Null(control.AdapterOverlayOperationForTesting);
                Assert.Equal("credit-initial", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);

                blocking.Release();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null
                        && control.AdapterOverlayOperationForTesting?.CapturedOverlays.SingleOrDefault()?.Id == "initial-overlay";
                });
            }
            finally
            {
                blocking.Release();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_P9_2_OverlayOnlyRenderRetainsFrameOwnerLifetimeIdentityAndSession()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                model.SetContent(CreateContent("overlay-frame", Entry("overlay-frame", "credit")));
                model.AddOverlay(new MapMarker(
                    "overlay-a",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null
                        && control.AdapterFrameLifetimeForTesting is not null
                        && control.AdapterOverlayOperationForTesting?.CapturedOverlays.SingleOrDefault()?.Id == "overlay-a";
                });

                var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                var oldIdentity = Assert.IsType<AdapterFrameIdentity>(control.AdapterFrameIdentityForTesting);
                var oldSnapshot = Assert.IsType<MapSnapshot>(control.AdapterAcceptedSnapshotForTesting);
                var oldOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                var oldGeneration = adapter.SessionGenerationForTesting;
                var oldSubmission = adapter.SessionSubmissionRevisionForTesting;

                var replacementRevision = model.ReplaceOverlays([
                    new MapMarker(
                        "overlay-b",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                await Eventually(() => adapter.SnapshotForTesting?.Revision == replacementRevision
                    && control.AdapterOverlayOperationForTesting?.SnapshotRevision == replacementRevision);

                var replacementOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                Assert.NotSame(oldOverlay, replacementOverlay);
                Assert.Equal(1, oldOverlay.DisposeCountForTesting);
                Assert.Same(oldOwner, control.AdapterDrawOperationForTesting);
                Assert.Same(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
                Assert.NotSame(oldSnapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Equal("overlay-b", Assert.Single(replacementOverlay.CapturedOverlays).Id);
                Assert.Equal(oldGeneration, adapter.SessionGenerationForTesting);
                Assert.Equal(oldSubmission, adapter.SessionSubmissionRevisionForTesting);

                // Exercise the real visual-tree render after the overlay-only
                // invalidation.  The same retained tuple must remain visible.
                control.InvalidateVisual();
                using (var rendered = window.CaptureRenderedFrame()) Assert.NotNull(rendered);

                // Probe the exact candidate shape that can be produced when a
                // frame was acquired before an overlay-only snapshot update:
                // newer SnapshotRevision, but the same session/submission/
                // invalidation/binding identity and unchanged map inputs.
                var churnRevision = model.ReplaceOverlays([
                    new MapMarker(
                        "overlay-c",
                        new LngLat(2, 2),
                        new MapOverlayColor(20, 180, 80, 255),
                        diameter: 8),
                ]);
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                var overlayCandidateIdentity = oldIdentity with
                {
                    SnapshotRevision = churnRevision,
                };
                Assert.False(control.CanAdmitAdapterFrameForTesting(
                    overlayCandidateIdentity,
                    model.Snapshot));

                Assert.Same(oldOwner, control.AdapterDrawOperationForTesting);
                Assert.Same(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Equal(oldGeneration, adapter.SessionGenerationForTesting);
                Assert.Equal(oldSubmission, adapter.SessionSubmissionRevisionForTesting);
                var churnOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                Assert.NotSame(replacementOverlay, churnOverlay);
                Assert.Equal(1, replacementOverlay.DisposeCountForTesting);
                Assert.Equal("overlay-c", Assert.Single(churnOverlay.CapturedOverlays).Id);
                Assert.Equal(churnRevision, churnOverlay.SnapshotRevision);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_P9_2_RenderStageObserverTerminalReentryBalancesAttributionAndAllowsLaterCandidate()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            MapModel? model = null;
            var previousObserver = MapControl.AttributionRenderStageObserverForTesting;
            var events = new List<ulong>();
            var observerEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var observerCalls = 0;
            ulong replacementRevision = 0;
            ulong terminalRevision = 0;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                control.AttributionSnapshotChanged += (_, args) => events.Add(args.Current.Revision);
                model.SetContent(CreateContent("observer-a", Entry("observer-a", "credit-a")));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-a";
                });

                var replacement = CreateContent("observer-b", Entry("observer-b", "credit-b"));
                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    if (stage != "map-labels"
                        || replacementRevision == 0
                        || control.AdapterFrameIdentityForTesting?.SnapshotRevision != replacementRevision
                        || Interlocked.CompareExchange(ref observerCalls, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        terminalRevision = model.SetContent(null);
                        var terminal = model.Snapshot;
                        adapter.ApplyAsync(terminal, CancellationToken.None)
                            .AsTask().GetAwaiter().GetResult();
                        Assert.Null(control.AdapterDrawOperationForTesting);
                        Assert.Null(control.AdapterOverlayOperationForTesting);
                        Assert.Null(control.AdapterFrameIdentityForTesting);
                        Assert.Empty(control.CurrentAttribution?.Entries ?? Array.Empty<AttributionEntry>());
                        Assert.Equal(0, control.AttributionNotificationCountForTesting);
                        Assert.Equal(0, control.AttributionCommitDepthForTesting);
                        observerEntered.TrySetResult(true);
                    }
                    catch (Exception exception)
                    {
                        observerEntered.TrySetException(exception);
                    }
                };
                replacementRevision = model.SetContent(replacement);

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return observerEntered.Task.IsCompleted;
                });
                await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, observerCalls);
                Assert.DoesNotContain(replacementRevision, events);
                Assert.Contains(terminalRevision, events);
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Null(control.AdapterOverlayOperationForTesting);
                Assert.Null(control.AdapterFrameIdentityForTesting);
                Assert.Equal(0, control.AttributionNotificationCountForTesting);
                Assert.Equal(0, control.AttributionCommitDepthForTesting);

                var followup = CreateContent("observer-c", Entry("observer-c", "credit-c"));
                var followupRevision = model.SetContent(followup);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == followupRevision
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-c";
                });
                Assert.Equal(1, events.Count(revision => revision == followupRevision));
                Assert.Equal(0, control.AttributionNotificationCountForTesting);
                Assert.Equal(0, control.AttributionCommitDepthForTesting);
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = previousObserver;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_P9_2_RenderStageObserverDetachRestoresAcceptedTupleAndReattachesOverlay()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            MapModel? model = null;
            var blocking = new BlockingSource("detach-b");
            var previousObserver = MapControl.AttributionRenderStageObserverForTesting;
            var observerEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var observerCalls = 0;
            FrameDrawOperation? acceptedAOwner = null;
            AcceptedFrameLifetime? acceptedALifetime = null;
            AdapterFrameIdentity acceptedAIdentity = default;
            MapSnapshot? acceptedASnapshot = null;
            AttributionSnapshot? acceptedAAttribution = null;
            OverlayDrawOperation? acceptedAOverlay = null;
            FrameDrawOperation? candidateBOwner = null;
            AcceptedFrameLifetime? candidateBLifetime = null;
            OverlayDrawOperation? candidateBOverlay = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(120, 80, 1));
                model.SetContent(CreateContent("detach-a", Entry("detach-a", "credit-a")));
                model.AddOverlay(new MapMarker(
                    "detach-a-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null
                        && control.AdapterOverlayOperationForTesting?.CapturedOverlays
                            .SingleOrDefault()?.Id == "detach-a-overlay";
                });

                acceptedAOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                acceptedALifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                acceptedAIdentity = Assert.IsType<AdapterFrameIdentity>(control.AdapterFrameIdentityForTesting);
                acceptedASnapshot = Assert.IsType<MapSnapshot>(control.AdapterAcceptedSnapshotForTesting);
                acceptedAAttribution = Assert.IsType<AttributionSnapshot>(control.CurrentAttribution);
                acceptedAOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);

                var replacement = CreateContent("detach-b", Entry("detach-b", "credit-b"), blocking);
                model.SetContent(replacement);
                model.ReplaceOverlays([
                    new MapMarker(
                        "detach-b-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    if (stage != "map-labels"
                        || control.AdapterFrameIdentityForTesting is null
                        || control.AdapterFrameIdentityForTesting == acceptedAIdentity
                        || control.AdapterOverlayOperationForTesting?.CapturedOverlays
                            .SingleOrDefault()?.Id != "detach-b-overlay"
                        || Interlocked.CompareExchange(ref observerCalls, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        candidateBOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                        candidateBLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                        candidateBOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);

                        adapter.SetAttached(false);

                        Assert.Same(acceptedAOwner, control.AdapterDrawOperationForTesting);
                        Assert.Same(acceptedALifetime, control.AdapterFrameLifetimeForTesting);
                        Assert.Equal(acceptedAIdentity, control.AdapterFrameIdentityForTesting);
                        Assert.Same(acceptedASnapshot, control.AdapterAcceptedSnapshotForTesting);
                        Assert.Same(acceptedAAttribution, control.CurrentAttribution);
                        Assert.Null(control.AdapterOverlayOperationForTesting);
                        observerEntered.TrySetResult(true);
                    }
                    catch (Exception exception)
                    {
                        observerEntered.TrySetException(exception);
                    }
                };
                blocking.Release();

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return observerEntered.Task.IsCompleted;
                });
                await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(1, observerCalls);
                Assert.Equal(1, candidateBOwner!.DisposeCountForTesting);
                Assert.True(candidateBLifetime!.IsRetiredForTesting);
                Assert.Equal(1, candidateBOverlay!.DisposeCountForTesting);
                Assert.Equal(1, acceptedAOverlay!.DisposeCountForTesting);
                Assert.Equal(0, acceptedAOwner!.DisposeCountForTesting);
                Assert.False(acceptedALifetime!.IsRetiredForTesting);

                adapter.SetAttached(true);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterOverlayOperationForTesting?.SnapshotRevision == acceptedASnapshot!.Revision
                        && control.AdapterOverlayOperationForTesting?.CapturedOverlays
                            .SingleOrDefault()?.Id == "detach-a-overlay";
                });
                var reattachedOverlay = Assert.IsType<OverlayDrawOperation>(control.AdapterOverlayOperationForTesting);
                Assert.NotSame(acceptedAOverlay, reattachedOverlay);
                Assert.Equal(acceptedASnapshot!.Revision, reattachedOverlay.SnapshotRevision);
                Assert.Equal("detach-a-overlay", Assert.Single(reattachedOverlay.CapturedOverlays).Id);
                Assert.Same(acceptedAOwner, control.AdapterDrawOperationForTesting);
                Assert.Same(acceptedALifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(acceptedAIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(acceptedASnapshot, control.AdapterAcceptedSnapshotForTesting);
            }
            finally
            {
                blocking.Release();
                MapControl.AttributionRenderStageObserverForTesting = previousObserver;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_OverlayUsesPlainTextOrderedLinksAndContainsLauncherOutcomes()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 180, Height = 80, Content = control };
            window.Show();
            try
            {
                var first = Link("<b>one</b>", "https://example.test/one");
                var second = Link("two", "https://example.test/two");
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(180, 80, 1));
                model.SetContent(CreateContent("a", Entry("a", "<b>one</b> & two", first, second)));
                await model.StartAsync();
                await Eventually(() => control.CurrentAttribution is not null);
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);

                Assert.Equal(
                    new[] { first.Uri, second.Uri },
                    control.AttributionHitTargetsForTesting.Select(static target => target.Uri));
                Assert.Equal("<b>one</b> & two", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);

                var launched = new List<Uri>();
                control.AttributionLauncherForTesting = uri =>
                {
                    launched.Add(uri);
                    return Task.FromResult(false);
                };
                foreach (var target in control.AttributionHitTargetsForTesting)
                    Assert.True(control.TryActivateAttributionAtForTesting(target.Bounds.Center));
                await Eventually(() => launched.Count == 2);
                Assert.Equal(new[] { first.Uri, second.Uri }, launched);

                control.AttributionLauncherForTesting = _ => throw new InvalidOperationException("launcher fault");
                Assert.True(control.TryActivateAttributionAtForTesting(
                    control.AttributionHitTargetsForTesting[0].Bounds.Center));
                await Eventually(() => control.AttributionFaultForTesting is InvalidOperationException);
                Assert.NotNull(control.CurrentAttribution);
                Assert.Throws<ArgumentException>(() => new AttributionLink(
                    AttributionLinkKind.Provider,
                    "http",
                    new Uri("http://example.test")));
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_HostProvidedSuppressesOnlyBuiltInVisualAndRejectsInvalidMode()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 120, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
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
                    EmptyAdapterOperation(),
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

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_EventFollowsPropertyOnUiThreadAndIsolatesReentryAndExceptions()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(control.CreatePresentationAdapter());
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            var ordered = new List<string>();
            control.AttributionSnapshotChanged += (_, args) =>
            {
                Assert.True(global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
                Assert.Same(args.Current, control.CurrentAttribution);
                ordered.Add("first");
                control.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
            };
            control.AttributionSnapshotChanged += (_, _) => throw new InvalidOperationException("isolated");
            control.AttributionSnapshotChanged += (_, _) => ordered.Add("last");

            model.SetContent(CreateContent("a", Entry("a", "credit")));
            await model.StartAsync();
            await Eventually(() => ordered.Count == 2);
            Assert.Equal(new[] { "first", "last" }, ordered);
            Assert.IsType<InvalidOperationException>(control.AttributionFaultForTesting);

            var count = ordered.Count;
            await model.StopAsync();
            Assert.Equal(count, ordered.Count);
            await model.StartAsync();
            await Eventually(() => adapter.IsSessionRunningForTesting);
            Assert.Equal(count, ordered.Count);
            Assert.Equal(new[] { "first", "last" }, ordered);

            var current = control.CurrentAttribution;
            count = ordered.Count;
            await adapter.DisposeAsync();
            Assert.Same(current, control.CurrentAttribution);
            Assert.Equal(count, ordered.Count);
            var recreated = control.CreatePresentationAdapterForTesting();
            await recreated.ApplyAsync(model.Snapshot, CancellationToken.None);
            Assert.Same(current, control.CurrentAttribution);
            Assert.Equal(count, ordered.Count);
            await recreated.DisposeAsync();
            await control.DisposeAsync();
            Assert.Same(current, control.CurrentAttribution);
            Assert.Equal(count, ordered.Count);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_AttributionNotificationsAreNonReentrantFifoAndSurviveDeferredBlankDispose()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var snapshotAdapter = new SnapshotAdapter();
            await using var snapshotModel = new MapModel(
                snapshotAdapter,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            snapshotModel.SetContent(CreateContent("a", Entry("a", "credit-a")));
            await snapshotModel.StartAsync();
            var a = snapshotModel.Snapshot;
            snapshotModel.SetContent(CreateContent("b", Entry("b", "credit-b")));
            var b = snapshotModel.Snapshot;
            snapshotModel.SetContent(null);
            var blank = snapshotModel.Snapshot;

            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var order = new List<string>();
            control.AttributionSnapshotChanged += (_, args) =>
            {
                order.Add("h1:" + args.Current.Revision);
                if (ReferenceEquals(args.Current, a.Attribution))
                    adapter.ApplyAsync(b, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            };
            control.AttributionSnapshotChanged += (_, args) => order.Add("h2:" + args.Current.Revision);

            await adapter.ApplyAsync(a, CancellationToken.None);
            Assert.Equal(
                new[] { $"h1:{a.Revision}", $"h2:{a.Revision}", $"h1:{b.Revision}", $"h2:{b.Revision}" },
                order);

            var deferred = new MapControl();
            var deferredEvents = new List<ulong>();
            deferred.AttributionSnapshotChanged += (_, args) => deferredEvents.Add(args.Current.Revision);
            deferred.SetCurrentAttributionForTesting(a.Attribution, deferNotification: true);
            deferred.SetCurrentAttributionForTesting(blank.Attribution, deferNotification: false);
            await deferred.DisposeAsync();
            await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
            Assert.Equal(new[] { a.Revision, blank.Revision }, deferredEvents);
            Assert.Same(blank.Attribution, deferred.CurrentAttribution);

            await adapter.DisposeAsync();
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_DirectPropertyReentryPreservesPropertyAndEventCommitOrder()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var snapshotAdapter = new SnapshotAdapter();
            await using var snapshotModel = new MapModel(
                snapshotAdapter,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            snapshotModel.SetContent(CreateContent("a", Entry("a", "credit-a")));
            await snapshotModel.StartAsync();
            var a = snapshotModel.Snapshot;
            snapshotModel.SetContent(CreateContent("b", Entry("b", "credit-b")));
            var b = snapshotModel.Snapshot;

            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var properties = new List<ulong>();
            var events = new List<ulong>();
            control.PropertyChanged += (_, args) =>
            {
                if (args.Property != MapControl.CurrentAttributionProperty) return;
                var revision = control.CurrentAttribution!.Revision;
                properties.Add(revision);
                if (revision == a.Revision)
                    adapter.ApplyAsync(b, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            };
            control.AttributionSnapshotChanged += (_, args) => events.Add(args.Current.Revision);

            await adapter.ApplyAsync(a, CancellationToken.None);
            Assert.Equal(new[] { a.Revision, b.Revision }, properties);
            Assert.Equal(new[] { a.Revision, b.Revision }, events);
            Assert.Same(b.Attribution, control.CurrentAttribution);

            await adapter.DisposeAsync();
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_DirectPropertyCallbackFaultIsBoundedAndEventQueueStillDrains()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var snapshotAdapter = new SnapshotAdapter();
            await using var model = new MapModel(
                snapshotAdapter,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            model.SetContent(CreateContent("property-fault", Entry("property-fault", "credit")));
            await model.StartAsync();

            var control = new MapControl();
            var events = 0;
            control.PropertyChanged += (_, args) =>
            {
                if (args.Property == MapControl.CurrentAttributionProperty)
                    throw new InvalidOperationException("property observer fault");
            };
            control.AttributionSnapshotChanged += (_, _) => events++;

            var attribution = model.Snapshot.Attribution;
            var exception = Record.Exception(() =>
                control.SetCurrentAttributionForTesting(attribution, deferNotification: false));
            Assert.Null(exception);
            Assert.Same(attribution, control.CurrentAttribution);
            Assert.Equal(1, events);
            Assert.IsType<InvalidOperationException>(control.AttributionFaultForTesting);

            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionAttributionCallbacksKeepFirstFaultAndRetireOldOwner()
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
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(80, 80, 1));
                model.SetContent(CreateContent("production-callback-old", Entry("old", "old credit")));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting is not null;
                });

                var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                Assert.False(oldOwner.ExecutionStartedForTesting);

                var propertyFault = new InvalidOperationException("production property fault");
                var eventFault = new ArgumentException("production event fault");
                var propertySawRetiredOwner = false;
                var eventTail = 0;
                ulong targetRevision = 0;
                control.PropertyChanged += (_, args) =>
                {
                    if (args.Property != MapControl.CurrentAttributionProperty
                        || control.CurrentAttribution?.Revision != targetRevision) return;
                    propertySawRetiredOwner = oldOwner.DisposeCountForTesting == 1;
                    throw propertyFault;
                };
                control.AttributionSnapshotChanged += (_, args) =>
                {
                    if (args.Current.Revision == targetRevision) throw eventFault;
                };
                control.AttributionSnapshotChanged += (_, args) =>
                {
                    if (args.Current.Revision == targetRevision) eventTail++;
                };

                model.SetContent(CreateContent("production-callback-new", Entry("new", "new credit")));
                targetRevision = model.Snapshot.Revision;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == targetRevision;
                });
                await Eventually(() => eventTail == 1);

                Assert.True(propertySawRetiredOwner);
                Assert.Same(propertyFault, control.AttributionFaultForTesting);
                Assert.NotSame(eventFault, control.AttributionFaultForTesting);
                Assert.Equal(1, oldOwner.DisposeCountForTesting);
                await Eventually(() => oldLifetime.IsFrameDisposedForTesting);
                Assert.Same(model.Snapshot.Attribution, control.CurrentAttribution);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    private static void AssertAttributionAboveMap(MapControl control, Window window)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        using var stream = new MemoryStream();
        frame.Save(stream, global::Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        using var bitmap = global::SkiaSharp.SKBitmap.Decode(stream)!;
        Assert.Equal(global::SkiaSharp.SKColors.Lime, bitmap.GetPixel(5, 5));
        var target = Assert.Single(control.AttributionHitTargetsForTesting);
        var x = Math.Clamp((int)target.Bounds.Center.X, 0, bitmap.Width - 1);
        var y = Math.Clamp((int)target.Bounds.Center.Y, 0, bitmap.Height - 1);
        Assert.NotEqual(global::SkiaSharp.SKColors.Lime, bitmap.GetPixel(x, y));
        Assert.InRange(target.Bounds.Center.X, 0, control.Bounds.Width);
        Assert.InRange(target.Bounds.Center.Y, 0, control.Bounds.Height);
        var launched = false;
        control.AttributionLauncherForTesting = uri =>
        {
            Assert.Equal(target.Uri, uri);
            launched = true;
            return Task.FromResult(true);
        };
        try
        {
            Assert.True(control.TryActivateAttributionAtForTesting(target.Bounds.Center));
            Assert.True(launched);
            Assert.Same(control, control.InputHitTest(new Point(5, 5)));
        }
        finally { control.AttributionLauncherForTesting = null; }
    }

    private static AttributionEntry Entry(string provider, string text, params AttributionLink[] links) =>
        new(provider, text, links);

    private static AttributionLink Link(string label, string uri = "https://example.test/") =>
        new(AttributionLinkKind.Provider, label, new Uri(uri));

    private static MapContent CreateContent(
        string id,
        AttributionEntry entry,
        IMvtTileSource? sourceOverride = null)
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(
                $"{{\"version\":8,\"sources\":{{\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}}," +
                $"\"layers\":[{{\"id\":\"l\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}]}}"),
            new StyleBaseLocation("base"));
        var source = sourceOverride ?? new Source(id);
        var declaration = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared([entry]));
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            context.Style,
            id,
            "content-" + id,
            AttributionResourceOriginKind.Caller,
            [declaration]);
        return new MapContent(
            [sourceBinding],
            MapStyleBinding.Create(context.Style, [new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                0,
                AttributionDeclaration.NotRequired("test"))]),
            new StyleRuntimeBinding(context, new Resolver()),
            [],
            AttributionPolicy.RequireResolved);
    }

    private static FrameDrawOperation EmptyAdapterOperation() => new(
        new ViewportSnapshot(
            new CameraState(new WorldXY(0.5, 0.5), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(80, 80), 1)),
        Array.Empty<FrameDrawItem>(),
        Array.Empty<PreparedTileLease<Mosaica.Rendering.Skia.SkiaPreparedTile>>());

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Source(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound));
    }

    private sealed class BlockingSource(string id) : IMvtTileSource
    {
        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fetchCount;
        internal int FetchCount => Volatile.Read(ref _fetchCount);
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
        }
        internal void Release() => _release.TrySetResult();
    }

    private sealed class ThrowingSource(string id) : IMvtTileSource
    {
        private int _fetchCount;
        internal int FetchCount => Volatile.Read(ref _fetchCount);
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            throw new InvalidOperationException("recoverable source failure");
        }
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
