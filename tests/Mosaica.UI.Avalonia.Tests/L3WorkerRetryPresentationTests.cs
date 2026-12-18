using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class L3WorkerRetryPresentationTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task FirstCompleteSingleCanStillAppearAfterUnmovedClick(bool click, bool drag) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(80, 80, 1));
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            var acquisitions = 0;
            var cameraRequests = 0;
            var viewportRequests = 0;
            var assetRequests = 0;
            var settled = false;
            Task? task = null;
            object? work = null;
            var adoptedLifetimes = new List<AcceptedFrameLifetime>();
            control.PresentationMessageSinkForTesting = message =>
            {
                if (message.Packet is not null && control.AdapterFrameLifetimeForTesting is { } lifetime)
                    adoptedLifetimes.Add(lifetime);
            };
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            control.BeforeSingleGenerationForTesting = lifetime =>
            {
                Interlocked.Increment(ref starts);
                var currentSequence = adapter.SessionForTesting.InvalidationSequence;
                if (!Volatile.Read(ref settled) || lifetime.Frame.InvalidationSequence != currentSequence) return;
                Console.WriteLine($"gate click={click}; frameSequence={lifetime.Frame.InvalidationSequence}; sessionSequence={currentSequence}");
                entered.TrySetResult(lifetime);
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("initial Single gate");
            };
            adapter.AfterFrameAcquiredForTesting = () => Interlocked.Increment(ref acquisitions);
            window.Show();
            try
            {
                // Background-only content has no tile/source or asset progression.
                var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
                    {"version":8,"sources":{},"layers":[{"id":"background","type":"background",
                    "paint":{"background-color":"#0044aa"}}]}
                    """), new StyleBaseLocation("base"));
                AttributionDeclarationInput[] declarations = [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];
                model.SetContent(new MapContent([], MapStyleBinding.Create(context.Style, declarations),
                    new StyleRuntimeBinding(context, new Resolver(() => Interlocked.Increment(ref assetRequests))),
                    [], AttributionPolicy.RequireResolved));
                await model.StartAsync();
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                using (var settleTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    while (adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting)
                        await Task.Delay(10, settleTimeout.Token);
                Volatile.Write(ref settled, true);
                Console.WriteLine($"settled click={click}; branchMonitoringCompleted={adapter.SessionForTesting.BranchMonitoringCompletionForTesting.IsCompleted}; dispatcherRunning={adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting}; sequence={adapter.SessionForTesting.InvalidationSequence}");
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    while (!entered.Task.IsCompleted)
                    {
                        using var frame = window.CaptureRenderedFrame();
                        await Task.Delay(10, timeout.Token);
                    }
                var lifetime = await entered.Task;
                task = control.SeparatedFrameTaskForTesting;
                work = typeof(MapControl).GetField("_separatedFrameWork", fields)!.GetValue(control);
                Assert.NotNull(task);
                Assert.NotNull(work);
                Assert.True(lifetime.Frame.IsComplete);
                Assert.False(lifetime.IsSeparated);
                Assert.Null(control.AdapterFrameIdentityForTesting);
                Assert.Null(control.PanPreviewImageForTesting);
                Assert.True(model.Snapshot.IsRunning);
                Assert.True(control.IsAttachedToVisualTree());
                Assert.True(adapter.IsInputEnabled);
                Assert.Empty(model.Snapshot.Content!.Sources);
                Assert.Equal(0, assetRequests);
                var request = adapter.GetAcquisitionRequest();
                var sequence = adapter.SessionForTesting.InvalidationSequence;
                var revision = model.Snapshot.Revision;
                Console.WriteLine($"precondition click={click}; running={model.Snapshot.IsRunning}; attached={control.IsAttachedToVisualTree()}; input={adapter.IsInputEnabled}; complete={lifetime.Frame.IsComplete}; accepted={control.AdapterFrameIdentityForTesting}; sources=0; assetRequests={assetRequests}; frameSequence={lifetime.Frame.InvalidationSequence}; sessionSequence={sequence}; request={request}; starts={starts}; acquisitions={acquisitions}");
                Assert.Equal(sequence, lifetime.Frame.InvalidationSequence);
                adapter.CameraRequested += (_, _) => cameraRequests++;
                adapter.ViewportRequested += (_, _) => viewportRequests++;
                if (click)
                {
                    window.MouseDown(new Point(40, 40), MouseButton.Left);
                    window.MouseUp(new Point(40, 40), MouseButton.Left);
                }
                var invalidAfterInput = (bool)work!.GetType().GetField("Invalid", fields)!.GetValue(work)!;
                var expectedCamera = model.Snapshot.Camera;
                if (drag)
                {
                    window.MouseDown(new Point(40, 40), MouseButton.Left);
                    window.MouseMove(new Point(55, 40));
                    window.MouseUp(new Point(55, 40), MouseButton.Left);
                    expectedCamera = model.Snapshot.Camera;
                    Assert.NotEqual(default, expectedCamera.Center);
                    using var applyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while (adapter.SnapshotForTesting?.Camera != expectedCamera)
                        await Task.Delay(10, applyTimeout.Token);
                }
                release.Set();
                await task!.WaitAsync(TimeSpan.FromSeconds(5));
                // Render is the only stimulus after release; no input, source release,
                // invalidation injection, private state writes or manual retry.
                var watch = Stopwatch.StartNew();
                var draws = 0;
                while (watch.Elapsed < TimeSpan.FromSeconds(5))
                {
                    using var frame = window.CaptureRenderedFrame();
                    draws++;
                    await Task.Delay(10);
                }
                var aborted = (bool)work.GetType().GetField("Aborted", fields)!.GetValue(work)!;
                var error = work.GetType().GetField("Error", fields)!.GetValue(work);
                Console.WriteLine($"result click={click}; drag={drag}; invalidAfterInput={invalidAfterInput}; aborted={aborted}; error={error}; fault={adapter.FaultForTesting}; waitMs={watch.Elapsed.TotalMilliseconds:F1}; draws={draws}; task={task.Status}; slotPending={control.SeparatedFramePendingForTesting}; disposed={lifetime.IsFrameDisposedForTesting}; ready={lifetime.HasReadyImages}; accepted={control.AdapterFrameIdentityForTesting}; sequence={sequence}->{adapter.SessionForTesting.InvalidationSequence}; requestUnchanged={request == adapter.GetAcquisitionRequest()}; revision={revision}->{model.Snapshot.Revision}; cameraRequests={cameraRequests}; viewportRequests={viewportRequests}; assets={assetRequests}; starts={starts}; acquisitions={acquisitions}");
                Assert.Null(error);
                Assert.Null(adapter.FaultForTesting);
                // This behavior assertion precedes diagnostic state checks so the
                // press-cancellation mutant fails because the first image is lost.
                Assert.NotNull(control.AdapterFrameIdentityForTesting);
                Assert.False(invalidAfterInput);
                Assert.Equal(drag, aborted);
                Assert.False(control.SeparatedFramePendingForTesting);
                if (!drag)
                {
                    Assert.Equal(sequence, adapter.SessionForTesting.InvalidationSequence);
                    Assert.Equal(request, adapter.GetAcquisitionRequest());
                    Assert.Equal(revision, model.Snapshot.Revision);
                    Assert.Equal(0, cameraRequests);
                    Assert.Equal(1, starts);
                    Assert.Equal(1, acquisitions);
                    Assert.False(lifetime.IsFrameDisposedForTesting);
                    Assert.True(lifetime.HasReadyImages);
                }
                else
                {
                    Assert.True(model.Snapshot.Revision > revision);
                    Assert.True(cameraRequests > 0);
                    Assert.True(lifetime.IsFrameDisposedForTesting);
                    Assert.DoesNotContain(lifetime, adoptedLifetimes);
                    Assert.NotSame(lifetime, control.AdapterFrameLifetimeForTesting);
                }
                Assert.Equal(0, viewportRequests);
                Assert.Equal(0, assetRequests);
                // Expected product behavior: even a click must not lose the first image.
                Assert.NotNull(control.AdapterFrameIdentityForTesting);
                Assert.Equal(expectedCamera, control.AdapterAcceptedSnapshotForTesting!.Camera);
                Assert.Equal(model.Snapshot.Revision, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);
                Assert.Equal(adapter.SessionViewportForTesting.Camera, control.AdapterFrameLifetimeForTesting!.Frame.Viewport.Camera);
                Assert.Equal(adapter.SessionForTesting.Generation, control.AdapterFrameIdentityForTesting.Value.SessionGeneration);
                Assert.Contains(control.AdapterFrameLifetimeForTesting, adoptedLifetimes);
            }
            finally
            {
                release.Set();
                if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
                control.BeforeSingleGenerationForTesting = null;
                adapter.AfterFrameAcquiredForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }
        });

    private sealed class Resolver(Action requested) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        { requested(); throw new InvalidOperationException("Background has no glyph requests."); }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        { requested(); throw new InvalidOperationException("Background has no sprite requests."); }
    }
}
