using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class P9PerformanceClosureTests
{
    [Fact]
    public void A4_OverlayOnlyReusesUnchangedProjectionAndUpdatesPixelAndHit()
    {
        var evidence = RunOverlaySequence();

        Assert.Equal(2, evidence.Initial.Projection.ProjectedItemCount);
        Assert.Equal(0, evidence.Initial.Projection.ReusedItemCount);
        Assert.Equal(2, evidence.Updated.Projection.ProjectedItemCount);
        Assert.Equal(1, evidence.Updated.Projection.ReusedItemCount);
        Assert.Equal(1, evidence.Updated.Projection.MarkerProjectionCount);
        Assert.Equal(evidence.Initial.SurfaceIdentity, evidence.Updated.SurfaceIdentity);
        Assert.NotEqual(0, evidence.Initial.SurfaceIdentity);
        Assert.NotEqual(evidence.Initial.Pixels.Digest, evidence.Updated.Pixels.Digest);
        Assert.Equal("updated", evidence.Updated.HitId);
        Assert.True(evidence.Initial.Resources.DrawSubmits > 0);
        Assert.True(evidence.Updated.Resources.DrawSubmits > 0);
        Assert.Equal(
            evidence.Initial.Resources.PaintCreates + evidence.Initial.Resources.ScratchPathCreates,
            evidence.Initial.Resources.CleanupAttempts);
        Assert.Equal(
            evidence.Updated.Resources.PaintCreates + evidence.Updated.Resources.ScratchPathCreates,
            evidence.Updated.Resources.CleanupAttempts);
        Assert.Equal(0, evidence.Initial.Resources.CleanupFailures);
        Assert.Equal(0, evidence.Updated.Resources.CleanupFailures);
    }

    [Fact]
    public void A5_DiagnosticsOffPreservesOverlayPixelsAndDoesNotInvokeCallbacks()
    {
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var viewport = new MapViewport(80, 80, 1);
        var marker = new MapMarker("marker", AtScreen(30, 30, camera, viewport),
            new MapOverlayColor(220, 40, 70, 255), 12);
        var snapshot = Snapshot([marker], camera, viewport);
        var callbackCount = 0;
        var noDiagnostics = RenderOverlay(snapshot, camera, viewport, null, null);
        var withDiagnostics = RenderOverlay(
            snapshot,
            camera,
            viewport,
            new SkiaOverlayRendererTestHooks { ResourceDiagnosticsObserved = _ => callbackCount++ },
            _ => { });

        Assert.Equal(noDiagnostics.Pixels.Digest, withDiagnostics.Pixels.Digest);
        Assert.Equal(0, noDiagnostics.CallbackCount);
        Assert.Equal(1, callbackCount);
        Assert.Equal(1, withDiagnostics.CallbackCount);
    }

    [Fact]
    public void A6_ClosureFormatterRetainsRawScopesEnvironmentAndBlockingDelta()
    {
        var samples = new[]
        {
            new RawSample("cold", 1.25, 64, "process-global"),
            new RawSample("warm", 0.75, 32, "current-thread"),
            new RawSample("camera-only", 0.50, 16, "process-global"),
            new RawSample("overlay-only", 0.80, 24, "current-thread"),
        };
        var report = FormatClosureReport(samples, new EnvironmentEvidence(
            "synthetic-os", "synthetic-arch", 8, false, 1234, "normal", "affinity", "ac", "runtime", "net10.0", "10.0.302"),
            "blockingDelta=cold(fetch=3,prepare=2);warm(fetch=0,prepare=0);camera(fetch=0,prepare=0)");

        foreach (var value in new[]
                 {
                     "operation=cold", "operation=warm", "operation=camera-only", "operation=overlay-only",
                     "sampleCount=4", "scope=current-thread", "scope=process-global", "rawElapsedMs=",
                     "rawAllocatedBytes=", "os=synthetic-os", "architecture=synthetic-arch", "processors=8",
                     "serverGC=False", "stopwatchFrequency=1234", "processPriority=normal", "affinity=affinity",
                     "power=ac", "runtime=runtime", "targetFramework=net10.0", "configuredSdk=10.0.302",
                     "blockingDelta=cold(fetch=3,prepare=2);warm(fetch=0,prepare=0);camera(fetch=0,prepare=0)",
                     "informational=true",
                 })
        {
            Assert.Contains(value, report, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("allocationRatio", report, StringComparison.Ordinal);
    }


    [Fact]
    public void A8_ClosureTestHasParallelBoundaryAndNoInternalOverlayPlanReference()
    {
        var source = File.ReadAllText(Path.Combine(
            Root(), "tests", "Mosaica.Hosting.Skia.Tests", "P9PerformanceClosureTests.cs"));
        Assert.Contains("[Collection(\"MultiSourceMapSessionSerial\")]", source, StringComparison.Ordinal);
        Assert.Contains("SkiaOverlayRenderer.Render(surface", source, StringComparison.Ordinal);
        var forbidden = string.Concat("using ", "Mosaica.", "Control.", "Projected");
        Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
    }


    private static OverlaySequenceEvidence RunOverlaySequence()
    {
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var viewport = new MapViewport(100, 80, 1);
        var first = new MapMarker("stable", AtScreen(20, 20, camera, viewport), new MapOverlayColor(30, 120, 230, 255), 12);
        var second = new MapMarker("updated", AtScreen(50, 20, camera, viewport), new MapOverlayColor(230, 80, 30, 255), 12);
        var model = new MapModel(new SnapshotAdapter(), camera, viewport);
        try
        {
            model.ReplaceOverlays([first, second]);
            var initialSnapshot = model.Snapshot;
            using var surface = SkiaRenderSurface.CreateOwned(
                new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
            var initial = RenderOverlayOnSurface(
                initialSnapshot, camera, viewport, surface, new SkiaOverlayRendererTestHooks(), _ => { });

            var replacement = new MapMarker("updated", AtScreen(65, 55, camera, viewport), new MapOverlayColor(40, 220, 90, 255), 12);
            model.UpdateOverlay(replacement);
            var updatedSnapshot = model.Snapshot;
            var updated = RenderOverlayOnSurface(
                updatedSnapshot, camera, viewport, surface, new SkiaOverlayRendererTestHooks(), _ => { });
            var hit = updatedSnapshot.HitTest(new ScreenPoint(65, 55))?.Id;

            return new OverlaySequenceEvidence(
                "public MapModel snapshot + SkiaOverlayRenderer",
                initial,
                updated with { HitId = hit });
        }
        finally
        {
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static OverlayRenderEvidence RenderOverlay(
        MapSnapshot snapshot,
        MapCamera camera,
        MapViewport viewport,
        SkiaOverlayRendererTestHooks? hooks,
        Action<SkiaOverlayProjectionDiagnosticsSnapshot>? projectionObserver)
    {
        using var surface = SkiaRenderSurface.CreateOwned(
            new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        return RenderOverlayOnSurface(snapshot, camera, viewport, surface, hooks, projectionObserver);
    }

    private static OverlayRenderEvidence RenderOverlayOnSurface(
        MapSnapshot snapshot,
        MapCamera camera,
        MapViewport viewport,
        SkiaRenderSurface surface,
        SkiaOverlayRendererTestHooks? hooks,
        Action<SkiaOverlayProjectionDiagnosticsSnapshot>? projectionObserver)
    {
        var diagnostics = (SkiaOverlayProjectionDiagnosticsSnapshot?)null;
        var resources = (SkiaOverlayResourceDiagnosticsSnapshot?)null;
        var callbackCount = 0;
        var previousHooks = SkiaOverlayRenderer.HooksForTesting;
        var previousProjection = SkiaOverlayRenderer.ProjectionDiagnosticsForTesting;
        try
        {
            if (hooks is not null)
            {
                var resourceCallback = hooks.ResourceDiagnosticsObserved;
                hooks.ResourceDiagnosticsObserved = value =>
                {
                    resources = value;
                    resourceCallback?.Invoke(value);
                    callbackCount++;
                };
            }

            SkiaOverlayRenderer.HooksForTesting = hooks;
            SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = value =>
            {
                diagnostics = value;
                projectionObserver?.Invoke(value);
            };
            surface.Canvas.Clear(SKColors.Transparent);
            SkiaOverlayRenderer.Render(surface, ToViewport(camera, viewport), snapshot);
            return new OverlayRenderEvidence(
                CapturePixels(surface),
                diagnostics ?? default,
                resources ?? default,
                callbackCount,
                null,
                RuntimeHelpers.GetHashCode(surface));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = previousHooks;
            SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = previousProjection;
        }
    }

    private static MapSnapshot Snapshot(IReadOnlyList<MapOverlay> overlays, MapCamera camera, MapViewport viewport)
    {
        var model = new MapModel(new SnapshotAdapter(), camera, viewport);
        try
        {
            model.ReplaceOverlays(overlays);
            return model.Snapshot;
        }
        finally
        {
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static ViewportSnapshot ToViewport(MapCamera camera, MapViewport viewport) =>
        new(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));

    private static LngLat AtScreen(double x, double y, MapCamera camera, MapViewport viewport)
    {
        var projector = new ScreenProjector(ToViewport(camera, viewport));
        return WebMercator.Unproject(projector.Unproject(new ScreenPoint(x, y)));
    }

    private static SurfacePixels CapturePixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        ulong digest = 14_695_981_039_346_656_037UL;
        var nonTransparent = 0;
        const ulong prime = 1_099_511_628_211UL;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var color = pixels!.GetPixelColor(x, y);
                digest = unchecked((digest ^ (uint)color) * prime);
                if (color.Alpha != 0) nonTransparent++;
            }
        }
        return new SurfacePixels(digest, nonTransparent, image.Width, image.Height);
    }

    private static string FormatClosureReport(
        IReadOnlyList<RawSample> samples,
        EnvironmentEvidence environment,
        string blockingDelta)
    {
        var builder = new StringBuilder();
        builder.AppendLine("P9-8 closure informational=true");
        builder.AppendLine($"sampleCount={samples.Count}");
        foreach (var group in samples.GroupBy(static value => value.Operation, StringComparer.Ordinal))
        {
            foreach (var sample in group)
            {
                builder.AppendLine($"operation={sample.Operation};scope={sample.Scope};rawElapsedMs={sample.ElapsedMs.ToString("F4", CultureInfo.InvariantCulture)};rawAllocatedBytes={sample.AllocatedBytes}");
            }
        }
        builder.AppendLine($"blockingDelta={blockingDelta}");
        builder.AppendLine($"environment: os={environment.Os};architecture={environment.Architecture};processors={environment.Processors};serverGC={environment.ServerGC};stopwatchFrequency={environment.StopwatchFrequency};processPriority={environment.ProcessPriority};affinity={environment.Affinity};power={environment.Power};runtime={environment.Runtime};targetFramework={environment.TargetFramework};configuredSdk={environment.ConfiguredSdk}");
        return builder.ToString();
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Mosaica solution root was not found.");
    }


    private readonly record struct SurfacePixels(ulong Digest, int NonTransparentPixels, int Width, int Height);
    private readonly record struct RawSample(string Operation, double ElapsedMs, long AllocatedBytes, string Scope);
    private readonly record struct EnvironmentEvidence(
        string Os, string Architecture, int Processors, bool ServerGC, long StopwatchFrequency,
        string ProcessPriority, string Affinity, string Power, string Runtime, string TargetFramework, string ConfiguredSdk)
    {
        internal static EnvironmentEvidence Capture() => new(
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC,
            Stopwatch.Frequency,
            Process.GetCurrentProcess().PriorityClass.ToString(),
            "unmeasured",
            OperatingSystem.IsWindows() ? "unknown" : "not-windows",
            RuntimeInformation.FrameworkDescription,
            typeof(P9PerformanceClosureTests).Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName ?? "unknown",
            "10.0.302");
    }

    private readonly record struct OverlayRenderEvidence(
        SurfacePixels Pixels,
        SkiaOverlayProjectionDiagnosticsSnapshot Projection,
        SkiaOverlayResourceDiagnosticsSnapshot Resources,
        int CallbackCount,
        string? HitId,
        int SurfaceIdentity);

    private readonly record struct OverlaySequenceEvidence(string Owner, OverlayRenderEvidence Initial, OverlayRenderEvidence Updated);

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<Mosaica.Control.MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<Mosaica.Control.MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }


}
