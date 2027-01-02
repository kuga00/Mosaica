using BindingFlags = System.Reflection.BindingFlags;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task MarkerDragReviewDeferredCaptureKeepsPendingFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            var point = new Point(160, 160);
            f.Window.MouseDown(point, MouseButton.Left);
            f.Clock.Advance(20);
            f.Window.MouseMove(new Point(160, 176));
            f.Clock.Advance(20);
            f.Window.MouseMove(point);
            Assert.True(f.Render());
            Assert.NotNull(f.Control.PanPreviewImageForTesting);

            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Control.BeforeSingleGenerationForTesting = lifetime =>
            {
                if (entered.TrySetResult(lifetime) && !resume.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release frame generation.");
            };
            try
            {
                // Change the desired camera and the overlay while the accepted
                // frame still has the old camera and marker.
                var camera = new MapCamera(default, 3);
                f.Model.SetCamera(camera);
                var replacement = ContinuationMarker(8);
                f.Model.UpdateOverlay(replacement);
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot) && f.Control.Zoom == 3);
                Assert.NotEqual(camera.Zoom, Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting).Viewport.Camera.Zoom);
                Assert.NotSame(f.Model.Snapshot.Overlays, f.Control.AdapterAcceptedSnapshotForTesting!.Overlays);
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                var worker = Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting);

                // The pointer position is unchanged so these Move events do
                // not legitimately supersede the camera the worker is drawing.
                for (var i = 0; i < 3; i++)
                    f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control,
                        f.ActivePointer!, f.Window, point, (ulong)i,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                        KeyModifiers.None));
                f.Clock.Advance(100);
                f.Window.MouseUp(point, MouseButton.Left);
                Assert.Equal(camera, f.Model.Snapshot.Camera);
                resume.Set();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(entered.Task.Result.HasReadyImages, "Move canceled generation for the still-current frame.");
                await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterFrameLifetimeForTesting, entered.Task.Result));
                Assert.Same(replacement, Assert.Single(f.Control.AdapterAcceptedSnapshotForTesting!.Overlays));
                using var frame = DrawComposition(f);
                var pixels = BluePixels(frame);
                Assert.True(pixels.Count > 0);
                var projected = new ScreenProjector(f.Control.CompositionPacketForTesting!.Viewport).Project(
                    new RenderInputPoint.World(WebMercator.Project(replacement.Position)));
                Assert.InRange(pixels.X + 0.5, projected.X - 1, projected.X + 1);
            }
            finally { resume.Set(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MarkerDragReviewClickWhileFinalFrameIsPending(bool onMarker) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var clock = new InertiaClock();
            var map = new MapControl(clock, clock) { Zoom = 2 };
            var window = new Window { Width = 320, Height = 320, Content = map };
            var model = map.Map;
            var marker = ContinuationMarker(0);
            var clicks = new List<MapClickedEventArgs>();
            model.Clicked += (_, args) => clicks.Add(args);
            try
            {
                model.AddOverlay(marker);
                window.Show();
                map.SetMapStyle(MapStyle.Parse("""{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#00ff00"}}]}"""));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return map.CompositionHandlerForTesting?.HitEvidence is not null
                        && map.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var adapter = map.StyleEntryAdapterForTesting!;
                adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                var initialCamera = model.Snapshot.Camera;
                // Model input can settle before the compositor draws any new packet.
                var messages = new List<PresentationMessage>();
                map.PresentationMessageSinkForTesting = messages.Add;
                ControlField("_adapterTransferInProgress").SetValue(map, true);
                window.MouseDown(new Point(200, 140), MouseButton.Left);
                clock.Advance(20);
                window.MouseMove(new Point(208, 140));
                clock.Advance(20);
                window.MouseMove(new Point(216, 140));
                Assert.NotNull(map.PanPreviewImageForTesting);
                clock.Advance(100);
                window.MouseUp(new Point(216, 140), MouseButton.Left);
                await Eventually(() => model.Snapshot.Camera != initialCamera
                    && adapter.SnapshotForTesting?.Camera == model.Snapshot.Camera
                    && map.Center == model.Snapshot.Camera.Center);
                Assert.False(map.IsPanningForTesting);
                var before = model.Snapshot.Camera;
                var accepted = map.AdapterFrameIdentityForTesting;
                Assert.NotEqual(before, map.AdapterAcceptedSnapshotForTesting!.Camera);
                var point = onMarker ? new Point(160, 160) : new Point(240, 160);
                var evidence = Assert.IsType<DisplayedMapHitEvidence>(map.CompositionHandlerForTesting!.HitEvidence);
                Assert.Equal(onMarker, model.HitTest(point.X, point.Y).Count == 1);
                var mouse = new Pointer(392, PointerType.Mouse, true);
                map.RaiseEvent(new PointerPressedEventArgs(map, mouse, window, point, 1,
                    new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
                map.RaiseEvent(new PointerReleasedEventArgs(map, mouse, window, point, 2,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Dispatcher.UIThread.RunJobs();
                var click = Assert.Single(clicks);
                Assert.Equal(evidence.Location(point.X, point.Y), click.Location);
                if (onMarker) Assert.Same(marker, Assert.Single(click.Overlays));
                else Assert.Empty(click.Overlays);
                Assert.Equal(before, model.Snapshot.Camera);
                Assert.Equal(before, new MapCamera(map.Center, map.Zoom));
                Assert.Equal(accepted, map.AdapterFrameIdentityForTesting);
            }
            finally
            {
                ControlField("_adapterTransferInProgress").SetValue(map, false);
                map.PresentationMessageSinkForTesting = null;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MarkerDragReviewStationaryReleaseRequestsDrawOfReadySingle() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            var transfer = ControlField("_adapterTransferInProgress");
            transfer.SetValue(f.Control, true);
            AdapterFrameCandidate? candidate = null;
            try
            {
                var before = f.Model.Snapshot.Camera;
                f.MoveTwice(8);
                Assert.NotNull(f.Control.PanPreviewImageForTesting);
                f.Clock.Advance(100);
                f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
                await Eventually(() => f.Model.Snapshot.Camera != before
                    && f.Adapter.SnapshotForTesting?.Camera == f.Model.Snapshot.Camera
                    && f.Control.Center == f.Model.Snapshot.Camera.Center);
                var point = new Point(110, 160);
                var pointer = new Pointer(393, PointerType.Mouse, true);
                f.Control.RaiseEvent(new PointerPressedEventArgs(f.Control, pointer, f.Window, point, 1,
                    new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));

                // Start the real Single worker while admission is held so the
                // test can deliver its completed raster during the second press.
                await Eventually(() => (candidate ??= f.Adapter.TryAcquireFrameCandidate()) is not null);
                Assert.True(candidate!.Identity.IsComplete);
                var final = candidate.Identity;
                var start = typeof(MapControl).GetMethod("TryStartSeparatedFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True((bool)start.Invoke(f.Control, [candidate])!);
                candidate = null; // The worker owns the frame.
                await Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting).WaitAsync(TimeSpan.FromSeconds(5));
                transfer.SetValue(f.Control, false);
                f.RenderWithoutDrawing();
                var ready = ControlField("_readySingleWork");
                Assert.NotNull(ready.GetValue(f.Control));
                Assert.NotEqual(final, f.Control.AdapterFrameIdentityForTesting);

                var input = f.Adapter.InputSequenceForTesting;
                var invalidations = f.Control.InvalidateRequestCount;
                f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, point, 2,
                    new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
                Assert.False(f.Control.IsPanningForTesting);
                Assert.Equal(input, f.Adapter.InputSequenceForTesting);
                Assert.Equal(invalidations + 1, f.Control.InvalidateRequestCount);
                Assert.True(f.Render());
                Assert.Equal(final, f.Control.AdapterFrameIdentityForTesting);
                Assert.Null(ready.GetValue(f.Control));
                Assert.Equal(input, f.Adapter.InputSequenceForTesting);
            }
            finally
            {
                candidate?.Frame.Dispose();
                transfer.SetValue(f.Control, false);
            }
        });
}
