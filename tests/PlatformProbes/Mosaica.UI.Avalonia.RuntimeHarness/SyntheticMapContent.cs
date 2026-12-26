using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.RuntimeHarness;

internal static class SyntheticMapContent
{
    internal static StyleDocumentContext CreateContext() => StyleDocumentContext.Load(
        Encoding.UTF8.GetBytes(
            "{\"version\":8,\"sources\":{\"synthetic\":{\"type\":\"vector\",\"tiles\":[\"synthetic://{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"synthetic-fill\",\"type\":\"fill\",\"source\":\"synthetic\",\"source-layer\":\"synthetic\",\"paint\":{\"fill-color\":\"#486C5A\",\"fill-opacity\":0.9}}]}"),
        new StyleBaseLocation("desktop-runtime-probe"));

    internal static SyntheticTileSource CreateSource() => new();

    internal static IStyleAssetResolver CreateResolver() => new NoAssetResolver();

    internal static AttributionDeclarationInput CreateAttribution() =>
        new(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared([
                new AttributionEntry(
                    "synthetic",
                    "Synthetic desktop runtime evidence",
                    [new AttributionLink(
                        AttributionLinkKind.License,
                        "Synthetic license",
                        new Uri("https://example.invalid/synthetic-license"))]),
            ]));

    internal sealed class SyntheticTileSource : IMvtTileSource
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

        private static byte[] BuildMinimalPolygonTile()
        {
            var geometry = new List<byte>();
            WriteVarint(geometry, 9);
            WriteVarint(geometry, ZigZag(100));
            WriteVarint(geometry, ZigZag(100));
            WriteVarint(geometry, (3u << 3) | 2u); // LineTo, three points.
            WriteVarint(geometry, ZigZag(3896));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, ZigZag(3896));
            WriteVarint(geometry, ZigZag(-3896));
            WriteVarint(geometry, ZigZag(0));
            WriteVarint(geometry, 15);

            var feature = new List<byte>();
            WriteVarint(feature, 8, 1);
            WriteVarint(feature, 24, 3);
            WriteBytes(feature, 34, geometry);

            var layer = new List<byte>();
            WriteVarint(layer, 120, 2); // Version, field 15.
            WriteString(layer, 10, "synthetic"); // Name, field 1.
            WriteBytes(layer, 18, feature); // Feature, field 2.
            WriteVarint(layer, 40, 4096); // Extent, field 5.

            var tile = new List<byte>();
            WriteBytes(tile, 26, layer);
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
