using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.UI.Wpf.RuntimeHarness;

internal static class SyntheticMapContent
{
    internal static MapContent Create()
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes("{\"version\":8,\"sources\":{\"synthetic\":{\"type\":\"vector\",\"tiles\":[\"synthetic://{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"synthetic-fill\",\"type\":\"fill\",\"source\":\"synthetic\",\"source-layer\":\"synthetic\",\"paint\":{\"fill-color\":\"#486C5A\"}}]}"),
            new StyleBaseLocation("wpf-architecture-proof"));
        var declaration = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared([new AttributionEntry(
                "synthetic",
                "Synthetic architecture-proof data",
                [new AttributionLink(
                    AttributionLinkKind.Origin,
                    "Synthetic architecture-proof data",
                    new Uri("https://example.invalid/synthetic"))]) ]));
        var source = MapSourceBinding.CreateCaller(
            new SyntheticTileSource(),
            context.Style,
            "synthetic",
            "wpf-architecture-proof",
            AttributionResourceOriginKind.Generated,
            [declaration]);
        return new MapContent(
            [source],
            MapStyleBinding.Create(context.Style, [declaration]),
            new StyleRuntimeBinding(context, new NoAssetResolver()),
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private sealed class SyntheticTileSource : IMvtTileSource
    {
        private static readonly byte[] Payload = BuildMinimalPolygonTile();

        public MvtTileSourceDescriptor Descriptor { get; } = new(
            "synthetic",
            new TilePyramidSpec(0, 14, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, Payload));
        }

        // A deterministic, tiny protobuf MVT payload.  Keeping this helper in
        // the runtime harness (rather than the production WPF assembly) makes
        // the smoke test exercise the normal MVT decoder and shared renderer.
        private static byte[] BuildMinimalPolygonTile()
        {
            var geometry = new List<byte>();
            WriteVarint(geometry, 9); // MoveTo, one point
            WriteVarint(geometry, ZigZag(100));
            WriteVarint(geometry, ZigZag(100));
            WriteVarint(geometry, 19); // LineTo, three points
            WriteVarint(geometry, ZigZag(3896));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, ZigZag(3896));
            WriteVarint(geometry, ZigZag(-3896));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, 15); // ClosePath

            var feature = new List<byte>();
            WriteVarint(feature, 8, 1); // id
            WriteVarint(feature, 24, 3); // polygon geometry type
            WriteBytes(feature, 34, geometry);

            var layer = new List<byte>();
            WriteVarint(layer, 8, 2); // version
            WriteString(layer, 18, "synthetic");
            WriteBytes(layer, 26, feature);
            WriteVarint(layer, 120, 4096); // extent

            var tile = new List<byte>();
            WriteBytes(tile, 26, layer); // Tile.layers
            return tile.ToArray();
        }

        private static ulong ZigZag(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));

        private static void WriteString(List<byte> output, uint tag, string value) =>
            WriteBytes(output, tag, Encoding.UTF8.GetBytes(value));

        private static void WriteBytes(List<byte> output, uint tag, IReadOnlyCollection<byte> value)
        {
            WriteVarint(output, tag, (ulong)value.Count);
            output.AddRange(value);
        }

        private static void WriteVarint(List<byte> output, uint tag, ulong value)
        {
            WriteVarint(output, (ulong)tag);
            WriteVarint(output, value);
        }

        private static void WriteVarint(List<byte> output, ulong value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)(value | 0x80));
                value >>= 7;
            }
            output.Add((byte)value);
        }
    }

    private sealed class NoAssetResolver : IStyleAssetResolver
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
}
