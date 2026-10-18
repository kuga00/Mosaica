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
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            if (tile == blockedTile)
            {
                Requested.TrySetResult();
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
