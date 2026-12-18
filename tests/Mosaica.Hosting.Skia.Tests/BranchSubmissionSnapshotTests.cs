using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class BranchSubmissionSnapshotTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task PendingOverlapKeepsOneFetchWhileOldHandleIsSuperseded()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var c = new TileId(14, 8194, 8192);
        var d = new TileId(14, 8195, 8192);
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left) => new(
            new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        var source = new Source(c);
        var decodes = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var runtime = new SymbolPreparationRuntime(context, new NoAssets(),
            GlyphBitmapLayout.Create(0, 0), static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        await using var branch = new SourceTileBranch(new MultiSourceBranchSnapshot(
            new CompositeSourceIdentity(Guid.NewGuid(), "s"), source, source, source.Descriptor),
            preparer, new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = _ =>
                {
                    Interlocked.Increment(ref decodes);
                    return MvtDecoder.Decode(Convert.FromHexString(
                        "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));
                }
            });
        try
        {
            branch.Submit(At(128), context.Style);
            var initial = branch.CurrentSubmission;
            Assert.Equal(new[] { new TilePlacement(a, 0), new TilePlacement(b, 0) }, initial.Targets);
            foreach (var tile in new[] { a, b })
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await initial.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            var first = branch.Capture(initial);
            try
            {
                Assert.True(first.IsComplete);
                Assert.Equal(2, first.Items.Count);
                Assert.Equal(2, first.Leases.Count);
            }
            finally { foreach (var lease in first.Leases) lease.Dispose(); }
            Assert.All(first.Leases, lease => Assert.True(lease.IsDisposed));

            branch.Submit(At(640), context.Style);
            var middle = branch.CurrentSubmission;
            Assert.NotSame(initial.Handle, middle.Handle);
            Assert.Equal(new[] { new TilePlacement(b, 0), new TilePlacement(c, 0) }, middle.Targets);
            var readyB = middle.Handle!.TryAcquire(b);
            try
            {
                Assert.Equal(TileLoadOutcomeKind.Ready, readyB.Outcome.Kind);
                Assert.NotNull(readyB.Lease);
            }
            finally { readyB.Lease?.Dispose(); }
            // The token is published by the same TCS as entry into the blocked C fetch.
            var cToken = await source.Requested.Task.WaitAsync(timeout.Token);
            Assert.False(cToken.IsCancellationRequested);
            var oldWait = middle.Handle.WaitForOutcomeAsync(c, timeout.Token).AsTask();
            Assert.False(oldWait.IsCompleted);
            branch.Submit(At(1152), context.Style);
            var current = branch.CurrentSubmission;
            Assert.NotSame(middle.Handle, current.Handle);
            Assert.Equal(new[] { new TilePlacement(c, 0), new TilePlacement(d, 0) }, current.Targets);
            Assert.Equal(TileLoadOutcomeKind.Superseded, (await oldWait.WaitAsync(timeout.Token)).Kind);
            Assert.False(cToken.IsCancellationRequested);
            Assert.Equal(1, source.Fetches[c]);
            var pendingC = current.Handle!.TryAcquire(c);
            try
            {
                Assert.False(pendingC.Outcome.IsTerminal);
                Assert.Null(pendingC.Lease);
            }
            finally { pendingC.Lease?.Dispose(); }
            var stale = branch.Capture(middle);
            try
            {
                Assert.Equal(new[] { new TilePlacement(b, 0), new TilePlacement(c, 0) },
                    stale.Outcomes.Select(item => item.Placement));
                Assert.All(stale.Outcomes, item => Assert.Equal(TileLoadOutcomeKind.Superseded, item.Outcome));
                Assert.Empty(stale.Items);
                Assert.Empty(stale.Leases);
            }
            finally { foreach (var lease in stale.Leases) lease.Dispose(); }

            source.Release.TrySetResult();
            foreach (var tile in new[] { c, d })
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await current.Handle.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            var final = branch.Capture(current);
            try
            {
                Assert.True(final.IsComplete);
                Assert.True(final.HasDrawable);
                Assert.Equal(2, final.Items.Count);
                Assert.Equal(2, final.Leases.Count);
                var expected = new[] { new TilePlacement(c, 0), new TilePlacement(d, 0) };
                Assert.Equal(expected, final.Items.Select(item => item.Placement));
                Assert.Equal(expected, final.Outcomes.Select(item => item.Placement));
                Assert.All(final.Outcomes, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome));
                var work = branch.Coordinator.CaptureWorkDiagnostics(current.Handle);
                Assert.NotNull(work);
                Assert.Equal(4, work.FetchStartCount);
                Assert.Equal(4, work.DecodeStartCount);
                Assert.Equal(4, work.PrepareStartCount);
                Assert.Equal(4, Volatile.Read(ref decodes));
                Assert.Equal(4, source.Fetches.Count);
                Assert.All(new[] { a, b, c, d }, tile => Assert.Equal(1, source.Fetches[tile]));
            }
            finally { foreach (var lease in final.Leases) lease.Dispose(); }
        }
        finally { source.Release.TrySetResult(); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CaptureAndProgressStayWithTheirSubmissionAcrossCoverageChange()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var c = new TileId(14, 8194, 8192);
        var ab = new[] { new TilePlacement(a, 0), new TilePlacement(b, 0) };
        var bc = new[] { new TilePlacement(b, 0), new TilePlacement(c, 0) };
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left) => new(
            new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        var source = new Source(c);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var runtime = new SymbolPreparationRuntime(context, new NoAssets(),
            GlyphBitmapLayout.Create(0, 0), static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        var binding = new MultiSourceBranchSnapshot(new CompositeSourceIdentity(Guid.NewGuid(), "s"),
            source, source, source.Descriptor);
        var options = new TileLoadCoordinatorOptions(1, 1, 4)
        {
            Decoder = static _ => MvtDecoder.Decode(Convert.FromHexString(
                "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"))
        };
        await using var branch = new SourceTileBranch(binding, preparer, options);
        await using var foreign = new SourceTileBranch(binding, preparer, options);
        var empty = branch.CurrentSubmission;
        Assert.Null(empty.Handle);
        Assert.Empty(empty.Targets);
        var emptyCapture = branch.Capture();
        Assert.True(emptyCapture.IsComplete);
        Assert.False(emptyCapture.HasDrawable);
        Assert.Empty(emptyCapture.Items);
        Assert.Empty(emptyCapture.Leases);
        Assert.False(await branch.WaitForProgressAsync(empty, timeout.Token));
        Assert.Throws<ArgumentException>(() => foreign.Capture(empty));
        await Assert.ThrowsAsync<ArgumentException>(() => foreign.WaitForProgressAsync(empty, timeout.Token));

        SourceTileBranch.BranchCapture? held = null;
        try
        {
            branch.Submit(At(128), context.Style);
            var old = branch.CurrentSubmission;
            Assert.Equal(ab, old.Targets);
            Assert.Same(old.Handle, branch.Handle);
            var targets = Assert.IsAssignableFrom<IList<TilePlacement>>(old.Targets);
            Assert.Throws<NotSupportedException>(() => targets[0] = bc[0]);
            foreach (var tile in new[] { a, b })
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await old.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            held = branch.Capture(old);
            Assert.True(held.IsComplete);
            Assert.Equal(2, held.Items.Count);
            Assert.Equal(2, held.Leases.Count);
            object overlap;
            using (var pin = held.Items.Single(item => item.Placement.Tile == b).Lease.AcquireDrawPin())
                overlap = pin.Raw; // Identity token only outside this pin.

            branch.Submit(At(640), context.Style);
            var current = branch.CurrentSubmission;
            Assert.NotSame(old, current);
            Assert.NotSame(old.Handle, current.Handle);
            Assert.Equal(ab, old.Targets);
            Assert.Equal(bc, current.Targets);
            await source.Requested.Task.WaitAsync(timeout.Token);
            var staleCapture = branch.Capture(old);
            try
            {
                Assert.Equal(ab, staleCapture.Outcomes.Select(item => item.Placement));
                Assert.All(staleCapture.Outcomes, item => Assert.Equal(TileLoadOutcomeKind.Superseded, item.Outcome));
                Assert.Empty(staleCapture.Items);
                Assert.Empty(staleCapture.Leases);
            }
            finally { foreach (var lease in staleCapture.Leases) lease.Dispose(); }
            foreach (var item in held.Items)
            {
                Assert.False(item.Lease.IsDisposed);
                using var pin = item.Lease.AcquireDrawPin();
                Assert.NotNull(pin.Raw.PreparedSymbols);
            }

            var oldWait = branch.WaitForProgressAsync(old, timeout.Token);
            Assert.True(oldWait.IsCompletedSuccessfully);
            Assert.False(await oldWait);
            var newWait = branch.WaitForProgressAsync(current, timeout.Token);
            Assert.False(newWait.IsCompleted); // C cannot finish while its fetch barrier is held.
            source.Release.TrySetResult();
            Assert.True(await newWait.WaitAsync(timeout.Token));
            foreach (var tile in new[] { b, c })
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await current.Handle!.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            var ready = branch.Capture(current);
            try
            {
                Assert.True(ready.IsComplete);
                Assert.True(ready.HasDrawable);
                Assert.Equal(bc, ready.Items.Select(item => item.Placement));
                Assert.Equal(2, ready.Leases.Count);
                using var pin = ready.Items.Single(item => item.Placement.Tile == b).Lease.AcquireDrawPin();
                Assert.Same(overlap, pin.Raw);
            }
            finally { foreach (var lease in ready.Leases) lease.Dispose(); }
            var compatible = branch.Capture();
            try { Assert.Equal(bc, compatible.Items.Select(item => item.Placement)); }
            finally { foreach (var lease in compatible.Leases) lease.Dispose(); }
            Assert.False(await branch.WaitForProgressAsync(timeout.Token));
        }
        finally
        {
            source.Release.TrySetResult();
            if (held is not null) foreach (var lease in held.Leases) lease.Dispose();
        }
    }

    private sealed class Source(TileId blockedTile) : IMvtTileSource
    {
        public TaskCompletionSource<CancellationToken> Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentDictionary<TileId, int> Fetches { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Fetches.AddOrUpdate(tile, 1, static (_, count) => count + 1);
            if (tile == blockedTile)
            {
                Requested.TrySetResult(cancellationToken);
                await Release.Task.WaitAsync(cancellationToken);
            }
            return MvtFetchResult.FromData(tile, [1]);
        }
    }

    private sealed class NoAssets : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
