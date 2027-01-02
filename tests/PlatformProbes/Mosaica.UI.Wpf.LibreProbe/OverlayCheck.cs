using System.Diagnostics;
using System.Reflection;
using System.Windows;
using Mosaica.Control;
using SkiaSharp;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed partial class TouchCheck
{
    private static readonly MapOverlayColor Blue = new(22, 36, 247, 255);
    private const uint BluePixel = 0x1624f7;
    private const int OverlayRow = 110;

    internal static int RunOverlaySuite()
    {
        var overlays = RunProbeCases("overlay", ["changes", "parity-resize", "motion", "close", "progress",
            "touch-edits", "glide-edits", "fill-edits", "late-resize"]);
        var clicks = RunProbeCases("click", ["display", "fill", "mouse", "touch", "touch-double", "notify", "resize", "zoom-queue", "style"]);
        var backgrounds = RunProbeCases("background", ["opaque", "translucent", "none", "replacement", "transform"]);
        var touches = RunProbeCases("touch", ["drag-pinch", "tap", "tap-next", "third", "lost", "deactivated",
            "reentry", "reentry-close", "reentry-touch", "capture-close", "partial-fill", "flick", "press", "wheel", "resize", "dpi", "camera", "close"]);
        var styles = RunProbeCases("style", ["placed", "replace", "retry", "partial", "close", "start-retry", "pan-before-draw"]);
        var controls = RunProbeCases("control", ["xaml", "camera", "source", "zoom", "style", "attribution", "layout", "dispose",
            "links", "tabs", "away-changes", "away-loading", "away-dispose"]);
        return controls == 0 && overlays == 0 && clicks == 0 && backgrounds == 0 && touches == 0 && styles == 0 ? 0 : 1;
    }

    private static int RunProbeCases(string category, string[] scenarios)
    {
        int failed = 0;
        foreach (var scenario in scenarios)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (System.IO.Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add($"--{category}-check");
            start.ArgumentList.Add(scenario);
            using var process = Process.Start(start)!;
            process.WaitForExit();
            if (process.ExitCode != 0) failed++;
        }
        Console.WriteLine($"{category.ToUpperInvariant()} CHECK passed={scenarios.Length - failed} failed={failed} skipped=0");
        return failed == 0 ? 0 : 1;
    }

    internal async Task RunOverlayAsync(string scenario, FixtureTiles tiles)
    {
        switch (scenario)
        {
            case "changes": await OverlayChanges(tiles); break;
            case "parity-resize": await OverlayParityAndResize(); break;
            case "motion": await OverlayMotion(tiles); break;
            case "close": await CloseDuringOverlayDraw(); break;
            case "progress": await OverlayProgress(tiles); break;
            case "touch-edits": await TouchWithOverlayEdit(duringGlide: false); break;
            case "glide-edits": await TouchWithOverlayEdit(duringGlide: true); break;
            case "fill-edits": await FillWithOverlayEdits(tiles); break;
            case "late-resize": await RejectLateOverlayAfterResize(); break;
            default: throw new ArgumentException($"Unknown overlay check: {scenario}", nameof(scenario));
        }
        if (_fault is { } fault) throw new InvalidOperationException("Map faulted", fault);
        Console.WriteLine($"OVERLAY PASS {scenario}");
    }

    private async Task OverlayChanges(FixtureTiles tiles)
    {
        await Until(() => tiles.Waiting > 0 && _frameNotices > 0);
        await Until(() => CaptureRow()[240] == 0xe0f1fa);
        var initial = Program.PresentedBitmap(_map);
        var baseline = CaptureRow();
        int notices = _frameNotices;
        int waiting = tiles.Waiting;

        var bad = new MapMarkerIcon([0, 1, 2], 12, 12);
        try
        {
            _map.Map.AddOverlay(new MapMarker("bad", _map.Camera.Center, Blue, bad, null));
            throw new InvalidOperationException("Invalid PNG was accepted");
        }
        catch (ArgumentException) { }

        _map.Map.AddOverlay(MarkerAt(240, Blue));
        await Until(() => CaptureRow()[240] == BluePixel);
        _map.Map.UpdateOverlay(MarkerAt(292, Blue));
        await Until(() => CaptureRow() is var row && row[240] == baseline[240] && row[292] == BluePixel);
        _map.Map.RemoveOverlay("probe");
        await Until(() => CaptureRow().SequenceEqual(baseline));
        Require(_frameNotices == notices && _complete is null && tiles.Waiting == waiting
            && ReferenceEquals(initial, Program.PresentedBitmap(_map)), "Overlay edits altered the paused map");
        tiles.Resume();
        await Settled();
    }

    private async Task OverlayParityAndResize()
    {
        await Settled();
        var initial = Program.PresentedBitmap(_map);
        var overlays = OverlayExamples.Create(5, _map, _map.ActualWidth, _map.ActualHeight);
        var baseline = CaptureRow(90);
        _map.Map.ReplaceOverlays(overlays);
        await Until(() => !CaptureRow(90).SequenceEqual(baseline));
        await CompareHeadless(76, 90, 96, 270);
        Require(ReferenceEquals(initial, Program.PresentedBitmap(_map)), "Overlay parity triggered a map replacement");

        _map.Map.ReplaceOverlays([MarkerAt(240, Blue)]);
        await Until(() => CaptureRow()[240] == BluePixel);
        _window.Width += 100;
        _window.Height += 40;
        await Until(() => _map.ActualWidth == 580 && _map.ActualHeight == 400
            && CaptureRow(130) is var row && row[290] == BluePixel && row[240] != BluePixel);
        await Settled();
        await CompareHeadless(130);
    }

    private async Task CompareHeadless(params int[] rows)
    {
        using var headless = SKBitmap.Decode(await _map.RenderHeadlessAsync());
        var expected = rows.Select(y => Enumerable.Range(0, headless.Width)
            .Select(x => (uint)headless.GetPixel(x, y) & 0xffffff).ToArray()).ToArray();
        // WPF blends premultiplied channels separately from the map raster, so their rounding can differ.
        await Until(() => rows.Select((y, i) => CaptureRow(y).Zip(expected[i],
            (actual, wanted) => NearRgb(actual, wanted, 1)).All(match => match)).All(match => match));
    }

    private async Task OverlayMotion(FixtureTiles tiles)
    {
        const int drag = 192;
        const int original = 240;
        const int moved = original - drag;
        const int exposed = 320;
        var half = new MapOverlayColor(22, 36, 247, 128);
        await Settled();
        await Until(() => CaptureRow()[original] == 0x359b7c);
        var initial = Program.PresentedBitmap(_map);
        var background = CaptureRow();
        _map.Map.AddOverlay(MarkerAt(original, half));
        try { await Until(() => NearRgb(CaptureRow()[original], Blend(half, background[original]), 1)); }
        catch (TimeoutException error)
        {
            throw new InvalidOperationException($"Half opacity: actual={CaptureRow()[original]:x6}, "
                + $"background={background[original]:x6}, expected={Blend(half, background[original]):x6}", error);
        }
        var before = CaptureRow();
        using var finger = FingerAt(1);
        tiles.Pause();
        try
        {
            var start = new Point(300, OverlayRow);
            var end = new Point(start.X - drag, start.Y);
            finger.Down(start);
            finger.Move(end);
            await Until(() => tiles.Waiting > 0 && CaptureRow() is var row
                && row[moved] == before[original] && row[moved + 30] == before[original + 30] && row[exposed] == 0xffffff);
            Require(_map.IsPanning, "Drag ended before the marker followed the map");

            finger.Up();
            await Until(() => !_map.IsPanning && CaptureRow()[exposed] != 0xffffff);
            Require(ReferenceEquals(initial, Program.PresentedBitmap(_map)), "The partial fill replaced the map");
            var filled = CaptureRow();
            _map.Map.UpdateOverlay(MarkerAt(exposed, half));
            await Until(() => CaptureRow() is var row
                && NearRgb(row[exposed], Blend(half, filled[exposed]), 1) && row[moved] == background[original]);

            _map.Map.UpdateOverlay(MarkerAt(240, Blue));
            await Until(() => CaptureRow()[240] == BluePixel);
            var camera = _map.Camera;
            _map.Camera = new MapCamera(camera.Center, camera.Zoom + 1);
            await Until(() => CaptureRow(40) is var row
                && row[240 - 14] == BluePixel && row[240 + 14] == BluePixel
                && row[240 - 20] != BluePixel && row[240 + 20] != BluePixel);
            Require(tiles.Waiting > 0 && ReferenceEquals(initial, Program.PresentedBitmap(_map)),
                "Zoomed overlay waited for the tiles");
        }
        finally { tiles.Resume(); }
        await Settled();
    }

    private async Task CloseDuringOverlayDraw()
    {
        await Settled();
        await Until(() => CaptureRow()[240] == 0x359b7c);
        var baseline = CaptureRow();
        var hook = OverlayDrawHook();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.SetValue(null, (Action)(() =>
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
        }));
        try
        {
            _map.Map.AddOverlay(MarkerAt(240, Blue));
            await Until(() => entered.Task.IsCompleted);
            var closing = _map.DisposeAsync();
            Require(_map.IsClosing && !closing.IsCompleted, "The overlay worker was not in flight at close");
            release.SetResult();
            await closing;
            Require(CaptureRow().SequenceEqual(baseline), "A late overlay appeared while closing");
        }
        finally
        {
            hook.SetValue(null, null);
            release.TrySetResult();
        }
    }

    private async Task OverlayProgress(FixtureTiles tiles)
    {
        await Settled();
        var hook = OverlayDrawHook();
        var draws = Enumerable.Range(0, 3).Select(_ => new DrawGate()).ToArray();
        var expectedFault = new InvalidOperationException("Injected overlay draw failure");
        bool faultReported = false;
        int index = -1;
        _map.Faulted += ObserveExpectedFault;
        hook.SetValue(null, (Action)(() =>
        {
            int draw = Interlocked.Increment(ref index);
            if (draw >= draws.Length) return;
            draws[draw].Entered.SetResult();
            draws[draw].Release.Task.GetAwaiter().GetResult();
            if (draw == 2) throw expectedFault;
        }));
        try
        {
            _map.Map.AddOverlay(MarkerAt(120, Blue));
            await Until(() => draws[0].Entered.Task.IsCompleted);
            await UpdateMarkerAndWaitForApply(190);
            draws[0].Release.SetResult();
            await Until(() => draws[1].Entered.Task.IsCompleted);
            await ExpectMarkerWhileDrawing(120);

            await UpdateMarkerAndWaitForApply(260);
            draws[1].Release.SetResult();
            await Until(() => draws[2].Entered.Task.IsCompleted);
            await ExpectMarkerWhileDrawing(190);

            await UpdateMarkerAndWaitForApply(330);
            draws[2].Release.SetResult();
            await Until(() => faultReported && CaptureRow() is var row
                && row[330] == BluePixel && row[190] != BluePixel && row[260] != BluePixel);
        }
        finally
        {
            hook.SetValue(null, null);
            foreach (var draw in draws) draw.Release.TrySetResult();
            _map.Faulted -= ObserveExpectedFault;
        }

        _map.Map.ReplaceOverlays([MarkerAt(140, Blue),
            new MapMarker("outside", _map.LocationAt(new Point(520, OverlayRow)), Blue, 32)]);
        await Until(() => CaptureRow()[140] == BluePixel);
        using var finger = FingerAt(1);
        tiles.Pause();
        try
        {
            finger.Down(new Point(300, OverlayRow));
            finger.Move(new Point(108, OverlayRow));
            await Until(() => tiles.Waiting > 0 && CaptureRow()[328] == BluePixel);
            Require(_map.IsPanning, "The incoming marker appeared only after release");
            finger.Up();
        }
        finally { tiles.Resume(); }
        await Settled();
        await OverlayZoomProgress();

        async Task ExpectMarkerWhileDrawing(int x)
        {
            try { await Until(() => CaptureRow()[x] == BluePixel); }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException($"The completed marker at x={x} was discarded while the next draw was blocked", error);
            }
        }

        void ObserveExpectedFault(Exception error)
        {
            if (!ReferenceEquals(error, expectedFault)) return;
            faultReported = true;
            _fault = null;
        }
    }

    private async Task OverlayZoomProgress()
    {
        var adapter = OverlayAdapter();
        var layer = adapter.GetType().GetField("_overlays", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter)!;
        var worker = layer.GetType().GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Until(() => ((Task)worker.GetValue(layer)!).IsCompleted);

        var hook = OverlayDrawHook();
        DrawGate[] draws = [new(), new()];
        int index = -1;
        hook.SetValue(null, (Action)(() =>
        {
            int draw = Interlocked.Increment(ref index);
            if (draw >= draws.Length) return;
            draws[draw].Entered.SetResult();
            draws[draw].Release.Task.GetAwaiter().GetResult();
        }));
        try
        {
            var camera = _map.Camera;
            _map.Map.ReplaceOverlays([new MapMarker("zoom", camera.Center, Blue, 32)]);
            await Until(() => draws[0].Entered.Task.IsCompleted);

            _map.Camera = new MapCamera(camera.Center, camera.Zoom + 1);
            await WaitForOverlayApply(_map.Revision);
            draws[0].Release.SetResult();
            await Until(() => draws[1].Entered.Task.IsCompleted);
            try { await Until(() => MarkerWidthMatches(24, 36)); }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException("The previous-zoom marker was not shown at the new scale", error);
            }

            draws[1].Release.SetResult();
            await Until(() => MarkerWidthMatches(13, 20));
        }
        finally
        {
            hook.SetValue(null, null);
            foreach (var draw in draws) draw.Release.TrySetResult();
        }

        bool MarkerWidthMatches(int inside, int outside)
        {
            var row = CaptureRow((int)_map.ActualHeight / 2);
            int center = row.Length / 2;
            return row[center - inside] == BluePixel && row[center + inside] == BluePixel
                && row[center - outside] != BluePixel && row[center + outside] != BluePixel;
        }
    }

    private async Task TouchWithOverlayEdit(bool duringGlide)
    {
        await Settled();
        using var finger = FingerAt(1);
        var start = new Point(70, OverlayRow);
        var ground = _map.WorldAt(start);
        finger.Down(start);
        await MoveTo(105);
        if (!duringGlide) _map.Map.AddOverlay(MarkerAt(240, Blue));
        await MoveTo(140);
        Require(ReferenceEquals(finger.Captured, _map), "Overlay edit broke touch capture");
        await MoveTo(175);

        var dragged = _map.Camera;
        finger.Up();
        await Until(() => _map.Camera != dragged);
        Require(_map.IsPanning, "Touch did not enter glide");
        var gliding = _map.Camera;
        if (duringGlide)
        {
            _map.Map.AddOverlay(MarkerAt(292, Blue));
            await Until(() => _map.Camera != gliding || !_map.IsPanning);
            Require(_map.Camera != gliding && _map.IsPanning, "Overlay edit stopped the glide");
        }
        await Settled();

        async Task MoveTo(int x)
        {
            var point = new Point(x, OverlayRow);
            finger.Move(point);
            await Until(() => GroundMatches(ground, _map.WorldAt(point)) || _map.IsTouchSuppressed);
            Require(GroundMatches(ground, _map.WorldAt(point)), $"Drag did not reach x={x} after the overlay edit");
        }
    }

    private async Task FillWithOverlayEdits(FixtureTiles tiles)
    {
        await Settled();
        var old = Program.PresentedBitmap(_map);
        var adapter = OverlayAdapter();
        var deferred = adapter.GetType().GetField("_deferredFill", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ulong? partialRevision = null;
        _map.FramePresented += ObservePartial;
        using var finger = FingerAt(1);
        tiles.Pause();
        try
        {
            finger.Down(new Point(300, OverlayRow));
            finger.Move(new Point(108, OverlayRow));
            await Until(() => tiles.Waiting > 0 && deferred.GetValue(adapter) is not null
                && CaptureRow()[320] == 0xffffff);

            // Release presents the deferred map synchronously, before the overlay edit applies.
            ulong revision = _map.Map.AddOverlay(MarkerAt(160, Blue));
            finger.Up();
            Require(partialRevision == revision, "Deferred fill did not report the current overlay revision on release");
            await Until(() => CaptureRow()[320] != 0xffffff);
            Require(tiles.Waiting > 0 && ReferenceEquals(old, Program.PresentedBitmap(_map)),
                "The blank area was not filled by the partial map");
        }
        finally
        {
            tiles.Resume();
            _map.FramePresented -= ObservePartial;
        }
        await Settled();

        void ObservePartial(MapCamera camera, ulong revision, long sequence, double width, double height, bool complete)
        {
            if (!complete) partialRevision = revision;
        }
    }

    private async Task RejectLateOverlayAfterResize()
    {
        await Settled();
        var hook = OverlayDrawHook();
        DrawGate[] draws = [new(), new()];
        int index = -1;
        hook.SetValue(null, (Action)(() =>
        {
            int draw = Interlocked.Increment(ref index);
            if (draw >= draws.Length) return;
            draws[draw].Entered.SetResult();
            draws[draw].Release.Task.GetAwaiter().GetResult();
        }));
        try
        {
            _map.Map.AddOverlay(new MapMarker("resize", _map.Camera.Center, Blue, 32));
            await Until(() => draws[0].Entered.Task.IsCompleted);
            _window.Width += 100;
            _window.Height += 40;
            await Until(() => _map.ActualWidth == 580 && _map.ActualHeight == 400);
            await WaitForOverlayApply(_map.Revision);
            draws[0].Release.SetResult();
            await Until(() => draws[1].Entered.Task.IsCompleted);

            var visual = ((WpfMapAdapter)OverlayAdapter()).OverlayVisual;
            var bitmap = visual.GetType().GetField("_bitmap", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Require(bitmap.GetValue(visual) is null && CaptureRow(200)[290] != BluePixel,
                "An overlay drawn at the old size was presented");
            draws[1].Release.SetResult();
            await Until(() => CaptureRow(200)[290] == BluePixel);
        }
        finally
        {
            hook.SetValue(null, null);
            foreach (var draw in draws) draw.Release.TrySetResult();
        }
    }

    private Task UpdateMarkerAndWaitForApply(int x) =>
        WaitForOverlayApply(_map.Map.UpdateOverlay(MarkerAt(x, Blue)));

    private Task WaitForOverlayApply(ulong expected)
    {
        var adapter = OverlayAdapter();
        var applied = adapter.GetType().GetField("_applied", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var revision = applied.FieldType.GetProperty("Revision")!;
        return Until(() => applied.GetValue(adapter) is { } snapshot && (ulong)revision.GetValue(snapshot)! == expected);
    }

    private object OverlayAdapter() =>
        typeof(WpfMap).GetField("_adapter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_map)!;

    private static PropertyInfo OverlayDrawHook() =>
        typeof(MapModel).Assembly.GetType("Mosaica.Control.ProjectedOverlayPlan", throwOnError: true)!
            .GetProperty("BuildStartedForTesting", BindingFlags.Static | BindingFlags.NonPublic)!;

    private sealed class DrawGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private MapMarker MarkerAt(int x, MapOverlayColor color) =>
        new("probe", _map.LocationAt(new Point(x, OverlayRow)), color, 32);

    private static uint Blend(MapOverlayColor foreground, uint background)
    {
        uint Channel(byte front, int shift) =>
            (uint)((front * foreground.Alpha + ((background >> shift) & 255) * (255 - foreground.Alpha) + 127) / 255);
        return Channel(foreground.Red, 16) << 16 | Channel(foreground.Green, 8) << 8 | Channel(foreground.Blue, 0);
    }

    private static bool NearRgb(uint actual, uint expected, int tolerance) =>
        Math.Abs((int)(actual >> 16) - (int)(expected >> 16)) <= tolerance
        && Math.Abs((int)((actual >> 8) & 255) - (int)((expected >> 8) & 255)) <= tolerance
        && Math.Abs((int)(actual & 255) - (int)(expected & 255)) <= tolerance;
}
