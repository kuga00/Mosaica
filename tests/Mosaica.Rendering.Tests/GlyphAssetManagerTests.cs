using System.Text;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class GlyphAssetManagerTests
{
    [Fact]
    public async Task A8_RuntimeCollectorDoesNotCountS5RecordStateWithoutFeatureOccurrence()
    {
        var context = Context();
        var collector = new RuntimeDiagnosticCollector(context.Style);
        var manager = Create(new QueueResolver(StyleAssetResult.FromNotFound()), new DiagnosticSink(), context: context);
        await using (manager)
        {
            await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
            Assert.Empty(collector.GetSnapshot());

            collector.RecordOccurrence(GlyphRuntimeDiagnosticFactory.Create(new GlyphFailureSnapshot(
                AssetRequestIdentity.Create(["Noto Sans"], "0-255"),
                new FailureInfo("feature occurrence"),
                StyleAssetRetryDisposition.Terminal,
                1,
                false)));
            Assert.Single(collector.GetSnapshot());
        }
    }

    [Fact]
    public void A2_P2_3_AssetRequestIdentityHasOrdinalValueSemantics()
    {
        var first = AssetRequestIdentity.Create(new[] { "A", "B" }, "0-255");
        var same = AssetRequestIdentity.Create(new List<string> { "A", "B" }, "0-255");
        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, AssetRequestIdentity.Create(new[] { "B", "A" }, "0-255"));
        Assert.NotEqual(first, AssetRequestIdentity.Create(new[] { "A", "b" }, "0-255"));
        Assert.NotEqual(first, AssetRequestIdentity.Create(new[] { "A", "B" }, "256-511"));
    }

    [Fact]
    public async Task A7_NotFoundAndFailureRetainStructuredStateAndEpoch()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound());
        var diagnostics = new DiagnosticSink();
        await using var manager = Create(resolver, diagnostics);

        var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.NotFound, result.Kind);
        Assert.NotNull(result.Identity);
        Assert.NotNull(result.FailureEpoch);
        Assert.Null(result.Range);
        Assert.Null(result.Failure);
        Assert.Null(result.RetryDisposition);
        Assert.Single(diagnostics.Items);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, diagnostics.Items[0].RetryDisposition);
        Assert.Equal(StyleErrorCode.InvalidValue, diagnostics.Items[0].Diagnostic.Code);
        Assert.True(manager.TryGetFailure(["Noto Sans"], 65, out var snapshot));
        Assert.Equal(result.FailureEpoch, snapshot.FailureEpoch);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, snapshot.RetryDisposition);
        Assert.Equal(result.Identity, snapshot.Identity);
        Assert.True(snapshot.IsNotFound);
        manager.Invalidate(["Noto Sans"], 65);
        Assert.False(manager.TryGetFailure(["Noto Sans"], 65, out _));
    }

    [Fact]
    public async Task A9_P2_2_NotFoundPayloadIsIdentityAndEpochOnlyForFreshAndCachedReads()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound());
        await using var manager = Create(resolver, new DiagnosticSink());
        var first = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        var cached = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        foreach (var result in new[] { first, cached })
        {
            Assert.Equal(GlyphLoadResultKind.NotFound, result.Kind);
            Assert.NotNull(result.Identity);
            Assert.NotNull(result.FailureEpoch);
            Assert.Null(result.Range);
            Assert.Null(result.Failure);
            Assert.Null(result.RetryDisposition);
        }
        Assert.True(manager.TryGetFailure(["Noto Sans"], 65, out var failure));
        Assert.NotNull(failure.Failure);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, failure.RetryDisposition);
        Assert.Equal(first.FailureEpoch, failure.FailureEpoch);
    }

    [Fact]
    public async Task A7_P1_2_TryGetFailureDistinguishesTransientAndReadyPendingAbsent()
    {
        var transient = new QueueResolver(StyleAssetResult.FromFailure(
            new FailureInfo("temporary"), StyleAssetRetryDisposition.Transient));
        await using var transientManager = Create(transient, new DiagnosticSink());
        await transientManager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.True(transientManager.TryGetFailure(["Noto Sans"], 65, out var transientSnapshot));
        Assert.Equal(StyleAssetRetryDisposition.Transient, transientSnapshot.RetryDisposition);

        var readyResolver = new QueueResolver(StyleAssetResult.FromFound(Pbf("raw", 65, [1, 2, 3, 4])));
        await using var readyManager = Create(readyResolver, new DiagnosticSink());
        await readyManager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.False(readyManager.TryGetFailure(["Noto Sans"], 65, out _));
        Assert.False(readyManager.TryGetFailure(["Noto Sans"], 300, out _));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_P1_3_MaxValueFailureIsStoredBeforeEpochExhaustedAndExistingStateRemainsReadable()
    {
        var resolver = new QueueResolver(
            StyleAssetResult.FromNotFound(),
            StyleAssetResult.FromFound(Pbf("raw", 65, [1, 2, 3, 4])),
            StyleAssetResult.FromNotFound());
        var diagnostics = new DiagnosticSink();
        var events = new List<GlyphAssetManagerControlEventEnvelope>();
        var options = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        await using var manager = Create(resolver, diagnostics, options: options, control: envelope => events.Add(envelope));
        var maxFailure = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(ulong.MaxValue, maxFailure.FailureEpoch);
        Assert.Equal(GlyphAssetManagerControlState.EpochExhausted, manager.GetControlState());
        Assert.True(manager.TryGetFailure(["Noto Sans"], 65, out var snapshot));
        Assert.Equal(ulong.MaxValue, snapshot.FailureEpoch);
        Assert.Equal(GlyphLoadResultKind.NotFound, (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
        Assert.Equal(GlyphLoadResultKind.EpochExhausted, (await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None)).Kind);
        await WaitUntilAsync(() => events.Count == 1 && diagnostics.Items.Any(item => item.Identity is null));
        Assert.Single(events);
        Assert.Single(diagnostics.Items, item => item.Identity is null);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_ReadyResultIsCachedAndImmutable()
    {
        var bytes = Pbf("Noto Sans", 65, [1, 2, 3, 4]);
        var resolver = new QueueResolver(StyleAssetResult.FromFound(bytes));
        await using var manager = Create(resolver, new DiagnosticSink());

        var first = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        bytes[0] = 99;
        var second = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);

        Assert.Equal(GlyphLoadResultKind.Ready, first.Kind);
        Assert.Equal(GlyphLoadResultKind.Ready, second.Kind);
        await WaitUntilAsync(() => resolver.Calls == 1);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out var glyph));
        Assert.Equal(1, glyph.Bitmap.Span[0]);
    }

    [Fact]
    public async Task A7_P1_4_MultiFontstackRequestKeepsOrderedRequestAndRawPbfName()
    {
        var resolver = new DelegateResolver((request, _) =>
            new(StyleAssetResult.FromFound(Pbf("combined-font-name", 65, [1, 2, 3, 4]))));
        await using var manager = Create(resolver, new DiagnosticSink());
        var result = await manager.LoadRangeAsync(["Noto Sans", "Noto Emoji"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Ready, result.Kind);
        Assert.Equal("combined-font-name", result.Range!.FontstackName);
        Assert.Equal(new[] { "Noto Sans", "Noto Emoji" }, resolver.LastRequest!.FontStack);
        Assert.Equal("opaque-glyph", resolver.LastRequest.OriginalReference);
        Assert.Equal("0-255", resolver.LastRequest.Range);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_ConcurrentRequestsShareOneFlightAndUseLifetimeToken()
    {
        var gate = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new BlockingResolver(gate);
        await using var manager = Create(resolver, new DiagnosticSink());
        var first = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        var second = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        await resolver.Started.Task;
        Assert.Equal(1, resolver.Calls);
        Assert.NotEqual(resolver.CallerToken, CancellationToken.None);
        gate.SetResult(StyleAssetResult.FromNotFound());
        Assert.Equal(GlyphLoadResultKind.NotFound, (await first).Kind);
        Assert.Equal(GlyphLoadResultKind.NotFound, (await second).Kind);
    }

    [Fact]
    public async Task A2_RequestIdentityIsOrderedAndDefensivelyCaptured()
    {
        var context = Context();
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound());
        await using var manager = Create(resolver, new DiagnosticSink(), context: context);
        var stack = new List<string> { "Noto Sans", "Noto Emoji" };
        var result = await manager.LoadRangeAsync(stack, 65, CancellationToken.None);
        stack[0] = "changed";
        Assert.Equal(GlyphLoadResultKind.NotFound, result.Kind);
        Assert.Equal(new[] { "Noto Sans", "Noto Emoji" }, resolver.LastRequest!.FontStack);
        Assert.Equal("0-255", resolver.LastRequest.Range);
        Assert.Equal("opaque-glyph", resolver.LastRequest.OriginalReference);
        Assert.Same(context.Base, resolver.LastRequest.Base);
    }

    [Fact]
    public async Task A7_A9_M24_ResolverNullSyncThrowAndAsyncThrowNormalizeToTerminalFailure()
    {
        foreach (var resolver in new IStyleAssetResolver[]
        {
            new DelegateResolver((_, _) => new ValueTask<StyleAssetResult>((StyleAssetResult)null!)),
            new DelegateResolver((_, _) => throw new InvalidOperationException("sync")),
            new DelegateResolver(async (_, _) => { await Task.Yield(); throw new InvalidOperationException("async"); }),
        })
        {
            var diagnostics = new DiagnosticSink();
            await using var manager = Create(resolver, diagnostics);
            var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
            Assert.Equal(GlyphLoadResultKind.Failure, result.Kind);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, result.RetryDisposition);
            Assert.NotNull(result.Failure);
            Assert.Single(diagnostics.Items);
            manager.Invalidate(["Noto Sans"], 65);
        }
    }

    [Fact]
    public async Task A7_A9_M26_MessageGetterIsReadOnceAndUnsafeValuesUseFallback()
    {
        foreach (var exception in new ProbeMessageException[]
        {
            new("valid"), new(null), new("  "), new(" padded "), new("ignored", throws: true),
        })
        {
            var resolver = new DelegateResolver((_, _) => throw exception);
            await using var manager = Create(resolver, new DiagnosticSink());
            var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
            Assert.Equal(1, exception.ReadCount);
            Assert.Equal(exception.Expected, result.Failure!.Message);
            Assert.Same(exception, result.Failure.Exception);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_CallerCancellationDoesNotCancelSharedFlight()
    {
        var gate = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new BlockingResolver(gate);
        await using var manager = Create(resolver, new DiagnosticSink());
        using var callerCts = new CancellationTokenSource();
        var canceled = manager.LoadRangeAsync(["Noto Sans"], 65, callerCts.Token).AsTask();
        var survivor = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        await resolver.Started.Task;
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);
        gate.SetResult(StyleAssetResult.FromNotFound());
        Assert.Equal(GlyphLoadResultKind.NotFound, (await survivor).Kind);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task A11_InvalidateExplicitlyStartsASecondFlight()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound(), StyleAssetResult.FromNotFound());
        await using var manager = Create(resolver, new DiagnosticSink());
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(1, resolver.Calls);
        manager.Invalidate(["Noto Sans"], 65);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task A5_InvalidateRestoresFailureAdmissionAndAdvancesFailureEpoch()
    {
        var callsForRange = 0;
        var resolver = new DelegateResolver((request, _) =>
        {
            if (request.Range != "0-255")
            {
                return new(StyleAssetResult.FromNotFound());
            }

            return Interlocked.Increment(ref callsForRange) switch
            {
                1 => new(StyleAssetResult.FromFailure(
                    new FailureInfo("temporary failure"),
                    StyleAssetRetryDisposition.Transient)),
                2 => new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4]))),
                _ => new(StyleAssetResult.FromFailure(
                    new FailureInfo("terminal failure"),
                    StyleAssetRetryDisposition.Terminal)),
            };
        });
        await using var manager = Create(resolver, new DiagnosticSink());

        var first = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Failure, first.Kind);
        Assert.Equal(StyleAssetRetryDisposition.Transient, first.RetryDisposition);
        Assert.NotNull(first.FailureEpoch);
        Assert.True(manager.TryGetFailure(["Noto Sans"], 65, out var firstFailure));
        Assert.Equal(first.FailureEpoch, firstFailure.FailureEpoch);

        manager.Invalidate(["Noto Sans"], 65);
        Assert.False(manager.TryGetFailure(["Noto Sans"], 65, out _));

        var ready = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Ready, ready.Kind);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));

        manager.Invalidate(["Noto Sans"], 65);
        var second = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Failure, second.Kind);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, second.RetryDisposition);
        Assert.True(second.FailureEpoch > first.FailureEpoch);
        Assert.True(manager.TryGetFailure(["Noto Sans"], 65, out var secondFailure));
        Assert.Equal(second.FailureEpoch, secondFailure.FailureEpoch);
        Assert.Equal("terminal failure", secondFailure.Failure.Message);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_M12_PendingInvalidateAlwaysCoalesces()
    {
        var completion = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new BlockingResolver(completion);
        await using var manager = Create(resolver, new DiagnosticSink());
        var result = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        manager.Invalidate(["Noto Sans"], 65);
        manager.Invalidate(["Noto Sans"], 65);
        Assert.Equal(GlyphEnsureResult.AlreadyTracked, manager.EnsureRangeRequested(["Noto Sans"], 65));
        await WaitUntilAsync(() => resolver.Calls == 1);
        completion.SetResult(StyleAssetResult.FromNotFound());
        await result;
    }

    [Fact]
    public async Task A7_M9_DecodeFailureIsStructuredTerminalFailure()
    {
        var diagnostics = new DiagnosticSink();
        await using var manager = Create(new QueueResolver(StyleAssetResult.FromFound(new byte[] { 0x0B })), diagnostics);
        var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Failure, result.Kind);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, result.RetryDisposition);
        Assert.IsType<GlyphPbfDecodeException>(result.Failure!.Exception);
        Assert.Single(diagnostics.Items);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_M10_ActiveResolverCancellationBecomesCanceledAbsentWithoutDiagnostic()
    {
        var diagnostics = new DiagnosticSink();
        var resolver = new DelegateResolver((_, _) => throw new OperationCanceledException("resolver"));
        await using var manager = Create(resolver, diagnostics);
        Assert.Equal(GlyphLoadResultKind.Canceled,
            (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
        Assert.Empty(diagnostics.Items);
        Assert.Equal(GlyphEnsureResult.Accepted, manager.EnsureRangeRequested(["Noto Sans"], 65));
        await WaitUntilAsync(() => resolver.Calls == 2);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_EnsureReturnsSynchronouslyAndA14_DisposeWins()
    {
        var gate = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new BlockingResolver(gate);
        var manager = Create(resolver, new DiagnosticSink());
        var startedAt = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(GlyphEnsureResult.Accepted, manager.EnsureRangeRequested(["Noto Sans"], 65));
        Assert.True(startedAt.Elapsed < TimeSpan.FromSeconds(1));
        await resolver.Started.Task;
        await manager.DisposeAsync();
        Assert.Equal(GlyphEnsureResult.Disposed, manager.EnsureRangeRequested(["Noto Sans"], 65));
        Assert.Equal(GlyphLoadResultKind.Disposed, (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_P1_1_EnsureQueuesRunnerBeforeBarrierAndReturns()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = GlyphAssetManagerOptions.Create(beforeFlightStart: () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });
        await using var manager = Create(new QueueResolver(StyleAssetResult.FromNotFound()), new DiagnosticSink(), options: options);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(GlyphEnsureResult.Accepted, manager.EnsureRangeRequested(["Noto Sans"], 65));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await WaitUntilAsync(() => manager.TryGetFailure(["Noto Sans"], 65, out _));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_M10_M23_M24_M26_ManyCallerCancellationsDoNotAffectSharedFlightOrReentry()
    {
        var completion = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new BlockingResolver(completion);
        await using var manager = Create(resolver, new DiagnosticSink());
        var survivor = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        var canceled = new List<Task>();
        for (var index = 0; index < 100; index++)
        {
            var cts = new CancellationTokenSource();
            canceled.Add(ObserveCancellation(manager.LoadRangeAsync(["Noto Sans"], 65, cts.Token).AsTask(), cts));
        }
        await Task.WhenAll(canceled).WaitAsync(TimeSpan.FromSeconds(5));
        completion.SetResult(StyleAssetResult.FromNotFound());
        var continuation = survivor.ContinueWith(
            _ => manager.EnsureRangeRequested(["Noto Sans"], 65),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Assert.Equal(GlyphLoadResultKind.NotFound, (await survivor).Kind);
        Assert.Equal(GlyphEnsureResult.AlreadyTracked, await continuation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task A10_M23_SharedFlightAlwaysRunsContinuationsAsynchronously()
    {
        var completion = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = Create(new BlockingResolver(completion), new DiagnosticSink());
        var load = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        Assert.Equal(TaskCreationOptions.RunContinuationsAsynchronously,
            manager.GetPendingTaskCreationOptions(["Noto Sans"], 65) & TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult(StyleAssetResult.FromNotFound());
        await load;
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_P2_1_SuppressedInvalidateRemovesPhysicalFifoEntry()
    {
        var first = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver((request, _) =>
            request.Range == "0-255" ? new(first.Task) : new(StyleAssetResult.FromNotFound()));
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 2, maxFailureStates: 3, maxSuppressedKeys: 2);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        var pending = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, manager.EnsureRangeRequested(["Noto Sans"], 300));
        manager.Invalidate(["Noto Sans"], 300);
        first.SetResult(StyleAssetResult.FromNotFound());
        await pending;
        await Task.Delay(50);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal(GlyphEnsureResult.Accepted, manager.EnsureRangeRequested(["Noto Sans"], 300));
        await WaitUntilAsync(() => resolver.Calls == 2);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_M17_CapacityReturnsBothSuppressionVariantsAndDrainsFifo()
    {
        var first = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver((request, _) => request.Range == "0-255"
            ? new(first.Task)
            : new(StyleAssetResult.FromNotFound()));
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 2, maxFailureStates: 4, maxSuppressedKeys: 1);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        var pending = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, manager.EnsureRangeRequested(["Noto Sans"], 300));
        Assert.Equal(GlyphEnsureResult.SuppressedRetryRequired, manager.EnsureRangeRequested(["Noto Sans"], 600));
        first.SetResult(StyleAssetResult.FromNotFound());
        await pending;
        await WaitUntilAsync(() => resolver.Calls == 2);
        Assert.Equal(GlyphEnsureResult.AlreadyTracked, manager.EnsureRangeRequested(["Noto Sans"], 300));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_M17_DefaultPendingFailureAndSuppressedCapsAreExact()
    {
        Assert.Equal(64, GlyphAssetManagerOptions.DefaultMaxPendingFlights);
        Assert.Equal(512, GlyphAssetManagerOptions.DefaultMaxReadyEntries);
        Assert.Equal(128, GlyphAssetManagerOptions.DefaultMaxFailureStates);
        Assert.Equal(256, GlyphAssetManagerOptions.DefaultMaxSuppressedKeys);

        var pendingResolver = new DelegateResolver(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return StyleAssetResult.FromNotFound();
        });
        var pendingManager = Create(pendingResolver, new DiagnosticSink());
        for (var index = 0; index < 64; index++)
            Assert.Equal(GlyphEnsureResult.Accepted, pendingManager.EnsureRangeRequested(["Noto Sans"], CodePoint(index)));
        for (var index = 64; index < 320; index++)
            Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, pendingManager.EnsureRangeRequested(["Noto Sans"], CodePoint(index)));
        Assert.Equal(GlyphEnsureResult.SuppressedRetryRequired, pendingManager.EnsureRangeRequested(["Noto Sans"], CodePoint(320)));
        await WaitUntilAsync(() => pendingResolver.Calls > 0);
        await pendingManager.DisposeAsync();

        var failureResolver = new DelegateResolver((_, _) => new(StyleAssetResult.FromFailure(new FailureInfo("terminal"), StyleAssetRetryDisposition.Terminal)));
        await using var failureManager = Create(failureResolver, new DiagnosticSink());
        for (var index = 0; index < 128; index++)
            Assert.Equal(GlyphLoadResultKind.Failure,
                (await failureManager.LoadRangeAsync(["Noto Sans"], CodePoint(index), CancellationToken.None)).Kind);
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally,
            failureManager.EnsureRangeRequested(["Noto Sans"], CodePoint(128)));
        Assert.Equal(128, failureResolver.Calls);
    }

    [Fact]
    public async Task A12_M17_DefaultReadyCapIsBoundedWithLruEviction()
    {
        var resolver = new DelegateResolver((request, _) =>
        {
            var id = uint.Parse(request.Range.AsSpan(0, request.Range.IndexOf('-')), System.Globalization.CultureInfo.InvariantCulture);
            return new(StyleAssetResult.FromFound(Pbf("Noto Sans", id, [1, 2, 3, 4])));
        });
        await using var manager = Create(resolver, new DiagnosticSink());
        var capacity = GlyphAssetManagerOptions.DefaultMaxReadyEntries;
        for (var index = 0; index < capacity; index++)
            Assert.Equal(GlyphLoadResultKind.Ready,
                (await manager.LoadRangeAsync(["Noto Sans"], CodePoint(index), CancellationToken.None)).Kind);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], CodePoint(0), out _));
        Assert.Equal(GlyphLoadResultKind.Ready,
            (await manager.LoadRangeAsync(["Noto Sans"], CodePoint(capacity), CancellationToken.None)).Kind);
        Assert.False(manager.TryGetGlyph(["Noto Sans"], CodePoint(1), out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], CodePoint(0), out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], CodePoint(capacity), out _));
        Assert.Equal(capacity + 1, resolver.Calls);
    }

    [Fact]
    public async Task A2_ProductionManager65DistinctReadyRangesEvictsAndRotatesMissingIdentity()
    {
        var resolver = new DelegateResolver((request, _) =>
        {
            var separator = request.Range.IndexOf('-', StringComparison.Ordinal);
            var start = uint.Parse(
                request.Range.AsSpan(0, separator),
                System.Globalization.CultureInfo.InvariantCulture);
            return ValueTask.FromResult<StyleAssetResult>(
                StyleAssetResult.FromFound(Pbf("Noto Sans", start, [1, 2, 3, 4])));
        });
        await using var manager = Create(
            resolver,
            new DiagnosticSink(),
            options: GlyphAssetManagerOptions.Create(maxReadyEntries: 64));

        var stack = new[] { "Noto Sans" };
        for (var index = 0; index < 65; index++)
        {
            var codePoint = CodePoint(index);
            var result = await manager.LoadRangeAsync(stack, codePoint, CancellationToken.None);
            Assert.Equal(GlyphLoadResultKind.Ready, result.Kind);
        }

        Assert.False(manager.TryGetGlyph(stack, CodePoint(0), out _));
        Assert.True(manager.TryGetGlyph(stack, CodePoint(64), out _));

        Assert.Equal(
            GlyphLoadResultKind.Ready,
            (await manager.LoadRangeAsync(stack, CodePoint(0), CancellationToken.None)).Kind);
        Assert.True(manager.TryGetGlyph(stack, CodePoint(0), out _));
        Assert.False(manager.TryGetGlyph(stack, CodePoint(1), out _));
        Assert.Equal(66, resolver.Calls);
    }

    [Fact]
    public async Task A12_CanReserveDoesNotEvictReadyWhenPendingOrFailureCapacityIsFull()
    {
        var pending = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver((request, _) => request.Range switch
        {
            "0-255" => new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4]))),
            "256-511" => new(pending.Task),
            _ => new(StyleAssetResult.FromNotFound()),
        });
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 2, maxFailureStates: 3, maxSuppressedKeys: 4);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        _ = manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, manager.EnsureRangeRequested(["Noto Sans"], 600));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        pending.SetResult(StyleAssetResult.FromNotFound());
    }

    [Fact]
    public async Task A12_CanReserveFailureFullDoesNotEvictExistingReady()
    {
        var resolver = new DelegateResolver((request, _) => request.Range == "0-255"
            ? new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])))
            : new(StyleAssetResult.FromFailure(new FailureInfo("terminal"), StyleAssetRetryDisposition.Terminal)));
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 2, maxReadyEntries: 2, maxFailureStates: 1, maxSuppressedKeys: 2);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, manager.EnsureRangeRequested(["Noto Sans"], 600));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
    }

    [Fact]
    public async Task A12_ReadyOnlyCapacityEvictsLeastRecentlyUsedEntry()
    {
        var resolver = new DelegateResolver((request, _) => request.Range == "0-255"
            ? new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])))
            : new(StyleAssetResult.FromFound(Pbf("Noto Sans", 300, [1, 2, 3, 4]))));
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 2, maxReadyEntries: 1, maxFailureStates: 3, maxSuppressedKeys: 2);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Ready, (await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None)).Kind);
        Assert.False(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 300, out _));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_P9_7b1_ReadyBitmapBudgetEvictsByteLruAndPreservesHeldRange()
    {
        Assert.Equal(128L * 1024 * 1024, GlyphAssetManagerOptions.DefaultMaxReadyBitmapBytes);
        var resolver = new DelegateResolver((request, _) =>
        {
            var result = request.Range switch
            {
                "0-255" => StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])),
                "256-511" => StyleAssetResult.FromFound(Pbf("Noto Sans", 300, [5, 6, 7, 8])),
                _ => StyleAssetResult.FromFound(Pbf("Noto Sans", 600, [9, 10, 11, 12])),
            };
            return new ValueTask<StyleAssetResult>(result);
        });
        var options = GlyphAssetManagerOptions.Create(
            maxReadyEntries: 3,
            maxReadyBitmapBytes: 8);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);

        var first = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        _ = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        Assert.Equal(2, manager.ReadyCount);
        Assert.Equal(8, manager.ReadyBitmapBytes);
        Assert.Equal(8, manager.ReadyBitmapByteLimit);

        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        _ = await manager.LoadRangeAsync(["Noto Sans"], 600, CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, manager.ReadyCount);
        Assert.Equal(8, manager.ReadyBitmapBytes);
        Assert.False(manager.TryGetGlyph(["Noto Sans"], 300, out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 600, out _));
        Assert.Equal(1, first.Range!.Glyphs[65u].Bitmap.Span[0]);
    }

    [Fact]
    public async Task A1_P9_7b1_SingleRangeOverBudgetIsStickyFailureWithoutEvictingReady()
    {
        var diagnostics = new DiagnosticSink();
        var invalidations = 0;
        var resolver = new DelegateResolver((request, _) => request.Range switch
        {
            "0-255" => new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4]))),
            _ => new(StyleAssetResult.FromFound(PbfMany("Noto Sans", 300, 301, 302))),
        });
        var options = GlyphAssetManagerOptions.Create(maxReadyBitmapBytes: 8);
        await using var manager = Create(
            resolver, diagnostics, invalidate: () => invalidations++, options: options);

        _ = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        var readyInvalidations = invalidations;
        var failure = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Failure, failure.Kind);
        Assert.Equal("glyph range decoded bitmap bytes exceed the manager ready budget", failure.Failure!.Message);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, failure.RetryDisposition);
        Assert.Equal(1UL, failure.FailureEpoch);
        Assert.Single(diagnostics.Items);
        Assert.Equal("glyphs", diagnostics.Items[0].Diagnostic.JsonPath);
        Assert.Equal(1, manager.ReadyCount);
        Assert.Equal(4, manager.ReadyBitmapBytes);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        Assert.True(manager.TryGetFailure(["Noto Sans"], 300, out var snapshot));
        Assert.Equal(failure.FailureEpoch, snapshot.FailureEpoch);
        Assert.Equal(readyInvalidations + 1, invalidations);

        var cached = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.Failure, cached.Kind);
        Assert.Equal(2, resolver.Calls);
        Assert.Single(diagnostics.Items);
        Assert.Equal(readyInvalidations + 1, invalidations);
    }

    [Fact]
    public async Task A1_P9_7b1_CountFullOverBudgetRejectKeepsReadyAndDiagnosticShape()
    {
        var diagnostics = new DiagnosticSink();
        var invalidations = 0;
        var resolver = new DelegateResolver((request, _) => request.Range == "0-255"
            ? new(StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])))
            : new(StyleAssetResult.FromFound(PbfMany("Noto Sans", 300, 301, 302))));
        var options = GlyphAssetManagerOptions.Create(
            maxReadyEntries: 1,
            maxReadyBitmapBytes: 8);
        await using var manager = Create(
            resolver, diagnostics, invalidate: () => invalidations++, options: options);

        _ = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        var readyInvalidations = invalidations;
        var failure = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);

        Assert.Equal(GlyphLoadResultKind.Failure, failure.Kind);
        Assert.Equal(1, manager.ReadyCount);
        Assert.Equal(4, manager.ReadyBitmapBytes);
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
        Assert.True(manager.TryGetFailure(["Noto Sans"], 300, out var snapshot));
        Assert.Equal(failure.FailureEpoch, snapshot.FailureEpoch);
        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(StyleErrorCode.InvalidValue, diagnostic.Diagnostic.Code);
        Assert.Equal("glyphs", diagnostic.Diagnostic.JsonPath);
        Assert.Equal(RecoveryScope.Feature, diagnostic.Diagnostic.Scope);
        Assert.Equal(DiagnosticDisposition.SkipLabel, diagnostic.Diagnostic.Disposition);
        Assert.Equal(readyInvalidations + 1, invalidations);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ProductionManagerPendingAndFailureCapsStaySuppressedUntilInvalidate()
    {
        var firstGate = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver((request, _) => request.Range switch
        {
            "0-255" => new(firstGate.Task),
            _ => new(StyleAssetResult.FromFailure(new FailureInfo("terminal"), StyleAssetRetryDisposition.Terminal)),
        });
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 1,
            maxReadyEntries: 2,
            maxFailureStates: 2,
            maxSuppressedKeys: 4);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);

        var first = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        await WaitUntilAsync(() => resolver.Calls == 1);
        Assert.Equal(
            GlyphEnsureResult.SuppressedQueuedInternally,
            manager.EnsureRangeRequested(["Noto Sans"], 300));
        Assert.Equal(
            GlyphEnsureResult.SuppressedQueuedInternally,
            manager.EnsureRangeRequested(["Noto Sans"], 600));

        firstGate.SetResult(StyleAssetResult.FromFailure(new FailureInfo("terminal"), StyleAssetRetryDisposition.Terminal));
        Assert.Equal(GlyphLoadResultKind.Failure, (await first).Kind);
        await WaitUntilAsync(() => resolver.Calls == 2);
        await WaitUntilAsync(() => manager.TryGetFailure(["Noto Sans"], 300, out _));

        // The second sticky failure fills the Failure cap.  The remaining
        // suppressed key must not auto-retry while that cap is full.
        await Task.Delay(50);
        Assert.Equal(2, resolver.Calls);
        Assert.Equal(
            GlyphEnsureResult.SuppressedQueuedInternally,
            manager.EnsureRangeRequested(["Noto Sans"], 900));
        await Task.Delay(50);
        Assert.Equal(2, resolver.Calls);

        manager.Invalidate(["Noto Sans"], 65);
        await WaitUntilAsync(() => resolver.Calls == 3);
        await WaitUntilAsync(() => manager.TryGetFailure(["Noto Sans"], 600, out _));
        Assert.Equal(3, resolver.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionManagerViewSwitchDrainsSuppressedFifoAndConvergesToFinalView()
    {
        var resolver = new PerRangeGateResolver();
        var options = GlyphAssetManagerOptions.Create(
            maxPendingFlights: 2,
            maxReadyEntries: 2,
            maxFailureStates: 4,
            maxSuppressedKeys: 4);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        var viewA0 = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        var viewA1 = manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None).AsTask();
        await WaitUntilAsync(() => resolver.Calls == 2);

        Assert.Equal(
            GlyphEnsureResult.SuppressedQueuedInternally,
            manager.EnsureRangeRequested(["Noto Sans"], 600));
        Assert.Equal(
            GlyphEnsureResult.SuppressedQueuedInternally,
            manager.EnsureRangeRequested(["Noto Sans"], 900));

        // Complete the two old-view flights in the opposite order.  FIFO
        // admission still drains view-B before the final view-C request.
        resolver.Complete("256-511", StyleAssetResult.FromFound(Pbf("Noto Sans", 300, [1, 2, 3, 4])));
        Assert.Equal(GlyphLoadResultKind.Ready, (await viewA1).Kind);
        await WaitUntilAsync(() => resolver.Calls == 3);
        Assert.Contains("512-767", resolver.RequestedRanges);

        resolver.Complete("0-255", StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])));
        Assert.Equal(GlyphLoadResultKind.Ready, (await viewA0).Kind);
        resolver.Complete("512-767", StyleAssetResult.FromFound(Pbf("Noto Sans", 600, [1, 2, 3, 4])));
        await WaitUntilAsync(() => resolver.Calls == 4);
        Assert.Contains("768-1023", resolver.RequestedRanges);
        resolver.Complete("768-1023", StyleAssetResult.FromFound(Pbf("Noto Sans", 900, [1, 2, 3, 4])));

        await WaitUntilAsync(() => manager.TryGetGlyph(["Noto Sans"], 900, out _));
        Assert.True(manager.TryGetGlyph(["Noto Sans"], 600, out _));
        Assert.Equal(GlyphEnsureResult.AlreadyTracked, manager.EnsureRangeRequested(["Noto Sans"], 600));
        Assert.Equal(GlyphEnsureResult.AlreadyTracked, manager.EnsureRangeRequested(["Noto Sans"], 900));
        Assert.Equal(4, resolver.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_A10_P1_3_P1_4_EpochDiagnosticAndControlUseOneOrderedDispatcher()
    {
        var diagnostics = new DiagnosticSink();
        var events = new List<GlyphAssetManagerControlEventEnvelope>();
        var epochEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEpoch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<GlyphAssetManagerControlEventEnvelope> control = envelope =>
        {
            lock (events) events.Add(envelope);
            if (envelope.Kind == GlyphAssetManagerControlEventKind.EpochExhausted)
            {
                epochEntered.TrySetResult();
                releaseEpoch.Task.GetAwaiter().GetResult();
            }
        };
        var options = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound(), StyleAssetResult.FromNotFound());
        var manager = Create(resolver, diagnostics, control: control, options: options);
        Assert.Equal(GlyphLoadResultKind.NotFound, (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
        Assert.Equal(GlyphLoadResultKind.EpochExhausted, (await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None)).Kind);
        await epochEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = manager.DisposeAsync().AsTask();
        releaseEpoch.TrySetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { GlyphAssetManagerControlEventKind.EpochExhausted, GlyphAssetManagerControlEventKind.Disposed }, events.Select(item => item.Kind));
        Assert.Equal(new ulong[] { 1, 2 }, events.Select(item => item.Sequence));
        Assert.Single(diagnostics.Items, item => item.Identity is null);
        Assert.Equal(2, diagnostics.Items.Count);
        Assert.Equal(GlyphEnsureResult.Disposed, manager.EnsureRangeRequested(["Noto Sans"], 600));
        Assert.Equal(2, diagnostics.Items.Count);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_P1_5_FirstDisposeFromDispatcherCallbackDoesNotDeadlock()
    {
        GlyphAssetManager? manager = null;
        var events = new List<GlyphAssetManagerControlEventEnvelope>();
        manager = Create(
            new QueueResolver(StyleAssetResult.FromNotFound()),
            new DiagnosticSink(),
            control: envelope =>
            {
                lock (events) events.Add(envelope);
                if (envelope.Kind == GlyphAssetManagerControlEventKind.EpochExhausted)
                {
                    manager!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    Assert.True(manager.LifetimeDisposed);
                    Assert.True(manager.DisposeCompletion.IsCompleted);
                }
            },
            options: GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1));
        Assert.Equal(GlyphLoadResultKind.NotFound,
            (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
        await WaitUntilAsync(() => events.Count == 2);
        Assert.Equal(new[] { GlyphAssetManagerControlEventKind.EpochExhausted, GlyphAssetManagerControlEventKind.Disposed },
            events.Select(item => item.Kind));
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A10_P2_1_FirstDisposeFromManagerDiagnosticCleansUpAndSignalsOnce()
    {
        GlyphAssetManager? manager = null;
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = new DiagnosticSink(diagnostic =>
        {
            if (diagnostic.Identity is null)
            {
                manager!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Assert.True(manager.LifetimeDisposed);
                Assert.True(manager.DisposeCompletion.IsCompleted);
                callbackReturned.TrySetResult();
            }
        });
        manager = Create(new QueueResolver(StyleAssetResult.FromNotFound()), diagnostics,
            options: GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1));
        Assert.Equal(GlyphLoadResultKind.NotFound,
            (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.LifetimeDisposed);
        Assert.True(manager.DisposeCompletion.IsCompletedSuccessfully);
        await manager.DisposeAsync();
        Assert.True(manager.DisposeCompletion.IsCompletedSuccessfully);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_M25_RecordStateAndInvalidateExceptionsAreBoundedAndDoNotBlockWaiter()
    {
        var diagnostics = new DiagnosticSink(_ => throw new OperationCanceledException("callback"));
        var invalidations = 0;
        var manager = Create(new QueueResolver(StyleAssetResult.FromNotFound()), diagnostics,
            invalidate: () => { invalidations++; throw new InvalidOperationException("invalidate"); });
        var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GlyphLoadResultKind.NotFound, result.Kind);
        Assert.Equal(1, invalidations);
        Assert.IsType<OperationCanceledException>(manager.AssetCallbackFault!.Exception);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_M19_RecordStateAndInvalidateReenterOnlyOutsideGate()
    {
        GlyphAssetManager? manager = null;
        var reentries = 0;
        var diagnostics = new DiagnosticSink(_ =>
        {
            Task.Run(() => manager!.GetControlState()).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Interlocked.Increment(ref reentries);
        });
        manager = Create(new QueueResolver(StyleAssetResult.FromNotFound()), diagnostics,
            invalidate: () =>
            {
                Task.Run(() => manager!.TryGetGlyph(["Noto Sans"], 65, out _))
                    .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                Interlocked.Increment(ref reentries);
            });
        var result = await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GlyphLoadResultKind.NotFound, result.Kind);
        Assert.Equal(2, reentries);
        await manager.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A10_A14_P1_2_DisposeCallbackExceptionsNeverEscapeAndCleanupContinues(bool operationCanceled)
    {
        GlyphAssetManager? manager = null;
        var events = new List<GlyphAssetManagerControlEventEnvelope>();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver(async (_, token) =>
        {
            token.Register(() =>
            {
                manager!.GetControlState();
                if (operationCanceled) throw new OperationCanceledException("cancel callback");
                throw new InvalidOperationException("cancel callback");
            });
            registered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return StyleAssetResult.FromNotFound();
        });
        manager = Create(resolver, new DiagnosticSink(), control: envelope => events.Add(envelope));
        var waiter = manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None).AsTask();
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GlyphLoadResultKind.Disposed, (await waiter).Kind);
        Assert.NotNull(manager.DisposeCallbackFault);
        Assert.Single(events);
        await manager.DisposeAsync();
        Assert.Single(events);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_M20_StartPermitPreventsSuppressedFlightAfterEpochTransition()
    {
        var blocked = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateResolver((request, _) => request.Range switch
        {
            "0-255" => new(StyleAssetResult.FromNotFound()),
            "256-511" => new(blocked.Task),
            _ => new(StyleAssetResult.FromNotFound()),
        });
        var options = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1,
            maxPendingFlights: 1, maxReadyEntries: 2, maxFailureStates: 3, maxSuppressedKeys: 2);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        var second = manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None).AsTask();
        Assert.Equal(GlyphEnsureResult.EpochExhausted, manager.EnsureRangeRequested(["Noto Sans"], 600));
        blocked.SetResult(StyleAssetResult.FromNotFound());
        Assert.Equal(GlyphLoadResultKind.EpochExhausted, (await second).Kind);
        await Task.Delay(50);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal(GlyphEnsureResult.EpochExhausted, manager.EnsureRangeRequested(["Noto Sans"], 600));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A14_M20_DisposeBeforeStartPermitPreventsResolverInvocation()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var resolver = new QueueResolver(StyleAssetResult.FromNotFound());
        var options = GlyphAssetManagerOptions.Create(beforeFlightStart: () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        var manager = Create(resolver, new DiagnosticSink(), options: options);
        var ensure = Task.Run(() => manager.EnsureRangeRequested(["Noto Sans"], 65));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var dispose = manager.DisposeAsync().AsTask();
        release.Set();
        Assert.Equal(GlyphEnsureResult.Accepted, await ensure.WaitAsync(TimeSpan.FromSeconds(5)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task A10_M21_ControlCallbackThrowDoesNotStopNextSequence()
    {
        var calls = new List<GlyphAssetManagerControlEventEnvelope>();
        var options = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        var manager = Create(new QueueResolver(StyleAssetResult.FromNotFound(), StyleAssetResult.FromNotFound()),
            new DiagnosticSink(), options: options, control: envelope =>
            {
                lock (calls) calls.Add(envelope);
                throw new InvalidOperationException("control");
            });
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
        await manager.DisposeAsync();
        Assert.Equal(new[] { GlyphAssetManagerControlEventKind.EpochExhausted, GlyphAssetManagerControlEventKind.Disposed }, calls.Select(item => item.Kind));
        Assert.IsType<InvalidOperationException>(manager.AssetCallbackFault!.Exception);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_M19_M25_ManagerDiagnosticThrowStillCompletesEpochAndDispose()
    {
        var diagnostics = new DiagnosticSink(item =>
        {
            if (item.Identity is null) throw new OperationCanceledException("manager diagnostic");
        });
        var options = GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue - 1);
        var manager = Create(new QueueResolver(StyleAssetResult.FromNotFound(), StyleAssetResult.FromNotFound()), diagnostics, options: options);
        await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None);
        Assert.Equal(GlyphLoadResultKind.EpochExhausted,
            (await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None)).Kind);
        await WaitUntilAsync(() => manager.AssetCallbackFault is not null);
        Assert.IsType<OperationCanceledException>(manager.AssetCallbackFault!.Exception);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task P94a_A1_A3_A8_GlyphReuseEvictionAndInvalidateAreMeasuredWithoutChangingState()
    {
        static async Task<(
            int Calls,
            bool EvictedAfterThird,
            bool FirstRetained,
            bool ThirdRetained,
            bool EvictedAfterRerequest,
            bool FirstStillRetained,
            GlyphLoadResultKind InvalidatedResultKind,
            ulong InvalidatedFailureEpoch,
            ulong SnapshotFailureEpoch,
            int InvalidateCallbackCount,
            int DisposeCallbackCount)> RunAsync(
            AssetDemandDiagnostics? diagnostics)
        {
            var resolver = new QueueResolver(
                StyleAssetResult.FromFound(Pbf("Noto Sans", 65, [1, 2, 3, 4])),
                StyleAssetResult.FromFound(Pbf("Noto Sans", 300, [5, 6, 7, 8])),
                StyleAssetResult.FromFound(Pbf("Noto Sans", 600, [9, 10, 11, 12])),
                StyleAssetResult.FromFound(Pbf("Noto Sans", 300, [13, 14, 15, 16])),
                StyleAssetResult.FromNotFound());
            var options = GlyphAssetManagerOptions.Create(
                maxReadyEntries: 2,
                demandDiagnostics: diagnostics);
            var invalidateCallbackCount = 0;
            var controlEvents = new List<GlyphAssetManagerControlEventEnvelope>();
            await using var manager = Create(
                resolver,
                new DiagnosticSink(),
                invalidate: () => Interlocked.Increment(ref invalidateCallbackCount),
                control: envelope =>
                {
                    lock (controlEvents) controlEvents.Add(envelope);
                },
                options: options);

            Assert.Equal(GlyphLoadResultKind.Ready,
                (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
            Assert.Equal(GlyphLoadResultKind.Ready,
                (await manager.LoadRangeAsync(["Noto Sans"], 65, CancellationToken.None)).Kind);
            Assert.Equal(GlyphLoadResultKind.Ready,
                (await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None)).Kind);
            Assert.True(manager.TryGetGlyph(["Noto Sans"], 65, out _));
            Assert.Equal(GlyphLoadResultKind.Ready,
                (await manager.LoadRangeAsync(["Noto Sans"], 600, CancellationToken.None)).Kind);
            var evictedAfterThird = !manager.TryGetGlyph(["Noto Sans"], 300, out _);
            var thirdRetained = manager.TryGetGlyph(["Noto Sans"], 600, out _);
            var firstRetained = manager.TryGetGlyph(["Noto Sans"], 65, out _);
            var reRequest = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
            Assert.Equal(GlyphLoadResultKind.Ready, reRequest.Kind);
            var evictedAfterRerequest = !manager.TryGetGlyph(["Noto Sans"], 600, out _);
            var firstStillRetained = manager.TryGetGlyph(["Noto Sans"], 65, out _);
            manager.Invalidate(["Noto Sans"], 300);
            var invalidated = await manager.LoadRangeAsync(["Noto Sans"], 300, CancellationToken.None);
            Assert.Equal(GlyphLoadResultKind.NotFound, invalidated.Kind);
            Assert.NotNull(invalidated.FailureEpoch);
            Assert.True(manager.TryGetFailure(["Noto Sans"], 300, out var failureSnapshot));
            Assert.Equal(invalidated.FailureEpoch, failureSnapshot.FailureEpoch);

            await manager.DisposeAsync();
            Assert.True(manager.LifetimeDisposed);
            Assert.True(manager.DisposeCompletion.IsCompletedSuccessfully);
            var disposeCallbackCount = controlEvents.Count(item => item.Kind == GlyphAssetManagerControlEventKind.Disposed);

            return (
                resolver.Calls,
                evictedAfterThird,
                firstRetained,
                thirdRetained,
                evictedAfterRerequest,
                firstStillRetained,
                invalidated.Kind,
                invalidated.FailureEpoch!.Value,
                failureSnapshot.FailureEpoch,
                invalidateCallbackCount,
                disposeCallbackCount);
        }

        var off = await RunAsync(null);
        var enabledDiagnostics = new AssetDemandDiagnostics();
        var on = await RunAsync(enabledDiagnostics);

        var snapshot = enabledDiagnostics.GetSnapshot();
        Assert.Equal(off, on);
        Assert.True(on.EvictedAfterThird);
        Assert.True(on.FirstRetained);
        Assert.True(on.ThirdRetained);
        Assert.True(on.EvictedAfterRerequest);
        Assert.True(on.FirstStillRetained);
        Assert.Equal(GlyphLoadResultKind.NotFound, on.InvalidatedResultKind);
        Assert.Equal(on.InvalidatedFailureEpoch, on.SnapshotFailureEpoch);
        Assert.Equal(1, on.DisposeCallbackCount);
        Assert.Equal(5, on.Calls);
        Assert.Equal(5, snapshot.GlyphResolverFlightStartCount);
        Assert.Equal(4, snapshot.GlyphPbfDecodeStartCount);
        Assert.Equal(4, snapshot.GlyphReadyPublishCount);
        Assert.Equal(1, snapshot.GlyphNotFoundPublishCount);
        Assert.Equal(2, snapshot.GlyphReadyEvictionCount);
        Assert.Equal(1, snapshot.GlyphExplicitInvalidateCount);
    }

    [Fact]
    public void A7_M18_InitialMaxFailureGenerationIsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => GlyphAssetManagerOptions.Create(initialFailureGeneration: ulong.MaxValue));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureLimitCountsOnlyRealFailures(bool mixMissing)
    {
        var resolver = new DelegateResolver((request, _) =>
            request.FontStack[0] == "absent" ? new(StyleAssetResult.FromNotFound()) :
            new(StyleAssetResult.FromFailure(new FailureInfo("server"),
                request.Range == "0-255" ? StyleAssetRetryDisposition.Transient : StyleAssetRetryDisposition.Terminal)));
        await using var manager = Create(resolver, new DiagnosticSink());
        for (var i = 0; i < 128; i++)
        {
            if (mixMissing) Assert.Equal(GlyphLoadResultKind.NotFound,
                (await manager.LoadRangeAsync(["absent"], i * 256, default)).Kind);
            Assert.Equal(GlyphLoadResultKind.Failure,
                (await manager.LoadRangeAsync(["failed"], i * 256, default)).Kind);
        }
        Assert.Equal(GlyphEnsureResult.SuppressedQueuedInternally, manager.EnsureRangeRequested(["later"], 65));
        Assert.Equal(mixMissing ? 256 : 128, resolver.Calls);
    }

    [Fact]
    public async Task ReadyAndNotFoundShare512EntriesAndMissEpochChangesOnReload()
    {
        var attempts = 0;
        var resolver = new DelegateResolver((request, _) =>
        {
            if (request.FontStack[0] == "target" && ++attempts <= 2)
                return new(StyleAssetResult.FromNotFound());
            return new(StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        });
        await using var manager = Create(resolver, new DiagnosticSink());
        var old = await manager.LoadRangeAsync(["target"], 65, default);
        var generation = manager.MissingGeneration(["target"], 65);
        Assert.NotNull(generation);
        for (int i = 0; i < 511; i++)
            Assert.Equal(GlyphLoadResultKind.Ready, (await manager.LoadRangeAsync(["R" + i], 65, default)).Kind);
        Assert.Equal(old.FailureEpoch, (await manager.LoadRangeAsync(["target"], 65, default)).FailureEpoch);
        await manager.LoadRangeAsync(["R511"], 65, default);
        Assert.False(manager.TryGetGlyph(["R0"], 65, out _));
        Assert.True(manager.TryGetFailure(["target"], 65, out _));
        for (var i = 1; i <= 512; i++) await manager.LoadRangeAsync(["R" + i], 65, default);
        Assert.False(manager.TryGetFailure(["target"], 65, out _));
        var next = await manager.LoadRangeAsync(["target"], 65, default);
        Assert.True(next.FailureEpoch > old.FailureEpoch);
        Assert.NotSame(generation, manager.MissingGeneration(["target"], 65));
        for (var i = 1; i <= 512; i++) await manager.LoadRangeAsync(["R" + i], 65, default);
        Assert.Equal(GlyphLoadResultKind.Ready, (await manager.LoadRangeAsync(["target"], 65, default)).Kind);
        Assert.Null(manager.MissingGeneration(["target"], 65));
        Assert.False(manager.TryGetFailure(["target"], 65, out _));
        Assert.True(manager.TryGetGlyph(["target"], 65, out _));
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task BitmapPressureAloneDoesNotDiscardNotFound()
    {
        var resolver = new DelegateResolver((request, _) => request.Range == "0-255"
            ? new(StyleAssetResult.FromNotFound())
            : new(StyleAssetResult.FromFound(Pbf("A", request.Range == "256-511" ? 256u : 512u, [1, 2, 3, 4]))));
        await using var manager = Create(resolver, new DiagnosticSink(),
            options: GlyphAssetManagerOptions.Create(maxReadyBitmapBytes: 4));
        await manager.LoadRangeAsync(["A"], 65, default);
        await manager.LoadRangeAsync(["A"], 256, default);
        await manager.LoadRangeAsync(["A"], 512, default);
        Assert.True(manager.TryGetFailure(["A"], 65, out var miss) && miss.IsNotFound);
        Assert.False(manager.TryGetGlyph(["A"], 256, out _));
        Assert.True(manager.TryGetGlyph(["A"], 512, out _));
    }

    private static GlyphAssetManager Create(
        IStyleAssetResolver resolver,
        DiagnosticSink sink,
        Action? invalidate = null,
        Action<GlyphAssetManagerControlEventEnvelope>? control = null,
        GlyphAssetManagerOptions? options = null,
        StyleDocumentContext? context = null) =>
        new(context ?? Context(), resolver, GlyphBitmapLayout.Create(0, 0), invalidate ?? (() => { }), sink, control ?? (_ => { }), options);

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        Encoding.UTF8.GetBytes("{\"version\":8,\"glyphs\":\"opaque-glyph\",\"sources\":{},\"layers\":[]}"),
        new StyleBaseLocation("opaque-base"));

    private static byte[] Pbf(string fontstack, uint id, byte[] bitmap)
    {
        static byte[] Var(ulong value)
        {
            var bytes = new List<byte>();
            while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
            bytes.Add((byte)value);
            return bytes.ToArray();
        }
        static void Field(List<byte> target, uint field, byte[] value)
        {
            target.AddRange(Var((field << 3) | 2)); target.AddRange(Var((ulong)value.Length)); target.AddRange(value);
        }
        var glyph = new List<byte>();
        glyph.AddRange(Var(8)); glyph.AddRange(Var(id));
        Field(glyph, 2, bitmap);
        glyph.AddRange(Var(24)); glyph.AddRange(Var(2));
        glyph.AddRange(Var(32)); glyph.AddRange(Var(2));
        glyph.AddRange(Var(56)); glyph.AddRange(Var(1));
        var stack = new List<byte>();
        Field(stack, 1, Encoding.UTF8.GetBytes(fontstack));
        Field(stack, 3, glyph.ToArray());
        var root = new List<byte>();
        Field(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private static byte[] PbfMany(string fontstack, params uint[] ids)
    {
        static byte[] Var(ulong value)
        {
            var bytes = new List<byte>();
            while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
            bytes.Add((byte)value);
            return bytes.ToArray();
        }
        static void Field(List<byte> target, uint field, byte[] value)
        {
            target.AddRange(Var((field << 3) | 2));
            target.AddRange(Var((ulong)value.Length));
            target.AddRange(value);
        }
        var stack = new List<byte>();
        Field(stack, 1, Encoding.UTF8.GetBytes(fontstack));
        foreach (var id in ids)
        {
            var glyph = new List<byte>();
            glyph.AddRange(Var(8)); glyph.AddRange(Var(id));
            Field(glyph, 2, [1, 2, 3, 4]);
            glyph.AddRange(Var(24)); glyph.AddRange(Var(2));
            glyph.AddRange(Var(32)); glyph.AddRange(Var(2));
            glyph.AddRange(Var(56)); glyph.AddRange(Var(1));
            Field(stack, 3, glyph.ToArray());
        }
        var root = new List<byte>();
        Field(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private static async Task ObserveCancellation(Task task, CancellationTokenSource source)
    {
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
        source.Dispose();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static int CodePoint(int rangeIndex)
    {
        var value = rangeIndex * 256;
        return value >= 0xD800 ? value + 0x800 : value;
    }

    private sealed class DiagnosticSink(Action<GlyphAssetDiagnostic>? record = null) : IGlyphAssetDiagnosticSink
    {
        internal List<GlyphAssetDiagnostic> Items { get; } = [];
        public void RecordState(GlyphAssetDiagnostic diagnostic)
        {
            lock (Items) Items.Add(diagnostic);
            record?.Invoke(diagnostic);
        }
    }

    private sealed class DelegateResolver(
        Func<GlyphAssetBindingRequest, CancellationToken, ValueTask<StyleAssetResult>> resolve) : IStyleAssetResolver
    {
        internal int Calls { get; private set; }
        internal GlyphAssetBindingRequest? LastRequest { get; private set; }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            return resolve(request, cancellationToken);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task InheritedTransientFailureDoesNotBlockDifferentRangeWithOneSlot()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromFailure(
            new FailureInfo("temporary"), StyleAssetRetryDisposition.Transient),
            StyleAssetResult.FromFound(Pbf("raw", 300, [1, 2, 3, 4]))) { Retry = new() };
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 1,
            maxFailureStates: 1, maxSuppressedKeys: 1);
        await using var previous = Create(resolver, new DiagnosticSink(), options: options);
        await previous.LoadRangeAsync(["Test"], 65, default);
        await using var next = Create(resolver, new DiagnosticSink(), options: options);
        next.InheritRetries(previous);
        next.FinishVisiblePass();
        await next.LoadRangeAsync(["Test"], 300, default);
        Assert.True(next.TryGetGlyph(["Test"], 300, out _));
        Assert.True(next.TryGetFailure(["Test"], 65, out _));
        Assert.Equal(2, resolver.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DeferredRangeLeavingViewReleasesWaiter()
    {
        var resolver = new DeferredResolver();
        await using var manager = Create(resolver, new DiagnosticSink());
        var pending = manager.LoadRangeAsync(["Test"], 65, default).AsTask();
        await resolver.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 100 && !pending.IsCompleted; i++)
        {
            manager.FinishVisiblePass();
            await Task.Delay(10);
        }
        Assert.Equal(GlyphLoadResultKind.Canceled, (await pending.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.False(manager.HasPendingWork);
    }

    private sealed class DeferredResolver : IStyleAssetResolver, IRetrySource
    {
        public MapRetry Retry { get; } = new();
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        {
            var uri = new Uri("https://origin.test/");
            using (var other = new MapRetry.Attempt())
            using (var response = await Retry.SendAsync(uri, () => Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)))) { }
            try { using var response = await Retry.SendAsync(uri, () => Task.FromResult(new HttpResponseMessage())); }
            catch (HttpRequestException) { Blocked.SetResult(); }
            return StyleAssetResult.FromFailure(new FailureInfo("blocked"), StyleAssetRetryDisposition.Transient);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token)
            => throw new NotSupportedException();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetryWaitReleasesSingleFlightAndDisposalCancelsWake()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromFailure(
            new FailureInfo("temporary"), StyleAssetRetryDisposition.Transient),
            StyleAssetResult.FromFound(Pbf("raw", 300, [1, 2, 3, 4]))) { Retry = new() };
        int wakes = 0;
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 2,
            maxFailureStates: 2, maxSuppressedKeys: 1);
        await using (var manager = Create(resolver, new DiagnosticSink(), () => Interlocked.Increment(ref wakes), options: options))
        {
            await manager.LoadRangeAsync(["Test"], 65, default);
            await manager.LoadRangeAsync(["Test"], 300, default);
            Assert.True(manager.TryGetGlyph(["Test"], 300, out _));
            Assert.Equal(2, resolver.Calls);
        }
        int atDispose = wakes;
        await Task.Delay(1100);
        Assert.Equal(atDispose, wakes);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetryVisibleReusesOnlyFailureSlotAndCoalesces()
    {
        var resolver = new QueueResolver(StyleAssetResult.FromFailure(
            new FailureInfo("temporary"), StyleAssetRetryDisposition.Transient),
            StyleAssetResult.FromFound(Pbf("raw", 65, [1, 2, 3, 4]))) { Retry = new() };
        var options = GlyphAssetManagerOptions.Create(maxPendingFlights: 1, maxReadyEntries: 1,
            maxFailureStates: 1, maxSuppressedKeys: 1);
        await using var manager = Create(resolver, new DiagnosticSink(), options: options);
        await manager.LoadRangeAsync(["Test"], 65, default);
        await Task.Delay(1100);
        Assert.Equal(1, resolver.Calls);
        manager.TryGetFailure(["Test"], 65, out _, visible: true);
        manager.TryGetFailure(["Test"], 66, out _, visible: true);
        await manager.LoadRangeAsync(["Test"], 65, default);
        Assert.Equal(2, resolver.Calls);
        Assert.False(manager.TryGetFailure(["Test"], 65, out _));
    }

    private sealed class QueueResolver(params StyleAssetResult[] results) : IStyleAssetResolver, IRetrySource
    {
        public MapRetry? Retry { get; init; }
        private readonly Queue<StyleAssetResult> _results = new(results);
        internal int Calls { get; private set; }
        internal GlyphAssetBindingRequest? LastRequest { get; private set; }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Calls++; LastRequest = request;
            return new(_results.Count == 0 ? StyleAssetResult.FromNotFound() : _results.Dequeue());
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class BlockingResolver(TaskCompletionSource<StyleAssetResult> completion) : IStyleAssetResolver
    {
        internal TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }
        internal CancellationToken CallerToken { get; private set; }
        public async ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Calls++; CallerToken = cancellationToken; Started.TrySetResult(true);
            return await completion.Task.ConfigureAwait(false);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class PerRangeGateResolver : IStyleAssetResolver
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, TaskCompletionSource<StyleAssetResult>> _gates = new(StringComparer.Ordinal);
        private readonly List<string> _requestedRanges = [];

        internal int Calls
        {
            get { lock (_gate) return _requestedRanges.Count; }
        }

        internal IReadOnlyList<string> RequestedRanges
        {
            get { lock (_gate) return _requestedRanges.ToArray(); }
        }

        public async ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            Task<StyleAssetResult> task;
            lock (_gate)
            {
                _requestedRanges.Add(request.Range);
                if (!_gates.TryGetValue(request.Range, out var gate))
                {
                    gate = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _gates.Add(request.Range, gate);
                }

                task = gate.Task;
            }

            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        internal void Complete(string range, StyleAssetResult result)
        {
            lock (_gate)
            {
                if (!_gates.TryGetValue(range, out var gate))
                    throw new InvalidOperationException($"Range '{range}' has not started.");
                gate.TrySetResult(result);
            }
        }

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ProbeMessageException(string? message, bool throws = false) : Exception
    {
        internal int ReadCount { get; private set; }
        internal string Expected => !throws && message is { Length: > 0 } && !string.IsNullOrWhiteSpace(message) && message == message.Trim()
            ? message : "resolver exception";
        public override string Message
        {
            get
            {
                ReadCount++;
                if (throws) throw new InvalidOperationException("message getter");
                return message!;
            }
        }
    }
}
