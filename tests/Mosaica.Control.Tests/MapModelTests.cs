using System.Collections.Concurrent;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control.Tests;

public sealed class MapModelTests
{
    private sealed class TouchAdapter : InputOriginAdapter, IMapTouchCameraInputAdapter
    {
        public MapTouchCameraInput TouchCameraInput { get; } = new();
    }

    [Theory]
    [InlineData("CameraAndRevision", true)]
    [InlineData("Viewport", false)]
    [InlineData("DeviceScale", false)]
    [InlineData("ContentInstance", false)]
    [InlineData("OverlayInstance", false)]
    [InlineData("SourceOrder", false)]
    [InlineData("SourceCount", false)]
    public async Task PreviewInputsMatchByViewportIdentityAndSourceOrder(string difference, bool expected)
    {
        var content = CreateContent(AttributionPolicy.AllowUnknown).Content;
        var viewport = new MapViewport(320, 240, 1);
        var camera = new MapCamera(default, 4);
        await using var model = new MapModel(new Adapter(), camera, viewport);
        IReadOnlyList<MapOverlay> overlays = new List<MapOverlay>().AsReadOnly();
        var baseline = MapSnapshot.Create(1, true, camera, viewport, content, ["a", "b"],
            model.Snapshot.Attribution, overlays);
        var current = MapSnapshot.Create(2, true,
            difference == "CameraAndRevision" ? new MapCamera(new(1, 2), 5) : camera,
            difference switch
            {
                "Viewport" => new MapViewport(321, 240, 1),
                "DeviceScale" => new MapViewport(320, 240, 2),
                _ => viewport,
            },
            difference == "ContentInstance"
                ? new MapContent(content.Sources, content.Style, content.RuntimeBinding, content.Assets, content.AttributionPolicy)
                : content,
            difference switch
            {
                "SourceOrder" => ["b", "a"],
                "SourceCount" => ["a"],
                _ => ["a", "b"],
            },
            model.Snapshot.Attribution,
            difference == "OverlayInstance" ? new List<MapOverlay>().AsReadOnly() : overlays);

        Assert.Equal(expected, baseline.SamePreviewInputs(current));
    }

    [Theory]
    [InlineData(10, 0, 10)]
    [InlineData(10, 1, 11)]
    [InlineData(30, 1, 30)]
    [InlineData(0, -1, 0)]
    public async Task TouchAnchorsMoveTogetherUnderTheLatestModelGate(double zoom, double delta, double expected)
    {
        var adapter = new TouchAdapter();
        await using var model = new MapModel(adapter, new MapCamera(new(45, 0), zoom), new MapViewport(320, 320, 1));
        await model.StartAsync();
        var basis = adapter.TouchCameraInput.Read()!.Value;
        var from = new ScreenPoint(152, 156);
        var to = new ScreenPoint(169, 177);
        var ground = new ScreenProjector(MapInputInteraction.SnapshotViewport(basis.Snapshot)).Unproject(from);
        var response = adapter.TouchCameraInput.Submit(1, new(basis, from, to, delta))!.Value;
        Assert.Equal(ConditionalCameraOutcome.Applied, response.Outcome);
        Assert.Equal(expected, response.Basis.Snapshot.Camera.Zoom);
        var projected = new ScreenProjector(MapInputInteraction.SnapshotViewport(response.Basis.Snapshot))
            .Project(new RenderInputPoint.World(ground));
        Assert.InRange(Math.Abs(projected.X - to.X), 0, .001);
        Assert.InRange(Math.Abs(projected.Y - to.Y), 0, .001);
        model.SetCamera(new MapCamera(default, 5));
        var stale = adapter.TouchCameraInput.Submit(2, new(response.Basis, from, from, 1))!.Value;
        Assert.Equal(ConditionalCameraOutcome.ConditionNotMet, stale.Outcome);
        Assert.Equal(5, model.Snapshot.Camera.Zoom);
    }

    [Fact]
    public async Task TouchBasisSurvivesOverlayChanges()
    {
        var adapter = new TouchAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 4), new MapViewport(320, 320, 1));
        await model.StartAsync();
        var basis = adapter.TouchCameraInput.Read()!.Value;
        var marker = new MapMarker("marker", default, new MapOverlayColor(0, 0, 255, 255));
        model.AddOverlay(marker);
        var response = adapter.TouchCameraInput.Submit(1, new(basis, new(160, 160), new(170, 160), 0))!.Value;
        Assert.Equal(ConditionalCameraOutcome.Applied, response.Outcome);
        Assert.Same(model.Snapshot, response.Basis.Snapshot);
        Assert.Same(marker, Assert.Single(response.Basis.Snapshot.Overlays));
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("viewport")]
    [InlineData("content")]
    [InlineData("range")]
    [InlineData("run")]
    public async Task TouchBasisRejectsChangedMapInputs(string changed)
    {
        var adapter = new TouchAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 4), new MapViewport(320, 320, 1));
        await model.StartAsync();
        var basis = adapter.TouchCameraInput.Read()!.Value;
        switch (changed)
        {
            case "camera": model.SetCamera(new MapCamera(new(1, 0), 4)); break;
            case "viewport": model.SetViewport(new MapViewport(320, 320, 2)); break;
            case "content": model.SetContent(CreateContent(AttributionPolicy.AllowUnknown).Content); break;
            case "range": model.SetZoomRange(MapZoomRange.Normalize(1, 10)); break;
            case "run":
                await model.StopAsync();
                await model.StartAsync();
                break;
        }
        var response = adapter.TouchCameraInput.Submit(1, new(basis, new(160, 160), new(170, 160), 0))!.Value;
        Assert.Equal(ConditionalCameraOutcome.ConditionNotMet, response.Outcome);
        Assert.Equal(adapter.TouchCameraInput.Read()!.Value, response.Basis);
    }

    [Fact]
    public async Task TouchMotionKeepsTheLastSentSampleRatherThanTheLastMove()
    {
        var adapter = new TouchAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 4), new MapViewport(320, 320, 1));
        await model.StartAsync();
        var basis = adapter.TouchCameraInput.Read()!.Value;
        var touch = new MapTouchInteraction();
        Assert.True(touch.Press(1, new(80, 160), TimeSpan.Zero, basis));
        Assert.True(touch.Press(2, new(160, 160), TimeSpan.Zero, basis));
        touch.Move(1, new(70, 160));
        touch.Move(2, new(190, 160));
        var first = Assert.IsType<MapTouchInteraction.Motion>(touch.TakeMotion());
        Assert.Equal(new ScreenPoint(120, 160), first.From.Anchor);
        Assert.Equal(new ScreenPoint(130, 160), first.To.Anchor);
        Assert.Equal(Math.Log2(120d / 80), first.ZoomDelta, 11);
        Assert.Null(touch.TakeMotion());
        touch.Move(2, new(210, 170)); // reentrant while first motion is in flight
        touch.Settle(first, applied: true);
        var second = Assert.IsType<MapTouchInteraction.Motion>(touch.TakeMotion());
        Assert.Equal(first.To, second.From);
        Assert.Equal(new ScreenPoint(140, 165), second.To.Anchor);
        touch.Settle(second, applied: true);
        Assert.Null(touch.TakeMotion());
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"layout\":{\"visibility\":\"none\"}")]
    [InlineData(",\"minzoom\":10,\"maxzoom\":15")]
    public void BackgroundOnlyContentAllowsEmptySourcesRegardlessOfCurrentVisibility(string fields)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            "{\"version\":8,\"sources\":{},\"layers\":[{\"id\":\"bg\",\"type\":\"background\"" + fields + "}]}"), new StyleBaseLocation("base"));
        var content = new MapContent([], MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()), [], AttributionPolicy.RequireResolved);
        Assert.Empty(content.Sources);
        Assert.Equal([AttributionResourceKind.Style], content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var missingAttribution = new MapContent([], MapStyleBinding.Create(context.Style, []),
            new StyleRuntimeBinding(context, new Resolver()), [], AttributionPolicy.RequireResolved);
        Assert.NotEqual(AttributionComplianceState.Resolved, missingAttribution.Resolve(0).Resolution.ComplianceState);
        Assert.Throws<ArgumentException>(() => new MapContent([], content.Style,
            new StyleRuntimeBinding(Context(), new Resolver()), [], AttributionPolicy.RequireResolved));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"id\":\"bad\",\"type\":\"background\",\"paint\":{\"background-pattern\":\"unsupported\"}}]")]
    [InlineData("[{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"r\"}]")]
    public void EmptyBindingsStillRejectMissingBackgroundOrSourceBackedLayers(string layers)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":" + layers + "}"), new StyleBaseLocation("base"));
        Assert.Throws<ArgumentException>(() => new MapContent([], MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()), [], AttributionPolicy.RequireResolved));
    }

    [Fact]
    public void BackgroundOnlyContentStillValidatesUnusedAssetBindings()
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{},"glyphs":"glyphs","sprite":"sprite",
            "layers":[{"id":"bg","type":"background"}]}
            """), new StyleBaseLocation("base"));
        var style = MapStyleBinding.Create(context.Style, Inputs());
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var glyph = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyphs", "glyphs", AttributionResourceOriginKind.Caller, Inputs());
        var sprite = MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, "sprite", "sprite", AttributionResourceOriginKind.Caller, Inputs());
        Assert.Throws<ArgumentException>(() => new MapContent([], style, runtime, [], AttributionPolicy.RequireResolved));
        var wrong = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "wrong", "wrong", AttributionResourceOriginKind.Caller, Inputs());
        Assert.Throws<ArgumentException>(() => new MapContent([], style, runtime, [wrong, sprite], AttributionPolicy.RequireResolved));
        var content = new MapContent([], style, runtime, [glyph, sprite], AttributionPolicy.RequireResolved);
        Assert.Equal([AttributionResourceKind.Style], content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
    }

    [Fact]
    public void A4_CameraViewportValidateEveryBoundaryWithoutClamping()
    {
        var camera = new MapCamera(new LngLat(721, WebMercator.MaxLatitudeDegrees), TileId.MaxZoomLevel);
        Assert.Equal(721, camera.Center.Longitude);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(new LngLat(0, WebMercator.MaxLatitudeDegrees + .001), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(new LngLat(double.NaN, 0), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(new LngLat(0, 0), -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(new LngLat(0, 0), double.PositiveInfinity));
        Assert.Equal(0, new MapViewport(0, 0, .5).Width);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapViewport(-1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapViewport(0, double.NaN, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapViewport(0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapModel(new Adapter(), Camera(), default));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_DefaultViewportIsRejectedAtSetAndReverseEntrancesWithoutMutation()
    {
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        var initial = model.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.SetViewport(default));
        Assert.Same(initial, model.Snapshot);
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = model.Snapshot;
        var faults = new ConcurrentQueue<MapPresentationFaultedEventArgs>();
        model.PresentationFaulted += (_, args) => faults.Enqueue(args);
        adapter.RequestViewport(default, 0);
        await Eventually(() => faults.Count == 1 && adapter.Applied.Count >= 2);
        Assert.Same(before, model.Snapshot);
        adapter.RequestCamera(new MapCamera(new LngLat(7, 0), 1), 0);
        Assert.Equal(0, model.Snapshot.Camera.Center.Longitude);
        Assert.Contains(adapter.Applied, snapshot => snapshot.Revision == before.Revision && snapshot.Viewport.Equals(before.Viewport));
    }

    [Fact]
    public async Task A4_RevisionNoOpImmutableSnapshotAndEmptyAttributionAreExact()
    {
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        var initial = model.Snapshot;
        Assert.Equal(0UL, initial.Revision);
        Assert.Null(initial.Content);
        Assert.Equal(AttributionComplianceState.Resolved, initial.Attribution.ComplianceState);
        Assert.Empty(initial.Attribution.Entries);
        Assert.Equal(0UL, model.SetCamera(Camera()));
        Assert.Same(initial, model.Snapshot);
        Assert.Equal(1UL, model.SetViewport(new MapViewport(200, 100, 1)));
        Assert.Equal(0, initial.Viewport.Width);
        Assert.Equal(model.Snapshot.Revision, model.Snapshot.Attribution.Revision);
        var max = new MapSnapshot(ulong.MaxValue, false, model.Snapshot.Camera, model.Snapshot.Viewport, null,
            Array.Empty<string>(), new AttributionSnapshot(ulong.MaxValue, new AttributionResolution(
                AttributionComplianceState.Resolved, Array.Empty<AttributionEntry>(), Array.Empty<AttributionIssue>(), Array.Empty<AttributionResourceKey>())));
        typeof(MapModel).GetField("_snapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(model, max);
        Assert.Throws<OverflowException>(() => model.SetViewport(new MapViewport(201, 100, 1)));
        Assert.Same(max, model.Snapshot);
    }

    [Fact]
    public void A4_BindingsSnapshotInputsAndRejectAllGraphMismatches()
    {
        var setup = CreateContent(AttributionPolicy.RequireResolved);
        Assert.Single(setup.Content.Sources);
        Assert.Equal("s", setup.Content.Sources[0].StyleSourceId);
        Assert.NotEqual(Guid.Empty, setup.Content.Sources[0].ResourceKey.BindingId);
        Assert.Throws<ArgumentException>(() => MapSourceBinding.CreateCaller(setup.Source, setup.Context.Style, "missing", "id", AttributionResourceOriginKind.Caller, Inputs()));
        Assert.Throws<ArgumentException>(() => MapSourceBinding.CreateCaller(setup.Source, setup.Context.Style, "s", "id", AttributionResourceOriginKind.Caller,
            [new AttributionDeclarationInput(AttributionInputKind.StyleMetadata, 0, AttributionDeclaration.NotRequired("x"))]));
        Assert.Throws<ArgumentException>(() => new MapContent(Array.Empty<MapSourceBinding>(), setup.Content.Style, setup.Runtime, Array.Empty<MapAssetBinding>(), AttributionPolicy.AllowUnknown));
        var other = Context();
        var otherRuntime = new StyleRuntimeBinding(other, new Resolver());
        Assert.Throws<ArgumentException>(() => new MapContent(setup.Content.Sources, setup.Content.Style, otherRuntime, Array.Empty<MapAssetBinding>(), AttributionPolicy.AllowUnknown));
    }

    [Fact]
    public void A4_MultiSourceVisibilityIsStyleDocumentOrderAndAttributionIsAtomic()
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["y"]}},"layers":[
            {"id":"b","type":"line","source":"b","source-layer":"r","minzoom":5},
            {"id":"a","type":"line","source":"a","source-layer":"r"}]}
            """), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var a = MapSourceBinding.CreateCaller(new Source("a"), context.Style, "a", "a-id", AttributionResourceOriginKind.Caller, Inputs());
        var b = MapSourceBinding.CreateCaller(new Source("b"), context.Style, "b", "b-id", AttributionResourceOriginKind.Caller, Inputs());
        var style = MapStyleBinding.Create(context.Style, Inputs());
        var content = new MapContent([a, b], style, runtime, Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
        var low = content.Resolve(1);
        Assert.Equal(["a"], low.Visible);
        Assert.Equal(2, low.Resolution.CoveredResources.Count);
        var high = content.Resolve(5);
        Assert.Equal(["a", "b"], high.Visible);
        Assert.Equal(3, high.Resolution.CoveredResources.Count);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_StartApplyCoalescesAndStopStartUsesLatestSnapshot()
    {
        var adapter = new Adapter { BlockApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.SetViewport(new MapViewport(10, 10, 1));
        model.SetViewport(new MapViewport(20, 20, 1));
        adapter.BlockApply.SetResult();
        await Eventually(() => adapter.Applied.Any(item => item.Viewport.Width == 20));
        Assert.DoesNotContain(adapter.Applied, item => item.Viewport.Width == 10);
        await model.StopAsync();
        model.SetViewport(new MapViewport(30, 30, 1));
        Assert.Equal(30, model.Snapshot.Viewport.Width);
        await model.StartAsync();
        await Eventually(() => adapter.Applied.Any(item => item.Viewport.Width == 30));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_GlobalReverseSequenceRejectsCrossKindStaleAndRelaysCurrentFrames()
    {
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        adapter.RequestCamera(new MapCamera(new LngLat(1, 2), 3), 0);
        adapter.RequestViewport(new MapViewport(9, 8, 1), 0);
        Assert.Equal(1, model.Snapshot.Camera.Center.Longitude);
        Assert.NotEqual(9, model.Snapshot.Viewport.Width);
        adapter.RequestViewport(new MapViewport(9, 8, 1), 1);
        Assert.Equal(9, model.Snapshot.Viewport.Width);
        var relayed = new ConcurrentQueue<MapFrameInvalidatedEventArgs>();
        model.FrameInvalidated += (_, args) => relayed.Enqueue(args);
        adapter.Invalidate(model.Snapshot.Revision, 0);
        adapter.Invalidate(model.Snapshot.Revision, 0);
        adapter.Invalidate(model.Snapshot.Revision - 1, 1);
        await Eventually(() => relayed.Count == 1);
        model.SetViewport(new MapViewport(10, 10, 1));
        adapter.Invalidate(model.Snapshot.Revision, 0);
        await Eventually(() => relayed.Count == 2);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_CallerCancellationDoesNotCancelAcceptedSharedLifecycleCommand()
    {
        var adapter = new Adapter { BlockStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        var stop = model.StopAsync().AsTask();
        await adapter.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var first = model.StartAsync(cancellation.Token).AsTask();
        var second = model.StartAsync().AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        adapter.BlockStop.SetResult();
        await stop;
        await second;
        Assert.True(model.Snapshot.IsRunning);
    }

    [Fact]
    public async Task A5_DisposeUnsubscribesAndDisposesAdapterExactlyOnce()
    {
        var adapter = new Adapter();
        var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await model.DisposeAsync();
        await model.DisposeAsync();
        Assert.Equal(1, adapter.DisposeCalls);
        Assert.Throws<ObjectDisposedException>(() => model.SetCamera(Camera()));
        await model.StopAsync();
        Assert.NotNull(model.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_LifetimeCancellationCallbackCanSynchronouslyReenterDispose()
    {
        var adapter = new Adapter { WaitForCancellation = true };
        var model = new MapModel(adapter, Camera(), Viewport());
        adapter.CancellationCallback = () => model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, adapter.DisposeCalls);
        Assert.False(model.Snapshot.IsRunning);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_StopThenDisposeJoinsOneStopAndConcurrentDisposeSharesCompletion()
    {
        var adapter = new Adapter { BlockStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        var stop = model.StopAsync().AsTask();
        await adapter.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var firstDispose = model.DisposeAsync().AsTask();
        var secondDispose = model.DisposeAsync().AsTask();
        Assert.False(firstDispose.IsCompleted);
        Assert.Equal(1, adapter.StopCalls);
        adapter.BlockStop.SetResult();
        await Task.WhenAll(stop, firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, adapter.StopCalls);
        Assert.Equal(1, adapter.DisposeCalls);
        Assert.False(model.Snapshot.IsRunning);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_StoppingSetPreservesRunningSnapshotAndRestartAppliesLatest()
    {
        var adapter = new Adapter { BlockStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        var stop = model.StopAsync().AsTask();
        await adapter.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            model.SetViewport(new MapViewport(42, 24, 1));
            Assert.True(model.Snapshot.IsRunning);
            var restart = model.StartAsync().AsTask();
            adapter.BlockStop.SetResult();
            await Task.WhenAll(stop, restart).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.Snapshot.IsRunning);
            await Eventually(() => adapter.Applied.Any(snapshot => snapshot.Viewport.Width == 42));
            Assert.Equal(1, adapter.StopCalls);
        }
        finally { adapter.BlockStop.TrySetResult(); }
    }

    [Fact]
    public void A5_SymbolAssetsAreRequiredPerActualTextAndIconReference()
    {
        var text = CreateSymbolContent("\"text-field\":\"label\"");
        Assert.Equal([AttributionResourceKind.Data, AttributionResourceKind.Style, AttributionResourceKind.Glyphs],
            text.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var icon = CreateSymbolContent("\"icon-image\":\"marker\"");
        Assert.Equal([AttributionResourceKind.Data, AttributionResourceKind.Style, AttributionResourceKind.Sprite],
            icon.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var mixed = CreateSymbolContent("\"text-field\":\"{name}\",\"icon-image\":{\"stops\":[[0,\"a\"],[5,\"b\"]]}");
        Assert.Equal([AttributionResourceKind.Data, AttributionResourceKind.Style, AttributionResourceKind.Glyphs, AttributionResourceKind.Sprite],
            mixed.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var empty = CreateSymbolContent("\"text-field\":\"\",\"icon-image\":\"\"");
        Assert.Equal([AttributionResourceKind.Data, AttributionResourceKind.Style],
            empty.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var hidden = CreateSymbolContent("\"text-field\":\"label\"", minZoom: 5);
        Assert.Equal([AttributionResourceKind.Style], hidden.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
        var invisible = CreateSymbolContent("\"visibility\":\"none\",\"text-field\":\"label\"");
        Assert.Equal([AttributionResourceKind.Style], invisible.Content.Resolve(0).Resolution.CoveredResources.Select(key => key.Kind));
    }

    [Fact]
    public async Task A5_PerAssetRequireResolvedRejectsOnlyTheReferencedAsset()
    {
        var setup = CreateSymbolContent("\"icon-image\":\"marker\"", spriteInputs: Array.Empty<AttributionDeclarationInput>());
        var adapter = new Adapter();
        var model = new MapModel(adapter, Camera(), Viewport());
        Assert.Throws<InvalidOperationException>(() => model.SetContent(setup.Content));
        Assert.Null(model.Snapshot.Content);
        await model.DisposeAsync();
        var textOnly = CreateSymbolContent("\"text-field\":\"label\"", spriteInputs: Array.Empty<AttributionDeclarationInput>());
        await using var accepted = new MapModel(new Adapter(), Camera(), Viewport());
        Assert.Equal(1UL, accepted.SetContent(textOnly.Content));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_StyleBindingValueChangeAdvancesRevisionCoverageAndApply()
    {
        var setup = CreateContent(AttributionPolicy.RequireResolved);
        var first = setup.Content;
        var changedStyle = MapStyleBinding.Create(setup.Context.Style,
            [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.Declared(
                [new AttributionEntry("changed", "Changed credit", Array.Empty<AttributionLink>())]))]);
        var second = new MapContent(first.Sources, changedStyle, setup.Runtime, first.Assets, first.AttributionPolicy);
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        var firstRevision = model.SetContent(first);
        var firstStyleKey = Assert.Single(model.Snapshot.Attribution.CoveredResources, key => key.Kind == AttributionResourceKind.Style);
        await model.StartAsync();
        var secondRevision = model.SetContent(second);
        Assert.Equal(firstRevision + 1, secondRevision);
        var secondStyleKey = Assert.Single(model.Snapshot.Attribution.CoveredResources, key => key.Kind == AttributionResourceKind.Style);
        Assert.NotEqual(firstStyleKey.BindingId, secondStyleKey.BindingId);
        Assert.Contains(model.Snapshot.Attribution.Entries, entry => entry.ProviderId == "changed");
        await Eventually(() => adapter.Applied.Any(snapshot => snapshot.Revision == secondRevision));
        var sameKeyInputs = new[]
        {
            new AttributionContribution(changedStyle.ResourceKey, AttributionInputKind.Caller, 0,
                AttributionDeclaration.Declared([new AttributionEntry("changed-again", "Changed again", Array.Empty<AttributionLink>())])),
        };
        var sameKeyChangedInputs = new MapStyleBinding(setup.Context.Style, changedStyle.ResourceKey, sameKeyInputs);
        var third = new MapContent(first.Sources, sameKeyChangedInputs, setup.Runtime, first.Assets, first.AttributionPolicy);
        var thirdRevision = model.SetContent(third);
        Assert.Equal(secondRevision + 1, thirdRevision);
        Assert.Contains(model.Snapshot.Attribution.Entries, entry => entry.ProviderId == "changed-again");
    }

    [Fact]
    public void A5_InternalBridgeFactoriesRejectEveryKeyAndContributionMismatch()
    {
        var context = Context(); var source = new Source("s");
        var data = new AttributionResourceKey(AttributionResourceKind.Data, "s", "data", AttributionResourceOriginKind.Caller, Guid.NewGuid());
        var otherData = new AttributionResourceKey(AttributionResourceKind.Data, "s", "other", AttributionResourceOriginKind.Caller, Guid.NewGuid());
        var declaration = AttributionDeclaration.NotRequired("n/a");
        Assert.Throws<ArgumentException>(() => MapSourceBinding.CreateBridge(source, context.Style, "s",
            new AttributionResourceKey(AttributionResourceKind.Style, "s", "data", AttributionResourceOriginKind.Caller, Guid.NewGuid()), Array.Empty<AttributionContribution>()));
        Assert.Throws<ArgumentException>(() => MapSourceBinding.CreateBridge(source, context.Style, "s",
            new AttributionResourceKey(AttributionResourceKind.Data, "other", "data", AttributionResourceOriginKind.Caller, Guid.NewGuid()), Array.Empty<AttributionContribution>()));
        Assert.Throws<ArgumentException>(() => MapSourceBinding.CreateBridge(source, context.Style, "s", data,
            [new AttributionContribution(otherData, AttributionInputKind.Caller, 0, declaration)]));
        var glyph = new AttributionResourceKey(AttributionResourceKind.Glyphs, "g", "g", AttributionResourceOriginKind.Caller, Guid.NewGuid());
        var sprite = new AttributionResourceKey(AttributionResourceKind.Sprite, "g", "g", AttributionResourceOriginKind.Caller, Guid.NewGuid());
        Assert.Throws<ArgumentOutOfRangeException>(() => MapAssetBinding.CreateBridge(AttributionResourceKind.Data, data, Array.Empty<AttributionContribution>()));
        Assert.Throws<ArgumentException>(() => MapAssetBinding.CreateBridge(AttributionResourceKind.Glyphs, sprite, Array.Empty<AttributionContribution>()));
        Assert.Throws<ArgumentException>(() => MapAssetBinding.CreateBridge(AttributionResourceKind.Glyphs, glyph,
            [new AttributionContribution(sprite, AttributionInputKind.Caller, 0, declaration)]));
        var symbol = CreateSymbolContent("\"text-field\":\"label\",\"icon-image\":\"marker\"");
        Assert.Throws<ArgumentException>(() => new MapContent(symbol.Content.Sources, symbol.Content.Style, symbol.Runtime,
            [symbol.Content.Assets[0], symbol.Content.Assets[0], symbol.Content.Assets[1]], AttributionPolicy.RequireResolved));
        var wrongId = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "wrong", "wrong", AttributionResourceOriginKind.Caller, Inputs());
        Assert.Throws<ArgumentException>(() => new MapContent(symbol.Content.Sources, symbol.Content.Style, symbol.Runtime,
            [wrongId, symbol.Content.Assets[1]], AttributionPolicy.RequireResolved));
        var wrongIdentity = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyphs", "wrong", AttributionResourceOriginKind.Caller, Inputs());
        Assert.Throws<ArgumentException>(() => new MapContent(symbol.Content.Sources, symbol.Content.Style, symbol.Runtime,
            [wrongIdentity, symbol.Content.Assets[1]], AttributionPolicy.RequireResolved));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AdapterApplyCanAwaitReentrantStopWithoutSelfDeadlock()
    {
        var adapter = new Adapter(); MapModel? model = null;
        adapter.ApplyCallback = () => model!.StopAsync();
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await Eventually(() => !model.Snapshot.IsRunning && adapter.StopCalls == 1);
        await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AdapterStopCanAwaitReentrantDisposeWithoutSelfDeadlock()
    {
        var adapter = new Adapter(); MapModel? model = null;
        adapter.StopCallback = () => model!.DisposeAsync();
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await model.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => adapter.DisposeCalls == 1);
        Assert.Throws<ObjectDisposedException>(() => model.SetCamera(Camera()));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AdapterDisposeCanAwaitReentrantDisposeWithoutSelfDeadlock()
    {
        var adapter = new Adapter(); MapModel? model = null;
        adapter.DisposeCallback = () => model!.DisposeAsync();
        model = new MapModel(adapter, Camera(), Viewport());
        await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, adapter.DisposeCalls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AdapterStopCanAwaitReentrantStartAndRunsANewGenerationWithLatestSnapshot()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter(); MapModel? model = null;
        adapter.StopCallback = async () =>
        {
            callbackEntered.TrySetResult();
            await releaseCallback.Task;
            await model!.StartAsync();
            callbackReturned.TrySetResult();
        };
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        var stop = model.StopAsync().AsTask();
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.SetViewport(new MapViewport(73, 37, 1));
        releaseCallback.TrySetResult();
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => model.Snapshot.IsRunning
            && adapter.Applied.Any(snapshot => snapshot.Viewport.Width == 73 && snapshot.IsRunning));
        Assert.Equal(1, adapter.StopCalls);
        await model.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AdapterApplyCanAwaitStopThenStartAndRunsANewGenerationWithLatestSnapshot()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter(); MapModel? model = null;
        adapter.ApplyCallback = async () =>
        {
            callbackEntered.TrySetResult();
            await releaseCallback.Task;
            await model!.StopAsync();
            await model.StartAsync();
            callbackReturned.TrySetResult();
        };
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.SetViewport(new MapViewport(91, 19, 1));
        releaseCallback.TrySetResult();
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => model.Snapshot.IsRunning
            && adapter.Applied.Any(snapshot => snapshot.Viewport.Width == 91 && snapshot.IsRunning));
        Assert.Equal(1, adapter.StopCalls);
        await model.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_DetachedStopWithCapturedContextWaitsForCleanupAfterAdapterCallbackReturns()
    {
        var releaseDetached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter { BlockStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        MapModel? model = null; Task? detached = null; Task? returned = null;
        adapter.ApplyCallback = () =>
        {
            detached = Task.Run(async () =>
            {
                detachedStarted.TrySetResult();
                await releaseDetached.Task;
                returned = model!.StopAsync().AsTask();
                await returned;
            });
            return ValueTask.CompletedTask;
        };
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await detachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await CurrentApplyCompletion(model).WaitAsync(TimeSpan.FromSeconds(5));
        releaseDetached.TrySetResult();
        await adapter.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => returned is not null);
        Assert.NotNull(returned);
        Assert.False(returned.IsCompleted);
        adapter.BlockStop.TrySetResult();
        await detached!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(model.Snapshot.IsRunning);
        Assert.Equal(1, adapter.StopCalls);
        await model.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_DetachedDisposeWithCapturedContextWaitsForAllCleanupAfterAdapterCallbackReturns()
    {
        var releaseDetached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter { BlockDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        MapModel? model = null; Task? detached = null; Task? returned = null;
        adapter.ApplyCallback = () =>
        {
            detached = Task.Run(async () =>
            {
                detachedStarted.TrySetResult();
                await releaseDetached.Task;
                returned = model!.DisposeAsync().AsTask();
                await returned;
            });
            return ValueTask.CompletedTask;
        };
        model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await detachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await CurrentApplyCompletion(model).WaitAsync(TimeSpan.FromSeconds(5));
        releaseDetached.TrySetResult();
        await adapter.DisposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => returned is not null);
        Assert.NotNull(returned);
        Assert.False(returned.IsCompleted);
        adapter.BlockDispose.TrySetResult();
        await detached!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(model.Snapshot.IsRunning);
        Assert.Equal(1, adapter.StopCalls);
        Assert.Equal(1, adapter.DisposeCalls);
        Assert.Throws<ObjectDisposedException>(() => model.SetViewport(Viewport()));
        Assert.Throws<ObjectDisposedException>(() => { _ = model.StartAsync(); });
        await model.StopAsync();
        await model.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ComplianceRejectedInputFaultsCorrectsAndConsumesGlobalSequence()
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["y"]}},"layers":[
            {"id":"a","type":"line","source":"a","source-layer":"r"},
            {"id":"b","type":"line","source":"b","source-layer":"r","minzoom":5}]}
            """), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var a = MapSourceBinding.CreateCaller(new Source("a"), context.Style, "a", "a", AttributionResourceOriginKind.Caller, Inputs());
        var b = MapSourceBinding.CreateCaller(new Source("b"), context.Style, "b", "b", AttributionResourceOriginKind.Caller, Array.Empty<AttributionDeclarationInput>());
        var content = new MapContent([a, b], MapStyleBinding.Create(context.Style, Inputs()), runtime, Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        model.SetContent(content);
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var faults = new ConcurrentQueue<MapPresentationFaultedEventArgs>();
        model.PresentationFaulted += (_, args) => faults.Enqueue(args);
        adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 5), 10);
        await Eventually(() => faults.Count == 1 && adapter.Applied.Count >= 2);
        Assert.Equal(0, model.Snapshot.Camera.Zoom);
        adapter.RequestViewport(new MapViewport(77, 77, 1), 10);
        Assert.NotEqual(77, model.Snapshot.Viewport.Width);
        Assert.Contains(adapter.Applied, snapshot => snapshot.Revision == model.Snapshot.Revision && snapshot.Camera.Zoom == 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_StoppedRequestsDoNotConsumeSequenceAndCallbacksAreGateOutsideBounded()
    {
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        adapter.RequestCamera(new MapCamera(new LngLat(9, 0), 1), 1);
        Assert.Equal(0, model.Snapshot.Camera.Center.Longitude);
        var faults = new ConcurrentQueue<MapPresentationFaultedEventArgs>();
        var gateTimeouts = 0;
        model.PresentationFaulted += (_, args) => faults.Enqueue(args);
        model.SnapshotChanged += (_, _) =>
        {
            var completed = new ManualResetEventSlim();
            var reentry = new Thread(() =>
            {
                try { model.SetViewport(new MapViewport(3, 3, 1)); }
                catch (ObjectDisposedException) { }
                finally { completed.Set(); }
            }) { IsBackground = true };
            reentry.Start();
            if (!completed.Wait(TimeSpan.FromSeconds(2))) Interlocked.Increment(ref gateTimeouts);
            throw new InvalidOperationException("callback-a");
        };
        model.SnapshotChanged += (_, _) => throw new InvalidOperationException("callback-b");
        await model.StartAsync();
        adapter.RequestCamera(new MapCamera(new LngLat(2, 0), 1), 1);
        Assert.Equal(2, model.Snapshot.Camera.Center.Longitude);
        await Eventually(() => model.Snapshot.Viewport.Width == 3 && faults.Count >= 3);
        Assert.Equal(0, Volatile.Read(ref gateTimeouts));
        Assert.All(faults.GroupBy(fault => fault.Revision), group => Assert.Single(group));
        var before = faults.Count;
        model.SetCamera(new MapCamera(new LngLat(4, 0), 1));
        await Eventually(() => faults.Count == before + 1);
        Assert.All(faults.GroupBy(fault => fault.Revision), group => Assert.Single(group));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_ChangedNoOpRejectedAndInputExceptionReportActualOutcome()
    {
        var adapter = new InputOriginAdapter { TrackingEnabled = true };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();

        var initial = model.Snapshot;
        adapter.RequestCamera(Camera(), 1);
        Assert.Same(initial, model.Snapshot);
        Assert.Null(initial.InputOriginSequence);

        var changedCamera = new MapCamera(new LngLat(5, 1), 2);
        adapter.RequestCamera(changedCamera, 2);
        var changed = model.Snapshot;
        Assert.Equal(2UL, changed.InputOriginSequence);
        Assert.Equal(new MapInputOriginResult(2, MapInputOriginOutcome.Changed,
            changed.Revision, changed.Camera, changed.Viewport), adapter.InputOriginResults.ElementAt(1));

        adapter.RequestCamera(changedCamera, 3);
        Assert.Same(changed, model.Snapshot);
        adapter.RequestCamera(new MapCamera(new LngLat(9, 0), 3), 2);
        Assert.Same(changed, model.Snapshot);
        var appliedBeforeInvalidInput = adapter.Applied.Count;
        adapter.RequestViewport(default, 4);
        Assert.Same(changed, model.Snapshot);
        await Eventually(() => adapter.Applied.Count > appliedBeforeInvalidInput);

        await model.StopAsync();
        adapter.RequestCamera(new MapCamera(new LngLat(7, 0), 1), 5);
        Assert.False(model.Snapshot.IsRunning);
        Assert.Null(model.Snapshot.InputOriginSequence);

        var results = adapter.InputOriginResults.ToArray();
        Assert.Equal(
            [MapInputOriginOutcome.NoOp, MapInputOriginOutcome.Changed, MapInputOriginOutcome.NoOp,
                MapInputOriginOutcome.Rejected, MapInputOriginOutcome.Rejected, MapInputOriginOutcome.Rejected],
            results.Select(result => result.Outcome));
        Assert.Equal([1UL, 2UL, 3UL, 2UL, 4UL, 5UL], results.Select(result => result.InputSequence));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputFailure_KeepsGateRevisionAndPublicEventEnqueueOrderAcrossConcurrentSuccess()
    {
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();

        var failedAtRevision = model.Snapshot.Revision;
        var events = new ConcurrentQueue<string>();
        var releaseFailureThread = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failureThreadPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PresentationFaulted += (_, args) => events.Enqueue($"fault:{args.Revision}");
        model.SnapshotChanged += (_, args) =>
        {
            // The queued start notification can arrive after StartAsync completes.
            if (!args.Previous.IsRunning && args.Current.IsRunning) return;
            events.Enqueue($"snapshot:{args.Current.Revision}");
        };
        model.BeforeInputExceptionPostGateForTesting = () =>
        {
            failureThreadPaused.TrySetResult();
            releaseFailureThread.Task.GetAwaiter().GetResult();
        };

        var failureInput = Task.Run(() => adapter.RequestViewport(default, 1));
        try
        {
            await failureThreadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            adapter.RequestCamera(new MapCamera(new LngLat(8, 1), 2), 2);
            var successfulRevision = model.Snapshot.Revision;
            Assert.Equal(failedAtRevision + 1, successfulRevision);

            await Eventually(() => events.Count >= 2);
            Assert.Equal([$"fault:{failedAtRevision}", $"snapshot:{successfulRevision}"], events.ToArray());
        }
        finally
        {
            releaseFailureThread.TrySetResult();
            await failureInput.WaitAsync(TimeSpan.FromSeconds(5));
            model.BeforeInputExceptionPostGateForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_ProgrammaticSnapshotsDoNotInheritInputOrigin()
    {
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new InputOriginAdapter { TrackingEnabled = true, BlockApply = releaseApply };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            adapter.RequestCamera(new MapCamera(new LngLat(1, 0), 2), 10);
            Assert.Equal(10UL, model.Snapshot.InputOriginSequence);

            model.SetCamera(new MapCamera(new LngLat(2, 0), 3));
            Assert.Null(model.Snapshot.InputOriginSequence);
            Assert.Equal([MapInputOriginOutcome.Changed, MapInputOriginOutcome.Superseded],
                adapter.InputOriginResults.Select(result => result.Outcome));
            Assert.Equal([10UL, 10UL], adapter.InputOriginResults.Select(result => result.InputSequence));
        }
        finally
        {
            releaseApply.TrySetResult();
        }
    }

    [Fact]
    public async Task InputOrigin_TrackingOffLeavesSnapshotsUnstampedAndDoesNotNotify()
    {
        var adapter = new InputOriginAdapter { TrackingEnabled = false };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();

        adapter.RequestCamera(new MapCamera(new LngLat(3, 0), 2), 1);
        Assert.Null(model.Snapshot.InputOriginSequence);
        Assert.Empty(adapter.InputOriginResults);
        Assert.Empty(adapter.CallbackFailures);

        adapter.TrackingEnabled = true;
        adapter.RequestCamera(new MapCamera(new LngLat(4, 0), 3), 2);
        Assert.Equal(2UL, model.Snapshot.InputOriginSequence);
        Assert.Equal(MapInputOriginOutcome.Changed, Assert.Single(adapter.InputOriginResults).Outcome);

        adapter.TrackingEnabled = false;
        model.SetCamera(new MapCamera(new LngLat(5, 0), 4));
        Assert.Null(model.Snapshot.InputOriginSequence);
        Assert.Single(adapter.InputOriginResults);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_ResultNotificationCanPrecedeApply()
    {
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new InputOriginAdapter { TrackingEnabled = true, BlockApply = releaseApply };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            adapter.RequestCamera(new MapCamera(new LngLat(6, 0), 2), 1);
            Assert.Equal(MapInputOriginOutcome.Changed, Assert.Single(adapter.InputOriginResults).Outcome);
            Assert.DoesNotContain(adapter.Applied, snapshot => snapshot.InputOriginSequence == 1);

            releaseApply.TrySetResult();
            await Eventually(() => adapter.Applied.Any(snapshot => snapshot.InputOriginSequence == 1));
        }
        finally
        {
            releaseApply.TrySetResult();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_ApplyCanPrecedeResultNotification()
    {
        var notificationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseNotification = new ManualResetEventSlim();
        var adapter = new InputOriginAdapter { TrackingEnabled = true };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        model.BeforeInputOriginNotificationForTesting = result =>
        {
            if (result.InputSequence != 7 || result.Outcome != MapInputOriginOutcome.Changed) return;
            notificationEntered.TrySetResult();
            Assert.True(releaseNotification.Wait(TimeSpan.FromSeconds(5)));
        };
        await model.StartAsync();

        var input = Task.Run(() => adapter.RequestCamera(new MapCamera(new LngLat(7, 0), 2), 7));
        try
        {
            await notificationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => adapter.Applied.Any(snapshot => snapshot.InputOriginSequence == 7));
            Assert.Empty(adapter.InputOriginResults);
        }
        finally
        {
            releaseNotification.Set();
        }

        await input.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MapInputOriginOutcome.Changed, Assert.Single(adapter.InputOriginResults).Outcome);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_PendingApplyReplacementReportsSupersededAndDropsOriginForProgrammaticChange()
    {
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new InputOriginAdapter { TrackingEnabled = true, BlockApply = releaseApply };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            adapter.RequestCamera(new MapCamera(new LngLat(1, 0), 1), 11);
            adapter.RequestCamera(new MapCamera(new LngLat(2, 0), 2), 12);
            model.SetCamera(new MapCamera(new LngLat(3, 0), 3));

            var results = adapter.InputOriginResults.ToArray();
            Assert.Equal(
                [MapInputOriginOutcome.Changed, MapInputOriginOutcome.Superseded,
                    MapInputOriginOutcome.Changed, MapInputOriginOutcome.Superseded],
                results.Select(result => result.Outcome));
            Assert.Equal([11UL, 11UL, 12UL, 12UL], results.Select(result => result.InputSequence));
            Assert.Null(model.Snapshot.InputOriginSequence);

            releaseApply.TrySetResult();
            await Eventually(() => adapter.Applied.Any(snapshot => snapshot.Camera.Center.Longitude == 3));
            Assert.DoesNotContain(adapter.Applied, snapshot => snapshot.InputOriginSequence is 11UL or 12UL);
        }
        finally
        {
            releaseApply.TrySetResult();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputOrigin_StopOrDisposeRetiresUnsubmittedInput(bool dispose)
    {
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new InputOriginAdapter { TrackingEnabled = true, BlockApply = releaseApply };
        var model = new MapModel(adapter, Camera(), Viewport());
        try
        {
            await model.StartAsync();
            await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            adapter.RequestCamera(new MapCamera(new LngLat(8, 0), 2), 21);
            Assert.Equal(MapInputOriginOutcome.Changed, Assert.Single(adapter.InputOriginResults).Outcome);

            if (dispose)
                await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            else
                await model.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, adapter.InputOriginResults.Count(result =>
                result.InputSequence == 21 && result.Outcome == MapInputOriginOutcome.Superseded));
            Assert.Null(model.Snapshot.InputOriginSequence);
        }
        finally
        {
            releaseApply.TrySetResult();
            await model.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InputOrigin_CallbackFailureIsIsolatedAndReportedOutsideModelGate()
    {
        var adapter = new InputOriginAdapter { TrackingEnabled = true };
        await using var model = new MapModel(adapter, Camera(), Viewport());
        await model.StartAsync();
        var gate = typeof(MapModel).GetField("_gate", System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance)!.GetValue(model)!;
        var callbackObservedUnlockedGate = false;
        adapter.ResultCallback = _ =>
        {
            callbackObservedUnlockedGate = Task.Run(() =>
            {
                if (!Monitor.TryEnter(gate, TimeSpan.FromSeconds(2))) return false;
                try { return true; }
                finally { Monitor.Exit(gate); }
            }).GetAwaiter().GetResult();
            throw new InvalidOperationException("intentional origin callback failure");
        };
        adapter.FailureCallback = _ => throw new InvalidOperationException("intentional loss callback failure");

        var camera = new MapCamera(new LngLat(9, 0), 2);
        adapter.RequestCamera(camera, 31);

        Assert.True(callbackObservedUnlockedGate);
        Assert.Equal(camera, model.Snapshot.Camera);
        Assert.Equal([31UL], adapter.CallbackFailures);
    }

    [Fact]
    public async Task RelativeZoom_InputOriginUsesCurrentModelCameraAndViewport()
    {
        var adapter = new RelativeZoomAdapter { TrackingEnabled = true };
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), Viewport());
        await model.StartAsync();

        model.SetViewport(new MapViewport(200, 140, 1.5));
        var viewport = model.Snapshot.Viewport;
        model.SetCamera(new MapCamera(new LngLat(12, 4), 5));
        var beforeZoom = model.Snapshot.Camera;
        adapter.RequestRelativeZoom(0.5, new ScreenPoint(40, 80), 41);

        var snapshot = model.Snapshot;
        var result = Assert.Single(adapter.InputOriginResults);
        Assert.Equal(MapInputOriginOutcome.Changed, result.Outcome);
        Assert.Equal(41UL, snapshot.InputOriginSequence);
        Assert.Equal(snapshot.Camera, result.Camera);
        Assert.Equal(viewport, snapshot.Viewport);
        Assert.Equal(beforeZoom.Zoom + 0.5, snapshot.Camera.Zoom);
        Assert.NotEqual(beforeZoom.Center, snapshot.Camera.Center);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RelativeZoom_UsesLatestDesiredCameraAndExternalReturnToEarlierValue()
    {
        var holdApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new RelativeZoomAdapter { BlockApply = holdApply };
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
            new MapViewport(100, 100, 1));
        await model.StartAsync();
        await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var initial = model.Snapshot.Camera;
            var anchor = new ScreenPoint(72, 37);
            adapter.RequestRelativeZoom(-0.25, anchor, 1);
            adapter.RequestRelativeZoom(0.25, anchor, 2);
            Assert.Equal(initial.Zoom, model.Snapshot.Camera.Zoom);
            Assert.InRange(Math.Abs(initial.Center.Longitude - model.Snapshot.Camera.Center.Longitude), 0, 1e-10);
            Assert.InRange(Math.Abs(initial.Center.Latitude - model.Snapshot.Camera.Center.Latitude), 0, 1e-10);

            adapter.RequestRelativeZoom(0.25, anchor, 3);
            adapter.RequestRelativeZoom(0.25, anchor, 4);
            Assert.Equal(3.5, model.Snapshot.Camera.Zoom);
            model.SetCamera(initial); // New external revision, equal to a past camera value.
            adapter.RequestRelativeZoom(0.25, new ScreenPoint(50, 50), 5);
            Assert.Equal(3.25, model.Snapshot.Camera.Zoom);
            Assert.Equal(initial.Center, model.Snapshot.Camera.Center);
        }
        finally
        {
            holdApply.TrySetResult();
        }
    }

    [Fact]
    public async Task RelativeZoom_SharesSequenceWithCameraAndViewportAndConsumesClampNoOp()
    {
        var adapter = new RelativeZoomAdapter();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
            new MapViewport(100, 100, 1));
        await model.StartAsync();
        var revision = model.Snapshot.Revision;
        adapter.RequestRelativeZoom(-0.25, new ScreenPoint(50, 50), 1);
        Assert.Equal(revision, model.Snapshot.Revision);
        adapter.RequestCamera(new MapCamera(new LngLat(9, 0), 1), 1);
        adapter.RequestViewport(new MapViewport(80, 80, 1), 0);
        Assert.Equal(0, model.Snapshot.Camera.Zoom);
        Assert.Equal(100, model.Snapshot.Viewport.Width);
        adapter.RequestViewport(new MapViewport(80, 80, 1), 2);
        Assert.Equal(80, model.Snapshot.Viewport.Width);
        adapter.RequestRelativeZoom(0.25, new ScreenPoint(40, 40), 2);
        Assert.Equal(0, model.Snapshot.Camera.Zoom);
        adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 2), 3);
        adapter.RequestRelativeZoom(0.25, new ScreenPoint(40, 40), 4);
        Assert.Equal(2.25, model.Snapshot.Camera.Zoom);
        model.SetCamera(new MapCamera(new LngLat(0, 0), TileId.MaxZoomLevel));
        var maximumRevision = model.Snapshot.Revision;
        adapter.RequestRelativeZoom(0.25, new ScreenPoint(40, 40), 5);
        Assert.Equal(maximumRevision, model.Snapshot.Revision);
        adapter.RequestCamera(new MapCamera(new LngLat(1, 0), 3), 5);
        Assert.Equal(TileId.MaxZoomLevel, model.Snapshot.Camera.Zoom);
        adapter.RequestRelativeZoom(-0.25, new ScreenPoint(50, 50), 6);
        Assert.Equal(TileId.MaxZoomLevel - 0.25, model.Snapshot.Camera.Zoom);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapRelativeZoomRequestedEventArgs(double.NaN, new ScreenPoint(0, 0), 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapRelativeZoomRequestedEventArgs(1, new ScreenPoint(double.PositiveInfinity, 0), 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapRelativeZoomRequestedEventArgs(1, new ScreenPoint(0, double.NegativeInfinity), 5));
    }

    [Fact]
    public async Task RelativeZoom_OptionalSubscriptionIsRemovedOnDispose()
    {
        var adapter = new RelativeZoomAdapter();
        var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
            new MapViewport(100, 100, 1));
        Assert.Equal(1, adapter.RelativeZoomSubscriberCount);
        await model.DisposeAsync();
        Assert.Equal(0, adapter.RelativeZoomSubscriberCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RelativeZoom_SequenceAndStopLinearizeBeforeBlockedInput()
    {
        var adapter = new RelativeZoomAdapter();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
            new MapViewport(100, 100, 1));
        await model.StartAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        model.BeforeInputGateForTesting = sequence =>
        {
            if (sequence != 1) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        var older = Task.Run(() => adapter.RequestRelativeZoom(0.25, new ScreenPoint(50, 50), 1));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        adapter.RequestCamera(new MapCamera(new LngLat(8, 0), 4), 2);
        release.Set();
        await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new MapCamera(new LngLat(8, 0), 4), model.Snapshot.Camera);

        using var stopEntered = new ManualResetEventSlim();
        using var stopRelease = new ManualResetEventSlim();
        model.BeforeInputGateForTesting = sequence =>
        {
            if (sequence != 3) return;
            stopEntered.Set();
            Assert.True(stopRelease.Wait(TimeSpan.FromSeconds(5)));
        };
        var pending = Task.Run(() => adapter.RequestRelativeZoom(0.25, new ScreenPoint(50, 50), 3));
        Assert.True(stopEntered.Wait(TimeSpan.FromSeconds(5)));
        var stopping = model.StopAsync();
        stopRelease.Set();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await stopping;
        Assert.Equal(new MapCamera(new LngLat(8, 0), 4), model.Snapshot.Camera);
    }

    [Fact]
    public async Task A5_ContentSwapUsesOnlyNewBindingCoverageAndBorrowedResourcesAreNotDisposed()
    {
        var first = CreateContent(AttributionPolicy.RequireResolved);
        var second = CreateContent(AttributionPolicy.RequireResolved);
        var adapter = new Adapter();
        await using var model = new MapModel(adapter, Camera(), Viewport());
        model.SetContent(first.Content);
        var oldKey = Assert.Single(model.Snapshot.Attribution.CoveredResources, key => key.Kind == AttributionResourceKind.Data);
        model.SetContent(second.Content);
        var newKey = Assert.Single(model.Snapshot.Attribution.CoveredResources, key => key.Kind == AttributionResourceKind.Data);
        Assert.NotEqual(oldKey.BindingId, newKey.BindingId);
        Assert.DoesNotContain(model.Snapshot.Attribution.CoveredResources, key => key.BindingId == oldKey.BindingId);
        await model.DisposeAsync();
        Assert.Equal(0, first.Source.DisposeCalls);
        Assert.Equal(0, second.Source.DisposeCalls);
    }

    private static MapCamera Camera() => new(new LngLat(0, 0), 0);
    private static MapViewport Viewport() => new(0, 0, 1);
    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("not required"))];

    [Fact]
    public async Task Attribution_SupplementChangesDisplayButNotAuditOrStrictAcceptance()
    {
        var resolved = CreateContent(AttributionPolicy.RequireResolved).Content;
        var missing = MapSourceBinding.CreateCaller(resolved.Sources[0].Source, resolved.Style.Style, "s", "source-id",
            AttributionResourceOriginKind.Caller, []);
        var supplement = new AttributionEntry("host", "Supplement", []);
        await using var model = new MapModel(new Adapter(), Camera(), Viewport());
        model.SetContent(resolved);
        var original = model.Snapshot.Attribution;
        model.SetContent(With(resolved.Sources, AttributionPolicy.RequireResolved, supplement));
        Assert.Same(supplement, model.Snapshot.Attribution.SupplementalEntry);
        Assert.Equal(original.CoveredResources, model.Snapshot.Attribution.CoveredResources);
        Assert.Equal(original.ComplianceState, model.Snapshot.Attribution.ComplianceState);
        Assert.Empty(model.Snapshot.Attribution.SourceGaps); // Valid NotRequired.

        Assert.Throws<InvalidOperationException>(() => model.SetContent(With([missing], AttributionPolicy.RequireResolved, null)));
        Assert.Throws<InvalidOperationException>(() => model.SetContent(With([missing], AttributionPolicy.RequireResolved, supplement)));
        model.SetContent(With([missing], AttributionPolicy.AllowUnknown, null));
        var before = model.Snapshot.Attribution;
        model.SetContent(With([missing], AttributionPolicy.AllowUnknown, supplement));
        var after = model.Snapshot.Attribution;
        Assert.Equal(before.ComplianceState, after.ComplianceState);
        Assert.Equal(before.CoveredResources, after.CoveredResources);
        Assert.Equal((before.SourceGaps[0].SourceId, before.SourceGaps[0].Reason),
            (Assert.Single(after.SourceGaps).SourceId, after.SourceGaps[0].Reason));

        MapContent With(IReadOnlyList<MapSourceBinding> bindings, AttributionPolicy policy, AttributionEntry? added) =>
            new(bindings, resolved.Style, resolved.RuntimeBinding, [], policy, includeUnusedDeclarations: false, added);
    }

    [Fact]
    public async Task Attribution_SourceGapsOnlyReportVisibleDataAndDoNotHideNotRequiredConflicts()
    {
        const string json = """
            {"version":8,"glyphs":"glyph/{fontstack}/{range}","sources":{
             "missing":{"type":"vector","tiles":["x"],"attribution":" "},
             "invalid":{"type":"vector","tiles":["x"],"attribution":"OVERSIZE"},
             "conflict":{"type":"vector","tiles":["x"],"attribution":"Ordinary attribution"},
             "hidden":{"type":"vector","tiles":["x"]}},
             "layers":[
              {"id":"m","type":"symbol","source":"missing","source-layer":"r","layout":{"text-field":"A"}},
              {"id":"i","type":"line","source":"invalid","source-layer":"r"},
              {"id":"c","type":"line","source":"conflict","source-layer":"r"},
              {"id":"h","type":"line","source":"hidden","source-layer":"r","minzoom":11}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json.Replace("OVERSIZE", new string('X', 4097))),
            new StyleBaseLocation("base"));
        var sources = context.Style.Sources.Select(s => MapSourceBinding.CreateCaller(new Source(s.Id), context.Style, s.Id, s.Id,
            AttributionResourceOriginKind.Caller, s.Id == "conflict" ? Inputs() : [])).ToArray();
        var glyph = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyph/{fontstack}/{range}",
            "glyph/{fontstack}/{range}", AttributionResourceOriginKind.Caller, []);
        var content = new MapContent(sources, MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()), [glyph], AttributionPolicy.AllowUnknown);
        await using var model = new MapModel(new Adapter(), new MapCamera(default, 2), Viewport());
        model.SetContent(content);
        var snapshot = model.Snapshot.Attribution;
        Assert.Contains(snapshot.Issues, x => x.Key.Kind == AttributionResourceKind.Glyphs);
        Assert.Empty(snapshot.Entries);
        Assert.Equal(new[] { ("missing", AttributionSourceGapReason.Missing), ("invalid", AttributionSourceGapReason.Unreadable),
            ("conflict", AttributionSourceGapReason.Unreadable) }, snapshot.SourceGaps.Select(x => (x.SourceId, x.Reason)));
    }

    private static Setup CreateContent(AttributionPolicy policy)
    {
        var context = Context(); var resolver = new Resolver(); var runtime = new StyleRuntimeBinding(context, resolver); var source = new Source("s");
        var sourceBinding = MapSourceBinding.CreateCaller(source, context.Style, "s", "source-id", AttributionResourceOriginKind.Caller, Inputs());
        var style = MapStyleBinding.Create(context.Style, Inputs());
        return new Setup(context, runtime, source, new MapContent([sourceBinding], style, runtime, Array.Empty<MapAssetBinding>(), policy));
    }

    private static Setup CreateSymbolContent(string layout, double minZoom = 0,
        IReadOnlyList<AttributionDeclarationInput>? spriteInputs = null)
    {
        var json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"symbol\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"r\",\"minzoom\":"
            + minZoom.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"layout\":{" + layout + "}}]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver()); var source = new Source("s");
        var sourceBinding = MapSourceBinding.CreateCaller(source, context.Style, "s", "source", AttributionResourceOriginKind.Caller, Inputs());
        var style = MapStyleBinding.Create(context.Style, Inputs());
        var glyph = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyphs", "glyphs", AttributionResourceOriginKind.Caller, Inputs());
        var sprite = MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, "sprite", "sprite", AttributionResourceOriginKind.Caller, spriteInputs ?? Inputs());
        return new Setup(context, runtime, source, new MapContent([sourceBinding], style, runtime, [glyph, sprite], AttributionPolicy.RequireResolved));
    }

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"r\"}]}"u8,
        new StyleBaseLocation("base"));

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { timeout.Token.ThrowIfCancellationRequested(); await Task.Delay(10, timeout.Token); }
    }

    private static Task CurrentApplyCompletion(MapModel model) =>
        (Task)typeof(MapModel).GetField("_applyCompletion", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(model)!;

    private sealed record Setup(StyleDocumentContext Context, StyleRuntimeBinding Runtime, Source Source, MapContent Content);

    private sealed class Source(string id) : IMvtTileSource, IAsyncDisposable
    {
        public int DisposeCalls;
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 30, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) => new(MvtFetchResult.FromData(tile, [1]));
        public ValueTask DisposeAsync() { Interlocked.Increment(ref DisposeCalls); return ValueTask.CompletedTask; }
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private class Adapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
        public ConcurrentQueue<MapSnapshot> Applied { get; } = new();
        public TaskCompletionSource ApplyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockApply { get; init; }
        public TaskCompletionSource? BlockStop { get; init; }
        public TaskCompletionSource? BlockDispose { get; init; }
        public bool WaitForCancellation { get; init; }
        public Action? CancellationCallback { get; set; }
        public Func<ValueTask>? ApplyCallback { get; set; }
        public Func<ValueTask>? StopCallback { get; set; }
        public Func<ValueTask>? DisposeCallback { get; set; }
        private int _applyCallbackInvoked;
        private int _stopCallbackInvoked;
        private int _disposeCallbackInvoked;
        public int DisposeCalls;
        public int StopCalls;
        public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
        {
            Applied.Enqueue(snapshot); ApplyEntered.TrySetResult();
            if (ApplyCallback is not null && Interlocked.Exchange(ref _applyCallbackInvoked, 1) == 0) await ApplyCallback();
            if (BlockApply is not null) await BlockApply.Task.WaitAsync(cancellationToken);
            if (WaitForCancellation)
            {
                using var registration = cancellationToken.Register(() => CancellationCallback?.Invoke());
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }
        public async ValueTask StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref StopCalls);
            StopEntered.TrySetResult();
            if (StopCallback is not null && Interlocked.Exchange(ref _stopCallbackInvoked, 1) == 0) await StopCallback();
            if (BlockStop is not null) await BlockStop.Task;
        }
        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            DisposeEntered.TrySetResult();
            if (DisposeCallback is not null && Interlocked.Exchange(ref _disposeCallbackInvoked, 1) == 0) await DisposeCallback();
            if (BlockDispose is not null) await BlockDispose.Task;
        }
        public void RequestCamera(MapCamera camera, ulong sequence) => CameraRequested?.Invoke(this, new MapCameraRequestedEventArgs(camera, sequence));
        public void RequestViewport(MapViewport viewport, ulong sequence) => ViewportRequested?.Invoke(this, new MapViewportRequestedEventArgs(viewport, sequence));
        public void Invalidate(ulong revision, ulong sequence) => FrameInvalidated?.Invoke(this, new MapFrameInvalidatedEventArgs(revision, sequence));
    }

    private class InputOriginAdapter : Adapter, IMapInputOriginCapability
    {
        private int _trackingEnabled;

        public ConcurrentQueue<MapInputOriginResult> InputOriginResults { get; } = new();
        public ConcurrentQueue<ulong> CallbackFailures { get; } = new();
        public Action<MapInputOriginResult>? ResultCallback { get; set; }
        public Action<ulong>? FailureCallback { get; set; }

        public bool TrackingEnabled
        {
            get => Volatile.Read(ref _trackingEnabled) != 0;
            set => Volatile.Write(ref _trackingEnabled, value ? 1 : 0);
        }

        bool IMapInputOriginCapability.IsInputOriginTrackingEnabled => TrackingEnabled;

        void IMapInputOriginCapability.OnInputOriginResult(MapInputOriginResult result)
        {
            InputOriginResults.Enqueue(result);
            ResultCallback?.Invoke(result);
        }

        void IMapInputOriginCapability.OnInputOriginCallbackFailure(ulong inputSequence)
        {
            CallbackFailures.Enqueue(inputSequence);
            FailureCallback?.Invoke(inputSequence);
        }
    }

    private sealed class WheelAdapter : InputOriginAdapter, IMapWheelStepInputAdapter
    {
        public MapWheelStepInput WheelStepInput { get; } = new();
    }

    private sealed class AnimationAdapter : InputOriginAdapter, IMapConditionalCameraInputAdapter
    {
        public MapConditionalCameraInput ConditionalCameraInput { get; } = new();
    }

    [Fact]
    public async Task ConditionalPanReleaseVersionUsesTheCameraAndViewportButPreservesOtherState()
    {
        var adapter = new AnimationAdapter { TrackingEnabled = true };
        var viewport = new MapViewport(320, 240, 1);
        await using var model = new MapModel(adapter, new MapCamera(default, 2), viewport);
        Assert.Null(adapter.ConditionalCameraInput.Read());
        await model.StartAsync();
        var initial = adapter.ConditionalCameraInput.Read()!.Value;
        model.SetCamera(initial.Camera);
        model.SetViewport(viewport);
        var overlay = new MapMarker("s5a", new LngLat(1, 1), new MapOverlayColor(1, 2, 3, 255));
        var content = CreateContent(AttributionPolicy.RequireResolved).Content;
        model.SetContent(content);
        model.AddOverlay(overlay);
        Assert.Equal(initial, adapter.ConditionalCameraInput.Read());
        var noOp = adapter.ConditionalCameraInput.Submit(1, new(initial.Version, initial.Camera))!.Value;
        Assert.Equal(ConditionalCameraOutcome.NoOp, noOp.Outcome);
        Assert.Equal(initial.Version, noOp.State.Version);
        var first = adapter.ConditionalCameraInput.Submit(2, new(initial.Version, new MapCamera(default, 4)))!.Value;
        Assert.Equal(ConditionalCameraOutcome.Applied, first.Outcome);
        Assert.Same(content, model.Snapshot.Content);
        Assert.Single(model.Snapshot.Overlays);
        model.SetViewport(new MapViewport(640, 240, 2));
        model.SetViewport(viewport);
        var refused = adapter.ConditionalCameraInput.Submit(3, new(first.State.Version, initial.Camera))!.Value;
        Assert.Equal(ConditionalCameraOutcome.ConditionNotMet, refused.Outcome);
        Assert.Equal(viewport, refused.State.Viewport);
        Assert.NotEqual(first.State.Version, refused.State.Version);
        Assert.NotEqual(3UL, model.Snapshot.InputOriginSequence);
        Assert.Contains(adapter.InputOriginResults, x => x.InputSequence == 3
            && x.RejectionReason == InputRejectionReason.ConditionalCameraVersionMismatch);
        await model.StopAsync();
        Assert.Null(adapter.ConditionalCameraInput.Read());
        await model.StartAsync();
        Assert.NotEqual(refused.State.Version.Run, adapter.ConditionalCameraInput.Read()!.Value.Version.Run);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalPanReleaseCannotOverwriteAnExternalCameraAtOrAfterTheGate(bool afterGate)
    {
        var adapter = new AnimationAdapter { TrackingEnabled = true };
        var external = new MapCamera(new LngLat(1, 1), 7);
        var target = new MapCamera(default, 4);
        await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 240, 1));
        await model.StartAsync();
        var initial = adapter.ConditionalCameraInput.Read()!.Value;
        if (afterGate)
            adapter.ResultCallback = r => { if (r.InputSequence == 1) model.SetCamera(external); };
        else
            model.BeforeInputGateForTesting = _ => model.SetCamera(external);
        var frame = adapter.ConditionalCameraInput.Submit(1, new(initial.Version, target))!.Value;
        Assert.Equal(afterGate ? ConditionalCameraOutcome.Applied : ConditionalCameraOutcome.ConditionNotMet, frame.Outcome);
        Assert.Equal(afterGate ? target : external, frame.State.Camera);
        Assert.Equal(external, model.Snapshot.Camera);
        if (afterGate)
        {
            var next = adapter.ConditionalCameraInput.Submit(2, new(frame.State.Version, target))!.Value;
            Assert.Equal(ConditionalCameraOutcome.ConditionNotMet, next.Outcome);
            Assert.Equal(external, model.Snapshot.Camera);
        }
    }

    [Theory]
    [InlineData("same")]
    [InlineData("viewport")]
    [InlineData("content")]
    [InlineData("overlay")]
    [InlineData("away-and-back")]
    public async Task WheelVersionInvalidatesOnlyForCameraChanges(string change)
    {
        var adapter = new WheelAdapter();
        var camera = new MapCamera(new LngLat(1, 1), 12.09);
        await using var model = new MapModel(adapter, camera, new MapViewport(320, 240, 1));
        await model.StartAsync();
        var version = adapter.WheelStepInput.ReadVersion();
        Assert.NotNull(version);
        switch (change)
        {
            case "same": model.SetCamera(camera); break;
            case "viewport": model.SetViewport(new MapViewport(640, 240, 2)); break;
            case "content": model.SetContent(CreateContent(AttributionPolicy.RequireResolved).Content); break;
            case "overlay": model.AddOverlay(new MapMarker("s3", new LngLat(1, 1), new MapOverlayColor(1, 2, 3, 255))); break;
            case "away-and-back":
                model.SetCamera(new MapCamera(camera.Center, 13));
                model.SetCamera(camera);
                break;
        }
        Assert.Equal(change != "away-and-back", version == adapter.WheelStepInput.ReadVersion());
        Assert.Equal(camera, model.Snapshot.Camera);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WheelStepBranchesUseTheGatedCameraAndReturnTheExactVersion(bool unknown, bool noStep)
    {
        var adapter = new WheelAdapter { TrackingEnabled = true };
        await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 240, 1));
        Assert.Null(adapter.WheelStepInput.ReadVersion());
        await model.StartAsync();
        var initial = adapter.WheelStepInput.ReadVersion();
        if (!unknown)
            model.BeforeInputGateForTesting = _ => model.SetCamera(new MapCamera(default, 12.09));
        var anchor = new ScreenPoint(160, 120);
        var result = adapter.WheelStepInput.Submit(1,
            new(new(2, 0.1), new(noStep ? 0 : 1, 0.5), unknown ? null : initial, anchor));
        Assert.NotNull(result);
        Assert.False(result.Value.UsedAccumulated);
        Assert.Equal(!noStep, result.Value.Changed);
        Assert.Equal(unknown ? (noStep ? 2 : 2.25) : (noStep ? 12.09 : 12.25), result.Value.Camera.Zoom);
        Assert.Equal(adapter.WheelStepInput.ReadVersion(), result.Value.Version);
        model.BeforeInputGateForTesting = null;
        model.SetCamera(new MapCamera(default, 16));
        Assert.NotEqual(adapter.WheelStepInput.ReadVersion(), result.Value.Version);
    }

    [Fact]
    public async Task DoubleClickZoomUsesLatestDesiredInsideGate()
    {
        var adapter = new WheelAdapter { TrackingEnabled = true };
        var viewport = new MapViewport(320, 240, 1);
        await using var model = new MapModel(adapter, new MapCamera(default, 14), viewport);
        await model.StartAsync();
        var desired = new MapCamera(new LngLat(35, 12), 12.09);
        model.BeforeInputGateForTesting = _ => model.SetCamera(desired);
        var anchor = new ScreenPoint(84, 70);
        var result = adapter.WheelStepInput.Submit(1, WheelStepRequest.ForDoubleClick(false, anchor));
        Assert.True(result?.Changed);
        Assert.Equal(MapWheelStepCamera.AtZoom(desired, viewport, 13.09, anchor), model.Snapshot.Camera);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, -1)]
    [InlineData(true, 1)]
    [InlineData(true, -1)]
    public async Task ZoomOutReachesZeroAtEitherMercatorEdge(bool doubleClick, int hemisphere)
    {
        var adapter = new WheelAdapter { TrackingEnabled = true };
        var before = new MapCamera(new LngLat(76, 84 * hemisphere), 0.25);
        await using var model = new MapModel(adapter, before, new MapViewport(1280, 784, 1));
        await model.StartAsync();
        var anchor = new ScreenPoint(640, 392 + 208 * hemisphere);
        WheelStepRequest Request() => doubleClick ? WheelStepRequest.ForDoubleClick(true, anchor)
            : new(new(-1, 0), new(-1, 0), adapter.WheelStepInput.ReadVersion(), anchor);
        var first = adapter.WheelStepInput.Submit(1, Request());
        Assert.True(first?.Changed);
        var after = model.Snapshot;
        Assert.Equal(0, after.Camera.Zoom);
        Assert.Equal(hemisphere * WebMercator.MaxLatitudeDegrees, after.Camera.Center.Latitude);
        Assert.Equal(before.Center.Longitude, after.Camera.Center.Longitude, 10);
        var repeat = adapter.WheelStepInput.Submit(2, Request());
        Assert.False(repeat?.Changed);
        Assert.Same(after, model.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReentrantWheelAfterGateCommitUsesSettledRemainderWithoutTakingExtraSequenceInsideCallback()
    {
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new WheelAdapter { TrackingEnabled = true, BlockApply = releaseApply };
        await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 240, 1));
        await model.StartAsync();
        // Keep the initial apply in flight so input #2 replaces pending input #1.
        try
        {
            await adapter.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var interaction = new MapInputInteraction();
            ulong sequence = 0;
            bool Wheel(double quantity) => interaction.HandleWheel(quantity, new ScreenPoint(40, 50),
                adapter.WheelStepInput.ReadVersion, request => adapter.WheelStepInput.Submit(++sequence, request));
            var observations = new ConcurrentQueue<(double Zoom, ulong Before, bool Handled, ulong After)>();
            adapter.ResultCallback = result =>
            {
                if (result.InputSequence != 1 || result.Outcome != MapInputOriginOutcome.Changed) return;
                var zoom = model.Snapshot.Camera.Zoom;
                var before = sequence;
                var handled = Wheel(0.9);
                observations.Enqueue((zoom, before, handled, sequence));
            };
            Assert.True(Wheel(0.6));
            Assert.Equal(0ul, sequence);
            Assert.True(Wheel(0.5));
            Assert.Equal(2ul, sequence);
            Assert.Equal(2.5, model.Snapshot.Camera.Zoom);
            Assert.Empty(adapter.CallbackFailures);
            Assert.Equal((2.25, 1ul, true, 1ul), Assert.Single(observations));
            Assert.Contains(adapter.InputOriginResults, result =>
                result.InputSequence == 1 && result.Outcome == MapInputOriginOutcome.Superseded);
        }
        finally
        {
            releaseApply.TrySetResult();
        }
    }

    private sealed class RelativeZoomAdapter : InputOriginAdapter, IMapRelativeZoomInputAdapter
    {
        public event EventHandler<MapRelativeZoomRequestedEventArgs>? RelativeZoomRequested;
        public int RelativeZoomSubscriberCount => RelativeZoomRequested?.GetInvocationList().Length ?? 0;

        public void RequestRelativeZoom(double zoomDelta, ScreenPoint anchor, ulong sequence) =>
            RelativeZoomRequested?.Invoke(this, new MapRelativeZoomRequestedEventArgs(zoomDelta, anchor, sequence));
    }
}
