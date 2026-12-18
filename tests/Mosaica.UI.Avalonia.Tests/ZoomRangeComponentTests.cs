using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

// C1: MinimumZoom/MaximumZoom work on the public path (MapControl.Map) before and
// after the model exists, every entry point stays in the effective range, and the
// public contract for invalid values is kept per entry point.
[Collection("AvaloniaHeadless")]
public sealed class ZoomRangeComponentTests
{
    private const string Background = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}}]}""";
    private static readonly Point Corner = new(320, 60);

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RangeCanBeSetBeforeOrAfterTheMapIsRead(bool before) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 1 };
            var window = WindowFor(map);
            try
            {
                if (before) { map.MinimumZoom = 2; map.MaximumZoom = 18; }
                var model = map.Map;
                if (!before) { map.MinimumZoom = 2; map.MaximumZoom = 18; }
                Assert.Equal(2, map.MinimumZoom);
                Assert.Equal(18, map.MaximumZoom);
                Assert.Equal(2, map.Zoom);
                Assert.Equal(MapZoomRange.Normalize(2, 18), model.Snapshot.ZoomRange);
                Assert.Equal(2, model.Camera.Zoom);
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.StyleEntryAdapterForTesting?.SnapshotForTesting?.IsRunning == true);
                Assert.Equal(MapZoomRange.Normalize(2, 18), map.StyleEntryAdapterForTesting!.SnapshotForTesting!.ZoomRange);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InvalidBoundsThrowInEveryModeAndZoomIsClampedNotRejected(bool afterMap) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 12 };
            try
            {
                if (afterMap) _ = map.Map;
                foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1, TileId.MaxZoomLevel + 1d })
                {
                    Assert.Throws<ArgumentOutOfRangeException>(() => map.MinimumZoom = bad);
                    Assert.Throws<ArgumentOutOfRangeException>(() => map.MaximumZoom = bad);
                }
                Assert.Equal(0, map.MinimumZoom);
                Assert.Equal(TileId.MaxZoomLevel, map.MaximumZoom);

                Assert.Throws<ArgumentException>(() => map.Zoom = double.NaN);
                Assert.Throws<ArgumentException>(() => map.Zoom = double.PositiveInfinity);
                map.Zoom = -1;
                Assert.Equal(0, map.Zoom);
                map.Zoom = TileId.MaxZoomLevel + 1;
                Assert.Equal(TileId.MaxZoomLevel, map.Zoom);

                map.MinimumZoom = 10;
                map.MaximumZoom = 16;
                map.Zoom = -1;
                Assert.Equal(10, map.Zoom);
                map.Zoom = TileId.MaxZoomLevel + 1;
                Assert.Equal(16, map.Zoom);
                if (afterMap)
                    Assert.Equal(MapZoomRange.Normalize(10, 16), map.Map.Snapshot.ZoomRange);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task SetCameraIsClampedToTheEffectiveRange() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { MinimumZoom = 10, MaximumZoom = 16, Zoom = 12 };
            try
            {
                var model = map.Map;
                var center = new LngLat(139.7, 35.6);
                model.SetCamera(new MapCamera(center, 20));
                Assert.Equal(new MapCamera(center, 16), model.Camera);
                model.SetCamera(new MapCamera(center, 2));
                Assert.Equal(new MapCamera(center, 10), model.Camera);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BoundUpdatesInEitherOrderEndInTheSameEffectiveRange(bool minimumFirst) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14, MaximumZoom = 18 };
            try
            {
                var model = map.Map;
                // The old maximum (18) is below the new minimum (19): no exception.
                if (minimumFirst) { map.MinimumZoom = 19; map.MaximumZoom = 20; }
                else { map.MaximumZoom = 20; map.MinimumZoom = 19; }
                Assert.Equal(MapZoomRange.Normalize(19, 20), map.EffectiveZoomRange);
                Assert.Equal(MapZoomRange.Normalize(19, 20), model.Snapshot.ZoomRange);
                Assert.Equal(19, map.Zoom);
                Assert.Equal(19, model.Camera.Zoom);

                map.MaximumZoom = 5; // inverted: the effective maximum is the minimum
                Assert.Equal(5, map.MaximumZoom);
                Assert.Equal(MapZoomRange.Normalize(19, 19), model.Snapshot.ZoomRange);
                Assert.Equal(19, map.Zoom);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task RangeOnlyChangeStopsTheNextWheelAndThePredictionAtTheNewEdge() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14 };
            var window = WindowFor(map);
            try
            {
                var model = map.Map;
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.StyleEntryAdapterForTesting?.SnapshotForTesting?.IsRunning == true
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var revision = model.Snapshot.Revision;

                map.MaximumZoom = 16;

                Assert.Equal(14, map.Zoom);
                Assert.Equal(revision + 1, model.Snapshot.Revision);
                Assert.Equal(16, model.Snapshot.ZoomRange.Maximum);
                var adapter = map.StyleEntryAdapterForTesting!;
                // Wait for the range to reach the adapter, so the prediction is based on it.
                await Pump(window, () => adapter.SnapshotForTesting?.ZoomRange.Maximum == 16);

                var predictions = new List<MapCamera>();
                adapter.R0PredictionObserverForTesting = predictions.Add;
                map.EnableR0Correlation(_ => { });
                for (var i = 0; i < 12; i++)
                {
                    map.ApplyWheelForTesting(1, Corner);
                    await Pump(window, () => map.CompositionHandlerForTesting is not null);
                }
                Assert.True(adapter.RequestRelativeZoom(5, new ScreenPoint(Corner.X, Corner.Y)));
                await Pump(window, () => map.Zoom == 16 && model.Camera.Zoom == 16);
                Assert.NotEmpty(predictions);
                Assert.All(predictions, camera => Assert.InRange(camera.Zoom, 0, 16));
                Assert.Contains(predictions, camera => camera.Zoom == 16);
                adapter.R0PredictionObserverForTesting = null;
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(BindingMode.TwoWay)]
    [InlineData(BindingMode.OneWay)]
    public Task ExplicitBindingsSurviveARangeClamp(BindingMode mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var source = new ZoomSource { Zoom = 15 };
            var map = new MapControl();
            using var binding = map.Bind(MapControl.ZoomProperty,
                new Binding(nameof(ZoomSource.Zoom)) { Source = source, Mode = mode });
            try
            {
                var model = map.Map;
                Assert.Equal(15, map.Zoom);

                map.MaximumZoom = 12;
                Assert.Equal(12, map.Zoom);
                await Eventually(() => model.Camera.Zoom == 12);
                Assert.Equal(mode == BindingMode.TwoWay ? 12 : 15, source.Zoom);

                // The binding still takes later source updates, inside the range.
                source.Zoom = 9;
                Assert.Equal(9, map.Zoom);
                source.Zoom = 14;
                Assert.Equal(12, map.Zoom);
                await Eventually(() => model.Camera.Zoom == 12);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ARangeClampAfterAWheelEndsTheHoldAndShowsTheClampedCamera() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14 };
            var window = WindowFor(map);
            try
            {
                var model = map.Map;
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.AdapterFrameLifetimeForTesting?.HasReadyImages == true
                    && map.CompositionPacketForTesting is not null);
                Assert.True(map.ApplyWheelForTesting(4, Corner));
                await Pump(window, () => model.Camera.Zoom == 15 && map.Zoom == 15);

                map.MaximumZoom = 14.5;

                Assert.Equal(14.5, map.Zoom);
                Assert.Equal(14.5, model.Camera.Zoom);
                await Pump(window, () => map.CompositionPacketForTesting?.Viewport.Camera.Zoom == 14.5
                    && map.CompositionHandlerForTesting?.StandInForTesting is null);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ClearingABoundReturnsTheModelRangeToTheDefault() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14 };
            try
            {
                var model = map.Map;
                map.MaximumZoom = 16;
                Assert.Equal(16, model.Snapshot.ZoomRange.Maximum);

                map.ClearValue(MapControl.MaximumZoomProperty);

                Assert.Equal(TileId.MaxZoomLevel, map.MaximumZoom);
                Assert.Equal(MapZoomRange.Physical, map.EffectiveZoomRange);
                Assert.Equal(MapZoomRange.Physical, model.Snapshot.ZoomRange);
                Assert.Equal(14, model.Camera.Zoom);
                var center = new LngLat(139.7, 35.6);
                model.SetCamera(new MapCamera(center, 18));
                Assert.Equal(18, model.Camera.Zoom);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ABoundBelowTheEffectivePriorityDoesNotReachTheModel() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14, MaximumZoom = 18 };
            try
            {
                var model = map.Map;
                // A style value is not the effective value while the local value exists.
                map.SetValue(MapControl.MaximumZoomProperty, 12d, global::Avalonia.Data.BindingPriority.Style);
                Assert.Equal(18, map.MaximumZoom);
                Assert.Equal(18, model.Snapshot.ZoomRange.Maximum);
                Assert.Equal(14, model.Camera.Zoom);

                // Once the local value is cleared, the style value is the bound and reaches the model.
                map.ClearValue(MapControl.MaximumZoomProperty);
                Assert.Equal(12, map.MaximumZoom);
                Assert.Equal(12, model.Snapshot.ZoomRange.Maximum);
                Assert.Equal(12, map.Zoom);
                Assert.Equal(12, model.Camera.Zoom);
            }
            finally { await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AnAttributionRejectionLeavesTheBoundsZoomAndModelUnchanged() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // The sprite is unresolved and only referenced from zoom 5: accepted at
            // zoom 2, rejected once the range would move the camera to 6.
            var map = new MapControl { Zoom = 2 };
            try
            {
                var model = map.Map;
                model.SetContent(SymbolContent());
                var before = model.Snapshot;

                Assert.Throws<InvalidOperationException>(() => map.MinimumZoom = 6);

                Assert.Equal(0, map.MinimumZoom);
                Assert.Equal(TileId.MaxZoomLevel, map.MaximumZoom);
                Assert.Equal(2, map.Zoom);
                Assert.Equal(MapZoomRange.Physical, map.EffectiveZoomRange);
                Assert.Same(before, model.Snapshot);
                Assert.Equal(MapZoomRange.Physical, model.Snapshot.ZoomRange);
                Assert.Equal(2, model.Camera.Zoom);

                map.MaximumZoom = 4;
                Assert.Equal(MapZoomRange.Normalize(0, 4), model.Snapshot.ZoomRange);
                Assert.Equal(2, model.Camera.Zoom);
            }
            finally { await map.DisposeAsync(); }
        });

    private static MapContent SymbolContent()
    {
        var json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"symbol\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"r\",\"minzoom\":5,\"layout\":{\"icon-image\":\"marker\"}}]}";
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        IReadOnlyList<AttributionDeclarationInput> inputs =
            [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("not required"))];
        var runtime = new StyleRuntimeBinding(context, new NotFoundResolver());
        var source = MapSourceBinding.CreateCaller(new EmptySource("s"), context.Style, "s", "source", AttributionResourceOriginKind.Caller, inputs);
        var glyph = MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, "glyphs", "glyphs", AttributionResourceOriginKind.Caller, inputs);
        var sprite = MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, "sprite", "sprite", AttributionResourceOriginKind.Caller, []);
        return new MapContent([source], MapStyleBinding.Create(context.Style, inputs), runtime, [glyph, sprite], AttributionPolicy.RequireResolved);
    }

    private sealed class EmptySource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 30, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) => new(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class NotFoundResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private static Window WindowFor(MapControl map) => new() { Width = 400, Height = 300, Content = map };

    private static async Task Pump(Window window, Func<bool> complete)
    {
        for (var i = 0; !complete() && i < 500; i++)
        { using var image = window.CaptureRenderedFrame(); await Task.Delay(10); }
        Assert.True(complete(), "Timed out.");
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; !condition() && i < 500; i++) await Task.Delay(10);
        Assert.True(condition(), "Timed out.");
    }

    private sealed class ZoomSource : INotifyPropertyChanged
    {
        private double _zoom;
        public event PropertyChangedEventHandler? PropertyChanged;
        public double Zoom
        {
            get => _zoom;
            set { if (_zoom == value) return; _zoom = value; PropertyChanged?.Invoke(this, new(nameof(Zoom))); }
        }
    }
}
