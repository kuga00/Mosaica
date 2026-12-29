using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, MapLoadProblem.AccessDenied, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, MapLoadProblem.Unavailable, 4)]
    public Task LiveInput_FailedZoomKeepsDrawnMapAndLaterZoomRecovers(
        HttpStatusCode status, MapLoadProblem problem, int failedAttempts) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // At z1 the viewport fits inside one tile around this position.
            var center = new LngLat(90, 66.513260443);
            await using var map = new MapControl
            {
                Center = center,
                Zoom = .75,
                AttributionDisplayMode = AttributionDisplayMode.HostProvided,
            };
            var model = map.Map;
            var window = new Window { Width = 96, Height = 96, Content = map, Background = Brushes.Blue };
            using var handler = new ZoomFailureTileHandler(status, failedAttempts);
            using var client = new HttpClient(handler);
            var notifications = new List<MapLoadState>();
            model.LoadStateChanged += (_, args) => notifications.Add(args.State);
            var oldPixel = new SKColor(221, 0, 0);
            var recoveredPixel = new SKColor(0, 221, 0);

            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse("""
                    {"version":8,"sources":{"roads":{"type":"vector","tiles":["https://fixture.test/tiles/{z}/{x}/{y}"]}},"layers":[
                      {"id":"road","type":"fill","source":"roads","source-layer":"v","maxzoom":2,"paint":{"fill-color":"#dd0000"}},
                      {"id":"recovered","type":"fill","source":"roads","source-layer":"v","minzoom":2,"paint":{"fill-color":"#00dd00"}}
                    ]}
                    """, options: new() { HttpClient = client }));
                await DrawUntil(() => map.LoadState == MapLoadState.Loaded && CenterPixel() == oldPixel);
                Assert.Empty(map.LoadFailures);
                notifications.Clear();

                window.MouseWheel(new Point(48, 48), new Vector(0, 1));
                Assert.Equal(1, model.Camera.Zoom);
                await DrawUntil(() => handler.FirstStarted.Task.IsCompleted);
                Assert.Equal(oldPixel, CenterPixel());
                Assert.Equal(MapLoadState.Loaded, map.LoadState);
                Assert.Empty(map.LoadFailures);

                handler.ReleaseFirst.TrySetResult();
                await DrawUntil(() => handler.LastStarted.Task.IsCompleted);
                Assert.Equal(oldPixel, CenterPixel());
                Assert.Equal(MapLoadState.Loaded, map.LoadState);
                Assert.Empty(map.LoadFailures);

                handler.ReleaseLast.TrySetResult();
                await DrawUntil(() => map.LoadState == MapLoadState.Failed);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                map.InvalidateVisual();
                Assert.Equal(oldPixel, CenterPixel());
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal(MapLoadState.Failed, model.LoadState);
                var failure = Assert.Single(model.LoadFailures);
                Assert.Equal((MapLoadFailureKind.Tile, "roads", problem), (failure.Kind, failure.SourceId, failure.Problem));
                Assert.Equal(MapLoadState.Failed, Assert.Single(notifications));
                Assert.Equal(failedAttempts, handler.Attempts);

                model.SetCamera(new MapCamera(center, 2));
                await DrawUntil(() => model.LoadState == MapLoadState.Loaded && CenterPixel() == recoveredPixel);
                Assert.Equal(2, model.Camera.Zoom);
                Assert.Equal(recoveredPixel, CenterPixel());
                Assert.Empty(model.LoadFailures);
                Assert.Equal([MapLoadState.Failed, MapLoadState.Loaded], notifications);

                if (status == HttpStatusCode.Forbidden)
                {
                    model.SetCamera(new MapCamera(center, 1));
                    await DrawUntil(() => model.LoadState == MapLoadState.Failed);
                    Assert.Equal(1, model.Camera.Zoom);
                    map.InvalidateVisual();
                    Assert.Equal(recoveredPixel, CenterPixel());
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.Equal(MapLoadState.Failed, model.LoadState);
                    failure = Assert.Single(model.LoadFailures);
                    Assert.Equal((MapLoadFailureKind.Tile, "roads", problem), (failure.Kind, failure.SourceId, failure.Problem));
                    Assert.Equal([MapLoadState.Failed, MapLoadState.Loaded, MapLoadState.Failed], notifications);
                }
            }
            finally
            {
                handler.ReleaseFirst.TrySetResult();
                handler.ReleaseLast.TrySetResult();
                window.Close();
            }

            SKColor CenterPixel()
            {
                using var capture = window.CaptureRenderedFrame();
                using var bitmap = Decode(capture);
                return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            }

            async Task DrawUntil(Func<bool> condition)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!condition())
                {
                    using var frame = window.CaptureRenderedFrame();
                    await Task.Delay(10, timeout.Token);
                }
            }
        });

    private sealed class ZoomFailureTileHandler(HttpStatusCode failure, int failedAttempts) : HttpMessageHandler
    {
        // A polygon covering the entire vector tile in source-layer "v".
        private static readonly byte[] Tile =
            [26, 28, 120, 2, 10, 1, 118, 18, 18, 24, 3, 34, 14, 9, 0, 0, 26, 128, 64, 0, 0, 128, 64, 255, 63, 0, 15, 40, 128, 32];
        private int _attempts;

        internal readonly TaskCompletionSource FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource LastStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseLast = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Attempts => Volatile.Read(ref _attempts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/tiles/1/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(Tile) };

            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt == 1)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(token);
            }
            if (attempt == failedAttempts)
            {
                LastStarted.TrySetResult();
                await ReleaseLast.Task.WaitAsync(token);
            }
            return new HttpResponseMessage(failure) { RequestMessage = request };
        }
    }
}
