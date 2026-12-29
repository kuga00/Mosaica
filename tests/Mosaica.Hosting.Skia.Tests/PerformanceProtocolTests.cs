using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

/// <summary>
/// Release-protocol measurement for the shared Skia hosting path. The
/// baseline and the new path intentionally use the same prepared tile,
/// resolved text/icon plan, render surface, and draw order. Only ownership of
/// the frame snapshot differs.
/// </summary>
[Collection("MultiSourceMapSessionSerial")]
public sealed class PerformanceProtocolTests(ITestOutputHelper output)
{
    private const int DefaultIterationsPerBatch = 300;
    private const int DefaultBatchesPerSide = 40;
    private const int MaxIterationsPerBatch = 1_200;
    private const int MaxBatchesPerSide = 40;
    // The cap is the historical two-run ABAB/BABA measurement size.  An
    // explicit setting can therefore shorten the run, but can never make a
    // configuration mistake run longer than the established 48,000 frames.
    private const long MaxMeasuredFramesAcrossRuns = 48_000;
    private const int WarmupIterations = 100;
    private const string IterationsEnvironmentVariable = "MOSAICA_PERF_ITERATIONS_PER_BATCH";
    private const string BatchesEnvironmentVariable = "MOSAICA_PERF_BATCHES_PER_SIDE";
    private static readonly IReadOnlyList<bool> AbabOrder = [true, false];
    private static readonly IReadOnlyList<bool> BabaOrder = [false, true];

    [Fact]
    public void A3_ManualConfigurationUsesStableDefaults()
    {
        var options = ManualProtocolOptions.Parse(null, null);

        Assert.Equal(DefaultIterationsPerBatch, options.IterationsPerBatch);
        Assert.Equal(DefaultBatchesPerSide, options.BatchesPerSide);
        Assert.Equal(4L * DefaultIterationsPerBatch * DefaultBatchesPerSide, options.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("default", options.Source);
    }

    [Fact]
    public void A3_ManualConfigurationSupportsPartialEnvironmentOverrides()
    {
        var iterationsOnly = ManualProtocolOptions.Parse("1", null);
        Assert.Equal(1, iterationsOnly.IterationsPerBatch);
        Assert.Equal(DefaultBatchesPerSide, iterationsOnly.BatchesPerSide);
        Assert.Equal(4L * 1 * DefaultBatchesPerSide, iterationsOnly.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", iterationsOnly.Source);

        var batchesOnly = ManualProtocolOptions.Parse(null, "1");
        Assert.Equal(DefaultIterationsPerBatch, batchesOnly.IterationsPerBatch);
        Assert.Equal(1, batchesOnly.BatchesPerSide);
        Assert.Equal(4L * DefaultIterationsPerBatch, batchesOnly.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", batchesOnly.Source);
    }

    [Theory]
    [InlineData("1", "1", 1, 1)]
    [InlineData("300", "40", 300, 40)]
    [InlineData("1200", "10", 1200, 10)]
    public void A3_ManualConfigurationAcceptsValidExplicitValues(
        string iterations,
        string batches,
        int expectedIterations,
        int expectedBatches)
    {
        var options = ManualProtocolOptions.Parse(iterations, batches);

        Assert.Equal(expectedIterations, options.IterationsPerBatch);
        Assert.Equal(expectedBatches, options.BatchesPerSide);
        Assert.Equal(4L * expectedIterations * expectedBatches, options.TotalMeasuredFramesAcrossRuns);
        Assert.Equal("environment", options.Source);
    }

    [Theory]
    [InlineData("0", "40")]
    [InlineData("-1", "40")]
    [InlineData("1201", "10")]
    [InlineData("300", "0")]
    [InlineData("300", "-1")]
    [InlineData("300", "41")]
    [InlineData("1200", "40")]
    [InlineData("not-a-number", "40")]
    [InlineData("300", " ")]
    public void A3_ManualConfigurationRejectsInvalidValues(string iterations, string batches)
    {
        Assert.ThrowsAny<ArgumentException>(() => ManualProtocolOptions.Parse(iterations, batches));
    }

    [Fact]
    public void A5_ManualReportFormatterRetainsConfigurationEnvironmentAndRawMetrics()
    {
        var options = ManualProtocolOptions.Parse("1", "1");
        var newSide = new SampleSummary()
            .Add(new SideSampleBatch(1.25, 64, 1, 2, 3))
            .Add(new SideSampleBatch(2.75, 128, 4, 5, 6))
            .Complete();
        var baselineSide = new SampleSummary()
            .Add(new SideSampleBatch(11.5, 196, 7, 8, 9))
            .Add(new SideSampleBatch(13.5, 256, 10, 11, 12))
            .Complete();
        var environment = new EnvironmentMetadata(
            Os: "synthetic-os",
            Architecture: "synthetic-arch",
            Processors: 7,
            ServerGc: false,
            StopwatchFrequency: 123456789,
            ProcessPriority: "synthetic-priority",
            Affinity: "synthetic-affinity",
            Power: "synthetic-power",
            RuntimeFrameworkDescription: "synthetic-runtime",
            TargetFramework: "synthetic-target",
            ConfiguredSdkVersion: "synthetic-sdk");
        var report = string.Join(
            "\n",
            FormatEnvironment(options, environment)
                .Concat(FormatSummary("synthetic ABAB", newSide, baselineSide, options)));

        foreach (var field in new[]
                 {
                     "iterationsPerBatch=1",
                     "batchesPerSide=1",
                     "maxMeasuredFramesAcrossRuns=48000",
                     "measuredFramesAcrossRuns=4",
                     "configurationSource=environment",
                     "order=ABAB/BABA",
                     "samePreparedTile=true",
                     "sameResolvedTextIcon=true",
                     "sameSurface=true",
                     "sameDrawOrder=true",
                     "environment:",
                     "os=synthetic-os",
                     "arch=synthetic-arch",
                     "processors=7",
                     "serverGC=False",
                     "stopwatchFrequency=123456789",
                     "processPriority=synthetic-priority",
                     "affinity=synthetic-affinity",
                     "power=synthetic-power",
                     "runtimeFrameworkDescription=synthetic-runtime",
                     "targetFramework=synthetic-target",
                     "configuredSdkVersion=synthetic-sdk",
                     "median=",
                     "p95=",
                     "alloc/frame=",
                     "gc0=",
                     "gc1=",
                     "gc2=",
                     "rawSampleCount=2/2",
                     "new median=2.7500ms p95=2.7500ms",
                     "baseline median=13.5000ms p95=13.5000ms",
                     "new median=2.7500ms p95=2.7500ms alloc/frame=96.0 gc0=5 gc1=7 gc2=9",
                     "baseline median=13.5000ms p95=13.5000ms alloc/frame=226.0 gc0=17 gc1=19 gc2=21",
                     "rawNewMs=1.2500,2.7500",
                     "rawBaselineMs=11.5000,13.5000",
                     "rawNewAlloc=64.0,128.0",
                     "rawBaselineAlloc=196.0,256.0",
                 })
        {
            Assert.Contains(field, report, StringComparison.Ordinal);
        }
    }

    private static IReadOnlyList<MeasurementRunSpec> CreateMeasurementRuns() =>
    [
        new("run1 ABAB", true),
        new("run2 BABA", false),
    ];

    [Fact]
    public void A6_MeasurementContractIsTestOnlyAndAddsNoProductionHotPathSymbols()
    {
        var root = Root();
        var productionFiles = Directory.EnumerateFiles(
                Path.Combine(root, "src"),
                "*.cs",
                SearchOption.AllDirectories)
            .ToArray();
        var forbidden = new[]
        {
            IterationsEnvironmentVariable,
            BatchesEnvironmentVariable,
            nameof(ManualProtocolOptions),
            nameof(SampleSummary),
        };

        foreach (var file in productionFiles)
        {
            var source = File.ReadAllText(file);
            foreach (var symbol in forbidden)
                Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
        }
    }

    private void WriteEnvironment(ManualProtocolOptions options)
    {
        foreach (var line in FormatEnvironment(options, EnvironmentMetadata.Capture()))
            output.WriteLine(line);
    }

    private void Write(
        string name,
        SampleSummary newSide,
        SampleSummary baselineSide,
        ManualProtocolOptions options)
    {
        foreach (var line in FormatSummary(name, newSide, baselineSide, options))
            output.WriteLine(line);
    }

    private static IReadOnlyList<string> FormatEnvironment(
        ManualProtocolOptions options,
        EnvironmentMetadata environment) =>
    [
        $"protocol: iterationsPerBatch={options.IterationsPerBatch}; " +
        $"batchesPerSide={options.BatchesPerSide}; " +
        $"maxMeasuredFramesAcrossRuns={MaxMeasuredFramesAcrossRuns}; " +
        $"measuredFramesAcrossRuns={options.TotalMeasuredFramesAcrossRuns}; " +
        $"configurationSource={options.Source}; order=ABAB/BABA; " +
        "samePreparedTile=true; sameResolvedTextIcon=true; sameSurface=true; sameDrawOrder=true",
        $"environment: os={environment.Os}; arch={environment.Architecture}; " +
        $"processors={environment.Processors}; serverGC={environment.ServerGc}; " +
        $"stopwatchFrequency={environment.StopwatchFrequency}; processPriority={environment.ProcessPriority}; " +
        $"affinity={environment.Affinity}; power={environment.Power}; " +
        $"runtimeFrameworkDescription={environment.RuntimeFrameworkDescription}; " +
        $"targetFramework={environment.TargetFramework}; " +
        $"configuredSdkVersion={environment.ConfiguredSdkVersion}",
    ];

    private static IReadOnlyList<string> FormatSummary(
        string name,
        SampleSummary newSide,
        SampleSummary baselineSide,
        ManualProtocolOptions options)
    {
        var allocationDelta = newSide.AllocatedBytesPerFrame - baselineSide.AllocatedBytesPerFrame;
        var allocationRatio = baselineSide.AllocatedBytesPerFrame == 0
            ? 0
            : allocationDelta / baselineSide.AllocatedBytesPerFrame;
        return
        [
            $"{name}: config iterationsPerBatch={options.IterationsPerBatch} " +
            $"batchesPerSide={options.BatchesPerSide} " +
            $"rawSampleCount={newSide.RawMs.Count}/{baselineSide.RawMs.Count}; " +
            $"new median={newSide.MedianMs.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"p95={newSide.P95Ms.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"alloc/frame={newSide.AllocatedBytesPerFrame.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"gc0={newSide.Gen0Collections} gc1={newSide.Gen1Collections} gc2={newSide.Gen2Collections}; " +
            $"baseline median={baselineSide.MedianMs.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"p95={baselineSide.P95Ms.ToString("F4", CultureInfo.InvariantCulture)}ms " +
            $"alloc/frame={baselineSide.AllocatedBytesPerFrame.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"gc0={baselineSide.Gen0Collections} gc1={baselineSide.Gen1Collections} gc2={baselineSide.Gen2Collections}",
            $"{name} allocationDeltaBytesPerFrame={allocationDelta.ToString("F1", CultureInfo.InvariantCulture)} " +
            $"allocationDeltaRatio={allocationRatio.ToString("P2", CultureInfo.InvariantCulture)} " +
            "profile=GC.GetAllocatedBytesForCurrentThread around symmetric frame path",
            $"{name} rawNewMs={string.Join(',', newSide.RawMs.Select(static value => value.ToString("F4", CultureInfo.InvariantCulture)))}",
            $"{name} rawBaselineMs={string.Join(',', baselineSide.RawMs.Select(static value => value.ToString("F4", CultureInfo.InvariantCulture)))}",
            $"{name} rawNewAlloc={string.Join(',', newSide.RawAlloc.Select(static value => value.ToString("F1", CultureInfo.InvariantCulture)))}",
            $"{name} rawBaselineAlloc={string.Join(',', baselineSide.RawAlloc.Select(static value => value.ToString("F1", CultureInfo.InvariantCulture)))}",
        ];
    }

    private static string PowerCondition()
    {
        if (!OperatingSystem.IsWindows()) return "not-windows";
        try
        {
            if (!GetSystemPowerStatus(out var status)) return "unavailable";
            return status.ACLineStatus switch
            {
                0 => "battery",
                1 => "ac",
                _ => "unknown",
            };
        }
        catch (Exception)
        {
            return "unavailable";
        }
    }

    private static string CurrentAffinity()
    {
        if (!OperatingSystem.IsWindows()) return "unsupported";
        try { return Process.GetCurrentProcess().ProcessorAffinity.ToString(); }
        catch (Exception) { return "unavailable"; }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private sealed class ProcessorAffinityScope : IDisposable
    {
        private readonly Process? _process;
        private readonly IntPtr _original;

        private ProcessorAffinityScope(Process? process, IntPtr original)
        {
            _process = process;
            _original = original;
        }

        internal static ProcessorAffinityScope TryPinSingleCpu()
        {
            if (!OperatingSystem.IsWindows()) return new ProcessorAffinityScope(null, IntPtr.Zero);

            try
            {
                var process = Process.GetCurrentProcess();
                var original = process.ProcessorAffinity;
                process.ProcessorAffinity = new IntPtr(1);
                return new ProcessorAffinityScope(process, original);
            }
            catch (Exception)
            {
                return new ProcessorAffinityScope(null, IntPtr.Zero);
            }
        }

        public void Dispose()
        {
            if (_process is null) return;
            if (!OperatingSystem.IsWindows()) return;
            try { _process.ProcessorAffinity = _original; }
            catch (Exception) { }
        }
    }

    private readonly record struct PairSample(SideSampleBatch New, SideSampleBatch Baseline);

    private readonly record struct MeasurementRunSpec(
        string Name,
        bool NewFirst)
    {
        internal IReadOnlyList<bool> Order => NewFirst ? AbabOrder : BabaOrder;
    }

    private readonly record struct FramePixelObservation(
        bool NewPath,
        SkiaRenderSurface Surface,
        SurfacePixelSnapshot Pixels);

    private readonly record struct SurfacePixelSnapshot(
        int Width,
        int Height,
        ulong Digest,
        int NonTransparentPixels,
        int MinX,
        int MinY,
        int MaxX,
        int MaxY);

    private readonly record struct PreparedSemanticSnapshot(
        string ResolvedText,
        PreparedIconValue.ValueKind IconKind,
        string? IconImage,
        int LabelCount,
        bool HasResolvedPlan);

    private readonly record struct RenderSemanticSnapshot(
        PreparedSemanticSnapshot Prepared,
        IReadOnlyList<string> Stages);

    private readonly record struct EnvironmentMetadata(
        string Os,
        string Architecture,
        int Processors,
        bool ServerGc,
        long StopwatchFrequency,
        string ProcessPriority,
        string Affinity,
        string Power,
        string RuntimeFrameworkDescription,
        string TargetFramework,
        string ConfiguredSdkVersion)
    {
        internal static EnvironmentMetadata Capture() => new(
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC,
            Stopwatch.Frequency,
            Process.GetCurrentProcess().PriorityClass.ToString(),
            CurrentAffinity(),
            PowerCondition(),
            RuntimeInformation.FrameworkDescription,
            typeof(PerformanceProtocolTests).Assembly
                .GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName
                ?? "unavailable",
            ReadConfiguredSdkVersion(Root()));
    }

    private readonly record struct ManualProtocolOptions(
        int IterationsPerBatch,
        int BatchesPerSide,
        string Source)
    {
        internal long TotalMeasuredFramesAcrossRuns =>
            checked(4L * IterationsPerBatch * BatchesPerSide);

        internal static ManualProtocolOptions FromEnvironment() => Parse(
            Environment.GetEnvironmentVariable(IterationsEnvironmentVariable),
            Environment.GetEnvironmentVariable(BatchesEnvironmentVariable));

        internal static ManualProtocolOptions Parse(
            string? iterationsValue,
            string? batchesValue)
        {
            var iterations = ParseValue(
                iterationsValue,
                DefaultIterationsPerBatch,
                MaxIterationsPerBatch,
                IterationsEnvironmentVariable);
            var batches = ParseValue(
                batchesValue,
                DefaultBatchesPerSide,
                MaxBatchesPerSide,
                BatchesEnvironmentVariable);
            var total = checked(4L * iterations * batches);
            if (total > MaxMeasuredFramesAcrossRuns)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(iterationsValue),
                    $"The requested measurement has {total} frames; the maximum is {MaxMeasuredFramesAcrossRuns}.");
            }

            return new(
                iterations,
                batches,
                iterationsValue is null && batchesValue is null ? "default" : "environment");
        }

        private static int ParseValue(
            string? raw,
            int fallback,
            int maximum,
            string name)
        {
            if (raw is null) return fallback;
            if (string.IsNullOrWhiteSpace(raw) ||
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                throw new ArgumentException($"{name} must be an integer in the range 1..{maximum}.", name);
            }

            if (value < 1 || value > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    name,
                    value,
                    $"{name} must be in the range 1..{maximum}.");
            }

            return value;
        }
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Mosaica solution root was not found.");
    }

    private static string ReadConfiguredSdkVersion(string root)
    {
        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(root, "global.json")));
            if (document.RootElement.TryGetProperty("sdk", out var sdk) &&
                sdk.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.String)
            {
                return version.GetString() ?? "unavailable";
            }
        }
        catch (Exception)
        {
            // Metadata capture is diagnostic-only; an unavailable configured
            // SDK must not make the benchmark itself fail.
        }

        return "unavailable";
    }

    private readonly record struct SideSample(
        double ElapsedMs,
        long AllocatedBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections);

    private sealed class SideAccumulator
    {
        private double _elapsed;
        private long _allocated;
        private int _count;
        private int _gen0;
        private int _gen1;
        private int _gen2;

        internal void Add(SideSample sample)
        {
            _elapsed += sample.ElapsedMs;
            _allocated += sample.AllocatedBytes;
            _count++;
            _gen0 += sample.Gen0Collections;
            _gen1 += sample.Gen1Collections;
            _gen2 += sample.Gen2Collections;
        }

        internal SideSampleBatch ToSample() => new(
            _elapsed / _count,
            _allocated / (double)_count,
            _gen0,
            _gen1,
            _gen2);
    }

    private readonly record struct SideSampleBatch(
        double ElapsedMs,
        double AllocatedBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections);

    private sealed class SampleSummary
    {
        private readonly List<double> _rawMs = [];
        private readonly List<double> _rawAlloc = [];
        private double _allocated;

        internal double MedianMs { get; private set; }
        internal double P95Ms { get; private set; }
        internal double AllocatedBytesPerFrame { get; private set; }
        internal int Gen0Collections { get; private set; }
        internal int Gen1Collections { get; private set; }
        internal int Gen2Collections { get; private set; }
        internal IReadOnlyList<double> RawMs => _rawMs;
        internal IReadOnlyList<double> RawAlloc => _rawAlloc;

        internal SampleSummary Add(SideSampleBatch batch)
        {
            _rawMs.Add(batch.ElapsedMs);
            _rawAlloc.Add(batch.AllocatedBytes);
            _allocated += batch.AllocatedBytes;
            Gen0Collections += batch.Gen0Collections;
            Gen1Collections += batch.Gen1Collections;
            Gen2Collections += batch.Gen2Collections;
            return this;
        }

        internal SampleSummary Complete()
        {
            var ordered = _rawMs.OrderBy(static value => value).ToArray();
            MedianMs = ordered[ordered.Length / 2];
            P95Ms = ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1];
            AllocatedBytesPerFrame = _allocated / (double)_rawMs.Count;
            return this;
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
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

    private sealed class SymbolDataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, MvtTile()));

        private static byte[] MvtTile()
        {
            var feature = new List<byte>();
            Tag(feature, 2, 2);
            Bytes(feature, [0, 0]); // key index/name, value index/benchmark
            Tag(feature, 3, 0);
            Varint(feature, 1); // point geometry
            Tag(feature, 4, 2);
            var geometry = new List<byte>();
            Varint(geometry, 9); // MoveTo(1)
            Varint(geometry, 512); // zig-zag 256
            Varint(geometry, 512);
            Bytes(feature, geometry.ToArray());

            var layer = new List<byte>();
            Tag(layer, 1, 2);
            Bytes(layer, Encoding.UTF8.GetBytes("labels"));
            Tag(layer, 2, 2);
            Bytes(layer, feature.ToArray());
            Tag(layer, 3, 2);
            Bytes(layer, Encoding.UTF8.GetBytes("name"));
            Tag(layer, 4, 2);
            var value = new List<byte>();
            Tag(value, 1, 2);
            Bytes(value, Encoding.UTF8.GetBytes("benchmark"));
            Bytes(layer, value.ToArray());
            Tag(layer, 5, 0);
            Varint(layer, 1024);
            Tag(layer, 15, 0);
            Varint(layer, 2);

            var tile = new List<byte>();
            Tag(tile, 3, 2);
            Bytes(tile, layer.ToArray());
            return tile.ToArray();
        }

        private static void Tag(List<byte> output, int field, int wireType) =>
            Varint(output, (uint)((field << 3) | wireType));

        private static void Bytes(List<byte> output, byte[] value)
        {
            Varint(output, (uint)value.Length);
            output.AddRange(value);
        }

        private static void Varint(List<byte> output, uint value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)(value | 0x80));
                value >>= 7;
            }

            output.Add((byte)value);
        }
    }
}
