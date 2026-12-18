using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class PrepareTileOwnershipTests
{
    [Fact]
    public void PrepareTile_LaterBatchFailureDisposesEarlierBatchPaths()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads"}]}
            """);
        var valid = new DecodedFeature(
            null,
            new MvtLineGeometry([
                [new TileLocalPoint(0, 0), new TileLocalPoint(10, 10)],
            ]),
            new Dictionary<string, MvtValue>());
        var invalid = new DecodedFeature(
            null,
            new MvtLineGeometry([
                [new TileLocalPoint(double.MaxValue, 0), new TileLocalPoint(10, 10)],
            ]),
            new Dictionary<string, MvtValue>());
        var decoded = new DecodedVectorTile([
            new DecodedLayer("roads", 2, 512, [valid]),
            new DecodedLayer("roads", 2, 512, [invalid]),
        ]);

        var createdPaths = new List<SKPath>();
        SkiaPathBuilder.PathCreatedForTesting = createdPaths.Add;
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SkiaTileRenderer().PrepareTile(
                    "s",
                    new TileId(0, 0, 0),
                    decoded,
                    style,
                    new TileContentRevision(1)));
        }
        finally
        {
            SkiaPathBuilder.PathCreatedForTesting = null;
        }

        Assert.Equal(2, createdPaths.Count);
        var disposedProperty = typeof(SKNativeObject).GetProperty(
            "IsDisposed",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(disposedProperty);
        Assert.All(createdPaths, path => Assert.True((bool)disposedProperty.GetValue(path)!));
    }
}
