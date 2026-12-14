using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class MapLoadNotificationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Background = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}}]}""";
    private const string TileSource = """{"type":"vector","tiles":["https://fixture.test/tiles/{z}/{x}/{y}"]}""";
    // Vector tile with one point in layer "v", centered in a z0 tile.
    private static readonly byte[] CenterPointTile = [26, 19, 120, 2, 10, 1, 118, 18, 9, 24, 1, 34, 5, 9, 128, 32, 128, 32, 40, 128, 32];
    private static readonly Uri StyleAddress = new("https://fixture.test/style.json");

    [Fact]
    public Task FirstStyleFailureIsAvailableWhenMapIsObtainedWithoutReplayingOlderEvents() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler((_, _) => new ValueTask<HttpResponseMessage>(response.Task)));
            var control = new MapControl { StyleLoadOptions = new() { HttpClient = client }, StyleUri = StyleAddress };
            var window = TestWindow(control);
            try
            {
                window.Show();
                await Pump(window, () => control.LoadState == MapLoadState.Loading);
                Assert.Null(control.StyleEntryModelForTesting);
                response.SetResult(Text("not-json"));
                await Pump(window, () => control.LoadState == MapLoadState.Failed);
                Assert.Null(control.StyleEntryModelForTesting);
                var model = control.Map;
                Assert.Equal(MapLoadState.Failed, model.LoadState);
                Assert.Equal(MapLoadFailureKind.Style, Assert.Single(model.LoadFailures).Kind);
                var events = 0;
                model.LoadStateChanged += (_, _) => events++;
                for (int i = 0; i < 3; i++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    await Dispatcher.UIThread.InvokeAsync(() => { });
                }
                Assert.Equal(0, events);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LoadedRequiresTheNewCandidateToDraw(bool direct) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { DirectAdapterFramesForTesting = direct };
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded);
                var previous = map.AdapterAcceptedSnapshotForTesting;
                Assert.NotNull(previous);
                var drawnCount = notifications.Count;
                for (int i = 0; i < 3; i++)
                {
                    map.InvalidateVisual();
                    using var frame = window.CaptureRenderedFrame();
                }
                Assert.Equal(drawnCount, notifications.Count);
                if (direct) return; // The capture traversed the non-composition operation.

                var intercepted = new List<PresentationMessage>();
                map.PresentationMessageSinkForTesting = intercepted.Add;
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#654321")));
                await Pump(window, () => intercepted.Any(m => m.Packet?.LoadTicket is not null)
                    && !ReferenceEquals(map.AdapterAcceptedSnapshotForTesting, previous));
                Assert.Equal(MapLoadState.Loading, map.Map.LoadState);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded, MapLoadState.Loading }, notifications);
                var handler = Assert.IsType<PresentationHandler>(map.CompositionHandlerForTesting);
                foreach (var message in intercepted) handler.Apply(message);
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                Assert.True(handler.Render(surface.Canvas));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded, MapLoadState.Loading, MapLoadState.Loaded }, notifications);

                intercepted.Clear();
                var heldDraws = new List<Action>();
                handler.PostForTesting = heldDraws.Add;
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.Map.LoadState == MapLoadState.Loading
                    && intercepted.Any(m => m.Packet?.LoadTicket is not null));
                foreach (var message in intercepted) handler.Apply(message);
                Assert.True(handler.Render(surface.Canvas));
                var staleDraw = Assert.Single(heldDraws);
                handler.PostForTesting = null;
                intercepted.Clear();
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#111111")));
                await Pump(window, () => map.LoadState == MapLoadState.Loading
                    && intercepted.Any(m => m.Packet?.LoadTicket is not null));
                staleDraw();
                await Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(MapLoadState.Loading, map.LoadState);
                foreach (var message in intercepted) handler.Apply(message);
                Assert.True(handler.Render(surface.Canvas));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(3, notifications.Count(s => s == MapLoadState.Loaded));
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData("style", MapLoadFailureKind.Style, null)]
    [InlineData("resolve", MapLoadFailureKind.PmTilesResolution, "roads")]
    [InlineData("map", MapLoadFailureKind.PmTilesResolution, "roads")]
    [InlineData("archive", MapLoadFailureKind.Source, "roads")]
    [InlineData("tilejson", MapLoadFailureKind.Source, "roads")]
    public Task PreparationFailuresHaveSafeCategories(string scenario, MapLoadFailureKind kind, string? id) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string sentinel = "sensitive-url-query";
            string json = scenario switch
            {
                "style" => "not-json " + sentinel,
                "resolve" => VectorStyle("""{"type":"vector","url":"pmtiles://ftp://fixture.test/sensitive-url-query"}"""),
                "tilejson" => VectorStyle("""{"type":"vector","url":"https://fixture.test/source.json?sensitive-url-query"}"""),
                _ => VectorStyle("""{"type":"vector","url":"pmtiles://https://fixture.test/map.pmtiles?sensitive-url-query"}"""),
            };
            using var client = new HttpClient(new Handler((uri, _) =>
                uri.AbsolutePath == "/style.json" ? Text(json) : throw new HttpRequestException("https://fixture.test/" + sentinel)));
            var map = new MapControl
            {
                StyleLoadOptions = new()
                {
                    HttpClient = client,
                    MapResourceUri = key => scenario == "map" && key.StartsWith("pmtiles:") ? new Uri("ftp://fixture.test/" + sentinel) : null,
                },
            };
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                Assert.Null(map.Map.LoadState);
                Assert.Empty(map.Map.LoadFailures);
                window.Show();
                map.StyleUri = StyleAddress;
                await Pump(window, () => map.Map.LoadState == MapLoadState.Failed);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Failed }, notifications);
                var failure = Assert.Single(map.Map.LoadFailures);
                Assert.Equal((kind, id), (failure.Kind, failure.SourceId));
                Assert.DoesNotContain(sentinel, failure.Reason);
                Assert.DoesNotContain("https:", failure.Reason);
                map.StyleUri = null;
                Assert.Null(map.LoadState);
                Assert.Empty(map.LoadFailures);
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false, MapLoadState.Loaded)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, MapLoadState.Failed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, MapLoadState.PartiallyLoaded)]
    public Task TileResultsDistinguishWaitingNoDataAndTerminalFailure(HttpStatusCode code, bool background, MapLoadState final) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var tileStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRemaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requested = 0;
            var stagger = final == MapLoadState.PartiallyLoaded;
            var handler = new Handler(async (uri, token) =>
            {
                int order = Interlocked.Increment(ref requested);
                tileStarted.TrySetResult();
                await (stagger && order > 1 ? releaseRemaining.Task : release.Task).WaitAsync(token);
                return new HttpResponseMessage(code);
            });
            using var client = new HttpClient(handler);
            var map = new MapControl { Zoom = 3 };
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var previous = map.AdapterAcceptedSnapshotForTesting;
                notifications.Clear();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, background), options: new() { HttpClient = client }));
                await Pump(window, () => map.Map.LoadState == MapLoadState.Loading && tileStarted.Task.IsCompleted);
                Assert.Equal(new[] { MapLoadState.Loading }, notifications);
                if (!background) Assert.Same(previous, map.AdapterAcceptedSnapshotForTesting);
                release.TrySetResult();
                if (stagger)
                {
                    await Pump(window, () => Volatile.Read(ref requested) > 1);
                    Assert.Equal(MapLoadState.Loading, map.Map.LoadState);
                    Assert.Empty(map.Map.LoadFailures);
                }
                releaseRemaining.TrySetResult();
                await Pump(window, () => map.Map.LoadState == final);
                Assert.Equal(new[] { MapLoadState.Loading, final }, notifications);
                if (background) Assert.True(handler.Calls > 1);
                if (final == MapLoadState.Loaded) Assert.Empty(map.Map.LoadFailures);
                else Assert.Equal((MapLoadFailureKind.Tile, "roads"), (Assert.Single(map.Map.LoadFailures).Kind, map.Map.LoadFailures[0].SourceId));
            }
            finally { release.TrySetResult(); releaseRemaining.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Fact]
    public Task ReentrantSubscribersCannotPublishOldResultsOrTurnAnExceptionIntoFailure() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            var warnings = new List<MapLoadState>();
            try
            {
                map.Map.LoadStateChanged += (_, _) => throw new InvalidOperationException("test-only subscriber failure");
                map.Map.LoadStateChanged += (_, change) =>
                {
                    if (change.State == MapLoadState.Failed) map.SetMapStyle(MapStyle.Parse(Background));
                };
                map.Map.LoadStateChanged += (_, change) => warnings.Add(change.State);
                using var client = new HttpClient(new Handler((_, _) => new(HttpStatusCode.NotFound)));
                map.StyleLoadOptions = new() { HttpClient = client };
                window.Show();
                map.StyleUri = StyleAddress;
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loading, MapLoadState.Loaded }, warnings);
                map.StyleUri = null; // SetMapStyle is the live input.
                Assert.Equal(MapLoadState.Loaded, map.Map.LoadState);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Fact]
    public Task StateIsReadableWithoutSubscribersAndCameraNotifiesOnlyConfirmedValues() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = TestWindow(map);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            map.BeforeStyleEntryPublicationForTesting = _ => gate.Task;
            try
            {
                window.Show();
                var model = map.Map;
                Assert.Null(model.LoadState);
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => model.LoadState == MapLoadState.Loading);
                gate.TrySetResult();
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                Assert.Empty(model.LoadFailures);
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#654321")));
                Assert.Equal(MapLoadState.Loading, model.LoadState);
                Assert.Empty(model.LoadFailures);
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                var camera = new List<(object? Sender, bool OnUiThread, MapCameraChangedEventArgs Change)>();
                model.CameraChanged += (sender, change) => camera.Add((sender, Dispatcher.UIThread.CheckAccess(), change));
                map.Zoom = 3;
                Assert.Empty(camera);
                await Pump(window, () => camera.Count == 1);
                Assert.Equal((2d, 3d), (camera[0].Change.Previous.Zoom, camera[0].Change.Current.Zoom));
                map.Zoom = 3;
                Assert.Single(camera);
                window.MouseWheel(new Point(120, 90), new Vector(0, 1));
                await Pump(window, () => camera.Count == 2);
                Assert.Equal(camera[0].Change.Current, camera[1].Change.Previous);
                window.MouseDown(new Point(120, 90), MouseButton.Left);
                window.MouseMove(new Point(200, 130));
                window.MouseUp(new Point(200, 130), MouseButton.Left);
                await Pump(window, () => camera.Count == 3);
                Assert.Equal(camera[1].Change.Current, camera[2].Change.Previous);
                Assert.NotEqual(camera[2].Change.Previous.Center, camera[2].Change.Current.Center);
                Assert.All(camera, notification =>
                {
                    Assert.Same(model, notification.Sender);
                    Assert.True(notification.OnUiThread);
                });
            }
            finally { gate.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CameraApplyOvertakenDuringZoomPropertyNotificationDoesNotEmitTheOldValue(bool newerAdapterApply) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = TestWindow(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                var initial = adapter.SnapshotForTesting!;
                var older = Snapshot(1, 3);
                var newer = Snapshot(2, 4);
                MapSnapshot Snapshot(ulong delta, double zoom) => new(initial.Revision + delta, true,
                    new MapCamera(initial.Camera.Center, zoom), initial.Viewport, initial.Content,
                    initial.VisibleSourceIds, initial.Attribution);

                var notifications = new List<MapCameraChangedEventArgs>();
                map.Map.CameraChanged += (_, args) => notifications.Add(args);
                bool reentered = false;
                map.PropertyChanged += (_, args) =>
                {
                    if (reentered || args.Property != MapControl.ZoomProperty || map.Zoom != older.Camera.Zoom) return;
                    reentered = true;
                    if (newerAdapterApply) adapter.ApplyAsync(newer, CancellationToken.None).GetAwaiter().GetResult();
                    else map.ApplyAdapterCamera(newer.Camera);
                };

                await adapter.ApplyAsync(older, CancellationToken.None);
                await Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.True(reentered);
                Assert.Equal(newer.Camera.Zoom, map.Zoom);
                if (!newerAdapterApply)
                {
                    // An overtaking property application alone is not a model-confirmed camera.
                    Assert.Empty(notifications);
                    await adapter.ApplyAsync(newer, CancellationToken.None);
                }
                await Pump(window, () => notifications.Count > 0);
                var change = Assert.Single(notifications);
                Assert.Equal((initial.Camera, newer.Camera), (change.Previous, change.Current));
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualDrawCancellationDoesNotFailTheCurrentCandidateButDrawingFaultDoes(bool obsolete) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            var messages = new List<PresentationMessage>();
            var originalHook = PresentationRenderer.AfterMapForTesting;
            try
            {
                window.Show();
                map.PresentationMessageSinkForTesting = messages.Add;
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => messages.Any(m => m.Packet?.LoadTicket is not null));
                var handler = Assert.IsType<PresentationHandler>(map.CompositionHandlerForTesting);
                foreach (var message in messages) handler.Apply(message);
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                Exception cancelled = obsolete ? new ObsoleteFrameRenderException() : new OperationCanceledException();
                PresentationRenderer.AfterMapForTesting = () => throw cancelled;
                Assert.Same(cancelled, Record.Exception(() => handler.Render(surface.Canvas)));
                await Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(MapLoadState.Loading, map.LoadState);
                Assert.Equal(new[] { MapLoadState.Loading }, states);
                Assert.Empty(map.LoadFailures);

                if (obsolete)
                {
                    PresentationRenderer.AfterMapForTesting = originalHook;
                    Assert.True(handler.Render(surface.Canvas));
                    await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded);
                    Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded }, states);
                }
                else
                {
                    var fault = new InvalidOperationException("unsafe-render-message");
                    PresentationRenderer.AfterMapForTesting = () => throw fault;
                    Assert.Same(fault, Record.Exception(() => handler.Render(surface.Canvas)));
                    await Pump(window, () => map.Map.LoadState == MapLoadState.Failed);
                    var reason = Assert.Single(map.Map.LoadFailures);
                    Assert.Equal(MapLoadFailureKind.Rendering, reason.Kind);
                    Assert.DoesNotContain(fault.Message, reason.Reason);
                    Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Failed }, states);
                }
            }
            finally
            {
                PresentationRenderer.AfterMapForTesting = originalHook;
                map.PresentationMessageSinkForTesting = null;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Theory]
    [InlineData(false, MapLoadFailureKind.Glyph)]
    [InlineData(true, MapLoadFailureKind.Sprite)]
    public Task MissingSelectedAssetsArePartial(bool sprite, MapLoadFailureKind kind) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var json = "{\"version\":8," + (sprite
                ? "\"sprite\":\"https://fixture.test/assets/sprite\","
                : "\"glyphs\":\"https://fixture.test/assets/{fontstack}/{range}.pbf\",")
                + "\"sources\":{\"roads\":" + TileSource + "},\"layers\":["
                + """{"id":"bg","type":"background","paint":{"background-color":"#123456"}},{"id":"symbols","type":"symbol","source":"roads","source-layer":"v","layout": """
                + (sprite ? """{"icon-image":"pin"}""" : """{"text-field":"A","text-font":["Test"]}""") + "}]}";
            var assetCalls = 0;
            using var client = new HttpClient(new Handler((uri, _) =>
            {
                if (uri.AbsolutePath.StartsWith("/tiles/", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(CenterPointTile) };
                Interlocked.Increment(ref assetCalls);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            var map = new MapControl();
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(json, options: new() { HttpClient = client }));
                await Pump(window, () => map.Map.LoadState == MapLoadState.PartiallyLoaded);
                Assert.True(assetCalls > 0);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.PartiallyLoaded }, notifications);
                Assert.Equal(kind, Assert.Single(map.Map.LoadFailures).Kind);
                Assert.True(map.CompositionDrawnRevisionForTesting > 0);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public Task LocalGlyphsSettleAndDrawOffUi(HttpStatusCode status) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string label = "東京駅";
            var json = "{\"version\":8,\"glyphs\":\"https://fixture.test/assets/{fontstack}/{range}.pbf\","
                + "\"sources\":{\"roads\":" + TileSource + "},\"layers\":["
                + """{"id":"bg","type":"background","paint":{"background-color":"#123456"}},{"id":"text","type":"symbol","source":"roads","source-layer":"v","layout":{"text-font":["Test"],"text-field":"東京駅"}}]}""";
            using var client = new HttpClient(new Handler((uri, _) =>
                uri.AbsolutePath.StartsWith("/tiles/", StringComparison.Ordinal)
                    ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) }
                    : new(status) { Content = new ByteArrayContent([10, 6, 10, 4, 84, 101, 115, 116]) }));
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            var ui = Environment.CurrentManagedThreadId;
            var workers = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
            var first = new System.Collections.Concurrent.ConcurrentDictionary<int, (int Thread, string Face, ushort Id, long Ticks)>();
            map.BeforeSeparatedGenerationForTesting = map.BeforeSingleGenerationForTesting =
                _ => workers.TryAdd(Environment.CurrentManagedThreadId, true);
            Rendering.Skia.SkiaTileRenderer.LocalDrawForTesting = (face, cp, elapsed) =>
                first.TryAdd(cp, (Environment.CurrentManagedThreadId, face.Typeface.FamilyName, face.GlyphId, elapsed));
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(json, options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState is MapLoadState.Loaded or MapLoadState.PartiallyLoaded);
                var fonts = new Rendering.Skia.SkiaLocalGlyphResolver();
                if (label.Any(cp => fonts.Resolve(["Test"], cp) is null))
                {
                    Assert.False(OperatingSystem.IsWindows(), "Windows must resolve all three Japanese glyphs.");
                    Assert.Equal(MapLoadState.PartiallyLoaded, map.LoadState);
                    Assert.Equal(MapLoadFailureKind.Glyph, Assert.Single(map.LoadFailures).Kind);
                    return;
                }
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded }, states);
                await Pump(window, () => label.All(cp => first.ContainsKey(cp)));
                await Pump(window, () =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    if (capture is null) return false;
                    using var pixels = new SKBitmap(144, 40, SKColorType.Bgra8888, SKAlphaType.Premul);
                    capture.CopyPixels(new PixelRect(capture.PixelSize.Width / 2 - 72,
                        capture.PixelSize.Height / 2 - 20, 144, 40), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
                    const int x = 72, y = 20;
                    var background = pixels.GetPixel(2, y);
                    if (background != new SKColor(0x12, 0x34, 0x56) &&
                        background != new SKColor(0x56, 0x34, 0x12)) return false;
                    // The only feature is a centered label; require actual ink, not
                    // just a successful DrawText callback or a Loaded notification.
                    var ink = 0;
                    for (var row = y - 20; row < y + 20; row++)
                        for (var col = x - 48; col < x + 48; col++)
                            if (pixels.GetPixel(col, row) != background) ink++;
                    return ink >= 10;
                });
                foreach (var cp in label)
                {
                    var item = first[cp];
                    Assert.NotEqual(ui, item.Thread);
                    Assert.True(workers.ContainsKey(item.Thread));
                    Assert.NotEqual(0, (int)item.Id);
                    output.WriteLine($"{cp}: {item.Face} glyph={item.Id} draw={item.Thread} ticks={item.Ticks}");
                }
                output.WriteLine($"UI={ui} generation={string.Join(',', workers.Keys)} first={first.Count} elapsed={first.Values.Sum(v => v.Ticks) * 1000d / System.Diagnostics.Stopwatch.Frequency}ms");
            }
            finally
            {
                Rendering.Skia.SkiaTileRenderer.LocalDrawForTesting = null;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Fact]
    public Task GlyphRangeQueuedByTheExistingFlightLimitKeepsLoadingUntilItFinishes() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const int limit = GlyphAssetManagerOptions.DefaultMaxPendingFlights;
            // Distinct 256-code-point ranges fill the normal manager limit, plus one queued range.
            var label = string.Concat(Enumerable.Range(0, limit + 1).Select(i => char.ConvertFromUtf32(0xF0001 + i * 256)));
            var json = "{\"version\":8,\"glyphs\":\"https://fixture.test/assets/{fontstack}/{range}.pbf\","
                + "\"sources\":{\"roads\":" + TileSource + "},\"layers\":["
                + """{"id":"bg","type":"background","paint":{"background-color":"#123456"}},{"id":"text","type":"symbol","source":"roads","source-layer":"v","layout":{"text-font":["Test"],"text-field": """
                + System.Text.Json.JsonSerializer.Serialize(label) + "}}]}";
            var releaseOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRemaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDeferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using var client = new HttpClient(new Handler(async (uri, token) =>
            {
                if (uri.AbsolutePath.StartsWith("/tiles/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
                var index = Interlocked.Increment(ref requests);
                if (index > limit)
                {
                    await releaseDeferred.Task.WaitAsync(token);
                    return new(HttpStatusCode.NotFound);
                }
                await (index == 1 ? releaseOne.Task : releaseRemaining.Task).WaitAsync(token);
                // Valid empty fontstack: a successful range, not an unavailable asset.
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([10, 6, 10, 4, 84, 101, 115, 116]) };
            }));
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(json, options: new() { HttpClient = client }));
                await Pump(window, () => Volatile.Read(ref requests) == limit);
                Assert.Equal(new[] { MapLoadState.Loading }, states);
                releaseOne.SetResult();
                await Pump(window, () => Volatile.Read(ref requests) == limit + 1);
                Assert.Equal(MapLoadState.Loading, map.LoadState);
                Assert.Empty(map.LoadFailures);

                releaseRemaining.SetResult();
                releaseDeferred.SetResult();
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.PartiallyLoaded }, states);
                Assert.Equal(MapLoadFailureKind.Glyph, Assert.Single(map.Map.LoadFailures).Kind);
                Assert.Equal(limit + 1, Volatile.Read(ref requests));
            }
            finally
            {
                releaseOne.TrySetResult();
                releaseRemaining.TrySetResult();
                releaseDeferred.TrySetResult();
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Fact]
    public Task RenderingTransferFailureKeepsThePreviousMapAndRedactsTheException() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var previous = map.AdapterAcceptedSnapshotForTesting;
                map.TransferPresentationInjectionForTesting = _ => throw new InvalidOperationException("private-rendering-path");
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#654321")));
                await Pump(window, () => map.LoadState == MapLoadState.Failed);
                Assert.Same(previous, map.AdapterAcceptedSnapshotForTesting);
                var failure = Assert.Single(map.LoadFailures);
                Assert.Equal(MapLoadFailureKind.Rendering, failure.Kind);
                Assert.DoesNotContain("private-rendering-path", failure.Reason);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded, MapLoadState.Loading, MapLoadState.Failed }, notifications);
            }
            finally { map.TransferPresentationInjectionForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Fact]
    public Task LateTileFailureFromAnAppliedStyleDoesNotChangeTheNewMapState() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                finished.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }));
            var map = new MapControl();
            var window = TestWindow(map);
            var notifications = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, true), options: new() { HttpClient = client }));
                await Pump(window, () => map.Map.LoadState == MapLoadState.Loading && entered.Task.IsCompleted);
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                release.TrySetResult();
                await Pump(window, () => finished.Task.IsCompleted && map.StyleEntryPendingWorkForTesting == 0);
                Assert.Empty(map.LoadFailures);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loading, MapLoadState.Loaded }, notifications);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData("raster.overlay", "raster.overlay")]
    [InlineData("raster overlay", null)]
    public Task UnsupportedSourceIsReportedOnlyForTheCurrentStyle(string id, string? expectedId) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // One vector line in layer "v", drawn from the center to the right.
            byte[] tile = [26, 23, 120, 2, 10, 1, 118, 18, 13, 24, 2, 34, 9, 9, 128, 32, 128, 32, 10, 128, 8, 0, 40, 128, 32];
            var handler = new Handler((_, _) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(tile) });
            using var client = new HttpClient(handler);
            var options = new MapStyleLoadOptions { HttpClient = client };
            var map = new MapControl();
            var model = map.Map;
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(LineStyleWithRaster(id), options: options));
                await Pump(window, () => model.LoadState == MapLoadState.PartiallyLoaded);
                var failure = Assert.Single(model.LoadFailures);
                Assert.Equal(MapLoadFailureKind.Source, failure.Kind);
                Assert.Equal(expectedId, failure.SourceId);
                Assert.Equal("A map source could not be opened.", failure.Reason);
                Assert.True(handler.Calls > 0);
                Assert.True(map.CompositionDrawnRevisionForTesting > 0);

                map.SetMapStyle(MapStyle.Parse(LineStyleWithRaster(null), options: options));
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                Assert.Same(model, map.Map);
                Assert.Empty(model.LoadFailures);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.PartiallyLoaded, MapLoadState.Loading, MapLoadState.Loaded }, states);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Fact]
    public Task UnsupportedSourceDoesNotMakeSettledNoDataFail() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var handler = new Handler((_, _) => new(HttpStatusCode.NotFound));
            using var client = new HttpClient(handler);
            var options = new MapStyleLoadOptions { HttpClient = client };
            var map = new MapControl();
            var model = map.Map;
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(LineStyleWithRaster(null), options: options));
                await Pump(window, () => states.Count >= 2 && model.LoadState != MapLoadState.Loading);
                Assert.Equal(MapLoadState.Loaded, model.LoadState);
                Assert.Empty(model.LoadFailures);
                Assert.True(handler.Calls > 0);
                var calls = handler.Calls;
                var drawn = map.CompositionDrawnRevisionForTesting;
                states.Clear();

                map.SetMapStyle(MapStyle.Parse(LineStyleWithRaster("raster"), options: options));
                await Pump(window, () => states.Count >= 2 && model.LoadState != MapLoadState.Loading);
                Assert.DoesNotContain(MapLoadState.Failed, states);
                Assert.True(map.CompositionDrawnRevisionForTesting > drawn);
                Assert.True(handler.Calls > calls);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    private static string LineStyleWithRaster(string? id)
    {
        var sources = "\"roads\":" + TileSource;
        var layers = """{"id":"road","type":"line","source":"roads","source-layer":"v"}""";
        if (id is not null)
        {
            sources += $$""","{{id}}":{"type":"raster","tileSize":256}""";
            layers += $$""",{"id":"overlay","type":"raster","source":"{{id}}"}""";
        }
        return $$"""{"version":8,"sources":{ {{sources}} },"layers":[{{layers}}]}""";
    }

    private static string VectorStyle(string source, bool background = false) =>
        "{\"version\":8,\"sources\":{\"roads\":" + source + "},\"layers\":["
        + (background ? """{"id":"bg","type":"background","paint":{"background-color":"#123456"}},""" : "")
        + """{"id":"road","type":"fill","source":"roads","source-layer":"v","paint":{"fill-color":"#d00"}}]}""";

    private static List<MapLoadState> Observe(MapControl map)
    {
        var model = map.Map;
        var states = new List<MapLoadState>();
        model.LoadStateChanged += (sender, args) =>
        {
            var state = model.LoadState;
            var failures = model.LoadFailures;
            // Assert outside the subscriber, since the control isolates subscriber exceptions.
            states.Add(ReferenceEquals(sender, model) && state == args.State
                && ReferenceEquals(failures, args.Failures) && Dispatcher.UIThread.CheckAccess()
                ? args.State : (MapLoadState)(-1));
        };
        return states;
    }

    private static Window TestWindow(MapControl map) => new() { Width = 400, Height = 300, Content = map };

    [Theory]
    [InlineData(128)]
    [InlineData(129)]
    public Task LocalGlyphAllMissingRangesStillComplete(int count) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var layers = Enumerable.Range(0, count).Select(i =>
                "{\"id\":\"text" + i + "\",\"type\":\"symbol\",\"source\":\"roads\",\"source-layer\":\"v\",\"layout\":{\"text-font\":[\"Test" +
                (i / 64) + "\"],\"text-allow-overlap\":true,\"text-field\":\"" + (char)(0x4e00 + i % 64 * 256) + "\"}}");
            var json = "{\"version\":8,\"glyphs\":\"https://fixture.test/assets/{fontstack}/{range}.pbf\","
                + "\"sources\":{\"roads\":" + TileSource + "},\"layers\":["
                + "{\"id\":\"bg\",\"type\":\"background\",\"paint\":{\"background-color\":\"#123456\"}},"
                + string.Join(",", layers) + "]}";
            var urls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            using var client = new HttpClient(new Handler((uri, _) =>
            {
                if (uri.AbsolutePath.StartsWith("/tiles/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
                urls.AddOrUpdate(uri.AbsolutePath, 1, (_, n) => n + 1);
                return new(HttpStatusCode.NotFound);
            }));
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(json, options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState is MapLoadState.Loaded or MapLoadState.PartiallyLoaded);
                Assert.Equal(count, urls.Count);
                Assert.All(urls.Values, n => Assert.Equal(1, n));
                var fonts = new Rendering.Skia.SkiaLocalGlyphResolver();
                var available = Enumerable.Range(0, count)
                    .Count(i => fonts.Resolve(["Test" + i / 64], 0x4e00 + i % 64 * 256) is not null);
                if (OperatingSystem.IsWindows()) Assert.True(available > 0);
                Assert.Equal(new[] { MapLoadState.Loading,
                    available == count ? MapLoadState.Loaded : MapLoadState.PartiallyLoaded }, states);
                await Pump(window, () => map.AdapterFrameIdentityForTesting is { IsComplete: true } id &&
                    id.LabelPlacementCount >= available && map.CompositionDrawnRevisionForTesting > 0);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Theory]
    [InlineData("xyz")]
    [InlineData("tilejson")]
    [InlineData("pending")]
    [InlineData("404")]
    [InlineData("disabled")]
    [InlineData("empty")]
    [InlineData("late")]
    [InlineData("transient")]
    public Task DisjointNetworkJump(string mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string tiles = """{"tiles":["https://fixture.test/tiles/{z}/{x}/{y}"],"maxzoom":14}""";
            var source = mode == "tilejson" ? "\"url\":\"https://fixture.test/index.json\"" : tiles[1..^1];
            var destination = mode == "transient" ? 'B' : 'Ā';
            var rangeRequests = 0;
            var json = $$$"""
                {"version":8,"glyphs":"https://fixture.test/glyphs/{fontstack}/{range}.pbf",
                 "sources":{"v":{"type":"vector",{{{source}}}}},
                 "layers":[{"id":"tokyo","type":"symbol","source":"v","source-layer":"t",
                  "layout":{"text-field":"A","text-font":["Test"],"text-size":24},"paint":{"text-color":"#ff0000"}},
                 {"id":"shinjuku","type":"symbol","source":"v","source-layer":"s",
                  "layout":{"text-field":"{{{destination}}}","text-font":["Test"],"text-size":24},"paint":{"text-color":"#0000ff"}}]}
                """;
            var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new Handler(async (uri, token) =>
            {
                var path = uri.AbsolutePath;
                if (path == "/index.json") return Text(tiles);
                var tile = path.StartsWith("/tiles/", StringComparison.Ordinal);
                var tokyo = tile ? int.Parse(path.Split('/')[3]) >= 14551 : path.EndsWith("/0-255.pbf", StringComparison.Ordinal);
                if (tile) paths.Enqueue(path);
                if (tokyo && (tile ? mode == "pending" : mode == "late"))
                {
                    waiting.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                if (mode == "404" && path == "/tiles/14/14551/6450") return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (tokyo && !tile && mode == "transient" && Interlocked.Increment(ref rangeRequests) == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                byte[] bytes;
                if (tile)
                {
                    bytes = CenterPointTile.ToArray();
                    bytes[6] = (byte)(tokyo ? 't' : 's');
                }
                else
                {
                    // Padded 4x4 SDF in the requested 256-codepoint range.
                    byte[] id = mode == "transient" ? [66] : tokyo ? [65] : [128, 2];
                    byte[] glyph = [8, ..id, 18, 100, ..Enumerable.Repeat((byte)255, 100), 24, 4, 32, 4, 48, 8, 56, 4];
                    bytes = [10, (byte)(glyph.Length + 8), 10, 4, 84, 101, 115, 116, 26, (byte)glyph.Length, ..glyph];
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }));
            await using var owner = await MapStyle.Parse(json, options: new() { HttpClient = http }).BuildContentAsync(default);
            var content = owner.Content;
            var binding = Assert.Single(content.Sources);
            ViewportSnapshot At(double lon, double lat) => PanBufferViewport.Create(
                new MapCamera(new LngLat(lon, lat), 14), new MapViewport(1280, 784, 1), content);
            var tokyo = At(139.767, 35.681);
            var first = mode == "empty" ? new ViewportSnapshot(
                new CameraState(new WorldXY(0, 2 * WebMercator.WorldExtentMeters), 14, 0, Insets.Zero), tokyo.Metrics) : tokyo;
            await using var session = new MultiSourceMapSession(first, enableRetainedTilePresentation: true,
                coordinatorOptions: new() { MaxOffscreenReadyTiles = mode == "disabled" ? 0 : 144 });
            session.SetContentWithCorrelation(content.Style.Style, content.RuntimeBinding,
                [new MultiSourceBranchBinding(new CompositeSourceIdentity(binding.ResourceKey.BindingId, "v"), binding.Source)],
                default, owner);
            session.Start();
            var branch = Assert.Single(session.BranchesForTesting);
            var reuse = mode is "xyz" or "tilejson";
            var timeout = TimeSpan.FromSeconds(10);
            try
            {
                if (mode == "pending") await waiting.Task.WaitAsync(timeout);
                else
                {
                    await session.BranchMonitoringCompletionForTesting.WaitAsync(timeout);
                    if (mode == "empty") Assert.Empty(branch.Targets);
                    else if (mode == "late")
                    {
                        using var partial = session.TryAcquireFrameWithLoadObservation(_ => { });
                        await waiting.Task.WaitAsync(timeout);
                    }
                    else if (mode == "transient")
                    {
                        // A partial frame alone would reject the jump even without the runtime guard.
                        await Until(() =>
                        {
                            using var frame = session.TryAcquireFrameWithLoadObservation(_ => Assert.Fail("unexpected failure"));
                            if (frame is not { IsComplete: true, LoadFailures: not null }
                                || frame.InvalidationSequence != session.InvalidationSequence) return false;
                            Assert.Equal(MapLoadFailureKind.Glyph, Assert.Single(frame.LoadFailures).Kind);
                            Assert.False(session.RuntimeForTesting!.HasAssetWorkInFlight);
                            return true;
                        });
                        Assert.Equal(1, rangeRequests);
                    }
                    else await CheckFrame(true);
                }
                if (reuse) CheckPaths(14551, 4, 3);
                var old = session.GetFrameRequest()!.Value;
                session.SetViewport(At(139.694, 35.69));
                Assert.Equal(reuse, ReferenceEquals(branch, Assert.Single(session.BranchesForTesting)));
                Assert.Null(session.TryAcquireRequestedFrameWithLoadObservation(old.Generation, old.Submission, _ => Assert.Fail("stale")));
                release.TrySetResult();
                await CheckFrame(false);
                if (mode == "transient") Assert.Equal(2, rangeRequests);
                if (!reuse) return;
                CheckPaths(14548, 3, 2);
                session.SetViewport(tokyo);
                Assert.Same(branch, Assert.Single(session.BranchesForTesting));
                await CheckFrame(true);
                Assert.Empty(paths);
            }
            finally { release.TrySetResult(); }

            void CheckPaths(int left, int width, int height)
            {
                var expected = from x in Enumerable.Range(left, width)
                               from y in Enumerable.Range(6450, height) select $"/tiles/14/{x}/{y}";
                Assert.Equal(expected, paths.Order());
                paths.Clear();
            }

            async Task Until(Func<bool> done)
            {
                using var limit = new CancellationTokenSource(timeout);
                while (!done()) await Task.Delay(10, limit.Token);
            }

            async Task CheckFrame(bool east)
            {
                await session.BranchMonitoringCompletionForTesting.WaitAsync(timeout);
                var generation = session.Generation;
                MapLoadState? state = null;
                await Until(() =>
                {
                    using var frame = session.TryAcquireFrameWithLoadObservation(_ => Assert.Fail("unexpected failure"));
                    if (frame is not { IsComplete: true, LoadFailures: not null }) return false;
                    Assert.Equal(generation, frame.Generation);
                    Assert.Empty(frame.LoadFailures);
                    Assert.NotEmpty(frame.LabelPlanForTesting.Placements);
                    Assert.All(frame.LabelPlanForTesting.Placements, p =>
                        Assert.Equal(east ? 65 : destination, Assert.Single(p.Glyphs).CodePoint));
                    using var surface = Rendering.Skia.SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                    surface.Canvas.Clear(SKColors.White);
                    frame.Render(surface);
                    using var image = surface.OwnedSurface!.Snapshot();
                    using var bitmap = SKBitmap.FromImage(image);
                    Assert.Contains(bitmap.Pixels, c => east ? c.Red > c.Blue : c.Blue > c.Red);
                    var ticket = new MapLoadDrawTicket((next, _) => state = next, frame.LoadFailures);
                    ticket.Commit();
                    ticket.Drawn();
                    return true;
                });
                await Until(() => state.HasValue);
                Assert.Equal(MapLoadState.Loaded, state);
            }
        });

    private static async Task Pump(Window window, Func<bool> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition()) return;
            using var frame = window.CaptureRenderedFrame();
            await Task.Delay(10);
        }
        var map = (MapControl)window.Content!;
        Assert.True(condition(), $"Expected notification was not observed. State={map.LoadState}; "
            + $"accepted={map.AdapterFrameIdentityForTesting}; requested={map.StyleEntryModelForTesting?.Snapshot.Revision}; "
            + $"ticket={map.CompositionPacketForTesting?.LoadTicket is not null}; drawn={map.CompositionDrawnRevisionForTesting}; "
            + $"failure={map.LatestStyleEntryFailure?.Cause}");
    }

    private static HttpResponseMessage Text(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class Handler(Func<Uri, CancellationToken, ValueTask<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        internal Handler(Func<Uri, CancellationToken, HttpResponseMessage> reply)
            : this((uri, token) => ValueTask.FromResult(reply(uri, token))) { }

        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var response = await reply(request.RequestUri!, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }
}
