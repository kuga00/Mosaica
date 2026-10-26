using System.Globalization;
using Mosaica.Demo.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleOptionsTests
{
    [Fact]
    public void OuterRingEnablesRetainedTilesAndRejectsDuplicates()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "139.75", "35.68", "12");
        Assert.True(SampleOptions.TryParse(args.Concat([SampleOptions.OuterRingOption]).ToArray(),
            out var options, out var error), error);
        Assert.True(options!.RetainedTiles);
        Assert.True(options.RetainedTileOuterRing);
        Assert.False(SampleOptions.TryParse(args.Concat([SampleOptions.OuterRingOption,
            SampleOptions.OuterRingOption]).ToArray(), out _, out _));
    }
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
        Assert.False(options.ShowOverlays);
        Assert.False(options.NoSymbols);
        Assert.False(options.RetainedTiles);
    }

    [Fact]
    public void RetainedTilesRequiresExplicitUniqueFlag()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "135.5", "34.8", "14");
        Assert.True(SampleOptions.TryParse(args.Concat([SampleOptions.RetainedTilesOption]).ToArray(),
            out var options, out var error), error);
        Assert.True(options!.RetainedTiles);
        Assert.False(options.NoSymbols);
        Assert.False(SampleOptions.TryParse(args.Concat([SampleOptions.RetainedTilesOption,
            SampleOptions.RetainedTilesOption]).ToArray(), out _, out var duplicate));
        Assert.Equal("Duplicate option '--retained-tiles'.", duplicate);
    }

    [Fact]
    public void SymbolFreeComparisonIsExplicitAndRejectsDuplicateFlag()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "135.5", "34.8", "14");
        Assert.True(SampleOptions.TryParse(
            args.Concat([SampleOptions.NoSymbolsOption]).ToArray(),
            out var options, out var error), error);
        Assert.True(options!.NoSymbols);
        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.NoSymbolsOption, SampleOptions.NoSymbolsOption]).ToArray(),
            out _, out var duplicateError));
        Assert.Equal("Duplicate option '--no-symbols'.", duplicateError);
    }

    [Fact]
    public void SyntheticOverlaysRequireAnExplicitFlag()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "135.5", "34.8", "16");

        Assert.True(SampleOptions.TryParse(
            args.Concat([SampleOptions.ShowOverlaysOption]).ToArray(),
            out var options,
            out var error), error);
        Assert.True(options!.ShowOverlays);
        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.ShowOverlaysOption, SampleOptions.ShowOverlaysOption]).ToArray(),
            out _, out var duplicateError));
        Assert.Equal("Duplicate option '--show-overlays'.", duplicateError);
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

    [Theory]
    [InlineData("--label-trace")]
    [InlineData("--label-trace-layer")]
    public void RemovedLabelTraceOptionsAreRejectedAsUnknown(string name)
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "0", "0", "14")
            .Concat([name, "value"])
            .ToArray();

        Assert.False(SampleOptions.TryParse(args, out _, out var error));
        Assert.Equal($"Unknown or positional argument '{name}'.", error);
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

    [Fact]
    public void RawCaptureIsExplicitAndRequiresOneLocalAbsolutePath()
    {
        using var files = FixtureFiles.Create();
        var args = files.Args("source", "0", "0", "0");
        Assert.True(SampleOptions.TryParse(args, out var defaults, out var defaultError), defaultError);
        Assert.Null(defaults!.RawCapturePath);

        var output = Path.Combine(files.DirectoryPath, "raw.jsonl");
        Assert.True(SampleOptions.TryParse(
            args.Concat([SampleOptions.RawCaptureOption, output]).ToArray(),
            out var options,
            out var error), error);
        Assert.Equal(Path.GetFullPath(output), options!.RawCapturePath);

        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.RawCaptureOption, "relative.jsonl"]).ToArray(), out _, out _));
        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.RawCaptureOption, "\\\\server\\share\\raw.jsonl"]).ToArray(), out _, out _));
        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.RawCaptureOption]).ToArray(), out _, out _));
        Assert.False(SampleOptions.TryParse(
            args.Concat([SampleOptions.RawCaptureOption, output,
                SampleOptions.RawCaptureOption, output]).ToArray(), out _, out _));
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
