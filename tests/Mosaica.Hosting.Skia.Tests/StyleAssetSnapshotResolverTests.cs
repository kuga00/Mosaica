using System.Text;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class StyleAssetSnapshotResolverTests
{
    private static StyleDocumentContext Context(string reference = "glyph/{fontstack}/{range}", string basePath = "base") =>
        StyleDocumentContext.Load(Encoding.UTF8.GetBytes("{\"version\":8,\"glyphs\":\"" + reference
            + "\",\"sprite\":\"" + reference + "\",\"sources\":{},\"layers\":[]}"), new StyleBaseLocation(basePath));
    private static GlyphAssetBindingRequest Glyph(string range = "0-255", string[]? fonts = null) =>
        Context().CreateGlyphAssetBindingRequest(fonts ?? ["Test"], range);
    private static byte[] Bytes(StyleAssetResult result) => Assert.IsType<StyleAssetResult.Found>(result).Bytes.ToArray();

    [Fact]
    public async Task KeysKeepEveryBindingFieldAndAssetKindSeparate()
    {
        var resolver = new Fake();
        var cache = new StyleAssetSnapshotResolver(resolver);
        var requests = new[] { Glyph(), Glyph("256-511"), Glyph(fonts: ["Test", "Other"]),
            Glyph(fonts: ["Other", "Test"]), Glyph(fonts: ["ab", "c"]), Glyph(fonts: ["a", "bc"]),
            Context("other").CreateGlyphAssetBindingRequest(["Test"], "0-255"),
            Context(basePath: "other").CreateGlyphAssetBindingRequest(["Test"], "0-255") };
        foreach (var request in requests) await cache.ResolveAsync(request, default);
        foreach (var request in requests) await cache.ResolveAsync(request, default);
        foreach (var kind in new[] { SpriteArtifactKind.Json, SpriteArtifactKind.Png })
            foreach (var ratio in new[] { SpritePixelRatio.OneX, SpritePixelRatio.TwoX })
            {
                var request = Context().CreateSpriteAssetBindingRequest(kind, ratio);
                await cache.ResolveAsync(request, default); await cache.ResolveAsync(request, default);
            }
        Assert.Equal(12, resolver.Calls);
        Assert.Equal(12, cache.RetainedForTesting.Count);
    }

    [Fact]
    public async Task CopiesOnlyFoundSliceAndDoesNotExposeResidentBacking()
    {
        byte[] backing = [9, 1, 2, 9];
        var resolver = new Fake { Fetch = _ => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(backing.AsMemory(1, 2))) };
        var cache = new StyleAssetSnapshotResolver(resolver);
        var first = Assert.IsType<StyleAssetResult.Found>(await cache.ResolveAsync(Glyph(), default));
        backing[1] = 7;
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(first.Bytes, out var exposed));
        exposed.Array![exposed.Offset] = 8;
        Assert.Equal(new byte[] { 1, 2 }, Bytes(await cache.ResolveAsync(Glyph(), default)));
        Assert.Equal((1, 2L), cache.RetainedForTesting);
        Assert.Equal(1, resolver.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentMissesReturnFirstResidentWithoutOverwrite(bool reverse)
    {
        var completions = new[] { new TaskCompletionSource<StyleAssetResult>(), new TaskCompletionSource<StyleAssetResult>() };
        var resolver = new Fake { Fetch = _ => new ValueTask<StyleAssetResult>(completions[0].Task) };
        var cache = new StyleAssetSnapshotResolver(resolver);
        var first = cache.ResolveAsync(Glyph(), default).AsTask();
        resolver.Fetch = _ => new ValueTask<StyleAssetResult>(completions[1].Task);
        var second = cache.ResolveAsync(Glyph(), default).AsTask();
        var winner = reverse ? 1 : 0;
        completions[winner].SetResult(StyleAssetResult.FromFound(new byte[] { (byte)(winner + 1) }));
        Assert.Equal(new byte[] { (byte)(winner + 1) }, Bytes(await (reverse ? second : first)));
        completions[1-winner].SetResult(StyleAssetResult.FromFound(new byte[] { (byte)(2-winner) }));
        Assert.Equal(Bytes(await first), Bytes(await second));
        Assert.Equal(Bytes(await first), Bytes(await cache.ResolveAsync(Glyph(), default)));
        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task RetireRejectsLateStoreAndFutureCallsBypassWithoutOwningInner()
    {
        var completion = new TaskCompletionSource<StyleAssetResult>();
        var resolver = new Fake { Fetch = _ => new ValueTask<StyleAssetResult>(completion.Task) };
        var cache = new StyleAssetSnapshotResolver(resolver);
        var pending = cache.ResolveAsync(Glyph(), default).AsTask();
        cache.Retire();
        completion.SetResult(StyleAssetResult.FromFound(new byte[] { 1 }));
        Assert.Equal(new byte[] { 1 }, Bytes(await pending));
        await cache.ResolveAsync(Glyph(), default);
        Assert.Equal(2, resolver.Calls);
        Assert.Equal((0, 0L), cache.RetainedForTesting);
        Assert.False(resolver.Disposed);
    }

    [Theory]
    [InlineData("notfound")]
    [InlineData("throw")]
    [InlineData("cancel")]
    [InlineData("failure")]
    public async Task UnsuccessfulOrCanceledCallsAreNotResident(string mode)
    {
        using var cancel = new CancellationTokenSource();
        var resolver = new Fake { Fetch = _ =>
        {
            if (mode == "throw") throw new InvalidOperationException();
            if (mode == "cancel") { cancel.Cancel(); return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(new byte[] { 1 })); }
            if (mode == "failure") return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFailure(new FailureInfo("retry"), StyleAssetRetryDisposition.Transient));
            return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        } };
        var cache = new StyleAssetSnapshotResolver(resolver);
        if (mode == "throw") await Assert.ThrowsAsync<InvalidOperationException>(() => cache.ResolveAsync(Glyph(), cancel.Token).AsTask());
        else if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ResolveAsync(Glyph(), cancel.Token).AsTask());
        else if (mode == "failure") Assert.IsType<StyleAssetResult.Failure>(await cache.ResolveAsync(Glyph(), default));
        else Assert.IsType<StyleAssetResult.NotFound>(await cache.ResolveAsync(Glyph(), default));
        Assert.Equal((0, 0L), cache.RetainedForTesting);
        resolver.Fetch = _ => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(new byte[] { 2 }));
        Assert.Equal(new byte[] { 2 }, Bytes(await cache.ResolveAsync(Glyph(), default)));
        Assert.Equal(2, resolver.Calls);
        using var alreadyCanceled = new CancellationTokenSource(); alreadyCanceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ResolveAsync(Glyph(), alreadyCanceled.Token).AsTask());
        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task CountAndByteLimitsEvictLeastRecentAndOversizeBypasses()
    {
        var resolver = new Fake();
        var cache = new StyleAssetSnapshotResolver(resolver, 2, 2);
        await cache.ResolveAsync(Glyph("a"), default); await cache.ResolveAsync(Glyph("b"), default);
        await cache.ResolveAsync(Glyph("a"), default); await cache.ResolveAsync(Glyph("c"), default);
        Assert.Equal(3, resolver.Calls);
        await cache.ResolveAsync(Glyph("b"), default);
        Assert.Equal(4, resolver.Calls);
        Assert.Equal((2, 2L), cache.RetainedForTesting);
        resolver.Fetch = _ => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(new byte[] { 1, 2, 3 }));
        await cache.ResolveAsync(Glyph("large"), default); await cache.ResolveAsync(Glyph("large"), default);
        Assert.Equal(6, resolver.Calls); Assert.Equal((2, 2L), cache.RetainedForTesting);
        var byteLimited = new StyleAssetSnapshotResolver(resolver, 10, 4);
        await byteLimited.ResolveAsync(Glyph("a"), default); await byteLimited.ResolveAsync(Glyph("b"), default);
        Assert.Equal((1, 3L), byteLimited.RetainedForTesting);
    }

    private sealed class Fake : IStyleAssetResolver, IDisposable
    {
        internal int Calls;
        internal bool Disposed;
        internal Func<CancellationToken, ValueTask<StyleAssetResult>> Fetch = _ => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(new byte[] { 1 }));
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token) { Interlocked.Increment(ref Calls); return Fetch(token); }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token) { Interlocked.Increment(ref Calls); return Fetch(token); }
        public void Dispose() => Disposed = true;
    }
}
