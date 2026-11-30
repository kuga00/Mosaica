using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Mosaica.Control;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.UI.Wpf.RuntimeHarness;
using Mosaica.UI.Wpf;

namespace Mosaica.UI.Wpf.Tests;

public sealed class WpfInputAndLifetimeTests
{
    private const uint WmClose = 0x0010;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendWindowMessage(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void A1_WpfAssemblyHasNoExportedTypesAndOnlyExactTestHarnessFriends()
    {
        var assembly = typeof(WpfMapControl).Assembly;
        var projectPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Mosaica.UI.Wpf", "Mosaica.UI.Wpf.csproj"));
        var project = File.ReadAllText(projectPath);
        Assert.Contains("<IsPackable>false</IsPackable>", project, StringComparison.Ordinal);
        Assert.Contains("<IsPublishable>false</IsPublishable>", project, StringComparison.Ordinal);
        Assert.Empty(assembly.GetExportedTypes());
        Assert.Equal(
            new[] { "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.Tests" },
            assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(static attribute => attribute.AssemblyName)
                .Order(StringComparer.Ordinal));
        Assert.DoesNotContain(assembly.GetTypes(), static type => type.IsPublic || type.IsNestedPublic);
    }

    [Fact]
    public void A1_WpfProofUsesSharedRendererAndNoShapeOrEncodedImagePath()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source = string.Join('\n', Directory.GetFiles(Path.Combine(root, "src", "Mosaica.UI.Wpf"), "*.cs")
            .Select(File.ReadAllText));
        Assert.Contains("MultiSourceMapFrame", source, StringComparison.Ordinal);
        Assert.Contains("SkiaOverlayRenderer", source, StringComparison.Ordinal);
        Assert.Contains("MultiSourceBranchBinding.Create", source, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Reflection", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetMethods(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MethodInfo.Invoke", source, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Windows.Shapes", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PngBitmapEncoder", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BitmapImage", source, StringComparison.Ordinal);
    }

    [Fact]
    public void A5_PhysicalSizeRejectsNonFiniteInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WpfSkiaBackBuffer.PhysicalSize(new SizeD(1, 1), double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => WpfSkiaBackBuffer.PhysicalSize(new SizeD(1, 1), double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => WpfSkiaBackBuffer.PhysicalSize(new SizeD(1, 1), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WpfSkiaBackBuffer.PhysicalSize(new SizeD(1, 1), -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WpfSkiaBackBuffer.PhysicalSize(new SizeD(double.MaxValue, 1), 2));
    }

    [Theory]
    [InlineData(2, 1, 2.25)]
    [InlineData(2, -1, 1.75)]
    [InlineData(2, 0, 2)]
    [InlineData(29.9, 1, 30)]
    [InlineData(0.125, -1, 0)]
    public void A5_SteppedWheelUsesCoreBounds(double current, int steps, double expected)
    {
        Assert.Equal(expected, MapWheelStepCamera.Zoom(current, steps));
    }

    [Theory]
    [InlineData(1.25, 1.25)]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    public void A5_DpiScaleNormalizesFinitePositiveValues(double input, double expected)
    {
        Assert.Equal(expected, WpfMapControl.NormalizeDpiScaleForTesting(input));
    }

    [Fact]
    public void A5_RuntimeProofExercisesSourceOverzoom()
    {
        Assert.True(WpfHarnessSupervisor.OverzoomForTesting > 14);
        Assert.Equal(16, WpfHarnessSupervisor.OverzoomForTesting);
    }

    [Fact]
    public async Task A5_SameViewportIsNotEmittedTwice()
    {
        var adapter = new WpfMapPresentationAdapter(Dispatcher.CurrentDispatcher);
        adapter.SetInputReadyForTesting();
        try
        {
            var viewport = new MapViewport(320, 200, 1.25);
            Assert.True(adapter.RequestViewport(viewport));
            var firstSequence = adapter.InputSequenceForTesting;
            Assert.False(adapter.RequestViewport(viewport));
            Assert.Equal(firstSequence, adapter.InputSequenceForTesting);
            Assert.True(adapter.RequestViewport(new MapViewport(321, 200, 1.25)));
            Assert.Equal(firstSequence + 1, adapter.InputSequenceForTesting);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    [Fact]
    public void A6_AttributionHitRequiresMatchingAcceptedRevision()
    {
        Assert.False(WpfAttributionPresentation.TryGetTarget(null, new Point(0, 0), 1, out _));
    }

    [Fact]
    public void A8_RunPolicyKeepsInteractivePlainAndAutomatedWatchdogSeparate()
    {
        var interactive = WpfHarnessRunPolicy.FromArgs(Array.Empty<string>());
        Assert.Equal(WpfHarnessRunMode.Interactive, interactive.Mode);
        Assert.False(interactive.WatchdogEnabled);
        Assert.False(interactive.AutoVerification);
        Assert.False(interactive.AutoClose);
        Assert.Equal(0, interactive.WatchdogOwnerCount);

        var automated = WpfHarnessRunPolicy.FromArgs(["--automated-smoke"]);
        Assert.Equal(WpfHarnessRunMode.AutomatedSmoke, automated.Mode);
        Assert.True(automated.WatchdogEnabled);
        Assert.True(automated.AutoVerification);
        Assert.True(automated.AutoClose);
        Assert.Equal(1, automated.WatchdogOwnerCount);

        var legacyAlias = WpfHarnessRunPolicy.FromArgs(["--interactive-smoke"]);
        Assert.Equal(WpfHarnessRunMode.AutomatedSmoke, legacyAlias.Mode);
        Assert.True(legacyAlias.AutoVerification);
        Assert.True(legacyAlias.AutoClose);
        var evidence = File.ReadAllText(Path.Combine(WorkspaceRoot(), "tests", "PlatformProbes", "probe-results.json"));
        Assert.DoesNotContain("\"id\": \"interactive-smoke\"", evidence, StringComparison.Ordinal);
        Assert.Contains("\"id\": \"interactive-launch\"", evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A8_ActualRunUsesSingleWatchdogOwnerFactory()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var automated = new WpfHarnessSupervisor(["--automated-smoke"]);
        await automated.CreateWatchdogOwnerForTesting(cancelled.Token);
        Assert.Equal(1, automated.WatchdogOwnerCountForTesting);
        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            automated.CreateWatchdogOwnerForTesting(cancelled.Token));
        Assert.Contains("exactly 1", duplicate.Message, StringComparison.Ordinal);
        Assert.Equal(2, automated.WatchdogOwnerCountForTesting);

        var interactive = new WpfHarnessSupervisor(Array.Empty<string>());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            interactive.CreateWatchdogOwnerForTesting(cancelled.Token));
        Assert.Equal(1, interactive.WatchdogOwnerCountForTesting);

        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        const string ownerCall = "watchdog = CreateWatchdogOwner(watchdogStop.Token);";
        Assert.Equal(1, source.Split(ownerCall, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task A8_NoArgsInteractiveLaunchObservesReadyVisualSignalAndExplicitCloseExits()
    {
        var root = WorkspaceRoot();
        var executable = Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "bin", "Debug", "net10.0-windows",
            "Mosaica.UI.Wpf.RuntimeHarness.exe");
        Assert.True(File.Exists(executable), $"Runtime harness executable is missing: {executable}");
        var readyFile = Path.Combine(Path.GetTempPath(), $"mosaica-wpf-ready-{Guid.NewGuid():N}.txt");

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardError = true,
            Arguments = string.Empty,
        };
        startInfo.Environment["MOSAICA_WPF_READY_FILE"] = readyFile;
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var standardError = process!.StandardError.ReadToEndAsync();
        try
        {
            string? signal = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                process.Refresh();
                if (process.HasExited) break;
                try
                {
                    if (File.Exists(readyFile))
                    {
                        signal = File.ReadAllText(readyFile);
                        if (!string.IsNullOrWhiteSpace(signal)) break;
                    }
                }
                catch (IOException) { }
                await Task.Delay(50);
            }

            Assert.NotNull(signal);
            var marker = signal!.IndexOf("|hwnd=", StringComparison.Ordinal);
            Assert.True(marker > 0, "interactive-ready signal did not include the actual Window handle.");
            Assert.Equal(MainWindow.InteractiveReadySignal, signal[..marker]);
            Assert.True(long.TryParse(signal[(marker + "|hwnd=".Length)..], out var nativeHandleValue));
            var nativeWindowHandle = new IntPtr(nativeHandleValue);
            process.Refresh();
            Assert.False(process.HasExited, "No-args process exited before the interactive-ready signal could be closed.");
            Assert.NotEqual(IntPtr.Zero, nativeWindowHandle);
            Assert.True(process!.CloseMainWindow(), "Explicit CloseMainWindow was not accepted.");
            // Process.MainWindowHandle can select a WPF-owned helper HWND in
            // this desktop host.  The ready signal identifies the actual
            // shown Window, so ensure the same explicit WM_CLOSE reaches it
            // when the process-level helper close did not close the app.
            if (!process.WaitForExit(1_000))
            {
                SendWindowMessage(nativeWindowHandle, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
            Assert.True(process.WaitForExit(15_000), "No-args WPF process did not exit after explicit close.");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); }
                catch { }
                try { process.WaitForExit(5_000); }
                catch { }
            }
            try { await standardError; }
            catch { }
            try { File.Delete(readyFile); }
            catch { }
        }
    }

    [Fact]
    public void A8_InteractiveReadySignalIsPublishedOnlyAfterAllVisualProbes()
    {
        var root = WorkspaceRoot();
        var supervisor = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        var interactiveBranch = ExtractMethodBody(supervisor, "private void TryVerifyPresentation()");
        var verifyIndex = interactiveBranch.IndexOf("VerifyVisual(window);", StringComparison.Ordinal);
        var readyIndex = interactiveBranch.IndexOf("window.MarkInteractiveReadyForTesting();", StringComparison.Ordinal);
        Assert.True(verifyIndex >= 0 && readyIndex > verifyIndex,
            "interactive-ready must be published only after the actual visual root is verified");

        foreach (var requiredProbe in new[]
                 {
                     "Synthetic map background was not found",
                     "Synthetic Marker pixel was not found",
                     "Synthetic Polyline pixel was not found",
                     "Synthetic Polygon pixel was not found",
                     "Synthetic attribution text was not found",
                 })
            Assert.Contains(requiredProbe, supervisor, StringComparison.Ordinal);

        var window = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "MainWindow.xaml.cs"));
        Assert.Contains("InteractiveReadyTitle", window, StringComparison.Ordinal);
        Assert.Contains("InteractiveReadySignal", window, StringComparison.Ordinal);
        Assert.Contains("MOSAICA_WPF_READY_FILE", window, StringComparison.Ordinal);
        Assert.Contains("interactive-ready: map, marker, polyline, polygon, attribution", window,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A7_DisposedPublishesOnlyAfterClosedAndOwnerDisposeBarrier()
    {
        var barrier = new WpfHarnessDisposeBarrier();
        barrier.MarkClosed();
        Assert.False(barrier.IsPublished);
        Assert.False(barrier.Completion.IsCompleted);
        Assert.False(barrier.TryPublishDisposed());

        barrier.MarkOwnerDisposed();
        Assert.True(barrier.TryPublishDisposed());
        await barrier.Completion;
        Assert.True(barrier.IsPublished);
        Assert.False(barrier.TryPublishDisposed());
    }

    [Fact]
    public void A8_SupervisorPhaseTransitionsAreStrictlyAdjacent()
    {
        Assert.True(WpfHarnessSupervisor.IsStrictPhaseTransitionForTesting(
            WpfHarnessPhase.Created, WpfHarnessPhase.Shown));
        Assert.True(WpfHarnessSupervisor.IsStrictPhaseTransitionForTesting(
            WpfHarnessPhase.Closed, WpfHarnessPhase.Disposed));
        Assert.False(WpfHarnessSupervisor.IsStrictPhaseTransitionForTesting(
            WpfHarnessPhase.Created, WpfHarnessPhase.Loaded));
        Assert.False(WpfHarnessSupervisor.IsStrictPhaseTransitionForTesting(
            WpfHarnessPhase.ContentRendered, WpfHarnessPhase.ContentRendered));
        Assert.False(WpfHarnessSupervisor.IsStrictPhaseTransitionForTesting(
            WpfHarnessPhase.VisualVerified, WpfHarnessPhase.Loaded));
    }

    [Fact]
    public void A5_InputBridgeMapsPointerWheelCaptureAndDpiExactlyOnce()
    {
        var snapshot = CreateInputSnapshot();
        var cameras = new List<MapCamera>();
        var viewports = new List<MapViewport>();
        var steps = new List<int>();
        var version = new WheelCameraVersion(1, 0);
        var captureCount = 0;
        var releaseCount = 0;
        var bridge = new WpfInputEventBridge(
            () => true,
            () => { captureCount++; return true; },
            () => releaseCount++,
            _ => false,
            () => snapshot,
            camera => { cameras.Add(camera); return true; },
            viewport => { viewports.Add(viewport); return true; },
            exception => throw new Xunit.Sdk.XunitException(exception.ToString()),
            () => version,
            wheel =>
            {
                steps.Add(wheel.Accumulated.Count);
                return new(true, version, true, snapshot.Revision, snapshot.Camera, snapshot.Viewport);
            });
        Assert.True(bridge.OnMouseDown(new Point(20, 20)));
        Assert.Equal(1, captureCount);
        Assert.True(bridge.IsDraggingForTesting);
        Assert.True(bridge.OnMouseMove(new Point(35, 25), leftButtonPressed: true));
        Assert.Single(cameras);
        Assert.True(bridge.OnMouseUp());
        Assert.Equal(1, releaseCount);
        Assert.False(bridge.IsDraggingForTesting);

        Assert.True(bridge.OnMouseWheel(new Point(160, 100), 120));
        Assert.Equal(1, Assert.Single(steps));
        Assert.Single(cameras);
        Assert.False(bridge.OnMouseWheel(new Point(160, 100), 0));
        Assert.Single(steps);

        Assert.False(bridge.OnDpiChanged(1, 1, 320, 200));
        Assert.True(bridge.OnDpiChanged(1, 1.25, 320, 200));
        Assert.Equal(new MapViewport(320, 200, 1.25), Assert.Single(viewports));
        bridge.OnCaptureLost();
        Assert.Equal(2, releaseCount);
    }

    [Theory]
    [InlineData(60, 1, 2.25)]
    [InlineData(240, 2, 2.5)]
    [InlineData(-360, -3, 1.25)]
    public void A5_WheelBridgeSendsSteppedRequestsAndPreservesOffCenterAnchor(int delta, int steps, double expectedZoom)
    {
        var snapshot = CreateInputSnapshot();
        var requests = new List<WheelStepRequest>();
        var version = new WheelCameraVersion(1, 0);
        var bridge = new WpfInputEventBridge(() => true, () => true, () => { }, _ => false,
            () => snapshot, _ => throw new InvalidOperationException("Wheel must not send an absolute camera."), _ => false,
            exception => throw new Xunit.Sdk.XunitException(exception.ToString()), () => version,
            wheel =>
            {
                requests.Add(wheel);
                return new(true, version, true, snapshot.Revision, snapshot.Camera, snapshot.Viewport);
            });
        var pointer = new Point(237, 47);
        Assert.True(bridge.OnMouseWheel(pointer, delta));
        if (delta == 60)
        {
            Assert.Empty(requests);
            Assert.True(bridge.OnMouseWheel(pointer, delta));
        }
        var request = Assert.Single(requests);
        Assert.Equal(steps, request.Accumulated.Count);
        Assert.Equal(new ScreenPoint(pointer.X, pointer.Y), request.Anchor);
        var camera = MapWheelStepCamera.Apply(snapshot.Camera, snapshot.Viewport, request.Accumulated.Count, request.Anchor);
        Assert.Equal(expectedZoom, camera.Zoom);

        var metrics = new ViewportMetrics(new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
            snapshot.Viewport.DeviceScale);
        ScreenProjector Projector(MapCamera c) => new(new ViewportSnapshot(
            new CameraState(WebMercator.Project(c.Center), c.Zoom, 0, Insets.Zero), metrics));
        var world = Projector(snapshot.Camera).Unproject(new ScreenPoint(pointer.X, pointer.Y));
        var actual = Projector(camera).Project(new RenderInputPoint.World(world));
        Assert.Equal(pointer.X, actual.X, 8);
        Assert.Equal(pointer.Y, actual.Y, 8);
    }

    [Fact]
    public void A5_ActualHandlersCallTheBridgeExactlyOnceWithEventValueMapping()
    {
        var root = WorkspaceRoot();
        var controlSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf", "WpfMapControl.cs"));

        var mouseDown = ExtractMethodBody(controlSource,
            "private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs args)");
        AssertBridgeHandler(mouseDown, "_inputBridge.OnMouseDown(");
        Assert.Equal(1, CountOccurrences(mouseDown, "args.GetPosition(this)"));
        Assert.Contains("args.Handled =", mouseDown, StringComparison.Ordinal);

        var mouseMove = ExtractMethodBody(controlSource,
            "private void OnMouseMove(object sender, MouseEventArgs args)");
        AssertBridgeHandler(mouseMove, "_inputBridge.OnMouseMove(");
        Assert.Equal(1, CountOccurrences(mouseMove, "args.GetPosition(this)"));
        Assert.Equal(1, CountOccurrences(mouseMove, "args.LeftButton == MouseButtonState.Pressed"));
        Assert.Contains("args.Handled =", mouseMove, StringComparison.Ordinal);

        var mouseUp = ExtractMethodBody(controlSource,
            "private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs args)");
        AssertBridgeHandler(mouseUp, "_inputBridge.OnMouseUp(");
        Assert.Contains("args.Handled =", mouseUp, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPosition", mouseUp, StringComparison.Ordinal);
        Assert.DoesNotContain("Delta", mouseUp, StringComparison.Ordinal);

        var captureLost = ExtractMethodBody(controlSource,
            "private void OnLostMouseCapture(object sender, MouseEventArgs args)");
        AssertBridgeHandler(captureLost, "_inputBridge.OnCaptureLost(");

        var mouseWheel = ExtractMethodBody(controlSource,
            "private void OnMouseWheel(object sender, MouseWheelEventArgs args)");
        AssertBridgeHandler(mouseWheel, "_inputBridge.OnMouseWheel(");
        Assert.Equal(1, CountOccurrences(mouseWheel, "args.GetPosition(this)"));
        Assert.Equal(1, CountOccurrences(mouseWheel, "args.Delta"));
        Assert.Contains("args.Handled =", mouseWheel, StringComparison.Ordinal);

        var sizeChanged = ExtractMethodBody(controlSource,
            "protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)");
        AssertBridgeHandler(sizeChanged, "_inputBridge.OnSizeChanged(");
        Assert.Contains("ActualWidth", sizeChanged, StringComparison.Ordinal);
        Assert.Contains("ActualHeight", sizeChanged, StringComparison.Ordinal);
        Assert.Contains("scale", sizeChanged, StringComparison.Ordinal);

        var dpiChanged = ExtractMethodBody(controlSource,
            "protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)");
        AssertBridgeHandler(dpiChanged, "_inputBridge.OnDpiChanged(");
        Assert.Equal(1, CountOccurrences(dpiChanged, "oldDpi.DpiScaleX"));
        Assert.Equal(1, CountOccurrences(dpiChanged, "newDpi.DpiScaleX"));
        Assert.Contains("ActualWidth", dpiChanged, StringComparison.Ordinal);
        Assert.Contains("ActualHeight", dpiChanged, StringComparison.Ordinal);

        var bridgeSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf",
            "WpfInputEventBridge.cs"));
        var bridgeDpi = ExtractMethodBody(bridgeSource, "internal bool OnDpiChanged(");
        Assert.Contains("oldScale == newScale", bridgeDpi, StringComparison.Ordinal);

        var supervisorSource = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        var verify = ExtractMethodBody(supervisorSource, "private void TryVerifyPresentation()");
        foreach (var forbidden in new[]
                 {
                     "AdapterForTesting",
                     "RequestCameraForTesting",
                     "RequestViewportForTesting",
                     ".RequestCamera(",
                     ".RequestViewport(",
                 })
            Assert.DoesNotContain(forbidden, verify, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(verify, "ReduceMouseDownForTesting("));
        Assert.Equal(1, CountOccurrences(verify, "ReduceMouseMoveForTesting("));
        Assert.Equal(1, CountOccurrences(verify, "ReduceMouseUpForTesting("));
        Assert.Equal(1, CountOccurrences(verify, "ReduceMouseWheelForTesting("));
        Assert.Equal(1, CountOccurrences(verify, "ReduceSizeChangedForTesting("));
    }

    [Fact]
    public void A3_SubmissionCandidateCopiesOnlyTheSingleCapturedColumnSet()
    {
        var root = WorkspaceRoot();
        var adapterSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf",
            "WpfMapPresentationAdapter.cs"));
        var candidateConstructor = ExtractMethodBody(adapterSource,
            "internal WpfFrameCandidate(\n        MultiSourceMapFrame frame,");
        Assert.Equal(1, CountOccurrences(candidateConstructor, "capture.VisibleSourceIds.ToArray()"));
        Assert.Equal(1, CountOccurrences(candidateConstructor, "capture.BindingIds.ToArray()"));
        Assert.DoesNotContain("_configured", candidateConstructor, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(adapterSource, "new WpfFrameCandidate(frame, _submissionCapture)"));
        Assert.Equal(1, CountOccurrences(adapterSource, "private WpfConfiguredSubmissionCapture? _submissionCapture;"));
    }

    [Fact]
    public void A6_AttributionUsesOnlyTheAcceptedTupleAndOneVisualPath()
    {
        var root = WorkspaceRoot();
        var controlSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf", "WpfMapControl.cs"));
        var onRender = ExtractMethodBody(controlSource, "protected override void OnRender(DrawingContext drawingContext)");
        var imageIndex = onRender.IndexOf("drawingContext.DrawImage", StringComparison.Ordinal);
        var attributionIndex = onRender.IndexOf("WpfAttributionPresentation.Draw(drawingContext, accepted.AttributionLayout", StringComparison.Ordinal);
        Assert.True(imageIndex >= 0 && attributionIndex > imageIndex,
            "accepted map must be drawn before its tuple's attribution");
        Assert.Equal(1, CountOccurrences(onRender, "WpfAttributionPresentation.Draw(drawingContext, accepted.AttributionLayout"));
        Assert.DoesNotContain("_model.Snapshot.Attribution", onRender, StringComparison.Ordinal);
        Assert.DoesNotContain("AttributionCopy", onRender, StringComparison.Ordinal);

        var xaml = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "MainWindow.xaml"));
        Assert.DoesNotContain("Attribution", xaml, StringComparison.OrdinalIgnoreCase);
        var supervisor = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        var visual = ExtractMethodBody(supervisor, "private void VerifyVisual(MainWindow window)");
        Assert.Equal(1, CountOccurrences(visual, "window.MapControl.AcceptedForTesting?.AttributionLayout.Targets"));
        Assert.DoesNotContain("AttributionCopy", visual, StringComparison.Ordinal);
    }

    [Fact]
    public void A7_DisposeClearsTupleAndPropagatesFaultThroughTheHarness()
    {
        var root = WorkspaceRoot();
        var controlSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf", "WpfMapControl.cs"));
        var commit = ExtractMethodBody(controlSource,
            "internal void CommitPresentationForTesting(WpfAcceptedPresentation accepted)");
        Assert.DoesNotContain("lock (_gate)", commit, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(commit, "PresentationCommittedForTesting?.Invoke(accepted)"));
        var controlDispose = ExtractMethodBody(controlSource, "private async Task DisposeCoreAsync()");
        Assert.Equal(1, CountOccurrences(controlDispose, "_accepted = null;"));
        Assert.Equal(0, CountOccurrences(controlDispose, "_attribution.Clear();"));
        Assert.Equal(1, CountOccurrences(controlDispose, "await _model.DisposeAsync()"));
        Assert.Equal(1, CountOccurrences(controlDispose, "_disposeCompletion.TrySetResult();"));

        var adapterSource = File.ReadAllText(Path.Combine(root, "src", "Mosaica.UI.Wpf",
            "WpfMapPresentationAdapter.cs"));
        var adapterDispose = ExtractMethodBody(adapterSource, "private async Task DisposeCoreAsync()");
        Assert.Equal(1, CountOccurrences(adapterDispose, "_accepted = null;"));
        Assert.Equal(2, CountOccurrences(adapterDispose, "_submissionCapture = null;"));
        Assert.Equal(1, CountOccurrences(adapterDispose, "_disposeCompletion.TrySetResult();"));

        var supervisorSource = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        var run = ExtractMethodBody(supervisorSource, "internal int Run()");
        Assert.Equal(1, CountOccurrences(run, "_window.DisposeFaultForTesting"));
        Assert.Equal(1, CountOccurrences(run, "RecordFailure(disposeFault)"));
    }

    [Fact]
    public void A8_RuntimeHarnessShowsWindowAndUsesTheLoadedClosedLifecycle()
    {
        var root = WorkspaceRoot();
        var supervisorSource = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "WpfHarnessSupervisor.cs"));
        var run = ExtractMethodBody(supervisorSource, "internal int Run()");
        Assert.Equal(1, CountOccurrences(run, "app.Run(_window)"));
        Assert.Equal(1, CountOccurrences(run, "_window.DisposeCompletion.GetAwaiter().GetResult()"));

        var windowSource = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "MainWindow.xaml.cs"));
        Assert.Equal(1, CountOccurrences(windowSource, "Loaded += OnLoaded;"));
        Assert.Equal(1, CountOccurrences(windowSource, "Closed += OnClosed;"));

        var harnessProject = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.RuntimeHarness.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", harnessProject, StringComparison.Ordinal);
        Assert.Contains("<IsPublishable>false</IsPublishable>", harnessProject, StringComparison.Ordinal);
    }

    private static void AssertBridgeHandler(string body, string bridgeCall)
    {
        Assert.Equal(1, CountOccurrences(body, bridgeCall));
        Assert.Equal(1, CountOccurrences(body, "_inputBridge.On"));
        foreach (var forbidden in new[]
                 {
                     "_adapter",
                     "_reducer",
                     "CaptureMouse(",
                     "ReleaseMouseCapture(",
                     "RequestCamera(",
                     "RequestViewport(",
                 })
            Assert.DoesNotContain(forbidden, body, StringComparison.Ordinal);
    }

    private static string WorkspaceRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string ExtractMethodBody(string source, string signature)
    {
        var signatureStart = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(signatureStart >= 0, $"Could not find source signature: {signature}");
        var openBrace = source.IndexOf('{', signatureStart + signature.Length);
        Assert.True(openBrace >= 0, $"Could not find method body: {signature}");
        var depth = 0;
        for (var index = openBrace; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            else if (source[index] == '}' && --depth == 0)
                return source[openBrace..(index + 1)];
        }
        throw new Xunit.Sdk.XunitException($"Unbalanced method body: {signature}");
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }
        return count;
    }

    private static MapSnapshot CreateInputSnapshot()
    {
        var emptyResolution = (AttributionResolution)typeof(AttributionResolution)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
            .Invoke([AttributionComplianceState.Resolved, Array.Empty<AttributionEntry>(),
                Array.Empty<AttributionIssue>(), Array.Empty<AttributionResourceKey>()]);
        var attribution = (AttributionSnapshot)typeof(AttributionSnapshot)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
            .Invoke([0UL, emptyResolution]);
        return (MapSnapshot)typeof(MapSnapshot)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Create" && method.GetParameters().Length == 9)
            .Invoke(null, [0UL, false, new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(320, 200, 1), null, Array.Empty<string>(), attribution,
                Array.Empty<MapOverlay>(), null])!;
    }
}
