using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class D1AttributionPresentationTests
{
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

                var stages = new List<string>();
                MapControl.AttributionRenderStageObserverForTesting = stages.Add;
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal(new[] { "map-labels", "attribution" }, stages.TakeLast(2));
                Assert.Single(control.AttributionHitTargetsForTesting);
                var current = control.CurrentAttribution;

                control.Center = new LngLat(1, 1);
                control.Zoom = 2.5;
                Assert.Equal("plain credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                stages.Clear();
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal(new[] { "map-labels", "attribution" }, stages.TakeLast(2));
                Assert.Single(control.AttributionHitTargetsForTesting);
                current = control.CurrentAttribution;

                window.Content = null;
                Assert.Same(current, control.CurrentAttribution);
                window.Content = control;
                Assert.Same(current, control.CurrentAttribution);
                stages.Clear();
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                Assert.Equal(new[] { "map-labels", "attribution" }, stages.TakeLast(2));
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
                Assert.Equal(new[] { "map-labels", "attribution" }, stages.TakeLast(2));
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
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fetchCount;
        internal int FetchCount => Volatile.Read(ref _fetchCount);
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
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
