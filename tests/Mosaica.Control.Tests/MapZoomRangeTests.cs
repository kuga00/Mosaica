using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control.Tests;

// C1: the effective zoom range is one normalized value carried by every snapshot,
// and every camera the model publishes is inside it.
public sealed class MapZoomRangeTests
{
    private static readonly MapViewport View = new(320, 240, 1);
    private static readonly ScreenPoint Corner = new(260, 40);

    [Fact]
    public void NormalizeCorrectsAnInvertedRangeAndRejectsNonPhysicalBounds()
    {
        var inverted = MapZoomRange.Normalize(19, 18);
        Assert.Equal(19, inverted.Minimum);
        Assert.Equal(19, inverted.Maximum);
        Assert.Equal(MapZoomRange.Normalize(10, 16), MapZoomRange.Normalize(10, 16));
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.001, TileId.MaxZoomLevel + 0.001 })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => MapZoomRange.Normalize(bad, 10));
            Assert.Throws<ArgumentOutOfRangeException>(() => MapZoomRange.Normalize(0, bad));
        }
    }

    [Theory]
    [InlineData(2, 16, 15.9, 1, 16)]      // wheel in: stops at the maximum
    [InlineData(2, 16.1, 16, 1, 16.1)]    // an off-grid maximum is reached exactly
    [InlineData(2.1, 16, 2.25, -1, 2.1)]  // an off-grid minimum is reached exactly
    [InlineData(10, 16, 10, -1, 10)]      // already at the minimum: no change
    public async Task WheelStopsAtTheEffectiveEdge(double min, double max, double start, int steps, double expected)
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(min, max));
        await using var model = new MapModel(adapter, new MapCamera(default, start), View);
        await model.StartAsync();
        var result = adapter.WheelStepInput.Submit(1, new(new(steps, 0), new(steps, 0), adapter.WheelStepInput.ReadVersion(), Corner));
        Assert.Equal(expected, model.Snapshot.Camera.Zoom);
        Assert.Equal(expected != start, result!.Value.Changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoubleClickStopsAtTheEdgeWithTheAnchorFixed(bool shift)
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(139.7, 35.6), shift ? 10.5 : 15.5), View);
        await model.StartAsync();
        var before = model.Snapshot;
        adapter.WheelStepInput.Submit(1, WheelStepRequest.ForDoubleClick(shift, Corner));
        Assert.Equal(shift ? 10 : 16, model.Snapshot.Camera.Zoom);
        AssertAnchorFixed(before, model.Snapshot, Corner);
    }

    [Fact]
    public async Task RelativeZoomStopsAtTheEdgeWithTheAnchorFixed()
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(139.7, 35.6), 15), View);
        await model.StartAsync();
        var before = model.Snapshot;
        adapter.RequestRelativeZoom(3, Corner, 1);
        Assert.Equal(16, model.Snapshot.Camera.Zoom);
        AssertAnchorFixed(before, model.Snapshot, Corner);
        adapter.RequestRelativeZoom(-20, Corner, 2);
        Assert.Equal(10, model.Snapshot.Camera.Zoom);
    }

    [Fact]
    public async Task PinchStopsAtTheEdgeWithTheAnchorFixed()
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(139.7, 35.6), 15.5), View);
        await model.StartAsync();
        var basis = adapter.TouchCameraInput.Read()!.Value;
        var response = adapter.TouchCameraInput.Submit(1, new(basis, Corner, Corner, 4))!.Value;
        Assert.Equal(ConditionalCameraOutcome.Applied, response.Outcome);
        Assert.Equal(16, model.Snapshot.Camera.Zoom);
        AssertAnchorFixed(basis.Snapshot, model.Snapshot, Corner);
        var next = adapter.TouchCameraInput.Read()!.Value;
        adapter.TouchCameraInput.Submit(2, new(next, Corner, Corner, -20));
        Assert.Equal(10, model.Snapshot.Camera.Zoom);
    }

    [Fact]
    public async Task AbsoluteCamerasAreClampedAtTheModelBoundaryKeepingTheCenter()
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        await using var model = new MapModel(adapter, new MapCamera(default, 12), View);
        await model.StartAsync();
        var center = new LngLat(139.7, 35.6);

        model.SetCamera(new MapCamera(center, 20));
        Assert.Equal(new MapCamera(center, 16), model.Snapshot.Camera);
        model.SetCamera(new MapCamera(center, 3));
        Assert.Equal(new MapCamera(center, 10), model.Snapshot.Camera);

        adapter.RequestCamera(new MapCamera(center, 25), 1);
        Assert.Equal(new MapCamera(center, 16), model.Snapshot.Camera);

        var start = adapter.ConditionalCameraInput.Read()!.Value;
        var conditional = adapter.ConditionalCameraInput.Submit(2, new(start.Version, new MapCamera(center, 0)))!.Value;
        Assert.Equal(ConditionalCameraOutcome.Applied, conditional.Outcome);
        Assert.Equal(new MapCamera(center, 10), model.Snapshot.Camera);
    }

    [Fact]
    public async Task SetCameraOutsideThePhysicalRangeIsStillRejected()
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        await using var model = new MapModel(adapter, new MapCamera(default, 12), View);
        var before = model.Snapshot;
        // The public constructor rejects these; the unvalidated one reaches SetCamera's own check.
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(default, TileId.MaxZoomLevel + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(default, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(default, double.NaN));
        var unchecked_ = typeof(MapCamera).GetConstructor(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(LngLat), typeof(double), typeof(bool)])!;
        foreach (var zoom in new[] { TileId.MaxZoomLevel + 1d, -1d, double.NaN, double.PositiveInfinity })
        {
            var camera = (MapCamera)unchecked_.Invoke([default(LngLat), zoom, true]);
            Assert.Throws<ArgumentOutOfRangeException>(() => model.SetCamera(camera));
        }
        Assert.Same(before, model.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ARangeOnlyChangePublishesARevisionAndTheNextInputStopsAtTheNewEdge()
    {
        var adapter = new RangeAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 14), View);
        await model.StartAsync();
        var before = model.Snapshot;
        var changes = new List<MapSnapshotChangedEventArgs>();
        model.SnapshotChanged += (_, args) => { lock (changes) changes.Add(args); };

        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(0, 16));

        var after = model.Snapshot;
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Equal(before.Camera, after.Camera);
        Assert.Equal(MapZoomRange.Normalize(0, 16), after.ZoomRange);
        await Eventually(() => adapter.Applied.Any(snapshot => ReferenceEquals(snapshot, after)));
        await Eventually(() => { lock (changes) return changes.Any(change => ReferenceEquals(change.Current, after)); });

        for (var i = 0; i < 20; i++)
            adapter.WheelStepInput.Submit((ulong)i + 1, new(new(1, 0), new(1, 0), adapter.WheelStepInput.ReadVersion(), Corner));
        Assert.Equal(16, model.Snapshot.Camera.Zoom);

        // The same range again is a no-op.
        var revision = model.Snapshot.Revision;
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(0, 16));
        Assert.Equal(revision, model.Snapshot.Revision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ARangeThatExcludesTheCameraMovesRangeAndCameraInOneSnapshot()
    {
        var adapter = new RangeAdapter();
        var center = new LngLat(139.7, 35.6);
        await using var model = new MapModel(adapter, new MapCamera(center, 17), View);
        var before = model.Snapshot;
        var changes = new List<MapSnapshotChangedEventArgs>();
        model.SnapshotChanged += (_, args) => { lock (changes) changes.Add(args); };

        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(0, 16));

        Assert.Equal(before.Revision + 1, model.Snapshot.Revision);
        Assert.Equal(new MapCamera(center, 16), model.Snapshot.Camera);
        Assert.Equal(16, model.Snapshot.ZoomRange.Maximum);
        await Eventually(() => { lock (changes) return changes.Count == 1; });
        Assert.Same(before, changes[0].Previous);
    }

    [Fact]
    public async Task OverlayStartAndStopRebuildsKeepTheRange()
    {
        var adapter = new RangeAdapter();
        var range = MapZoomRange.Normalize(10, 16);
        adapter.ZoomRangeInput.Submit(range);
        await using var model = new MapModel(adapter, new MapCamera(default, 12), View);
        Assert.Equal(range, model.Snapshot.ZoomRange);

        model.AddOverlay(new MapMarker("m", new LngLat(1, 1), new MapOverlayColor(1, 2, 3, 255)));
        Assert.Equal(range, model.Snapshot.ZoomRange);

        await model.StartAsync();
        Assert.True(model.Snapshot.IsRunning);
        Assert.Equal(range, model.Snapshot.ZoomRange);

        await model.StopAsync();
        Assert.False(model.Snapshot.IsRunning);
        Assert.Equal(range, model.Snapshot.ZoomRange);

        model.SetViewport(new MapViewport(200, 100, 1));
        Assert.Equal(range, model.Snapshot.ZoomRange);
    }

    [Fact]
    public async Task TheModelStartsWithTheHostRangeAndReleasesTheInputOnDispose()
    {
        var adapter = new RangeAdapter();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(10, 16));
        var model = new MapModel(adapter, new MapCamera(default, 20), View);
        Assert.Equal(16, model.Snapshot.Camera.Zoom);
        Assert.Equal(MapZoomRange.Normalize(10, 16), model.Snapshot.ZoomRange);
        Assert.Equal(0UL, model.Snapshot.Revision);

        await model.DisposeAsync();
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(0, 5));
        Assert.Equal(MapZoomRange.Normalize(0, 5), adapter.ZoomRangeInput.Requested);
    }

    [Fact]
    public async Task AnAttributionRejectionLeavesRangeAndCameraUnchanged()
    {
        // The sprite is unresolved and only referenced from zoom 5, so the
        // content is accepted at zoom 2 and rejected at zoom 6.
        var content = SymbolContent();
        var adapter = new RangeAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 2), View);
        model.SetContent(content);
        var before = model.Snapshot;

        Assert.Throws<InvalidOperationException>(() => adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(6, 16)));

        Assert.Same(before, model.Snapshot);
        Assert.Equal(MapZoomRange.Physical, adapter.ZoomRangeInput.Requested);
        adapter.ZoomRangeInput.Submit(MapZoomRange.Normalize(1, 4));
        Assert.Equal(MapZoomRange.Normalize(1, 4), model.Snapshot.ZoomRange);
    }

    private static void AssertAnchorFixed(MapSnapshot before, MapSnapshot after, ScreenPoint anchor)
    {
        var ground = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(anchor);
        var projected = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Project(new RenderInputPoint.World(ground));
        Assert.InRange(Math.Abs(projected.X - anchor.X), 0, .001);
        Assert.InRange(Math.Abs(projected.Y - anchor.Y), 0, .001);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { timeout.Token.ThrowIfCancellationRequested(); await Task.Delay(10, timeout.Token); }
    }

    private static MapContent SymbolContent()
    {
        var json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"symbol\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"r\",\"minzoom\":5,\"layout\":{\"icon-image\":\"marker\"}}]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        IReadOnlyList<AttributionDeclarationInput> inputs =
            [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("not required"))];
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var source = MapSourceBinding.CreateCaller(new Source("s"), context.Style, "s", "source", AttributionResourceOriginKind.Caller, inputs);
        var glyph = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyphs", "glyphs", AttributionResourceOriginKind.Caller, inputs);
        var sprite = MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, "sprite", "sprite", AttributionResourceOriginKind.Caller, []);
        return new MapContent([source], MapStyleBinding.Create(context.Style, inputs), runtime, [glyph, sprite], AttributionPolicy.RequireResolved);
    }

    private sealed class Source(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 30, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) => new(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class RangeAdapter : IMapPresentationAdapter, IMapRelativeZoomInputAdapter, IMapWheelStepInputAdapter,
        IMapConditionalCameraInputAdapter, IMapTouchCameraInputAdapter, IMapZoomRangeInputAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public event EventHandler<MapRelativeZoomRequestedEventArgs>? RelativeZoomRequested;
        public System.Collections.Concurrent.ConcurrentQueue<MapSnapshot> Applied { get; } = new();
        public MapWheelStepInput WheelStepInput { get; } = new();
        public MapConditionalCameraInput ConditionalCameraInput { get; } = new();
        public MapTouchCameraInput TouchCameraInput { get; } = new();
        public MapZoomRangeInput ZoomRangeInput { get; } = new();
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) { Applied.Enqueue(snapshot); return ValueTask.CompletedTask; }
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void RequestCamera(MapCamera camera, ulong sequence) => CameraRequested?.Invoke(this, new MapCameraRequestedEventArgs(camera, sequence));
        public void RequestRelativeZoom(double delta, ScreenPoint anchor, ulong sequence) =>
            RelativeZoomRequested?.Invoke(this, new MapRelativeZoomRequestedEventArgs(delta, anchor, sequence));
    }
}
