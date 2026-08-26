using System.Text;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class PointLabelCandidateTests
{
    [Fact]
    public async Task PrepareFrame_CollectsVisibleGlyphDemandOnlyAndIsOrderIndependent()
    {
        var hiddenText = string.Concat(Enumerable.Range(0, 80)
            .Select(index => char.ConvertFromUtf32(0x100 + (index * 256))));
        var calls = new List<string>();
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, codePoint) =>
            {
                var range = GlyphAssetManager.GenerateRange(codePoint);
                lock (calls) calls.Add(range);
                return tracked.Add(range)
                    ? GlyphEnsureResult.Accepted
                    : GlyphEnsureResult.AlreadyTracked;
            },
        };
        await using var runtime = CreateRuntimeFromStyle(
            MultiLayerStyle(hiddenText, "A", hiddenFirst: true),
            ensure: hooks.EnsureRangeRequested);
        using var prepared = Prepare(runtime, "ignored");

        Assert.Empty(calls);
        var hiddenRetryIndex = Enumerable.Range(0, prepared.RequestCount)
            .Single(index => prepared.GetRequest(index).Range == "256-511");
        Assert.True(prepared.TrySetRetryRequired(hiddenRetryIndex));
        var planner = new PointLabelCandidatePlanner(runtime);
        var z14 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));
        Assert.Single(z14.Candidates);
        Assert.Equal(new[] { "0-255" }, calls.Distinct(StringComparer.Ordinal));
        Assert.True(prepared.IsRetryRequired(hiddenRetryIndex));

        calls.Clear();
        var z142 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14.2, new WorldXY(0, 0)));
        Assert.Equal(2, z142.Candidates.Count);
        Assert.Contains("256-511", calls, StringComparer.Ordinal);
        Assert.False(prepared.IsRetryRequired(hiddenRetryIndex));

        calls.Clear();
        var backTo14 = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));
        Assert.Single(backTo14.Candidates);
        Assert.DoesNotContain(calls, range => range != "0-255");
    }

    [Fact]
    public async Task PrepareFrame_SharedIdentityWithHiddenOwnerRemainsVisibleDemand()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            MultiLayerStyle("A", "A", hiddenFirst: true),
            ensure: (_, codePoint) =>
            {
                calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        using var prepared = Prepare(runtime, "ignored");
        Assert.Equal(1, prepared.RequestCount);
        Assert.True(prepared.TrySetRetryRequired(0));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(14, new WorldXY(0, 0)));

        Assert.Equal(1, result.RetryAttempts);
        Assert.Equal(new[] { "0-255" }, calls);
    }

    [Fact]
    public async Task PrepareFrame_DeduplicatesRequestIdentityAcrossLabelsTilesAndWraps()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("AĀAĀ", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.Accepted;
            });
        using var first = Prepare(runtime, "AĀAĀ", tile: new TileId(0, 0, 0));
        using var second = Prepare(runtime, "AĀAĀ", tile: new TileId(1, 0, 0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, -1)),
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 1)),
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(2, calls.Count);
        Assert.Equal(2, calls.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4, result.Candidates.Count);
    }

    [Fact]
    public async Task PrepareFrame_RetryBudgetIsDistinctIdentityWideAndAdvancesCursor()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 40; index++)
            {
                var text = char.ConvertFromUtf32(65 + (index * 256));
                var tile = Prepare(
                    runtime,
                    "{name}",
                    properties: new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString(text) },
                    tile: new TileId(6, index, 0));
                prepared.Add(tile);
                Assert.True(tile.TrySetRetryRequired(0));
                visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
            }

            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, first.RetryAttempts);
            Assert.Equal(32, calls.Count);
            var firstBatch = calls.ToArray();
            calls.Clear();
            var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, second.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(40, firstBatch.Concat(calls).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public async Task PrepareFrame_RetryBudgetCapsDistinctIdentitiesWithMultipleOwners()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 40; index++)
            {
                var codePoint = char.ConvertFromUtf32(65 + (index * 256));
                foreach (var owner in Enumerable.Range(0, 2))
                {
                    var tile = Prepare(
                        runtime,
                        "{name}",
                        properties: new Dictionary<string, MvtValue>
                        {
                            ["name"] = MvtValue.FromString(codePoint),
                        },
                        tile: new TileId(7, (index * 2) + owner, 0));
                    prepared.Add(tile);
                    Assert.True(tile.TrySetRetryRequired(0));
                    visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
                }
            }

            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, first.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(32, calls.Distinct(StringComparer.Ordinal).Count());
            var firstBatch = calls.ToArray();

            calls.Clear();
            var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
            Assert.Equal(32, second.RetryAttempts);
            Assert.Equal(32, calls.Count);
            Assert.Equal(32, calls.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(40, firstBatch.Concat(calls).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public async Task PrepareFrame_RetryAndNewPartitionsAreExclusive()
    {
        var calls = new List<string>();
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("{name}", ""),
            ensure: (_, codePoint) =>
            {
                lock (calls) calls.Add(GlyphAssetManager.GenerateRange(codePoint));
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        var prepared = new List<PreparedSymbolTileData>();
        var visible = new List<VisiblePreparedSymbolTile>();
        try
        {
            for (var index = 0; index < 34; index++)
            {
                var tile = Prepare(
                    runtime,
                    "{name}",
                    properties: new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString(char.ConvertFromUtf32(65 + (index * 256))),
                    },
                    tile: new TileId(6, index, 1));
                prepared.Add(tile);
                if (index < 33) Assert.True(tile.TrySetRetryRequired(0));
                visible.Add(new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0)));
            }

            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                visible,
                Viewport(0, new WorldXY(0, 0)));

            Assert.Equal(32, result.RetryAttempts);
            Assert.Equal(33, calls.Count);
            Assert.Equal(33, calls.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            foreach (var tile in prepared) tile.Dispose();
        }
    }

    [Fact]
    public async Task PrepareFrame_RetryInFlightRemainsRetryAndSkipsConcurrentNewPass()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                var call = Interlocked.Increment(ref ensureCalls);
                if (call != 1) return GlyphEnsureResult.SuppressedRetryRequired;
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        Assert.True(prepared.TrySetRetryRequired(0));
        var visible = new[]
        {
            new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
        };

        var firstTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible, Viewport(0, new WorldXY(0, 0))));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(prepared.TryCaptureRequestState(
            prepared.GetRequest(0), out _, out var inFlightState));
        Assert.Equal(PreparedRequestRetryState.RetryInFlight, inFlightState);

        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible, Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(1, ensureCalls);
        Assert.True(prepared.IsRetryRequired(0));

        release.Set();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, first.RetryAttempts);
        Assert.Equal(1, ensureCalls);

        var next = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(1, next.RetryAttempts);
        Assert.Equal(2, ensureCalls);
    }

    [Fact]
    public async Task PrepareFrame_IdentityClaimSerializesRetryAcrossOwnersAndReleasesAfterCompletion()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                var call = Interlocked.Increment(ref ensureCalls);
                if (call == 1)
                {
                    entered.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                }

                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        Assert.True(first.TrySetRetryRequired(0));
        Assert.True(second.TrySetRetryRequired(0));

        var firstVisible = new[]
        {
            new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
        };
        var secondVisible = new[]
        {
            new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
        };
        var firstTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            firstVisible, Viewport(0, new WorldXY(0, 0))));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            secondVisible, Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(1, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));

        release.Set();
        var firstResult = await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, firstResult.RetryAttempts);
        Assert.Equal(1, ensureCalls);

        var next = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(1, next.RetryAttempts);
        Assert.Equal(2, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));
    }

    [Fact]
    public async Task RetrySuppressedRanges_AndPrepareFrameShareIdentityClaim()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            AfterRetryPermitAcquired = _ =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        Assert.True(first.TrySetRetryRequired(0));
        Assert.True(second.TrySetRetryRequired(0));

        var oldRetryTask = Task.Run(() => runtime.RetrySuppressedRanges([first]));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        var concurrent = await Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, concurrent.RetryAttempts);
        Assert.Equal(0, ensureCalls);

        release.Set();
        Assert.Equal(1, await oldRetryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, ensureCalls);
        Assert.True(first.IsRetryRequired(0));
        Assert.True(second.IsRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_SuppressedQueuedDemandIsAcknowledgedWithoutRetry()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", ""),
            ensure: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return GlyphEnsureResult.SuppressedQueuedInternally;
            });
        using var prepared = Prepare(runtime, "A");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(0, result.RetryAttempts);
        Assert.Equal(1, calls);
        Assert.False(prepared.IsRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_DoesNotRetryAnAllHiddenPreparedRequest()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", "").Replace(
                "\"source-layer\":\"roads\",\"layout\"",
                "\"source-layer\":\"roads\",\"minzoom\":14.2,\"layout\"",
                StringComparison.Ordinal),
            ensure: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return GlyphEnsureResult.SuppressedRetryRequired;
            });
        using var prepared = Prepare(runtime, "ignored");
        Assert.True(prepared.TrySetRetryRequired(0));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Empty(result.Candidates);
        Assert.Equal(0, calls);
        Assert.True(prepared.IsRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_DisposeRaceDropsCapturedRetryStateWithoutBlocking()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return GlyphEnsureResult.SuppressedRetryRequired;
            },
            TryGetGlyph = (_, _) => new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleJson("A", "")),
            new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var frameTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        Assert.Empty(result.Candidates);
        Assert.False(prepared.IsRetryRequired(0));
        Assert.False(prepared.TrySetRetryRequired(0));
    }

    [Fact]
    public async Task PrepareFrame_CaptureBeforeDisposeDoesNotEnsureDisposedDemand()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleJson("A", "")),
            new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            context, new NoopResolver(), GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeRetry = () =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        var frameTask = Task.Run(() => planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        prepared.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(result.Candidates);
        Assert.Equal(0, ensureCalls);
    }

    [Fact]
    public async Task PrepareFrame_DisposingOneOwnerKeepsOtherOwnerAndSingleDemand()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var ensureCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Interlocked.Increment(ref ensureCalls);
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var frameTask = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            ],
            Viewport(0, new WorldXY(0, 0))));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        first.Dispose();
        release.Set();
        var result = await frameTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, ensureCalls);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(second.Tile, candidate.Candidate.StableGroupOrderKey.TilePlacement.Tile);
    }

    [Fact]
    public async Task PrepareFrame_EnsureCallbackReentryDoesNotDeadlockOrDuplicateCandidate()
    {
        SymbolPreparationRuntime? runtime = null;
        PreparedSymbolTileData? prepared = null;
        var callbackCalls = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref callbackCalls));
                Assert.NotNull(runtime);
                Assert.NotNull(prepared);
                Assert.True(runtime!.TryGetGlyph(prepared!, new[] { "A" }, 65, out _));
                _ = runtime.Collector.GetSnapshot();
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        runtime = new SymbolPreparationRuntime(
            StyleDocumentContext.Load(
                Encoding.UTF8.GetBytes(StyleJson("A", "")),
                new StyleBaseLocation("base")),
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        prepared = Prepare(runtime, "A");
        try
        {
            var result = await Task.Run(() => new PointLabelCandidatePlanner(runtime!).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared!, new TilePlacement(prepared!.Tile, 0))],
                Viewport(0, new WorldXY(0, 0)))).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(result.Candidates);
            Assert.Equal(1, callbackCalls);
        }
        finally
        {
            prepared!.Dispose();
            await runtime!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task PrepareFrame_LayerOrderPermutationKeepsDemandAndCandidateSets()
    {
        static async Task<(string[] Demands, string[] Candidates)> RunAsync(string style)
        {
            var demands = new List<string>();
            await using var runtime = CreateRuntimeFromStyle(
                style,
                ensure: (_, codePoint) =>
                {
                    lock (demands) demands.Add(GlyphAssetManager.GenerateRange(codePoint));
                    return GlyphEnsureResult.Accepted;
                });
            using var prepared = Prepare(runtime, "ignored");
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
                Viewport(14, new WorldXY(0, 0)));
            return (demands.ToArray(),
                result.Candidates.Select(static candidate => candidate.Layout.LabelIdentity.StyleLayerId + ":" + candidate.Layout.Text)
                    .OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        }

        var first = await RunAsync(MultiLayerStyle("Ā", "A", hiddenFirst: true, hiddenMinZoom: "0"));
        var second = await RunAsync(MultiLayerStyle("Ā", "A", hiddenFirst: false, hiddenMinZoom: "0"));
        Assert.Equal(first.Demands, second.Demands);
        Assert.Equal(first.Candidates, second.Candidates);
    }

    [Fact]
    public async Task PrepareFrame_RealBoundedManagerDefersHiddenDemandAndPreservesOrder()
    {
        static async Task<(string[] Demands, string[] Candidates, string[] Diagnostics)> RunAsync(
            bool hiddenFirst)
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                using var flightBarrier = new ManualResetEventSlim(false);
                var resolver = new RecordingResolver();
                var context = StyleDocumentContext.Load(
                    Encoding.UTF8.GetBytes(MultiLayerStyle("Ā", "A", hiddenFirst)),
                    new StyleBaseLocation("base"));
                await using var runtime = new SymbolPreparationRuntime(
                    context,
                    resolver,
                    GlyphBitmapLayout.Create(0, 0),
                    static () => { },
                    sink: sink,
                    options: GlyphAssetManagerOptions.Create(
                        maxPendingFlights: 1,
                        maxReadyEntries: 1,
                        maxFailureStates: 1,
                        maxSuppressedKeys: 1,
                        beforeFlightStart: flightBarrier.Wait));
                using var prepared = Prepare(runtime, "ignored", tile: new TileId(1, 0, 0));

                var before = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                    .ToArray();
                Assert.Empty(before);

                var planner = new PointLabelCandidatePlanner(runtime);
                var firstFrame = planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    Viewport(14, new WorldXY(0, 0)));
                // The visible range is admitted, but no candidate may be built
                // until the real manager has completed its resolver flight.
                Assert.Empty(firstFrame.Candidates);

                var during = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                    .ToArray();
                Assert.Contains(during, @event => @event.AssetRequest?.EndsWith("/0-255", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(during, @event => @event.AssetRequest?.EndsWith("/256-511", StringComparison.Ordinal) == true);

                flightBarrier.Set();
                await WaitUntilAsync(() => resolver.GlyphRanges.Count > 0);
                await WaitUntilAsync(() => runtime.TryGetGlyph(prepared, new[] { "A" }, 65, out _));
                var demands = resolver.GlyphRanges.ToArray();
                Assert.Equal(new[] { "0-255" }, demands);
                var readyFrame = planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    Viewport(14, new WorldXY(0, 0)));
                var candidates = readyFrame.Candidates
                    .Select(static candidate => string.Join(
                        ":",
                        candidate.Layout.LabelIdentity.StyleLayerId,
                        candidate.Layout.Text,
                        candidate.Candidate.Role,
                        string.Join(",", candidate.Layout.Glyphs.Select(glyph => glyph.CodePoint))))
                    .OrderBy(static value => value, StringComparer.Ordinal)
                    .ToArray();
                var diagnostics = during
                    .Select(static @event => @event.AssetRequest ?? string.Empty)
                    .OrderBy(static value => value, StringComparer.Ordinal)
                    .ToArray();
                return (demands, candidates, diagnostics);
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }

        var first = await RunAsync(hiddenFirst: true);
        var second = await RunAsync(hiddenFirst: false);
        Assert.Equal(first.Demands, second.Demands);
        Assert.Equal(first.Candidates, second.Candidates);
        Assert.Equal(first.Diagnostics, second.Diagnostics);
    }

    [Fact]
    public async Task PrepareFrame_WrapsOnePreparedTileWithoutDroppingWrapIdentity()
    {
        await using var runtime = CreateRuntime("AB");
        using var prepared = Prepare(runtime, "AB");
        var planner = new PointLabelCandidatePlanner(runtime);
        var canonical = new TileId(0, 0, 0);
        var result = planner.PrepareFrame(
            new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, -1)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, 0)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(canonical, 1)),
            },
            Viewport(0, new WorldXY(0, 0)));

        Assert.Equal(3, result.Candidates.Count);
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.GroupId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.StableGroupOrderKey.TilePlacement.Wrap).Distinct().Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.AnchorWorld).Distinct().Count());
        Assert.Equal(3, result.Candidates.Select(candidate => candidate.Candidate.ScreenAnchor).Distinct().Count());
        Assert.All(result.Candidates, candidate => Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId));
    }

    [Fact]
    public async Task DiagnosticPresentationLabelsRetainEachWrapAndOrigin()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime("A", sink: sink);
            using var prepared = Prepare(runtime, "A");
            var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, -1), MapPresentationOrigin.StableFallback),
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0), MapPresentationOrigin.Target),
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1), MapPresentationOrigin.Target),
                ],
                Viewport(0, new WorldXY(0, 0)),
                frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var labels = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D6Candidate)
                .Select(static @event => @event.Label)
                .Where(static label => label is not null)
                .Select(static label => label!.Value)
                .ToArray();
            Assert.Equal(3, labels.Select(static label => label.Placement.Wrap).Distinct().Count());
            Assert.Contains(labels, static label => label.Placement.Wrap == -1
                && label.PresentationOrigin == MapPresentationOrigin.StableFallback);
            Assert.Equal(3, result.Candidates.Count);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task PrepareFrame_UsesPreparedTextAndGlyphReferencesWithoutFeatureReevaluation()
    {
        var properties = new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AB") };
        await using var runtime = CreateRuntime("{name}");
        using var prepared = Prepare(runtime, "{name}", properties);
        properties["name"] = MvtValue.FromString("ZZ");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("AB", candidate.Layout.Text);
        Assert.Equal(2, candidate.Layout.Glyphs.Count);
        Assert.All(candidate.Layout.Glyphs, glyph => Assert.NotNull(glyph.Glyph));
    }

    [Fact]
    public async Task PrepareFrame_NeverReadsPreparedFeaturePropertiesAfterPrepare()
    {
        var properties = new ThrowingProperties(new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("AB"),
        });
        await using var runtime = CreateRuntime("{name}");
        using var prepared = Prepare(runtime, "{name}", properties);
        properties.ResetAccessCount();
        properties.ThrowOnAccess = true;

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("AB", candidate.Layout.Text);
        Assert.Equal(0, properties.AccessCount);
    }

    [Fact]
    public async Task PrepareFrame_ReevaluatesZoomFieldsButNeverFeatureText()
    {
        var style = StyleJson(
            "{name}",
            "",
            textSizeJson: "{\"stops\":[[0,12],[10,24]]}");
        var properties = new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("AB") };
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "{name}", properties);
        properties["name"] = MvtValue.FromString("ZZ");
        var placement = new TilePlacement(prepared.Tile, 0);
        var planner = new PointLabelCandidatePlanner(runtime);

        var low = Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var high = Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(10, new WorldXY(0, 0))).Candidates);

        Assert.Equal("AB", low.Layout.Text);
        Assert.Equal("AB", high.Layout.Text);
        Assert.Equal(12, low.Layout.TextSizeLogical);
        Assert.Equal(24, high.Layout.TextSizeLogical);
    }

    [Fact]
    public async Task PrepareFrame_HonorsLayerVisibilityMinInclusiveMaxExclusive()
    {
        var style = StyleJson("A", "").Replace(
            "\"source-layer\":\"roads\",",
            "\"source-layer\":\"roads\",\"minzoom\":1,\"maxzoom\":2,",
            StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var item = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(item, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Single(planner.PrepareFrame(item, Viewport(1, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(item, Viewport(2, new WorldXY(0, 0))).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_UsesMetricsScaleBaselineAndLogicalOverhang()
    {
        await using var runtime = CreateRuntime("A", glyph => new GlyphRecord(
            65,
            ReadOnlyMemory<byte>.Empty,
            10,
            12,
            10,
            12,
            -2,
            9,
            14));
        using var prepared = Prepare(runtime, "A");

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        var glyph = Assert.Single(candidate.Layout.Glyphs);
        Assert.Equal(24, candidate.Layout.TextSizeLogical);
        Assert.Equal(10.5, glyph.BaselineY, precision: 10);
        Assert.Equal(-6, glyph.BaselineX, precision: 10);
        Assert.Equal(-2, glyph.Glyph.Left);
        Assert.True(candidate.Candidate.CollisionBounds.Left < candidate.Candidate.ScreenAnchor.X);
    }

    [Fact]
    public async Task PrepareFrame_UsesHardLfAndTreatsCrAsDrawable()
    {
        var lookedUp = new List<int>();
        var ensured = new List<int>();
        await using var runtime = CreateRuntimeFromStyle(StyleJson("A\nA", ""), codePoint =>
        {
            lookedUp.Add(codePoint);
            return new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        }, (_, codePoint) =>
        {
            ensured.Add(codePoint);
            return GlyphEnsureResult.Accepted;
        });
        using var prepared = Prepare(runtime, "A\nA");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(2, candidate.Layout.Glyphs.Count);
        Assert.Equal(new[] { 0, 1 }, candidate.Layout.Glyphs.Select(glyph => glyph.LineIndex));
        Assert.DoesNotContain(0x000A, lookedUp);
        Assert.DoesNotContain(0x000A, ensured);

        lookedUp.Clear();
        await runtime.DisposeAsync();
        await using var crRuntime = CreateRuntime("A\rA", codePoint =>
        {
            lookedUp.Add(codePoint);
            return new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        });
        using var crPrepared = Prepare(crRuntime, "A\rA");
        var crCandidate = Assert.Single(new PointLabelCandidatePlanner(crRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(crPrepared, new TilePlacement(crPrepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(3, crCandidate.Layout.Glyphs.Count);
        Assert.Contains(0x000D, lookedUp);
    }

    [Fact]
    public async Task PrepareFrame_WrapsAtSpacesAndRetainsEmptyLineHeight()
    {
        var style = StyleJson("A A", "", textMaxWidthJson: "0.9");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A A");
        var wrapped = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(2, wrapped.Layout.LineWidths.Count);
        Assert.Equal(2, wrapped.Layout.Glyphs.Count);
        Assert.Equal(new[] { 0, 1 }, wrapped.Layout.Glyphs.Select(glyph => glyph.LineIndex));

        await runtime.DisposeAsync();
        await using var emptyRuntime = CreateRuntime("\n");
        using var emptyPrepared = Prepare(emptyRuntime, "\n");
        var empty = Assert.Single(new PointLabelCandidatePlanner(emptyRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(emptyPrepared, new TilePlacement(emptyPrepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(empty.Layout.Glyphs);
        Assert.Equal(2, empty.Layout.LineWidths.Count);
        Assert.Equal(24, empty.Layout.LineAdvance);
    }

    [Fact]
    public async Task PrepareFrame_RechecksSpaceSuffixAndPreservesSpaceOnlyLfLines()
    {
        var style = StyleJson("A BC D\n \nA", "", textMaxWidthJson: "0.9");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A BC D\n \nA");

        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal(5, candidate.Layout.LineWidths.Count);
        Assert.Equal(new[] { 0, 1, 1, 2, 4 }, candidate.Layout.Glyphs.Select(glyph => glyph.LineIndex));
        Assert.Equal(new[] { "A", "BC", "D", "A" }, candidate.Layout.Glyphs
            .GroupBy(glyph => glyph.LineIndex)
            .OrderBy(group => group.Key)
            .Select(group => new string(group.Select(glyph => (char)glyph.CodePoint).ToArray())));
        Assert.Equal(0, candidate.Layout.LineWidths[3]);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("top")]
    [InlineData("bottom")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("top-left")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-right")]
    public async Task PrepareFrame_AcceptsAllAnchorShapesAndAppliesRotationOffsetPadding(string anchor)
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: $"\"text-anchor\":\"{anchor}\",\"text-offset\":[1,2],\"text-rotate\":90,\"text-padding\":3,\"text-rotation-alignment\":\"map\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0), bearing: 20)).Candidates);
        Assert.Equal(70, candidate.Layout.RotationDegreesScreen, precision: 10);
        Assert.True(double.IsFinite(candidate.Candidate.CollisionBounds.Left));
        Assert.True(candidate.Candidate.CollisionBounds.Right > candidate.Candidate.CollisionBounds.Left);
        var glyph = Assert.Single(candidate.Layout.Glyphs);
        if (anchor == "top-left") Assert.Equal(24, glyph.BaselineX, precision: 10);
        if (anchor == "center") Assert.Equal(20, glyph.BaselineX, precision: 10);
    }

    [Fact]
    public async Task PrepareFrame_SkipsWhenAnyGlyphIsNotReadyWithoutWaiting()
    {
        var calls = 0;
        await using var runtime = CreateRuntime("AB", codePoint =>
        {
            Interlocked.Increment(ref calls);
            return codePoint == 'B'
                ? null
                : new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        });
        using var prepared = Prepare(runtime, "AB");
        var task = Task.Run(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(result.Candidates);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PrepareFrame_RetriesOneSuppressedRequestPerPreparedReference()
    {
        var calls = 0;
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson("A", ""),
            glyphFactory: null,
            ensure: (_, _) => Interlocked.Increment(ref calls) == 1
                ? GlyphEnsureResult.SuppressedRetryRequired
                : GlyphEnsureResult.Accepted);
        using var prepared = Prepare(runtime, "A");
        var retryCalls = 0;
        var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforeRetry = () => Interlocked.Increment(ref retryCalls),
        }).PrepareFrame(
            new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, -1)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1)),
            },
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(0, result.RetryAttempts);
        // New demand is attempted once in the New pass.  A suppression moves
        // the identity to Retry for the next frame rather than being retried
        // synchronously in the same frame.
        Assert.Equal(1, calls);
        Assert.Equal(1, retryCalls);
    }

    [Fact]
    public async Task PrepareFrame_RecordsLineAndIconCapabilitiesOnceAndKeepsTextOnly()
    {
        var lineObserved = 0;
        var style = StyleJson("A", "marker", extraLayout: "\"symbol-placement\":\"line\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", geometry: new MvtLineGeometry(new[]
        {
            new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        }));

        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            DeferredPlacementEvaluated = _ => Interlocked.Increment(ref lineObserved),
        });
        var first = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));
        var second = planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0)));

        Assert.Empty(first.Candidates);
        Assert.Empty(second.Candidates);
        Assert.Equal(2, lineObserved);
        var diagnostics = runtime.Collector.GetSnapshot();
        var line = Assert.Single(diagnostics, entry => entry.Diagnostic.JsonPath.EndsWith("symbol-placement", StringComparison.Ordinal));
        Assert.Equal(1, line.OccurrenceCount);
        Assert.Equal(StyleErrorCode.Unsupported, line.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, line.Diagnostic.Disposition);
    }

    [Fact]
    public async Task PrepareFrame_VisitsBothDeferredLinePlacementBranchesWithStableDiagnostics()
    {
        const string style = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"symbol-placement\":\"line\"}},"
            + "{\"id\":\"point\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"],\"symbol-placement\":\"point\"}}]}";
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", geometry: new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        }));
        var branches = new List<bool>();
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            DeferredBranchEvaluated = (_, isPoint) => branches.Add(isPoint),
        });
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(new[] { false, true }, branches);
        var entries = runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8")
            .ToArray();
        Assert.Equal(2, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal(StyleErrorCode.Unsupported, entry.Diagnostic.Code);
            Assert.Equal(RecoveryScope.Feature, entry.Diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLabel, entry.Diagnostic.Disposition);
            Assert.Equal(1, entry.OccurrenceCount);
        });
    }

    [Fact]
    public async Task PrepareFrame_ViewportYUsesNegativeCollisionSortAndPositiveDrawOrder()
    {
        var style = StyleJson("A", "", extraLayout: "\"symbol-z-order\":\"viewport-y\",\"text-allow-overlap\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: new TileLocalPoint(2048, 2048));
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(PointLabelOrderMode.ViewportY, candidate.Layout.OrderMode);
        Assert.Equal(-candidate.Candidate.ScreenAnchor.Y, candidate.Candidate.SortKey);
        Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
    }

    [Fact]
    public async Task PrepareFrame_ResolverLetsTheLowerScreenCandidateWinCollision()
    {
        await using var runtime = CreateRuntime("A");
        using var prepared = PreparePoints(runtime,
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2048, 2050));
        var planner = new PointLabelCandidatePlanner(runtime);
        var candidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;

        Assert.Equal(2, candidates.Count);
        Assert.True(candidates[0].Candidate.CollisionBounds.Intersects(candidates[1].Candidate.CollisionBounds));
        var resolved = LabelCandidateResolver.Resolve(
            candidates.Select(candidate => candidate.Candidate).ToArray(),
            new LabelCollisionIndex());

        var winner = Assert.Single(resolved).Candidate;
        var expected = candidates.MaxBy(candidate => candidate.Candidate.ScreenAnchor.Y)!.Candidate;
        Assert.Equal(expected.GroupId, winner.GroupId);
    }

    [Fact]
    public async Task PrepareFrame_AllowOverlapKeepsBothAndExposesPositiveDrawOrder()
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-z-order\":\"viewport-y\",\"text-allow-overlap\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = PreparePoints(runtime,
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2048, 2050));
        var planner = new PointLabelCandidatePlanner(runtime);
        var candidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;

        var resolved = LabelCandidateResolver.Resolve(
            candidates.Select(candidate => candidate.Candidate).ToArray(),
            new LabelCollisionIndex());
        Assert.Equal(2, resolved.Count);
        Assert.All(candidates, candidate =>
        {
            Assert.Equal(PointLabelOrderMode.ViewportY, candidate.Layout.OrderMode);
            Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
        });

        var drawOrder = candidates
            .OrderBy(candidate => candidate.Layout.ViewportYDrawOrder)
            .Select(candidate => candidate.Layout.ViewportYDrawOrder!.Value)
            .ToArray();
        Assert.True(drawOrder[0] < drawOrder[1]);
    }

    [Theory]
    [InlineData("source", false, false, "Source")]
    [InlineData("source", true, false, "ExplicitSortKey")]
    [InlineData("auto", false, true, "ViewportY")]
    [InlineData("auto", false, false, "Source")]
    [InlineData("auto", true, false, "ExplicitSortKey")]
    [InlineData("viewport-y", true, true, "ViewportY")]
    [InlineData("viewport-y", true, false, "Source")]
    public async Task PrepareFrame_ResolvesEverySymbolZOrderDecisionRow(
        string zOrder,
        bool explicitSortKey,
        bool viewportCondition,
        string expectedMode)
    {
        var properties = viewportCondition
            ? "\"text-allow-overlap\":true"
            : "\"text-ignore-placement\":true,\"icon-ignore-placement\":true";
        var sort = explicitSortKey ? ",\"symbol-sort-key\":4" : string.Empty;
        var style = StyleJson("A", "", extraLayout: $"\"symbol-z-order\":\"{zOrder}\"{sort},{properties}");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(Enum.Parse<PointLabelOrderMode>(expectedMode), candidate.Layout.OrderMode);
        Assert.Equal(LabelRole.Text, candidate.Candidate.Role);
        Assert.Equal(0, candidate.Candidate.VariantId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
        Assert.Equal(new StableSourceLayerIdentity("src", "label"), candidate.Candidate.StableGroupOrderKey.SourceLayerIdentity);
        if (expectedMode == nameof(PointLabelOrderMode.ViewportY))
        {
            Assert.Equal(-candidate.Candidate.ScreenAnchor.Y, candidate.Candidate.SortKey);
            Assert.Equal(candidate.Candidate.ScreenAnchor.Y, candidate.Layout.ViewportYDrawOrder);
        }
        else if (expectedMode == nameof(PointLabelOrderMode.ExplicitSortKey))
        {
            Assert.Equal(4, candidate.Candidate.SortKey);
            Assert.Null(candidate.Layout.ViewportYDrawOrder);
        }
        else
        {
            Assert.Null(candidate.Candidate.SortKey);
            Assert.Null(candidate.Layout.ViewportYDrawOrder);
        }
    }

    [Fact]
    public async Task PrepareFrame_PreservesCandidateIdentityFlagsSortAndPaintMetadata()
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-sort-key\":7,\"symbol-z-order\":\"source\",\"text-optional\":true,\"text-allow-overlap\":true,\"text-ignore-placement\":true",
            paintJson: "{\"text-color\":\"#12345678\",\"text-opacity\":0.25,\"text-halo-color\":\"#90abcdef\",\"text-halo-width\":2,\"text-halo-blur\":3,\"icon-opacity\":0.5}");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);

        Assert.Equal("src", candidate.Layout.LabelIdentity.SourceId);
        Assert.Equal("label", candidate.Layout.LabelIdentity.StyleLayerId);
        Assert.Equal(prepared.Tile, candidate.Layout.LabelIdentity.Tile);
        Assert.Equal(new TilePlacement(prepared.Tile, 0), candidate.Layout.Placement);
        Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
        Assert.Equal(7, candidate.Candidate.SortKey);
        Assert.True(candidate.Candidate.Optional);
        Assert.True(candidate.Candidate.AllowOverlap);
        Assert.True(candidate.Candidate.IgnorePlacement);
        Assert.Equal(PointLabelOrderMode.ExplicitSortKey, candidate.Layout.OrderMode);
        Assert.Null(candidate.Layout.ViewportYDrawOrder);
        Assert.Equal((byte)0x12, candidate.Layout.Color.R);
        Assert.Equal((byte)0x34, candidate.Layout.Color.G);
        Assert.Equal((byte)0x56, candidate.Layout.Color.B);
        Assert.Equal((byte)0x78, candidate.Layout.Color.A);
        Assert.Equal(0.25, candidate.Layout.Opacity);
        Assert.Equal((byte)0x90, candidate.Layout.HaloColor.R);
        Assert.Equal((byte)0xab, candidate.Layout.HaloColor.G);
        Assert.Equal((byte)0xcd, candidate.Layout.HaloColor.B);
        Assert.Equal((byte)0xef, candidate.Layout.HaloColor.A);
        Assert.Equal(2, candidate.Layout.HaloWidth);
        Assert.Equal(3, candidate.Layout.HaloBlur);
    }

    [Fact]
    public async Task PrepareFrame_IconOnlyWithoutSpriteRootIsUnavailableAndTextIconKeepsTextOnly()
    {
        await using var runtime = CreateRuntimeFromStyle(StyleJson("", "marker"));
        using var prepared = Prepare(runtime, "");
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(visible, Viewport(0, new WorldXY(0, 0))).Candidates);
        var icon = Assert.Single(runtime.Collector.GetSnapshot(), entry =>
            entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
        Assert.Equal(StyleErrorCode.InvalidValue, icon.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, icon.Diagnostic.Disposition);
        Assert.Equal(RecoveryScope.Feature, icon.Diagnostic.Scope);
        Assert.Equal("The style does not define a sprite descriptor.", icon.Diagnostic.Message);
        Assert.Equal(1, icon.OccurrenceCount);

        await runtime.DisposeAsync();
        await using var mixedRuntime = CreateRuntimeFromStyle(StyleJson("A", "marker"));
        using var mixed = Prepare(mixedRuntime, "A");
        var mixedCandidates = new PointLabelCandidatePlanner(mixedRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(mixed, new TilePlacement(mixed.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates;
        Assert.Empty(mixedCandidates);
    }

    [Fact]
    public async Task PrepareFrame_CameraIconIsEvaluatedAtFrameZoomAndCapabilityIsSticky()
    {
        var style = StyleJson("A", "").Replace(
            "\"icon-image\":\"\"",
            "\"icon-image\":{\"stops\":[[0,\"marker\"],[10,\"marker-zoom\"]]}",
            StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var item = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Empty(planner.PrepareFrame(item, Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Empty(planner.PrepareFrame(item, Viewport(10, new WorldXY(0, 0))).Candidates);
        Assert.Contains(runtime.Collector.GetSnapshot(), entry =>
            entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrepareFrame_SpriteReadyEmitsTextAndIconRolesWithSharedGroupIdentity()
    {
        var styleJson = StyleJson("A", "marker")
            .Replace("{\"version\":8,", "{\"version\":8,\"sprite\":\"opaque-sprite\",", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("base"));
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            2,
            2,
            new byte[]
            {
                255, 0, 0, 255, 0, 255, 0, 255,
                0, 0, 255, 255, 255, 255, 255, 255,
            },
            isSdf: false);
        var atlasIdentity = new SpriteAtlasIdentity(
            new object(),
            context.Base,
            context.Style.Sprite!,
            SpritePixelRatio.OneX);
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
            EnsureAtlasRequested = _ => SpriteEnsureResult.Accepted(atlasIdentity),
            TryGetSprite = (_, name) => string.Equals(name, "marker", StringComparison.Ordinal) ? slice : null,
        };
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        using var prepared = Prepare(runtime, "A");
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0)));

        var text = Assert.Single(result.Candidates);
        var icon = Assert.Single(result.IconCandidates);
        Assert.Equal(text.Candidate.GroupId, icon.Candidate.GroupId);
        Assert.Equal(text.Candidate.VariantId, icon.Candidate.VariantId);
        Assert.Equal(text.Candidate.ScreenAnchor, icon.Candidate.ScreenAnchor);
        Assert.Equal((2.0, 2.0), (icon.Layout.WidthLogical, icon.Layout.HeightLogical));
        Assert.Equal("marker", icon.Layout.Name);
        Assert.Equal(SpritePixelRatio.OneX, icon.Layout.PixelRatio);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesUsesTileLocalInverseAndNonDefaultExtent()
    {
        const uint extent = 1024;
        var style = StyleJson("A", "", extraLayout: "\"symbol-avoid-edges\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var interior = Prepare(runtime, "A", anchor: new TileLocalPoint(extent / 2.0, extent / 2.0), extent: extent);
        var interiorPlacement = new TilePlacement(interior.Tile, 0);
        var interiorCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(extent / 2.0, extent / 2.0),
            new TileGeometryContext(interiorPlacement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(interior, interiorPlacement) },
            Viewport(0, interiorCenter)).Candidates);

        using var edge = Prepare(runtime, "A", anchor: new TileLocalPoint(0, 0), extent: extent,
            tile: new TileId(1, 0, 0));
        var edgePlacement = new TilePlacement(edge.Tile, 0);
        var edgeCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(edgePlacement, extent));
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(edge, edgePlacement) },
            Viewport(0, edgeCenter)).Candidates);
    }

    [Theory]
    [InlineData(false, "viewport", 0.0, 4096u)]
    [InlineData(true, "viewport", 17.0, 1024u)]
    [InlineData(true, "map", 23.0, 1024u)]
    public async Task PrepareFrame_AvoidEdgesCombinesBearingRotationOffsetAndExtent(
        bool avoidEdges,
        string rotationAlignment,
        double bearing,
        uint extent)
    {
        var style = StyleJson(
            "A",
            "",
            extraLayout: $"\"symbol-avoid-edges\":{avoidEdges.ToString().ToLowerInvariant()},\"text-rotation-alignment\":\"{rotationAlignment}\",\"text-rotate\":31,\"text-offset\":[-0.25,-0.25],\"text-padding\":2");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var interior = Prepare(runtime, "A",
            anchor: new TileLocalPoint(extent / 2.0, extent / 2.0), extent: extent);
        var interiorPlacement = new TilePlacement(interior.Tile, 0);
        var interiorCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(extent / 2.0, extent / 2.0),
            new TileGeometryContext(interiorPlacement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(interior, interiorPlacement) },
            Viewport(0, interiorCenter, bearing)).Candidates);

        using var edge = Prepare(runtime, "A", anchor: new TileLocalPoint(0, 0), extent: extent,
            tile: new TileId(1, 0, 0));
        var edgePlacement = new TilePlacement(edge.Tile, 0);
        var edgeCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(0, 0), new TileGeometryContext(edgePlacement, extent));
        var edgeCandidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(edge, edgePlacement) },
            Viewport(0, edgeCenter, bearing)).Candidates;
        if (avoidEdges)
        {
            Assert.Empty(edgeCandidates);
        }
        else
        {
            Assert.Single(edgeCandidates);
        }
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesRotationThresholdUsesAllRotatedCorners()
    {
        const uint extent = 1024;
        const double edgeX = 16;
        const double edgeY = 512;
        var anchor = new TileLocalPoint(edgeX, edgeY);
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"viewport\",\"text-rotate\":0");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 0)).Candidates);

        var rotatedStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"viewport\",\"text-rotate\":30");
        await using var rotatedRuntime = CreateRuntimeFromStyle(rotatedStyle);
        using var rotated = Prepare(rotatedRuntime, "A", anchor: anchor, extent: extent);
        var rotatedPlacement = new TilePlacement(rotated.Tile, 0);
        var rotatedCenter = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(rotatedPlacement, extent));
        Assert.Empty(new PointLabelCandidatePlanner(rotatedRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(rotated, rotatedPlacement) },
            Viewport(0, rotatedCenter, bearing: 0)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesMapBearingThresholdUsesBearingInRotation()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var style = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-rotation-alignment\":\"map\",\"text-rotate\":0");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));
        var planner = new PointLabelCandidatePlanner(runtime);
        Assert.Single(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 0)).Candidates);
        Assert.Empty(planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center, bearing: 30)).Candidates);

        var observableStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"text-rotation-alignment\":\"map\",\"text-rotate\":0");
        await using var observableRuntime = CreateRuntimeFromStyle(observableStyle);
        using var observable = Prepare(observableRuntime, "A", anchor: new TileLocalPoint(512, 512), extent: extent);
        var observablePlacement = new TilePlacement(observable.Tile, 0);
        var observableCenter = TileGrid.TileLocalToWorld(
            new TileLocalPoint(512, 512), new TileGeometryContext(observablePlacement, extent));
        var observableCandidate = Assert.Single(new PointLabelCandidatePlanner(observableRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(observable, observablePlacement) },
            Viewport(0, observableCenter, bearing: 30)).Candidates);
        Assert.Equal(-30, observableCandidate.Layout.RotationDegreesScreen, precision: 10);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesOffsetThresholdUsesOffsetWithoutChangingGeometry()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var noOffsetStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-offset\":[0,0]");
        await using var noOffsetRuntime = CreateRuntimeFromStyle(noOffsetStyle);
        using var noOffset = Prepare(noOffsetRuntime, "A", anchor: anchor, extent: extent);
        var noOffsetPlacement = new TilePlacement(noOffset.Tile, 0);
        var noOffsetCenter = TileGrid.TileLocalToWorld(anchor,
            new TileGeometryContext(noOffsetPlacement, extent));
        Assert.Single(new PointLabelCandidatePlanner(noOffsetRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(noOffset, noOffsetPlacement) },
            Viewport(0, noOffsetCenter)).Candidates);

        var offsetStyle = StyleJson(
            "A",
            "",
            extraLayout: "\"symbol-avoid-edges\":true,\"text-offset\":[-0.5,0]");
        await using var offsetRuntime = CreateRuntimeFromStyle(offsetStyle);
        using var offset = Prepare(offsetRuntime, "A", anchor: anchor, extent: extent);
        var offsetPlacement = new TilePlacement(offset.Tile, 0);
        var offsetCenter = TileGrid.TileLocalToWorld(anchor,
            new TileGeometryContext(offsetPlacement, extent));
        Assert.Empty(new PointLabelCandidatePlanner(offsetRuntime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(offset, offsetPlacement) },
            Viewport(0, offsetCenter)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_AvoidEdgesThresholdUsesThePreparedExtent()
    {
        const uint extent = 1024;
        var anchor = new TileLocalPoint(16, 512);
        var style = StyleJson("A", "", extraLayout: "\"symbol-avoid-edges\":true");
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A", anchor: anchor, extent: extent);
        var placement = new TilePlacement(prepared.Tile, 0);
        var center = TileGrid.TileLocalToWorld(anchor, new TileGeometryContext(placement, extent));

        Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, center)).Candidates);
    }

    [Fact]
    public async Task PrepareFrame_IsPermutationInvariantAndSnapshotsLayoutCollections()
    {
        var sharedGlyph = new GlyphRecord(65, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);
        await using var runtime = CreateRuntime("A", _ => sharedGlyph);
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var firstItem = new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0));
        var secondItem = new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime);
        var ordered = planner.PrepareFrame(new[] { secondItem, firstItem }, Viewport(0, new WorldXY(0, 0)));
        var reversed = planner.PrepareFrame(new[] { firstItem, secondItem }, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(
            ordered.Candidates.Select(candidate => candidate.Candidate.GroupId),
            reversed.Candidates.Select(candidate => candidate.Candidate.GroupId));
        Assert.All(ordered.Candidates, candidate =>
        {
            Assert.Same(sharedGlyph, Assert.Single(candidate.Layout.Glyphs).Glyph);
            var glyphs = Assert.IsAssignableFrom<IList<PositionedGlyph>>(candidate.Layout.Glyphs);
            Assert.Throws<NotSupportedException>(() => glyphs.Add(Assert.Single(candidate.Layout.Glyphs)));
        });
    }

    [Fact]
    public async Task PrepareFrame_CapabilityLedgerIsBoundedAndClearedOnDispose()
    {
        var style = StyleJson("A", "", extraLayout: "\"symbol-placement\":\"line\"");
        await using var runtime = CreateRuntimeFromStyle(style);
        var line = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(10, 10) },
        });
        var secondLine = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(20, 20), new TileLocalPoint(30, 30) },
        });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, line, new Dictionary<string, MvtValue>()),
                    new DecodedFeature(null, secondLine, new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));
        var placement = new TilePlacement(prepared.Tile, 0);
        var planner = new PointLabelCandidatePlanner(runtime);
        planner.PrepareFrame(new[] { new VisiblePreparedSymbolTile(prepared, placement) }, Viewport(0, new WorldXY(0, 0)));
        Assert.Equal(2, prepared.CapabilityLedgerCount);
        var diagnostic = Assert.Single(runtime.Collector.GetSnapshot());
        Assert.Equal(2, diagnostic.OccurrenceCount);
        Assert.True(prepared.CapabilityLedgerCount <= (prepared.Labels.Count + prepared.DeferredSymbols.Count) * 2);
        prepared.Dispose();
        Assert.Equal(0, prepared.CapabilityLedgerCount);
    }

    [Fact]
    public async Task PrepareFrame_FixtureGateCoversAllSymbolZOrderAndRuntimeCandidates()
    {
        var path = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        if (string.IsNullOrWhiteSpace(path)) return;
        Assert.True(File.Exists(path));

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var symbolLayers = document.RootElement.GetProperty("layers")
            .EnumerateArray()
            .Where(layer => layer.TryGetProperty("type", out var type)
                && type.GetString() == "symbol")
            .ToArray();
        Assert.Equal(45, symbolLayers.Length);
        Assert.Equal(45, symbolLayers.Count(layer =>
            !layer.GetProperty("layout").TryGetProperty("symbol-z-order", out _)));
        Assert.Equal(0, symbolLayers.Count(layer =>
            layer.GetProperty("layout").TryGetProperty("symbol-sort-key", out _)));
        Assert.Equal(2, symbolLayers.Count(layer =>
            layer.GetProperty("layout").TryGetProperty("text-allow-overlap", out var text)
                && text.ValueKind == JsonValueKind.True
            || layer.GetProperty("layout").TryGetProperty("icon-allow-overlap", out var icon)
                && icon.ValueKind == JsonValueKind.True));
        Assert.Equal(43, symbolLayers.Count(layer =>
            !(layer.GetProperty("layout").TryGetProperty("text-allow-overlap", out var text)
                && text.ValueKind == JsonValueKind.True)
            && !(layer.GetProperty("layout").TryGetProperty("icon-allow-overlap", out var icon)
                && icon.ValueKind == JsonValueKind.True)));

        await using var runtime = CreateRuntimeFromContext(
            StyleDocumentContext.Load(File.ReadAllBytes(path), new StyleBaseLocation("fixture")));
        var evaluateSymbol = typeof(CompiledLayer).GetMethod(
            "EvaluateSymbol",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CompiledLayer.EvaluateSymbol seam is missing.");
        var typedFlags = runtime.Style.Layers
            .Where(layer => layer.Type == StyleLayerType.Symbol)
            .Select(layer =>
            {
                var evaluated = evaluateSymbol.Invoke(
                    layer,
                    new object[] { new StyleEvaluationContext(10, null) })
                    ?? throw new InvalidOperationException("EvaluateSymbol returned null.");
                var evaluatedType = evaluated.GetType();
                return new
                {
                    layer.Id,
                    TextAllowOverlap = (bool)evaluatedType.GetProperty(
                        "TextAllowOverlap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    TextIgnorePlacement = (bool)evaluatedType.GetProperty(
                        "TextIgnorePlacement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    IconAllowOverlap = (bool)evaluatedType.GetProperty(
                        "IconAllowOverlap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                    IconIgnorePlacement = (bool)evaluatedType.GetProperty(
                        "IconIgnorePlacement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(evaluated)!,
                };
            })
            .ToArray();
        Assert.Equal(45, typedFlags.Length);
        Assert.All(typedFlags, flags => Assert.True(
            flags.TextAllowOverlap
                || flags.IconAllowOverlap
                || !flags.TextIgnorePlacement
                || !flags.IconIgnorePlacement,
            $"{flags.Id} must participate in viewport-y ordering."));
        Assert.Equal(43, typedFlags.Count(flags =>
            !flags.TextAllowOverlap
            && !flags.IconAllowOverlap
            && (!flags.TextIgnorePlacement || !flags.IconIgnorePlacement)));
        Assert.Equal(43, typedFlags.Count(flags =>
            !flags.TextAllowOverlap
            && !flags.IconAllowOverlap
            && !flags.TextIgnorePlacement));
        Assert.Equal(43, typedFlags.Count(flags =>
            !flags.TextAllowOverlap
            && !flags.IconAllowOverlap
            && !flags.IconIgnorePlacement));

        var pointFeature = new DecodedFeature(
            null,
            new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
            new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("Fixture name"),
            });
        using var pointPrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("water_name", 2, 4096, new[] { pointFeature }),
            }),
            new TileContentRevision(1));
        var planner = new PointLabelCandidatePlanner(runtime);
        var pointCandidates = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(pointPrepared, new TilePlacement(pointPrepared.Tile, 0)) },
            Viewport(10, new WorldXY(0, 0))).Candidates;
        Assert.NotEmpty(pointCandidates);
        Assert.Contains(pointCandidates, candidate => candidate.Layout.Text == "Fixture name");
        Assert.All(pointCandidates, candidate => Assert.Equal(PointLabelOrderMode.ViewportY, candidate.Layout.OrderMode));

        var lineGeometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(100, 100), new TileLocalPoint(200, 200) },
        });
        var lineFeatures = new[]
        {
            new DecodedFeature(null, lineGeometry, new Dictionary<string, MvtValue>
            {
                ["ref"] = MvtValue.FromString("12"),
                ["ref_length"] = MvtValue.FromDouble(2),
                ["network"] = MvtValue.FromString("local"),
            }),
            new DecodedFeature(null, lineGeometry, new Dictionary<string, MvtValue>
            {
                ["ref"] = MvtValue.FromString("34"),
                ["ref_length"] = MvtValue.FromDouble(2),
                ["network"] = MvtValue.FromString("local"),
            }),
        };
        using var linePrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(1, 0, 1),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation_name", 2, 4096, lineFeatures),
            }),
            new TileContentRevision(1));
        Assert.True(linePrepared.DeferredSymbols.Count >= 2);
        var linePlacement = new TilePlacement(linePrepared.Tile, 0);
        var first = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(linePrepared, linePlacement) },
            Viewport(10, new WorldXY(0, 0)));
        var before = runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8")
            .ToArray();
        var second = planner.PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(linePrepared, linePlacement) },
            Viewport(10, new WorldXY(0, 0)));
        var after = runtime.Collector.GetSnapshot()
            .Where(entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8")
            .ToArray();

        Assert.Empty(first.Candidates);
        Assert.Empty(second.Candidates);
        Assert.NotEmpty(before);
        Assert.Equal(before.Sum(entry => entry.OccurrenceCount), after.Sum(entry => entry.OccurrenceCount));
        Assert.Equal(linePrepared.CapabilityLedgerCount, after.Sum(entry => entry.OccurrenceCount));
        Assert.True(linePrepared.CapabilityLedgerCount <=
            (linePrepared.Labels.Count + linePrepared.DeferredSymbols.Count) * 2);
        Assert.All(after, entry =>
        {
            Assert.Equal(StyleErrorCode.Unsupported, entry.Diagnostic.Code);
            Assert.Equal(RecoveryScope.Feature, entry.Diagnostic.Scope);
            Assert.Equal(DiagnosticDisposition.SkipLabel, entry.Diagnostic.Disposition);
            Assert.Null(entry.AssetRequest);
            Assert.Contains(".layout.symbol-placement", entry.Diagnostic.JsonPath, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task PrepareFrame_DisposedPreparedIsFrameSafeAndForeignOrDuplicateIsRejected()
    {
        await using var runtime = CreateRuntime("A");
        using var prepared = Prepare(runtime, "A");
        prepared.Dispose();
        var placement = new TilePlacement(prepared.Tile, 0);
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, placement) },
            Viewport(0, new WorldXY(0, 0)));
        Assert.Empty(result.Candidates);

        using var live = Prepare(runtime, "A");
        var visible = new[] { new VisiblePreparedSymbolTile(live, placement) };
        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            visible.Append(visible[0]).ToArray(), Viewport(0, new WorldXY(0, 0))));

        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(live, new TilePlacement(new TileId(1, 0, 0), 0)) },
            Viewport(0, new WorldXY(0, 0))));

        await using var otherRuntime = CreateRuntime("A");
        using var foreign = Prepare(otherRuntime, "A");
        Assert.Throws<ArgumentException>(() => new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(foreign, new TilePlacement(foreign.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))));
    }

    [Fact]
    public async Task PrepareFrame_DisposalBarrierDropsOnlyTheDisposedPreparedOwner()
    {
        await using var runtime = CreateRuntime("A");
        using var first = Prepare(runtime, "A", tile: new TileId(1, 0, 0));
        using var second = Prepare(runtime, "A", tile: new TileId(1, 1, 0));
        var firstItem = new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0));
        var secondItem = new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0));
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            BeforePreparedCandidateCommit = prepared =>
            {
                if (ReferenceEquals(prepared, first)) first.Dispose();
            },
        });
        var result = planner.PrepareFrame(new[] { firstItem, secondItem }, Viewport(0, new WorldXY(0, 0)));
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(second.Tile, candidate.Candidate.StableGroupOrderKey.TilePlacement.Tile);
    }

    [Fact]
    public async Task PrepareFrame_GroupIdUsesUtf8LengthPrefixesForOpaqueIdentity()
    {
        var style = StyleJson("A", "").Replace("\"id\":\"label\"", "\"id\":\"a:b日本\"", StringComparison.Ordinal);
        await using var runtime = CreateRuntimeFromStyle(style);
        using var prepared = Prepare(runtime, "A");
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) },
            Viewport(0, new WorldXY(0, 0))).Candidates);
        var byteLength = Encoding.UTF8.GetByteCount("a:b日本").ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("15;", candidate.Candidate.GroupId, StringComparison.Ordinal);
        Assert.Contains($"{byteLength}:a:b日本", candidate.Candidate.GroupId, StringComparison.Ordinal);
        Assert.Equal(LabelRole.Text, candidate.Candidate.Role);
        Assert.Equal(0, candidate.Candidate.VariantId);
        Assert.Equal(0, candidate.Candidate.LayerIndex);
    }

    private static SymbolPreparationRuntime CreateRuntime(
        string text,
        Func<int, GlyphRecord?>? glyphFactory = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var style = StyleJson(text, "");
        return CreateRuntimeFromStyle(style, glyphFactory, sink: sink);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromStyle(
        string styleJson,
        Func<int, GlyphRecord?>? glyphFactory = null,
        Func<IReadOnlyList<string>, int, GlyphEnsureResult>? ensure = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(styleJson), new StyleBaseLocation("base"));
        return CreateRuntimeFromContext(context, glyphFactory, ensure, sink);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromContext(
        StyleDocumentContext context,
        Func<int, GlyphRecord?>? glyphFactory = null,
        Func<IReadOnlyList<string>, int, GlyphEnsureResult>? ensure = null,
        IRuntimeDiagnosticSink? sink = null)
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = ensure ?? ((_, _) => GlyphEnsureResult.Accepted),
            TryGetGlyph = (_, codePoint) => glyphFactory is null
                ? new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8)
                : glyphFactory(codePoint),
        };
        var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: hooks);
        return runtime;
    }

    private static PreparedSymbolTileData PreparePoints(
        SymbolPreparationRuntime runtime,
        params TileLocalPoint[] anchors)
    {
        var features = anchors
            .Select(anchor => new DecodedFeature(
                null,
                new MvtPointGeometry(new[] { anchor }),
                new Dictionary<string, MvtValue>()))
            .ToArray();
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, features),
            }),
            new TileContentRevision(1));
    }

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        string text,
        IReadOnlyDictionary<string, MvtValue>? properties = null,
        MvtGeometry? geometry = null,
        TileLocalPoint? anchor = null,
        TileId? tile = null,
        TileContentRevision? contentRevision = null,
        uint extent = 4096)
    {
        var feature = new DecodedFeature(
            null,
            geometry ?? new MvtPointGeometry(new[] { anchor ?? new TileLocalPoint(2048, 2048) }),
            properties ?? new Dictionary<string, MvtValue>());
        return runtime.PrepareTile(
            "src",
            tile ?? new TileId(0, 0, 0),
            new DecodedVectorTile(new[] { new DecodedLayer("roads", 2, extent, new[] { feature }) }),
            contentRevision ?? new TileContentRevision(1));
    }

    private static ViewportSnapshot Viewport(double zoom, WorldXY center, double bearing = 0) => new(
        new CameraState(center, zoom, bearing, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static string StyleJson(
        string text,
            string icon,
            string extraLayout = "",
        string? textSizeJson = null,
        string? textMaxWidthJson = null,
        string? paintJson = null)
    {
        var textJson = JsonSerializer.Serialize(text);
        var iconJson = JsonSerializer.Serialize(icon);
        textSizeJson ??= "24";
        textMaxWidthJson ??= "0";
        var paint = string.IsNullOrWhiteSpace(paintJson) ? string.Empty : ",\"paint\":" + paintJson;
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"text-field\":", textJson,
            ",\"text-font\":[\"A\"],\"text-size\":", textSizeJson, ",\"text-line-height\":1,\"text-max-width\":", textMaxWidthJson, ",\"icon-image\":",
            iconJson,
            string.IsNullOrEmpty(extraLayout) ? "" : "," + extraLayout,
            "}", paint, "}]}" );
    }

    private static string MultiLayerStyle(
        string hiddenText,
        string visibleText,
        bool hiddenFirst,
        string hiddenMinZoom = "14.2")
    {
        static string Layer(string id, string text, string zoom) => string.Concat(
            "{\"id\":\"", id, "\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            zoom.Length == 0 ? string.Empty : "\"minzoom\":" + zoom + ",",
            "\"layout\":{\"text-field\":", JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"icon-image\":\"\"}}");

        var hidden = Layer("hidden", hiddenText, hiddenMinZoom);
        var visible = Layer("visible", visibleText, string.Empty);
        var layers = hiddenFirst ? hidden + "," + visible : visible + "," + hidden;
        return string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            layers,
            "]}");
    }

    private sealed class ThrowingProperties : IReadOnlyDictionary<string, MvtValue>
    {
        private readonly IReadOnlyDictionary<string, MvtValue> _values;

        internal ThrowingProperties(IReadOnlyDictionary<string, MvtValue> values) => _values = values;

        internal bool ThrowOnAccess { get; set; }
        internal int AccessCount { get; private set; }

        internal void ResetAccessCount() => AccessCount = 0;

        public MvtValue this[string key]
        {
            get
            {
                Guard();
                return _values[key];
            }
        }

        public IEnumerable<string> Keys => _values.Keys;
        public IEnumerable<MvtValue> Values => _values.Values;
        public int Count => _values.Count;

        public bool ContainsKey(string key)
        {
            Guard();
            return _values.ContainsKey(key);
        }

        public bool TryGetValue(string key, out MvtValue value)
        {
            Guard();
            AccessCount++;
            return _values.TryGetValue(key, out value);
        }

        public IEnumerator<KeyValuePair<string, MvtValue>> GetEnumerator() => _values.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private void Guard()
        {
            if (ThrowOnAccess) throw new InvalidOperationException("Prepared feature properties were accessed during frame preparation.");
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class RecordingResolver : IStyleAssetResolver
    {
        private readonly object _gate = new();
        private readonly List<string> _glyphRanges = [];

        internal IReadOnlyList<string> GlyphRanges
        {
            get
            {
                lock (_gate) return _glyphRanges.ToArray();
            }
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken)
        {
            lock (_gate) _glyphRanges.Add(request.Range);
            return ValueTask.FromResult<StyleAssetResult>(
                StyleAssetResult.FromFound(Pbf("A", 65, [1, 2, 3, 4])));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private static byte[] Pbf(string fontstack, uint id, byte[] bitmap)
    {
        static byte[] Var(ulong value)
        {
            var bytes = new List<byte>();
            while (value >= 0x80)
            {
                bytes.Add((byte)(value | 0x80));
                value >>= 7;
            }

            bytes.Add((byte)value);
            return bytes.ToArray();
        }

        static void Field(List<byte> target, uint field, byte[] value)
        {
            target.AddRange(Var((field << 3) | 2));
            target.AddRange(Var((ulong)value.Length));
            target.AddRange(value);
        }

        var glyph = new List<byte>();
        glyph.AddRange(Var(8));
        glyph.AddRange(Var(id));
        Field(glyph, 2, bitmap);
        glyph.AddRange(Var(24));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(32));
        glyph.AddRange(Var(2));
        glyph.AddRange(Var(56));
        glyph.AddRange(Var(1));
        var stack = new List<byte>();
        Field(stack, 1, Encoding.UTF8.GetBytes(fontstack));
        Field(stack, 3, glyph.ToArray());
        var root = new List<byte>();
        Field(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }
}
