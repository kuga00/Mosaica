using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Demo.Avalonia;
using Mosaica.Style;
using Mosaica.Rendering;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(Mosaica.Demo.Avalonia.Tests.SampleLifecycleTests.TestApplication))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleLifecycleTests
{
    [Fact]
    public Task HeadlessWindowAttachesTheSampleMapControl() => RunOnUiThread(async () =>
    {
        var map = new Mosaica.UI.Avalonia.MapControl();
        var window = new Window { Width = 64, Height = 48, Content = map };
        try
        {
            window.Show();
            window.Measure(new Size(64, 48));
            window.Arrange(new Rect(0, 0, 64, 48));
            Assert.True(map.Bounds.Width > 0);
            map.Center = new LngLat(135, 35);
            map.Zoom = 4;
            Assert.Equal(4, map.Zoom);
        }
        finally
        {
            window.Close();
            await map.DisposeAsync();
        }
    });

    [Fact]
    public Task OverzoomCommitUsesCameraZoomAndNativeTileRange() => RunOnUiThread(async () =>
    {
        var source = new RecordingMvtTileSource(maxZoom: 14);
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://example.test/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
            new StyleBaseLocation("file:///sample.json"));
        var binding = new StyleRuntimeBinding(context, new RecordingAssetResolver());
        var resources = new RecordingComposedResources(source, binding);
        var backend = new RecordingCompositionBackend(resources: resources);
        var pendingPosts = new List<Action>();
        var window = new MainWindow(
            new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 16),
            usageError: null,
            compositionBackend: backend,
            dispatcherPost: pendingPosts.Add);

        try
        {
            window.Show();
            Layout(window, 256, 192);
            var startup = window.StartupTaskForTesting;
            Assert.NotNull(startup);
            await startup!.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(16, window.MapForTesting.Zoom);
            Assert.Equal(16, ReadViewportZoom(window.MapForTesting));
            Assert.Equal(16, resources.LastCommittedZoomForTesting);

            for (var attempt = 0; attempt < 100 && source.FetchCountForTesting == 0; attempt++)
            {
                await Task.Delay(20);
            }

            Assert.True(source.FetchCountForTesting > 0, "the recording source must receive coverage fetches");
            Assert.All(source.FetchesForTesting, tile => Assert.Equal(14, tile.Z));
            Assert.DoesNotContain(source.FetchesForTesting, static tile => tile.Z > 14);
            Assert.Equal(16, window.MapForTesting.Zoom);
            Assert.Equal(16, ReadViewportZoom(window.MapForTesting));

            DrainPendingPosts(pendingPosts);
            Assert.Contains("z=16.00", window.StatusTextForTesting, StringComparison.Ordinal);
        }
        finally
        {
            await CloseSampleWindow(window);
        }
    });

    [Fact]
    public Task InitialPendingFrameRendersNeutralBackgroundAndLoadingStatus() => RunOnUiThread(async () =>
    {
        var backend = new RecordingCompositionBackend(blockCompose: true);
        var window = CreateSampleWindow(backend);
        try
        {
            window.Show();
            Layout(window, 320, 240);
            await backend.ComposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Contains("Loading", window.StatusTextForTesting, StringComparison.Ordinal);
            using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
            Assert.NotNull(frame);
            using var stream = new MemoryStream();
            frame!.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            using var bitmap = SKBitmap.Decode(stream)
                ?? throw new InvalidDataException("Headless Avalonia frame did not decode as PNG.");
            var pixel = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 3);
            Assert.InRange(pixel.Red, (byte)210, (byte)222);
            Assert.InRange(pixel.Green, (byte)216, (byte)228);
            Assert.InRange(pixel.Blue, (byte)224, (byte)236);
            Assert.Equal(byte.MaxValue, pixel.Alpha);
        }
        finally
        {
            backend.ReleaseCompose();
            if (window.StartupTaskForTesting is { } startup)
            {
                await startup.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await CloseSampleWindow(window);
        }
    });

    [Fact]
    public async Task StyleReadAcceptsExactLimitAndRejectsOneByteOver()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mosaica-style-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var exact = Path.Combine(directory, "exact.json");
        var over = Path.Combine(directory, "over.json");
        try
        {
            await File.WriteAllBytesAsync(exact, new byte[SampleMapResources.MaxStyleBytes]);
            await File.WriteAllBytesAsync(over, new byte[SampleMapResources.MaxStyleBytes + 1]);
            Assert.Equal(
                SampleMapResources.MaxStyleBytes,
                (await SampleMapResources.ReadStyleAsync(exact, CancellationToken.None)).Length);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await SampleMapResources.ReadStyleAsync(over, CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public async Task BoundedReaderConsumesGrowingStreamsAndNeverReadsPastMaxPlusOne()
    {
        var payload = new byte[SampleMapResources.MaxStyleBytes];
        var stream = new ChunkedNonSeekableStream(payload, chunkSize: 257);
        var result = await SampleMapResources.ReadBoundedStreamAsync(
            stream,
            CancellationToken.None);

        Assert.Equal(payload.Length, result.Length);
        Assert.Equal(payload.Length, stream.TotalBytesRead);

        var over = new ChunkedNonSeekableStream(
            new byte[SampleMapResources.MaxStyleBytes + 1],
            chunkSize: 257);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await SampleMapResources.ReadBoundedStreamAsync(over, CancellationToken.None));
        Assert.InRange(
            over.TotalBytesRead,
            1,
            SampleMapResources.MaxStyleBytes + 1);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await SampleMapResources.ReadBoundedStreamAsync(
                new ChunkedNonSeekableStream(new byte[32], 4),
                cancelled.Token));
    }

    [Fact]
    public async Task CompositionOwnerDisposesControlBeforeResourcesOnEveryCommitFailure()
    {
        var owner = new SampleCompositionOwner();
        var events = new List<string>();
        var target = new RecordingCommitTarget(events)
        {
            ThrowOn = "source",
        };
        var resources = new RecordingDisposable(events, "resources");
        owner.Attach(resources, target);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await owner.CommitAsync(() =>
            {
                target.SetCenter(new Mosaica.Core.LngLat(1, 2));
                target.SetZoom(3);
                target.SetSource(null);
                return Task.CompletedTask;
            }));

        Assert.Equal(new[] { "center", "zoom", "source", "control-dispose", "resources" }, events);
        Assert.Equal(1, target.DisposeCount);
        Assert.Equal(1, resources.DisposeCount);
        Assert.True(owner.CommitStarted);

        // Repeated disposal is a no-op and cannot run a second cleanup pass.
        await owner.DisposeAsync();
        Assert.Equal(1, target.DisposeCount);
        Assert.Equal(1, resources.DisposeCount);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("zoom")]
    [InlineData("source")]
    [InlineData("binding")]
    [InlineData("diagnostics")]
    public async Task CompositionOwnerClosesAfterEverySetterStage(string failingStage)
    {
        var events = new List<string>();
        var target = new RecordingCommitTarget(events) { ThrowOn = failingStage };
        var resources = new RecordingDisposable(events, "resources");
        var owner = new SampleCompositionOwner();
        owner.Attach(resources, target);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await owner.CommitAsync(() =>
            {
                target.SetCenter(new Mosaica.Core.LngLat(1, 2));
                target.SetZoom(3);
                target.SetSource(null);
                target.SetRuntimeBinding(null);
                target.SetTileVisibilityDiagnosticsEnabled(true);
                return Task.CompletedTask;
            }));

        Assert.Equal("control-dispose", events[^2]);
        Assert.Equal("resources", events[^1]);
        Assert.Equal(1, target.DisposeCount);
        Assert.Equal(1, resources.DisposeCount);
    }

    [Fact]
    public async Task CompositionOwnerContinuesCleanupWhenBothOwnersThrow()
    {
        var events = new List<string>();
        var target = new RecordingCommitTarget(events) { ThrowOnDispose = true };
        var resources = new RecordingDisposable(events, "resources") { ThrowOnDispose = true };
        var owner = new SampleCompositionOwner();
        owner.Attach(resources, target);
        await owner.CommitAsync(() => Task.CompletedTask);

        await owner.DisposeAsync();
        Assert.Equal(new[] { "control-dispose", "resources" }, events);
        Assert.NotNull(owner.FirstCleanupFault);
    }

    [Fact]
    public void AssetReferencesAcceptHttpAndRejectRelativeFiles()
    {
        SampleMapResources.ValidateAssetReferenceForTesting(null);
        SampleMapResources.ValidateAssetReferenceForTesting("https://example.test/{fontstack}/{range}.pbf");
        Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.ValidateAssetReferenceForTesting("sprites/sprite.json"));
        Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.ValidateAssetReferenceForTesting("file:///tmp/sprite.json"));
    }

    [Fact]
    public void StyleValidationRejectsMissingAndForeignRenderableSources()
    {
        var valid = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://tiles.test/{z}/{x}/{y}.pbf\"}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
            new StyleBaseLocation("file:///style.json"));
        SampleMapResources.ValidateStyleForTesting(valid, "source");

        var foreign = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://tiles.test/source\"},\"other\":{\"type\":\"vector\",\"url\":\"https://tiles.test/other\"}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"other\",\"source-layer\":\"water\"}]}"u8,
            new StyleBaseLocation("file:///style.json"));
        Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.ValidateStyleForTesting(foreign, "source"));

        var sourceOnly = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://tiles.test/source\"}},\"layers\":[{\"id\":\"background\",\"type\":\"background\"},{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
            new StyleBaseLocation("file:///style.json"));
        SampleMapResources.ValidateStyleForTesting(sourceOnly, "source");

        var backgroundOnly = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://tiles.test/source\"}},\"layers\":[{\"id\":\"background\",\"type\":\"background\"}]}"u8,
            new StyleBaseLocation("file:///style.json"));
        Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.ValidateStyleForTesting(backgroundOnly, "source"));
    }

    [Fact]
    public Task CommitValidatesAllInputsBeforeChangingTheMap() => RunOnUiThread(async () =>
    {
        var options = new SampleOptions("style", "tiles", "source", 1, 0, double.NaN);
        var map = new Mosaica.UI.Avalonia.MapControl();
        var before = map.Center;
        Assert.Throws<ArgumentException>(() =>
            SampleMapResources.CommitCore(
                new MapControlCommitTarget(map, static _ => { }),
                options,
                new SampleAttributionSnapshot([], []),
                null,
                null));
        Assert.Equal(before, map.Center);
        await map.DisposeAsync();
    });

    [Fact]
    public void SampleProjectDoesNotDirectlyReferenceForbiddenRenderingHosts()
    {
        var projectPath = LocateRepositoryFile("samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj");
        var text = File.ReadAllText(projectPath);
        Assert.DoesNotContain("Mosaica.Hosting.Skia", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Rendering.Skia", text, StringComparison.Ordinal);
    }

    [Fact]
    public Task StartupCompositionIsQueuedOffTheUiDispatcher() => RunOnUiThread(async () =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var observed = new TaskCompletionSource<(int ThreadId, bool DispatcherAccess)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var value = await SampleCompositionWorker.RunAsync(
            async () =>
            {
                observed.TrySetResult((
                    Environment.CurrentManagedThreadId,
                    global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()));
                await Task.Yield();
                return 42;
            },
            CancellationToken.None);

        Assert.Equal(42, value);
        var worker = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotEqual(uiThread, worker.ThreadId);
        Assert.False(worker.DispatcherAccess);
    });

    [Fact]
    public Task MainWindowStartupKeepsAllCompositionStagesOffUiAndDispatcherResponsive() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend(blockCompose: true);
            var window = CreateSampleWindow(backend);
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await backend.ComposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

                var dispatcherProbe = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                global::Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => dispatcherProbe.TrySetResult(true));
                Assert.True(
                    await dispatcherProbe.Task.WaitAsync(TimeSpan.FromSeconds(2)),
                    "the displayed window dispatcher must remain responsive while composition is blocked");

                backend.ReleaseCompose();
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.NotEqual(Environment.CurrentManagedThreadId, backend.ComposeThreadId);
                Assert.False(backend.ComposeDispatcherAccess);
                Assert.Equal(new[] { "reader", "compiler", "opener" }, backend.Stages);
                Assert.Equal(1, backend.Resources.CommitCount);
                Assert.Equal("Ready", window.StatusTextForTesting);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task MainWindowCloseSuppressesLateReadyAndDisposesLateResourceOnce() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend(blockCompose: true);
            var window = CreateSampleWindow(backend);
            var disposeCalls = 0;
            var order = new List<string>();
            backend.Resources.OnDispose = () => order.Add("resources");
            var previousDisposeObserver = SetDisposeObserver(
                () =>
                {
                disposeCalls++;
                order.Add("control");
                return Task.CompletedTask;
                });
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await backend.ComposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

                window.Close();
                window.Close();
                backend.ReleaseCompose();
                await window.CloseTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Equal(0, backend.Resources.CommitCount);
                Assert.Equal(1, backend.Resources.DisposeCount);
                Assert.Equal(1, disposeCalls);
                Assert.Equal(new[] { "control", "resources" }, order);
                Assert.Equal(1, window.CloseStartCountForTesting);
                backend.Resources.DiagnosticSink.Report(RuntimeDiagnosticEventFactory.Create(
                    new StyleDiagnostic(
                        StyleErrorCode.Unsupported,
                        "glyphs",
                        "late-after-close",
                        RecoveryScope.Feature,
                        DiagnosticDisposition.SkipLabel)));
                Assert.Equal(0, backend.Resources.DiagnosticSink.PostCountForTesting);
                Assert.False(window.CompositionCoordinatorForTesting?.IsReady ?? false);
            }
            finally
            {
                SetDisposeObserver(previousDisposeObserver);
            }
        });

    [Theory]
    [InlineData("reader")]
    [InlineData("compiler")]
    [InlineData("opener")]
    public Task MainWindowStartupFailuresAreReportedBeforeCommit(string failingStage) =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend(failingStage: failingStage);
            var window = CreateSampleWindow(backend);
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Contains("LoadFailed", window.StatusTextForTesting, StringComparison.Ordinal);
                Assert.Equal(0, backend.Resources.CommitCount);
                var expectedStages = new[] { "reader", "compiler", "opener" };
                var expectedCount = Array.IndexOf(expectedStages, failingStage) + 1;
                Assert.Equal(expectedStages[..expectedCount], backend.Stages);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Theory]
    [InlineData("style")]
    [InlineData("pmtiles")]
    public Task ProductionMainWindowFailureCleansPartialOwners(string failureKind) =>
        RunOnUiThread(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "mosaica-startup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var stylePath = Path.Combine(directory, "style.json");
            var pmTilesPath = Path.Combine(directory, "map.pmtiles");
            var attributionPath = Path.Combine(directory, "attribution.json");
            var before = SampleMapResources.CleanupCountsForTesting;
            try
            {
                if (failureKind == "style")
                {
                    await File.WriteAllTextAsync(stylePath, "{");
                    await File.WriteAllBytesAsync(pmTilesPath, [0]);
                }
                else
                {
                    await File.WriteAllTextAsync(
                        stylePath,
                        "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://tiles.test/{z}/{x}/{y}.pbf\"}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}" );
                    await File.WriteAllBytesAsync(pmTilesPath, [0]);
                }

                await File.WriteAllTextAsync(
                    attributionPath,
                    MinimalAttributionManifest(stylePath, pmTilesPath, "source"));

                var window = new MainWindow(
                    new SampleOptions(stylePath, pmTilesPath, "source", 0, 0, 1,
                        AttributionManifestPath: attributionPath),
                    usageError: null);
                try
                {
                    window.Show();
                    Layout(window, 320, 240);
                    await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Contains("LoadFailed", window.StatusTextForTesting, StringComparison.Ordinal);
                }
                finally
                {
                    await CloseSampleWindow(window);
                }

                var after = SampleMapResources.CleanupCountsForTesting;
                if (failureKind == "style")
                {
                    Assert.Equal(before, after);
                }
                else
                {
                    Assert.Equal(before.Source, after.Source);
                    Assert.Equal(before.Reader + 1, after.Reader);
                    Assert.Equal(before.Client, after.Client);
                    Assert.Equal(0, SampleMapResources.ActiveOwnerCountForTesting);
                }
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); }
                catch { }
            }
        });

    [Fact]
    public Task MainWindowTreeSupportsDragWheelRenderAndCollectorPostCoalescing() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            var pendingPosts = new List<Action>();
            var postThreads = new List<int>();
            var window = CreateSampleWindow(
                backend,
                action =>
                {
                    postThreads.Add(Environment.CurrentManagedThreadId);
                    pendingPosts.Add(action);
                });
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                DrainPendingPosts(pendingPosts);
                postThreads.Clear();
                var map = window.MapForTesting;
                var beforeCenter = map.Center;
                var beforeZoom = map.Zoom;
                var beforeRenders = GetRenderPassCountForTesting(map);

                window.MouseDown(new Point(120, 120), global::Avalonia.Input.MouseButton.Left);
                window.MouseMove(new Point(160, 145));
                window.MouseUp(new Point(160, 145), global::Avalonia.Input.MouseButton.Left);
                Assert.NotEqual(beforeCenter, map.Center);

                window.MouseWheel(new Point(160, 145), new Vector(0, 1));
                Assert.True(map.Zoom > beforeZoom);
                using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                Assert.NotNull(frame);
                Assert.True(GetRenderPassCountForTesting(map) > beforeRenders);

                DrainPendingPosts(pendingPosts);
                Assert.Contains("camera=", window.StatusTextForTesting, StringComparison.Ordinal);
                postThreads.Clear();

                var collector = new RuntimeDiagnosticCollector(
                    backend.Resources.Style,
                    backend.Resources.DiagnosticSink);
                var diagnostic = new StyleDiagnostic(
                    StyleErrorCode.InvalidValue,
                    "glyphs",
                    "worker aggregate",
                    RecoveryScope.Feature,
                    DiagnosticDisposition.SkipLabel);
                await Task.Run(() =>
                {
                    RecordOccurrenceForTesting(collector, diagnostic);
                    RecordOccurrenceForTesting(collector, diagnostic);
                    RecordOccurrenceForTesting(
                        collector,
                        new StyleDiagnostic(
                            StyleErrorCode.Unsupported,
                            "layout.icon-image",
                            "worker second aggregate",
                            RecoveryScope.Feature,
                            DiagnosticDisposition.SkipLabel));
                });

                Assert.Equal(1, backend.Resources.DiagnosticSink.PostCountForTesting);
                Assert.All(postThreads, threadId => Assert.NotEqual(Environment.CurrentManagedThreadId, threadId));
                DrainPendingPosts(pendingPosts);
                Assert.Contains("Glyph/InvalidValue/1", window.StatusTextForTesting, StringComparison.Ordinal);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task MainWindowCloseContinuesAfterTargetAndResourceCleanupFaults() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            backend.Resources.ThrowOnDispose = true;
            var window = CreateSampleWindow(backend);
            var order = new List<string>();
            backend.Resources.OnDispose = () => order.Add("resources");
            var previousDisposeObserver = SetDisposeObserver(
                ()
                =>
                {
                    order.Add("control");
                    return Task.FromException(new InvalidOperationException("control cleanup failed"));
                });
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                window.Close();
                await window.CloseTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Equal(1, backend.Resources.DisposeCount);
                Assert.Equal(new[] { "control", "resources" }, order);
                Assert.NotNull(window.CloseTaskForTesting);
            }
            finally
            {
                SetDisposeObserver(previousDisposeObserver);
            }
        });

    [Fact]
    public Task MainWindowRetiresCommittedDiagnosticsBeforeLateWorkerReport() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            var window = CreateSampleWindow(backend);
            try
            {
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                var before = backend.Resources.DiagnosticSink.PostCountForTesting;

                await CloseSampleWindow(window);

                backend.Resources.DiagnosticSink.Report(RuntimeDiagnosticEventFactory.Create(
                    new StyleDiagnostic(
                        StyleErrorCode.Unsupported,
                        "glyphs",
                        "late-after-committed-close",
                        RecoveryScope.Feature,
                        DiagnosticDisposition.SkipLabel)));
                Assert.Equal(before, backend.Resources.DiagnosticSink.PostCountForTesting);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public async Task StartupAndShutdownKeepTheDeclaredLifetimeBoundaries()
    {
        var events = new List<string>();
        var owner = new SampleCompositionOwner();
        var target = new RecordingCommitTarget(events);
        var resources = new RecordingDisposable(events, "resources");
        owner.Attach(resources, target);
        await owner.CommitAsync(() =>
        {
            target.SetCenter(new Mosaica.Core.LngLat(1, 1));
            target.SetZoom(2);
            return Task.CompletedTask;
        });
        await owner.DisposeAsync();

        Assert.Equal(new[] { "center", "zoom", "control-dispose", "resources" }, events);
        Assert.Equal(1, target.DisposeCount);
        Assert.Equal(1, resources.DisposeCount);
    }

    [Fact]
    public void SampleDoesNotRecreateRenderingLoopsOrPerTileVisuals()
    {
        var directory = LocateRepositoryDirectory("samples/Mosaica.Demo.Avalonia");
        foreach (var path in Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(path), "SampleAttributionPresenter.cs", StringComparison.Ordinal))
            {
                continue;
            }
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("Canvas.Children", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Children", text, StringComparison.Ordinal);
            Assert.DoesNotContain("pendingMapResult", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SkiaSharp", text, StringComparison.Ordinal);
            Assert.DoesNotContain("FetchAsync(tile", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DiagnosticSinkAggregatesDeterministicallyAndRetiresLateEvents()
    {
        var sink = new SampleDiagnosticSink();
        var posts = 0;
        sink.SetPost(() => Interlocked.Increment(ref posts));

        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                "glyphs",
                "invalid",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);
        // A burst is one UI post; the summary still records both distinct
        // aggregate notifications before the posted turn is consumed.
        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                "layout.icon-image",
                "invalid",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);

        Assert.Equal(1, posts);
        sink.MarkPostDelivered();
        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                "layout.text-field",
                "different",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);
        Assert.Equal(2, posts);
        var summary = sink.FormatSummary();
        Assert.Contains("Glyph/InvalidValue/1", summary, StringComparison.Ordinal);
        Assert.Contains("IconSprite/InvalidValue/1", summary, StringComparison.Ordinal);

        sink.Retire();
        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                "glyphs",
                "late",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);
        Assert.Equal(2, posts);
        Assert.Contains("Unsupported", sink.FormatSummary(), StringComparison.Ordinal);

        // The queued callback is stale after retirement even if it is invoked
        // later by the dispatcher.
        sink.MarkPostDelivered();
        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                "glyphs",
                "late",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);
        Assert.Equal(2, posts);
        Assert.DoesNotContain("/late/", sink.FormatSummary(), StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticSinkAbsorbsCallbackFaultsAndReentrantRetirement()
    {
        var sink = new SampleDiagnosticSink();
        var posts = 0;
        sink.SetPost(() =>
        {
            posts++;
            sink.Retire();
            throw new InvalidOperationException("post failed");
        });

        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                "glyphs",
                "reentrant",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);

        Assert.Equal(1, posts);
        Assert.NotNull(sink.FirstFault);
        Assert.Contains("post failed", sink.FirstFault!.Message, StringComparison.Ordinal);
        sink.Report(new RuntimeDiagnosticEventForTests(
            new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                "glyphs",
                "late",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel)).Value);
        Assert.DoesNotContain("Unsupported", sink.FormatSummary(), StringComparison.Ordinal);
    }

    private static MainWindow CreateSampleWindow(
        RecordingCompositionBackend backend,
        Action<Action>? dispatcherPost = null) =>
        new(
            new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 2),
            usageError: null,
            compositionBackend: backend,
            dispatcherPost: dispatcherPost);

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static async Task CloseSampleWindow(MainWindow window)
    {
        if (window.CloseTaskForTesting is null)
        {
            window.Close();
        }

        if (window.CloseTaskForTesting is { } closeTask)
        {
            await closeTask.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
    }

    private static void DrainPendingPosts(List<Action> pendingPosts)
    {
        while (pendingPosts.Count > 0)
        {
            var posts = pendingPosts.ToArray();
            pendingPosts.Clear();
            foreach (var post in posts)
            {
                post();
            }
        }
    }

    private static Func<Task>? SetDisposeObserver(Func<Task>? observer)
    {
        var property = typeof(Mosaica.UI.Avalonia.MapControl).GetProperty(
            "DisposeControllerForTesting",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingMemberException("MapControl.DisposeControllerForTesting");
        var previous = (Func<Task>?)property.GetValue(null);
        property.SetValue(null, observer);
        return previous;
    }

    private static int GetRenderPassCountForTesting(Mosaica.UI.Avalonia.MapControl map)
    {
        var property = typeof(Mosaica.UI.Avalonia.MapControl).GetProperty(
            "RenderPassCountForTesting",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingMemberException("MapControl.RenderPassCountForTesting");
        return (int)property.GetValue(map)!;
    }

    private static double ReadViewportZoom(Mosaica.UI.Avalonia.MapControl map)
    {
        var property = typeof(Mosaica.UI.Avalonia.MapControl).GetProperty(
            "Viewport",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingMemberException("MapControl.Viewport");
        var viewport = (ViewportSnapshot)property.GetValue(map)!;
        return viewport.Camera.Zoom;
    }

    private static void RecordOccurrenceForTesting(
        RuntimeDiagnosticCollector collector,
        StyleDiagnostic diagnostic)
    {
        var method = typeof(RuntimeDiagnosticCollector).GetMethod(
            "RecordOccurrence",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            [typeof(StyleDiagnostic), typeof(RuntimeAssetRequestIdentity)],
            modifiers: null)
            ?? throw new MissingMethodException("RuntimeDiagnosticCollector.RecordOccurrence");
        method.Invoke(collector, [diagnostic, null]);
    }

    private sealed class RecordingCompositionBackend : ISampleCompositionBackend
    {
        private readonly bool _blockCompose;
        private readonly string? _failingStage;
        private readonly TaskCompletionSource<object?> _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal RecordingCompositionBackend(
            bool blockCompose = false,
            string? failingStage = null,
            RecordingComposedResources? resources = null)
        {
            _blockCompose = blockCompose;
            _failingStage = failingStage;
            Resources = resources ?? new RecordingComposedResources();
        }

        internal TaskCompletionSource<object?> ComposeStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        internal RecordingComposedResources Resources { get; }
        internal List<string> Stages { get; } = [];
        internal int ComposeThreadId { get; private set; }
        internal bool ComposeDispatcherAccess { get; private set; }

        internal void ReleaseCompose() => _release.TrySetResult(null);

        public Task<T> RunWorkerAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken) =>
            // Deliberately do not pass the token: the test needs a late
            // completion after MainWindow has entered close.
            Task.Run(operation);

        public async Task<ISampleComposedResources> ComposeAsync(
            SampleOptions options,
            CancellationToken cancellationToken)
        {
            ComposeThreadId = Environment.CurrentManagedThreadId;
            ComposeDispatcherAccess =
                global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
            foreach (var stage in new[] { "reader", "compiler", "opener" })
            {
                Stages.Add(stage);
                if (stage == "reader")
                {
                    ComposeStarted.TrySetResult(null);
                    if (_blockCompose)
                    {
                        await _release.Task.ConfigureAwait(false);
                    }
                }

                if (string.Equals(stage, _failingStage, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(stage + " failed");
                }
            }

            return Resources;
        }
    }

    private sealed class RecordingComposedResources : ISampleComposedResources
    {
        internal RecordingComposedResources(
            IMvtTileSource? source = null,
            StyleRuntimeBinding? runtimeBinding = null)
        {
            Style = StyleDocumentContext.Load(
                "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
                new StyleBaseLocation("file:///sample.json")).Style;
            Source = source;
            RuntimeBinding = runtimeBinding;
            if (runtimeBinding is not null)
            {
                Style = runtimeBinding.Context.Style;
            }
        }

        internal CompiledStyle Style { get; }
        internal IMvtTileSource? Source { get; }
        internal StyleRuntimeBinding? RuntimeBinding { get; }
        internal double LastCommittedZoomForTesting { get; private set; }
        internal int CommitCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal Action? OnDispose { get; set; }
        internal bool ThrowOnDispose { get; set; }

        public SampleDiagnosticSink DiagnosticSink { get; } = new();
        public SampleAttributionSnapshot Attribution { get; } = new([], []);

        public void Commit(ISampleMapCommitTarget target, SampleOptions options)
        {
            CommitCount++;
            LastCommittedZoomForTesting = options.Zoom;
            SampleMapResources.CommitCore(target, options, Attribution, Source, RuntimeBinding);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            OnDispose?.Invoke();
            DiagnosticSink.Retire();
            if (ThrowOnDispose)
            {
                throw new InvalidOperationException("resource cleanup failed");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingMvtTileSource : IMvtTileSource
    {
        private readonly object _gate = new();
        private readonly List<TileId> _fetches = new();

        internal RecordingMvtTileSource(int maxZoom)
        {
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                new TilePyramidSpec(0, maxZoom, wrapX: false));
        }

        internal MvtTileSourceDescriptor Descriptor { get; }

        MvtTileSourceDescriptor IMvtTileSource.Descriptor => Descriptor;

        internal int FetchCountForTesting
        {
            get
            {
                lock (_gate) return _fetches.Count;
            }
        }

        internal IReadOnlyList<TileId> FetchesForTesting
        {
            get
            {
                lock (_gate) return _fetches.ToArray();
            }
        }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) _fetches.Add(tile);
            return new ValueTask<MvtFetchResult>(
                MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
        }
    }

    private sealed class RecordingAssetResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());
    }

    // RuntimeDiagnosticEvent has an internal constructor by design; this
    // helper keeps the sample test focused on the public sink behavior while
    // remaining inside the sample's friend boundary.
    private sealed class RuntimeDiagnosticEventForTests
    {
        internal RuntimeDiagnosticEventForTests(StyleDiagnostic diagnostic) => Value =
            RuntimeDiagnosticEventFactory.Create(diagnostic);

        internal RuntimeDiagnosticEvent Value { get; }
    }

    private static class RuntimeDiagnosticEventFactory
    {
        internal static RuntimeDiagnosticEvent Create(StyleDiagnostic diagnostic) =>
            (RuntimeDiagnosticEvent)typeof(RuntimeDiagnosticEvent)
                .GetConstructor(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    binder: null,
                    [typeof(StyleDiagnostic), typeof(RuntimeAssetRequestIdentity)],
                    modifiers: null)!
                .Invoke([diagnostic, null]);
    }

    private sealed class ChunkedNonSeekableStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _position;

        internal ChunkedNonSeekableStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = chunkSize;
        }

        internal long TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position == _data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var count = Math.Min(Math.Min(buffer.Length, _chunkSize), _data.Length - _position);
            _data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            TotalBytesRead += count;
            return ValueTask.FromResult(count);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingDisposable : IAsyncDisposable
    {
        private readonly IList<string> _events;
        private readonly string _name;

        internal RecordingDisposable(IList<string> events, string name)
        {
            _events = events;
            _name = name;
        }

        internal int DisposeCount { get; private set; }
        internal bool ThrowOnDispose { get; init; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            _events.Add(_name);
            if (ThrowOnDispose)
            {
                throw new InvalidOperationException(_name + " cleanup failed");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCommitTarget : ISampleMapCommitTarget
    {
        private readonly IList<string> _events;

        internal RecordingCommitTarget(IList<string> events) => _events = events;

        internal string? ThrowOn { get; init; }
        internal bool ThrowOnDispose { get; init; }
        internal int DisposeCount { get; private set; }

        public void SetAttribution(SampleAttributionSnapshot attribution)
        {
            _events.Add("attribution");
            ThrowIf("attribution");
        }

        public void SetCenter(Mosaica.Core.LngLat center)
        {
            _events.Add("center");
            ThrowIf("center");
        }

        public void SetZoom(double zoom)
        {
            _events.Add("zoom");
            ThrowIf("zoom");
        }

        public void SetSource(Mosaica.Core.Sources.IMvtTileSource? source)
        {
            _events.Add("source");
            ThrowIf("source");
        }

        public void SetRuntimeBinding(Mosaica.Rendering.StyleRuntimeBinding? binding)
        {
            _events.Add("binding");
            ThrowIf("binding");
        }

        public void SetTileVisibilityDiagnosticsEnabled(bool enabled)
        {
            _events.Add("diagnostics");
            ThrowIf("diagnostics");
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            _events.Add("control-dispose");
            if (ThrowOnDispose)
            {
                throw new InvalidOperationException("control cleanup failed");
            }

            return ValueTask.CompletedTask;
        }

        private void ThrowIf(string step)
        {
            if (string.Equals(ThrowOn, step, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(step);
            }
        }
    }

    private static string LocateRepositoryFile(string relativePath)
    {
        var directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            var candidate = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new FileNotFoundException(relativePath);
    }

    private static string MinimalAttributionManifest(string stylePath, string pmTilesPath, string sourceId)
    {
        var styleHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(stylePath)));
        var pmBytes = File.ReadAllBytes(pmTilesPath);
        var pmHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pmBytes));
        return $$"""
        {"version":1,"binding":{"sourceId":"{{sourceId}}","sourceAttribution":null,"styleSha256":"{{styleHash}}","glyphsUri":null,"spriteUri":null,"pmTilesFileName":"{{Path.GetFileName(pmTilesPath)}}","pmTilesByteLength":{{pmBytes.Length}},"pmTilesSha256":"{{pmHash}}"},"resources":[{"id":"data","kind":"Data","identity":"Synthetic test data"},{"id":"style","kind":"Style","identity":"Synthetic test style"}],"notApplicable":[{"kind":"Schema","reason":"NoSchemaDependency"},{"kind":"Glyphs","reason":"NoRuntimeGlyphReference"},{"kind":"Sprite","reason":"NoRuntimeSpriteReference"},{"kind":"Font","reason":"NoIndependentFontAsset"},{"kind":"Icon","reason":"NoIndependentIconAsset"}],"entries":[{"providerId":"synthetic","displayText":"Synthetic test fixture","appliesTo":["data","style"],"links":[{"kind":"License","label":"Synthetic licence","uri":"https://example.invalid/license"}]}]}
        """;
    }

    private static string LocateRepositoryDirectory(string relativePath)
    {
        var file = LocateRepositoryFile(Path.Combine(relativePath, "Mosaica.Demo.Avalonia.csproj"));
        return Path.GetDirectoryName(file)!;
    }

    internal static async Task RunOnUiThread(Func<Task> callback)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(
            typeof(TestApplication).Assembly);
        await session.Dispatch(async () =>
        {
            await callback();
            return true;
        }, CancellationToken.None);
    }

    internal sealed class TestApplication : Application
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<TestApplication>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                });
    }
}
