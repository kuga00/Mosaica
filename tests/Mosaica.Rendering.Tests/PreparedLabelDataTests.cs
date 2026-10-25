using System.Collections.ObjectModel;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class PreparedLabelDataTests
{
    [Fact]
    public void GlyphRequestHashPreservesSnapshotAndOrdinalEqualityForCollectionLookups()
    {
        var fonts = new List<string> { "Font A", "Font B" };
        var request = new PreparedGlyphRequest(fonts, "0-255", 65);
        var hash = request.GetHashCode();
        var equal = new PreparedGlyphRequest(["Font A", "Font B"], "0-255", 66);
        var dictionary = new Dictionary<PreparedGlyphRequest, int> { [request] = 42 };
        var set = new HashSet<PreparedGlyphRequest> { request };
        fonts[0] = "changed";
        fonts.Reverse();
        Assert.Equal(request, equal);
        Assert.Equal(hash, equal.GetHashCode());
        Assert.Equal(42, dictionary[equal]);
        Assert.False(set.Add(equal));
        Assert.Single(set);
        for (var index = 0; index < 20; index++) Assert.Equal(hash, request.GetHashCode());

        Assert.NotEqual(request, new PreparedGlyphRequest(["Font B", "Font A"], "0-255", 65));
        Assert.NotEqual(request, new PreparedGlyphRequest(["font A", "Font B"], "0-255", 65));
        Assert.NotEqual(request, new PreparedGlyphRequest(["Font A", "Font B"], "256-511", 256));
        var upperRange = new PreparedGlyphRequest(["Font A"], "Range", 65);
        Assert.NotEqual(upperRange, new PreparedGlyphRequest(["Font A"], "range", 65));
        // Different requests may collide; no fixed numeric hash or cross-process value is promised.
    }

    [Fact]
    public void PreparedIdentity_IsOrdinalValueAndCanonicalTileOnly()
    {
        var tile = new TileId(3, 2, 1);
        var left = new PreparedLabelIdentity("src", tile, new TileContentRevision(4), 9, "labels", 7, "roads", 2, 3);
        var right = new PreparedLabelIdentity("src", tile, new TileContentRevision(4), 9, "labels", 7, "roads", 2, 3);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        Assert.DoesNotContain(typeof(PreparedLabelIdentity).GetProperties(),
            property => property.Name is "TilePlacement" or "Wrap" or "WorldXY" or "ScreenPoint");
    }

    [Fact]
    public void PreparedTextAndGlyphRequests_DefensivelySnapshotInputs()
    {
        var fonts = new List<string> { "A", "B" };
        var points = new List<int> { 65, 66 };
        var request = new PreparedGlyphRequest(fonts, "0-255", 65);
        var requests = new List<PreparedGlyphRequest> { request };
        var text = new PreparedTextData("AB", points, fonts, requests);

        fonts[0] = "mutated";
        points[0] = 0;
        requests.Clear();

        Assert.Equal(new[] { "A", "B" }, text.FontStack);
        Assert.Equal(new[] { 65, 66 }, text.CodePoints);
        Assert.Single(text.GlyphRequests);
        Assert.Equal("A", text.GlyphRequests[0].FontStack[0]);
        Assert.IsType<ReadOnlyCollection<string>>(text.FontStack);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)text.FontStack)[0] = "x");
    }

    [Fact]
    public void PreparedTileData_RequestIdentityMapResolvesAliasesAndRejectsForeignOrStaleIndexes()
    {
        var canonical = new PreparedGlyphRequest(new[] { "A", "B" }, "0-255", 65);
        var alias = new PreparedGlyphRequest(new[] { "A", "B" }, "0-255", 66);
        var foreign = new PreparedGlyphRequest(new[] { "A", "B" }, "256-511", 256);
        using var tile = new PreparedSymbolTileData(
            "src", new TileId(0, 0, 0), new TileContentRevision(1), 1,
            Array.Empty<PreparedLabelData>(), new[] { canonical });
        var indexField = typeof(PreparedSymbolTileData).GetField(
            "_requestIndices", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(indexField);
        Assert.Equal(typeof(Dictionary<,>), indexField!.FieldType.GetGenericTypeDefinition());

        Assert.True(tile.TryCaptureRequestState(alias, out var aliasIndex, out var state));
        Assert.Equal(0, aliasIndex);
        Assert.Equal(PreparedRequestRetryState.None, state);
        Assert.True(tile.TryCaptureRequest(alias, out var boolIndex, out var retryRequired));
        Assert.Equal(0, boolIndex);
        Assert.False(retryRequired);
        Assert.True(tile.TryCaptureRequestStateAtIndex(alias, 0, out state));
        Assert.Equal(PreparedRequestRetryState.None, state);
        Assert.False(tile.TryCaptureRequestStateAtIndex(foreign, 0, out state));
        Assert.Equal(PreparedRequestRetryState.None, state);
        Assert.False(tile.TryCaptureRequestStateAtIndex(alias, 1, out state));
        Assert.Equal(PreparedRequestRetryState.None, state);

        Assert.False(tile.TryCaptureRequestState(foreign, out var foreignIndex, out var foreignState));
        Assert.Equal(-1, foreignIndex);
        Assert.Equal(PreparedRequestRetryState.None, foreignState);
        Assert.False(tile.TrySetRetryRequired(-1));
        Assert.False(tile.TrySetRetryRequired(1));
        Assert.False(tile.IsRetryRequired(-1));
        Assert.False(tile.IsRetryRequired(1));

        Assert.True(tile.TrySetRetryRequired(0));
        Assert.True(tile.TryCaptureRequestState(alias, out _, out state));
        Assert.Equal(PreparedRequestRetryState.RetryAvailable, state);
        Assert.True(tile.TryAcquireRetryPermit(0, out var permit));
        Assert.NotNull(permit);
        Assert.True(tile.TryCaptureRequestState(alias, out _, out state));
        Assert.Equal(PreparedRequestRetryState.RetryInFlight, state);
        Assert.True(tile.TryCaptureRequest(alias, out _, out retryRequired));
        Assert.True(retryRequired);
        permit!.Release();
    }

    [Fact]
    public void PreparedIconValue_IsClosedAndKeepsCameraDeferred()
    {
        var none = PreparedIconValue.None;
        var empty = PreparedIconValue.Resolved(string.Empty);
        var resolved = PreparedIconValue.Resolved("marker");
        var deferred = PreparedIconValue.DeferredCamera;

        Assert.Same(none, empty);
        Assert.True(none.IsNone);
        Assert.True(resolved.IsResolved);
        Assert.Equal("marker", resolved.Image);
        Assert.True(deferred.IsDeferredCamera);
        Assert.Null(deferred.Image);

        var derived = typeof(PreparedIconValue).Assembly.GetTypes()
            .Where(type => type.BaseType == typeof(PreparedIconValue))
            .ToArray();
        Assert.Equal(3, derived.Length);
        Assert.All(derived, type => Assert.False(type.IsPublic));
    }

    [Fact]
    public void PreparedTileData_DisposeIsIdempotentAndLedgerIsBoundedScalar()
    {
        var feature = Feature("name", "A");
        var layer = TestStyle().Style.Layers[0];
        var request = new PreparedGlyphRequest(new[] { "A" }, "0-255", 65);
        var identity = new PreparedLabelIdentity("src", new TileId(0, 0, 0), new TileContentRevision(1),
            TestStyle().Style.Revision, layer.Id, DocumentIndex(layer), layer.SourceLayer, 0, 0);
        var label = new PreparedLabelData(
            identity,
            layer,
            feature,
            new TileLocalPoint(10, 20),
            4096,
            new PreparedTextData("A", new[] { 65 }, new[] { "A" }, new[] { request }),
            PreparedIconValue.None);
        var tile = new PreparedSymbolTileData("src", new TileId(0, 0, 0), new TileContentRevision(1),
            DocumentIndex(layer), new[] { label }, new[] { request });

        Assert.True(tile.TryRecordGlyphEpoch(identity, request, 1));
        Assert.False(tile.TryRecordGlyphEpoch(identity, request, 1));
        Assert.Equal(1, tile.GlyphLedgerCount);
        var ledgerField = typeof(PreparedSymbolTileData).GetField("_glyphLedger", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var ledgerType = ledgerField.FieldType;
        Assert.Equal(typeof(Dictionary<,>), ledgerType.GetGenericTypeDefinition());
        Assert.Equal(typeof(ulong), ledgerType.GetGenericArguments()[1]);
        tile.Dispose();
        tile.Dispose();
        Assert.True(tile.IsDisposed);
        Assert.Equal(0, tile.GlyphLedgerCount);
    }

    [Fact]
    public void RetryPermit_AcksKeepsAndRetiresEveryEnsureResult()
    {
        var outcomes = new[]
        {
            (GlyphEnsureResult.Accepted, false),
            (GlyphEnsureResult.AlreadyTracked, false),
            (GlyphEnsureResult.SuppressedQueuedInternally, false),
            (GlyphEnsureResult.SuppressedRetryRequired, true),
            (GlyphEnsureResult.EpochExhausted, false),
            (GlyphEnsureResult.Disposed, false),
        };

        foreach (var (result, expectedRetry) in outcomes)
        {
            var request = new PreparedGlyphRequest(new[] { "A" }, "0-255", 65);
            using var tile = new PreparedSymbolTileData(
                "src", new TileId(0, 0, 0), new TileContentRevision(1), 1,
                Array.Empty<PreparedLabelData>(), new[] { request });
            Assert.True(tile.TrySetRetryRequired(0));
            Assert.True(tile.TryAcquireRetryPermit(new HashSet<int>(), out var permit));
            permit!.Complete(result);
            Assert.Equal(expectedRetry, tile.IsRetryRequired(0));
        }
    }

    [Fact]
    public void RetryPermit_LinearizesDisposeBeforeOrAfterEnsureWithoutStaleCandidate()
    {
        var request = new PreparedGlyphRequest(new[] { "A" }, "0-255", 65);
        using var disposeFirst = RetryTile(request);
        Assert.True(disposeFirst.TrySetRetryRequired(0));
        disposeFirst.Dispose();
        Assert.False(disposeFirst.TryAcquireRetryPermit(new HashSet<int>(), out _));

        using var permitFirst = RetryTile(request);
        Assert.True(permitFirst.TrySetRetryRequired(0));
        Assert.True(permitFirst.TryAcquireRetryPermit(new HashSet<int>(), out var permit));
        permitFirst.Dispose();
        permit!.Complete(GlyphEnsureResult.Accepted);
        permit.Complete(GlyphEnsureResult.SuppressedRetryRequired);
        Assert.False(permitFirst.IsRetryRequired(0));

        using var controlFirst = RetryTile(request);
        Assert.True(controlFirst.TrySetRetryRequired(0));
        Assert.True(controlFirst.TryAcquireRetryPermit(new HashSet<int>(), out var controlPermit));
        controlFirst.RetireRetries();
        controlPermit!.Complete(GlyphEnsureResult.SuppressedRetryRequired);
        Assert.False(controlFirst.IsRetryRequired(0));
    }

    [Fact]
    public void RetryPermit_RoundRobinsWithoutHeadStarvation()
    {
        var requests = new[]
        {
            new PreparedGlyphRequest(new[] { "A" }, "0-255", 65),
            new PreparedGlyphRequest(new[] { "A" }, "256-511", 256),
            new PreparedGlyphRequest(new[] { "A" }, "512-767", 512),
        };
        using var tile = new PreparedSymbolTileData(
            "src", new TileId(0, 0, 0), new TileContentRevision(1), 1,
            Array.Empty<PreparedLabelData>(), requests);
        for (var index = 0; index < requests.Length; index++)
        {
            Assert.True(tile.TrySetRetryRequired(index));
        }

        var selected = new List<int>();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.True(tile.TryAcquireRetryPermit(new HashSet<int>(), out var permit));
            selected.Add(permit!.Index);
            permit.Complete(GlyphEnsureResult.SuppressedRetryRequired);
        }

        Assert.Equal(new[] { 0, 1, 2, 0 }, selected);
    }

    private static PreparedSymbolTileData RetryTile(PreparedGlyphRequest request) =>
        new(
            "src", new TileId(0, 0, 0), new TileContentRevision(1), 1,
            Array.Empty<PreparedLabelData>(), new[] { request });

    private static StyleDocumentContext TestStyle() => StyleDocumentContext.Load(
        "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}}]}"u8,
        new Mosaica.Style.StyleBaseLocation("base"));

    private static DecodedFeature Feature(string key, string value) => new(
        null,
        new MvtPointGeometry(new[] { new TileLocalPoint(0, 0) }),
        new Dictionary<string, MvtValue> { [key] = MvtValue.FromString(value) });

    private static int DocumentIndex(CompiledLayer layer) =>
        (int)typeof(CompiledLayer).GetProperty("DocumentLayerIndex", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(layer)!;
}
