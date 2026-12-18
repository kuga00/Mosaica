using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Demo.Avalonia;
using Mosaica.Style;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(Mosaica.Demo.Avalonia.Tests.SampleLifecycleTests.TestApplication))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleLifecycleTests
{
    // Bound headless setup/teardown, not the timing of the behavior under test.
    internal static readonly TimeSpan WindowFixtureTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public Task StyleEntryDemoDrawsOverlaysAndReportsTheClickInItsTitle() => RunOnUiThread(async () =>
    {
        var path = Path.GetTempFileName();
        var window = default(StyleEntryWindow);
        try
        {
            File.WriteAllText(path, """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}}]}""");
            window = new StyleEntryWindow(new StyleEntryOptions(new Uri(path), null));
            var map = Assert.IsType<MapControl>(window.Content);
            window.Show();
            var center = default(Point);
            for (int i = 0; i < 300; i++)
            {
                using var image = window.CaptureRenderedFrame();
                center = new(map.Bounds.Width / 2, map.Bounds.Height / 2);
                if (map.Map.HitTest(center.X, center.Y).Select(o => o.Id).SequenceEqual(["pin", "road", "area"])) break;
                await Task.Delay(10);
            }
            Assert.Equal(new[] { "pin", "road", "area" }, map.Map.HitTest(center.X, center.Y).Select(o => o.Id));
            window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
            window.MouseUp(center, global::Avalonia.Input.MouseButton.Left);
            for (int i = 0; !window.Title!.Contains("Click: pin, road, area", StringComparison.Ordinal) && i < 100; i++)
                await Task.Delay(10);
            Assert.Contains("Loaded", window.Title);
            Assert.Contains("Click: pin, road, area", window.Title);
        }
        finally
        {
            window?.Close();
            if (window?.Content is MapControl map) await map.DisposeAsync();
            File.Delete(path);
        }
    });

    [Fact]
    public Task B2_CapacityStateNotificationReachesExistingStatus() => RunOnUiThread(async () =>
    {
        var pendingPosts = new List<Action>();
        var backend = new RecordingCompositionBackend();
        var window = new MainWindow(new SampleOptions("style.json", "map.pmtiles", "source", 0, 0, 1), null,
            compositionBackend: backend, dispatcherPost: pendingPosts.Add);
        try
        {
            window.Show();
            Layout(window, 320, 240);
            await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
            DrainPendingPosts(pendingPosts);
            var map = window.MapForTesting;
            var notify = typeof(MapControl).GetMethod("SetImageGenerationState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            notify.Invoke(map, [ImageGenerationState.CapacityRejected]);
            DrainPendingPosts(pendingPosts);
            Assert.Contains("Image generation limit reached; no previous image", window.StatusTextForTesting, StringComparison.Ordinal);
            notify.Invoke(map, [ImageGenerationState.None]);
            DrainPendingPosts(pendingPosts);
            Assert.DoesNotContain("Image generation limit reached", window.StatusTextForTesting, StringComparison.Ordinal);
        }
        finally { await CloseSampleWindow(window); }
    });

    [Fact]
    public Task InitialWindowDefaultsFitMapAndKeepNormalStatusAndResizeLayout() => RunOnUiThread(async () =>
    {
        var window = new MainWindow(null, null);
        var status = window.FindControl<TextBlock>("Status")!;
        var grid = Assert.IsType<Grid>(window.Content);
        status.Text = "Loading…";
        void Pump()
        {
            window.UpdateLayout();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        }
        try
        {
            window.Show(); Pump(); Pump();
            Assert.Equal(32, grid.RowDefinitions[1].ActualHeight);
            Assert.Equal(new Size(1280, 800), window.MapForTesting.Bounds.Size);
            Assert.Equal(SizeToContent.Manual, window.SizeToContent);
            Assert.True(double.IsNaN(window.MapForTesting.Height));
            var initialClient = window.ClientSize;
            var initialStatusHeight = grid.RowDefinitions[1].ActualHeight;
            status.Text = string.Join("\n", Enumerable.Repeat("additional status", 8));
            Pump();
            Assert.Equal(initialClient, window.ClientSize);
            Assert.True(grid.RowDefinitions[1].ActualHeight > initialStatusHeight);
            Assert.True(window.MapForTesting.Bounds.Height < 800);
            var beforeResize = window.MapForTesting.Bounds.Size;
            window.Width = 600;
            window.Height = initialClient.Height - 200;
            Pump();
            Assert.True(window.MapForTesting.Bounds.Width < beforeResize.Width);
            Assert.True(window.MapForTesting.Bounds.Height < beforeResize.Height);
            Assert.Equal(global::Avalonia.Media.TextWrapping.Wrap, status.TextWrapping);
        }
        finally { window.Close(); await window.MapForTesting.DisposeAsync(); }
    });

    [Fact]
    public Task MainWindowUsesRetainedPresentation() => RunOnUiThread(async () =>
    {
        var options = new SampleOptions("unused", "unused", "s", 139.75, 35.68, 14);
        var window = new MainWindow(options, null);
        try
        {
            await using var adapter = window.MapForTesting.CreatePresentationAdapterForTesting();
            Assert.NotNull(window.MapForTesting.RetainedTileDiagnostics);
            Assert.Contains("tiles=on", window.MapForTesting.RetainedTileSummary);
        }
        finally { window.Close(); await window.MapForTesting.DisposeAsync(); }
    });

    [Fact]
    public void SymbolFreeComparisonRetainsNonSymbolLayersAndOriginalBytes()
    {
        var original = System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"map":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill"},{"id":"place","type":"symbol"},
                       {"id":"road","type":"line"}],"glyphs":"https://example.test/{fontstack}/{range}.pbf"}
            """);
        var originalCopy = original.ToArray();

        var filtered = SampleMapResources.WithoutSymbolLayers(original);

        using var document = System.Text.Json.JsonDocument.Parse(filtered);
        Assert.Equal(["land", "road"], document.RootElement.GetProperty("layers")
            .EnumerateArray().Select(static layer => layer.GetProperty("id").GetString()!).ToArray());
        Assert.Equal("https://example.test/{fontstack}/{range}.pbf",
            document.RootElement.GetProperty("glyphs").GetString());
        Assert.Equal(originalCopy, original);
    }

    // The rendering seam is intentionally static on the production operation.
    // Keep only the visual capture fixture serialized; the assembly remains
    // normally parallelizable for all other tests.
    private static readonly SemaphoreSlim VisualHookGate = new(1, 1);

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
            await startup!.WaitAsync(WindowFixtureTimeout);

            for (var attempt = 0;
                 attempt < 100 && (window.SnapshotZoomForTesting != 16 || window.MapForTesting.Zoom != 16);
                 attempt++)
            {
                await Task.Delay(10);
            }
            Assert.Equal(16, window.SnapshotZoomForTesting);
            Assert.Equal(16, window.MapForTesting.Zoom);
            Assert.Equal(16, resources.LastCommittedZoomForTesting);

            for (var attempt = 0; attempt < 100 && source.FetchCountForTesting == 0; attempt++)
            {
                await Task.Delay(20);
            }

            Assert.True(source.FetchCountForTesting > 0, "the recording source must receive coverage fetches");
            Assert.All(source.FetchesForTesting, tile => Assert.Equal(14, tile.Z));
            Assert.DoesNotContain(source.FetchesForTesting, static tile => tile.Z > 14);
            Assert.Equal(16, window.MapForTesting.Zoom);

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
        var firstDispose = owner.DisposeAsync().AsTask();
        var secondDispose = owner.DisposeAsync().AsTask();
        Assert.Same(firstDispose, secondDispose);
        await firstDispose;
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
    public void CanonicalCommitBoundaryExposesOnlyOneAtomicOperation()
    {
        var operation = Assert.Single(typeof(ISampleMapCommitTarget).GetMethods());
        Assert.Equal(nameof(ISampleMapCommitTarget.CommitAsync), operation.Name);
        Assert.Equal(typeof(Task), operation.ReturnType);
        Assert.Equal(typeof(SampleCanonicalCommit), Assert.Single(operation.GetParameters()).ParameterType);

        var production = File.ReadAllText(LocateRepositoryFile(
            "samples/Mosaica.Demo.Avalonia/SampleCompositionOwner.cs"));
        var window = File.ReadAllText(LocateRepositoryFile(
            "samples/Mosaica.Demo.Avalonia/MainWindow.axaml.cs"));
        var clickRouter = File.ReadAllText(LocateRepositoryFile(
            "samples/Mosaica.Demo.Avalonia/SampleMapClickRouter.cs"));
        Assert.DoesNotContain("_mapControl.Source =", production, StringComparison.Ordinal);
        Assert.DoesNotContain("_mapControl.StyleRuntimeBinding =", production, StringComparison.Ordinal);
        Assert.DoesNotContain("SetRuntimeBinding", production, StringComparison.Ordinal);
        Assert.Contains("SnapshotZoomForTesting => _commitTarget?.Snapshot?.Camera.Zoom", window, StringComparison.Ordinal);
        Assert.Contains("var isClick = e.Handled && _maximumDistanceSquared", clickRouter, StringComparison.Ordinal);
        Assert.Contains("if (!_releaseRouting && ReferenceEquals(_pointer, e.Pointer)) Clear();", clickRouter, StringComparison.Ordinal);
        Assert.Contains("_disposed = true;\n        Clear();", clickRouter, StringComparison.Ordinal);
        Assert.Contains("OnSnapshotChanged(object? sender, MapSnapshotChangedEventArgs e) => PostStatusUpdate();", window, StringComparison.Ordinal);
        Assert.True(
            production.IndexOf("await model.StartAsync()", StringComparison.Ordinal)
            < production.IndexOf("_model = model;", StringComparison.Ordinal));
    }

    [Fact]
    public void M8_WheelAcceptanceRequiresSnapshotAndAnchorOracle()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "tests/Mosaica.Demo.Avalonia.Tests/SampleLifecycleTests.cs"));
        var start = source.IndexOf(
            "\n    public Task MainWindowTreeSupportsDragWheelRenderAndCollectorPostCoalescing",
            StringComparison.Ordinal);
        Assert.True(start >= 0, "the wheel acceptance test must remain present");
        var end = source.IndexOf("\n    [Fact]", start + 1, StringComparison.Ordinal);
        Assert.True(end > start, "the wheel acceptance test must have a bounded body");
        var method = source[start..end];

        Assert.Contains("SnapshotZoomForTesting", method, StringComparison.Ordinal);
        Assert.Contains("SnapshotCenterForTesting", method, StringComparison.Ordinal);
        Assert.Contains("new ScreenProjector", method, StringComparison.Ordinal);
        Assert.Contains(".Unproject", method, StringComparison.Ordinal);
        Assert.Contains("Assert.InRange(Math.Abs(afterWorld.X - beforeWorld.X)", method, StringComparison.Ordinal);
        Assert.Contains("Assert.InRange(Math.Abs(afterWorld.Y - beforeWorld.Y)", method, StringComparison.Ordinal);
        Assert.Contains("0.25", method, StringComparison.Ordinal);
    }

    [Fact]
    public void M13d_DemoTestAssemblyRemainsNormallyParallelizable()
    {
        var projectPath = LocateRepositoryFile(
            "tests/Mosaica.Demo.Avalonia.Tests/Mosaica.Demo.Avalonia.Tests.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var sources = Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .Append(projectPath)
            .Select(File.ReadAllText)
            .ToArray();
        var text = string.Join("\n", sources);
        var forbidden = new[]
        {
            string.Concat("Disable", "TestParallelization"),
            string.Concat("Disable", "Parallelization = true"),
            string.Concat("ParallelizeTestCollections", " = false"),
            string.Concat("MaxParallelThreads", " = 0"),
        };

        foreach (var token in forbidden)
        {
            Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void M10_OverlayMissingFeatureReturnsBeforeLease()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "src/Mosaica.UI.Avalonia/OverlayDrawOperation.cs"));
        Assert.Contains("if (feature is null) return;", source, StringComparison.Ordinal);
        Assert.Contains("using var lease = feature.Lease();", source, StringComparison.Ordinal);
    }

    [Fact]
    public void M15a_OverlayFeatureLookupUsesTestHookOnlyWhenProvided()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "src/Mosaica.UI.Avalonia/OverlayDrawOperation.cs"));
        Assert.Contains(
            "var feature = featureLookup is null\n                ? context.TryGetFeature<ISkiaSharpApiLeaseFeature>()\n                : featureLookup(context);",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void M15b_InjectedSurfaceOracleChecksDimensionsMatricesAndReadbackLifetime()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "tests/Mosaica.Demo.Avalonia.Tests/SampleLifecycleTests.cs"));
        var start = source.IndexOf("\n        internal void AssertFidelity()", StringComparison.Ordinal);
        Assert.True(start >= 0, "the injected surface fidelity oracle must remain present");
        var end = source.IndexOf("\n        }\n\n        private static", start + 1, StringComparison.Ordinal);
        Assert.True(end > start, "the injected surface fidelity oracle must have a bounded body");
        var method = source[start..end];
        Assert.Contains("Assert.Equal(checked((int)(_logicalWidth * _deviceScale)), Bitmap.Width);", method, StringComparison.Ordinal);
        Assert.Contains("Assert.NotEmpty(_feature.LeaseSnapshots);", method, StringComparison.Ordinal);
        Assert.Contains("Assert.True(_overlayMatrices.Count > 0", method, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(1, _feature.SurfaceDisposeCount);", method, StringComparison.Ordinal);
        Assert.Contains("SnapshotAfterLeasesReleased", source, StringComparison.Ordinal);
    }

    [Fact]
    public void M15c_RetainedReplayOracleRequiresOldFrameAndStaleRejectionCheckpoints()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "tests/Mosaica.Demo.Avalonia.Tests/SampleLifecycleTests.cs"));
        var start = source.IndexOf(
            "\n    public Task A6_ProductionRefreshRetainsOldAcceptedFrameUntilNewFrameCompletes",
            StringComparison.Ordinal);
        Assert.True(start >= 0, "the retained replay acceptance must remain present");
        var end = source.IndexOf("\n    [Fact]", start + 1, StringComparison.Ordinal);
        Assert.True(end > start, "the retained replay acceptance must have a bounded body");
        var method = source[start..end];
        Assert.Contains("FrameColorSignature.Old", method, StringComparison.Ordinal);
        Assert.Contains("RejectStaleAdapterFrameForTesting", method, StringComparison.Ordinal);
        Assert.Contains("requestedRevision", method, StringComparison.Ordinal);
        Assert.Contains("FrameColorSignature.New", method, StringComparison.Ordinal);
    }

    [Fact]
    public void M12b_CaptureLostAfterTunnelReleaseKeepsCandidateForBubble()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "samples/Mosaica.Demo.Avalonia/SampleMapClickRouter.cs"));
        Assert.Contains(
            "if (!_releaseRouting && ReferenceEquals(_pointer, e.Pointer)) Clear();",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void M12c_DetachAndDisposeClearThePendingCandidate()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "samples/Mosaica.Demo.Avalonia/SampleMapClickRouter.cs"));
        Assert.Contains("private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Clear();", source, StringComparison.Ordinal);
        Assert.Contains("_disposed = true;\n        Clear();", source, StringComparison.Ordinal);
    }

    [Fact]
    public void M13abc_RetainedFrameAdmissionGuardsNullIncompleteAndStaleCandidates()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "src/Mosaica.UI.Avalonia/AvaloniaMapPresentationAdapter.cs"));
        var policy = File.ReadAllText(LocateRepositoryFile("src/Mosaica.Control/FrameAdmissionPolicy.cs"));
        Assert.Contains("FrameAdmissionPolicy.RejectCandidate(isCurrent, identity)", source, StringComparison.Ordinal);
        Assert.Contains("FrameAdmissionPolicy.Compare(identity,", source, StringComparison.Ordinal);
        Assert.Contains("if (!candidate.IsComplete && candidate.Richness == 0) return FrameAdmissionReason.IncompleteEmpty;", policy, StringComparison.Ordinal);
        Assert.Contains("if (current.IsComplete && !candidate.IsComplete", policy, StringComparison.Ordinal);
        Assert.Contains("candidate.Richness <= current.Richness", policy, StringComparison.Ordinal);
        Assert.Contains("if (candidate.SnapshotRevision < current.SnapshotRevision)\n            return FrameAdmissionReason.OlderRevision;", policy, StringComparison.Ordinal);
        Assert.Contains("if (!CanAdmitAdapterFrame(identity, allowNewerIncomplete: true))", source, StringComparison.Ordinal);
        Assert.Contains("_adapterDrawOperation = operation;", source, StringComparison.Ordinal);
        Assert.Contains("ReleaseAcceptedFrame(previous, previousFrameOwner);", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task A3_ProductionCommitPublishesOnlyAfterEveryRealModelStage(
        int blockedStageValue) => RunOnUiThread(async () =>
    {
        var blockedStage = (MapControlCommitStage)blockedStageValue;
        var map = new Mosaica.UI.Avalonia.MapControl();
        var host = new Window { Width = 320, Height = 240, Content = map };
        var target = new MapControlCommitTarget(map);
        var resources = new RecordingComposedResources();
        var commit = SampleMapResources.CreateCanonicalCommitForTesting(
            resources.Source!, resources.RuntimeBinding!,
            new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 4.5,
                ShowOverlays: true));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MapControlCommitTarget.CommitHookForTesting = stage =>
        {
            if (stage != blockedStage) return Task.CompletedTask;
            reached.TrySetResult();
            return release.Task;
        };
        try
        {
            host.Show();
            Layout(host, 320, 240);
            var operation = target.CommitAsync(commit);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(target.HasSnapshotForTesting);
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(target.HasSnapshotForTesting);
            Assert.True(target.SnapshotIsRunningForTesting);
            Assert.NotNull(target.SnapshotRevisionForTesting);
            Assert.Equal(3, target.OverlayCountForTesting);
        }
        finally
        {
            MapControlCommitTarget.CommitHookForTesting = null;
            release.TrySetResult();
            await target.DisposeAsync();
            host.Close();
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public Task A3_ProductionCommitPreservesTheOriginalStageFaultAndNeverPublishes(
        int failingStageValue) => RunOnUiThread(async () =>
    {
        var failingStage = (MapControlCommitStage)failingStageValue;
        var map = new Mosaica.UI.Avalonia.MapControl();
        var host = new Window { Width = 320, Height = 240, Content = map };
        var target = new MapControlCommitTarget(map);
        var resources = new RecordingComposedResources();
        var commit = SampleMapResources.CreateCanonicalCommitForTesting(
            resources.Source!, resources.RuntimeBinding!,
            new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 4.5));
        var original = new InvalidOperationException("original " + failingStage);
        MapControlCommitTarget.CommitHookForTesting = stage =>
            stage == failingStage ? Task.FromException(original) : Task.CompletedTask;
        try
        {
            host.Show();
            Layout(host, 320, 240);
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => target.CommitAsync(commit));
            Assert.Same(original, actual);
            Assert.False(target.HasSnapshotForTesting);
        }
        finally
        {
            MapControlCommitTarget.CommitHookForTesting = null;
            await target.DisposeAsync();
            host.Close();
        }
    });

    [Fact]
    public Task A3_CloseDuringProductionStartOwnsPendingModelAndSharesDisposeCompletion() =>
        RunOnUiThread(async () =>
        {
            var map = new Mosaica.UI.Avalonia.MapControl();
            var host = new Window { Width = 320, Height = 240, Content = map };
            var target = new MapControlCommitTarget(map);
            var resources = new RecordingComposedResources();
            var commit = SampleMapResources.CreateCanonicalCommitForTesting(
                resources.Source!, resources.RuntimeBinding!,
                new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 4.5));
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlDisposals = 0;
            var previousDisposeObserver = SetDisposeObserver(() =>
            {
                Interlocked.Increment(ref controlDisposals);
                return Task.CompletedTask;
            });
            MapControlCommitTarget.CommitHookForTesting = stage =>
            {
                if (stage != MapControlCommitStage.StartWaiting) return Task.CompletedTask;
                reached.TrySetResult();
                return release.Task;
            };
            try
            {
                host.Show();
                Layout(host, 320, 240);
                var commitTask = target.CommitAsync(commit);
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var firstDispose = target.DisposeAsync().AsTask();
                var secondDispose = target.DisposeAsync().AsTask();
                Assert.Same(firstDispose, secondDispose);
                Assert.False(target.HasSnapshotForTesting);
                release.TrySetResult();
                await firstDispose.WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.ThrowsAnyAsync<Exception>(() => commitTask);
                Assert.False(target.HasSnapshotForTesting);
                Assert.Equal(1, controlDisposals);
            }
            finally
            {
                MapControlCommitTarget.CommitHookForTesting = null;
                SetDisposeObserver(previousDisposeObserver);
                release.TrySetResult();
                await target.DisposeAsync();
                host.Close();
            }
        });

    [Trait("Category", "SlowRunnerSuspect")]
    [Fact]
    public Task A3_CompositionOwnerClosesProductionControlBeforeResourcesDuringStart() =>
        RunOnUiThread(async () =>
        {
            var events = new List<string>();
            var map = new Mosaica.UI.Avalonia.MapControl();
            var host = new Window { Width = 320, Height = 240, Content = map };
            var target = new MapControlCommitTarget(map);
            var resources = new RecordingComposedResources();
            var ownedResources = new RecordingDisposable(events, "resources");
            var owner = new SampleCompositionOwner();
            owner.Attach(ownedResources, target);
            var commit = SampleMapResources.CreateCanonicalCommitForTesting(
                resources.Source!, resources.RuntimeBinding!,
                new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, 4.5));
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousDisposeObserver = SetDisposeObserver(() =>
            {
                events.Add("control-dispose");
                return Task.CompletedTask;
            });
            MapControlCommitTarget.CommitHookForTesting = stage =>
            {
                if (stage != MapControlCommitStage.StartWaiting) return Task.CompletedTask;
                reached.TrySetResult();
                return release.Task;
            };
            try
            {
                host.Show();
                Layout(host, 320, 240);
                var commitTask = owner.CommitAsync(() => target.CommitAsync(commit));
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var firstDispose = owner.DisposeAsync().AsTask();
                var secondDispose = owner.DisposeAsync().AsTask();
                Assert.Same(firstDispose, secondDispose);
                Assert.Empty(events);
                release.TrySetResult();
                await firstDispose.WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.ThrowsAnyAsync<Exception>(() => commitTask);
                Assert.Equal(new[] { "control-dispose", "resources" }, events);
                Assert.Equal(1, ownedResources.DisposeCount);
                Assert.False(target.HasSnapshotForTesting);
            }
            finally
            {
                MapControlCommitTarget.CommitHookForTesting = null;
                SetDisposeObserver(previousDisposeObserver);
                release.TrySetResult();
                await owner.DisposeAsync();
                host.Close();
            }
        });

    [Fact]
    public void SampleProjectDoesNotDirectlyReferenceForbiddenRenderingHosts()
    {
        var projectPath = LocateRepositoryFile("samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj");
        var text = File.ReadAllText(projectPath);
        Assert.DoesNotContain("Mosaica.Hosting.Skia", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Rendering.Skia", text, StringComparison.Ordinal);

        var sampleDirectory = LocateRepositoryDirectory("samples/Mosaica.Demo.Avalonia");
        foreach (var path in Directory.EnumerateFiles(sampleDirectory, "*.cs", SearchOption.TopDirectoryOnly))
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotContain("LabelTraceWriter", source, StringComparison.Ordinal);
            Assert.DoesNotContain("LabelPathDiagnostic", source, StringComparison.Ordinal);
            Assert.DoesNotContain("HostingFrameId", source, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(Path.Combine(sampleDirectory, "LabelTraceWriter.cs")));
        var renderingProject = File.ReadAllText(LocateRepositoryFile("src/Mosaica.Rendering/Mosaica.Rendering.csproj"));
        var renderingFriends = System.Xml.Linq.XDocument.Parse(renderingProject).Descendants("InternalsVisibleTo")
            .Select(node => (string?)node.Attribute("Include"))
            .Where(name => name is not null && name.StartsWith("Mosaica.Demo.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        Assert.Equal(new[] { "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.Tests" }, renderingFriends);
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
            // Dispatcher posts arrive from worker threads while the UI drains them.
            var pendingPosts = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            var postThreads = new System.Collections.Concurrent.ConcurrentQueue<int>();
            void DrainPosts()
            {
                while (pendingPosts.TryDequeue(out var post)) post();
            }
            var hitTests = 0;
            var window = CreateSampleWindow(
                backend,
                action =>
                {
                    postThreads.Enqueue(Environment.CurrentManagedThreadId);
                    pendingPosts.Enqueue(action);
                },
                () => hitTests++,
                showOverlays: true);
            try
            {
                window.Width = 480;
                window.Height = 320;
                window.Show();
                Layout(window, 480, 320);
                await window.StartupTaskForTesting!.WaitAsync(WindowFixtureTimeout);
                var map = window.MapForTesting;
                // Status wraps in an Auto row. Startup completion does not mean
                // that its layout and the model's viewport have caught up yet.
                bool ViewportMatchesLayout() => pendingPosts.IsEmpty
                    && map.IsMeasureValid && map.IsArrangeValid
                    && window.SnapshotViewportWidthForTesting == map.Bounds.Width
                    && window.SnapshotViewportHeightForTesting == map.Bounds.Height;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        DrainPosts();
                        window.UpdateLayout();
                    }, global::Avalonia.Threading.DispatcherPriority.Background);
                    if (ViewportMatchesLayout()) break;
                    // Pumping the UI queue alone can exhaust all 100 attempts
                    // before the asynchronous viewport update gets CPU time.
                    await Task.Delay(10);
                }
                Assert.True(ViewportMatchesLayout(), "Status layout and snapshot viewport did not converge.");
                postThreads.Clear();
                var beforeCenter = window.SnapshotCenterForTesting;
                var beforeRenders = GetRenderPassCountForTesting(map);

                var mapCenter = new Point(map.Bounds.Width / 2, map.Bounds.Height / 2);
                window.MouseDown(mapCenter, global::Avalonia.Input.MouseButton.Left);
                window.MouseUp(mapCenter, global::Avalonia.Input.MouseButton.Left);
                Assert.Equal("sample-marker", window.LastHitIdForTesting);
                Assert.Equal(1, hitTests);

                window.MouseDown(new Point(120, 120), global::Avalonia.Input.MouseButton.Left);
                window.MouseMove(new Point(160, 145));
                window.MouseUp(new Point(160, 145), global::Avalonia.Input.MouseButton.Left);
                for (var attempt = 0;
                     attempt < 100 && (window.SnapshotCenterForTesting == beforeCenter
                         || window.SnapshotCenterForTesting != map.Center);
                     attempt++)
                    await Task.Delay(10);
                Assert.NotEqual(beforeCenter, window.SnapshotCenterForTesting);
                Assert.Equal(window.SnapshotCenterForTesting, map.Center);
                Assert.Equal("sample-marker", window.LastHitIdForTesting);
                Assert.Equal(1, hitTests);

                var wheelPointer = new Point(160, 145);
                var beforeZoom = Assert.IsType<double>(window.SnapshotZoomForTesting);
                var beforeCenterForWheel = Assert.IsType<LngLat>(window.SnapshotCenterForTesting);
                var beforeViewport = new ViewportSnapshot(
                    new CameraState(
                        WebMercator.Project(beforeCenterForWheel),
                        beforeZoom,
                        bearingDegrees: 0,
                        paddingLogical: Insets.Zero),
                    new ViewportMetrics(
                        new SizeD(
                            Assert.IsType<double>(window.SnapshotViewportWidthForTesting),
                            Assert.IsType<double>(window.SnapshotViewportHeightForTesting)),
                        Assert.IsType<double>(window.SnapshotViewportDeviceScaleForTesting)));
                var beforeWorld = new ScreenProjector(beforeViewport)
                    .Unproject(new ScreenPoint(wheelPointer.X, wheelPointer.Y));
                window.MouseWheel(wheelPointer, new Vector(0, 1));
                double? afterZoom = null;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    afterZoom = window.SnapshotZoomForTesting;
                    if (afterZoom.HasValue && afterZoom.Value > beforeZoom
                        && Math.Abs(map.Zoom - afterZoom.Value) < 0.000001)
                    {
                        break;
                    }
                    await Task.Delay(10);
                }
                Assert.True(afterZoom.HasValue && afterZoom.Value > beforeZoom,
                    "MapModel.Snapshot.Camera.Zoom did not update after the wheel input.");
                Assert.Equal(afterZoom, window.SnapshotZoomForTesting);
                Assert.Equal(afterZoom.GetValueOrDefault(), map.Zoom);
                Assert.InRange(afterZoom.GetValueOrDefault() - beforeZoom, 0.25 - 0.000001, 0.25 + 0.000001);
                var afterCenterForWheel = Assert.IsType<LngLat>(window.SnapshotCenterForTesting);
                var afterViewport = new ViewportSnapshot(
                    new CameraState(
                        WebMercator.Project(afterCenterForWheel),
                        afterZoom.GetValueOrDefault(),
                        bearingDegrees: 0,
                        paddingLogical: Insets.Zero),
                    new ViewportMetrics(
                        new SizeD(
                            Assert.IsType<double>(window.SnapshotViewportWidthForTesting),
                            Assert.IsType<double>(window.SnapshotViewportHeightForTesting)),
                        Assert.IsType<double>(window.SnapshotViewportDeviceScaleForTesting)));
                var afterWorld = new ScreenProjector(afterViewport)
                    .Unproject(new ScreenPoint(wheelPointer.X, wheelPointer.Y));
                Assert.InRange(Math.Abs(afterWorld.X - beforeWorld.X), 0, 0.000001);
                Assert.InRange(Math.Abs(afterWorld.Y - beforeWorld.Y), 0, 0.000001);
                using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                Assert.NotNull(frame);
                Assert.True(GetRenderPassCountForTesting(map) > beforeRenders);

                DrainPosts();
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
                DrainPosts();
                Assert.Contains("Glyph/InvalidValue/1", window.StatusTextForTesting, StringComparison.Ordinal);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public void CanonicalOverlaysPreserveTypeHoleAndFrontToBackOrder()
    {
        var center = new LngLat(135, 35);

        Assert.Equal(new[] { "sample-area", "sample-route", "sample-marker" },
            SampleMapResources.OverlayIdsForTesting(center));
        Assert.Equal(new[] { 10, 20, 30 }, SampleMapResources.OverlayZIndicesForTesting(center));
        Assert.Equal(1, SampleMapResources.PolygonHoleCountForTesting(center));
    }

    [Fact]
    public Task DefaultSampleCommitsNoSyntheticOverlays() => RunOnUiThread(async () =>
    {
        var window = CreateSampleWindow(new RecordingCompositionBackend());
        try
        {
            window.Show();
            Layout(window, 320, 240);
            await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(window.OverlayKindsForTesting);
            Assert.Null(window.HitTestIdForTesting(160, 120));
        }
        finally
        {
            await CloseSampleWindow(window);
        }
    });

    [Trait("Category", "SlowRunnerSuspect")]
    [Fact]
    public Task A5_ProductionSnapshotHitTestAndRoutedClickCoverEveryOverlayAndNegativeCase() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            var pendingPosts = new List<Action>();
            var hitTests = 0;
            var window = CreateSampleWindow(
                backend,
                pendingPosts.Add,
                () => hitTests++,
                zoom: 12,
                showOverlays: true);
            try
            {
                window.Width = 480;
                window.Height = 320;
                window.Show();
                Layout(window, 480, 320);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                DrainPendingPosts(pendingPosts);

                var map = window.MapForTesting;
                var centerX = Assert.IsType<double>(window.SnapshotViewportWidthForTesting) / 2;
                var centerY = Assert.IsType<double>(window.SnapshotViewportHeightForTesting) / 2;
                var pixelsPerMeter = RenderMath.ComputeWorldPixelsPerMeter(12);
                Point Offset(double x, double y) =>
                    new(centerX + x * pixelsPerMeter, centerY - y * pixelsPerMeter);

                Assert.Equal(new[] { "MapPolygon", "MapPolyline", "MapMarker" }, window.OverlayKindsForTesting);
                Assert.True(window.OverlaySnapshotRejectsMutationForTesting);
                Assert.Equal("sample-marker", window.HitTestIdForTesting(centerX, centerY));
                var line = Offset(-1400, -500);
                Assert.Equal("sample-route", window.HitTestIdForTesting(line.X, line.Y));
                var polygon = Offset(-700, 500);
                Assert.Equal("sample-area", window.HitTestIdForTesting(polygon.X, polygon.Y));
                var hole = Offset(550, 0);
                Assert.Null(window.HitTestIdForTesting(hole.X, hole.Y));
                Assert.Null(window.HitTestIdForTesting(4, 4));

                var segmentStart = Offset(-1400, -500);
                var segmentEnd = new Point(centerX, centerY);
                var dx = segmentEnd.X - segmentStart.X;
                var dy = segmentEnd.Y - segmentStart.Y;
                var length = Math.Sqrt(dx * dx + dy * dy);
                var midpoint = new Point(
                    (segmentStart.X + segmentEnd.X) / 2,
                    (segmentStart.Y + segmentEnd.Y) / 2);
                Point Normal(double distance) => new(
                    midpoint.X - dy / length * distance,
                    midpoint.Y + dx / length * distance);
                Assert.Equal("sample-route", window.HitTestIdForTesting(
                    Normal(3).X, Normal(3).Y, 4));
                Assert.NotEqual("sample-route", window.HitTestIdForTesting(
                    Normal(5).X, Normal(5).Y, 4));

                using (var capture = await CaptureInjectedFrameAsync(window, 320, 240, 1))
                {
                    capture.AssertFidelity();
                    Assert.Contains("map-labels", capture.Stages);
                    Assert.Contains("overlay", capture.Stages);
                    Assert.True(capture.Stages.IndexOf("map-labels") < capture.Stages.IndexOf("overlay"));
                    Assert.True(ContainsOpaqueColor(capture.Bitmap, new SKColor(239, 68, 68, 255)));
                    Assert.True(ContainsOpaqueColor(capture.Bitmap, new SKColor(250, 204, 21, 255)));
                    Assert.True(ContainsOpaqueColor(capture.Bitmap, new SKColor(37, 99, 235, 255)));
                    Assert.True(ContainsOpaqueColor(capture.Bitmap, new SKColor(16, 185, 129, 255)));
                    Assert.True(ContainsOpaqueColor(capture.Bitmap, new SKColor(5, 150, 105, 255)));
                }
                using (var negative = InjectedCapture.CreateWithoutRender(320, 240, 1))
                {
                    Assert.True(negative.IsOnlySentinel);
                }

                centerX = Assert.IsType<double>(window.SnapshotViewportWidthForTesting) / 2;
                centerY = Assert.IsType<double>(window.SnapshotViewportHeightForTesting) / 2;
                window.SetPolygonFrontForTesting(true);
                await Task.Yield();
                Assert.Equal("sample-area", window.HitTestIdForTesting(centerX, centerY));
                Assert.Equal(
                    new[] { "sample-route:20", "sample-marker:30", "sample-area:40" },
                    window.OverlayOrderForTesting);
                window.SetPolygonFrontForTesting(false);
                await Task.Yield();
                Assert.True(
                    string.Equals("sample-marker", window.HitTestIdForTesting(centerX, centerY), StringComparison.Ordinal),
                    string.Join(",", window.OverlayOrderForTesting));
                Assert.Equal(
                    new[] { "sample-area:10", "sample-route:20", "sample-marker:30" },
                    window.OverlayOrderForTesting);

                var center = new Point(centerX, centerY);
                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                window.MouseUp(center, global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(1, hitTests);
                Assert.Equal("sample-marker", window.LastHitIdForTesting);
                DrainPendingPosts(pendingPosts);
                Assert.Contains("hit=sample-marker", window.StatusTextForTesting, StringComparison.Ordinal);

                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                window.MouseUp(new Point(centerX + 3, centerY), global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(2, hitTests);
                Assert.NotEqual("none", window.LastHitIdForTesting);

                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                window.MouseUp(new Point(centerX + 5, centerY), global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(2, hitTests);

                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                RaisePointerMove(
                    window.MapForTesting,
                    new global::Avalonia.Input.Pointer(918, global::Avalonia.Input.PointerType.Mouse, true),
                    center);
                window.MouseUp(center, global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(2, hitTests);

                global::Avalonia.Input.IPointer? pressedPointer = null;
                void RememberPointer(object? _, global::Avalonia.Input.PointerPressedEventArgs e) =>
                    pressedPointer = e.Pointer;
                window.MapForTesting.AddHandler(
                    global::Avalonia.Input.InputElement.PointerPressedEvent,
                    RememberPointer,
                    global::Avalonia.Interactivity.RoutingStrategies.Tunnel,
                    true);
                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                window.MapForTesting.RemoveHandler(
                    global::Avalonia.Input.InputElement.PointerPressedEvent,
                    RememberPointer);
                window.MapForTesting.RaiseEvent(new global::Avalonia.Input.PointerCaptureLostEventArgs(
                    window.MapForTesting,
                    Assert.IsAssignableFrom<global::Avalonia.Input.IPointer>(pressedPointer)));
                window.MouseUp(center, global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(2, hitTests);

                window.MouseDown(center, global::Avalonia.Input.MouseButton.Left);
                window.Content = null;
                window.MouseUp(center, global::Avalonia.Input.MouseButton.Left);
                Assert.Equal(2, hitTests);

                var latePointer = new global::Avalonia.Input.Pointer(
                    919,
                    global::Avalonia.Input.PointerType.Mouse,
                    true);
                RaisePointerPress(window.MapForTesting, latePointer, center);
                window.Close();
                await window.CloseTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                RaisePointerRelease(window.MapForTesting, latePointer, center);
                Assert.Equal(2, hitTests);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task A5_OverlayWithoutSkiaLeaseIsSkippedWithoutThrowing() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            var window = CreateSampleWindow(backend);
            try
            {
                window.Width = 320;
                window.Height = 240;
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                using var capture = await CaptureInjectedFrameAsync(
                    window,
                    320,
                    240,
                    1,
                    provideOverlayFeature: false);
                Assert.Equal(0, capture.OverlayMatrixCount);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task A5_AttributionRoutedClickLaunchesOnceWithoutOverlayHitTest() =>
        RunOnUiThread(async () =>
        {
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"https://example.test/{z}/{x}/{y}.pbf\",\"attribution\":\"Provider <a href='https://example.test/license'>License</a>\"}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
                new StyleBaseLocation("file:///sample.json"));
            var resources = new RecordingComposedResources(
                runtimeBinding: new StyleRuntimeBinding(context, new RecordingAssetResolver()));
            var backend = new RecordingCompositionBackend(resources: resources);
            var hitTests = 0;
            var launches = 0;
            var window = CreateSampleWindow(backend, hitTestObserver: () => hitTests++);
            try
            {
                window.Width = 480;
                window.Height = 320;
                window.Show();
                Layout(window, 480, 320);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                var launcherProperty = typeof(Mosaica.UI.Avalonia.MapControl).GetProperty(
                    "AttributionLauncherForTesting",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?? throw new MissingMemberException("MapControl.AttributionLauncherForTesting");
                launcherProperty.SetValue(window.MapForTesting, new Func<Uri, Task<bool>>(_ =>
                {
                    launches++;
                    return Task.FromResult(true);
                }));
                using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                Assert.NotNull(frame);

                var targetsProperty = typeof(Mosaica.UI.Avalonia.MapControl).GetProperty(
                    "AttributionHitTargetsForTesting",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?? throw new MissingMemberException("MapControl.AttributionHitTargetsForTesting");
                var targets = Assert.IsAssignableFrom<System.Collections.IEnumerable>(
                    targetsProperty.GetValue(window.MapForTesting));
                var target = Assert.Single(targets.Cast<object>());
                var bounds = Assert.IsType<Rect>(target.GetType().GetProperty("Bounds")!.GetValue(target));
                var point = bounds.Center;

                window.MouseDown(point, global::Avalonia.Input.MouseButton.Left);
                window.MouseUp(point, global::Avalonia.Input.MouseButton.Left);
                await Task.Yield();
                Assert.Equal(1, launches);
                Assert.Equal(0, hitTests);
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task A6_ProductionSnapshotBurstPostsOnceAndQueuedCallbackIsStaleAfterClose() =>
        RunOnUiThread(async () =>
        {
            var backend = new RecordingCompositionBackend();
            var posts = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            var postCount = 0;
            var window = CreateSampleWindow(backend, action =>
            {
                Interlocked.Increment(ref postCount);
                posts.Enqueue(action);
            });
            try
            {
                window.Width = 320;
                window.Height = 240;
                window.Show();
                Layout(window, 320, 240);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                await Task.Delay(50);
                while (posts.TryDequeue(out var startupPost)) startupPost();
                Volatile.Write(ref postCount, 0);

                window.SetSnapshotCameraForTesting(new LngLat(135.001, 35), 2.1);
                window.SetSnapshotCameraForTesting(new LngLat(135.002, 35), 2.2);
                window.SetSnapshotCameraForTesting(new LngLat(135.003, 35), 2.3);
                for (var attempt = 0; attempt < 100 && Volatile.Read(ref postCount) == 0; attempt++)
                    await Task.Delay(10);
                await Task.Delay(50);
                Assert.Equal(1, Volatile.Read(ref postCount));
                Assert.True(posts.TryDequeue(out var queued));

                window.Close();
                Assert.Equal("ShuttingDown", window.StatusTextForTesting);
                queued();
                Assert.Equal("ShuttingDown", window.StatusTextForTesting);
                Assert.Equal(1, Volatile.Read(ref postCount));
                await window.CloseTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                await CloseSampleWindow(window);
            }
        });

    [Fact]
    public Task A6_ProductionRefreshRetainsOldAcceptedFrameUntilNewFrameCompletes() =>
        RunOnUiThread(async () =>
        {
            var source = new RecordingMvtTileSource(maxZoom: 14, payload: CreateFullTileMvt("land"));
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://example.test/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":{\"stops\":[[2,\"#8132c8\"],[4,\"#f97316\"]]},\"fill-opacity\":1}}]}"u8,
                new StyleBaseLocation("file:///continuity.json"));
            var resources = new RecordingComposedResources(
                source,
                new StyleRuntimeBinding(context, new RecordingAssetResolver()));
            var backend = new RecordingCompositionBackend(resources: resources);
            var window = CreateSampleWindow(backend);
            var presentations = new List<FrameColorSignature>();
            try
            {
                window.Width = 480;
                window.Height = 320;
                window.Show();
                Layout(window, 480, 320);
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));

                // (a) Before refresh: the accepted old pixel and the old
                // public snapshot must be observed together.
                var oldSeen = false;
                ulong oldRevision = 0;
                double oldZoom = 0;
                LngLat oldCenter = default;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    using var frame = await CaptureWindowCheckpointAsync(window);
                    var signature = ClassifyContinuityFrame(frame);
                    if (signature == FrameColorSignature.Old)
                    {
                        presentations.Add(signature);
                        oldRevision = Assert.IsType<ulong>(window.SnapshotRevisionForTesting);
                        oldZoom = Assert.IsType<double>(window.SnapshotZoomForTesting);
                        oldCenter = Assert.IsType<LngLat>(window.SnapshotCenterForTesting);
                        oldSeen = true;
                        break;
                    }

                    await Task.Delay(20);
                }

                Assert.True(oldSeen, "checkpoint (a) did not present the old basemap pixel");
                Assert.Equal(oldRevision, Assert.IsType<ulong>(window.SnapshotRevisionForTesting));
                Assert.Equal(oldZoom, Assert.IsType<double>(window.SnapshotZoomForTesting));
                Assert.Equal(oldCenter, Assert.IsType<LngLat>(window.SnapshotCenterForTesting));

                source.BlockNextFetch();
                window.SetSnapshotCameraForTesting(new LngLat(135.5, 35), 4);
                await source.FetchBlockedForTesting.WaitAsync(TimeSpan.FromSeconds(2));
                var requestedRevision = Assert.IsType<ulong>(window.SnapshotRevisionForTesting);
                Assert.True(requestedRevision > oldRevision);
                Assert.Equal(4, Assert.IsType<double>(window.SnapshotZoomForTesting));

                // (b) The worker is waiting on the source barrier.  Snapshot
                // is already new, while the compositor framebuffer is old.
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, Assert.IsType<ulong>(window.SnapshotRevisionForTesting));
                Assert.Equal(4, Assert.IsType<double>(window.SnapshotZoomForTesting));

                // (c) Ask the production adapter state machine to evaluate an
                // old-generation admission.  It must reject it without
                // replacing the retained compositor frame.
                Assert.True(window.MapForTesting.RejectStaleAdapterFrameForTesting());
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, Assert.IsType<ulong>(window.SnapshotRevisionForTesting));
                Assert.Equal(4, Assert.IsType<double>(window.SnapshotZoomForTesting));

                // (d) Immediately before admitting the new frame, the same
                // old framebuffer must still be visible.
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, Assert.IsType<ulong>(window.SnapshotRevisionForTesting));
                Assert.Equal(4, Assert.IsType<double>(window.SnapshotZoomForTesting));

                source.ReleaseFetches();
                // (e) Once the worker completes and the new frame is admitted,
                // the requested snapshot remains stable and the new pixel is
                // visible.  Every intermediate capture is also checked to be
                // exactly old or new; blank/intermediate images fail here.
                var acceptedNew = false;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    using var frame = await CaptureWindowCheckpointAsync(window);
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    if (signature == FrameColorSignature.New)
                    {
                        acceptedNew = true;
                        break;
                    }
                    Assert.Equal(FrameColorSignature.Old, signature);
                    await Task.Delay(10);
                }
                Assert.True(acceptedNew);
                Assert.Equal(requestedRevision, Assert.IsType<ulong>(window.SnapshotRevisionForTesting));
                Assert.Equal(4, Assert.IsType<double>(window.SnapshotZoomForTesting));
                Assert.All(presentations, signature =>
                    Assert.True(signature is FrameColorSignature.Old or FrameColorSignature.New));
            }
            finally
            {
                source.ReleaseFetches();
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
            // Fixed layout (for example, placing the map control and a status
            // line in a grid) is allowed. Visuals created per tile or per item
            // are not: every child added must be a single field.
            Assert.DoesNotMatch(@"Children\.(?!Add\(_[A-Za-z][A-Za-z0-9]*\))", text);
            Assert.DoesNotContain("pendingMapResult", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SkiaSharp", text, StringComparison.Ordinal);
            Assert.DoesNotContain("FetchAsync(tile", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SpriteDuplicateWarningIsCountedWithoutChangingSummaryFormat()
    {
        var sink = new SampleDiagnosticSink();
        sink.Report(new RuntimeDiagnosticEventForTests(new StyleDiagnostic(
            StyleErrorCode.DuplicateProperty, "sprite",
            "Duplicate sprite names were replaced by later entries (count: 1).",
            RecoveryScope.Property, DiagnosticDisposition.DefaultProperty)).Value);
        Assert.Equal("Symbol/DuplicateProperty/1", sink.FormatSummary());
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
        Action<Action>? dispatcherPost = null,
        Action? hitTestObserver = null,
        double zoom = 2,
        bool showOverlays = false) =>
        new(
            new SampleOptions("style.json", "map.pmtiles", "source", 135, 35, zoom,
                ShowOverlays: showOverlays),
            usageError: null,
            compositionBackend: backend,
            dispatcherPost: dispatcherPost,
            hitTestObserver: hitTestObserver);

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static void RaisePointerMove(
        global::Avalonia.Input.IInputElement source,
        global::Avalonia.Input.IPointer pointer,
        Point position) =>
        source.RaiseEvent(new global::Avalonia.Input.PointerEventArgs(
            global::Avalonia.Input.InputElement.PointerMovedEvent,
            source,
            pointer,
            (Visual)source,
            position,
            1,
            global::Avalonia.Input.PointerPointProperties.None,
            global::Avalonia.Input.KeyModifiers.None));

    private static void RaisePointerPress(
        global::Avalonia.Input.IInputElement source,
        global::Avalonia.Input.IPointer pointer,
        Point position) =>
        source.RaiseEvent(new global::Avalonia.Input.PointerPressedEventArgs(
            source,
            pointer,
            (Visual)source,
            position,
            1,
            new global::Avalonia.Input.PointerPointProperties(
                global::Avalonia.Input.RawInputModifiers.LeftMouseButton,
                global::Avalonia.Input.PointerUpdateKind.LeftButtonPressed),
            global::Avalonia.Input.KeyModifiers.None,
            1));

    private static void RaisePointerRelease(
        global::Avalonia.Input.IInputElement source,
        global::Avalonia.Input.IPointer pointer,
        Point position) =>
        source.RaiseEvent(new global::Avalonia.Input.PointerReleasedEventArgs(
            source,
            pointer,
            (Visual)source,
            position,
            2,
            global::Avalonia.Input.PointerPointProperties.None,
            global::Avalonia.Input.KeyModifiers.None,
            global::Avalonia.Input.MouseButton.Left));

    private static async Task<InjectedCapture> CaptureInjectedFrameAsync(
        MainWindow window,
        int windowWidth,
        int windowHeight,
        double deviceScale,
        bool provideOverlayFeature = true)
    {
        await VisualHookGate.WaitAsync();
        try
        {
            const System.Reflection.BindingFlags instance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags statics = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var packetProperty = typeof(MapControl).GetProperty("CompositionPacketForTesting", instance)!;
            object? packet = null;
            // Layout/status can finish during the first headless paint. Prepare
            // a synchronized viewport before allocating the injected canvas;
            // never compare a new packet against an earlier status-derived size.
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ForceHeadlessPaint(window, window.MapForTesting, windowWidth, windowHeight);
                using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                packet = packetProperty.GetValue(window.MapForTesting);
                var position = packet?.GetType().GetProperty("Position")!.GetValue(packet);
                var logicalSize = position?.GetType().GetProperty("LogicalSize")!.GetValue(position);
                if (logicalSize is SizeD size && size.Width == window.SnapshotViewportWidthForTesting
                    && size.Height == window.SnapshotViewportHeightForTesting
                    && size.Width == window.MapForTesting.Bounds.Width && size.Height == window.MapForTesting.Bounds.Height) break;
                packet = null;
                await Task.Delay(10);
            }
            Assert.NotNull(packet);
            var viewportWidth = Assert.IsType<double>(window.SnapshotViewportWidthForTesting);
            var viewportHeight = Assert.IsType<double>(window.SnapshotViewportHeightForTesting);
            Assert.Equal(deviceScale, Assert.IsType<double>(window.SnapshotDeviceScaleForTesting));
            var logicalWidth = checked((int)viewportWidth);
            var logicalHeight = checked((int)viewportHeight);
            Assert.Equal(viewportWidth, logicalWidth);
            Assert.Equal(viewportHeight, logicalHeight);
            var feature = new InjectedSkiaFeature(logicalWidth, logicalHeight, deviceScale);
            var stages = new List<string>();
            var frameMatrices = new List<(SKMatrix Matrix, SKRectI Clip, bool AfterBeginFrame)>();
            var overlayMatrices = new List<(SKMatrix Matrix, SKRectI Clip)>();
            var rendererType = typeof(MapControl).Assembly.GetType("Mosaica.UI.Avalonia.PresentationRenderer")!;
            var mapHook = rendererType.GetProperty("AfterMapForTesting", statics)!;
            var previousMapHook = mapHook.GetValue(null);
            var hosting = System.Reflection.Assembly.Load("Mosaica.Hosting.Skia");
            var overlayType = hosting.GetType("Mosaica.Hosting.Skia.SkiaOverlayRenderer")!;
            var overlayHooks = overlayType.GetProperty("HooksForTesting", statics)!;
            var previousOverlayHooks = overlayHooks.GetValue(null);
            try
            {
                // Drive a pure handler with the real sample's ready packet, not
                // the old independent map/overlay operations. Reflection keeps
                // this test assembly from acquiring a new production friend API.
                var handlerType = typeof(MapControl).Assembly.GetType("Mosaica.UI.Avalonia.PresentationHandler")!;
                var drawnType = typeof(MapControl).Assembly.GetType("Mosaica.UI.Avalonia.PresentationDrawn")!;
                var callbackType = typeof(Action<>).MakeGenericType(drawnType);
                var parameter = System.Linq.Expressions.Expression.Parameter(drawnType);
                var callback = System.Linq.Expressions.Expression.Lambda(callbackType,
                    System.Linq.Expressions.Expression.Empty(), parameter).Compile();
                var handler = Activator.CreateInstance(handlerType, callback)!;
                var messageType = typeof(MapControl).Assembly.GetType("Mosaica.UI.Avalonia.PresentationMessage")!;
                var stamp = packet.GetType().GetProperty("Stamp")!.GetValue(packet);
                var message = Activator.CreateInstance(messageType, stamp, packet, false)!;
                handlerType.GetMethod("Apply", instance)!.Invoke(handler, [message]);
                mapHook.SetValue(null, (Action)(() =>
                {
                    stages.Add("map-labels");
                    frameMatrices.Add((feature.Matrix, feature.Clip, false));
                }));
                var hooks = Activator.CreateInstance(hosting.GetType("Mosaica.Hosting.Skia.SkiaOverlayRendererTestHooks")!)!;
                hooks.GetType().GetProperty("BeforeDraw", instance)!.SetValue(hooks,
                    (Action<string, SKPath, SKPaint>)((_, _, _) =>
                    {
                        stages.Add("overlay");
                        overlayMatrices.Add((feature.Matrix, feature.Clip));
                    }));
                overlayHooks.SetValue(null, hooks);
                var successful = handlerType.GetMethod("RenderWithFeature", instance)!
                    .Invoke(handler, [provideOverlayFeature ? feature : null]);
                Assert.Equal(provideOverlayFeature, successful);
                Assert.Equal(0, feature.ActiveLeases);
                var bitmap = feature.SnapshotAfterLeasesReleased();
                feature.Dispose();
                return new InjectedCapture(
                    bitmap,
                    feature,
                    stages,
                    frameMatrices,
                    overlayMatrices,
                    logicalWidth,
                    logicalHeight,
                    deviceScale);
            }
            catch
            {
                feature.Dispose();
                throw;
            }
            finally
            {
                mapHook.SetValue(null, previousMapHook);
                overlayHooks.SetValue(null, previousOverlayHooks);
            }
        }
        finally
        {
            VisualHookGate.Release();
        }
    }

    private static void ForceHeadlessPaint(
        Window window,
        Visual dirtyVisual,
        int logicalWidth,
        int logicalHeight)
    {
        var renderer = typeof(TopLevel).GetProperty(
                "Renderer",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(window)!;
        renderer.GetType().GetMethod(
                "Resized",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null,
                [typeof(Size)],
                modifiers: null)!
            .Invoke(renderer, [new Size(logicalWidth, logicalHeight)]);
        renderer.GetType().GetMethod(
                "AddDirty",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null,
                [typeof(Visual)],
                modifiers: null)!
            .Invoke(renderer, [dirtyVisual]);
        renderer.GetType().GetMethod(
                "Paint",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null,
                [typeof(Rect)],
                modifiers: null)!
            .Invoke(renderer, [new Rect(0, 0, logicalWidth, logicalHeight)]);
    }

    private static bool ContainsOpaqueColor(SKBitmap bitmap, SKColor expected)
    {
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            if (bitmap.GetPixel(x, y) == expected) return true;
        }

        return false;
    }

    private static async Task<SKBitmap> CaptureWindowCheckpointAsync(MainWindow window)
    {
        // A dispatcher fence followed by a compositor tick makes the
        // checkpoint deterministic without dirtying the visual or forcing a
        // fresh surface/replay of a retained operation.
        await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
        await Task.Delay(10);
        using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
        Assert.NotNull(frame);
        var scale = Assert.IsType<double>(window.SnapshotDeviceScaleForTesting);
        Assert.True(double.IsFinite(scale) && scale > 0);
        var logicalWidth = Assert.IsType<double>(window.SnapshotViewportWidthForTesting);
        var logicalHeight = Assert.IsType<double>(window.SnapshotViewportHeightForTesting);
        Assert.Equal(logicalWidth, window.MapForTesting.Bounds.Width);
        Assert.Equal(logicalHeight, window.MapForTesting.Bounds.Height);
        Assert.Equal(checked((int)Math.Round(window.ClientSize.Width * scale)), frame!.PixelSize.Width);
        Assert.Equal(checked((int)Math.Round(window.ClientSize.Height * scale)), frame.PixelSize.Height);
        return DecodeBitmap(frame);
    }

    private static SKBitmap DecodeBitmap(WriteableBitmap frame)
    {
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return SKBitmap.Decode(stream)
            ?? throw new InvalidDataException("Headless window frame did not decode as PNG.");
    }

    private enum FrameColorSignature
    {
        Old,
        New,
        Invalid,
    }

    private static FrameColorSignature ClassifyContinuityFrame(SKBitmap bitmap)
    {
        var hasOld = ContainsOpaqueColor(bitmap, new SKColor(129, 50, 200, 255));
        var hasNew = ContainsOpaqueColor(bitmap, new SKColor(249, 115, 22, 255));
        if (!hasOld && !hasNew)
        {
            var nearOld = ContainsOpaqueColor(bitmap, new SKColor(129, 50, 200, 254));
            var nearNew = ContainsOpaqueColor(bitmap, new SKColor(249, 115, 22, 254));
            hasOld = nearOld;
            hasNew = nearNew;
        }
        return (hasOld, hasNew) switch
        {
            (true, false) => FrameColorSignature.Old,
            (false, true) => FrameColorSignature.New,
            _ => FrameColorSignature.Invalid,
        };
    }

    private static byte[] CreateFullTileMvt(string layerName)
    {
        var geometry = new uint[]
        {
            MvtCommand(1, 1), MvtZigZag(1), MvtZigZag(1),
            MvtCommand(2, 3), MvtZigZag(510), MvtZigZag(0),
            MvtZigZag(0), MvtZigZag(510), MvtZigZag(-510), MvtZigZag(0),
            MvtCommand(7, 1),
        };
        var packed = new List<byte>();
        foreach (var value in geometry) WriteMvtVarint(packed, value);
        var feature = new List<byte>();
        WriteMvtTag(feature, 3, 0);
        WriteMvtVarint(feature, 3);
        WriteMvtTag(feature, 4, 2);
        WriteMvtBytes(feature, packed.ToArray());
        var layer = new List<byte>();
        WriteMvtTag(layer, 1, 2);
        WriteMvtBytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        WriteMvtTag(layer, 2, 2);
        WriteMvtBytes(layer, feature.ToArray());
        WriteMvtTag(layer, 5, 0);
        WriteMvtVarint(layer, 512);
        WriteMvtTag(layer, 15, 0);
        WriteMvtVarint(layer, 2);
        var tile = new List<byte>();
        WriteMvtTag(tile, 3, 2);
        WriteMvtBytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static uint MvtCommand(uint id, uint count) => (count << 3) | id;
    private static uint MvtZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void WriteMvtTag(List<byte> output, int field, int wireType) =>
        WriteMvtVarint(output, (uint)((field << 3) | wireType));
    private static void WriteMvtBytes(List<byte> output, byte[] value)
    {
        WriteMvtVarint(output, (uint)value.Length);
        output.AddRange(value);
    }
    private static void WriteMvtVarint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }
        output.Add((byte)value);
    }

    private sealed class InjectedCapture : IDisposable
    {
        private static readonly SKColor Sentinel = new(171, 37, 211, 255);
        private readonly InjectedSkiaFeature _feature;
        private readonly IReadOnlyList<(SKMatrix Matrix, SKRectI Clip, bool AfterBeginFrame)> _frameMatrices;
        private readonly IReadOnlyList<(SKMatrix Matrix, SKRectI Clip)> _overlayMatrices;
        private readonly int _logicalWidth;
        private readonly int _logicalHeight;
        private readonly double _deviceScale;

        internal InjectedCapture(
            SKBitmap bitmap,
            InjectedSkiaFeature feature,
            IReadOnlyList<string> stages,
            IReadOnlyList<(SKMatrix Matrix, SKRectI Clip, bool AfterBeginFrame)> frameMatrices,
            IReadOnlyList<(SKMatrix Matrix, SKRectI Clip)> overlayMatrices,
            int logicalWidth,
            int logicalHeight,
            double deviceScale)
        {
            Bitmap = bitmap;
            _feature = feature;
            Stages = stages.ToList();
            _frameMatrices = frameMatrices.ToList();
            _overlayMatrices = overlayMatrices.ToList();
            _logicalWidth = logicalWidth;
            _logicalHeight = logicalHeight;
            _deviceScale = deviceScale;
        }

        internal SKBitmap Bitmap { get; }
        internal List<string> Stages { get; }
        internal int LeaseCount => _feature.LeaseCount;
        internal int OverlayMatrixCount => _overlayMatrices.Count;
        internal bool IsOnlySentinel
        {
            get
            {
                for (var y = 0; y < Bitmap.Height; y++)
                for (var x = 0; x < Bitmap.Width; x++)
                {
                    if (Bitmap.GetPixel(x, y) != Sentinel) return false;
                }

                return true;
            }
        }

        internal static InjectedCapture CreateWithoutRender(
            int logicalWidth,
            int logicalHeight,
            double deviceScale)
        {
            var feature = new InjectedSkiaFeature(logicalWidth, logicalHeight, deviceScale);
            var bitmap = feature.SnapshotAfterLeasesReleased();
            feature.Dispose();
            return new InjectedCapture(
                bitmap,
                feature,
                [],
                [],
                [],
                logicalWidth,
                logicalHeight,
                deviceScale);
        }

        internal void AssertFidelity()
        {
            Assert.Equal(checked((int)(_logicalWidth * _deviceScale)), Bitmap.Width);
            Assert.Equal(checked((int)(_logicalHeight * _deviceScale)), Bitmap.Height);
            Assert.NotEmpty(_feature.LeaseSnapshots);
            Assert.True(_overlayMatrices.Count > 0,
                $"overlay matrices missing; stages={string.Join(',', Stages)} leases={_feature.LeaseCount}");
            foreach (var (matrix, clip) in _feature.LeaseSnapshots)
                AssertMatrixAndClip(matrix, clip, _deviceScale, Bitmap.Width, Bitmap.Height);
            foreach (var (matrix, clip, _) in _frameMatrices)
                AssertMatrixAndClip(matrix, clip, _deviceScale, Bitmap.Width, Bitmap.Height);
            foreach (var (matrix, clip) in _overlayMatrices)
                AssertMatrixAndClip(matrix, clip, _deviceScale, Bitmap.Width, Bitmap.Height);
            Assert.Equal(0, _feature.ActiveLeases);
            Assert.Equal(_feature.LeaseCount, _feature.LeaseDisposeCount);
            Assert.Equal(1, _feature.LeaseCount); // one native lease covers this packet's map and overlay
            Assert.Equal(1, _feature.FeatureDisposeCount);
            Assert.Equal(1, _feature.SurfaceDisposeCount);
        }

        private static void AssertMatrixAndClip(
            SKMatrix matrix,
            SKRectI clip,
            double deviceScale,
            int physicalWidth,
            int physicalHeight)
        {
            Assert.Equal((float)deviceScale, matrix.ScaleX, 5);
            Assert.Equal((float)deviceScale, matrix.ScaleY, 5);
            Assert.Equal(0, matrix.TransX, 5);
            Assert.Equal(0, matrix.TransY, 5);
            Assert.Equal(new SKRectI(0, 0, physicalWidth, physicalHeight), clip);
        }

        public void Dispose() => Bitmap.Dispose();
    }

    private sealed class InjectedSkiaFeature : ISkiaSharpApiLeaseFeature, IDisposable
    {
        private static readonly SKColor Sentinel = new(171, 37, 211, 255);
        private readonly SKSurface _surface;
        private int _disposed;

        internal InjectedSkiaFeature(int logicalWidth, int logicalHeight, double deviceScale)
        {
            var physicalWidth = checked((int)(logicalWidth * deviceScale));
            var physicalHeight = checked((int)(logicalHeight * deviceScale));
            Assert.Equal(logicalWidth * deviceScale, physicalWidth);
            Assert.Equal(logicalHeight * deviceScale, physicalHeight);
            _surface = SKSurface.Create(new SKImageInfo(physicalWidth, physicalHeight))
                ?? throw new InvalidOperationException("Unable to create injected raster surface.");
            _surface.Canvas.Clear(Sentinel);
            _surface.Canvas.Scale((float)deviceScale);
        }

        internal int ActiveLeases { get; private set; }
        internal int LeaseCount { get; private set; }
        internal int LeaseDisposeCount { get; private set; }
        internal int FeatureDisposeCount { get; private set; }
        internal int SurfaceDisposeCount { get; private set; }
        internal SKMatrix Matrix => _surface.Canvas.TotalMatrix;
        internal SKRectI Clip => _surface.Canvas.DeviceClipBounds;
        internal List<(SKMatrix Matrix, SKRectI Clip)> LeaseSnapshots { get; } = [];

        public ISkiaSharpApiLease Lease()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            LeaseCount++;
            ActiveLeases++;
            LeaseSnapshots.Add((_surface.Canvas.TotalMatrix, _surface.Canvas.DeviceClipBounds));
            return new InjectedSkiaLease(this);
        }

        internal SKBitmap SnapshotAfterLeasesReleased()
        {
            Assert.Equal(0, ActiveLeases);
            using var image = _surface.Snapshot();
            return SKBitmap.FromImage(image);
        }

        private void ReleaseLease()
        {
            ActiveLeases--;
            LeaseDisposeCount++;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Assert.Equal(0, ActiveLeases);
            FeatureDisposeCount++;
            _surface.Dispose();
            SurfaceDisposeCount++;
        }

        private sealed class InjectedSkiaLease : ISkiaSharpApiLease
        {
            private InjectedSkiaFeature? _owner;

            internal InjectedSkiaLease(InjectedSkiaFeature owner) => _owner = owner;

            public SKCanvas SkCanvas => _owner!._surface.Canvas;
            public GRContext? GrContext => null;
            public SKSurface SkSurface => _owner!._surface;
            public double CurrentOpacity => 1;
            public ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformGraphicsApi() => null;

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.ReleaseLease();
            }
        }
    }

    private static async Task CloseSampleWindow(MainWindow window)
    {
        if (window.CloseTaskForTesting is null)
        {
            window.Close();
        }

        if (window.CloseTaskForTesting is { } closeTask)
        {
            await closeTask.WaitAsync(WindowFixtureTimeout);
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
            var context = runtimeBinding?.Context ?? StyleDocumentContext.Load(
                "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://example.test/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
                new StyleBaseLocation("file:///sample.json"));
            Style = context.Style;
            Source = source ?? new RecordingMvtTileSource(maxZoom: 14);
            RuntimeBinding = runtimeBinding ?? new StyleRuntimeBinding(context, new RecordingAssetResolver());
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

        public Task CommitAsync(ISampleMapCommitTarget target, SampleOptions options)
        {
            CommitCount++;
            LastCommittedZoomForTesting = options.Zoom;
            return target.CommitAsync(
                SampleMapResources.CreateCanonicalCommitForTesting(Source!, RuntimeBinding!, options));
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
        private TaskCompletionSource? _fetchBlocked;
        private TaskCompletionSource? _fetchRelease;
        private readonly byte[]? _payload;

        internal RecordingMvtTileSource(int maxZoom, byte[]? payload = null)
        {
            _payload = payload;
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

        internal Task FetchBlockedForTesting
        {
            get
            {
                lock (_gate) return _fetchBlocked?.Task
                    ?? throw new InvalidOperationException("No fetch barrier is armed.");
            }
        }

        internal void BlockNextFetch()
        {
            lock (_gate)
            {
                if (_fetchRelease is not null) throw new InvalidOperationException("A fetch barrier is already armed.");
                _fetchBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _fetchRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal void ReleaseFetches()
        {
            TaskCompletionSource? release;
            lock (_gate)
            {
                release = _fetchRelease;
                _fetchRelease = null;
                _fetchBlocked = null;
            }
            release?.TrySetResult();
        }

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? release = null;
            lock (_gate)
            {
                _fetches.Add(tile);
                if (_fetchRelease is not null)
                {
                    _fetchBlocked!.TrySetResult();
                    release = _fetchRelease.Task;
                }
            }
            if (release is not null) await release.WaitAsync(cancellationToken);
            return _payload is null
                ? MvtFetchResult.FromNoData(tile, NoDataReason.Empty)
                : MvtFetchResult.FromData(tile, _payload);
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

        public Task CommitAsync(SampleCanonicalCommit commit)
        {
            _events.Add("commit");
            ThrowIf("commit");
            return Task.CompletedTask;
        }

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
