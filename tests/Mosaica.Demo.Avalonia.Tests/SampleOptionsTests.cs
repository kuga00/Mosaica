using System.Globalization;
using System.Text;
using Mosaica.Demo.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleOptionsTests
{
    [Fact]
    public void ExactOptionsUseOrdinalNamesAndInvariantNumbers()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "135.5", "34.8", "16");

        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);
        Assert.NotNull(options);
        Assert.Equal("source", options!.SourceId);
        Assert.Equal(135.5, options.Longitude);
        Assert.Equal(34.8, options.Latitude);
        Assert.Equal(16, options.Zoom);
        Assert.Equal(files.AttributionPath, options.AttributionManifestPath);
    }

    [Fact]
    public void AttributionManifestIsRequiredUniqueAbsoluteRegularFile()
    {
        using var files = FixtureFiles.Create();
        var valid = files.Args("source", "0", "0", "0");
        Assert.True(SampleOptions.TryParse(valid, out _, out _));
        Assert.False(SampleOptions.TryParse(
            valid.Where((_, index) => index is not 4 and not 5).ToArray(), out _, out _));
        Assert.False(SampleOptions.TryParse(
            valid.Concat(["--attribution-manifest", files.AttributionPath]).ToArray(), out _, out _));
        var relative = valid.ToArray();
        relative[5] = "attribution.json";
        Assert.False(SampleOptions.TryParse(relative, out _, out _));
    }

    [Fact]
    public void LabelTracePathIsOptionalAndMustBeAbsoluteInExistingDirectory()
    {
        using var files = FixtureFiles.Create();
        var tracePath = Path.Combine(files.DirectoryPath, "labels.jsonl");
        var args = files.Args("source", "0", "0", "0")
            .Concat(["--label-trace", tracePath])
            .ToArray();

        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);
        Assert.Equal(Path.GetFullPath(tracePath), options!.LabelTracePath);
        Assert.False(SampleOptions.TryParse(
            files.Args("source", "0", "0", "0")
                .Concat(["--label-trace", "relative.jsonl"])
                .ToArray(),
            out _, out _));
    }

    [Fact]
    public void LabelTraceLayersAreRepeatableExactAndSnapshotInInputOrder()
    {
        using var files = FixtureFiles.Create();
        var tracePath = Path.Combine(files.DirectoryPath, "labels.jsonl");
        var args = files.Args("source", "0", "0", "14")
            .Concat([
                "--label-trace", tracePath,
                "--label-trace-layer", "poi_transit",
                "--label-trace-layer", "POI_TRANSIT",
                "--label-trace-layer", "poi_transit-ja",
            ])
            .ToArray();

        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);
        Assert.NotNull(options?.LabelTraceLayerIds);
        Assert.Equal(
            new[] { "poi_transit", "POI_TRANSIT", "poi_transit-ja" },
            options!.LabelTraceLayerIds!);

        // Parsing owns its immutable snapshot; changing the caller's argv
        // array cannot change the selected layer ids.
        args[^1] = "mutated-after-parse";
        Assert.Equal("poi_transit-ja", options.LabelTraceLayerIds![2]);
    }

    [Fact]
    public void LabelTraceLayerValidationRejectsMissingTraceWhitespaceOversizeAndDuplicates()
    {
        using var files = FixtureFiles.Create();
        var tracePath = Path.Combine(files.DirectoryPath, "labels.jsonl");
        var common = files.Args("source", "0", "0", "14");

        Assert.False(SampleOptions.TryParse(
            common.Concat(["--label-trace-layer", "poi_transit"]).ToArray(),
            out _, out _));
        Assert.False(SampleOptions.TryParse(
            common.Concat(["--label-trace", tracePath, "--label-trace-layer", " poi_transit"]).ToArray(),
            out _, out _));
        Assert.False(SampleOptions.TryParse(
            common.Concat(["--label-trace", tracePath, "--label-trace-layer", "poi_transit "]).ToArray(),
            out _, out _));
        Assert.False(SampleOptions.TryParse(
            common.Concat(["--label-trace", tracePath, "--label-trace-layer", new string('a', 257)]).ToArray(),
            out _, out _));
        Assert.False(SampleOptions.TryParse(
            common.Concat([
                "--label-trace", tracePath,
                "--label-trace-layer", "poi_transit",
                "--label-trace-layer", "poi_transit",
            ]).ToArray(),
            out _, out _));

        var tooMany = common.Concat(["--label-trace", tracePath])
            .Concat(Enumerable.Range(0, 33).SelectMany(index =>
                new[] { "--label-trace-layer", $"layer-{index}" }))
            .ToArray();
        Assert.False(SampleOptions.TryParse(tooMany, out _, out _));

        var tooManyUtf8Bytes = new string('é', 128) + "a";
        Assert.True(tooManyUtf8Bytes.Length < 256);
        Assert.Equal(257, Encoding.UTF8.GetByteCount(tooManyUtf8Bytes));
        Assert.False(SampleOptions.TryParse(
            common.Concat([
                "--label-trace", tracePath,
                "--label-trace-layer", tooManyUtf8Bytes,
            ]).ToArray(),
            out _, out _));
    }

    [Fact]
    public void LabelTraceLayerAcceptsExactUtf8ByteLimit()
    {
        using var files = FixtureFiles.Create();
        var tracePath = Path.Combine(files.DirectoryPath, "labels.jsonl");
        var exact = new string('é', 128);
        Assert.Equal(256, Encoding.UTF8.GetByteCount(exact));

        Assert.True(SampleOptions.TryParse(
            files.Args("source", "0", "0", "14")
                .Concat(["--label-trace", tracePath, "--label-trace-layer", exact])
                .ToArray(),
            out var options,
            out var error), error);
        Assert.Equal(exact, Assert.Single(options!.LabelTraceLayerIds!));
    }

    [Fact]
    public void LabelTraceLayerAcceptsExactCountLimit()
    {
        using var files = FixtureFiles.Create();
        var tracePath = Path.Combine(files.DirectoryPath, "labels.jsonl");
        var layerIds = Enumerable.Range(0, 32)
            .Select(index => $"layer-{index}")
            .ToArray();
        var args = files.Args("source", "0", "0", "14")
            .Concat(["--label-trace", tracePath])
            .Concat(layerIds.SelectMany(layer => new[] { "--label-trace-layer", layer }))
            .ToArray();

        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);
        Assert.Equal(layerIds, options!.LabelTraceLayerIds);
    }

    [Fact]
    public void NoLabelTraceLayersPreservesAllLabelCompatibility()
    {
        using var files = FixtureFiles.Create();
        Assert.True(SampleOptions.TryParse(
            files.Args("source", "0", "0", "14"),
            out var options,
            out var error), error);
        Assert.Null(options!.LabelTraceLayerIds);
    }

    [Theory]
    [InlineData("--STYLE")]
    [InlineData("--unknown")]
    public void UnknownOrCaseChangedOptionIsRejected(string name)
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "0", "0", "0");
        args[0] = name;
        Assert.False(SampleOptions.TryParse(args, out _, out _));
    }

    [Fact]
    public void DuplicateMissingAndPositionalArgumentsAreRejected()
    {
        using var files = FixtureFiles.Create();
        Assert.False(SampleOptions.TryParse(
            files.Args("source", "0", "0", "0").Concat(["--zoom", "4"]).ToArray(),
            out _, out _));
        Assert.False(SampleOptions.TryParse(
            ["--style", files.StylePath], out _, out _));
        Assert.False(SampleOptions.TryParse(
            files.Args("source", "0", "0", "0").Concat(["extra"]).ToArray(),
            out _, out _));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("135,5")]
    public void NonfiniteAndNonInvariantNumbersAreRejected(string value)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", value, "0", "0");
        Assert.False(SampleOptions.TryParse(args, out _, out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [InlineData("-181", "0", "0")]
    [InlineData("181", "0", "0")]
    [InlineData("0", "85.0511287798067", "0")]
    [InlineData("0", "0", "30.1")]
    public void CoordinateAndZoomRangesAreRejected(string longitude, string latitude, string zoom)
    {
        using var files = FixtureFiles.Create();
        Assert.False(SampleOptions.TryParse(
            files.Args("source", longitude, latitude, zoom), out _, out _));
    }

    [Fact]
    public void RelativeOrMissingFilesAreRejected()
    {
        var args = new[]
        {
            "--style", "relative.json",
            "--pmtiles", Path.Combine(Path.GetTempPath(), "missing-mosaica.pmtiles"),
            "--source-id", "source",
            "--longitude", "0",
            "--latitude", "0",
            "--zoom", "0",
        };
        Assert.False(SampleOptions.TryParse(args, out _, out _));
    }

    private sealed class FixtureFiles : IDisposable
    {
        private readonly string _directory;

        private FixtureFiles(string directory, string stylePath, string pmTilesPath)
        {
            _directory = directory;
            StylePath = stylePath;
            PmTilesPath = pmTilesPath;
            AttributionPath = Path.Combine(directory, "attribution.json");
            File.WriteAllText(AttributionPath, "{}");
        }

        internal string StylePath { get; }
        internal string PmTilesPath { get; }
        internal string AttributionPath { get; }
        internal string DirectoryPath => _directory;

        internal static FixtureFiles Create()
        {
            var directory = Path.Combine(Path.GetTempPath(), "mosaica-sample-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var style = Path.Combine(directory, "style.json");
            var pmTiles = Path.Combine(directory, "tiles.pmtiles");
            File.WriteAllText(style, "{}");
            File.WriteAllBytes(pmTiles, [0]);
            return new FixtureFiles(directory, style, pmTiles);
        }

        internal string[] Args(string source, string longitude, string latitude, string zoom) =>
        [
            "--style", StylePath,
            "--pmtiles", PmTilesPath,
            "--attribution-manifest", AttributionPath,
            "--source-id", source,
            "--longitude", longitude,
            "--latitude", latitude,
            "--zoom", zoom,
        ];

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); }
            catch { }
        }
    }
}
