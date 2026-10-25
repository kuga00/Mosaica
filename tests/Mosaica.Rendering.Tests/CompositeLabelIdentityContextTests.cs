using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class CompositeLabelIdentityContextTests
{
    [Fact]
    public void MembershipIsReusedWithinFrameButNotAcrossPreparedReferencesOrFrames()
    {
        using var first = CreatePrepared();
        using var second = CreatePrepared();
        var item = Item(first);
        object membership;
        using (CompositeLabelIdentityContext.Enter([item]))
        {
            using (CompositeLabelIdentityContext.EnterItem(item)) membership = ActiveMembership();
            using (CompositeLabelIdentityContext.EnterItem(item)) Assert.Same(membership, ActiveMembership());
            using (CompositeLabelIdentityContext.EnterItem(Item(second))) Assert.NotSame(membership, ActiveMembership());
        }
        using (CompositeLabelIdentityContext.Enter([item]))
        using (CompositeLabelIdentityContext.EnterItem(item)) Assert.NotSame(membership, ActiveMembership());
        Assert.Null(CompositeLabelIdentityContext.Resolve(first.Labels[0].Identity, item.Placement));
    }

    [Fact]
    public void NestedFrameRestoresOuterActiveIdentityAndMembership()
    {
        using var prepared = CreatePrepared();
        var outer = Item(prepared);
        var inner = Item(prepared);
        using var frame = CompositeLabelIdentityContext.Enter([outer]);
        using var active = CompositeLabelIdentityContext.EnterItem(outer);
        var membership = ActiveMembership();
        using (CompositeLabelIdentityContext.Enter([inner]))
        using (CompositeLabelIdentityContext.EnterItem(inner))
        {
            Assert.NotSame(membership, ActiveMembership());
            Assert.Equal(inner.CompositeSource, Resolve(prepared, inner.Placement));
        }
        Assert.Same(membership, ActiveMembership());
        Assert.Equal(outer.CompositeSource, Resolve(prepared, outer.Placement));
        using (CompositeLabelIdentityContext.EnterItem(outer)) Assert.Same(membership, ActiveMembership());
    }

    [Fact]
    public void ReusedMembershipStillUsesCurrentSourceAndPlacementAndPreservesFallback()
    {
        using var prepared = CreatePrepared();
        using var other = CreatePrepared(firstOrdinal: 100);
        var original = Item(prepared);
        var replacement = Item(prepared);
        var wrapped = Item(prepared, wrap: 1);
        var fallback = Item(other);
        using var frame = CompositeLabelIdentityContext.Enter([original, fallback]);
        object membership;
        using (CompositeLabelIdentityContext.EnterItem(original)) membership = ActiveMembership();
        using (CompositeLabelIdentityContext.EnterItem(replacement))
        {
            Assert.Same(membership, ActiveMembership());
            // The frame fallback contains original, not replacement: Active must win.
            Assert.Equal(replacement.CompositeSource, Resolve(prepared, replacement.Placement));
            Assert.Equal(fallback.CompositeSource, Resolve(other, fallback.Placement));
            Assert.Null(CompositeLabelIdentityContext.Resolve(other.Labels[0].Identity, wrapped.Placement));
            using (CompositeLabelIdentityContext.EnterItem(new(prepared, original.Placement)))
            {
                Assert.Same(membership, ActiveMembership());
                Assert.Equal(replacement.CompositeSource, Resolve(prepared, original.Placement));
            }
            using (CompositeLabelIdentityContext.EnterItem(wrapped))
            {
                Assert.Same(membership, ActiveMembership());
                Assert.Equal(wrapped.CompositeSource, Resolve(prepared, wrapped.Placement));
                Assert.Equal(original.CompositeSource, Resolve(prepared, original.Placement));
            }
            Assert.Equal(replacement.CompositeSource, Resolve(prepared, original.Placement));
        }
        Assert.Equal(original.CompositeSource, Resolve(prepared, original.Placement));
    }

    [Fact]
    public void ItemWithoutFrameDoesNotEstablishIdentityContext()
    {
        using var prepared = CreatePrepared();
        var item = Item(prepared);
        using var active = CompositeLabelIdentityContext.EnterItem(item);
        Assert.Null(CompositeLabelIdentityContext.Resolve(prepared.Labels[0].Identity, item.Placement));
    }

    private static CompositeSourceIdentity? Resolve(PreparedSymbolTileData prepared, TilePlacement placement) =>
        CompositeLabelIdentityContext.Resolve(prepared.Labels[0].Identity, placement)?.Source;

    private static object ActiveMembership()
    {
        var current = typeof(CompositeLabelIdentityContext).GetField("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var state = current.GetType().GetProperty("Value")!.GetValue(current)!;
        var active = state.GetType().GetProperty("Active")!.GetValue(state)!;
        return active.GetType().GetProperty("Prepared")!.GetValue(active)!;
    }

    internal static VisiblePreparedSymbolTile Item(PreparedSymbolTileData prepared, int wrap = 0) =>
        new(prepared, new TilePlacement(prepared.Tile, wrap),
            compositeSource: new CompositeSourceIdentity(Guid.NewGuid(), "src"));

    internal static PreparedSymbolTileData CreatePrepared(int count = 1, int firstOrdinal = 0)
    {
        var style = StyleDocumentContext.Load(
            """{"version":8,"sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[{"id":"label","type":"symbol","source":"src","source-layer":"places"}]}"""u8,
            new StyleBaseLocation("base"));
        var tile = new TileId(0, 0, 0);
        var feature = new DecodedFeature(null, new MvtPointGeometry([new TileLocalPoint(0, 0)]), new Dictionary<string, MvtValue>());
        var labels = Enumerable.Range(firstOrdinal, count).Select(ordinal => new PreparedLabelData(
            new PreparedLabelIdentity("src", tile, new TileContentRevision(1), 1, "label", 0, "places", ordinal, 0),
            style.Style.Layers[0], feature, new TileLocalPoint(0, 0), 4096, null, PreparedIconValue.None)).ToArray();
        return new PreparedSymbolTileData("src", tile, new TileContentRevision(1), 1, labels, []);
    }
}
