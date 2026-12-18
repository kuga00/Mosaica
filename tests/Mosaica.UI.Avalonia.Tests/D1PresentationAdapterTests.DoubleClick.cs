using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task DoubleClickS5AvaloniaMouseEventsZoomOnSecondRelease() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var at = new Point(84, 117);
            var seq = f.Adapter.InputSequenceForTesting;
            f.Window.MouseDown(at, MouseButton.Left);
            f.Window.MouseUp(at, MouseButton.Left);
            f.Window.MouseDown(at, MouseButton.Left);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.False(f.Control.IsPanningForTesting);
            f.Window.MouseUp(at, MouseButton.Left);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(3, f.Model.Snapshot.Camera.Zoom);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(14, false, 15)]
    [InlineData(14, true, 13)]
    [InlineData(12.09, false, 13.09)]
    [InlineData(12.09, true, 11.09)]
    [InlineData(TileId.MaxZoomLevel - 0.4, false, TileId.MaxZoomLevel)]
    [InlineData(0.4, true, 0)]
    public Task DoubleClickS5UsesOneExactAnchoredZoom(double zoom, bool shift, double expected) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: zoom);
            using var pointer = new Pointer(501, PointerType.Mouse, true);
            var at = new Point(84, 117);
            var before = f.Model.Snapshot;
            var seq = f.Adapter.InputSequenceForTesting;
            S5Click(f.Control, pointer, at, 1);
            S5Press(f.Control, pointer, at, 2);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.Same(f.Control, pointer.Captured);
            Assert.False(f.Control.IsPanningForTesting);
            S5Release(f.Control, pointer, at, shift);
            var after = f.Model.Snapshot;
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(expected, after.Camera.Zoom, 9);
            var point = new ScreenPoint(at.X, at.Y);
            var a = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(point);
            var b = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Unproject(point);
            Assert.InRange(Math.Abs(a.X - b.X), 0, 1e-6);
            Assert.InRange(Math.Abs(a.Y - b.Y), 0, 1e-6);
            Assert.Null(pointer.Captured);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0, true)]
    [InlineData(TileId.MaxZoomLevel, false)]
    public Task DoubleClickS5EndsMatchWheelNoOp(double zoom, bool shift) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var click = await InertiaFixture.Create(zoom: zoom);
            using var pointer = new Pointer(502, PointerType.Mouse, true);
            var at = new Point(84, 117);
            var before = click.Model.Snapshot;
            var seq = click.Adapter.InputSequenceForTesting;
            S5Click(click.Control, pointer, at, 2, shift);
            Assert.Same(before, click.Model.Snapshot);
            Assert.Equal(seq + 1, click.Adapter.InputSequenceForTesting);
            var clickPacket = click.Control.CompositionPacketForTesting;

            await using var wheel = await InertiaFixture.Create(zoom: zoom);
            var wheelBefore = wheel.Model.Snapshot;
            Assert.True(wheel.Control.ApplyWheelForTesting(shift ? -1 : 1, at));
            Assert.Same(wheelBefore, wheel.Model.Snapshot);
            var wheelPacket = wheel.Control.CompositionPacketForTesting;
            Assert.Equal(wheelPacket is null, clickPacket is null);
            Assert.Equal(wheelPacket?.Position.Zoom, clickPacket?.Position.Zoom);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DoubleClickS5BeyondThreePixelsBeginsPanFromSecondPress() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var pointer = new Pointer(503, PointerType.Mouse, true);
            var at = new Point(120, 130);
            var before = f.Model.Snapshot;
            var seq = f.Adapter.InputSequenceForTesting;
            S5Press(f.Control, pointer, at, 1);
            Assert.True(f.Control.IsPanningForTesting);
            S5Release(f.Control, pointer, at);
            var epoch = f.Control.PanInteractionEpochForTesting;
            S5Press(f.Control, pointer, at, 2);
            Assert.Same(epoch, f.Control.PanInteractionEpochForTesting);
            S5Move(f.Control, pointer, new Point(123, 130));
            Assert.False(f.Control.IsPanningForTesting);
            var end = new Point(126, 134);
            S5Move(f.Control, pointer, end);
            Assert.True(f.Control.IsPanningForTesting);
            Assert.NotSame(epoch, f.Control.PanInteractionEpochForTesting);
            S5Release(f.Control, pointer, end);
            var expected = MapInputInteraction.DragCenter(MapInputInteraction.SnapshotViewport(before),
                new ScreenPoint(at.X, at.Y), new ScreenPoint(end.X, end.Y), false);
            var actual = f.Model.Snapshot.Camera;
            Assert.Equal(expected.Longitude, actual.Center.Longitude, 9);
            Assert.Equal(expected.Latitude, actual.Center.Latitude, 9);
            Assert.Equal(before.Camera.Zoom, actual.Zoom);
            Assert.InRange(f.Adapter.InputSequenceForTesting, seq, seq + 2);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DoubleClickS5AcceptsThreePixelsOnlyOnLeftReleaseAndResetsRemainderBeforeSending() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 12.09);
            using var pointer = new Pointer(504, PointerType.Mouse, true);
            var at = new Point(120, 130);
            var end = new Point(123, 130);
            S5Click(f.Control, pointer, at, 1);
            var seq = f.Adapter.InputSequenceForTesting;
            Assert.True(f.Control.ApplyWheelForTesting(0.75, at));
            S5Press(f.Control, pointer, at, 2);
            S5Move(f.Control, pointer, end);
            S5Release(f.Control, pointer, end, button: MouseButton.Right);
            Assert.Equal(seq, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0.75, f.Control.WheelRemainderForTesting);
            double? remainderAtResult = null;
            f.Model.BeforeInputOriginNotificationForTesting = result =>
            {
                if (result.InputSequence == seq + 1) remainderAtResult = f.Control.WheelRemainderForTesting;
            };
            S5Release(f.Control, pointer, end);
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0d, remainderAtResult);
            Assert.Equal(0, f.Control.WheelRemainderForTesting);
            Assert.Equal(13.09, f.Model.Snapshot.Camera.Zoom, 9);
            Assert.True(f.Control.ApplyWheelForTesting(0.25, at));
            Assert.Equal(seq + 1, f.Adapter.InputSequenceForTesting);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("capture")]
    [InlineData("wheel")]
    [InlineData("stop")]
    [InlineData("detach")]
    public Task DoubleClickS5CancelledCandidateCannotZoomOnLateRelease(string cause) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var pointer = new Pointer(505, PointerType.Mouse, true);
            var at = new Point(120, 130);
            var seq = f.Adapter.InputSequenceForTesting;
            S5Press(f.Control, pointer, at, 2);
            Assert.Same(f.Control, pointer.Captured);
            switch (cause)
            {
                case "capture": pointer.Capture(null); break;
                case "wheel": Assert.True(f.Control.ApplyWheelForTesting(1, at)); break;
                case "stop": await f.Model.StopAsync(); break;
                case "detach": f.Window.Content = null; break;
            }
            Assert.Null(pointer.Captured);
            S5Release(f.Control, pointer, at);
            Assert.Equal(seq + (cause == "wheel" ? 1u : 0u), f.Adapter.InputSequenceForTesting);
            Assert.Equal(cause == "wheel" ? 2.25 : 2, f.Model.Snapshot.Camera.Zoom);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DoubleClickS5RetainedImageThenLatestFrameUsesWorker() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            using var block = new WheelAcquisitionBarrier(f.Control);
            try
            {
                await f.Start();
                var before = f.Control.AdapterAcceptedSnapshotForTesting!;
                using var capture = new CompositionCapture(f.Control);
                using var pointer = new Pointer(506, PointerType.Mouse, true);
                var uiThread = Environment.CurrentManagedThreadId;
                var uiBuilds = new List<AvaloniaMapPresentationAdapter.AcquisitionRequest>();
                var sequence = f.Adapter.InputSequenceForTesting + 1;
                var session = f.Adapter.SessionForTesting;
                session.FrameBuildPermitCaptureForTesting = permit =>
                {
                    // Runs after a real build starts, including candidates later dropped.
                    // The live invalidation sequence aids diagnosis; it can advance during a build.
                    if (permit.OwnerThreadId == uiThread
                        && f.Adapter.SnapshotForTesting is { } snapshot
                        && snapshot.InputOriginSequence == sequence)
                        uiBuilds.Add(new(session.Generation, session.SubmissionRevision, session.InvalidationSequence, snapshot));
                };
                block.Install();
                await f.ApplyInput(() => S5Click(f.Control, pointer, new Point(91, 123), 2));
                var requested = f.Adapter.SnapshotForTesting!;
                var retained = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                Assert.Equal(requested.Camera.Zoom, retained.Position.Zoom, 9);
                await Eventually(() => { capture.Submit(); return block.Entered.Task.IsCompleted; });
                Assert.NotEqual(Environment.CurrentManagedThreadId, block.Entered.Task.Result.Thread);
                Assert.Empty(uiBuilds);
                Assert.Same(before, f.Control.AdapterAcceptedSnapshotForTesting);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(feature));
                using (var pixels = feature.Snapshot()) Assert.Contains(pixels.Pixels, IsRed);
                var firstWorkerFrame = block.Entered.Task.Result.Frame;
                var workerCompletions = new System.Collections.Concurrent.ConcurrentQueue<(long Generation, long Submission, long Sequence)>();
                void RecordWorker(Mosaica.Hosting.Skia.MultiSourceMapFrame frame)
                {
                    if (frame.IsComplete)
                        workerCompletions.Enqueue((frame.Generation, frame.SubmissionRevision, frame.InvalidationSequence));
                }
                RecordWorker(firstWorkerFrame);
                var workerBarrier = f.Control.WheelCandidateBuiltForTesting;
                f.Control.WheelCandidateBuiltForTesting = frame => { RecordWorker(frame); workerBarrier?.Invoke(frame); };
                block.Release();
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == requested.Camera
                        && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                f.Adapter.SessionForTesting.FrameBuildPermitCaptureForTesting = null;
                Assert.Empty(uiBuilds);
                var accepted = f.Control.AdapterFrameIdentityForTesting!.Value;
                Assert.Contains((accepted.SessionGeneration, accepted.SubmissionRevision, accepted.InvalidationSequence), workerCompletions);
                Assert.True(capture.Draw(feature));
            }
            finally
            {
                f.Adapter.SessionForTesting.FrameBuildPermitCaptureForTesting = null;
                block.Release();
                await f.Close();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DoubleClickS5CaptureLossPreservesTheFirstSingle() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 320, 1));
            using var capture = new CompositionCapture(control);
            using var pointer = new Pointer(507, PointerType.Mouse, true);
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var style = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
                    {"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#00ff00"}}]}
                    """), new StyleBaseLocation("base"));
                AttributionDeclarationInput[] declarations = [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];
                model.SetContent(new MapContent([], MapStyleBinding.Create(style.Style, declarations),
                    new StyleRuntimeBinding(style, new Resolver()), [], AttributionPolicy.RequireResolved));
                await model.StartAsync();
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                control.BeforeSingleGenerationForTesting = lifetime =>
                {
                    entered.TrySetResult(lifetime);
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("First Single");
                };
                await Eventually(() => { capture.Submit(); return entered.Task.IsCompleted; });
                var first = await entered.Task;
                var task = control.SeparatedFrameTaskForTesting;
                Assert.NotNull(task);
                Assert.Null(control.AdapterFrameIdentityForTesting);
                var epoch = control.PanInteractionEpochForTesting;
                var sequence = adapter.InputSequenceForTesting;
                var at = new Point(120, 130);
                S5Press(control, pointer, at, 2);
                Assert.Same(epoch, control.PanInteractionEpochForTesting);
                Assert.False(control.IsPanningForTesting);
                pointer.Capture(null);
                S5Release(control, pointer, at);
                Assert.Same(epoch, control.PanInteractionEpochForTesting);
                Assert.Same(task, control.SeparatedFrameTaskForTesting);
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                release.Set();
                await Eventually(() => { capture.Submit(); return control.AdapterFrameIdentityForTesting is { IsComplete: true }; });
                Assert.Same(first, control.AdapterFrameLifetimeForTesting);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(feature));
            }
            finally
            {
                release.Set();
                window.Close();
                await control.DisposeAsync();
            }
        });

    private static void S5Click(MapControl c, IPointer pointer, Point p, int count, bool shift = false)
    {
        S5Press(c, pointer, p, count);
        S5Release(c, pointer, p, shift);
    }

    private static void S5Press(MapControl c, IPointer pointer, Point p, int count) =>
        c.RaiseEvent(new PointerPressedEventArgs(c, pointer, c, p, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, count));

    private static void S5Move(MapControl c, IPointer pointer, Point p) =>
        c.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, c, pointer, c, p, 2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

    private static void S5Release(MapControl c, IPointer pointer, Point p, bool shift = false, MouseButton button = MouseButton.Left) =>
        c.RaiseEvent(new PointerReleasedEventArgs(c, pointer, c, p, 3,
            new PointerPointProperties(RawInputModifiers.None,
                button == MouseButton.Left ? PointerUpdateKind.LeftButtonReleased : PointerUpdateKind.RightButtonReleased),
            shift ? KeyModifiers.Shift : KeyModifiers.None, MouseButton.Left));
}
