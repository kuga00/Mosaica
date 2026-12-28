using System.Text;
using System.Collections.Concurrent;
using System.Collections;
using System.Reflection;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    private static ViewportSnapshot ContractView(int width = 128, double dpi = 1) =>
        new(new CameraState(new WorldXY(0, 0), 0, 0, width == 1 ? new Insets(.5, 0, .5, 0) : Insets.Zero),
            new ViewportMetrics(new SizeD(width, 128), dpi));

    private static void BindContract(MultiSourceMapSession session, Setup setup) =>
        session.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
            setup.Content.Sources.Select(b => new MultiSourceBranchBinding(
                new CompositeSourceIdentity(b.ResourceKey.BindingId, b.StyleSourceId), b.Source)).ToArray());

    private static async Task<MultiSourceMapFrame> CompleteContractFrame(MultiSourceMapSession session,
        bool labels = false)
    {
        MultiSourceMapFrame? result = null;
        await Eventually(() =>
        {
            var frame = session.TryAcquireFrame();
            if (frame is { IsComplete: true } && (!labels || frame.LabelPlanForTesting.Placements.Count > 0))
            {
                result = frame;
                return true;
            }
            frame?.Dispose();
            return false;
        });
        return result!;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_WrappedGeometryPrecedesLabelsAndReleasesPinsBeforeTiles()
    {
        await using var session = new MultiSourceMapSession(ContractView(1320));
        BindContract(session, CreateLabelContent(includeGeometry: true));
        session.Start();
        using var frame = await CompleteContractFrame(session, labels: true);
        using var op = new FrameDrawOperation(frame);
        Assert.Equal(frame.HostingFrame, op.HostingFrameForTesting);
        var items = frame.Items.ToArray();
        Assert.True(items.Select(i => i.Placement).Distinct().Count() >= 3);
        Assert.Equal(items.OrderBy(i => i.DocumentLayerIndex), items);
        var plan = frame.LabelPlanForTesting;
        Assert.True(plan.PinCountForTesting > 0);
        session.SetViewport(ContractView());
        var steps = new List<string>();
        using var feature = new InjectedSkiaFeature(1320, 128, 1);
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = steps.Add;
            SkiaTileRenderer.LayerDrawObserverForTesting = _ => steps.Add("geometry");
            MultiSourceMapFrame.CleanupStageObserverForTesting = steps.Add;
            op.RenderForTesting(feature);
            Assert.Equal("BeginFrame", steps.First());
            Assert.Contains("geometry", steps);
            Assert.Single(steps, s => s == "DrawLabels");
            Assert.True(steps.LastIndexOf("geometry") < steps.IndexOf("DrawLabels"));
            Assert.False(plan.IsDisposed);
            Assert.Equal(items, frame.Items);
            foreach (var item in items)
            {
                using var pin = item.Lease.AcquireDrawPin();
                Assert.False(pin.Raw.IsDisposed);
            }
            op.Dispose();
            Assert.True(plan.IsDisposed);
            Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
            Assert.Equal(frame.LeaseCountForTesting, steps.Count(s => s == "DisposeTileLease"));
            Assert.True(steps.IndexOf("DisposeLabelPlan") > steps.IndexOf("DrawLabels"));
            Assert.True(steps.IndexOf("DisposeTileLease") > steps.IndexOf("DisposeLabelPlan"));
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
            MultiSourceMapFrame.CleanupStageObserverForTesting = null;
        }
    }

    private sealed class RefusingFeature(Exception error) : ISkiaSharpApiLeaseFeature
    {
        public ISkiaSharpApiLease Lease() => throw error;
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("Lease", "none")]
    [InlineData("Canvas", "none")]
    [InlineData("BeginFrame", "none")]
    [InlineData("geometry", "none")]
    [InlineData("DrawLabels", "none")]
    [InlineData("DrawLabels", "diagnostic")]
    [InlineData("DrawLabels", "fatal")]
    [InlineData("noop", "none")]
    [InlineData("noop", "diagnostic")]
    [InlineData("noop", "fatal")]
    public async Task LiveFrame_RenderAndReleaseHaveSeparateFailureBoundaries(string stage, string cleanup)
    {
        var noop = stage == "noop";
        await using var session = new MultiSourceMapSession(ContractView(noop ? 1 : 128));
        BindContract(session, CreateLabelContent(includeGeometry: true));
        session.Start();
        using var frame = await CompleteContractFrame(session, !noop);
        using var op = new FrameDrawOperation(frame);
        using var feature = new InjectedSkiaFeature(128, 128, 1);
        var primary = new InvalidOperationException(stage);
        Exception failure = cleanup == "fatal" ? new BadImageFormatException("fatal") : new InvalidOperationException("cleanup");
        var steps = new List<string>();
        var diagnostics = new List<string>();
        void Observe(string step)
        {
            steps.Add(step);
            if (step == stage) throw primary;
            if (step == "DisposeLabelPlan" && cleanup != "none") throw failure;
        }
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = Observe;
            SkiaTileRenderer.LayerDrawObserverForTesting = _ => Observe("geometry");
            MultiSourceMapFrame.CleanupStageObserverForTesting = Observe;
            FrameDrawOperation.CleanupDiagnosticObserverForTesting = message =>
            {
                diagnostics.Add(message);
                throw new InvalidOperationException("diagnostic");
            };
            feature.BeforeCanvas = () => Observe("Canvas");
            var render = Record.Exception(() => op.RenderForTesting(stage == "Lease" ? new RefusingFeature(primary) : feature));
            if (noop)
            {
                Assert.Null(render);
                Assert.Contains("BeginFrame", steps);
                Assert.DoesNotContain("geometry", steps);
            }
            else Assert.Same(primary, render);
            if (stage != "DrawLabels") Assert.DoesNotContain("DrawLabels", steps);
            Assert.Equal(feature.LeaseCount, feature.LeaseDisposeCount);
            var release = Record.Exception(op.Dispose);
            if (cleanup == "fatal") Assert.Same(failure, release);
            else Assert.Null(release);
            if (cleanup == "diagnostic") Assert.Contains("cleanup", Assert.Single(diagnostics));
            Assert.True(frame.LabelPlanForTesting.IsDisposed);
            Assert.Equal(frame.LeaseCountForTesting, steps.Count(s => s == "DisposeTileLease"));
            Assert.Equal("CompletePresentation", steps.Last());
            op.Dispose();
            Assert.Equal(1, frame.DisposeCountForTesting);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
            MultiSourceMapFrame.CleanupStageObserverForTesting = null;
            FrameDrawOperation.CleanupDiagnosticObserverForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_EmptyHitTestingAndLateRenderAreNeutral()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        BindContract(session, CreateContent("empty"));
        session.Start();
        using var frame = await CompleteContractFrame(session);
        using var op = new FrameDrawOperation(frame);
        Assert.Empty(frame.LabelPlanForTesting.Placements);
        Assert.True(op.HitTest(new Point(16, 16)));
        Assert.False(op.HitTest(new Point(129, 16)));
        Assert.False(frame.LabelPlanForTesting.IsDisposed);
        op.Dispose();
        op.Dispose();
        using var feature = new InjectedSkiaFeature(128, 128, 1);
        op.RenderForTesting(feature);
        Assert.Equal(0, feature.LeaseCount);
        Assert.True(frame.LabelPlanForTesting.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    private sealed class HeldSprite : IStyleAssetResolver
    {
        internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public async ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token)
        {
            await Ready.Task.WaitAsync(token);
            if (request.ArtifactKind == SpriteArtifactKind.Json)
                return StyleAssetResult.FromFound("""{"marker":{"x":0,"y":0,"width":16,"height":16,"pixelRatio":1}}"""u8.ToArray());
            using var bitmap = new SKBitmap(16, 16);
            bitmap.Erase(SKColors.Red);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return StyleAssetResult.FromFound(data.ToArray());
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_PendingSpriteSignalsThenDrawsMarker()
    {
        var context = StyleDocumentContext.Load("""
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"marker","type":"symbol","source":"a","source-layer":"land","layout":{"icon-image":"marker"}}]}
            """u8.ToArray(), new StyleBaseLocation("base"));
        var resolver = new HeldSprite();
        var source = new Source("a", MvtTile("land", 512, MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)])));
        await using var session = new MultiSourceMapSession(ContractView());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        try
        {
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => !session.IsInvalidationDispatcherRunningForTesting);
            using var pending = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(pending.LeaseCountForTesting > 0);
            Assert.Empty(pending.LabelPlanForTesting.Placements);
            var signalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.FrameInvalidated += (_, e) =>
            {
                if (e.Sequence > pending.InvalidationSequence) signalled.TrySetResult(true);
            };
            resolver.Ready.SetResult(true);
            await signalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var complete = await CompleteContractFrame(session, labels: true);
            Assert.NotNull(Assert.Single(complete.LabelPlanForTesting.Placements).Icon);
            using var operation = new FrameDrawOperation(complete);
            using var feature = new InjectedSkiaFeature(128, 128, 1);
            operation.RenderForTesting(feature);
            using var pixels = feature.Snapshot();
            Assert.Equal(SKColors.Red, pixels.GetPixel(64, 64));
        }
        finally { resolver.Ready.TrySetResult(true); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_ResizeAndDpiKeepCameraAndUseCurrentCoverage()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        BindContract(session, CreatePixelContent("resize", "#ff0000", "credit"));
        session.Start();
        using var initial = await CompleteContractFrame(session);
        session.SetViewport(ContractView(1320));
        using var wide = await CompleteContractFrame(session);
        Assert.True(wide.Items.Count > initial.Items.Count);
        session.SetViewport(ContractView(1320, 2));
        using var scaled = await CompleteContractFrame(session);
        Assert.Equal(wide.Items.Select(x => x.Placement), scaled.Items.Select(x => x.Placement));
        Assert.Equal(initial.Viewport.Camera, wide.Viewport.Camera);
        Assert.Equal(initial.Viewport.Camera, scaled.Viewport.Camera);
        Assert.Equal(ContractView(1320, 2).Metrics, scaled.Viewport.Metrics);
        Assert.True(initial.SubmissionRevision < wide.SubmissionRevision && wide.SubmissionRevision < scaled.SubmissionRevision);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveFrame_SwapDuringPreparationRejectsStaleWorkAndDrains(bool keepBinding)
    {
        await using var session = new MultiSourceMapSession(ContractView());
        var setup = CreateLabelContent(includeGeometry: true);
        BindContract(session, setup);
        session.Start();
        using var old = await CompleteContractFrame(session, true);
        using var operation = new FrameDrawOperation(old);
        var runtime = session.RuntimeForTesting;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeCompositePointPlanForTesting = () =>
        {
            entered.SetResult(true);
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        session.SetViewport(ContractView(129));
        var pending = Task.Run(async () =>
        {
            MultiSourceMapFrame? result = null;
            await Eventually(() =>
            {
                result = session.TryAcquireFrame();
                return entered.Task.IsCompleted || result is not null;
            });
            return result;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.BeforeCompositePointPlanForTesting = null;
            var next = CreateLabelContent(includeGeometry: true);
            if (keepBinding)
                session.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
                    next.Content.Sources.Select(b => new MultiSourceBranchBinding(
                        new CompositeSourceIdentity(b.ResourceKey.BindingId, b.StyleSourceId), b.Source)).ToArray());
            else BindContract(session, next);
            Assert.NotSame(runtime, session.RuntimeForTesting);
            using var current = await CompleteContractFrame(session, true);
            Assert.True(current.Generation > old.Generation);
            using var feature = new InjectedSkiaFeature(128, 128, 1);
            operation.RenderForTesting(feature);
            Assert.False(old.LabelPlanForTesting.IsDisposed);
            Assert.Equal(1, feature.LeaseDisposeCount);
        }
        finally { release.Set(); }
        using var stale = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(stale);
        operation.Dispose();
        Assert.True(old.LabelPlanForTesting.IsDisposed);
        await session.DisposeAsync();
        Assert.Equal(0, session.RetirementTaskCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_RapidReplacementDrainsBlockedSourcesWithoutTakingOwnership()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        var setups = Enumerable.Range(0, 8).Select(i => CreatePixelContent($"source{i}", "#ff0000", "credit")).ToArray();
        try
        {
            foreach (var setup in setups)
            {
                var source = Assert.Single(setup.Sources);
                source.HoldAllTiles();
                BindContract(session, setup);
                if (!session.IsRunningForTesting) session.Start();
                await Eventually(() => source.GatedFetches > 0);
            }
            setups[^1].Sources[0].ReleaseHeldTile();
            using var last = await CompleteContractFrame(session);
            Assert.NotEmpty(last.Items);
        }
        finally
        {
            foreach (var setup in setups) setup.Sources[0].ReleaseHeldTile();
            await session.DisposeAsync();
        }
        Assert.All(setups, setup => Assert.Equal(0, setup.Sources[0].DisposeCalls));
        Assert.Equal(0, session.RetirementTaskCountForTesting);
        Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LiveFrame_CorrelationRequiresOptInAndDrainsOnClose(bool capture) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(128, 128, 1));
            adapter.SetAttached(true);
            var committed = new TaskCompletionSource<SampleRawEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            SampleRawCaptureHandle? handle = null;
            try
            {
                model.SetContent(CreateContent("correlation").Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Null(control.R0CorrelationCollectorForTesting);
                Assert.False(control.IsR0CorrelationEnabled);
                Assert.Equal(0, control.R0RequestSequenceForTesting);
                if (capture)
                    handle = control.EnableSampleRawCapture(e =>
                    {
                        if (e.Kind == nameof(R0InternalEventKind.CameraCommitted)) committed.TrySetResult(e);
                    }, capacity: 64, drainTimeout: TimeSpan.FromSeconds(1));
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(12, 34), 5)));
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Equal(new LngLat(12, 34), control.Center);
                Assert.Equal(5, control.Zoom);
                Assert.Equal(capture, control.IsR0CorrelationEnabled);
                if (capture) Assert.Equal(1, (await committed.Task.WaitAsync(TimeSpan.FromSeconds(5))).RequestSequence);
                else Assert.Equal(0, control.R0RequestSequenceForTesting);
            }
            finally { await control.DisposeAsync(); }
            if (handle is null) return;
            await handle.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(handle.Ledger.FirstSinkExceptionType);
            Assert.Null(handle.Ledger.ReaderExceptionType);
            Assert.False(handle.Ledger.DrainTimedOut);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_DisposeWaitsForDrawingAcrossRuntimeRetirement()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        BindContract(session, CreateLabelContent(includeGeometry: true));
        session.Start();
        using var frame = await CompleteContractFrame(session, true);
        using var operation = new FrameDrawOperation(frame);
        using var feature = new InjectedSkiaFeature(128, 128, 1);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        feature.BeforeCanvas = () =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        operation.BeforeDisposeLockForTesting = () => retiring.TrySetResult();
        var render = Task.Run(() => operation.RenderForTesting(feature));
        Task dispose = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispose = Task.Run(operation.Dispose);
            await retiring.Task.WaitAsync(TimeSpan.FromSeconds(5));
            BindContract(session, CreateLabelContent(includeGeometry: true));
            using var next = await CompleteContractFrame(session, true);
            Assert.True(next.Generation > frame.Generation);
            Assert.False(dispose.IsCompleted);
            Assert.False(frame.LabelPlanForTesting.IsDisposed);
            Assert.Equal(0, frame.DisposeCountForTesting);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(render, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, feature.LeaseDisposeCount);
        Assert.True(frame.LabelPlanForTesting.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task LiveFrame_DetachDuringFetchRejectsPresentationUntilReattach() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(128, 128, 1));
            var setup = CreatePixelContent("held", "#ff0000", "credit");
            var source = Assert.Single(setup.Sources);
            source.HoldAllTiles();
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && source.GatedFetches > 0);
                var queued = adapter.CreateFrameIdentityForTesting(true, 1, 0, 100);
                adapter.SetAttached(false);
                source.ReleaseHeldTile();
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(adapter.IsInputEnabled);
                Assert.Null(control.AdapterDrawOperationForTesting);
                using var frame = await CompleteContractFrame(adapter.SessionForTesting);
                using var op = new FrameDrawOperation(frame);
                Assert.False(control.AdmitAdapterFrameForTesting(queued, op));
                Assert.Equal(1, frame.DisposeCountForTesting);
                adapter.SetAttached(true);
                await Eventually(() => adapter.IsInputEnabled);
                Assert.True(adapter.RequestViewport(new MapViewport(129, 128, 1)));
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                using var current = await CompleteContractFrame(adapter.SessionForTesting);
                Assert.NotEmpty(current.Items);
                Assert.Equal(0, source.DisposeCalls);
            }
            finally { source.ReleaseHeldTile(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LiveFrame_FailedPreparationReleasesPlanBeforeRetry()
    {
        await using var session = new MultiSourceMapSession(ContractView());
        BindContract(session, CreateLabelContent(includeGeometry: true));
        session.Start();
        using var first = await CompleteContractFrame(session, true);
        session.SetViewport(ContractView(129));
        var error = new InvalidOperationException("prepare");
        ResolvedLabelFramePlan<SkiaPreparedTile>? rejected = null;
        session.AfterCompositePointPlanForTesting = plan =>
        {
            rejected = plan;
            throw error;
        };
        Exception? observed = null;
        await Eventually(() =>
        {
            observed = Record.Exception(() => { using var unexpected = session.TryAcquireFrame(); });
            return observed is not null;
        });
        Assert.Same(error, observed);
        Assert.NotNull(rejected);
        Assert.True(rejected.IsDisposed);
        Assert.Equal(rejected.PinCountForTesting, rejected.ReleasedPinCountForTesting);
        session.AfterCompositePointPlanForTesting = null;
        using var next = await CompleteContractFrame(session, true);
        Assert.False(next.LabelPlanForTesting.IsDisposed);
    }
}
