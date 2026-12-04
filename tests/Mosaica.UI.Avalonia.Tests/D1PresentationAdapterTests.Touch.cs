using Avalonia;
using Avalonia.Input;
using BindingFlags = System.Reflection.BindingFlags;
using Mosaica.Control;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Fact]
    public Task TouchPinchEndsWithBothSegmentsWithoutWaitingForAnotherMove() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var original = f.Model.Snapshot;
            var sequence = f.Adapter.InputSequenceForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            Assert.Equal(0, f.Clock.Count);
            TouchMove(f, a, 70);
            TouchMove(f, b, 190);
            TouchRelease(f, b, 230); // terminal sample beyond the last Move
            TouchMove(f, a, 82);
            TouchRelease(f, a, 94);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            f.Clock.Step(16);
            var pair = f.Model.Snapshot;
            Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(original.Camera.Zoom + 1, pair.Camera.Zoom, 10);
            AssertMapsTo(original, pair, 120, 150);
            f.Clock.Step(16);
            var final = f.Model.Snapshot;
            Assert.Equal(sequence + 2, f.Adapter.InputSequenceForTesting);
            Assert.Equal(pair.Camera.Zoom, final.Camera.Zoom);
            AssertMapsTo(pair, final, 70, 94);
            Assert.Equal(0, f.Clock.Count);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, final));
        });

    [Theory]
    [InlineData("third")]
    [InlineData("capture")]
    [InlineData("zero")]
    public Task TouchPinchDropsOldReservationsAtBoundaries(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var sequence = f.Adapter.InputSequenceForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchMove(f, a, 94); // obsolete one-finger reservation
            TouchPress(f, b, 160);
            f.Clock.Step(16);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            TouchMove(f, a, 102);
            Assert.Equal(1, f.Clock.Count);
            if (boundary == "third") TouchPress(f, TouchFinger(3), 200);
            else if (boundary == "capture") a.Capture(null);
            else TouchMove(f, a, 160);
            f.Clock.Step(16);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
        });

    [Theory]
    [InlineData("success")]
    [InlineData("external")]
    public Task TouchDoubleTapUsesOneConditionalExactZoom(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(zoom: 2.13);
            var sequence = f.Adapter.InputSequenceForTesting;
            var original = f.Model.Snapshot;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 120);
            TouchRelease(f, a, 120);
            Assert.Equal(0, f.Clock.Count);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            f.Clock.Advance(100);
            if (path == "external")
                f.Model.SetCamera(new MapCamera(new(11, 9), 3));
            TouchPress(f, b, 122);
            TouchRelease(f, b, 122);
            if (path == "external")
            {
                Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
                Assert.Equal(3, f.Model.Snapshot.Camera.Zoom);
            }
            else
            {
                Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
                Assert.Equal(3.13, f.Model.Snapshot.Camera.Zoom, 10);
                AssertMapsTo(original, f.Model.Snapshot, 122, 122);
                S5Click(f.Control, new Pointer(99, PointerType.Mouse, true), new(122, 160), 2);
                Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TouchPinchUsesOnlyWorkersWithOrWithoutAnImage(bool withImage) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            if (!withImage) f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
            var sequence = f.Adapter.InputSequenceForTesting;
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var synchronous = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => synchronous++;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            for (var i = 0; i < 5; i++) f.Render();
            if (withImage) Assert.True(f.Control.CompositionPacketForTesting?.VisualOnly);
            else Assert.Null(f.Control.CompositionPacketForTesting);
            Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
            Assert.Equal(sequence + 1, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0, synchronous);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
            Assert.Equal(0, synchronous);
        });

    [Fact]
    public Task TouchPinchDoesNotSendAnOldPacketDuringAReentrantTransfer() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var old = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var previousSink = f.Control.PresentationMessageSinkForTesting!;
            var entered = false;
            var during = new List<PresentationMessage>();
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                if (entered) { during.Add(message); return; }
                entered = true;
                f.RenderWithoutDrawing(deliver: false);
            };
            try
            {
                typeof(MapControl).GetMethod("TransferCompositionMessage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(f.Control, [new PresentationMessage(old.Stamp, old)]);
            }
            finally { f.Control.PresentationMessageSinkForTesting = previousSink; }
            Assert.True(entered);
            Assert.Empty(during);
            Assert.Null(ControlField("_touchAcquisition").GetValue(f.Control));
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
        });

    [Fact]
    public Task TouchPinchReleasesTheLoanAndWakesAtCapacityWithoutNewInput() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var pressure = Assert.IsType<RetainedImageBudget.Reservation>(f.Control.ReserveResumedCapacityForTesting(1));
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            var count = f.Adapter.InputSequenceForTesting;
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            f.Render();
            await Eventually(() => { f.Render(); return ControlField("_pairCapacityVersion").GetValue(f.Control) is not null; });
            Assert.Null(f.Control.CompositionPacketForTesting);
            await Task.Yield();
            var invalidations = (int)ControlField("_invalidateRequestCount").GetValue(f.Control)!;
            pressure.Dispose();
            await Eventually(() => (int)ControlField("_invalidateRequestCount").GetValue(f.Control)! > invalidations);
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
            Assert.Equal(count, f.Adapter.InputSequenceForTesting);
            Assert.Equal(0, sync);
        });

    [Fact]
    public Task TouchReleaseReturnsPresentationAlreadyDrawnWithoutNewInput() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var a = TouchFinger(1);
            TouchPress(f, a, 80);
            TouchMove(f, a, 100);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired)
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            Assert.NotNull(ControlField("_touchDisplay").GetValue(f.Control));
            var sequence = f.Adapter.InputSequenceForTesting;
            var identity = f.Control.AdapterFrameIdentityForTesting!.Value;
            TouchRelease(f, a, 100);
            Assert.Equal(0, f.Clock.Count);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
            var request = f.Adapter.GetAcquisitionRequest()!.Value;
            Assert.True(f.Adapter.RetryAcquisition(request));
            await Eventually(() => f.Render() && f.Control.AdapterFrameIdentityForTesting is { } updated
                && updated.InvalidationSequence != identity.InvalidationSequence);
            Assert.Equal(sequence, f.Adapter.InputSequenceForTesting);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchCancellationRevokesOnlyItsCandidate(bool capacity)
        => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            using var pressure = capacity
                ? Assert.IsType<RetainedImageBudget.Reservation>(f.Control.ReserveResumedCapacityForTesting(1)) : null;
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!capacity) f.Control.BeforeSingleGenerationForTesting = _ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            var desired = f.Model.Snapshot;
            try
            {
                await Eventually(() =>
                {
                    f.Render();
                    return capacity ? ControlField("_pairCapacityCandidate").GetValue(f.Control) is not null : entered.Task.IsCompleted;
                });
                var oldRequest = f.Adapter.GetAcquisitionRequest()!.Value;
                var oldWorker = f.Control.SeparatedFrameTaskForTesting;
                if (capacity) TouchPress(f, TouchFinger(3), 250);
                else a.Capture(null);
                Assert.Null(ControlField("_pairCapacityCandidate").GetValue(f.Control));
                if (!capacity)
                {
                    Assert.Same(oldWorker, f.Control.SeparatedFrameTaskForTesting);
                    var work = ControlField("_separatedFrameWork").GetValue(f.Control)!;
                    Assert.True((bool)work.GetType().GetField("Invalid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(work)!);
                }
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                pressure?.Dispose();
                release.Set();
                if (oldWorker is not null) await oldWorker.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, desired));
                Assert.NotEqual(oldRequest.Sequence, f.Control.AdapterFrameIdentityForTesting!.Value.InvalidationSequence);
            }
            finally { release.Set(); f.Control.BeforeSingleGenerationForTesting = null; }
        });

    [Theory]
    [InlineData("transaction")]
    [InlineData("pan")]
    public Task TouchRenderDoesNotAcquireAcrossAnOccupiedAdmissionBoundary(string boundary)
        => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            // Leave the request available, but prevent automatic dispatcher
            // renders while waiting for it from starting a worker first.
            var acquisitionCalls = 0;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => { acquisitionCalls++; return false; };
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 80);
            TouchPress(f, b, 160);
            TouchMove(f, b, 200);
            f.Clock.Step(16);
            await Eventually(() => f.Adapter.GetAcquisitionRequest() is { } request && ReferenceEquals(request.Snapshot, f.Model.Snapshot));
            var accepted = f.Control.AdapterFrameIdentityForTesting;
            var previousPacket = f.Control.CompositionPacketForTesting;
            acquisitionCalls = 0;
            var field = ControlField(boundary == "transaction" ? "_adapterPresentationTransaction" : "_frameAcquisition");
            var panCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (boundary == "transaction")
            {
                Assert.False((bool)ControlField("_adapterTransferInProgress").GetValue(f.Control)!);
                // Active is the default outcome. The gate must not inspect the
                // transaction's staged payload, or run acquisition behind it.
                field.SetValue(f.Control, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(field.FieldType));
            }
            else
            {
                var work = Activator.CreateInstance(field.FieldType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    null, [f.Adapter, f.Adapter.GetAcquisitionRequest()!.Value, new object(), f.Control.Bounds.Size, 1.0, true, null], null)!;
                field.FieldType.GetProperty("Task", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(work, panCompletion.Task);
                field.FieldType.GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(work, [false]);
                field.SetValue(f.Control, work);
            }
            try
            {
                f.RenderWithoutDrawing();
                Assert.Equal(0, acquisitionCalls);
                Assert.Equal(accepted, f.Control.AdapterFrameIdentityForTesting);
                Assert.Null(ControlField("_touchAcquisition").GetValue(f.Control));
                if (boundary == "transaction") Assert.Same(previousPacket, f.Control.CompositionPacketForTesting);
                else Assert.True(f.Control.CompositionPacketForTesting?.VisualOnly != false);
            }
            finally { field.SetValue(f.Control, null); panCompletion.TrySetResult(); }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
        });

    [Fact]
    public Task TouchDoubleTapCancellationDuringSendPreparationDoesNotReachModel() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var modelCalls = 0;
            f.Model.BeforeInputGateForTesting = _ => modelCalls++;
            var original = f.Model.Snapshot;
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 120);
            TouchRelease(f, a, 120);
            f.Clock.Advance(100);
            TouchPress(f, b, 122);
            var prepared = 0;
            f.Adapter.BeforeTouchSendForTesting = () =>
            {
                prepared++;
                f.Control.InvalidateCompositionSelection(PresentationInvalidation.Stop);
            };
            TouchRelease(f, b, 122);
            Assert.Equal(1, prepared);
            Assert.Equal(0, modelCalls);
            Assert.Same(original, f.Model.Snapshot);
            Assert.Null(ControlField("_touchDisplay").GetValue(f.Control));
        });

    [Fact]
    public Task TouchCancelledSingleRequestsRedrawOnUiAfterWorkerReleasesSlot() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var originalDispatcher = f.Control.SeparatedDispatcher;
            var dispatcher = new PairTestDispatcher();
            f.Control.SeparatedDispatcher = dispatcher;
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var offUi = 0;
            var onUiAfterRelease = 0;
            var observe = false;
            var priorObserver = MapControl.InvalidateVisualObserverForTesting;
            MapControl.InvalidateVisualObserverForTesting = () =>
            {
                if (!global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref offUi);
                else if (observe && !f.Control.SeparatedFramePendingForTesting) onUiAfterRelease++;
            };
            f.Control.BeforeSingleGenerationForTesting = _ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var a = TouchFinger(1);
            var b = TouchFinger(2);
            try
            {
                TouchPress(f, a, 80);
                TouchPress(f, b, 160);
                TouchMove(f, b, 200);
                f.Clock.Step(16);
                await Eventually(() => { f.Render(); return entered.Task.IsCompleted; });
                var worker = Assert.IsAssignableFrom<Task>(f.Control.SeparatedFrameTaskForTesting);
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                a.Capture(null);
                Assert.Same(worker, f.Control.SeparatedFrameTaskForTesting);
                var before = dispatcher.PostCount;
                release.Set();
                await Eventually(() => Volatile.Read(ref dispatcher.Pending) is not null);
                dispatcher.Complete();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                // Only these two callbacks are held by this dispatcher: the
                // invalid generation's normal notification and the touch
                // cancellation continuation. No more input or manual Render.
                await Eventually(() => dispatcher.PostCount >= before + 2 || Volatile.Read(ref offUi) != 0);
                Assert.Equal(0, Volatile.Read(ref offUi));
                Assert.False(f.Control.SeparatedFramePendingForTesting);
                observe = true;
                dispatcher.DeliverLate();
                observe = false;
                Assert.Equal(2, onUiAfterRelease);
            }
            finally
            {
                release.Set();
                if (Volatile.Read(ref dispatcher.Pending) is not null) dispatcher.Complete();
                else dispatcher.Abort();
                MapControl.InvalidateVisualObserverForTesting = priorObserver;
                f.Control.BeforeSingleGenerationForTesting = null;
                f.Control.SeparatedDispatcher = originalDispatcher;
            }
        });

    private static Pointer TouchFinger(int id) => new(id, PointerType.Touch, id == 1);
    private static Point TouchRootPoint(InertiaFixture f, double x) => f.Control.TranslatePoint(new(x, 160), f.Window)!.Value;
    private static void TouchPress(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerPressedEventArgs(f.Control, pointer, f.Window, TouchRootPoint(f, x), 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
    private static void TouchMove(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, f.Control, pointer, f.Window,
            TouchRootPoint(f, x), 2, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
    private static void TouchRelease(InertiaFixture f, IPointer pointer, double x) =>
        f.Control.RaiseEvent(new PointerReleasedEventArgs(f.Control, pointer, f.Window, TouchRootPoint(f, x), 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

    private static void AssertMapsTo(MapSnapshot before, MapSnapshot after, double source, double target)
    {
        var anchor = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(new(source, 160));
        var screen = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Project(new RenderInputPoint.World(anchor));
        Assert.InRange(Math.Abs(target - screen.X), 0, 1e-6);
        Assert.InRange(Math.Abs(160 - screen.Y), 0, 1e-6);
    }
}
