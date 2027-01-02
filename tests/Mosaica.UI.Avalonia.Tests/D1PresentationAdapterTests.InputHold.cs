using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

// UI side of the input hold (stage 6 restore fix, impl-design.md 5th edition):
// target confirmation, the single resend, the non-input Apply boundary and the
// held acquisition on the existing worker slot.
public sealed partial class D1PresentationAdapterTests
{
    private sealed class HoldFixture : IAsyncDisposable
    {
        internal MapControl Control { get; } = new();
        internal Window Window { get; }
        internal AvaloniaMapPresentationAdapter Adapter { get; }
        internal A1DeferredAdapter Deferred { get; }
        internal MapModel Model { get; }
        internal Setup Setup { get; }
        internal CompositionCapture? Capture { get; private set; }
        internal MapSnapshot Initial { get; private set; } = null!;

        internal HoldFixture(int lineY = 220, double zoom = 1)
        {
            Setup = CreatePixelContent("input-hold", "#ff0000", "credit", PixelLineTileAtY(lineY));
            Window = new Window { Width = 320, Height = 320, Content = Control };
            Adapter = Control.CreatePresentationAdapterForTesting();
            Adapter.SetAttached(true);
            Deferred = new A1DeferredAdapter(Adapter);
            Model = new MapModel(Deferred, new MapCamera(new LngLat(0, 0), zoom), new MapViewport(320, 320, 1));
        }

        internal async Task Start()
        {
            Model.SetContent(Setup.Content);
            await Model.StartAsync();
            Initial = Model.Snapshot;
            await Adapter.ApplyAsync(Initial, CancellationToken.None);
            Window.Show();
            await Eventually(() =>
            {
                using var frame = Window.CaptureRenderedFrame();
                return Control.AdapterFrameIdentityForTesting?.IsComplete == true && !Control.SeparatedFramePendingForTesting;
            });
            Capture = new CompositionCapture(Control);
            DrawWhole();
        }

        internal bool DrawWhole()
        {
            using var feature = new InjectedSkiaFeature(320, 320, 1);
            return Capture!.Draw(feature);
        }

        internal async Task Input(MapCamera camera)
        {
            Assert.True(Adapter.RequestCamera(camera));
            Capture!.DeliverMessages();
            await Task.Yield();
        }

        internal void Deliver(HostingInputOriginResult result)
        {
            Adapter.DeliverInputOriginResultForTesting(result);
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            Capture?.Dispose();
            Window.Close();
            await Control.DisposeAsync();
            await Model.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelHoldRejectsAnOlderIncompleteCandidateWhileItsPictureDraws(bool standIn) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var frame = f.Control.AdapterFrameLifetimeForTesting!.Frame;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.Capture!.Submit();
            Assert.True(f.DrawWhole());
            if (standIn)
                await f.Input(new MapCamera(new LngLat(1, 0), f.Initial.Camera.Zoom));
            Assert.True(f.Adapter.RequestRelativeZoom(-1, new ScreenPoint(48, 48)));
            f.Capture!.DeliverMessages();
            var handler = f.Control.CompositionHandlerForTesting!;
            if (standIn)
            {
                Assert.False(Assert.IsType<PresentationHoldTarget>(handler.HoldTarget).FollowsDrag);
                Assert.NotNull(handler.StandInForTesting);
            }
            else Assert.Null(handler.HoldTarget);
            Assert.True(f.DrawWhole());
            Assert.False(f.Control.PanPreviewActiveForTesting);

            // Isolate the wheel retention from the accepted frame that supplied its pixels.
            var ownerField = ControlField("_adapterFrameOwner");
            var owner = ownerField.GetValue(f.Control);
            ownerField.SetValue(f.Control, null);
            try { Assert.False(CanPresentOlderIncomplete(f.Control, f.Adapter, frame)); }
            finally { ownerField.SetValue(f.Control, owner); }
        });

    private static bool CanPresentOlderIncomplete(MapControl control, AvaloniaMapPresentationAdapter adapter,
        MultiSourceMapFrame frame)
    {
        var request = adapter.GetAcquisitionRequest()!.Value;
        var identity = adapter.CreateFrameIdentityForTesting(false, 1, 0, request.Sequence - 1);
        var candidate = new AdapterFrameCandidate(frame, identity, request.Snapshot.Attribution, request.Snapshot);
        var canPresent = typeof(MapControl).GetMethod("CanPresentOlderIncompleteFrame",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return Assert.IsType<bool>(canPresent.Invoke(control, [adapter, candidate]));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("pan")]
    [InlineData("zoom")]
    [InlineData("outside")]
    [InlineData("release")]
    public Task InputHold_DragPlacesTheHeldMapAtTheRequestedCamera(string path) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture(lineY: 0, zoom: 4);
            await f.Start();
            var capture = f.Capture!;
            var initial = capture.Submit();
            using var before = new InjectedSkiaFeature(320, 320, 1);
            Assert.True(capture.Draw(before));
            using var original = before.Snapshot();
            Assert.True(IsRed(original.GetPixel(2, 160)));

            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            var handler = f.Control.CompositionHandlerForTesting!;
            f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            // Exercise the compositor stand-in when a press preview is unavailable.
            handler.SetPressHold(null);
            // The retained raster has padding on both sides of the viewport.
            var end = new Point(path == "outside" ? 1060 : 700, 160);
            ControlField("_suppressRetainedFrameForPanPreview").SetValue(f.Control, 1);
            MoveBeforeNextRender(f.Control, f.Window, end);
            capture.DeliverMessages();
            var dragHold = Assert.IsType<PresentationHoldTarget>(handler.HoldTarget);
            Assert.Equal(initial.Stamp, handler.StandInForTesting?.Stamp);

            if (path == "zoom")
            {
                // The requested camera has advanced a zoom while the drawn pixels are still at the old zoom.
                var zoom = initial.Position.Zoom - 3;
                await f.Input(new(WebMercator.Unproject(dragHold.Center!.Value), zoom));
                Assert.Equal(zoom, handler.HoldTarget?.Zoom);
            }
            if (path == "release")
            {
                f.Window.MouseUp(end, MouseButton.Left);
                capture.DeliverMessages();
                Assert.False(f.Control.IsPanningForTesting);
                var releaseHold = Assert.IsType<PresentationHoldTarget>(handler.HoldTarget);
                Assert.NotEqual(dragHold.Generation, releaseHold.Generation);
            }

            CheckPixels();
            if (path == "release") CheckPixels(); // another compositor draw with no replacement

            void CheckPixels()
            {
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.Equal(path != "outside", capture.Draw(feature));
                using var pixels = feature.Snapshot();
                Assert.Equal(InjectedSkiaFeature.Sentinel, pixels.GetPixel(2, 160));
                if (path != "outside")
                    Assert.True(IsRed(pixels.GetPixel(path == "zoom" ? 250 : 200, 160)));
                if (path == "zoom")
                    Assert.Equal(InjectedSkiaFeature.Sentinel, pixels.GetPixel(85, 160));
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_NoOpWithItsFrameAlreadyDrawnResendsThatImageOnceAndReleases() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            var messages = new List<PresentationMessage>();
            var outsideRender = new List<PresentationMessage>();
            var depth = typeof(MapControl).GetField("_presentationRenderDepth",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var sink = f.Control.PresentationMessageSinkForTesting!;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                messages.Add(message);
                if ((int)depth.GetValue(f.Control)! == 0) outsideRender.Add(message);
                sink(message);
            };

            // No frame acquisition at all: only the resend of the existing,
            // already drawn image can release this hold.
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            await f.Input(f.Initial.Camera); // a real NoOp
            Assert.NotEqual(0, f.Control.CompositionHoldGenerationForTesting);
            var generation = f.Control.CompositionHoldGenerationForTesting;
            Assert.True(handler.HasStandIn);
            Assert.True(f.DrawWhole()); // the drawn map stays while empty

            f.Deliver(f.Deferred.Results.Last());
            Assert.Equal(HostingInputOriginOutcome.NoOp, f.Deferred.Results.Last().Outcome);
            // The resolution itself resends the existing accepted image (not a
            // Render path), once; nothing is rebuilt.
            Assert.Contains(outsideRender, m => m.Packet?.HoldReplacement?.Generation == generation);
            var resent = messages.Where(m => m.Packet?.HoldReplacement?.Generation == generation).ToList();
            Assert.Single(resent);
            f.Capture!.DeliverMessages();
            Assert.True(f.DrawWhole());
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            Assert.Null(handler.HoldTarget);
            // A further render does not resend again.
            f.Capture.Submit();
            Assert.Single(messages, m => m.Packet?.HoldReplacement?.Generation == generation);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_NoOpBeforeTheEarlierChangeIsAppliedWaitsForThatApply() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            var zoomed = new MapCamera(f.Initial.Camera.Center, 1.25);
            await f.Input(zoomed);                       // Changed (s1), not applied yet
            var changed = f.Deferred.Results.Last();
            var changedSnapshot = f.Model.Snapshot;
            await f.Input(zoomed);                       // NoOp (s2) on the same camera
            var noOp = f.Deferred.Results.Last();
            Assert.Equal(HostingInputOriginOutcome.Changed, changed.Outcome);
            Assert.Equal(HostingInputOriginOutcome.NoOp, noOp.Outcome);
            var generation = f.Control.CompositionHoldGenerationForTesting;

            f.Deliver(changed);
            f.Deliver(noOp);
            // The adapter's snapshot is still the old one: not a target.
            Assert.Null(f.Control.CompositionHoldConfirmedForTesting);
            f.Capture!.Submit();
            Assert.NotNull(handler.HoldTarget);

            var marked = new List<PresentationPacket>();
            var sink = f.Control.PresentationMessageSinkForTesting!;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                if (message.Packet?.HoldReplacement is not null) marked.Add(message.Packet);
                sink(message);
            };
            await f.Adapter.ApplyAsync(changedSnapshot, CancellationToken.None);
            Assert.Same(changedSnapshot, f.Control.CompositionHoldConfirmedForTesting);
            await Eventually(() =>
            {
                f.Capture.Submit();
                f.DrawWhole();
                Dispatcher.UIThread.RunJobs();
                return f.Control.CompositionHoldGenerationForTesting == 0;
            });
            // Released only by a replacement for the inherited (1.25) camera.
            Assert.NotEmpty(marked);
            Assert.All(marked, packet =>
            {
                Assert.Equal(generation, packet.HoldReplacement!.Value.Generation);
                Assert.Equal(1.25, packet.Position.Zoom);
            });
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_ANonInputApplyEndsTheHoldAndTheNewStateIsDrawn() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            await f.Input(new MapCamera(f.Initial.Camera.Center, 1.25));
            Assert.True(handler.HasStandIn);

            f.Model.SetCamera(new MapCamera(f.Initial.Camera.Center, 1.5)); // the app moves the camera
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            f.Capture!.DeliverMessages();
            Assert.False(handler.HasStandIn);
            Assert.Null(handler.HoldTarget);
            await Eventually(() =>
            {
                f.Capture.Submit();
                return f.DrawWhole() && f.Control.CompositionPacketForTesting?.Position.Zoom == 1.5;
            });
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("changed")]
    [InlineData("other-camera")]
    [InlineData("superseded")]
    [InlineData("failure")]
    [InlineData("app-camera")]
    public Task InputHold_AMarkerApplyBeforeTheResultKeepsThePicture(string next) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            await f.Input(new MapCamera(f.Initial.Camera.Center, 1.25));
            var changed = f.Deferred.Results.Last();
            var generation = f.Control.CompositionHoldGenerationForTesting;
            if (next == "other-camera") f.Model.SetCamera(new MapCamera(f.Initial.Camera.Center, 1.5));
            for (var i = 0; i < 2; i++)
            {
                if (i == 0) f.Model.AddOverlay(ContinuationMarker(0)); else f.Model.UpdateOverlay(ContinuationMarker(5));
                await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
                f.Capture!.Submit();
                Assert.Equal(generation, f.Control.CompositionHoldGenerationForTesting);
                Assert.True(handler.HasStandIn);
                Assert.True(f.DrawWhole());
            }

            if (next == "app-camera")
            {
                f.Model.SetCamera(new MapCamera(f.Initial.Camera.Center, 1.5));
                await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
            }
            else if (next == "superseded") f.Deliver(changed with { Outcome = HostingInputOriginOutcome.Superseded });
            else if (next == "failure")
            {
                f.Adapter.DeliverInputOriginCallbackFailureForTesting(changed.InputSequence);
                Dispatcher.UIThread.RunJobs();
            }
            else f.Deliver(changed);
            if (next != "changed") Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            else Assert.Same(f.Model.Snapshot, f.Control.CompositionHoldConfirmedForTesting);
            if (next == "failure") return; // The formal frame itself still waits for a result.
            if (next == "app-camera") f.Deliver(changed);
            await Eventually(() =>
            {
                f.Capture!.Submit();
                f.DrawWhole();
                Dispatcher.UIThread.RunJobs();
                return f.Control.CompositionHoldGenerationForTesting == 0
                    && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                    && f.Control.CompositionPacketForTesting?.Position.Zoom == f.Model.Snapshot.Camera.Zoom;
            });
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_RenderBeforeDeliveryPreservesTheFormalReplacement() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            await f.Input(new MapCamera(f.Initial.Camera.Center, 1.25));
            var generation = f.Control.CompositionHoldGenerationForTesting;
            Assert.NotEqual(0, generation);
            var capture = f.Capture!;
            var sink = f.Control.PresentationMessageSinkForTesting!;
            PresentationPacket? formal = null;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                if (message.Packet?.HoldReplacement?.Generation == generation)
                    formal ??= message.Packet;
                sink(message);
            };
            f.Deliver(f.Deferred.Results.Last());
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
            await Eventually(() =>
            {
                if (formal is null) capture.Submit(deliver: false);
                return formal is not null;
            });

            var resent = capture.Submit(deliver: false);
            Assert.Same(formal!.Images, resent.Images);
            Assert.Equal(formal.HoldReplacement, resent.HoldReplacement);
            Assert.Null(resent.HoldProvisional);
            capture.DeliverMessages();
            Assert.True(f.DrawWhole());
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            Assert.Null(f.Control.CompositionHandlerForTesting!.HoldTarget);
        });

    // Code review P2-2: a wheel during a hold never takes the keep path, so a
    // resend cannot carry an older generation's replacement mark.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AWheelDuringAHoldStartsANewGenerationInsteadOfKeep() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var zoomed = new MapCamera(f.Initial.Camera.Center, 1.25);
            await f.Input(zoomed);
            f.Deliver(f.Deferred.Results.Last());
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
            var first = f.Control.CompositionHoldGenerationForTesting;
            var messages = new List<PresentationMessage>();
            f.Control.PresentationMessageSinkForTesting = messages.Add; // keep any marked packet undelivered
            await Eventually(() =>
            {
                using (var target = new global::Avalonia.Media.Imaging.RenderTargetBitmap(new global::Avalonia.PixelSize(320, 320)))
                using (var context = target.CreateDrawingContext())
                    f.Control.Render(context);
                return f.Control.CompositionPacketForTesting?.HoldReplacement?.Generation == first;
            });
            messages.Clear();
            Assert.True(f.Adapter.RequestRelativeZoom(1, new ScreenPoint(160, 160)));
            Assert.NotEmpty(messages);
            Assert.All(messages, m => Assert.Null(m.Packet?.HoldReplacement));
            var hold = Assert.Single(messages, m => m.Packet is null).Hold;
            Assert.NotNull(hold);
            Assert.True(hold.Generation > first);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_APanPreviewRightIsRevokedWhenThePreviewIsReplaced() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            using var bitmap = new SkiaSharp.SKBitmap(320, 320);
            f.Control.SeedPanPreviewForTesting(SkiaSharp.SKImage.FromBitmap(bitmap),
                f.Control.AdapterFrameLifetimeForTesting!.Frame.Viewport, f.Initial.Camera.Center);
            var preview = f.Control.PanPreviewImageForTesting!;
            var method = typeof(MapControl).GetMethod("PreviewHoldRight",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var right = (PanPreviewDisplayEligibility)method.Invoke(f.Control, [preview])!;
            Assert.True(right.IsEligible);
            Assert.Same(right, method.Invoke(f.Control, [preview]));
            typeof(MapControl).GetMethod("SetPanPreviewImage",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(f.Control, [null]);
            Assert.False(right.IsEligible);
        });

    // Re-review P2-1: an expected hold that cannot borrow is reported back
    // once, and the UI resumes its ordinary path without another input.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AnExpectedHoldThatCannotBorrowResumesTheUiWithoutInput() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            var drawn = f.Control.CompositionPacketForTesting!; // drawn whole by Start
            var held = new List<PresentationMessage>();
            var sink = f.Control.PresentationMessageSinkForTesting!;
            f.Control.PresentationMessageSinkForTesting = held.Add; // undelivered for now
            Assert.True(f.Adapter.RequestCamera(new MapCamera(f.Initial.Camera.Center, 1.25)));
            Assert.True(f.Control.CompositionHoldDisplayedForTesting); // expected, pending
            f.Deliver(f.Deferred.Results.Last());
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);

            drawn.Images.Close();                 // the borrow will fail
            f.Control.PresentationMessageSinkForTesting = sink;
            foreach (var message in held) handler.Apply(message);
            Assert.Null(handler.HoldTarget);       // nothing held: no hold at all
            Assert.Null(handler.StandInForTesting);
            f.DrawWhole();                         // runs the posted release
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
            await Eventually(() =>
            {
                f.Capture!.Submit();
                return f.DrawWhole() && f.Control.CompositionPacketForTesting?.Position.Zoom == 1.25;
            });
        });

    // Re-review P2-2: with a live drag pending-center intent during a hold,
    // no synchronous UI acquisition and no repeated acquisition of one key.
    // (This scenario does not progress on HEAD either: a known open issue.)
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_ALivePendingCenterNeverFallsBackToSynchronousAcquisitionOrLoops() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            await f.Start();
            using var capture = new CompositionCapture(f.Control);
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                capture.Submit();
                Assert.True(capture.Draw(feature)); // drawn whole before the drag
            }
            var sync = 0;
            var frames = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            f.Adapter.AfterFrameAcquiredForTesting = () => Interlocked.Increment(ref frames);
            f.Control.PanCenterPostForTesting = _ => { };
            f.Source.HoldAllTiles();
            f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            // The first move cannot capture a preview: it takes the camera path
            // and starts an input hold over the drawn map.
            var suppress = ControlField("_suppressRetainedFrameForPanPreview");
            suppress.SetValue(f.Control, 1);
            MoveBeforeNextRender(f.Control, f.Window, new Point(170, 160));
            suppress.SetValue(f.Control, 0);
            capture.DeliverMessages();
            Assert.True(f.Control.CompositionHoldDisplayedForTesting);
            // Later moves capture a preview and leave a live pending-center intent.
            // The camera update from the first move must no longer be applying:
            // during apply there is no acquisition request to overtake.
            await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting)
                && f.Adapter.GetAcquisitionRequest() is not null);
            MoveBeforeNextRender(f.Control, f.Window, new Point(560, 160));
            MoveBeforeNextRender(f.Control, f.Window, new Point(1480, 160));
            Assert.NotNull(PendingCenter(f.Control));
            f.Source.ReleaseHeldTile();
            await Eventually(() => { capture.Submit(); return !f.Control.HeldAcquisitionRunningForTesting; });
            var request = f.Adapter.GetAcquisitionRequest();
            var starts = f.Control.HeldAcquisitionStartsForTesting;
            for (var i = 0; i < 10; i++) { capture.Submit(); await Task.Delay(10); }
            Assert.Equal(0, sync);
            if (f.Adapter.GetAcquisitionRequest() == request)
                Assert.Equal(starts, f.Control.HeldAcquisitionStartsForTesting); // no loop on one key
        });

    // Re-re-review P2: when the hold yielded its acquisition to a live
    // pending-center post and that post consumes the intent without a
    // submission, the same hold generation resumes its worker acquisition once
    // (the ordinary-candidate path: no pan buffer is submitted).
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AYieldedPostThatSubmitsNothingResumesTheWorkerOnce() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new DragPendingFixture();
            await f.Start();
            using var capture = new CompositionCapture(f.Control);
            using (var feature = new InjectedSkiaFeature(320, 320, 1))
            {
                capture.Submit();
                Assert.True(capture.Draw(feature)); // drawn whole before the drag
            }
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false; // no acquisition yet
            Action? posted = null;
            f.Control.PanCenterPostForTesting = callback => posted = callback;
            f.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            var suppress = ControlField("_suppressRetainedFrameForPanPreview");
            suppress.SetValue(f.Control, 1);
            MoveBeforeNextRender(f.Control, f.Window, new Point(170, 160)); // camera path: an input hold
            suppress.SetValue(f.Control, 0);
            capture.DeliverMessages();
            await Eventually(() => ReferenceEquals(f.Model.Snapshot, f.Adapter.SnapshotForTesting)
                && f.Adapter.GetAcquisitionRequest() is not null);
            Assert.True(f.Control.CompositionHoldDisplayedForTesting);
            var generation = f.Control.CompositionHoldGenerationForTesting;

            // A live intent whose post will consume it without a submission
            // (its center is not the current input center).
            var request = f.Adapter.GetAcquisitionRequest()!.Value;
            var type = typeof(MapControl).GetNestedType("PendingPanCenter", System.Reflection.BindingFlags.NonPublic)!;
            var intent = Activator.CreateInstance(type, new LngLat(30, 0),
                typeof(MapControl).GetProperty("_panInteractionEpoch",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(f.Control)!,
                f.Adapter, f.Adapter.SnapshotForTesting!,
                (long?)request.Generation, (long?)request.Submission, f.Adapter.InputSequenceForTesting,
                f.Control.Bounds.Size, 1.0, null)!;
            ControlField("_pendingPanCenter").SetValue(f.Control, intent);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
            var starts = f.Control.HeldAcquisitionStartsForTesting;
            capture.Submit(); // the hold yields to the intent's post at the end of this Render
            Assert.NotNull(posted);
            Assert.Equal(starts, f.Control.HeldAcquisitionStartsForTesting);
            var buffer = f.Adapter.PanBufferGenerationForTesting;
            var invalidations = 0;
            var observer = MapControl.InvalidateVisualObserverForTesting;
            MapControl.InvalidateVisualObserverForTesting = () => invalidations++;
            try { posted!(); }
            finally { MapControl.InvalidateVisualObserverForTesting = observer; }
            Assert.Equal(1, invalidations); // the resume itself requests the Render
            Assert.Null(PendingCenter(f.Control));
            Assert.Equal(1, f.Control.HeldYieldResumesForTesting);
            Assert.Equal(generation, f.Control.CompositionHoldGenerationForTesting);
            Assert.Equal(buffer, f.Adapter.PanBufferGenerationForTesting); // no buffer submission
            // Only the window's own rendering: a Render arrives only if the
            // resume requested one.
            await Eventually(() =>
            {
                using var frame = f.Window.CaptureRenderedFrame();
                return f.Control.HeldAcquisitionStartsForTesting > starts;
            });
            Assert.Equal(0, sync);
            Assert.Equal(1, f.Control.HeldYieldResumesForTesting); // once only
        });

    // Code review P2-1: the UI must not fall to a synchronous acquisition
    // between sending a hold's empty selection and the compositor applying it.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_ARenderBeforeTheEmptyIsAppliedStillAcquiresOnTheWorker() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var handler = f.Control.CompositionHandlerForTesting!;
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            var held = new List<PresentationMessage>();
            f.Control.PresentationMessageSinkForTesting = held.Add; // undelivered
            Assert.True(f.Adapter.RequestCamera(new MapCamera(f.Initial.Camera.Center, 1.25)));
            f.Deliver(f.Deferred.Results.Last());
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);
            Assert.True(handler.AppliedHoldGeneration < f.Control.CompositionHoldGenerationForTesting);
            Assert.False(handler.HasStandIn); // the compositor has not seen the empty yet
            for (var i = 0; i < 3; i++)
            {
                using var target = new global::Avalonia.Media.Imaging.RenderTargetBitmap(new global::Avalonia.PixelSize(320, 320));
                using var context = target.CreateDrawingContext();
                f.Control.Render(context);
            }
            Assert.Equal(0, sync);
            Assert.True(f.Control.HeldAcquisitionStartsForTesting >= 1);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AcquiresOnTheWorkerOnceePerRequestAndResumesOnANewSequence() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = new HoldFixture();
            await f.Start();
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            // Every worker acquisition yields no candidate, so each Render reaches
            // the held start again with the same request key.
            f.Adapter.AfterFrameAcquiredForTesting = () => throw new InvalidOperationException("no candidate");
            var zoomed = new MapCamera(f.Initial.Camera.Center, 1.25);
            await f.Input(zoomed);
            f.Deliver(f.Deferred.Results.Last());
            await f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None);

            f.Capture!.Submit();
            Assert.True(f.Control.HeldAcquisitionStartsForTesting >= 1);
            await Eventually(() => { f.Capture.Submit(); return !f.Control.HeldAcquisitionRunningForTesting; });
            var starts = f.Control.HeldAcquisitionStartsForTesting;
            // The same request key is not acquired again, on any number of renders.
            for (var i = 0; i < 3; i++) f.Capture.Submit();
            Assert.Equal(starts, f.Control.HeldAcquisitionStartsForTesting);
            Assert.Equal(0, sync);
            // A readiness notification advances the session sequence: one new start.
            var request = f.Adapter.GetAcquisitionRequest()!.Value;
            Assert.True(f.Adapter.RetryAcquisition(request));
            await Eventually(() => { f.Capture.Submit(); return f.Control.HeldAcquisitionStartsForTesting == starts + 1; });
            Assert.Equal(0, sync);
        });

    // Formal measurement, mixed C: a wheel that stops inertia hands the drawn
    // inertia frame to its hold, and the same input then retires the temporary
    // inertia preview. That retirement must keep this input's hold: no later
    // hold-less empty, the stand-in draws, and no synchronous UI acquisition.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AWheelThatStopsInertiaKeepsItsHoldWhenTheTemporaryPreviewIsRetired() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var handler = f.Control.CompositionHandlerForTesting!;
            f.ReleaseFast();
            for (var i = 0; i < 2; i++) { f.Clock.Step(40); Assert.True(f.Render()); }
            f.DeliverCompositionMessages();
            var sent = WatchMessages(f.Control);
            var sync = 0;
            f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            var holdIndex = sent.FindIndex(m => m.Packet is null && m.Hold is not null);
            Assert.True(holdIndex >= 0);
            var hold = sent[holdIndex].Hold!;
            Assert.NotEqual(0, hold.HandoffToken);
            // The retirement after the hold's empty resends that same hold.
            Assert.True(sent.Count > holdIndex + 1);
            Assert.All(sent.Skip(holdIndex + 1), m => Assert.Equal(hold.Generation, m.HoldGeneration));
            var laterEmpties = sent.Skip(holdIndex + 1).Where(m => m.Packet is null).ToList();
            Assert.NotEmpty(laterEmpties); // the retirement resent the hold's own empty
            Assert.All(laterEmpties, m => Assert.Same(hold, m.Hold));
            Assert.Equal(hold.Generation, f.Control.CompositionHoldGenerationForTesting);
            f.DeliverCompositionMessages();
            Assert.Equal(hold.Generation, handler.HoldTarget?.Generation);
            Assert.NotNull(handler.StandInForTesting);
            // The first compositor draw after the wheel is the handed-over map.
            Assert.True(f.DrawAndDispatchPosts());
            Assert.Null(handler.HitEvidence);
            f.RenderWithoutDrawing(deliver: false);
            Assert.True(f.Control.CompositionHoldDisplayedForTesting);
            Assert.Equal(0, sync);
        });

    // Code review P2 (5th): only the input emitting itself keeps its hold when
    // it retires the temporary preview. The shared retirement called by any
    // other path (Apply, pan-buffer ends: no input number) or naming another
    // input expires the hold as before, even while the inertia preview lives.
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("apply")]
    [InlineData("other-input")]
    public Task InputHold_ARetirementNotFromTheHoldingInputEndsTheHold(string caller) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.ReleaseFast();
            for (var i = 0; i < 2; i++) { f.Clock.Step(40); Assert.True(f.Render()); }
            f.DeliverCompositionMessages();
            var sent = new List<PresentationMessage>();
            var next = f.Control.PresentationMessageSinkForTesting!;
            PresentationHoldTarget? hold = null;
            var keptBeforeRetirement = false;
            f.Control.PresentationMessageSinkForTesting = m =>
            {
                sent.Add(m);
                next(m);
                if (hold is not null || m.Packet is not null || m.Hold is null) return;
                // The wheel's hold was just sent; its own retirement has not run.
                hold = m.Hold;
                keptBeforeRetirement = f.Control.CompositionHoldGenerationForTesting == hold.Generation;
                var input = f.Adapter.InputSequenceForTesting;
                if (caller == "apply") f.Control.RetireTemporaryPanPreviewForNewRequest();
                else f.Control.RetireTemporaryPanPreviewForNewRequest(preserveSingle: true, inputSequence: input - 1);
            };
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            Assert.NotNull(hold);
            Assert.True(keptBeforeRetirement);
            var holdIndex = sent.FindIndex(m => ReferenceEquals(m.Hold, hold));
            Assert.Contains(sent.Skip(holdIndex + 1), m => m.Packet is null && m.Hold is null && m.HoldGeneration == 0);
            Assert.Equal(0, f.Control.CompositionHoldGenerationForTesting);
        });

    // Mixed A: a wheel after an ordinary (non-inertia) release does not take
    // that path; it sends no hold-less empty and keeps drawing a map.
    [Trait("Category", "E2E")]
    [Fact]
    public Task InputHold_AWheelAfterAnOrdinaryReleaseSendsNoHoldlessEmpty() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            f.MoveTwice();
            f.Clock.Advance(400);
            f.Window.MouseUp(new Point(212, 160), MouseButton.Left);
            for (var i = 0; i < 4; i++)
            {
                f.Render();
                if (f.Clock.Count > 0) f.Clock.Step(30); else f.Clock.Advance(30);
                await Task.Delay(20);
            }
            Assert.False(f.Control.IsPanningForTesting);
            f.DeliverCompositionMessages();
            var sent = WatchMessages(f.Control);
            Assert.True(f.Control.ApplyWheelForTesting(1, new Point(160, 160)));
            Assert.NotEmpty(sent);
            Assert.DoesNotContain(sent, m => m.Packet is null && m.Hold is null);
            f.DeliverCompositionMessages();
            Assert.True(f.DrawAndDispatchPosts());
        });

    // Records each message the control sends, then passes it on unchanged.
    private static List<PresentationMessage> WatchMessages(MapControl control)
    {
        var sent = new List<PresentationMessage>();
        var next = control.PresentationMessageSinkForTesting!;
        control.PresentationMessageSinkForTesting = m => { sent.Add(m); next(m); };
        return sent;
    }
}
