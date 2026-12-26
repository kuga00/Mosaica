using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.RuntimeHarness;

internal static class Program
{
    private static int _exitCode = 1;

    [STAThread]
    private static int Main(string[] args)
    {
        _ = args;
        AppBuilder.Configure<ProbeApplication>()
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(Array.Empty<string>());
        return _exitCode;
    }

    private sealed class ProbeApplication : Application
    {
        public override void Initialize()
        {
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new ProbeWindow();
                desktop.MainWindow = window;
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        var result = await window.RunAsync().ConfigureAwait(true);
                        WriteRecord(result);
                        _exitCode = result.ExitCode;
                    }
                    catch (Exception exception)
                    {
                        var result = ProbeResult.Failed(exception);
                        WriteRecord(result);
                        _exitCode = result.ExitCode;
                    }
                    finally
                    {
                        desktop.Shutdown(_exitCode);
                    }
                };
            }

            base.OnFrameworkInitializationCompleted();
        }

        private static void WriteRecord(ProbeResult result)
        {
            var json = JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true,
            });
            var recordPath = Environment.GetEnvironmentVariable("MOSAICA_DESKTOP_PROBE_RECORD");
            if (!string.IsNullOrWhiteSpace(recordPath))
            {
                var fullPath = Path.GetFullPath(recordPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, json + Environment.NewLine);
            }

            Console.Out.WriteLine(json);
        }
    }

    private sealed class ProbeWindow : Window
    {
        private readonly MapControl _map;

        public ProbeWindow()
        {
            Width = 640;
            Height = 420;
            MinWidth = 320;
            MinHeight = 200;
            Title = "Mosaica desktop runtime probe";
            Background = new SolidColorBrush(Color.Parse("#182533"));
            _map = new MapControl
            {
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
            };
            Content = new Border
            {
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.Parse("#1E2A38")),
                Child = _map,
            };
        }

        public async Task<ProbeResult> RunAsync()
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var presentation = new PresentationTracker();
            var beforeRevision = 0UL;
            var afterRevision = 0UL;
            var beforePresentationCallbacks = 0;
            var afterPresentationCallbacks = 0;
            var beforePresentationSequence = 0UL;
            var afterPresentationSequence = 0UL;
            var panApplied = false;
            var fractionalZoomApplied = false;
            var windowAttached = VisualRoot is not null;
            var publicControlComposition = false;
            var nonBackgroundPixels = 0;
            var mapFillPixels = 0;
            var markerPixels = 0;
            var polylinePixels = 0;
            var polygonPixels = 0;
            var attributionRegionChangedPixels = 0;
            var cameraFrameChangedPixels = 0;
            var markerObserved = false;
            var polylineObserved = false;
            var polygonObserved = false;
            var attributionVisualObserved = false;
            var overlayPresentations = new List<OverlayPresentationSample>();
            var cleanupCompleted = false;
            var errors = new List<string>();
            MapModel? model = null;

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { });
                windowAttached = VisualRoot is not null && _map.IsAttachedToVisualTree();

                var adapter = _map.CreatePresentationAdapter();
                var context = SyntheticMapContent.CreateContext();
                var source = SyntheticMapContent.CreateSource();
                var declaration = SyntheticMapContent.CreateAttribution();
                var sourceBinding = MapSourceBinding.CreateCaller(
                    source,
                    context.Style,
                    "synthetic",
                    "desktop-runtime-probe",
                    AttributionResourceOriginKind.Generated,
                    [declaration]);
                var styleBinding = MapStyleBinding.Create(context.Style, [declaration]);
                var runtime = new StyleRuntimeBinding(context, SyntheticMapContent.CreateResolver());
                var content = new MapContent(
                    [sourceBinding],
                    styleBinding,
                    runtime,
                    Array.Empty<MapAssetBinding>(),
                    AttributionPolicy.RequireResolved);

                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(624, 404, 1));
                model.FrameInvalidated += (_, args) =>
                {
                    presentation.Record(args.Sequence);
                };

                var marker = new MapMarker(
                    "synthetic-marker",
                    new LngLat(0, 0),
                    new MapOverlayColor(230, 70, 70, 255),
                    diameter: 18,
                    zIndex: 3);
                var polyline = new MapPolyline(
                    "synthetic-polyline",
                    [new LngLat(-4, -2), new LngLat(4, 2)],
                    new MapOverlayColor(70, 185, 235, 255),
                    width: 5,
                    zIndex: 1);
                var polygon = new MapPolygon(
                    "synthetic-polygon",
                    [new LngLat(-2, 1), new LngLat(2, 1), new LngLat(2, -1), new LngLat(-2, -1)],
                    Array.Empty<IReadOnlyList<LngLat>>(),
                    new MapOverlayColor(80, 205, 115, 190),
                    fillOpacity: 0.8,
                    zIndex: 2);
                var allOverlays = new MapOverlay[] { marker, polyline, polygon };
                model.SetContent(content);

                await model.StartAsync();
                publicControlComposition = model.Snapshot.Content is not null
                    && ReferenceEquals(model.Snapshot.Content.RuntimeBinding.Context, context);

                await WaitUntilAsync(
                    () => presentation.CallbackCount > 0
                        && model.Snapshot.Attribution.Entries.Count > 0,
                    TimeSpan.FromSeconds(5));
                var firstFrame = await CaptureUntilAsync(static frame => frame.MapFillPixels > 0, "map fill");
                nonBackgroundPixels = firstFrame.NonBackgroundPixels;
                mapFillPixels = firstFrame.MapFillPixels;

                // The attribution pass is measured in its dedicated lower-right
                // region by rendering both display modes, rather than inferring
                // it from the presence of an attribution snapshot.
                _map.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
                var withoutAttribution = await CaptureAfterVisualChangeAsync();
                _map.AttributionDisplayMode = AttributionDisplayMode.Default;
                _ = await CaptureAfterVisualChangeAsync();
                attributionRegionChangedPixels = CountRegionDifferences(
                    firstFrame,
                    withoutAttribution,
                    attributionOnly: true);
                attributionVisualObserved = attributionRegionChangedPixels > 0
                    && model.Snapshot.Attribution.Entries.Count > 0
                    && _map.CurrentAttribution?.Entries.Count > 0;

                beforeRevision = model.Snapshot.Revision;
                beforePresentationCallbacks = presentation.CallbackCount;
                beforePresentationSequence = presentation.LastSequence;

                var beforeCamera = model.Snapshot.Camera;
                model.SetCamera(new MapCamera(new LngLat(0.375, 0.25), 2.5));
                panApplied = model.Snapshot.Camera.Center != beforeCamera.Center;
                fractionalZoomApplied = model.Snapshot.Camera.Zoom == 2.5;
                await WaitUntilAsync(() => model.Snapshot.Revision > beforeRevision, TimeSpan.FromSeconds(5));
                await WaitUntilAsync(
                    () => presentation.CallbackCount > beforePresentationCallbacks
                        && presentation.LastSequence > beforePresentationSequence,
                    TimeSpan.FromSeconds(5));
                var secondFrame = await CaptureUntilAsync(
                    frame => frame.MapFillPixels > 0 && CountRegionDifferences(firstFrame, frame) > 0,
                    "map fill after the camera change");
                mapFillPixels = secondFrame.MapFillPixels;
                nonBackgroundPixels = Math.Max(nonBackgroundPixels, secondFrame.NonBackgroundPixels);
                cameraFrameChangedPixels = CountRegionDifferences(firstFrame, secondFrame);
                afterRevision = model.Snapshot.Revision;
                afterPresentationCallbacks = presentation.CallbackCount;
                afterPresentationSequence = presentation.LastSequence;
                if (secondFrame.NonBackgroundPixels == 0)
                {
                    errors.Add("visual render produced no non-background pixels");
                }

                await RestoreCameraAsync(model, beforeCamera, presentation);
                // Capture each overlay alone to measure its own pixels.
                var markerCapture = await ReplaceOverlaysAndCaptureAsync(model, "marker", [marker], presentation);
                var polylineCapture = await ReplaceOverlaysAndCaptureAsync(model, "polyline", [polyline], presentation);
                var polygonCapture = await ReplaceOverlaysAndCaptureAsync(model, "polygon", [polygon], presentation);
                _ = await ReplaceOverlaysAndCaptureAsync(model, "all", allOverlays, presentation);
                overlayPresentations.Add(markerCapture.Sample);
                overlayPresentations.Add(polylineCapture.Sample);
                overlayPresentations.Add(polygonCapture.Sample);
                markerPixels = markerCapture.Frame.MarkerPixels;
                polylinePixels = polylineCapture.Frame.PolylinePixels;
                polygonPixels = polygonCapture.Frame.PolygonPixels;
                markerObserved = markerPixels > 0;
                polylineObserved = polylinePixels > 0;
                polygonObserved = polygonPixels > 0;
                nonBackgroundPixels = Math.Max(
                    nonBackgroundPixels,
                    Math.Max(markerCapture.Frame.NonBackgroundPixels,
                        Math.Max(polylineCapture.Frame.NonBackgroundPixels, polygonCapture.Frame.NonBackgroundPixels)));
            }
            catch (Exception exception)
            {
                errors.Add($"{ExceptionName(exception)}: {SafeMessage(exception)}");
            }
            finally
            {
                if (model is not null)
                {
                    try
                    {
                        await model.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"MapModel dispose: {ExceptionName(exception)}: {SafeMessage(exception)}");
                    }
                }

                try
                {
                    await _map.DisposeAsync();
                    cleanupCompleted = true;
                }
                catch (Exception exception)
                {
                    errors.Add($"MapControl dispose: {ExceptionName(exception)}: {SafeMessage(exception)}");
                }
            }

            var exitCode = windowAttached
                && publicControlComposition
                && presentation.CallbackCount > 0
                && nonBackgroundPixels > 0
                && mapFillPixels > 0
                && markerObserved
                && polylineObserved
                && polygonObserved
                && attributionVisualObserved
                && attributionRegionChangedPixels > 0
                && panApplied
                && fractionalZoomApplied
                && cameraFrameChangedPixels > 0
                && afterRevision > beforeRevision
                && afterPresentationCallbacks > beforePresentationCallbacks
                && afterPresentationSequence > beforePresentationSequence
                && overlayPresentations.Count == 3
                && overlayPresentations.All(static sample => sample.AfterCallbacks > sample.BeforeCallbacks
                    && sample.AfterSequence > sample.BeforeSequence)
                && cleanupCompleted
                && errors.Count == 0
                ? 0
                : 1;
            return new ProbeResult(
                SchemaVersion: 1,
                PackageVersion: "0.1.0-preview.1",
                RuntimeIdentifier: RuntimeInformation.RuntimeIdentifier,
                StartedUtc: startedUtc,
                WindowAttached: windowAttached,
                PublicControlComposition: publicControlComposition,
                PresentationCallbacks: presentation.CallbackCount,
                NonBackgroundPixels: nonBackgroundPixels,
                MapFillPixels: mapFillPixels,
                MarkerPixels: markerPixels,
                PolylinePixels: polylinePixels,
                PolygonPixels: polygonPixels,
                AttributionRegionChangedPixels: attributionRegionChangedPixels,
                CameraFrameChangedPixels: cameraFrameChangedPixels,
                MarkerObserved: markerObserved,
                PolylineObserved: polylineObserved,
                PolygonObserved: polygonObserved,
                AttributionVisualObserved: attributionVisualObserved,
                BeforeRevision: beforeRevision,
                AfterRevision: afterRevision,
                BeforePresentationCallbacks: beforePresentationCallbacks,
                AfterPresentationCallbacks: afterPresentationCallbacks,
                BeforePresentationSequence: beforePresentationSequence,
                AfterPresentationSequence: afterPresentationSequence,
                OverlayPresentations: overlayPresentations,
                PanApplied: panApplied,
                FractionalZoomApplied: fractionalZoomApplied,
                CleanupCompleted: cleanupCompleted,
                ExitCode: exitCode,
                Errors: errors);
        }

        private async Task<FrameObservation> CaptureAfterVisualChangeAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() => InvalidateVisual());
            await Task.Delay(50).ConfigureAwait(true);
            return await CaptureFrameAsync();
        }

        private async Task<FrameObservation> CaptureFrameAsync()
        {
            var visual = ElementComposition.GetElementVisual(this)
                ?? throw new InvalidOperationException("The probe window has no composition visual.");
            using var target = await visual.Compositor.CreateCompositionVisualSnapshot(visual, 1)
                ?? throw new InvalidOperationException("The compositor did not produce a visual snapshot.");
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            using var bitmap = SKBitmap.Decode(stream)
                ?? throw new InvalidDataException("Avalonia visual render did not produce a decodable PNG.");
            var baseline = bitmap.GetPixel(0, 0);
            var pixels = new SKColor[bitmap.Width * bitmap.Height];
            var nonBackground = 0;
            var mapFill = 0;
            var marker = 0;
            var polyline = 0;
            var polygon = 0;
            var attributionStart = AttributionStartRow(bitmap.Height);
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    pixels[(y * bitmap.Width) + x] = pixel;
                    if (y >= attributionStart) continue;
                    if (pixel.Alpha > 8 && pixel != baseline)
                    {
                        nonBackground++;
                    }
                    if (IsMapFillPixel(pixel)) mapFill++;
                    if (IsMarkerPixel(pixel)) marker++;
                    if (IsPolylinePixel(pixel)) polyline++;
                    if (IsPolygonPixel(pixel)) polygon++;
                }
            }

            return new FrameObservation(bitmap.Width, bitmap.Height, pixels, nonBackground, mapFill, marker, polyline, polygon);
        }

        // The probe uses one attribution line at the bottom of the window.
        // Reserve the entire lower band so different system fonts can change its width.
        private static int AttributionStartRow(int height) => height * 3 / 4;

        private static int CountRegionDifferences(
            FrameObservation first,
            FrameObservation second,
            bool attributionOnly = false)
        {
            if (first.Width != second.Width || first.Height != second.Height)
                throw new InvalidDataException("Frame dimensions changed during visual observation.");
            var attributionStart = AttributionStartRow(first.Height);
            var startY = attributionOnly ? attributionStart : 0;
            var endY = attributionOnly ? first.Height : attributionStart;
            var differences = 0;
            for (var y = startY; y < endY; y++)
            {
                for (var x = 0; x < first.Width; x++)
                {
                    var index = (y * first.Width) + x;
                    if (first.Pixels[index] != second.Pixels[index]) differences++;
                }
            }

            return differences;
        }

        // The synthetic fill is #486C5A at 90% opacity over a dark background.
        private static bool IsMapFillPixel(SKColor pixel) =>
            pixel.Alpha == 255
            && pixel.Red is >= 66 and <= 74
            && pixel.Green is >= 99 and <= 110
            && pixel.Blue is >= 85 and <= 92;

        private static bool IsMarkerPixel(SKColor pixel) =>
            pixel.Alpha > 120
            && pixel.Red > pixel.Green + 70
            && pixel.Red > pixel.Blue + 70;

        private static bool IsPolylinePixel(SKColor pixel) =>
            pixel.Alpha > 120
            && pixel.Blue > pixel.Red + 90
            && pixel.Blue > pixel.Green + 20;

        // Distinguish the green overlay from the muted green synthetic map fill.
        private static bool IsPolygonPixel(SKColor pixel) =>
            pixel.Alpha > 40
            && pixel.Green > 120
            && pixel.Green > pixel.Red + 15
            && pixel.Green > pixel.Blue + 8;

        private async Task<OverlayCapture> ReplaceOverlaysAndCaptureAsync(
            MapModel model,
            string overlayKind,
            IReadOnlyList<MapOverlay> overlays,
            PresentationTracker tracker)
        {
            var beforeCallbacks = tracker.CallbackCount;
            var beforeSequence = tracker.LastSequence;
            model.ReplaceOverlays(overlays);
            // Overlay-only adapter commits invalidate the Avalonia control but
            // do not produce a session FrameInvalidated event.  Use a tiny
            // reversible camera nudge as the public presentation barrier so
            // the callback/sequence wait observes the committed overlay.
            var originalCamera = model.Snapshot.Camera;
            var nudgedCamera = new MapCamera(
                new LngLat(originalCamera.Center.Longitude + 0.000001, originalCamera.Center.Latitude),
                originalCamera.Zoom);
            model.SetCamera(nudgedCamera);
            await WaitUntilAsync(
                () => tracker.CallbackCount > beforeCallbacks
                    && tracker.LastSequence > beforeSequence,
                TimeSpan.FromSeconds(5));
            await Dispatcher.UIThread.InvokeAsync(() => { });
            // The wait above is the synchronization contract.  This delay is
            // only a rendering settle aid and must not be used as the proof.
            await Dispatcher.UIThread.InvokeAsync(() => { });
            await Task.Delay(75).ConfigureAwait(true);
            await Dispatcher.UIThread.InvokeAsync(() => { });
            var afterCallbacks = tracker.CallbackCount;
            var afterSequence = tracker.LastSequence;
            if (afterCallbacks <= beforeCallbacks || afterSequence <= beforeSequence)
                throw new InvalidDataException($"Overlay presentation did not advance for {overlayKind}.");
            var captured = await CaptureUntilAsync(frame => HasOverlayPixels(frame, overlayKind), $"{overlayKind} overlay");
            return new OverlayCapture(
                captured,
                new OverlayPresentationSample(
                    overlayKind,
                    beforeCallbacks,
                    afterCallbacks,
                    beforeSequence,
                    afterSequence));
        }

        private async Task<FrameObservation> CaptureUntilAsync(Func<FrameObservation, bool> isReady, string observation)
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var frame = await CaptureFrameAsync().WaitAsync(cancellation.Token);
                    if (isReady(frame)) return frame;
                    await Task.Delay(20, cancellation.Token).ConfigureAwait(true);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for {observation}.");
            }
        }

        private static bool HasOverlayPixels(FrameObservation frame, string overlayKind) => overlayKind switch
        {
            "marker" => frame.MarkerPixels > 0,
            "polyline" => frame.PolylinePixels > 0,
            "polygon" => frame.PolygonPixels > 0,
            "all" => frame.MarkerPixels > 0 && frame.PolylinePixels > 0 && frame.PolygonPixels > 0,
            _ => throw new ArgumentOutOfRangeException(nameof(overlayKind)),
        };

        private static async Task RestoreCameraAsync(
            MapModel model,
            MapCamera camera,
            PresentationTracker tracker)
        {
            if (model.Snapshot.Camera.Equals(camera)) return;
            var beforeCallbacks = tracker.CallbackCount;
            var beforeSequence = tracker.LastSequence;
            model.SetCamera(camera);
            await WaitUntilAsync(
                () => tracker.CallbackCount > beforeCallbacks
                    && tracker.LastSequence > beforeSequence,
                TimeSpan.FromSeconds(5));
            await Dispatcher.UIThread.InvokeAsync(() => { });
            await Task.Delay(75).ConfigureAwait(true);
        }

        private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            while (!condition())
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await Task.Delay(20, cancellation.Token).ConfigureAwait(true);
            }
        }

        private static string SafeMessage(Exception exception)
        {
            try
            {
                var message = exception.Message;
                return string.IsNullOrWhiteSpace(message) ? "operation failed" : message.Trim();
            }
            catch
            {
                return "operation failed";
            }
        }

        private static string ExceptionName(Exception exception) => exception switch
        {
            OperationCanceledException => nameof(OperationCanceledException),
            TimeoutException => nameof(TimeoutException),
            InvalidOperationException => nameof(InvalidOperationException),
            ArgumentException => nameof(ArgumentException),
            _ => nameof(Exception),
        };
    }

    private sealed record FrameObservation(
        int Width,
        int Height,
        SKColor[] Pixels,
        int NonBackgroundPixels,
        int MapFillPixels,
        int MarkerPixels,
        int PolylinePixels,
        int PolygonPixels);

    private sealed class PresentationTracker
    {
        private int _callbackCount;
        private ulong _lastSequence;

        public int CallbackCount => Volatile.Read(ref _callbackCount);

        public ulong LastSequence => Volatile.Read(ref _lastSequence);

        public void Record(ulong sequence)
        {
            Interlocked.Increment(ref _callbackCount);
            Volatile.Write(ref _lastSequence, sequence);
        }
    }

    private sealed record OverlayCapture(
        FrameObservation Frame,
        OverlayPresentationSample Sample);

    private sealed record OverlayPresentationSample(
        string Kind,
        int BeforeCallbacks,
        int AfterCallbacks,
        ulong BeforeSequence,
        ulong AfterSequence);

    private sealed record ProbeResult(
        int SchemaVersion,
        string PackageVersion,
        string RuntimeIdentifier,
        DateTimeOffset StartedUtc,
        bool WindowAttached,
        bool PublicControlComposition,
        int PresentationCallbacks,
        int NonBackgroundPixels,
        int MapFillPixels,
        int MarkerPixels,
        int PolylinePixels,
        int PolygonPixels,
        int AttributionRegionChangedPixels,
        int CameraFrameChangedPixels,
        bool MarkerObserved,
        bool PolylineObserved,
        bool PolygonObserved,
        bool AttributionVisualObserved,
        ulong BeforeRevision,
        ulong AfterRevision,
        int BeforePresentationCallbacks,
        int AfterPresentationCallbacks,
        ulong BeforePresentationSequence,
        ulong AfterPresentationSequence,
        IReadOnlyList<OverlayPresentationSample> OverlayPresentations,
        bool PanApplied,
        bool FractionalZoomApplied,
        bool CleanupCompleted,
        int ExitCode,
        IReadOnlyList<string> Errors)
    {
        public static ProbeResult Failed(Exception exception) => new(
            SchemaVersion: 1,
            PackageVersion: "0.1.0-preview.1",
            RuntimeIdentifier: RuntimeInformation.RuntimeIdentifier,
            StartedUtc: DateTimeOffset.UtcNow,
            WindowAttached: false,
            PublicControlComposition: false,
            PresentationCallbacks: 0,
            NonBackgroundPixels: 0,
            MapFillPixels: 0,
            MarkerPixels: 0,
            PolylinePixels: 0,
            PolygonPixels: 0,
            AttributionRegionChangedPixels: 0,
            CameraFrameChangedPixels: 0,
            MarkerObserved: false,
            PolylineObserved: false,
            PolygonObserved: false,
            AttributionVisualObserved: false,
            BeforeRevision: 0,
            AfterRevision: 0,
            BeforePresentationCallbacks: 0,
            AfterPresentationCallbacks: 0,
            BeforePresentationSequence: 0,
            AfterPresentationSequence: 0,
            OverlayPresentations: Array.Empty<OverlayPresentationSample>(),
            PanApplied: false,
            FractionalZoomApplied: false,
            CleanupCompleted: false,
            ExitCode: 1,
            Errors: [$"{nameof(Exception)}: {exception.Message}"]);
    }
}
