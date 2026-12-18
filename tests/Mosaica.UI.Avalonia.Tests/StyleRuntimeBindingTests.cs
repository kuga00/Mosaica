using Avalonia.Threading;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class StyleRuntimeBindingTests
{
    [Fact]
    public void MapControlRetainsInternalBindingProperty()
    {
        Assert.Equal(typeof(StyleRuntimeBinding), MapControl.StyleRuntimeBindingProperty.PropertyType);
        Assert.Equal(typeof(StyleRuntimeBinding), typeof(MapControl).GetProperty(nameof(MapControl.StyleRuntimeBinding),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.PropertyType);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ControllerKeepsOneRuntimePerBindingGenerationAndRetiresReplacement()
    {
        var context = Context();
        var resolver = new NoopResolver();
        var binding = new StyleRuntimeBinding(context, resolver, 2, 3);
        var controller = new MapController();

        controller.SetStyleRuntimeBinding(binding);
        var firstRuntime = controller.SymbolRuntime;
        Assert.NotNull(firstRuntime);
        Assert.Same(context.Style, controller.Style);
        Assert.Same(binding, controller.StyleRuntimeBinding);

        controller.SetStyleRuntimeBinding(binding);
        Assert.Same(firstRuntime, controller.SymbolRuntime);

        var replacement = new StyleRuntimeBinding(context, resolver, 2, 3);
        controller.SetStyleRuntimeBinding(replacement);
        var secondRuntime = controller.SymbolRuntime;
        Assert.NotNull(secondRuntime);
        Assert.NotSame(firstRuntime, secondRuntime);
        await firstRuntime!.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        await controller.DisposeAsync();
        Assert.True(secondRuntime!.ExternalRetirementCompletion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ControllerStyleReplacementLeavesBoundModeInOneTransition()
    {
        var context = Context();
        var controller = new MapController();
        controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        Assert.NotNull(controller.SymbolRuntime);

        var legacyStyle = Style("legacy");
        controller.SetStyle(legacyStyle);

        Assert.Null(controller.StyleRuntimeBinding);
        Assert.Same(legacyStyle, controller.Style);
        Assert.Null(controller.SymbolRuntime);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void MapControlBindingSynchronizesStyleAndClearsOnExplicitStyleReplacement()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var context = Context();
            var control = new MapControl();
            var binding = new StyleRuntimeBinding(context, new NoopResolver());

            control.StyleRuntimeBinding = binding;

            Assert.Same(binding, control.StyleRuntimeBinding);
            Assert.Same(context.Style, control.Style);

            var legacyStyle = Style("legacy");
            var previousDispatch = MapControl.StyleControllerDispatchForTesting;
            var dispatchCalled = false;
            MapControl.StyleControllerDispatchForTesting = () =>
            {
                dispatchCalled = true;
                return false;
            };
            try
            {
                control.Style = legacyStyle;
            }
            finally
            {
                MapControl.StyleControllerDispatchForTesting = previousDispatch;
            }

            Assert.True(dispatchCalled);
            Assert.Null(control.StyleRuntimeBinding);
            Assert.Same(legacyStyle, control.Style);
            control.Controller.SetStyleRuntimeBinding(null);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SourceSwapKeepsGenerationActiveAndCompletesBlockedPrepare()
    {
        var context = SymbolContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource<PreparedSymbolTileData>(TaskCreationOptions.RunContinuationsAsynchronously);
        var permitCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeCommitPermit = () =>
            {
                if (Interlocked.Increment(ref permitCalls) == 1)
                {
                    started.TrySetResult(true);
                    release.Task.GetAwaiter().GetResult();
                }
            },
            AfterRegistration = prepared => registered.TrySetResult(prepared),
        };
        var previousFactory = MapController.RuntimeFactoryForTesting;
        MapController.RuntimeFactoryForTesting = (current, invalidate) => new SymbolPreparationRuntime(
            current.Context,
            current.AssetResolver,
            GlyphBitmapLayout.Create(current.GlyphPaddingX, current.GlyphPaddingY),
            invalidate,
            current.DiagnosticSink,
            testHooks: hooks);

        try
        {
            var controller = new MapController(TestViewport(), renderer: null, PreparedOptions());
            controller.SetSource(new DataSource());
            controller.SetStyleRuntimeBinding(binding);
            controller.Attach();
            var runtime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            controller.SetSource(new DataSource());

            Assert.NotSame(runtime, controller.SymbolRuntime);
            release.TrySetResult(true);
            _ = await registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            await controller.DisposeAsync();
        }
        finally
        {
            MapController.RuntimeFactoryForTesting = previousFactory;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BindingReplacementRetiresOldOwnerButNewRuntimePreparesIndependently()
    {
        var context = SymbolContext();
        var firstBinding = new StyleRuntimeBinding(context, new NoopResolver());
        var secondBinding = new StyleRuntimeBinding(context, new NoopResolver());
        var oldStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRegistered = new TaskCompletionSource<PreparedSymbolTileData>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldHooks = new SymbolPreparationRuntimeTestHooks
        {
            BeforeCommitPermit = () =>
            {
                oldStarted.TrySetResult(true);
                oldRelease.Task.GetAwaiter().GetResult();
            },
        };
        var newHooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterRegistration = prepared => newRegistered.TrySetResult(prepared),
        };
        var previousFactory = MapController.RuntimeFactoryForTesting;
        MapController.RuntimeFactoryForTesting = (current, invalidate) => new SymbolPreparationRuntime(
            current.Context,
            current.AssetResolver,
            GlyphBitmapLayout.Create(current.GlyphPaddingX, current.GlyphPaddingY),
            invalidate,
            current.DiagnosticSink,
            testHooks: ReferenceEquals(current, firstBinding) ? oldHooks : newHooks);

        try
        {
            var controller = new MapController(TestViewport(), renderer: null, PreparedOptions());
            controller.SetSource(new DataSource());
            controller.SetStyleRuntimeBinding(firstBinding);
            controller.Attach();
            var oldRuntime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            controller.SetStyleRuntimeBinding(secondBinding);
            var newRuntime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);
            Assert.NotSame(oldRuntime, newRuntime);
            _ = await newRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(newRuntime.IsExternalRetiring);
            Assert.False(newRuntime.ExternalRetirementCompletion.IsCompleted);

            oldRelease.TrySetResult(true);
            await oldRuntime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            await controller.DisposeAsync();
        }
        finally
        {
            MapController.RuntimeFactoryForTesting = previousFactory;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BindingRetirementWaitsForCoordinatorShutdownAndPinnedTileThenReleasesPayload()
    {
        var context = SymbolContext();
        var firstBinding = new StyleRuntimeBinding(context, new NoopResolver());
        var secondBinding = new StyleRuntimeBinding(context, new NoopResolver());
        var controller = new MapController(TestViewport(), renderer: null, PreparedOptions());
        controller.SetSource(new DataSource());
        controller.SetStyleRuntimeBinding(firstBinding);
        controller.Attach();

        var oldRuntime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);
        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        var tile = Assert.Single(controller.Placements).Tile;
        var outcome = await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        var lease = handle.TryAcquire(tile).Lease;
        Assert.NotNull(lease);
        var pin = lease.AcquireDrawPin();
        var raw = pin.Raw;
        var payload = controller.GetPreparedSymbolsForTesting(raw);
        Assert.NotNull(payload);

        controller.SetStyleRuntimeBinding(secondBinding);
        var shutdowns = controller.ShutdownTasksForTesting;
        if (shutdowns.Count > 0)
        {
            var coordinatorShutdown = await Task.WhenAny(shutdowns).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(coordinatorShutdown.IsCompletedSuccessfully);
        }
        await oldRuntime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(oldRuntime.ExternalRetirementCompletion.IsCompletedSuccessfully);
        Assert.False(raw.IsDisposed);
        Assert.True(oldRuntime.IsOwnedPrepared(payload));

        pin.Dispose();
        Assert.False(raw.IsDisposed);
        lease.Dispose();
        for (var attempt = 0; attempt < 100 && !raw.IsDisposed; attempt++)
        {
            await Task.Delay(10);
        }
        Assert.True(raw.IsDisposed);
        Assert.True(payload.IsDisposed);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task MultipleCoordinatorShutdownsIncludingFaultAreObservedAndPruned()
    {
        var context = SymbolContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var options = PreparedOptions();
        var decodeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decodeStarted = new[]
        {
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var decodeCalls = 0;
        options.Decoder = _ =>
        {
            var index = Interlocked.Increment(ref decodeCalls) - 1;
            if ((uint)index < (uint)decodeStarted.Length)
            {
                decodeStarted[index].TrySetResult(true);
            }

            decodeRelease.Task.GetAwaiter().GetResult();
            throw new InvalidOperationException("decode failure");
        };
        var controller = new MapController(TestViewport(), renderer: null, options);
        controller.SetSource(new DataSource());
        controller.SetStyleRuntimeBinding(binding);
        controller.Attach();
        await decodeStarted[0].Task.WaitAsync(TimeSpan.FromSeconds(5));

        controller.SetSource(new DataSource());
        await decodeStarted[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
        controller.SetSource(new DataSource());
        await decodeStarted[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdowns = controller.ShutdownTasksForTesting;
        Assert.True(shutdowns.Count >= 2);

        decodeRelease.TrySetResult(true);
        await Task.WhenAll(shutdowns).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, controller.UncompletedShutdownTaskCount);

        var runtime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);
        await controller.DisposeAsync();
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, controller.UncompletedShutdownTaskCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetiredGenerationInvalidationsAreSuppressedAtReceiptAndAfterQueuedPost()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var firstBinding = new StyleRuntimeBinding(Context(), new NoopResolver());
            var secondBinding = new StyleRuntimeBinding(Context(), new NoopResolver());
            control.StyleRuntimeBinding = firstBinding;
            var firstGeneration = control.Controller.RuntimeGeneration;
            var before = control.InvalidateRequestCount;

            control.Controller.SetStyleRuntimeBinding(secondBinding);
            control.RuntimeInvalidateForTesting(firstGeneration);
            Assert.Equal(before, control.InvalidateRequestCount);

            var secondGeneration = control.Controller.RuntimeGeneration;
            control.RuntimeInvalidateForTesting(secondGeneration);
            Assert.Equal(before + 1, control.InvalidateRequestCount);

            var queued = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousWrapper = MapControl.RuntimeInvalidatePostWrapperForTesting;
            MapControl.RuntimeInvalidatePostWrapperForTesting = apply =>
            {
                queued.TrySetResult(apply);
                return static () => { };
            };

            try
            {
                var staleBefore = control.InvalidateRequestCount;
                var callback = Task.Run(() => control.RuntimeInvalidateForTesting(secondGeneration));
                var queuedApply = await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
                control.Controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(Context(), new NoopResolver()));
                queuedApply();
                await callback.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(staleBefore, control.InvalidateRequestCount);
            }
            finally
            {
                MapControl.RuntimeInvalidatePostWrapperForTesting = previousWrapper;
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSessionInvalidationUsesControllerEpochAndRequestsAUiFrame()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl
            {
                Source = new DataSource(),
                StyleRuntimeBinding = new StyleRuntimeBinding(SymbolContext(), new NoopResolver()),
            };

            try
            {
                control.Controller.Attach();
                Assert.NotNull(control.Controller.CurrentHandle);
                Assert.NotEqual(control.Controller.Epoch, control.Controller.SessionGenerationForTesting);

                var before = control.InvalidateRequestCount;
                control.Controller.RaiseCurrentSessionFrameInvalidatedForTesting();

                Assert.Equal(before + 1, control.InvalidateRequestCount);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DiagnosticAndInvalidateCallbacksCanReenterAndThrowWithoutBlockingRetirement()
    {
        MapController? controller = null;
        var invalidateCalls = 0;
        Action? capturedInvalidate = null;
        var sink = new CallbackSink(() =>
        {
            controller!.SetStyleRuntimeBinding(null);
            throw new InvalidOperationException("diagnostic sink");
        });
        var context = SymbolContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink);
        var previousFactory = MapController.RuntimeFactoryForTesting;
        MapController.RuntimeFactoryForTesting = (current, invalidate) =>
        {
            capturedInvalidate = () =>
            {
                Interlocked.Increment(ref invalidateCalls);
                controller!.SetStyleRuntimeBinding(null);
                throw new InvalidOperationException("invalidate callback");
            };
            return new SymbolPreparationRuntime(
                current.Context,
                current.AssetResolver,
                GlyphBitmapLayout.Create(0, 0),
                capturedInvalidate,
                current.DiagnosticSink);
        };

        try
        {
            controller = new MapController(TestViewport(), renderer: null);
            controller.SetStyleRuntimeBinding(binding);
            var runtime = Assert.IsType<SymbolPreparationRuntime>(controller.SymbolRuntime);

            runtime.Collector.RecordOccurrence(new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                "layers[0].layout.text-field",
                "sink reentry",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel));
            await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(controller.StyleRuntimeBinding);
            Assert.NotNull(capturedInvalidate);
            Assert.Throws<InvalidOperationException>(() => capturedInvalidate!());
            Assert.Equal(1, invalidateCalls);
            await controller.DisposeAsync();
        }
        finally
        {
            MapController.RuntimeFactoryForTesting = previousFactory;
        }
    }

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
        new StyleBaseLocation("base"));

    private static StyleDocumentContext SymbolContext() => StyleDocumentContext.Load(
        SymbolAndLineStyleJson(),
        new StyleBaseLocation("base"));

    private static ReadOnlySpan<byte> SymbolAndLineStyleJson() =>
        "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"s\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}},{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\"}]}"u8;

    private static DecodedVectorTile SymbolTileWithLine() => new([
        new DecodedLayer(
            "roads",
            2,
            512,
            [
                new DecodedFeature(
                    null,
                    new MvtPointGeometry([new TileLocalPoint(0, 0)]),
                    new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") }),
                new DecodedFeature(
                    null,
                    new MvtLineGeometry([[new TileLocalPoint(0, 0), new TileLocalPoint(1, 1)]]),
                    new Dictionary<string, MvtValue>()),
            ]),
    ]);

    private static TileLoadCoordinatorOptions PreparedOptions()
    {
        var options = new TileLoadCoordinatorOptions(1, 1, 1);
        options.Decoder = static _ => SymbolTileWithLine();
        return options;
    }

    private static ViewportSnapshot TestViewport() => new(
        new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(100, 100), 1));

    private static CompiledStyle Style(string layerId) => StyleCompiler.Compile(
        System.Text.Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{}},\"layers\":[{{\"id\":\"{layerId}\",\"type\":\"background\"}}]}}"));

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class DataSource : IMvtTileSource
    {
        public DataSource() => Descriptor = new MvtTileSourceDescriptor(
            "s",
            new TilePyramidSpec(0, 0, wrapX: false));

        public MvtTileSourceDescriptor Descriptor { get; }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class CallbackSink : IRuntimeDiagnosticSink
    {
        private readonly Action _callback;

        public CallbackSink(Action callback) => _callback = callback;

        public void Report(RuntimeDiagnosticEvent @event) => _callback();
    }
}
