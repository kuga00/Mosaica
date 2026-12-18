using System.Text;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed partial class PointLabelCandidateTests
{
    private sealed class LocalSink : IGlyphAssetDiagnosticSink
    {
        public void RecordState(GlyphAssetDiagnostic diagnostic) { }
    }

    private sealed class LocalResolver : ILocalGlyphResolver
    {
        internal string? LastStack;
        internal int Calls;
        internal Func<int, GlyphRecord?> Find = cp => new((uint)cp, default, 0, 0, 20, 20, 0, -7, 24)
            { LocalFace = new Face() };
        private sealed class Face : LocalGlyphFace { }
        public GlyphRecord? Resolve(IReadOnlyList<string> stack, int codePoint)
        {
            LastStack = string.Join(",", stack);
            Interlocked.Increment(ref Calls);
            return Find(codePoint);
        }
    }

    private sealed class RangeResolver(StyleAssetResult result) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token) =>
            new(result);
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token) =>
            new(StyleAssetResult.FromNotFound());
    }

    private static StyleDocumentContext LocalContext(string text) => StyleDocumentContext.Load(
        Encoding.UTF8.GetBytes(StyleJson(text, "")), new StyleBaseLocation("base"));

    private sealed class SectionResolver : IStyleAssetResolver
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Calls = new();
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        {
            var stack = Assert.Single(request.FontStack);
            Calls.Enqueue(stack);
            return new(stack == "A" ? StyleAssetResult.FromFound(Pbf("A", '東', [1, 2, 3, 4]))
                : StyleAssetResult.FromNotFound());
        }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token) =>
            new(StyleAssetResult.FromNotFound());
    }

    private sealed class SectionSink : IRuntimeDiagnosticSink
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<RuntimeDiagnosticEvent> Events = new();
        public void Report(RuntimeDiagnosticEvent @event) => Events.Enqueue(@event);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FormatSameTextDifferentStacksNotifyRetryAndRevisitIndependently()
    {
        var json = LayeredStyle(("remote", "FIRST"), ("fallback", "SECOND"))
            .Replace("\"FIRST\"", """["format","東",{"text-font":["literal",["A"]]}]""")
            .Replace("\"SECOND\"", """["format","東",{"text-font":["literal",["B"]]}]""");
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var local = new LocalResolver();
        var resolver = new SectionResolver();
        var sink = new SectionSink();
        int invalidations = 0;
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            () => Interlocked.Increment(ref invalidations), sink: sink, localGlyphResolver: local);
        using var tile = Prepare(runtime, "");
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0)) };
        var viewport = Viewport(0, new(0, 0));

        async Task CheckFrame(int count)
        {
            for (int i = 0; i < 3; i++)
            {
                planner.PrepareFrame(visible, viewport);
                await WaitLocal(runtime);
            }
            var labels = planner.PrepareFrame(visible, viewport).Candidates
                .ToDictionary(c => c.Layout.LabelIdentity.StyleLayerId, c => c.Layout);
            Assert.Equal(2, labels.Count);
            Assert.All(labels.Values, layout => Assert.Equal("東", layout.Text));
            var remote = Assert.Single(labels["remote"].Glyphs).Glyph;
            var fallback = Assert.Single(labels["fallback"].Glyphs).Glyph;
            Assert.Null(remote.LocalFace);
            Assert.NotNull(fallback.LocalFace);
            Assert.Equal("B", local.LastStack);
            Assert.Equal(count, local.Calls);
            Assert.Equal(1, resolver.Calls.Count(stack => stack == "A"));
            Assert.Equal(count, resolver.Calls.Count(stack => stack == "B"));
            var entry = Assert.Single(runtime.Collector.GetSnapshot(), e => e.Diagnostic.JsonPath == "glyphs");
            Assert.Equal(count, entry.OccurrenceCount);
            Assert.Equal(new RuntimeAssetRequestIdentity(["B"], "26368-26623"), entry.AssetRequest);
        }

        await CheckFrame(1);
        Assert.True(Volatile.Read(ref invalidations) > 0);
        var notification = Assert.Single(sink.Events, e => e.Diagnostic.JsonPath == "glyphs");
        Assert.Equal(new RuntimeAssetRequestIdentity(["B"], "26368-26623"), notification.AssetRequest);
        planner.PrepareFrame([], viewport);
        await CheckFrame(1);
        runtime.InvalidateGlyphDemandForTesting(["B"], '東');
        await CheckFrame(2);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FormatSameCodePointOnlySupplementsTheMissingStack()
    {
        var json = StyleJson("FIELD", "", textMaxWidthJson: "10").Replace("\"FIELD\"",
            """["format","東",{},"\n",{},"東",{"text-font":["case",["has","alt"],["literal",["A"]],["literal",["B"]]]}]""");
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var local = new LocalResolver();
        var resolver = new SectionResolver();
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            () => { }, localGlyphResolver: local);
        using var tile = Prepare(runtime, "");
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0)) };
        var viewport = Viewport(0, new(0, 0));
        for (var i = 0; i < 4; i++)
        {
            planner.PrepareFrame(visible, viewport);
            await WaitLocal(runtime);
        }
        var layout = Assert.Single(planner.PrepareFrame(visible, viewport).Candidates).Layout;
        Assert.Equal("東\n東", layout.Text);
        Assert.Equal(24, layout.Glyphs[1].BaselineY - layout.Glyphs[0].BaselineY, 6);
        Assert.Null(layout.Glyphs[0].Glyph.LocalFace);
        Assert.NotNull(layout.Glyphs[1].Glyph.LocalFace);
        Assert.Equal(new[] { "A", "B" }, resolver.Calls.Order());
        Assert.Equal("B", local.LastStack);
        Assert.Equal(1, local.Calls);
    }

    [Fact]
    public async Task FormatZoomStepSelectsOnlyCurrentFontsAndTransformsSections()
    {
        var json = StyleJson("FIELD", "", "\"text-transform\":\"uppercase\"").Replace("\"FIELD\"",
            """["step",["zoom"],"x",6,["case",["has","alt"],"z",["format","a",{},"b",{"text-font":["literal",["B"]]}]]]""");
        var stacks = new HashSet<string>();
        await using var runtime = CreateRuntimeWithHooks(json, new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (stack, cp) =>
            {
                stacks.Add(stack[0]);
                return new GlyphRecord((uint)cp, default, 8, 12, 8, 12, 0, 10, stack[0] == "B" ? 12u : 24u);
            }
        });
        using var tile = Prepare(runtime, "");
        var planner = new PointLabelCandidatePlanner(runtime);
        PointTextLayout At(double zoom) => Assert.Single(planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0))], Viewport(zoom, new(0, 0))).Candidates).Layout;
        Assert.Equal("X", At(5.99).Text);
        Assert.Equal("A", Assert.Single(stacks));
        var layout = At(6);
        Assert.Equal("AB", layout.Text);
        Assert.Equal(-18, layout.Glyphs[0].BaselineX, 6);
        Assert.Equal(12u, layout.Glyphs[1].Glyph.Advance);
        Assert.Equal("X", At(5).Text);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("東", "missing", 1)]
    [InlineData("東", "empty", 1)]
    [InlineData("東", "supplied", 0)]
    [InlineData("東", "broken", 0)]
    [InlineData("東", "transient", 0)]
    [InlineData("A", "missing", 0)]
    public async Task LocalGlyphOnlyForConfirmedOmission(string text, string source, int expected)
    {
        var cp = text[0];
        var resolver = new LocalResolver();
        StyleAssetResult result = source switch
        {
            "empty" => StyleAssetResult.FromFound(new byte[] { 10, 3, 10, 1, 65 }),
            "supplied" => StyleAssetResult.FromFound(Pbf("A", cp, [1, 2, 3, 4])),
            "broken" => StyleAssetResult.FromFound(new byte[] { 255 }),
            "transient" => StyleAssetResult.FromFailure(new FailureInfo("temporary"), StyleAssetRetryDisposition.Transient),
            _ => StyleAssetResult.FromNotFound()
        };
        await using var runtime = new SymbolPreparationRuntime(LocalContext(text), new RangeResolver(result),
            GlyphBitmapLayout.Create(0, 0), () => { }, localGlyphResolver: resolver);
        using var prepared = Prepare(runtime, text);
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new(prepared.Tile, 0)) };
        var viewport = Viewport(0, new(0, 0));
        for (var i = 0; i < 4; i++)
        {
            planner.PrepareFrame(visible, viewport);
            await WaitLocal(runtime);
        }
        var frame = planner.PrepareFrame(visible, viewport);
        Assert.Equal(expected, resolver.Calls);
        Assert.Equal(expected == 1 || source == "supplied" ? 1 : 0, frame.Candidates.Count);
    }

    [Theory]
    [InlineData(0x2e7f, false)]
    [InlineData(0x2e80, true)]
    [InlineData(0x3001, true)]
    [InlineData(0x3042, true)]
    [InlineData(0x30fc, true)]
    [InlineData(0x3105, true)]
    [InlineData(0x4dc0, false)]
    [InlineData(0x4e00, true)]
    [InlineData(0xac00, true)]
    [InlineData(0xfe10, true)]
    [InlineData(0xffef, true)]
    [InlineData(0xfff0, false)]
    [InlineData(0x1ffff, false)]
    [InlineData(0x20000, true)]
    [InlineData(0x33479, true)]
    [InlineData(0x3347a, false)]
    public void LocalGlyphEligibility(int cp, bool expected) =>
        Assert.Equal(expected, LocalIdeographs.Includes(cp));

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalGlyphSameRangePreservesSuppliedRecordEvenWithoutBitmap(bool bitmap)
    {
        const string text = "一丁";
        var resolver = new LocalResolver();
        var bytes = Pbf("A", '一', bitmap ? [1, 2, 3, 4] : []);
        await using var runtime = new SymbolPreparationRuntime(LocalContext(text),
            new RangeResolver(StyleAssetResult.FromFound(bytes)), GlyphBitmapLayout.Create(0, 0),
            () => { }, localGlyphResolver: resolver);
        using var tile = Prepare(runtime, text);
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        using (runtime.EnterLocalFrame(tile.Labels)) { }
        await WaitLocal(runtime);
        using var frame = runtime.EnterLocalFrame(tile.Labels);
        Assert.True(runtime.TryGetGlyph(tile, ["A"], '一', out var supplied));
        Assert.Null(supplied.LocalFace);
        Assert.Equal(bitmap, !supplied.Bitmap.IsEmpty);
        Assert.True(runtime.TryGetGlyph(tile, ["A"], '丁', out var missing));
        Assert.NotNull(missing.LocalFace);
        Assert.Equal(1, resolver.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphTerminalMissDoesNotPublishOrDrawPartialName()
    {
        const string text = "一丁";
        var resolver = new LocalResolver();
        var found = resolver.Find;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Find = cp =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return cp == '丁' ? null : found(cp);
        };
        await using var runtime = new SymbolPreparationRuntime(LocalContext(text), new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0), () => { }, localGlyphResolver: resolver);
        runtime.ObserveFrameAssetFailures();
        using var prepared = Prepare(runtime, text);
        runtime.EnsureFrameAssetDemands([prepared], 1);
        await WaitLocal(runtime);
        var request = prepared.GetRequest(0);
        VisibleGlyphDemand[] demands = [new(prepared, request, 0)];
        try
        {
            using var pending = runtime.EnterLocalFrame(prepared.Labels);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var same = runtime.EnterLocalFrame(prepared.Labels);
            var before = runtime.GetSelectedFrameAssetReadiness(demands, null, false);
            Assert.False(before.IsResolved);
            Assert.False(before.NotificationSettled);
            Assert.Equal(1, resolver.Calls);
        }
        finally { release.Set(); }
        await WaitLocal(runtime);
        using var complete = runtime.EnterLocalFrame(prepared.Labels);
        var after = runtime.GetSelectedFrameAssetReadiness(demands, null, false);
        Assert.True(after.IsResolved && after.NotificationSettled && after.GlyphFailed);
        Assert.True(runtime.MissingGlyphSettled(request, '丁'));
        Assert.Empty(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new(prepared.Tile, 0))], Viewport(0, new(0, 0))).Candidates);
        Assert.Equal(2, resolver.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphVerticalOnlyReplacementChangesRevisionWithoutChangingHorizontalText()
    {
        const string text = "山（︶谷";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(VerticalLineStyle(text, "line-center", "")),
            new StyleBaseLocation("base"));
        var ranges = new VerticalLinePbfResolver(text, false);
        var local = new LocalResolver();
        await using var runtime = new SymbolPreparationRuntime(context, ranges, GlyphBitmapLayout.Create(0, 0),
            () => { }, localGlyphResolver: local);
        using var tile = Prepare(runtime, text, geometry: new Mosaica.Core.Mvt.MvtLineGeometry(
            [[new(2048, 1024), new(2048, 3072)]]));
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        var revision = runtime.LineLabelPrerequisiteRevision;
        _ = BuildVerticalCandidates(runtime, tile);
        await WaitUntilAsync(() => runtime.LineLabelPrerequisiteRevision > revision && !runtime.HasAssetWorkInFlight);
        var first = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        Assert.Contains(first.Layout.CurvedGlyphs!, g => g.Glyph.CodePoint == '︵');
        Assert.Equal(1, local.Calls);
        local.Find = _ => null;
        runtime.InvalidateGlyphDemandForTesting(["A"], '︶');
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        _ = BuildVerticalCandidates(runtime, tile);
        await WaitLocal(runtime);
        var second = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        Assert.DoesNotContain(second.Layout.CurvedGlyphs!, g => g.Glyph.CodePoint == '︵');
        Assert.Equal(2, local.Calls);
        Assert.All(text, cp => Assert.True(runtime.TryGetGlyph(tile, ["A"], cp, out _)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphInvalidatedDuringResolutionCannotReappear()
    {
        const string text = "東";
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var local = new LocalResolver();
        var find = local.Find;
        local.Find = cp =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return find(cp);
        };
        await using var runtime = new SymbolPreparationRuntime(LocalContext(text), new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0), () => { }, localGlyphResolver: local);
        using var tile = Prepare(runtime, text);
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        try
        {
            using var frame = runtime.EnterLocalFrame(tile.Labels);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runtime.InvalidateGlyphDemandForTesting(["A"], '東');
            runtime.EnsureFrameAssetDemands([tile], 1);
            await WaitUntilAsync(() => runtime.TryGetGlyphFailure(tile.GetRequest(0), out _));
        }
        finally { release.Set(); }
        await WaitLocal(runtime);
        local.Find = _ => null;
        using (runtime.EnterLocalFrame(tile.Labels))
            Assert.False(runtime.TryGetGlyph(tile, ["A"], '東', out _));
        await WaitLocal(runtime);
        using var current = runtime.EnterLocalFrame(tile.Labels);
        Assert.False(runtime.TryGetGlyph(tile, ["A"], '東', out _));
        Assert.True(runtime.MissingGlyphSettled(tile.GetRequest(0), '東'));
        Assert.Equal(2, local.Calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphCacheEvictsLeastRecentlyUsedUnselectedEntry()
    {
        await using var a = CreateRuntime("一");
        await using var b = CreateRuntime("丁");
        await using var c = CreateRuntime("七");
        using var first = Prepare(a, "一");
        using var second = Prepare(b, "丁");
        using var third = Prepare(c, "七");
        await using var manager = new GlyphAssetManager(LocalContext("一丁七"), new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0), () => { }, new LocalSink());
        await manager.LoadRangeAsync(["A"], '一', CancellationToken.None);
        using var signal = new SemaphoreSlim(0);
        var resolver = new LocalResolver();
        var cache = new LocalGlyphCache(manager, resolver, () => signal.Release(), capacity: 2);
        try
        {
            foreach (var tile in new[] { first, second })
            {
                Assert.True(cache.Prepare(tile.Labels).Pending);
                Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            var hot = Assert.Single(cache.Prepare(first.Labels).Records).Value;
            Assert.NotNull(hot);
            Assert.True(cache.Prepare(third.Labels).Pending);
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(hot, Assert.Single(cache.Prepare(first.Labels).Records).Value);
            Assert.True(cache.Prepare(second.Labels).Pending);
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(4, resolver.Calls);
        }
        finally { await cache.Stop(); }
    }

    private sealed class OrderedRanges : IStyleAssetResolver
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<int> Calls = new();
        internal readonly TaskCompletionSource<StyleAssetResult>[] Gates = Enumerable.Range(0, 0x4f)
            .Select(_ => new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        {
            var index = int.Parse(request.Range.Split('-')[0], System.Globalization.CultureInfo.InvariantCulture) / 256;
            Calls.Enqueue(index);
            return new(Gates[index].Task.WaitAsync(token));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token) =>
            new(StyleAssetResult.FromNotFound());
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LocalGlyphExcludedMissStaysResidentAcrossWorkingSetChanges(int capacity)
    {
        // Later document layer wins. X is a Latin miss. Finish X before Y,Z
        // so X would be evicted by U unless selection refreshes its LRU position.
        var json = capacity == 1 ? LayeredStyle(("B", "Ā"), ("A", "A"))
            : LayeredStyle(("B", "\u0300\u0400"), ("A", "A\u0100\u0200"));
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new OrderedRanges();
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0),
            () => { }, options: GlyphAssetManagerOptions.Create(maxReadyEntries: capacity),
            localGlyphResolver: new LocalResolver());
        runtime.ObserveFrameAssetFailures();
        using var tile = Prepare(runtime, "ignored");
        var planner = new PointLabelCandidatePlanner(runtime);
        FrameAssetDemandReadiness PrepareFrame()
        {
            Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
            using var lease = permit!;
            FrameAssetDemandReadiness result = default;
            planner.PrepareFrameWithAssetReadiness([new(tile, new(tile.Tile, 0))], Viewport(0, new(0, 0)),
                null, null, lease, state => { result = state; return null; });
            return result;
        }

        Assert.False(PrepareFrame().IsResolved);
        await WaitUntilAsync(() => resolver.Calls.Count >= capacity);
        resolver.Gates[0].SetResult(StyleAssetResult.FromNotFound());
        var x = tile.Labels.Single(label => label.Text!.ResolvedText.StartsWith('A')).Text!.GlyphRequests
            .Single(r => r.Range == "0-255");
        await WaitUntilAsync(() => runtime.TryGetGlyphFailure(x, out _));
        async Task Ready(int i)
        {
            resolver.Gates[i].SetResult(StyleAssetResult.FromFound(Pbf("A", (uint)i * 256, [1, 2, 3, 4])));
            await WaitUntilAsync(() => runtime.TryGetGlyph(tile, ["A"], i * 256, out _));
        }
        if (capacity == 3)
        {
            await Ready(1);
            await Ready(2);
            Assert.False(PrepareFrame().IsResolved);
            await WaitUntilAsync(() => resolver.Calls.Count >= 5);
            await Ready(3);
            await Ready(4);
        }
        for (int i = 0; i < 6; i++)
        {
            var state = PrepareFrame();
            Assert.True(state.GlyphFailed && state.NotificationSettled && state.IsResolved);
            Assert.True(runtime.TryGetGlyphFailure(x, out var failure) && failure.IsNotFound);
        }
        Assert.False(runtime.HasAssetWorkInFlight);
        Assert.Equal(Enumerable.Range(0, capacity == 1 ? 1 : 5), resolver.Calls.Order());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LocalGlyphEvictedMissLosesOldFailureAndSupplementWhenServerSuppliesIt()
    {
        var ranges = new OrderedRanges();
        var local = new LocalResolver();
        // Both tiles use the same style but only the selected feature's text.
        var style = StyleJson("TOKEN", "").Replace("\"TOKEN\"", "[\"get\",\"name\"]", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(style), new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(context, ranges, GlyphBitmapLayout.Create(0, 0),
            () => { }, options: GlyphAssetManagerOptions.Create(maxReadyEntries: 1), localGlyphResolver: local);
        runtime.ObserveFrameAssetFailures();
        using var tile = Prepare(runtime, "一", new Dictionary<string, Mosaica.Core.Mvt.MvtValue>
            { ["name"] = Mosaica.Core.Mvt.MvtValue.FromString("一") });
        using var other = Prepare(runtime, "Ā", new Dictionary<string, Mosaica.Core.Mvt.MvtValue>
            { ["name"] = Mosaica.Core.Mvt.MvtValue.FromString("Ā") }, tile: new(1, 0, 0));
        var request = tile.GetRequest(0);
        const int target = '一' >> 8;
        ranges.Gates[target].SetResult(StyleAssetResult.FromNotFound());
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        using (runtime.EnterLocalFrame(tile.Labels)) { }
        await WaitLocal(runtime);
        using (runtime.EnterLocalFrame(tile.Labels))
        {
            Assert.True(runtime.TryGetGlyph(tile, ["A"], '一', out var glyph));
            Assert.NotNull(glyph.LocalFace);
        }
        ranges.Gates[1].SetResult(StyleAssetResult.FromFound(Pbf("A", 256, [1, 2, 3, 4])));
        runtime.EnsureFrameAssetDemands([other], 1);
        await WaitLocal(runtime);
        Assert.False(runtime.TryGetGlyphFailure(request, out _));
        ranges.Gates[target] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ranges.Gates[target].SetResult(StyleAssetResult.FromFound(Pbf("A", '一', [1, 2, 3, 4])));
        runtime.EnsureFrameAssetDemands([tile], 1);
        await WaitLocal(runtime);
        using var fresh = runtime.EnterLocalFrame(tile.Labels);
        Assert.True(runtime.TryGetGlyph(tile, ["A"], '一', out var supplied));
        Assert.Null(supplied.LocalFace);
        Assert.False(runtime.TryGetGlyphFailure(request, out _));
        var state = runtime.GetSelectedFrameAssetReadiness([new(tile, request, 0)], null, false);
        Assert.True(state.NotificationSettled && state.GlyphsResolved && !state.GlyphFailed);
        Assert.Equal(1, local.Calls);
    }

    private static async Task WaitLocal(SymbolPreparationRuntime runtime)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (runtime.HasAssetWorkInFlight) await Task.Delay(5, timeout.Token);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LocalGlyphBoundedBatchAndInvalidation(int capacity)
    {
        const string text = "一丁一";
        await using var runtime = CreateRuntime(text);
        using var prepared = Prepare(runtime, text);
        await using var manager = new GlyphAssetManager(LocalContext(text), new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0), () => { }, new LocalSink());
        await manager.LoadRangeAsync(["A"], '一', CancellationToken.None);
        var resolver = new LocalResolver();
        using var signal = new SemaphoreSlim(0);
        var cache = new LocalGlyphCache(manager, resolver, () => signal.Release(), capacity, batchSize: 1);
        for (int i = 0; i < capacity; i++)
        {
            Assert.True(cache.Prepare(prepared.Labels).Pending);
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        var done = cache.Prepare(prepared.Labels);
        Assert.False(done.Pending);
        Assert.Equal(capacity == 1, done.Failed);
        Assert.Equal(capacity, resolver.Calls);
        var old = done.Records.Values.First(g => g is not null)!;
        manager.Invalidate(["A"], '一');
        Assert.Empty(cache.Prepare(prepared.Labels).Records);
        await manager.LoadRangeAsync(["A"], '一', CancellationToken.None);
        Assert.True(cache.Prepare(prepared.Labels).Pending);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(old, cache.Prepare(prepared.Labels).Records.Values);
        await cache.Stop();
        Assert.NotNull(old.LocalFace);
    }
}
