using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed partial class TouchCheck
{
    private const uint ParentPixel = 0x204060;
    private const uint WaterPixel = 0xe0f1fa;
    private const uint NewWaterPixel = 0xa05228;
    private const int GapX = 12;

    internal async Task RunBackgroundAsync(string scenario, FixtureTiles tiles, HttpClient client)
    {
        if (scenario == "transform")
        {
            await CheckBackgroundPreservesTransform(client);
            Console.WriteLine("BACKGROUND PASS transform");
            return;
        }

        if (scenario == "opaque")
            await ExpectBackground(() => CaptureRow()[GapX] == ParentPixel, "before the first frame");

        if (scenario == "none")
        {
            await _map.StartAsync(_token);
            await Settled();
            await WithMapDrawPaused(gate => OpenZoomGap(gate, ParentPixel, null));
            await Settled();
            Console.WriteLine("BACKGROUND PASS none");
            return;
        }

        tiles.Pause();
        try
        {
            await _map.StartAsync(_token);
            await Until(() => tiles.Waiting > 0 && _frameNotices > 0);
            Require(_complete is null, "The first frame was complete while tiles were paused");
            var (gap, center) = scenario switch
            {
                "opaque" or "replacement" => (WaterPixel, WaterPixel),
                "translucent" => (ParentPixel, 0x8099adU),
                _ => throw new ArgumentException($"Unknown background check: {scenario}", nameof(scenario)),
            };
            await ExpectBackground(() => NearRgb(CaptureRow()[240], center, 1), "inside the first partial frame");
            await WithMapDrawPaused(async gate =>
            {
                await OpenZoomGap(gate, gap, center);
                if (scenario == "opaque")
                {
                    _window.Width += 100;
                    await ExpectBackground(() => _map.ActualWidth == 580 && CaptureRow()[570] == WaterPixel,
                        "at the newly exposed resize edge");
                }
            });
        }
        finally { tiles.Resume(); }

        await Settled();
        if (scenario == "opaque")
        {
            await WithMapDrawPaused(CheckOpaqueDrag);
            await Settled();
        }
        if (scenario == "replacement") await ReplaceBackground(client);
        if (_fault is { } fault) throw new InvalidOperationException("Map faulted", fault);
        Console.WriteLine($"BACKGROUND PASS {scenario}");
    }

    private async Task CheckOpaqueDrag(DrawGate gate)
    {
        using var finger = FingerAt(1);
        finger.Down(new Point(300, OverlayRow));
        finger.Move(new Point(108, OverlayRow));
        await Until(() => gate.Entered.Task.IsCompleted
            && _map.Children.OfType<MapBitmap>().Single().RenderTransform.Value.OffsetX < -100);
        await ExpectBackground(() => CaptureRow()[570] == WaterPixel, "at the exposed drag edge");
        finger.Up();
    }

    private async Task ReplaceBackground(HttpClient client)
    {
        var camera = _map.Camera;
        await using var replacement = await WpfMap.CreateAsync(FixtureTiles.Style(client, background: "#a05228"),
            camera, _map.ActualWidth, _map.ActualHeight, _token);
        await using var noBackground = await WpfMap.CreateAsync(FixtureTiles.Style(client, background: null),
            camera, _map.ActualWidth, _map.ActualHeight, _token);
        try
        {
            var replacementDraw = new DrawGate();
            await WithMapDrawPaused(async gate =>
            {
                await OpenZoomGap(gate, WaterPixel, null);
                var old = Program.PresentedBitmap(_map);
                var oldRow = CaptureRow();
                var revision = RequestBackgroundContent(replacement);
                await WaitForOverlayApply(revision);
                // The worker finishes the old draw before starting the applied replacement.
                gate.Release.SetResult();
                await Until(() => replacementDraw.Entered.Task.IsCompleted);
                Require(ReferenceEquals(old, Program.PresentedBitmap(_map)), "The old frame did not stay visible");
                // Check the brush as well as the pixels in case composition has yet to present the change.
                var brush = _map.Children.OfType<Border>().Single().Background as SolidColorBrush;
                Require(brush?.Color == Color.FromRgb(0xe0, 0xf1, 0xfa),
                    "The replacement changed the background before its bitmap was presented");
                var row = CaptureRow();
                Require(row[GapX] == WaterPixel, $"The pending style changed the exposed pixel to {row[GapX]:x6}");
                Require(row.SequenceEqual(oldRow), "The pending style changed the displayed image");
            }, replacementDraw);
            await Settled();
            await WithMapDrawPaused(gate => OpenZoomGap(gate, NewWaterPixel, null));
            await Settled();

            RequestBackgroundContent(noBackground);
            _map.Camera = camera;
            await Settled();
            await WithMapDrawPaused(gate => OpenZoomGap(gate, ParentPixel, null));
            await Settled();
        }
        finally { await _map.DisposeAsync(); }
    }

    private async Task CheckBackgroundPreservesTransform(HttpClient client)
    {
        await _map.StartAsync(_token);
        await Settled();
        await using var replacement = await WpfMap.CreateAsync(FixtureTiles.Style(client, background: "#a05228"),
            _map.Camera, _map.ActualWidth, _map.ActualHeight, _token);
        try
        {
            var transform = new ScaleTransform(0.9, 0.9);
            _map.RenderTransform = transform;
            RequestBackgroundContent(replacement);
            await Settled();
            Require(ReferenceEquals(_map.RenderTransform, transform),
                "Presenting the new background replaced the app's RenderTransform");
        }
        finally { await _map.DisposeAsync(); }
    }

    private ulong RequestBackgroundContent(WpfMap source)
    {
        var snapshot = source.Snapshot;
        var content = snapshot.GetType().GetProperty("Content")!.GetValue(snapshot);
        var setContent = typeof(MapModel).GetMethod("SetContent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (ulong)setContent.Invoke(_map.Map, [content])!;
    }

    private async Task OpenZoomGap(DrawGate gate, uint gap, uint? center)
    {
        var camera = _map.Camera;
        var original = Program.PresentedBitmap(_map);
        _map.Camera = new MapCamera(camera.Center, camera.Zoom - 1);
        await Until(() => gate.Entered.Task.IsCompleted
            && _map.Children.OfType<MapBitmap>().Single().RenderTransform.Value.M11 == 0.5);
        await ExpectBackground(() => CaptureRow() is var row && row[GapX] == gap
            && (center is null || NearRgb(row[240], center.Value, 1)), "during the retained zoom preview");
        Require(ReferenceEquals(original, Program.PresentedBitmap(_map)), "The zoom preview replaced the source bitmap");
        Require(ReferenceEquals(_map.InputHitTest(new Point(GapX, OverlayRow)), _map),
            "The exposed area did not hit the map");
    }

    private async Task WithMapDrawPaused(Func<DrawGate, Task> check, DrawGate? next = null)
    {
        var gate = new DrawGate();
        var hook = typeof(MapStyle).Assembly.GetType("Mosaica.Hosting.Skia.MultiSourceMapFrame", throwOnError: true)!
            .GetProperty("RenderStageObserverForTesting", BindingFlags.Static | BindingFlags.NonPublic)!;
        hook.SetValue(null, (Action<string>)(stage =>
        {
            if (stage != "BeginFrame") return;
            var current = gate.Entered.Task.IsCompleted ? next : gate;
            if (current is null) return;
            current.Entered.TrySetResult();
            current.Release.Task.GetAwaiter().GetResult();
        }));
        try { await check(gate); }
        finally
        {
            hook.SetValue(null, null);
            gate.Release.TrySetResult();
            next?.Release.TrySetResult();
        }
    }

    private async Task ExpectBackground(Func<bool> pixelsMatch, string stage)
    {
        try { await Until(() => _map.ActualWidth > 0 && pixelsMatch()); }
        catch (TimeoutException error)
        {
            var row = CaptureRow();
            throw new InvalidOperationException($"Unexpected pixels {stage}: edge={row[GapX]:x6}, center={row[240]:x6}", error);
        }
    }
}
