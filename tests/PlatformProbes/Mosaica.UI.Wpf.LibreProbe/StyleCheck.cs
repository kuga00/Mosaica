using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf.LibreProbe;

internal static class StyleCheck
{
    private static readonly Uri Document = new("https://fixture.invalid/style.json");
    private const string OldStyle = """
        {"version":8,"sources":{},"layers":[{"id":"base","type":"background","paint":{"background-color":"#123456"}}]}
        """;
    private const string NewStyle = """
        {"version":8,"sources":{},"layers":[{"id":"base","type":"background","paint":{"background-color":"#a05228"}}]}
        """;

    internal static async Task RunAsync(Window window, WpfMap map, string scenario, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var notices = new List<MapLoadState>();
        MapLoadStateChangedEventArgs? result = null;
        var terminal = Signal();
        var faults = new List<Exception>();
        map.Map.LoadStateChanged += (_, args) =>
        {
            if (!map.Dispatcher.CheckAccess())
            {
                terminal.TrySetException(new InvalidOperationException("Load status arrived off the dispatcher."));
                return;
            }
            notices.Add(args.State);
            if (args.State == MapLoadState.Loading) return;
            result = args;
            terminal.TrySetResult();
        };
        map.Faulted += faults.Add;

        switch (scenario)
        {
            case "placed":
            {
                await map.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded).Task;
                Require(ReferenceEquals(window.Content, map) && map.ActualWidth > 0 && map.Map.LoadState is null,
                    "The map was not ready before requesting a style.");
                var submitted = Signal();
                var bitmap = map.Children.OfType<MapBitmap>().Single();
                var bitmapIndex = map.Children.IndexOf(bitmap);
                map.Children.Remove(bitmap);
                map.FramePresented += (_, _, _, _, _, _) => submitted.TrySetResult();
                map.SetMapStyle(MapStyle.Parse(OldStyle));
                await WaitSignal(submitted.Task);
                await map.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
                Require(map.Map.LoadState == MapLoadState.Loading && !terminal.Task.IsCompleted,
                    "Loaded was reported before the bitmap was attached and drawn.");
                map.Children.Insert(bitmapIndex, bitmap);
                await WaitFor(MapLoadState.Loaded);
                Require(notices.SequenceEqual([MapLoadState.Loading, MapLoadState.Loaded]), "Unexpected load notice order.");
                VerifyFrameRevision(map);
                VerifyFaultDelivery(map, faults);
                break;
            }

            case "replace":
            {
                using var tiles = new HttpClient(new FixtureTiles(immediate: true));
                map.SetMapStyle(FixtureTiles.Style(tiles, attribution: "old"));
                await WaitFor(MapLoadState.Loaded);
                var old = Program.PresentedBitmap(map);
                var oldBrush = map.Children.OfType<Border>().Single().Background;
                ResetTerminal();
                using (var handler = new StyleDocument(NewStyle))
                using (var client = new HttpClient(handler))
                {
                    map.SetMapStyle(Document, new MapStyleLoadOptions { HttpClient = client });
                    try
                    {
                        await WaitSignal(handler.Entered.Task);
                        Require(ReferenceEquals(old, Program.PresentedBitmap(map))
                            && ReferenceEquals(oldBrush, map.Children.OfType<Border>().Single().Background)
                            && map.Attribution == "old", "The pending style displaced the visible map.");
                        map.SetMapStyle(FixtureTiles.Style(tiles, background: "#a05228", attribution: "new"));
                        await WaitSignal(handler.Canceled.Task);
                        await WaitFor(MapLoadState.Loaded);
                    }
                    finally { handler.Release.TrySetResult(); }
                }
                Require(!ReferenceEquals(old, Program.PresentedBitmap(map)) && map.Attribution == "new"
                    && (map.Children.OfType<Border>().Single().Background as SolidColorBrush)?.Color == Color.FromRgb(160, 82, 40),
                    "The replacement bitmap, attribution and background did not arrive together.");
                Require(notices.SequenceEqual([MapLoadState.Loading, MapLoadState.Loaded, MapLoadState.Loading, MapLoadState.Loaded]),
                    "Unexpected notices during replacement.");
                break;

            }
            case "retry":
                using (var handler = new StyleDocument("{"))
                using (var client = new HttpClient(handler))
                {
                    handler.Release.SetResult();
                    map.SetMapStyle(Document, new MapStyleLoadOptions { HttpClient = client });
                    await WaitFor(MapLoadState.Failed);
                    Require(result!.Failures.Single().Kind == MapLoadFailureKind.Style, "Failure was misclassified.");
                }
                ResetTerminal();
                map.SetMapStyle(MapStyle.Parse(OldStyle));
                await WaitFor(MapLoadState.Loaded);
                break;

            case "start-retry":
            {
                var adapter = ReadField(map, "_adapter");
                var session = ReadField(adapter, "_session");
                var startHook = session.GetType().GetProperty("StartAssetSnapshotCreatedForTesting",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var startFailure = new InvalidOperationException("Probe session start failed.");
                var faultReported = Signal();
                var starts = 0;
                var startupInvalidationQueued = false;
                var startupSubscribers = 0;
                map.Faulted += error =>
                {
                    if (ReferenceEquals(error, startFailure)) faultReported.TrySetResult();
                };
                startHook.SetValue(session, (Action<object>)(_ =>
                {
                    if (++starts == 1) throw startFailure;
                    // Deliver an invalidation inside Start, without racing the session event worker.
                    var handlers = (Delegate)ReadField(session, "FrameInvalidated");
                    startupSubscribers = handlers.GetInvocationList().Length;
                    handlers.DynamicInvoke(session, null);
                    startupInvalidationQueued = (int)ReadField(adapter, "_notificationPosted") != 0;
                }));
                try
                {
                    map.SetMapStyle(MapStyle.Parse(OldStyle));
                    await WaitFor(MapLoadState.Failed);
                    await WaitSignal(faultReported.Task);
                    Require(faults.Remove(startFailure), "The injected startup failure was not reported.");
                    ResetTerminal();
                    map.SetMapStyle(MapStyle.Parse(NewStyle));
                    await WaitFor(MapLoadState.Loaded);
                    Require(starts == 2 && startupSubscribers == 1 && startupInvalidationQueued,
                        "The retry did not keep exactly one subscription and queue the startup invalidation.");
                }
                finally { startHook.SetValue(session, null); }
                break;
            }

            case "pan-before-draw":
            {
                var adapter = ReadField(map, "_adapter");
                var input = ReadField(map, "_input");
                var bitmap = map.Children.OfType<MapBitmap>().Single();
                var index = map.Children.IndexOf(bitmap);
                map.Children.Remove(bitmap);
                var submitted = Signal();
                var cameraApplied = Signal();
                map.FramePresented += (_, _, _, _, _, _) => submitted.TrySetResult();
                map.Map.CameraChanged += (_, _) => cameraApplied.TrySetResult();
                var folder = System.IO.Directory.CreateTempSubdirectory("mosaica-pan-");
                try
                {
                    FixtureTiles.WriteArchive(System.IO.Path.Combine(folder.FullName, "tiles.pmtiles"));
                    map.SetMapStyle(MapStyle.Parse("""
                        {"version":8,"sources":{"local":{"type":"vector","url":"pmtiles://./tiles.pmtiles"}},
                         "layers":[{"id":"base","type":"background","paint":{"background-color":"#123456"}}]}
                        """, new Uri(System.IO.Path.Combine(folder.FullName, "style.json"))));
                    await WaitSignal(submitted.Task);
                    var image = ReadField(adapter, "_visible");
                    var submission = ReadField(adapter, "_submitted");
                    Require(map.Map.LoadState == MapLoadState.Loading, "The detached bitmap finished loading.");
                    input.GetType().GetMethod("ActivatePan", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(input, null);
                    var camera = map.Camera;
                    map.Map.SetCamera(new MapCamera(new LngLat(camera.Center.Longitude + 0.001, camera.Center.Latitude),
                        camera.Zoom));
                    await WaitSignal(cameraApplied.Task);
                    Require(ReferenceEquals(image, ReadField(adapter, "_visible"))
                        && ReferenceEquals(submission, ReadField(adapter, "_submitted")),
                        "The pan requested a replacement image.");
                    map.Children.Insert(index, bitmap);
                    await WaitFor(MapLoadState.Loaded);
                }
                finally
                {
                    await map.DisposeAsync();
                    folder.Delete(recursive: true);
                }
                break;
            }

            case "partial":
                using (var client = new HttpClient(new FixtureTiles(immediate: true)))
                {
                    map.SetMapStyle(FixtureTiles.Style(client, partial: true));
                    await WaitFor(MapLoadState.PartiallyLoaded);
                    var failure = result!.Failures.Single();
                    Require(failure.Kind == MapLoadFailureKind.Source && failure.SourceId == "ignored"
                        && failure.Problem == MapLoadProblem.UnsupportedSourceType, "Partial load lost the skipped source.");
                }
                break;

            case "close":
                using (var handler = new StyleDocument(NewStyle))
                using (var client = new HttpClient(handler))
                {
                    map.SetMapStyle(Document, new MapStyleLoadOptions { HttpClient = client });
                    try
                    {
                        await WaitSignal(handler.Entered.Task);
                        await map.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
                        var closing = map.DisposeAsync().AsTask();
                        await WaitSignal(handler.Canceled.Task);
                        Require(!closing.IsCompleted, "Closing abandoned preparation still in flight.");
                        handler.Release.TrySetResult();
                        await WaitSignal(closing);
                        Require(map.Map.LoadState is null && notices.SequenceEqual([MapLoadState.Loading]),
                            "The closed map published a load result.");
                    }
                    finally { handler.Release.TrySetResult(); }
                }
                break;

            default:
                throw new ArgumentException($"Unknown style check: {scenario}", nameof(scenario));
        }

        Require(faults.Count == 0, "Map faulted during style check.");
        Console.WriteLine($"STYLE PASS {scenario}");

        void ResetTerminal()
        {
            result = null;
            terminal = Signal();
        }

        async Task WaitSignal(Task signal)
        {
            try { await signal.WaitAsync(deadline.Token); }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Style check did not finish: {scenario}.", error);
            }
        }

        async Task WaitFor(MapLoadState state)
        {
            await WaitSignal(terminal.Task);
            Require(result?.State == state && map.Map.LoadState == state, $"Expected {state}, got {result?.State}.");
        }
    }

    private static void VerifyFrameRevision(WpfMap map)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var adapter = typeof(WpfMap).GetField("_adapter", privateInstance)!.GetValue(map)!;
        var invalidatedEvent = adapter.GetType().GetEvent("FrameInvalidated")!;
        ulong? presented = null;
        ulong? invalidated = null;
        EventHandler<EventArgs> observeInvalidation = (_, args) =>
            invalidated = (ulong)args.GetType().GetProperty("Revision")!.GetValue(args)!;
        var handler = Delegate.CreateDelegate(invalidatedEvent.EventHandlerType!,
            observeInvalidation.Target, observeInvalidation.Method);
        invalidatedEvent.AddEventHandler(adapter, handler);
        map.FramePresented += OnPresented;
        try
        {
            adapter.GetType().GetMethod("ReportPresented", privateInstance)!.Invoke(adapter,
                [map.Snapshot, false, 1L]);
            Require(presented is not null && presented == invalidated && presented != map.Revision,
                "Reentry changed the revision of a frame invalidation.");
        }
        finally
        {
            map.FramePresented -= OnPresented;
            invalidatedEvent.RemoveEventHandler(adapter, handler);
        }

        void OnPresented(MapCamera camera, ulong revision, long sequence, double width,
            double height, bool complete)
        {
            presented = revision;
            map.Map.AddOverlay(new MapMarker("reentry", camera.Center, new MapOverlayColor(1, 2, 3, 255), 4));
        }
    }

    private static void VerifyFaultDelivery(WpfMap map, List<Exception> faults)
    {
        var expected = new InvalidOperationException("Probe fault");
        var received = false;
        map.Faulted += Throw;
        map.Faulted += Observe;
        try
        {
            map.ReportFault(expected);
            Require(received && faults.Remove(expected), "A throwing fault handler interrupted fault delivery.");
        }
        finally
        {
            map.Faulted -= Throw;
            map.Faulted -= Observe;
        }

        void Throw(Exception _) => throw new InvalidOperationException("Probe fault handler");
        void Observe(Exception fault) => received = ReferenceEquals(expected, fault);
    }

    private static object ReadField(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StyleDocument(string json) : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = Signal();
        internal TaskCompletionSource Canceled { get; } = Signal();
        internal TaskCompletionSource Release { get; } = Signal();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Canceled.TrySetResult());
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
