using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using MapFrameInvalidatedEventArgs = Mosaica.Control.MapFrameInvalidatedEventArgs;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed partial class AvaloniaOverlayPresentationTests
{
    private static readonly MapOverlayColor Red = new(255, 0, 0, 255);

    [Fact]
    public async Task A8_OperationCapturesRevisionViewportAndExactOverlayReferenceWithoutAvaloniaShapes()
    {
        await using var sink = new SnapshotAdapter();
        await using var model = new MapModel(
            sink,
            new MapCamera(new LngLat(12, 34), 4),
            new MapViewport(90, 70, 2));
        model.ReplaceOverlays([new MapMarker("marker", new LngLat(12, 34), Red)]);
        var snapshot = model.Snapshot;

        using var operation = new OverlayDrawOperation(snapshot);

        Assert.Equal(snapshot.Revision, operation.SnapshotRevision);
        Assert.Same(snapshot.Overlays, operation.CapturedOverlays);
        Assert.Equal(new SizeD(90, 70), operation.ViewportForTesting.Metrics.LogicalSize);
        Assert.Equal(2, operation.ViewportForTesting.Metrics.DeviceScale);
        Assert.DoesNotContain(
            typeof(OverlayDrawOperation).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            field => typeof(global::Avalonia.Controls.Shapes.Shape).IsAssignableFrom(field.FieldType));
        Assert.DoesNotContain(
            typeof(OverlayDrawOperation).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            field => typeof(SKObject).IsAssignableFrom(field.FieldType));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_OverlayOnlyUpdateReplacesPassWithoutFreshTileSubmissionAndRetainsMap()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, Camera(), new MapViewport(80, 80, 1));
            model.SetContent(CreateContent("source"));
            await model.StartAsync();
            await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
            Assert.Null(control.AdapterOverlayOperationForTesting);
            model.AddOverlay(new MapMarker("first", default, Red));
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);

            var retainedMap = EmptyAdapterOperation();
            Assert.True(control.AdmitAdapterFrameForTesting(
                adapter.CreateFrameIdentityForTesting(true, 1, 0, 1),
                retainedMap,
                model.Snapshot.Attribution));
            var first = control.AdapterOverlayOperationForTesting!;
            var generation = adapter.SessionGenerationForTesting;
            var submission = adapter.SessionSubmissionRevisionForTesting;

            model.UpdateOverlay(new MapMarker("first", new LngLat(1, 0), Red));
            await Eventually(() => control.AdapterOverlayOperationForTesting?.SnapshotRevision == model.Snapshot.Revision);

            Assert.NotSame(first, control.AdapterOverlayOperationForTesting);
            Assert.Equal(1, first.DisposeCountForTesting);
            Assert.Same(retainedMap, control.AdapterDrawOperationForTesting);
            Assert.Equal(0, retainedMap.DisposeCountForTesting);
            Assert.Equal(generation, adapter.SessionGenerationForTesting);
            Assert.Equal(submission, adapter.SessionSubmissionRevisionForTesting);

            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_StaleApplyCannotReplaceNewerOverlayAcrossCameraAndViewportChanges()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, Camera(), new MapViewport(80, 80, 1));
            model.SetContent(CreateContent("source"));
            model.AddOverlay(new MapMarker("marker", default, Red));
            await model.StartAsync();
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);
            var old = model.Snapshot;

            model.SetCamera(new MapCamera(new LngLat(1, 0), 3));
            model.SetViewport(new MapViewport(100, 60, 2));
            await Eventually(() => control.AdapterOverlayOperationForTesting?.SnapshotRevision == model.Snapshot.Revision);
            var current = control.AdapterOverlayOperationForTesting!;

            await adapter.ApplyAsync(old, CancellationToken.None);

            Assert.Same(current, control.AdapterOverlayOperationForTesting);
            Assert.Equal(model.Snapshot.Revision, current.SnapshotRevision);
            Assert.Equal(new SizeD(100, 60), current.ViewportForTesting.Metrics.LogicalSize);
            Assert.Equal(2, current.ViewportForTesting.Metrics.DeviceScale);
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_StopBlankDetachRestartAndDisposeRetireAndRestoreExactlyOnce()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, Camera(), new MapViewport(80, 80, 1));
            var content = CreateContent("source");
            model.SetContent(content);
            model.AddOverlay(new MapMarker("marker", default, Red));
            await model.StartAsync();
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);

            var running = control.AdapterOverlayOperationForTesting!;
            await model.StopAsync();
            Assert.Null(control.AdapterOverlayOperationForTesting);
            Assert.Equal(1, running.DisposeCountForTesting);

            await model.StartAsync();
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);
            var restarted = control.AdapterOverlayOperationForTesting!;
            Assert.Same(model.Snapshot.Overlays, restarted.CapturedOverlays);

            model.SetContent(null);
            await Eventually(() => control.AdapterOverlayOperationForTesting is null);
            Assert.Equal(1, restarted.DisposeCountForTesting);

            model.SetContent(content);
            await Eventually(() => control.AdapterOverlayOperationForTesting is not null);
            var restored = control.AdapterOverlayOperationForTesting!;
            adapter.SetAttached(false);
            Assert.Null(control.AdapterOverlayOperationForTesting);
            Assert.Equal(1, restored.DisposeCountForTesting);

            adapter.SetAttached(true);
            Assert.NotNull(control.AdapterOverlayOperationForTesting);
            var attached = control.AdapterOverlayOperationForTesting!;
            await adapter.DisposeAsync();
            Assert.Null(control.AdapterOverlayOperationForTesting);
            Assert.Equal(1, attached.DisposeCountForTesting);
            await adapter.DisposeAsync();
            Assert.Equal(1, attached.DisposeCountForTesting);
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_RendersRetainedMapThenOverlayThenAttributionWithDeviceScaleExactlyOnce()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            var stages = new List<string>();
            var renderStages = new List<string>();
            var matrices = new List<SKMatrix>();
            var drawMatrices = new List<SKMatrix>();
            var draws = new List<(string Stage, SKColor Color, SKRect Bounds)>();
            var renderObservation = new TaskCompletionSource<OverlayRenderObservation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var submissionObservation = new TaskCompletionSource<SubmissionObservation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var renderObservationCompleted = 0;
            var submissionObservationCompleted = 0;
            var previousStage = MapControl.AttributionRenderStageObserverForTesting;
            var previousOverlayHooks = SkiaOverlayRenderer.HooksForTesting;
            var previousAfterMap = PresentationRenderer.AfterMapForTesting;
            window.Show();
            window.SetRenderScaling(2);
            Layout(window, 80, 80);
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, Camera(), new MapViewport(80, 80, 2));
            try
            {
                model.SetContent(CreateContent("source", new AttributionEntry("provider", "credit", [])));
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                await Eventually(() =>
                {
                    using var captured = Capture(window);
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && !control.SeparatedFramePendingForTesting
                        && identity.SessionGeneration == adapter.SessionForTesting.Generation
                        && identity.SubmissionRevision == adapter.SessionForTesting.SubmissionRevision
                        && identity.InvalidationSequence == adapter.SessionForTesting.InvalidationSequence;
                });
                var settledSequence = adapter.SessionForTesting.InvalidationSequence;
                Assert.Null(control.AdapterOverlayOperationForTesting);
                var retainedMap = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                Assert.Same(retainedMap, control.AdapterDrawOperationForTesting);

                ulong? targetRevision = null;
                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    if (targetRevision is not { } revision
                        || control.AdapterOverlayOperationForTesting?.SnapshotRevision != revision)
                    {
                        return;
                    }

                    stages.Add(stage);
                    if (stage == "attribution"
                        && Interlocked.CompareExchange(ref submissionObservationCompleted, 1, 0) == 0)
                    {
                        submissionObservation.TrySetResult(new SubmissionObservation(
                            Array.AsReadOnly(stages.ToArray())));
                    }
                };
                Action<string, SKPath, SKPaint> observeDraw = (stage, path, paint) =>
                {
                    var draw = (stage, paint.Color, path.Bounds);
                    draws.Add(draw);
                    if (stage == "MarkerFill"
                        && paint.Color == new SKColor(255, 0, 0, 255)
                        && path.Bounds == new SKRect(30, 30, 50, 50)
                        && Interlocked.CompareExchange(ref renderObservationCompleted, 1, 0) == 0)
                    {
                        renderObservation.TrySetResult(new OverlayRenderObservation(
                            Array.AsReadOnly(matrices.ToArray()),
                            Array.AsReadOnly(drawMatrices.ToArray()),
                            Array.AsReadOnly(draws.ToArray())));
                    }
                };

                Assert.Equal(settledSequence, adapter.SessionForTesting.InvalidationSequence);
                targetRevision = model.ReplaceOverlays([
                    new MapMarker("extreme", new LngLat(1e100, 0), Red, 20),
                    new MapMarker("normal", default, Red, 20),
                ]);
                Assert.Equal(model.Snapshot.Revision, targetRevision.Value);
                await Eventually(() => control.AdapterOverlayOperationForTesting?.SnapshotRevision == targetRevision);
                Assert.Same(retainedMap, control.AdapterDrawOperationForTesting);
                Assert.Equal("normal", model.Snapshot.HitTest(new ScreenPoint(40, 40))?.Id);
                using var frame = Capture(window);
                await Eventually(() =>
                {
                    using var captured = Capture(window);
                    return control.CompositionPacketForTesting?.Overlay?.Revision == targetRevision;
                });
                // UI attribution has its own pass. Map and overlay are verified
                // together through a real control packet on a native DPI canvas.
                using var surface = SKSurface.Create(new SKImageInfo(160, 160))!;
                surface.Canvas.Scale(2);
                PresentationRenderer.AfterMapForTesting = () =>
                {
                    renderStages.Add("map-labels");
                    matrices.Add(surface.Canvas.TotalMatrix);
                };
                SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
                {
                    BeforeDraw = (stage, path, paint) =>
                    {
                        renderStages.Add("overlay");
                        drawMatrices.Add(surface.Canvas.TotalMatrix);
                        observeDraw(stage, path, paint);
                    },
                };
                var packet = control.CompositionPacketForTesting!;
                var handler = new PresentationHandler(_ => { });
                handler.Apply(new PresentationMessage(packet.Stamp, packet));
                Assert.True(handler.Render(surface.Canvas));
                var rendered = await renderObservation.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var submitted = await submissionObservation.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Contains("attribution", submitted.Stages);
                AssertOrdered(renderStages, "map-labels", "overlay");
                Assert.NotEmpty(rendered.Matrices);
                Assert.Contains(rendered.Draws, draw => draw.Stage == "MarkerFill"
                    && draw.Color == new SKColor(255, 0, 0, 255)
                    && draw.Bounds == new SKRect(30, 30, 50, 50));
                Assert.All(rendered.Matrices, matrix =>
                {
                    Assert.Equal(2, matrix.ScaleX, precision: 5);
                    Assert.Equal(2, matrix.ScaleY, precision: 5);
                });
                Assert.NotEmpty(rendered.DrawMatrices);
                Assert.All(rendered.DrawMatrices, matrix =>
                {
                    Assert.Equal(2, matrix.ScaleX, precision: 5);
                    Assert.Equal(2, matrix.ScaleY, precision: 5);
                });
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = previousStage;
                SkiaOverlayRenderer.HooksForTesting = previousOverlayHooks;
                PresentationRenderer.AfterMapForTesting = previousAfterMap;
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    private static MapCamera Camera() => new(default, 2);

    private static MapContent CreateContent(string id, AttributionEntry? entry = null)
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(
                $"{{\"version\":8,\"sources\":{{\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}}," +
                $"\"layers\":[{{\"id\":\"l\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}]}}"),
            new StyleBaseLocation("base"));
        var declarations = entry is null
            ? Inputs()
            : new[] { new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
                AttributionDeclaration.Declared([entry])) };
        var binding = MapSourceBinding.CreateCaller(
            new Source(id), context.Style, id, "content-" + id,
            AttributionResourceOriginKind.Caller, declarations);
        return new MapContent(
            [binding],
            MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()),
            [],
            AttributionPolicy.RequireResolved);
    }

    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];

    private static FrameDrawOperation EmptyAdapterOperation() => new(
        new ViewportSnapshot(
            new CameraState(new WorldXY(0.5, 0.5), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(80, 80), 1)),
        Array.Empty<FrameDrawItem>(),
        Array.Empty<PreparedTileLease<SkiaPreparedTile>>());

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static void AssertOrdered(IReadOnlyList<string> values, params string[] expected)
    {
        var position = -1;
        foreach (var value in expected)
        {
            var next = values.Select((item, index) => (item, index))
                .First(pair => pair.index > position && pair.item == value).index;
            position = next;
        }
    }

    private sealed record OverlayRenderObservation(
        IReadOnlyList<SKMatrix> Matrices,
        IReadOnlyList<SKMatrix> DrawMatrices,
        IReadOnlyList<(string Stage, SKColor Color, SKRect Bounds)> Draws);

    private sealed record SubmissionObservation(IReadOnlyList<string> Stages);

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static Bitmap Capture(TopLevel topLevel)
    {
        var frame = HeadlessWindowExtensions.CaptureRenderedFrame(topLevel);
        Assert.NotNull(frame);
        return frame!;
    }

    private sealed class Source(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound));
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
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
