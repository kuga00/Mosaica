using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("scene")]
    [InlineData("wheel")]
    [InlineData("uncovered")]
    public Task MetricsChangeDoesNotReframeIncompatibleCompositionPacket(string source) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                new TileGeometryContext(new TilePlacement(new TileId(3, 4, 4), 0), 512));
            var center = WebMercator.Unproject(world);
            var control = new MapControl { Center = center, Zoom = 3 };
            var window = new Window { Width = 320, Height = 320, Content = control };
            var model = control.Map;
            var adapter = control.StyleEntryAdapterForTesting!;
            var content = CreatePixelContent("reframe-metrics", "#ff0000", "credit");
            var messages = new List<PresentationMessage>();
            try
            {
                window.Show();
                model.SetContent(content.Content);
                if (source == "wheel") model.AddOverlay(new MapMarker("pin", center, new(0, 255, 0, 255), 20));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && control.AdapterFrameLifetimeForTesting?.HasReadyImages == true
                        && control.CompositionPacketForTesting is not null
                        && (source != "wheel" || control.CompositionHandlerForTesting?.WheelOverlayBasis is not null);
                });
                var handler = control.CompositionHandlerForTesting!;
                control.PresentationMessageSinkForTesting = messages.Add;
                adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                if (source == "wheel")
                {
                    Assert.True(control.ApplyWheelForTesting(1, new Point(160, 160)));
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.CompositionPacketForTesting?.WheelOverlay is not null;
                    });
                }
                else if (source == "scene")
                {
                    using var frame = control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference()!;
                    using var surface = SkiaRenderSurface.CreateOwned(frame.Frame.Viewport.Metrics);
                    frame.Frame.Render(surface);
                    var context = adapter.SessionForTesting.TileLayerContextForTesting!;
                    var acquire = context.GetType().GetMethod("TryAcquireCompleteScene",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    using var scene = Assert.IsAssignableFrom<IDisposable>(acquire.Invoke(context, [frame.Frame]));
                    var send = typeof(MapControl).GetMethod("SendCompositionScene",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    Assert.Equal(true, send.Invoke(control, [scene, frame.Frame.Viewport, model.Snapshot, null]));
                }
                foreach (var message in messages) handler.Apply(message);
                messages.Clear();
                var old = control.CompositionPacketForTesting!;
                var metrics = new SizeD(240, 240);
                using (var lease = old.Images.TryAcquire()!)
                {
                    if (source == "scene") Assert.NotNull(lease.Value.Scene);
                    else
                    {
                        Assert.Null(lease.Value.Scene);
                        Assert.Equal(source == "wheel", old.WheelOverlay is not null);
                        if (source == "uncovered") metrics = new SizeD(lease.Value.Geometry.Width + 32, 320);
                        var sx = old.Destination.Width / old.Source.Width;
                        var sy = old.Destination.Height / old.Source.Height;
                        var x = old.Destination.X - old.Source.X * sx + (metrics.Width - old.Position.LogicalSize.Width) / 2;
                        var y = old.Destination.Y - old.Source.Y * sy + (metrics.Height - old.Position.LogicalSize.Height) / 2;
                        var covers = x <= 0 && y <= 0 && x + lease.Value.Geometry.Width * sx >= metrics.Width
                            && y + lease.Value.Geometry.Height * sy >= metrics.Height;
                        Assert.Equal(source == "wheel", covers);
                    }
                    using var actual = SKSurface.Create(new SKImageInfo(320, 320))!;
                    Assert.True(handler.Render(actual.Canvas));
                    using var image = actual.Snapshot();
                    using var pixels = SKBitmap.FromImage(image);
                    Assert.Contains(pixels.Pixels, IsRed);
                }

                var input = adapter.InputSequenceForTesting;
                var reframe = typeof(MapControl).GetMethod("ReframeCompositionMetrics",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                reframe.Invoke(control, [metrics, 1d]);
                Assert.Equal(input, adapter.InputSequenceForTesting);
                Assert.Null(Assert.Single(messages).Packet);
                Assert.Null(control.CompositionPacketForTesting);
                Assert.DoesNotContain(messages, message => ReferenceEquals(message.Packet?.Images, old.Images));
                foreach (var message in messages) handler.Apply(message);
                using (var empty = SKSurface.Create(new SKImageInfo(320, 320))!)
                    Assert.False(handler.Render(empty.Canvas));

                control.PresentationMessageSinkForTesting = null;
                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                window.Width = metrics.Width;
                window.Height = metrics.Height;
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    return control.CompositionDrawnPositionForTesting?.LogicalSize == metrics
                        && pixels.Pixels.Any(IsRed);
                });
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompositionControlDisposeDuringBorrowedDrawReleasesImagesOnlyAfterFinally(bool failAfterMap) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("dispose-lease", "rgba(255,0,0,0.5)", "credit", PixelLineTileAtY(0));
            var overlay = new MapOverlayColor(0, 255, 0, 128);
            var previousHook = PresentationRenderer.AfterMapForTesting;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<SKColor[]>? draw = null;
            var drawingThread = 0;
            var fault = new InvalidOperationException("after map, before overlay");
            try
            {
                model.SetContent(setup.Content);
                model.AddOverlay(new MapMarker("overlay", default, overlay, 26));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.CompositionPacketForTesting?.Overlay?.Overlays.Count == 1;
                });
                var packet = control.CompositionPacketForTesting!;
                var lifetime = control.AdapterFrameLifetimeForTesting!;
                SKImage image;
                using (var lease = packet.Images.TryAcquire()!) image = lease.Value.Geometry;
                var expected = CompositionExpectedPair(packet, overlay);
                // Use the real control's packet/registry lifetime, with a pure
                // handler so the deterministic native-draw barrier has no
                // second compositor thread concurrently driving that handler.
                var handler = new PresentationHandler(_ => { });
                handler.Apply(new PresentationMessage(packet.Stamp, packet));
                PresentationRenderer.AfterMapForTesting = () =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref drawingThread)) return;
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    if (failAfterMap) throw fault;
                };
                draw = Task.Run(() =>
                {
                    Volatile.Write(ref drawingThread, Environment.CurrentManagedThreadId);
                    using var surface = SKSurface.Create(new SKImageInfo(320, 320))!;
                    surface.Canvas.Clear(SKColors.White);
                    if (failAfterMap)
                        Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => handler.Render(surface.Canvas)));
                    else Assert.True(handler.Render(surface.Canvas));
                    using var rendered = surface.Snapshot();
                    using var bitmap = SKBitmap.FromImage(rendered);
                    return bitmap.Pixels;
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await control.DisposeAsync();
                Assert.True(packet.Images.IsClosed);
                Assert.Null(packet.Images.TryAcquire());
                Assert.Equal(0, control.CompositionRegistryCountForTesting);
                Assert.NotEqual(IntPtr.Zero, image.Handle);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                release.TrySetResult();
                var actual = await draw.WaitAsync(TimeSpan.FromSeconds(5));
                if (!failAfterMap) Assert.Equal(expected, actual); // overlay completes under the same lease
                Assert.Equal(IntPtr.Zero, image.Handle);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                packet.Images.Close();
                await control.DisposeAsync();
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                release.TrySetResult();
                if (draw is not null) await draw.WaitAsync(TimeSpan.FromSeconds(5));
                PresentationRenderer.AfterMapForTesting = previousHook;
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task CompositionDrawnPostKeepsLastConfirmedPositionUntilNewerPostArrives() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("post-position", "#ff0000", "credit", PixelLineTileAtY(0));
            var messages = new List<PresentationMessage>();
            var posts = new List<Action>();
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.CompositionDrawnPositionForTesting is not null
                        && control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                var confirmed = control.CompositionDrawnPositionForTesting;
                var handler = control.CompositionHandlerForTesting!;
                handler.PostForTesting = posts.Add;
                control.PresentationMessageSinkForTesting = messages.Add;
                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);

                PresentationPacket DrawMove(double x)
                {
                    window.MouseMove(new Point(x, 160));
                    using var target = new RenderTargetBitmap(new PixelSize(320, 320));
                    using (var context = target.CreateDrawingContext()) control.Render(context);
                    foreach (var message in messages) handler.Apply(message);
                    messages.Clear();
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    return control.CompositionPacketForTesting!;
                }
                var first = DrawMove(170);
                Assert.Equal(confirmed, control.CompositionDrawnPositionForTesting);
                var second = DrawMove(180);
                Assert.Same(first.Images, second.Images);
                Assert.Equal(first.Stamp.Epoch, second.Stamp.Epoch);
                Assert.True(second.Stamp.Revision > first.Stamp.Revision);
                Assert.NotEqual(first.Position, second.Position);
                Assert.Equal(confirmed, control.CompositionDrawnPositionForTesting);
                Assert.Equal(2, posts.Count);
                posts[1]();
                Assert.Equal(second.Position, control.CompositionDrawnPositionForTesting);
                posts[0]();
                Assert.Equal(second.Position, control.CompositionDrawnPositionForTesting);
                // A successful but not-yet-delivered Post may have a revision
                // newer than the last UI confirmation while its epoch is old.
                // The revision check alone must not admit it into a new selection.
                var third = DrawMove(190);
                Assert.Equal(3, posts.Count);
                control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                using (var target = new RenderTargetBitmap(new PixelSize(320, 320)))
                using (var context = target.CreateDrawingContext()) control.Render(context);
                foreach (var message in messages) handler.Apply(message);
                messages.Clear();
                Assert.True(control.CompositionPacketForTesting!.Stamp.Epoch > third.Stamp.Epoch);
                posts[2]();
                Assert.Null(control.CompositionDrawnPositionForTesting);
                // A real new input invalidates the epoch; an old successful draw
                // cannot publish a position again, even if its Post is delayed.
                window.MouseUp(new Point(180, 160), MouseButton.Left);
                Assert.Null(control.CompositionDrawnPositionForTesting);
                posts[1]();
                Assert.Null(control.CompositionDrawnPositionForTesting);
                window.Content = null;
                Assert.True(second.Images.IsClosed);
                posts[0]();
                Assert.Null(control.CompositionDrawnPositionForTesting);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task CompositionPacketsKeepSemitransparentMapAndOverlayAtomic() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            var a = CreatePixelContent("atomic-a", "rgba(255,0,0,0.5)", "credit-a", PixelLineTileAtY(0));
            var b = CreatePixelContent("atomic-b", "rgba(0,0,255,0.5)", "credit-b", PixelLineTileAtY(0));
            var c = CreatePixelContent("atomic-c", "rgba(0,255,255,0.5)", "credit-c", PixelLineTileAtY(0));
            var colorA = new MapOverlayColor(255, 255, 0, 128);
            var colorB = new MapOverlayColor(0, 255, 0, 128);
            var colorC = new MapOverlayColor(255, 0, 255, 128);
            var messages = new List<PresentationMessage>();
            try
            {
                model.SetContent(a.Content);
                model.AddOverlay(new MapMarker("a", default, colorA, 26));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.CompositionPacketForTesting?.Overlay?.Overlays.Count == 1;
                });
                var handler = control.CompositionHandlerForTesting!;
                var old = control.CompositionPacketForTesting!;
                AssertCompositionPair(handler, old, colorA);
                control.PresentationMessageSinkForTesting = messages.Add;
                async Task<PresentationPacket> Prepare(MapContent content, string id, MapOverlayColor color)
                {
                    model.SetContent(content);
                    model.ReplaceOverlays([new MapMarker(id, default, color, 26)]);
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return ReferenceEquals(control.AdapterAcceptedSnapshotForTesting?.Content, content)
                            && control.CompositionPacketForTesting?.Overlay?.Overlays.SingleOrDefault()?.Id == id;
                    });
                    return control.CompositionPacketForTesting!;
                }
                var behindB = await Prepare(b.Content, "b", colorB);
                Assert.False(old.Images.IsClosed);
                AssertCompositionPair(handler, old, colorA); // R1 / L6
                var behindC = await Prepare(c.Content, "c", colorC);
                AssertCompositionPair(handler, old, colorA);
                Assert.True(handler.Apply(new PresentationMessage(behindC.Stamp, behindC)));
                AssertCompositionPair(handler, behindC, colorC); // R2 / R7
                Assert.False(handler.Apply(new PresentationMessage(behindB.Stamp, behindB))); // R4
                Assert.False(handler.Apply(new PresentationMessage(old.Stamp, old))); // R3
                Assert.True(old.Images.IsClosed);
                Assert.True(behindB.Images.IsClosed);
                AssertCompositionPair(handler, behindC, colorC);

                await model.StopAsync();
                Assert.False(behindC.Images.IsClosed);
                AssertCompositionPair(handler, behindC, colorC); // UI Stop has not applied yet
                foreach (var message in messages) handler.Apply(message);
                Assert.True(behindC.Images.IsClosed);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                using (var lease = feature.Lease()) Assert.False(handler.Render(lease.SkCanvas));
                using var blank = feature.Snapshot();
                Assert.All(blank.Pixels, pixel => Assert.Equal(InjectedSkiaFeature.Sentinel, pixel));
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }
        });

    private static void AssertCompositionPair(PresentationHandler handler, PresentationPacket packet, MapOverlayColor color)
    {
        // A fresh canvas per render; the expected pair is composed independently.
        using var actual = new InjectedSkiaFeature(320, 320, 1);
        using (var lease = actual.Lease())
        {
            lease.SkCanvas.Clear(SKColors.White);
            Assert.True(handler.Render(lease.SkCanvas));
        }
        using var actualPixels = actual.Snapshot();
        Assert.Equal(CompositionExpectedPair(packet, color), actualPixels.Pixels);
    }

    private static SKColor[] CompositionExpectedPair(PresentationPacket packet, MapOverlayColor color)
    {
        using var expected = SKSurface.Create(new SKImageInfo(320, 320))!;
        expected.Canvas.Clear(SKColors.White);
        using var images = packet.Images.TryAcquire()!;
        Assert.Null(images.Value.Scene);
        expected.Canvas.DrawImage(images.Value.Geometry, packet.Source.ToSkia(), packet.Destination.ToSkia());
        if (packet.ShowLabels && images.Value.Labels is { } labels)
            expected.Canvas.DrawImage(labels, packet.Source.ToSkia(), packet.Destination.ToSkia());
        using var paint = new SKPaint { Color = new(color.Red, color.Green, color.Blue, color.Alpha), IsAntialias = true };
        using var path = new SKPath();
        path.AddCircle(160, 160, 13);
        expected.Canvas.DrawPath(path, paint);
        using var image = expected.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        return pixels.Pixels;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task CompositionControlSelectsOnePairAndRejectsDelayedOldPacket() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            var red = CreatePixelContent("composition-red", "#ff0000", "red-credit", PixelLineTileAtY(0));
            var blue = CreatePixelContent("composition-blue", "#0000ff", "blue-credit", PixelLineTileAtY(0));
            var messages = new List<PresentationMessage>();
            try
            {
                model.SetContent(red.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && ContainsColor(pixels, IsRed);
                });
                Assert.True(control.HasCompositionPresentationForTesting);
                var handler = control.CompositionHandlerForTesting!;
                var old = control.CompositionPacketForTesting!;
                Assert.NotNull(old);
                control.PresentationMessageSinkForTesting = messages.Add;
                model.SetContent(blue.Content);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return ReferenceEquals(control.AdapterAcceptedSnapshotForTesting?.Content, blue.Content)
                        && messages.Any(message => message.Packet is not null);
                });
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                    Assert.False(ContainsColor(pixels, IsBlue));
                }
                // Queue ordering is controlled here; the handler's pure Apply seam
                // avoids calling compositor Invalidate from outside its lock.
                foreach (var message in messages) handler.Apply(message);
                handler.Apply(new PresentationMessage(old.Stamp, old));
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsBlue));
                    Assert.False(ContainsColor(pixels, IsRed));
                }
                control.PresentationMessageSinkForTesting = null;
                window.Content = null;
                Assert.Null(control.CompositionHandlerForTesting);
                Assert.True(old.Images.IsClosed);
                window.Content = control;
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.CompositionHandlerForTesting is not null;
                });
                Assert.NotSame(handler, control.CompositionHandlerForTesting);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }
        });
}
