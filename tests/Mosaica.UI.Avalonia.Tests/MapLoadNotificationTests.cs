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

[Collection("AvaloniaHeadless")]
public sealed class MapLoadNotificationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Background = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}}]}""";
    private const string TileSource = """{"type":"vector","tiles":["https://fixture.test/tiles/{z}/{x}/{y}"]}""";
    // Vector tile with one point in layer "v", centered in a z0 tile.
    private static readonly byte[] CenterPointTile = [26, 19, 120, 2, 10, 1, 118, 18, 9, 24, 1, 34, 5, 9, 128, 32, 128, 32, 40, 128, 32];
    private static readonly Uri StyleAddress = new("https://fixture.test/style.json");

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(MapLoadState.Loading, false)]
    [InlineData(MapLoadState.Loading, true)]
    [InlineData(MapLoadState.Failed, false)]
    [InlineData(MapLoadState.Failed, true)]
    [InlineData(MapLoadState.Loaded, false)]
    [InlineData(MapLoadState.Loaded, true)]
    public Task UnclaimedInputUsesPublicCameraDuringLoadAndAfterFailure(MapLoadState stateAtMapRead, bool wheel) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var fail = stateAtMapRead == MapLoadState.Failed;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler((_, _) =>
                fail ? new HttpResponseMessage(HttpStatusCode.NotFound) : Text(Background)));
            var center = new LngLat(139.767, 35.681);
            var map = new MapControl
            {
                Center = center, Zoom = 14, StyleLoadOptions = new() { HttpClient = client },
                BeforeStyleEntryPublicationForTesting = _ => gate.Task, StyleUri = StyleAddress,
            };
            var window = TestWindow(map);
            try
            {
                window.Show();
                if (fail) gate.SetResult();
                await Pump(window, () => map.LoadState == (fail ? MapLoadState.Failed : MapLoadState.Loading));
                Assert.Equal(MapPresentationMode.Unclaimed, map.PresentationModeForTesting);
                var pointer = new Point(120, 90);
                if (wheel)
                {
                    WorldXY Anchor() => new ScreenProjector(new ViewportSnapshot(
                        new CameraState(WebMercator.Project(map.Center), map.Zoom, 0, Insets.Zero),
                        new ViewportMetrics(new SizeD(400, 300), window.RenderScaling)))
                        .Unproject(new ScreenPoint(pointer.X, pointer.Y));
                    var before = Anchor();
                    window.MouseWheel(pointer, new Vector(0, 1));
                    Assert.Equal(14.25, map.Zoom);
                    var after = Anchor();
                    Assert.Equal(before.X, after.X, 6);
                    Assert.Equal(before.Y, after.Y, 6);
                }
                else
                {
                    window.MouseDown(pointer, MouseButton.Left);
                    window.MouseMove(new Point(130, 90));
                    window.MouseUp(new Point(130, 90), MouseButton.Left);
                    AssertDraggedCamera(map, center);
                }

                var moved = new MapCamera(map.Center, map.Zoom);
                if (stateAtMapRead == MapLoadState.Loaded)
                {
                    // Do not read Map until the style itself has created the model.
                    gate.SetResult();
                    await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                    Assert.Equal(moved, new MapCamera(map.Center, map.Zoom));
                }
                Assert.Equal(stateAtMapRead, map.LoadState);
                Assert.Equal(moved, map.Map.Camera);
            }
            finally { gate.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task UnclaimedInputNextDragDeltaStartsAtExternallyChangedCenter() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Center = new LngLat(139.767, 35.681), Zoom = 14 };
            var window = TestWindow(map);
            try
            {
                window.Show();
                window.MouseDown(new Point(120, 90), MouseButton.Left);
                window.MouseMove(new Point(130, 90));
                var replacement = new LngLat(135, 34);
                map.Center = replacement;
                window.MouseMove(new Point(140, 90));
                window.MouseUp(new Point(140, 90), MouseButton.Left);
                AssertDraggedCamera(map, replacement);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    private static void AssertDraggedCamera(MapControl map, LngLat start)
    {
        Assert.Equal(14, map.Zoom);
        var before = WebMercator.Project(start);
        var after = WebMercator.Project(map.Center);
        Assert.Equal(before.X - 10 / RenderMath.ComputeWorldPixelsPerMeter(14), after.X, 6);
        Assert.Equal(before.Y, after.Y, 6);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task UnclaimedInputCanZoomBackToTheInitialCamera() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 0.25 };
            var window = TestWindow(map);
            try
            {
                window.Show();
                Assert.Null(map.StyleEntryAdapterForTesting);
                Assert.Equal(0.25, map.Zoom);
                window.MouseWheel(new Point(200, 150), new Vector(0, -1));
                Assert.Equal(0, map.Zoom);
                Assert.Equal(new MapCamera(new LngLat(0, 0), 0), map.Map.Camera);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, MapLoadFailureKind.Style, MapLoadProblem.InvalidContent, null)]
    [InlineData(2, MapLoadFailureKind.Style, MapLoadProblem.UnsupportedStyleVersion, null)]
    [InlineData(3, MapLoadFailureKind.Style, MapLoadProblem.InvalidStyle, null)]
    [InlineData(4, MapLoadFailureKind.Style, MapLoadProblem.MultipleTileUrls, "roads")]
    [InlineData(5, MapLoadFailureKind.Style, MapLoadProblem.InsecureTileJsonUrl, "roads")]
    [InlineData(6, MapLoadFailureKind.Style, MapLoadProblem.UnsupportedSourceType, null)]
    [InlineData(7, MapLoadFailureKind.Style, MapLoadProblem.UndefinedSource, "missing.road")]
    [InlineData(8, MapLoadFailureKind.Style, MapLoadProblem.NotFound, null)]
    [InlineData(9, MapLoadFailureKind.Style, MapLoadProblem.Unavailable, null)]
    [InlineData(10, MapLoadFailureKind.Source, MapLoadProblem.NotFound, "roads")]
    [InlineData(11, MapLoadFailureKind.Source, MapLoadProblem.MultipleTileUrls, "roads")]
    [InlineData(12, MapLoadFailureKind.Source, MapLoadProblem.InvalidContent, "roads")]
    [InlineData(13, MapLoadFailureKind.Source, MapLoadProblem.NotFound, "roads")]
    [InlineData(14, MapLoadFailureKind.Source, MapLoadProblem.NotFound, "roads")]
    [InlineData(15, MapLoadFailureKind.Tile, MapLoadProblem.AccessDenied, "roads")]
    [InlineData(16, null, null, null)]
    [InlineData(17, MapLoadFailureKind.Source, MapLoadProblem.Unspecified, "roads")]
    [InlineData(18, MapLoadFailureKind.Source, MapLoadProblem.Unspecified, "roads")]
    [InlineData(19, MapLoadFailureKind.Tile, MapLoadProblem.Unspecified, "roads")]
    [InlineData(20, MapLoadFailureKind.Tile, MapLoadProblem.Unavailable, "roads")]
    [InlineData(21, MapLoadFailureKind.Tile, MapLoadProblem.Unavailable, "roads")]
    [InlineData(22, MapLoadFailureKind.Tile, MapLoadProblem.Unspecified, "roads")]
    public Task StyleUriReportsLoadProblems(int scenario, MapLoadFailureKind? kind, MapLoadProblem? problem, string? source) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string privateHost = "private-host-marker.example";
            const string privatePath = "private-path-marker";
            const string privateBody = "private-body-marker";
            const string missingLocalArchive = "pmtiles://file:///mosaica-private-path-marker/missing.pmtiles";
            string Source(string uri) => VectorStyle($$"""{"type":"vector","url":"{{uri}}"}""");
            var tileJson = Source($"https://{privateHost}/{privatePath}");
            var styleJson = scenario switch
            {
                1 => privateBody,
                2 => Background.Replace("\"version\":8", "\"version\":7"),
                3 => """{"version":8,"sources":{}}""",
                4 => VectorStyle($$"""{"type":"vector","tiles":["https://{{privateHost}}/{{privatePath}}/{z}/{x}/{y}","https://other.example/{z}/{x}/{y}"]}"""),
                5 => Source($"http://{privateHost}/{privatePath}"),
                6 => VectorStyle("""{"type":"raster","url":"https://private-host-marker.example/private-path-marker"}"""),
                7 => VectorStyle(TileSource, background: true).Replace("\"source\":\"roads\"", "\"source\":\"missing.road\""),
                13 => Source($"pmtiles://https://{privateHost}/{privatePath}"),
                14 => Source(missingLocalArchive),
                15 or 19 or 22 => VectorStyle(TileSource),
                20 or 21 => VectorStyle(TileSource, background: true),
                16 => VectorStyle(TileSource, background: true).Replace("\"type\":\"fill\"", "\"type\":\"raster\""),
                _ => tileJson,
            };
            using var client = new HttpClient(new Handler((uri, _) =>
            {
                if (uri == StyleAddress)
                {
                    if (scenario == 8) return new(HttpStatusCode.NotFound) { Content = new StringContent(privateBody) };
                    if (scenario == 9) throw new HttpRequestException(HttpRequestError.ConnectionError, privateBody);
                    return Text(styleJson);
                }

                return scenario switch
                {
                    11 => Text("""{"tiles":["https://tiles.example/a/{z}/{x}/{y}","https://tiles.example/b/{z}/{x}/{y}"]}"""),
                    12 => Text($"<html>{privateBody}</html>"),
                    15 => new(HttpStatusCode.Forbidden) { Content = new StringContent(privateBody) },
                    17 => new(HttpStatusCode.Redirect),
                    18 => Text("""{"scheme":"tms","tiles":["https://tiles.example/{z}/{x}/{y}"]}"""),
                    19 => new(HttpStatusCode.BadRequest),
                    20 => new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedTileBody(new TaskCanceledException())) },
                    21 => new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedTileBody(
                        new HttpIOException(HttpRequestError.ResponseEnded, privateBody))) },
                    22 => new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentLength = 9 * 1024 * 1024 } } },
                    _ => new(HttpStatusCode.NotFound) { Content = new StringContent(privateBody) },
                };
            }));
            var map = new MapControl { StyleLoadOptions = new() { HttpClient = client } };
            var window = TestWindow(map);
            try
            {
                var expectedState = scenario switch
                {
                    7 or 20 or 21 => MapLoadState.PartiallyLoaded,
                    16 => MapLoadState.Loaded,
                    _ => MapLoadState.Failed,
                };
                MapStyle? appliedDuringNotification = null;
                map.Map.LoadStateChanged += (_, e) =>
                {
                    if (e.State == expectedState) appliedDuringNotification = map.AppliedMapStyle;
                };
                window.Show();
                map.StyleUri = StyleAddress;
                await Pump(window, () => map.LoadState == expectedState);
                if (kind is { } expectedKind)
                {
                    var failure = Assert.Single(map.LoadFailures);
                    Assert.Equal((expectedKind, problem, source), (failure.Kind, (MapLoadProblem?)failure.Problem, failure.SourceId));
                    if (scenario == 5) Assert.Equal("The TileJSON URL must use https.", failure.Reason);
                    if (scenario == 15) Assert.Equal("Access was denied. Check the API key or permissions.", failure.Reason);
                    foreach (var secret in new[] { privateHost, privatePath, privateBody })
                    {
                        Assert.DoesNotContain(secret, failure.Reason);
                        Assert.DoesNotContain(secret, failure.ToString());
                    }
                }
                else Assert.Empty(map.LoadFailures);

                if (scenario is 7 or 16)
                {
                    var applied = Assert.IsType<MapStyle>(appliedDuringNotification);
                    Assert.Same(applied, map.AppliedMapStyle);
                    Assert.Equal(scenario == 7 ? MapStyleSkipReason.UndefinedSource : MapStyleSkipReason.UnsupportedLayerType,
                        Assert.Single(applied.SkippedLayers).Reason);
                }
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task UndefinedSourcesAreDeduplicatedBeforeRedaction(bool hasSource, bool hasValidLayer, bool tileFails) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string missingLayer = """{"id":"missing","type":"fill","source":"https://private.example/roads","source-layer":"v"}""";
            var styleJson = hasSource ? VectorStyle(TileSource) : """{"version":8,"sources":{},"layers":[]}""";
            if (hasSource && !hasValidLayer) styleJson = styleJson[..(styleJson.LastIndexOf('[') + 1)] + "]}";
            var layersEnd = styleJson.LastIndexOf(']');
            var missingLayers = missingLayer + "," + missingLayer.Replace("\"missing\"", "\"duplicate\"")
                + "," + missingLayer.Replace("\"missing\"", "\"other\"").Replace("https://private.example/roads", "outside.path");
            styleJson = styleJson.Insert(layersEnd, hasValidLayer ? "," + missingLayers : missingLayers);
            using var client = new HttpClient(new Handler((_, _) => tileFails
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) }));
            var map = new MapControl();
            var window = TestWindow(map);
            try
            {
                window.Show();
                var previousStyle = MapStyle.Parse(Background);
                map.SetMapStyle(previousStyle);
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var style = MapStyle.Parse(styleJson, options: new() { HttpClient = client });
                map.SetMapStyle(style);
                var expectedState = tileFails || !hasSource ? MapLoadState.Failed : MapLoadState.PartiallyLoaded;
                await Pump(window, () => map.LoadState == expectedState);
                Assert.Same(hasSource ? style : previousStyle, map.AppliedMapStyle);
                Assert.Equal(tileFails ? 3 : 2, map.LoadFailures.Count);
                Assert.Equal(new string?[] { null, "outside.path" },
                    map.LoadFailures.Where(f => f.Problem == MapLoadProblem.UndefinedSource).Select(f => f.SourceId));
                Assert.All(map.LoadFailures, f => Assert.DoesNotContain("private.example", f.Reason));
                if (tileFails) Assert.Equal(MapLoadProblem.AccessDenied, map.LoadFailures[0].Problem);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task EmptyStyleKeepsItsOriginalFailure() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse("""{"version":8,"sources":{},"layers":[]}"""));
                await Pump(window, () => map.LoadState == MapLoadState.Failed);
                var failure = Assert.Single(map.LoadFailures);
                Assert.Equal(MapLoadFailureKind.Style, failure.Kind);
                Assert.Equal(MapLoadProblem.Unspecified, failure.Problem);
                Assert.Null(failure.SourceId);
                Assert.Null(map.AppliedMapStyle);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(HttpStatusCode.NotFound, MapLoadProblem.AccessDenied)]
    [InlineData(HttpStatusCode.OK, MapLoadProblem.AccessDenied)]
    [InlineData(HttpStatusCode.BadRequest, MapLoadProblem.Unspecified)]
    public Task TileFailureProblemReflectsAllFailedTilesInTheSource(HttpStatusCode remaining, MapLoadProblem expected) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            int requests = 0;
            var hasDrawableTiles = remaining == HttpStatusCode.OK;
            // A vector line in layer "v", from the tile center to the right.
            byte[] lineTile = [26, 23, 120, 2, 10, 1, 118, 18, 13, 24, 2, 34, 9, 9, 128, 32, 128, 32, 10, 128, 8, 0, 40, 128, 32];
            using var client = new HttpClient(new Handler((_, _) =>
                Interlocked.Increment(ref requests) == 1
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                    : new HttpResponseMessage(remaining)
                    {
                        Content = hasDrawableTiles ? new ByteArrayContent(lineTile) : null,
                    }));
            var map = new MapControl { Zoom = 3 };
            var window = TestWindow(map);
            try
            {
                window.Show();
                var style = hasDrawableTiles ? LineStyleWithRaster(null) : VectorStyle(TileSource, background: true);
                map.SetMapStyle(MapStyle.Parse(style, options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded);
                Assert.True(requests > 1);
                Assert.True(map.CompositionDrawnRevisionForTesting > 0);
                var failure = Assert.Single(map.LoadFailures);
                Assert.Equal((MapLoadFailureKind.Tile, expected, "roads"), (failure.Kind, failure.Problem, failure.SourceId));
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PmTilesTileReadReportsAccessDeniedAfterArchiveOpens() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var handler = new RetryHandler("range", 403, int.MaxValue);
            using var client = new HttpClient(handler);
            var map = new MapControl();
            var window = TestWindow(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(RetryStyle("range"), options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded);
                var failure = Assert.Single(map.LoadFailures);
                Assert.Equal((MapLoadFailureKind.Tile, MapLoadProblem.AccessDenied, "roads"),
                    (failure.Kind, failure.Problem, failure.SourceId));
                Assert.True(handler.Leaves > 0);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task LoadNotificationRepeatsWhenOnlyTheProblemChanges() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            var model = map.Map;
            var observed = new List<(MapLoadState, MapLoadProblem)>();
            model.LoadStateChanged += (_, e) =>
            {
                if (e.Failures.Count > 0) observed.Add((e.State, e.Failures[0].Problem));
            };
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var previous = model.Snapshot;
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded && model.Snapshot.Content != previous.Content);
                var current = model.Snapshot;
                void Publish(MapSnapshot snapshot, MapLoadState state, MapLoadProblem problem) =>
                    map.ObserveMapLoadResult(snapshot, state, [new(MapLoadFailureKind.Tile, "roads", problem)], () => true);
                Publish(previous, MapLoadState.PartiallyLoaded, MapLoadProblem.NotFound);
                Publish(current, MapLoadState.PartiallyLoaded, MapLoadProblem.AccessDenied);
                Publish(current, MapLoadState.PartiallyLoaded, MapLoadProblem.Unavailable);
                Publish(current, MapLoadState.PartiallyLoaded, MapLoadProblem.Unavailable);
                Publish(current, MapLoadState.Failed, MapLoadProblem.AccessDenied);
                Publish(current, MapLoadState.PartiallyLoaded, MapLoadProblem.Unavailable);
                await Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(new[]
                {
                    (MapLoadState.PartiallyLoaded, MapLoadProblem.AccessDenied),
                    (MapLoadState.PartiallyLoaded, MapLoadProblem.Unavailable),
                    (MapLoadState.Failed, MapLoadProblem.AccessDenied),
                    (MapLoadState.PartiallyLoaded, MapLoadProblem.Unavailable),
                }, observed);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AppliedMapStyleChangesOnlyWhenAStyleIsAppliedOrDisposalStarts() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler((uri, _) => uri == StyleAddress
                ? new ValueTask<HttpResponseMessage>(response.Task)
                : ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))));
            var options = new MapStyleLoadOptions { HttpClient = client };
            var map = new MapControl { StyleLoadOptions = options };
            var window = TestWindow(map);
            var model = map.Map;
            var successfulStyle = MapStyle.Parse(Background);
            var failedStyle = MapStyle.Parse(VectorStyle(TileSource), options: options);
            MapStyle? appliedOnLoaded = null;
            MapStyle? appliedOnFailed = null;
            model.LoadStateChanged += (_, e) =>
            {
                if (e.State == MapLoadState.Loaded) appliedOnLoaded = map.AppliedMapStyle;
                if (e.State == MapLoadState.Failed) appliedOnFailed = map.AppliedMapStyle;
            };
            try
            {
                Assert.Null(map.AppliedMapStyle);
                window.Show();
                map.SetMapStyle(successfulStyle);
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Same(successfulStyle, appliedOnLoaded);
                map.StyleUri = StyleAddress;
                await Pump(window, () => map.LoadState == MapLoadState.Loading);
                Assert.Same(successfulStyle, map.AppliedMapStyle);
                response.SetResult(Text("invalid JSON"));
                await Pump(window, () => map.LoadState == MapLoadState.Failed);
                Assert.Same(successfulStyle, appliedOnFailed);
                map.StyleUri = null;
                Assert.Same(successfulStyle, map.AppliedMapStyle);

                map.SetMapStyle(failedStyle);
                await Pump(window, () => map.LoadState == MapLoadState.Failed);
                Assert.Same(failedStyle, appliedOnFailed);
                Assert.Same(failedStyle, map.AppliedMapStyle);
                var disposal = map.DisposeAsync();
                Assert.Null(map.AppliedMapStyle);
                await disposal;
            }
            finally
            {
                response.TrySetResult(Text(Background));
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FirstRenderReturnsWhileWorkerWaitsAndAcceptsLastNotification(bool direct) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { DirectAdapterFramesForTesting = direct };
            var window = TestWindow(map);
            var entered = new TaskCompletionSource<AvaloniaMapPresentationAdapter.AcquisitionRequest>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                _ = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                int sync = 0, starts = 0;
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => Interlocked.Increment(ref sync);
                adapter.BeforeRequestedFrameForTesting = request =>
                {
                    Interlocked.Increment(ref starts);
                    if (Dispatcher.UIThread.CheckAccess())
                        entered.TrySetException(new InvalidOperationException("Acquisition on UI thread"));
                    else if (entered.TrySetResult(request))
                        release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                };
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => entered.Task.IsCompleted);
                var initial = await entered.Task;
                // Advance the sequence after adapter validation but before session capture.
                var session = adapter.SessionForTesting;
                session.QueueInvalidationForTesting(initial.Generation);
                await Pump(window, () => session.InvalidationSequence > initial.Sequence
                    && !session.IsInvalidationDispatcherRunningForTesting);
                var finalSequence = session.InvalidationSequence;
                Assert.Equal(initial with { Sequence = finalSequence }, adapter.GetAcquisitionRequest());
                map.InvalidateVisual();
                using (window.CaptureRenderedFrame()) { }
                Assert.Equal(1, Volatile.Read(ref starts));
                Assert.Null(map.AdapterAcceptedSnapshotForTesting);
                Assert.Equal(MapLoadState.Loading, map.LoadState);
                release.TrySetResult();
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(finalSequence, map.AdapterFrameIdentityForTesting?.InvalidationSequence);
                Assert.Equal(1, Volatile.Read(ref starts));
                Assert.Equal(0, Volatile.Read(ref sync));
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OrdinaryWorkerRetriesSameRequestRejectedDuringApply() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { DirectAdapterFramesForTesting = true };
            var window = TestWindow(map);
            var entered = new TaskCompletionSource<AvaloniaMapPresentationAdapter.AcquisitionRequest>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeout = TimeSpan.FromSeconds(5);
            try
            {
                window.Show();
                var model = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var previous = Assert.IsType<MapSnapshot>(map.AdapterAcceptedSnapshotForTesting);
                map.BeforeHeldWorkerAcquisitionForTesting = request =>
                {
                    var workerRelease = release;
                    if (!ReferenceEquals(request.Snapshot.Content, previous.Content) && entered.TrySetResult(request))
                        workerRelease.Task.WaitAsync(timeout).GetAwaiter().GetResult();
                };
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#654321", StringComparison.Ordinal)));
                await Pump(window, () => entered.Task.IsCompleted);
                var request = await entered.Task;
                var session = adapter.SessionForTesting;
                // A style notification can advance the request while the first worker is blocked.
                await Pump(window, () => session.BranchMonitoringCompletionForTesting.IsCompleted
                    && !session.IsInvalidationDispatcherRunningForTesting);
                if (request != adapter.GetAcquisitionRequest())
                {
                    var previousRelease = release;
                    release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    entered = new TaskCompletionSource<AvaloniaMapPresentationAdapter.AcquisitionRequest>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    previousRelease.TrySetResult();
                    await Pump(window, () => entered.Task.IsCompleted);
                    request = await entered.Task;
                }

                var worker = Assert.IsAssignableFrom<Task>(map.HeldTaskForTesting);
                Assert.Same(model.Snapshot, request.Snapshot);
                Assert.Same(previous, map.AdapterAcceptedSnapshotForTesting);
                Assert.Equal(request, adapter.GetAcquisitionRequest());
                var sessionAttempts = 0;
                adapter.BeforeRequestedFrameForTesting = _ => Interlocked.Increment(ref sessionAttempts);
                adapter.BeforeApplyOnUiForTesting = snapshot =>
                {
                    Assert.Same(request.Snapshot, snapshot);
                    Assert.Null(adapter.GetAcquisitionRequest());
                    release.TrySetResult();
                    worker.WaitAsync(timeout).GetAwaiter().GetResult();
                    Assert.Equal(0, Volatile.Read(ref sessionAttempts));
                };

                await adapter.ApplyAsync(request.Snapshot, default);
                adapter.BeforeApplyOnUiForTesting = null;
                Assert.Equal(request, adapter.GetAcquisitionRequest());
                await Pump(window, () => ReferenceEquals(request.Snapshot, map.AdapterAcceptedSnapshotForTesting));
                Assert.Equal(request.Snapshot.Revision, map.AdapterFrameIdentityForTesting?.SnapshotRevision);
                Assert.Equal(request.Sequence, map.AdapterFrameIdentityForTesting?.InvalidationSequence);
                Assert.Equal(1, Volatile.Read(ref sessionAttempts));
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OrdinaryWorkerDisposesSupersededFrameAndBuildsOnlyLatest() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { DirectAdapterFramesForTesting = true };
            var window = TestWindow(map);
            var built = new TaskCompletionSource<AdapterFrameCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                _ = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                int starts = 0;
                adapter.BeforeRequestedFrameForTesting = _ => Interlocked.Increment(ref starts);
                map.OrdinaryCandidateBuiltForTesting = candidate =>
                {
                    if (built.TrySetResult(candidate))
                        release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                };
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => built.Task.IsCompleted);
                var stale = await built.Task;
                for (int i = 0; i < 2; i++)
                {
                    var current = adapter.GetAcquisitionRequest()!.Value;
                    Assert.True(adapter.RetryAcquisition(current));
                    await Pump(window, () => adapter.SessionForTesting.InvalidationSequence > current.Sequence);
                    map.InvalidateVisual();
                    using (window.CaptureRenderedFrame()) { }
                    Assert.Equal(1, Volatile.Read(ref starts));
                    Assert.Equal(MapLoadState.Loading, map.LoadState);
                }
                var latest = adapter.SessionForTesting.InvalidationSequence;
                release.TrySetResult();
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(1, stale.Frame.DisposeCountForTesting);
                Assert.Equal(2, Volatile.Read(ref starts));
                Assert.Equal(latest, map.AdapterFrameIdentityForTesting?.InvalidationSequence);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("detach", false)]
    [InlineData("detach", true)]
    [InlineData("stop", false)]
    [InlineData("stop", true)]
    [InlineData("dispose", false)]
    [InlineData("dispose", true)]
    public Task OrdinaryWorkerRetiresWithoutAnotherRender(string action, bool stored) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { DirectAdapterFramesForTesting = true };
            var window = TestWindow(map);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            AdapterFrameCandidate? candidate = null;
            void Pause()
            {
                paused.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            }
            try
            {
                window.Show();
                var model = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                if (!stored) adapter.AfterFrameAcquiredForTesting = Pause;
                map.OrdinaryCandidateBuiltForTesting = result =>
                {
                    candidate = result;
                    if (stored) Pause();
                };
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => paused.Task.IsCompleted);
                var worker = map.HeldTaskForTesting!;
                Assert.True(map.HeldShutdownSubscribedForTesting);
                if (stored) Assert.Equal(0, candidate!.Frame.DisposeCountForTesting);
                if (action == "detach") window.Content = null;
                else if (action == "stop") await model.StopAsync();
                else await map.DisposeAsync();
                Assert.False(map.HeldShutdownSubscribedForTesting);
                Assert.Same(worker, map.HeldTaskForTesting);
                if (stored) Assert.Equal(1, candidate!.Frame.DisposeCountForTesting);
                release.TrySetResult();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, candidate!.Frame.DisposeCountForTesting);
                Assert.False(map.HeldShutdownSubscribedForTesting);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OrdinaryWorkerRenewsEachChangedOverlaySnapshotWithinOneSubmission() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var tiles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using var client = new HttpClient(new Handler(async (_, token) =>
            {
                if (Interlocked.Increment(ref requests) == 1)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
                await tiles.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }));
            var map = new MapControl { DirectAdapterFramesForTesting = true, Zoom = 3 };
            var window = TestWindow(map);
            var built = new TaskCompletionSource<AdapterFrameCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                var model = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                map.OrdinaryCandidateBuiltForTesting = candidate =>
                {
                    if (!candidate.Identity.IsComplete) return;
                    var resume = release.Task;
                    if (built.TrySetResult(candidate))
                        resume.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                };
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, true), options: new() { HttpClient = client }));
                await Pump(window, () => map.AdapterFrameIdentityForTesting is { IsComplete: false });
                tiles.SetResult();
                for (var i = 0; i < 2; i++)
                {
                    await Pump(window, () => built.Task.IsCompleted);
                    var issued = await built.Task;
                    Assert.True(issued.Identity.IsComplete);
                    model.AddOverlay(new MapMarker($"pin-{i}", default, new MapOverlayColor(0, 255, 0, 255)));
                    await Pump(window, () => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                    var latest = adapter.GetAcquisitionRequest()!.Value;
                    Assert.NotSame(issued.Snapshot, latest.Snapshot);
                    Assert.Equal(issued.Identity.SessionGeneration, latest.Generation);
                    Assert.Equal(issued.Identity.SubmissionRevision, latest.Submission);
                    Assert.True(latest.Sequence >= issued.Identity.InvalidationSequence);
                    Assert.Equal(MapLoadState.Loading, map.LoadState);
                    var previous = release;
                    built = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (i == 1) map.OrdinaryCandidateBuiltForTesting = null;
                    previous.SetResult();
                }
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Same(model.Snapshot, map.AdapterAcceptedSnapshotForTesting);
                Assert.True(map.AdapterFrameIdentityForTesting?.IsComplete);
            }
            finally { tiles.TrySetResult(); release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("initial")]
    [InlineData("style")]
    [InlineData("resize")]
    [InlineData("dpi")]
    [InlineData("drawn")]
    [InlineData("drawn-then-failed")]
    public Task ComposedLoadKeepsGeneratedFrameAndLatestOverlay(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = TestWindow(map);
            var notifications = Observe(map);
            var ready = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var messages = new List<PresentationMessage>();
            try
            {
                window.Show();
                var model = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                if (change is not ("initial" or "drawn" or "drawn-then-failed"))
                {
                    map.SetMapStyle(MapStyle.Parse(Background));
                    await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                }

                map.BeforeSingleGenerationForTesting = Block;
                map.BeforeSeparatedGenerationForTesting = Block;
                void Block(AcceptedFrameLifetime lifetime)
                {
                    if (ready.TrySetResult(lifetime) && !release.Wait(TimeSpan.FromSeconds(20)))
                        throw new TimeoutException("The test did not release frame generation.");
                }

                map.PresentationMessageSinkForTesting = messages.Add;
                var expectedLoads = change is "initial" or "drawn" or "drawn-then-failed" ? 1 : change == "style" ? 2 : 1;
                if (change is "initial" or "style" or "drawn" or "drawn-then-failed")
                    map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#000000")));
                else if (change == "resize") window.Width += 32;
                else
                {
                    window.SetRenderScaling(1.5);
                    map.InvalidateVisual();
                }
                await Pump(window, () => ready.Task.IsCompleted);
                for (var i = 1; i <= 4; i++)
                {
                    model.ReplaceOverlays([new MapMarker("live", new LngLat(i, 0), new MapOverlayColor(0, 255, 0, 128), 20)]);
                    await Pump(window, () => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                }

                release.Set();
                await Pump(window, () => ReferenceEquals(map.AdapterFrameLifetimeForTesting, ready.Task.Result)
                    && map.CompositionPacketForTesting is { IsFormalFrame: true } packet
                    && ReferenceEquals(packet.Overlay, model.Snapshot));
                Assert.Equal(expectedLoads - (change is "initial" or "style" or "drawn" or "drawn-then-failed" ? 1 : 0),
                    notifications.Count(state => state == MapLoadState.Loaded));

                if (change is "drawn" or "drawn-then-failed")
                {
                    var compositor = map.CompositionHandlerForTesting!;
                    foreach (var message in messages) compositor.Apply(message);
                    var posted = new List<Action>();
                    compositor.PostForTesting = posted.Add;
                    try
                    {
                        using var drawn = SKSurface.Create(new SKImageInfo(400, 300))!;
                        Assert.True(compositor.Render(drawn.Canvas));
                        model.ReplaceOverlays([new MapMarker("live", default, new MapOverlayColor(0, 255, 0, 128), 20)]);
                        await Pump(window, () => ReferenceEquals(map.CompositionPacketForTesting?.Overlay, model.Snapshot));
                        if (change == "drawn-then-failed")
                        {
                            foreach (var message in messages.Where(message => message.Stamp.Revision > compositor.LastWholeDrawStamp?.Revision))
                                compositor.Apply(message);
                            var renderer = PresentationRenderer.AfterMapForTesting;
                            try
                            {
                                PresentationRenderer.AfterMapForTesting = () => throw new InvalidOperationException("marker redraw");
                                Assert.Throws<InvalidOperationException>(() => compositor.Render(drawn.Canvas));
                            }
                            finally { PresentationRenderer.AfterMapForTesting = renderer; }
                        }
                        foreach (var callback in posted) callback();
                        await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                        Assert.Single(notifications, state => state == MapLoadState.Loaded);
                        return;
                    }
                    finally { compositor.PostForTesting = null; }
                }

                model.ReplaceOverlays([new MapMarker("live", default, new MapOverlayColor(0, 255, 0, 128), 20)]);
                await Pump(window, () => ReferenceEquals(map.CompositionPacketForTesting?.Overlay, model.Snapshot));
                var handler = Assert.IsType<PresentationHandler>(map.CompositionHandlerForTesting);
                foreach (var message in messages) handler.Apply(message);
                var size = map.CompositionPacketForTesting!.Position.LogicalSize;
                using var surface = SKSurface.Create(new SKImageInfo((int)size.Width, (int)size.Height))!;
                Assert.True(handler.Render(surface.Canvas));
                using var image = surface.Snapshot();
                using var pixels = SKBitmap.FromImage(image);
                var center = pixels.GetPixel(pixels.Width / 2, pixels.Height / 2);
                var singlePass = change is "initial" or "style" or "drawn" or "drawn-then-failed" ? 128 : 145;
                Assert.InRange(center.Green - center.Red, singlePass - 2, singlePass + 2);
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                Assert.Equal(expectedLoads, notifications.Count(state => state == MapLoadState.Loaded));
            }
            finally { release.Set(); map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ComposedLoadShowsIncompleteTilesDuringOverlayUpdates() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var tiles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using var client = new HttpClient(new Handler(async (_, token) =>
            {
                if (Interlocked.Increment(ref requests) == 1)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
                await tiles.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }));
            var map = new MapControl { Zoom = 3 };
            var window = TestWindow(map);
            var notifications = Observe(map);
            var partial = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            map.BeforeSingleGenerationForTesting = lifetime =>
            {
                if (!lifetime.Frame.IsComplete && lifetime.Frame.Items.Count > 0 && partial.TrySetResult(lifetime)
                    && !release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
            };
            try
            {
                window.Show();
                var model = map.Map;
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, true), options: new() { HttpClient = client }));
                await Pump(window, () => partial.Task.IsCompleted);
                for (var i = 0; i < 4; i++)
                {
                    model.ReplaceOverlays([new MapMarker("partial", new LngLat(i, 0), new MapOverlayColor(0, 255, 0, 255))]);
                    await Pump(window, () => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                }
                release.Set();
                await Pump(window, () => ReferenceEquals(map.AdapterFrameLifetimeForTesting, partial.Task.Result)
                    && ReferenceEquals(map.CompositionPacketForTesting?.Overlay, model.Snapshot));
                Assert.Equal(MapLoadState.Loading, model.LoadState);
                Assert.DoesNotContain(MapLoadState.Loaded, notifications);
                tiles.TrySetResult();
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                Assert.Single(notifications, state => state == MapLoadState.Loaded);
            }
            finally { release.Set(); tiles.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task IncompleteFrameDuringTileArrival(bool rasterizing, bool resize) =>
        IncompleteFrameDuringTileArrivalCore(rasterizing, resize, null);

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("offscreen")]
    [InlineData("touch")]
    [InlineData("redraw")]
    public Task OlderIncompleteFrameDuringInteraction(string boundary) =>
        IncompleteFrameDuringTileArrivalCore(boundary != "offscreen", false, boundary);

    [Trait("Category", "E2E")]
    [Fact]
    public Task SuccessiveOlderIncompleteFramesDrawAtTheSamePosition() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var tiles = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>();
            var remaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler(async (uri, token) =>
            {
                var tile = tiles.GetOrAdd(uri.AbsolutePath, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
                var ready = await Task.WhenAny(tile.Task, remaining.Task).WaitAsync(token);
                return ReferenceEquals(ready, tile.Task)
                    ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) }
                    : new(HttpStatusCode.NoContent);
            }));
            var map = new MapControl { Zoom = 3 };
            var window = TestWindow(map);
            var notifications = Observe(map);
            var frames = new[] { Step(), Step() };
            static (TaskCompletionSource<AdapterFrameCandidate> Built, TaskCompletionSource Release) Step() =>
                (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
            static string PathFor(TileId id) => $"/tiles/{id.Z}/{id.X}/{id.Y}";

            try
            {
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                var session = adapter.SessionForTesting;
                adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                map.OrdinaryCandidateBuiltForTesting = candidate =>
                {
                    var count = candidate.Identity.ItemCount;
                    if (candidate.Identity.IsComplete || count < 1 || count > frames.Length) return;
                    var step = frames[count - 1];
                    if (step.Built.TrySetResult(candidate))
                        step.Release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                };
                window.Show();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, true), options: new() { HttpClient = client }));
                await Pump(window, () => session.BranchesForTesting.SingleOrDefault()?.CurrentSubmission is { } submitted
                    && submitted.Targets.Select(p => PathFor(p.Tile)).Distinct().Count(tiles.ContainsKey) >= 3);
                var submission = session.BranchesForTesting.Single().CurrentSubmission;
                var targets = submission.Targets.Select(p => p.Tile).Distinct().Where(tile => tiles.ContainsKey(PathFor(tile)))
                    .Take(3).ToArray();
                Assert.True(submission.Targets.Select(p => p.Tile).Distinct().Count() > targets.Length);
                tiles[PathFor(targets[0])].SetResult();
                await submission.Handle!.WaitForOutcomeAsync(targets[0]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                long previousSequence = -1;
                for (var i = 0; i < frames.Length; i++)
                {
                    var step = frames[i];
                    adapter.AllowFrameCandidateAcquisitionForTesting = null;
                    map.InvalidateVisual();
                    await Pump(window, () => step.Built.Task.IsCompleted);
                    var candidate = await step.Built.Task;
                    // Keep the next acquisition from overtaking this draw in the capture loop.
                    adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                    var drawn = map.CompositionDrawnRevisionForTesting;
                    var sequence = candidate.Identity.InvalidationSequence;
                    var beforeArrival = session.InvalidationSequence;
                    tiles[PathFor(targets[i + 1])].SetResult();
                    await submission.Handle.WaitForOutcomeAsync(targets[i + 1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    await Pump(window, () => session.InvalidationSequence > beforeArrival);
                    Assert.True(sequence > previousSequence && sequence < session.InvalidationSequence);
                    step.Release.SetResult();
                    await Pump(window, () => ReferenceEquals(candidate.Frame, map.AdapterFrameLifetimeForTesting?.Frame)
                        && map.CompositionDrawnRevisionForTesting > drawn);
                    Assert.Same(candidate.Snapshot, map.AdapterAcceptedSnapshotForTesting);
                    Assert.Same((await frames[0].Built.Task).Snapshot, candidate.Snapshot);
                    previousSequence = sequence;
                }
                Assert.Equal(new[] { MapLoadState.Loading }, notifications);
                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                remaining.SetResult();
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded }, notifications);
            }
            finally
            {
                foreach (var step in frames) step.Release.TrySetResult();
                remaining.TrySetResult();
                window.Close();
                await map.DisposeAsync();
            }
        });

    private static Task IncompleteFrameDuringTileArrivalCore(bool rasterizing, bool resize, string? boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var tilesByPath = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>>();
            var nextTile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remainingTiles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using var client = new HttpClient(new Handler(async (uri, token) =>
            {
                if (boundary is not null)
                {
                    Interlocked.Increment(ref requests);
                    var tile = tilesByPath.GetOrAdd(uri.AbsolutePath, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
                    var ready = await Task.WhenAny(tile.Task, remainingTiles.Task).WaitAsync(token);
                    return ReferenceEquals(ready, tile.Task) && await tile.Task
                        ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) }
                        : new(HttpStatusCode.NoContent);
                }
                switch (Interlocked.Increment(ref requests))
                {
                    case 1:
                        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
                    case 2:
                        await nextTile.Task.WaitAsync(token);
                        break;
                    default:
                        await remainingTiles.Task.WaitAsync(token);
                        break;
                }
                return new(HttpStatusCode.NoContent);
            }));
            var map = new MapControl { Zoom = 3 };
            var window = TestWindow(map);
            var notifications = Observe(map);
            MultiSourceMapFrame? delayed = null;
            var invalidationsAtTransfer = -1;
            if (boundary == "redraw")
            {
                map.SeparatedDispatcher = new PublishOnlyDispatcher();
                map.TransferPresentationInjectionForTesting = _ => invalidationsAtTransfer = map.InvalidateRequestCount;
            }

            void Pause()
            {
                if (entered.TrySetResult())
                    release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            }

            try
            {
                var adapter = Assert.IsType<AvaloniaMapPresentationAdapter>(map.StyleEntryAdapterForTesting);
                var session = adapter.SessionForTesting;
                if (boundary is not null) adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                if (rasterizing)
                {
                    map.BeforeSingleGenerationForTesting = lifetime =>
                    {
                        if (entered.Task.IsCompleted || lifetime.Frame.IsComplete || lifetime.Frame.Items.Count == 0) return;
                        delayed = lifetime.Frame;
                        Pause();
                    };
                }
                else
                {
                    session.BeforeFinalAdmissionForTesting = () =>
                    {
                        if (session.LastCapturedLeaseCountForTesting > 0) Pause();
                    };
                    map.OrdinaryCandidateBuiltForTesting = candidate =>
                    {
                        if (entered.Task.IsCompleted) delayed ??= candidate.Frame;
                    };
                }

                window.Show();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource, true), options: new() { HttpClient = client }));
                TaskCompletionSource<bool>? secondTile = null;
                if (boundary is not null)
                {
                    static string PathFor(TileId id) => $"/tiles/{id.Z}/{id.X}/{id.Y}";
                    await Pump(window, () => session.BranchesForTesting.SingleOrDefault()?.CurrentSubmission is { } submitted
                        && submitted.Targets.Select(p => PathFor(p.Tile)).Distinct().Count(tilesByPath.ContainsKey) >= 2);
                    var submission = session.BranchesForTesting.Single().CurrentSubmission;
                    var requested = submission.Targets.Select(p => p.Tile).Distinct()
                        .Where(tile => tilesByPath.ContainsKey(PathFor(tile))).Take(2).ToArray();
                    tilesByPath[PathFor(requested[0])].SetResult(true);
                    secondTile = tilesByPath[PathFor(requested[1])];
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await submission.Handle!.WaitForOutcomeAsync(requested[0], timeout.Token);
                    adapter.AllowFrameCandidateAcquisitionForTesting = null;
                }
                await Pump(window, () => entered.Task.IsCompleted && Volatile.Read(ref requests) >= 2);
                var before = adapter.GetAcquisitionRequest()!.Value;
                var worker = Assert.IsAssignableFrom<Task>(rasterizing
                    ? map.SeparatedFrameTaskForTesting : map.HeldTaskForTesting);
                if (secondTile is not null) secondTile.SetResult(false);
                else nextTile.SetResult();
                await Pump(window, () => session.InvalidationSequence > before.Sequence);
                if (boundary == "offscreen")
                {
                    var metrics = new ViewportMetrics(new SizeD(map.Bounds.Width, map.Bounds.Height), 1);
                    var viewport = new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(-90, 0)),
                        map.Zoom, 0, Insets.Zero), metrics);
                    using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                    using var image = surface.Snapshot();
                    map.SeedPanPreviewForTesting(image, viewport, map.Center);
                    Assert.True(map.PanPreviewActiveForTesting);
                    Assert.False(map.PanPreviewIntersectsForTesting);
                }
                if (boundary == "touch")
                {
                    var finger = new Pointer(1, PointerType.Touch, true);
                    map.RaiseEvent(new PointerPressedEventArgs(map, finger, window, new Point(200, 150), 1,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                        KeyModifiers.None, 1));
                    Assert.Same(map, finger.Captured);
                }
                if (resize)
                {
                    map.Width = 320;
                    await Pump(window, () => map.Bounds.Width == 320);
                }
                release.SetResult();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));

                if (boundary == "redraw")
                {
                    using var target = new global::Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(400, 300));
                    if (invalidationsAtTransfer < 0)
                        using (var context = target.CreateDrawingContext()) map.Render(context);
                    Assert.Same(delayed, map.AdapterFrameLifetimeForTesting?.Frame);
                    Assert.True(invalidationsAtTransfer >= 0);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (map.InvalidateRequestCount == invalidationsAtTransfer) await Task.Delay(10, timeout.Token);
                    return;
                }
                if (boundary is "touch" or "offscreen")
                {
                    using (window.CaptureRenderedFrame()) { }
                    Assert.NotSame(Assert.IsType<MultiSourceMapFrame>(delayed), map.AdapterFrameLifetimeForTesting?.Frame);
                    return;
                }
                if (resize)
                {
                    // The session may drop the build before it even yields a candidate.
                    using (window.CaptureRenderedFrame()) { }
                    Assert.False(delayed is not null && ReferenceEquals(delayed, map.AdapterFrameLifetimeForTesting?.Frame));
                }
                else
                {
                    var frame = Assert.IsType<MultiSourceMapFrame>(delayed);
                    Assert.False(frame.IsComplete);
                    Assert.True(frame.InvalidationSequence < session.InvalidationSequence);
                    var newerRequest = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    adapter.BeforeRequestedFrameForTesting = request => newerRequest.TrySetResult(request.Sequence);
                    await Pump(window, () => ReferenceEquals(frame, map.AdapterFrameLifetimeForTesting?.Frame)
                        && map.CompositionDrawnRevisionForTesting > 0);
                    Assert.Equal(new[] { MapLoadState.Loading }, notifications);

                    var accepted = map.AdapterFrameIdentityForTesting!.Value;
                    Assert.False(map.CanAdmitAdapterFrameForTesting(accepted with
                    {
                        InvalidationSequence = accepted.InvalidationSequence - 1,
                        ItemCount = accepted.ItemCount + 1,
                    }, map.AdapterAcceptedSnapshotForTesting!));
                    await Pump(window, () => newerRequest.Task.IsCompleted);
                    Assert.True(await newerRequest.Task > frame.InvalidationSequence);
                }

                remainingTiles.SetResult();
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Loaded }, notifications);
                var complete = map.AdapterFrameIdentityForTesting!.Value;
                Assert.True(complete.IsComplete);
                Assert.True(complete.InvalidationSequence > before.Sequence);
                Assert.False(map.CanAdmitAdapterFrameForTesting(complete with
                {
                    InvalidationSequence = complete.InvalidationSequence + 1,
                    IsComplete = false,
                    ItemCount = complete.ItemCount + 1,
                }, map.AdapterAcceptedSnapshotForTesting!));
            }
            finally
            {
                release.TrySetResult();
                nextTile.TrySetResult();
                remainingTiles.TrySetResult();
                window.Close();
                await map.DisposeAsync();
            }
        });

    // Publication uses InvokeAsync. Suppress the worker's redundant completion
    // post so only the redraw requested when consuming the result can wake us.
    private sealed class PublishOnlyDispatcher : ISeparatedFrameDispatcher
    {
        public bool HasShutdownStarted => false;
        public event EventHandler ShutdownStarted { add { } remove { } }
        public async Task InvokeAsync(Action action) => await Dispatcher.UIThread.InvokeAsync(action);
        public void Post(Action action) { }
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(HttpStatusCode.NotFound, false, MapLoadState.Loaded)]
    [InlineData(HttpStatusCode.Forbidden, false, MapLoadState.Failed)]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Fact]
    public Task SuccessfulCurrentDrawRecoversFromRenderingFailure() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var map = new MapControl();
            var window = TestWindow(map);
            var model = map.Map;
            var states = Observe(map);
            var messages = new List<PresentationMessage>();
            var originalHook = PresentationRenderer.AfterMapForTesting;
            try
            {
                window.Show();
                map.PresentationMessageSinkForTesting = messages.Add;
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => messages.Any(message => message.Packet?.LoadTicket is not null));
                var initial = model.Snapshot;
                var failedTicket = messages.Last(message => message.Packet?.LoadTicket is not null).Packet!.LoadTicket;
                var handler = Assert.IsType<PresentationHandler>(map.CompositionHandlerForTesting);
                foreach (var message in messages) handler.Apply(message);
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));

                var fault = new InvalidOperationException("test draw fault");
                PresentationRenderer.AfterMapForTesting = () => throw fault;
                Assert.Same(fault, Record.Exception(() => handler.Render(surface.Canvas)));
                PresentationRenderer.AfterMapForTesting = originalHook;
                await Pump(window, () => model.LoadState == MapLoadState.Failed);
                Assert.Equal(MapLoadFailureKind.Rendering, Assert.Single(model.LoadFailures).Kind);

                messages.Clear();
                var revision = model.SetCamera(new MapCamera(initial.Camera.Center, 1));
                await Pump(window, () => map.AdapterAcceptedSnapshotForTesting?.Revision == revision
                    && messages.Any(message => message.Packet is { LoadTicket: not null } packet
                        && !ReferenceEquals(packet.LoadTicket, failedTicket)));
                Assert.Same(initial.Content, model.Snapshot.Content);
                Assert.Equal(MapLoadState.Failed, model.LoadState);
                foreach (var message in messages) handler.Apply(message);
                Assert.True(handler.Render(surface.Canvas));
                await Pump(window, () => model.LoadState == MapLoadState.Loaded);
                Assert.Empty(model.LoadFailures);
                Assert.Equal([MapLoadState.Loading, MapLoadState.Failed, MapLoadState.Loaded], states);
            }
            finally
            {
                PresentationRenderer.AfterMapForTesting = originalHook;
                map.PresentationMessageSinkForTesting = null;
                window.Close();
            }
        });

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
                Assert.Equal("The map style must use a supported vector source type.", failure.Reason);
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
                    // A completed monitor can still have invalidations queued for dispatch.
                    if (reuse && (session.IsInvalidationDispatcherRunningForTesting
                        || frame.InvalidationSequence != session.InvalidationSequence)) return false;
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

    private sealed class RetryHandler(string kind, int fault, int failures) : HttpMessageHandler
    {
        internal byte[] Tile = CenterPointTile;
        internal TaskCompletionSource? Fourth;
        internal int Sends;
        internal int Leaves;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var range = request.Headers.Range?.Ranges.Single();
            if (range?.From == 49152) Interlocked.Increment(ref Leaves);
            if ((kind == "xyz" || range?.From == 65536 || path.EndsWith(".png") || path.EndsWith(".pbf"))
                && Interlocked.Increment(ref Sends) <= failures)
            {
                if (fault == 1) throw new HttpRequestException();
                if (fault == 2) throw new TaskCanceledException();
                var failed = new HttpResponseMessage((HttpStatusCode)fault) { RequestMessage = request };
                return Sends == 4 && Fourth is { } gate ? ReleaseFourth(gate.Task, failed) : Task.FromResult(failed);
            }
            if (range is not null)
            {
                var archive = new byte[98304];
                "PMTiles"u8.CopyTo(archive);
                archive[7] = 3;
                void Write(int i, int n) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(i), n);
                Write(8, 127); Write(16, 5); Write(24, 32780); Write(32, 2);
                Write(40, 49152); Write(48, 5); Write(56, 65536); Write(64, 32768);
                Write(72, 1); Write(80, 1); Write(88, 1);
                archive[96] = archive[97] = archive[98] = archive[99] = 1;
                new byte[] { 1, 0, 0, 5, 1 }.CopyTo(archive, 127);
                "{}"u8.CopyTo(archive.AsSpan(32780));
                new byte[] { 1, 0, 1, (byte)CenterPointTile.Length, 1 }.CopyTo(archive, 49152);
                CenterPointTile.CopyTo(archive, 65536);
                var start = (int)range.From!.Value;
                var end = (int)range.To!.Value;
                var content = new ByteArrayContent(archive[start..(end + 1)]);
                content.Headers.ContentRange = new(start, end, archive.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                    { Content = content, RequestMessage = request });
            }
            var response = path.EndsWith(".json")
                ? Text("""{"pin":{"x":0,"y":0,"width":1,"height":1,"pixelRatio":1}}""")
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(path.EndsWith(".png")
                        ? Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/ABiRRv8DowHvABWc0QAAAABJRU5ErkJggg==")
                        : path.EndsWith(".pbf") ? [10,6,10,4,84,101,115,116] : Tile)
                };
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static async Task<HttpResponseMessage> ReleaseFourth(Task gate, HttpResponseMessage response)
    {
        await gate.ConfigureAwait(false);
        return response;
    }

    private static string RetryStyle(string kind) => kind switch
    {
        "xyz" => VectorStyle(TileSource, true),
        "range" => VectorStyle("""{"type":"vector","tiles":["pmtiles://https://fixture.test/archive.pmtiles/{z}/{x}/{y}"]}""", true),
        _ => """{"version":8,"glyphs":"https://fixture.test/{fontstack}/{range}.pbf","sprite":"https://fixture.test/sprite","sources":{"roads":"""
            + TileSource + """},"layers":[{"id":"bg","type":"background"},{"id":"symbols","type":"symbol","source":"roads","source-layer":"v","layout":"""
            + (kind == "sprite" ? """{"icon-image":"pin"}""" : """{"text-field":"A","text-font":["Test"]}""") + "}]}"
    };

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("xyz", 503)]
    [InlineData("xyz", 1)]
    [InlineData("xyz", 2)]
    [InlineData("range", 503)]
    [InlineData("range", 1)]
    [InlineData("range", 2)]
    [InlineData("glyph", 503)]
    [InlineData("glyph", 1)]
    [InlineData("glyph", 2)]
    [InlineData("sprite", 503)]
    [InlineData("sprite", 1)]
    [InlineData("sprite", 2)]
    public Task RetryRecoversWithoutInput(string kind, int fault) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var handler = new RetryHandler(kind, fault, 1);
            using var client = new HttpClient(handler);
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(RetryStyle(kind), options: new() { HttpClient = client }));
                await Pump(window, () => states.Contains(MapLoadState.PartiallyLoaded) || states.Contains(MapLoadState.Loaded));
                Assert.True(states.Contains(MapLoadState.PartiallyLoaded), $"sends={handler.Sends}, states={string.Join(',', states)}");
                Assert.NotEmpty(map.Map.LoadFailures);
                await Pump(window, () => states.Last() == MapLoadState.Loaded);
                Assert.Empty(map.Map.LoadFailures);
                Assert.Equal(2, handler.Sends);
                if (kind == "range") Assert.True(handler.Leaves > 0);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("sprite")]
    [InlineData("glyph")]
    [InlineData("range")]
    [InlineData("xyz")]
    public Task RetryStopsAfterFourPhysicalSends(string kind) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var handler = new RetryHandler(kind, 500, 4) { Fourth = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            using var client = new HttpClient(handler);
            var map = new MapControl();
            var window = TestWindow(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(RetryStyle(kind), options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded);
                for (int i = 1; i <= 3; i++)
                {
                    map.Zoom = i * 0.01;
                    await Pump(window, () => handler.Sends > i);
                }
                var before = map.StyleEntryModelForTesting!.Snapshot.Revision;
                window.Width += 10;
                await Pump(window, () => map.StyleEntryModelForTesting!.Snapshot.Revision > before);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal(4, handler.Sends);
                handler.Fourth.SetResult();
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded);
                await Task.Delay(4300);
                using var frame = window.CaptureRenderedFrame();
                Assert.Equal(4, handler.Sends);
                Assert.NotEmpty(map.Map.LoadFailures);
            }
            finally { handler.Fourth.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("reload")]
    [InlineData("dispose")]
    [InlineData("move")]
    [InlineData("404")]
    public Task RetryOnlyWhileRequired(string mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            int sends = 0;
            using var client = new HttpClient(new Handler((uri, _) =>
            {
                if (uri.AbsolutePath == "/tiles/0/0/0" && Interlocked.Increment(ref sends) == 1)
                    return new HttpResponseMessage(mode == "404" ? HttpStatusCode.NotFound : HttpStatusCode.RequestTimeout);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CenterPointTile) };
            }));
            var map = new MapControl { Zoom = 0 };
            var window = TestWindow(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(RetryStyle("xyz"), options: new() { HttpClient = client }));
                await Pump(window, () => sends == 1 && map.LoadState != MapLoadState.Loading);
                if (mode == "reload") map.SetMapStyle(MapStyle.Parse(Background));
                if (mode == "move") map.Zoom = 4;
                if (mode == "dispose") { window.Close(); await map.DisposeAsync(); }
                if (mode is "move" or "reload") await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                await Task.Delay(1250);
                Assert.Equal(1, sends);
                if (mode == "move")
                {
                    map.Zoom = 0;
                    await Pump(window, () => sends == 2 && map.LoadState == MapLoadState.Loaded);
                }
            }
            finally { if (window.IsVisible) { window.Close(); await map.DisposeAsync(); } }
        });

    private sealed class RetryClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(22000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(429, true)]
    [InlineData(429, false)]
    [InlineData(503, true)]
    [InlineData(503, false)]
    public async Task RetryGateUsesMappedOriginAcrossKinds(int status, bool date)
    {
        var clock = new RetryClock();
        var handler = new Handler((uri, _) =>
        {
            var result = new HttpResponseMessage(uri.AbsolutePath == "/first" ? (HttpStatusCode)status : HttpStatusCode.OK);
            result.Headers.RetryAfter = date ? new(clock.Now.AddSeconds(8)) : new(TimeSpan.FromSeconds(8));
            return result;
        });
        using var client = new HttpClient(handler);
        var router = new MapResourceRouter(new() { HttpClient = client,
            MapResourceUri = key => new Uri("https://mapped.test" + new Uri(key).AbsolutePath) }, clock);
        using var tile = router.CreateClient(MapResourceKind.Tile);
        using var glyph = router.CreateClient(MapResourceKind.Glyph);
        using var sprite = router.CreateClient(MapResourceKind.Sprite);
        using var range = router.CreateRangeClient();
        using var first = new MapRetry.Attempt();
        using var response = await tile.GetAsync("https://logical.test/first");
        Assert.Equal(clock.Now.AddSeconds(8), first.RetryAt);
        clock.Now = clock.Now.AddSeconds(7);
        var demand = new MapRetry.Demand(router.Retry);
        using var stop = new CancellationTokenSource();
        foreach (var transport in new[] { glyph, sprite, range, tile })
        {
            using var deferred = new MapRetry.Attempt();
            await Assert.ThrowsAsync<HttpRequestException>(() => transport.GetAsync("https://user@MAPPED.test:443/next"));
            Assert.Equal(first.RetryAt, deferred.Deferred);
            Assert.True(demand.Schedule(deferred, stop.Token, () => { }));
        }
        Assert.Equal(1, handler.Calls);
        using var other = await range.GetAsync("https://mapped.test:444/next");
        clock.Now = clock.Now.AddSeconds(1);
        using var allowed = await sprite.GetAsync("https://mapped.test/next");
        Assert.Equal(3, handler.Calls);
        stop.Cancel();
    }

    [Fact]
    public async Task RetryFallbackAndLongestDeadline()
    {
        var clock = new RetryClock();
        var retry = new MapRetry(clock);
        var uri = new Uri("https://mapped.test/");
        Task<HttpResponseMessage> Send(int status, string hint)
        {
            var result = new HttpResponseMessage((HttpStatusCode)status);
            result.Headers.TryAddWithoutValidation("Retry-After", hint);
            return retry.SendAsync(uri, () => Task.FromResult(result));
        }
        using var attempt = new MapRetry.Attempt();
        using var ordinary = await Send(500, "invalid");
        var slow = new TaskCompletionSource<HttpResponseMessage>();
        var overlapping = retry.SendAsync(uri, () => slow.Task);
        foreach (var (hint, delay) in new[] { ("0", 1), ("bad", 2), ("Thu, 01 Jan 1970 00:00:00 GMT", 4), ("0", 4) })
        {
            using var current = new MapRetry.Attempt();
            using var unavailable = await Send(503, hint);
            await Assert.ThrowsAsync<HttpRequestException>(() => Send(200, ""));
            clock.Now = clock.Now.AddSeconds(delay);
            Assert.Equal(clock.Now, current.Deferred);
        }
        using var longAttempt = new MapRetry.Attempt();
        using var limited = await Send(429, "121");
        Assert.False(new MapRetry.Demand(retry).Schedule(longAttempt, default, () => { }));
        slow.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var shortResponse = await overlapping;
        clock.Now = clock.Now.AddSeconds(120);
        await Assert.ThrowsAsync<HttpRequestException>(() => Send(200, ""));
        clock.Now = clock.Now.AddSeconds(1);
        using var success = await Send(200, "");
    }

    private sealed class LateRetryResponse(HttpStatusCode status, TaskCompletionSource disposed)
        : HttpResponseMessage(status)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) disposed.TrySetResult();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public Task LateRetryAfterReloadCannotReplacePixelsOrPublishNotifications(HttpStatusCode lateStatus) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int sends = 0;
            using var client = new HttpClient(new Handler(async (_, _) =>
            {
                if (Interlocked.Increment(ref sends) == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                retryStarted.TrySetResult();
                await release.Task.ConfigureAwait(false); // Simulate a transport ignoring cancellation.
                return new LateRetryResponse(lateStatus, disposed) { Content = new ByteArrayContent(CenterPointTile) };
            }));
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            using var pixel = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
            SKColor Center()
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.CopyPixels(new PixelRect(frame.PixelSize.Width / 2, frame.PixelSize.Height / 2, 1, 1),
                    pixel.GetPixels(), pixel.ByteCount, pixel.RowBytes);
                return pixel.GetPixel(0, 0);
            }
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(RetryStyle("xyz"), options: new() { HttpClient = client }));
                await Pump(window, () => map.LoadState == MapLoadState.PartiallyLoaded && retryStarted.Task.IsCompleted);
                var oldPixel = Center();
                map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#abcdef")));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                var newPixel = Center();
                Assert.NotEqual(oldPixel, newPixel);
                var expected = states.ToArray();
                release.TrySetResult();
                await Pump(window, () =>
                {
                    Assert.Equal(newPixel, Center());
                    return disposed.Task.IsCompleted && map.StyleEntryPendingWorkForTesting == 0;
                });
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal(newPixel, Center());
                Assert.Equal(expected, states);
                Assert.Equal(MapLoadState.Loaded, map.LoadState);
                Assert.Empty(map.LoadFailures);
                Assert.Equal(2, sends);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public Task ThrowingTileSourceWithoutBackgroundKeepsPixelsAndFinishes(bool invalidUri, int temporaryFailures) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            int mapped = 0;
            var handler = new Handler((Uri _, CancellationToken _) =>
            {
                if (mapped <= temporaryFailures) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                throw new InvalidOperationException("invalid tile resolver");
            });
            using var client = new HttpClient(handler);
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                using var pixel = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
                SKColor Center()
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.CopyPixels(new PixelRect(200, 150, 1, 1), pixel.GetPixels(), pixel.ByteCount, pixel.RowBytes);
                    return pixel.GetPixel(0, 0);
                }
                var previous = Center();
                states.Clear();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource), options: new()
                {
                    HttpClient = client,
                    MapResourceUri = key =>
                    {
                        if (!key.Contains("/tiles/")) return null;
                        Interlocked.Increment(ref mapped);
                        return invalidUri ? new Uri("ftp://fixture.test/tile") : null;
                    }
                }));
                await Pump(window, () =>
                {
                    Assert.Equal(previous, Center());
                    return map.LoadState == MapLoadState.Failed;
                }, 250);
                Assert.Equal(new[] { MapLoadState.Loading, MapLoadState.Failed }, states);
                Assert.Equal(MapLoadFailureKind.Tile, Assert.Single(map.LoadFailures).Kind);
                Assert.Equal(temporaryFailures + 1, mapped);
                Assert.Equal(invalidUri ? 0 : mapped, handler.Calls);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(503, 1, MapLoadState.Loaded)]
    [InlineData(503, 4, MapLoadState.Failed)]
    [InlineData(403, 1, MapLoadState.Failed)]
    public Task NoBackgroundRetainsPreviousFrameUntilRecoveryOrFinalFailure(int status, int failures, MapLoadState final) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var handler = new RetryHandler("xyz", status, failures)
            {
                // A polygon covering the entire z0 tile.
                Tile = [26,28,120,2,10,1,118,18,18,24,3,34,14,9,0,0,26,128,64,0,0,128,64,255,63,0,15,40,128,32]
            };
            using var client = new HttpClient(handler);
            var map = new MapControl();
            var window = TestWindow(map);
            var states = Observe(map);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.LoadState == MapLoadState.Loaded);
                using var pixel = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
                SKColor Center()
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.CopyPixels(new PixelRect(200, 150, 1, 1), pixel.GetPixels(), pixel.ByteCount, pixel.RowBytes);
                    return pixel.GetPixel(0, 0);
                }
                var previous = Center();
                states.Clear();
                map.SetMapStyle(MapStyle.Parse(VectorStyle(TileSource), options: new() { HttpClient = client }));
                await Pump(window, () =>
                {
                    if (handler.Sends <= failures) Assert.Equal(previous, Center());
                    return states.Count > 1;
                }, 1600);
                Assert.Equal(new[] { MapLoadState.Loading, final }, states);
                if (final == MapLoadState.Loaded)
                {
                    Assert.NotEqual(previous, Center());
                    Assert.Empty(map.LoadFailures);
                    Assert.Equal(2, handler.Sends);
                }
                else
                {
                    Assert.Equal(MapLoadFailureKind.Tile, Assert.Single(map.LoadFailures).Kind);
                    Assert.Equal(failures, handler.Sends);
                }
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    // Capture drives Render explicitly. This verifies progress when rendered,
    // not that a worker completion independently scheduled a redraw.
    private static async Task Pump(Window window, Func<bool> condition, int attempts = 500)
    {
        for (int i = 0; i < attempts; i++)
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

    private sealed class InterruptedTileBody(Exception failure) : MemoryStream(new byte[] { 1 })
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(failure);
    }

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
