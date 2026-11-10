using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class PreparedLineMergeTests
{
    public static IEnumerable<object[]> Cases =>
        new[] { "append", "prepend", "reverse-end", "reverse-start", "different", "ordinal",
            "empty", "bridge", "loop", "parts", "point", "polygon", "zoom-point", "zoom-line", "transform" }
        .SelectMany(name => new[] { new object[] { name, false }, new object[] { name, true } });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PreparedLinesFollowDirectedMergeRules(string name, bool diagnostics)
    {
        // A=(10,10), B=(20,10), C=(30,10), D=(40,10).
        // Expected sequences and owners below are written from the approved rules.
        var paths = new[] { new[] { 10, 20 }, new[] { 20, 30 } };
        var owners = new[] { 0 };
        var expected = new[] { new[] { 10, 20, 30 } };
        var placement = "\"line\"";
        var texts = new[] { "road", "road", "road" };
        var transform = "none";
        var zoom = 11;
        switch (name)
        {
            case "prepend": paths = [[20, 30], [10, 20]]; break;
            case "reverse-end": paths = [[10, 20], [30, 20]]; owners = [0, 1]; expected = paths; break;
            case "reverse-start": paths = [[10, 20], [10, 30]]; owners = [0, 1]; expected = paths; break;
            case "different": texts[1] = "other"; owners = [0, 1]; expected = paths; break;
            case "ordinal": texts[1] = "ROAD"; owners = [0, 1]; expected = paths; break;
            case "empty": texts = ["", "", ""]; owners = [0, 1]; expected = paths; break;
            case "bridge": paths = [[30, 40], [10, 20], [20, 30]]; owners = [1]; expected = [[10, 20, 30, 40]]; break;
            case "loop": paths = [[10, 20], [20, 10]]; expected = [[10, 20, 10]]; break;
            case "parts": paths = [[10, 20], [20, 30], [60, 80]]; owners = [0, 2]; expected = [[10, 20, 30], [60, 80]]; break;
            case "point": placement = "\"point\""; owners = [0, 1]; expected = paths; break;
            case "polygon": owners = [0, 1]; expected = paths; break;
            case "zoom-point":
                zoom = 10; placement = "{\"stops\":[[0,\"point\"],[11,\"line\"]]}";
                owners = [0, 1]; expected = paths; break;
            case "zoom-line": placement = "{\"stops\":[[0,\"point\"],[11,\"line\"]]}"; break;
            case "transform": texts[1] = "ROAD"; transform = "uppercase"; break;
        }
        var features = paths.Select((path, i) =>
        {
            MvtGeometry geometry = new MvtLineGeometry(new[] { Points(path) });
            if (name == "parts" && i < 2)
                geometry = new MvtLineGeometry(new[] { Points(path), Points(i == 0 ? [50, 60] : [60, 70]) });
            if (name == "polygon")
                geometry = new MvtPolygonGeometry(new[] { new MvtPolygon(
                    new[] { new TileLocalPoint(path[0], 10), new TileLocalPoint(path[1], 10), new TileLocalPoint(20, 20) },
                    Array.Empty<IReadOnlyList<TileLocalPoint>>()) });
            return new DecodedFeature((ulong)i, geometry, new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString(texts[i]),
                ["icon"] = MvtValue.FromString($"icon-{i}"),
                ["owner"] = MvtValue.FromString($"owner-{i}"),
            });
        }).ToArray();
        var original = features.Select(f => GeometryParts(f.Geometry).Select(p => p.ToArray()).ToArray()).ToArray();
        var json = """
            {"version":8,"glyphs":"glyphs","sprite":"sprite","sources":{"src":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"road","type":"symbol","source":"src","source-layer":"roads","layout":{
            "symbol-placement":PLACEMENT,"text-field":"{name}","text-font":["A"],"text-transform":"TRANSFORM","icon-image":"{icon}"}}]}
            """.Replace("PLACEMENT", placement, StringComparison.Ordinal).Replace("TRANSFORM", transform, StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        if (placement != "\"point\"")
        {
            // The line placements warn about the horizontal fallback without changing merge behavior.
            var diagnostic = Assert.Single(context.Style.Diagnostics);
            Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
            Assert.Equal("Vertical line text is drawn horizontally.", diagnostic.Message);
        }
        else
        {
            Assert.Empty(context.Style.Diagnostics);
        }
        var sink = new Sink();
        var collector = new LabelPathDiagnosticCollector();
        LabelPathDiagnosticRegistrationToken? registration = null;
        // Binding a collector selects the actual diagnostics-on preparation path.
        if (diagnostics)
        {
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var attached));
            registration = attached;
        }
        try
        {
            await using var runtime = new SymbolPreparationRuntime(context, new Resolver(), GlyphBitmapLayout.Create(0, 0),
                static () => { }, diagnostics ? sink : null);
            using var prepared = runtime.PrepareTile("src", new TileId(zoom, 0, 0),
                new DecodedVectorTile(new[] { new DecodedLayer("roads", 2, 4096, features) }), new TileContentRevision(1));
            Assert.Equal(owners.Length, prepared.Labels.Count);
            for (var i = 0; i < owners.Length; i++)
            {
                var label = prepared.Labels[i];
                var owner = owners[i];
                Assert.Equal(owner, label.Identity.FeatureStableOrdinal);
                Assert.Same(features[owner], label.Feature);
                Assert.Equal($"icon-{owner}", label.Icon.Image);
                Assert.Equal(name == "transform" ? "ROAD" : texts[owner], label.Text?.ResolvedText ?? "");
                if (name == "polygon")
                {
                    Assert.True(label.Geometry.IsPolygon);
                    Assert.Equal(original[owner][0].Append(original[owner][0][0]), label.Geometry.LineParts[0]);
                }
                else
                {
                    Assert.Equal(Points(expected[i]), label.Geometry.LineParts[0]);
                    Assert.Equal(name == "parts" && owner == 0 ? 2 : 1, label.Geometry.LineParts.Count);
                    if (name == "parts" && owner == 0)
                        Assert.Equal(Points([50, 60]), label.Geometry.LineParts[1]);
                }
            }
            for (var i = 0; i < features.Length; i++)
            {
                var parts = GeometryParts(features[i].Geometry);
                Assert.Equal(original[i].Length, parts.Count);
                for (var j = 0; j < parts.Count; j++) Assert.Equal(original[i][j], parts[j]);
            }
            if (diagnostics) Assert.NotEmpty(collector.GetSnapshot());
        }
        finally
        {
            if (registration is { } attached) Assert.True(LabelPathDiagnosticRegistry.Detach(attached));
            collector.Retire();
        }
    }

    private static IReadOnlyList<TileLocalPoint> Points(int[] xs) => xs.Select(x => new TileLocalPoint(x, 10)).ToArray();
    private static IReadOnlyList<IReadOnlyList<TileLocalPoint>> GeometryParts(MvtGeometry geometry) =>
        geometry is MvtLineGeometry line ? line.Lines : new[] { ((MvtPolygonGeometry)geometry).Polygons[0].Exterior };

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
