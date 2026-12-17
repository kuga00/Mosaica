using System.Diagnostics;
using System.Text.Json.Nodes;
using Mosaica.Demo.Avalonia;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

internal sealed class WindowsPowerShellFactAttribute : FactAttribute
{
    public WindowsPowerShellFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires pwsh or powershell.exe on Windows.";
    }
}

internal sealed class WindowsPowerShellTheoryAttribute : TheoryAttribute
{
    public WindowsPowerShellTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Raw timing inspection requires powershell.exe on Windows.";
    }
}

public sealed class R0RenderTimingRawTests
{
    [WindowsPowerShellTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortedDrawRoundTripsWithoutBecomingSuccessfulTiming(bool wrongFault)
    {
        var (directory, path, records) = await CreateRaw("SkiaDrawAborted");
        try
        {
            Assert.Equal("SkiaDrawAborted", records[1]["kind"]!.GetValue<string>());
            Assert.False(records[1]["renderTiming"]!["fault"]!.GetValue<bool>());
            records[1]["renderTiming"]!["labelsTicks"] = null;
            records[1]["renderTiming"]!["fault"] = wrongFault;
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            var result = await Inspect(path);
            Assert.Contains(wrongFault ? "status=invalid" : "status=valid", result);
            if (!wrongFault)
            {
                Assert.Contains("draw_aborted n=1", result);
                Assert.DoesNotContain("render_stage", result);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [WindowsPowerShellFact]
    public async Task R0_C1_UninstrumentedLegacyTerminalReportsMissingNotZero()
    {
        var (directory, path, records) = await CreateRaw();
        try
        {
            records[1]["renderTiming"] = null;
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            var output = await Inspect(path);
            Assert.Contains("status=valid", output);
            Assert.Contains("render_coverage measured=0 missing=1", output);
            Assert.DoesNotContain("render_stage", output);
        }
        finally { Directory.Delete(directory, true); }
    }

    [WindowsPowerShellTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task R0_C1_InspectorRetainsV1AndSummarizesV2(int version)
    {
        var (directory, path, records) = await CreateRaw();
        try
        {
            foreach (var record in records) record["version"] = version;
            if (version == 2)
                foreach (var field in GeometryFields) records[1]["renderTiming"]!.AsObject().Remove(field);
            if (version == 1)
            {
                foreach (var record in records) record["version"] = 1;
                records[1].AsObject().Remove("renderTiming");
            }
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            var output = await Inspect(path);
            Assert.Contains("status=valid", output);
            Assert.Contains("draw n=0", output);
            if (version >= 2)
            {
                Assert.Contains("placements=7 slices=2", output);
                Assert.Contains("stage=geometryTicks n=1", output);
                Assert.Contains("stage=unclassifiedTicks n=1", output);
                Assert.Contains("complete=True noop=False fault=False", output);
                if (version == 3) Assert.Contains("geometry_reached", output);
                else Assert.DoesNotContain("geometryPrepareTicks", output);
            }
            else Assert.DoesNotContain("render_stage", output);
        }
        finally { Directory.Delete(directory, true); }
    }

    [WindowsPowerShellTheory]
    [InlineData("negative")]
    [InlineData("total")]
    [InlineData("type")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("nonterminal")]
    [InlineData("fault")]
    [InlineData("noop")]
    [InlineData("unreached")]
    [InlineData("version")]
    public async Task R0_C1_InspectorRejectsMalformedV2Payload(string mutation)
    {
        var (directory, path, records) = await CreateRaw();
        try
        {
            var timing = records[1]["renderTiming"]!.AsObject();
            switch (mutation)
            {
                case "negative": timing["geometryTicks"] = -1; break;
                case "total": timing["totalTicks"] = 1; break;
                case "type": timing["geometryTicks"] = "2"; break;
                case "missing": timing.Remove("terminalTicks"); break;
                case "extra": timing["unknown"] = 1; break;
                case "nonterminal": records[1]["kind"] = "AdapterAccepted"; break;
                case "fault": timing["fault"] = true; break;
                case "noop": timing["noOp"] = true; break;
                case "unreached": timing["labelsTicks"] = null; break;
                case "version": records[1]["version"] = 1; break;
            }
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            Assert.Contains("status=invalid", await Inspect(path));
        }
        finally { Directory.Delete(directory, true); }
    }

    [WindowsPowerShellTheory]
    [InlineData("noop")]
    [InlineData("fault")]
    [InlineData("incomplete")]
    public async Task R0_C1_InspectorSeparatesNoOpIncompleteAndFault(string shape)
    {
        var (directory, path, records) = await CreateRaw();
        try
        {
            var timing = records[1]["renderTiming"]!;
            if (shape == "noop")
            {
                timing["noOp"] = true;
                timing["geometryTicks"] = null;
                timing["labelsTicks"] = null;
            }
            if (shape == "fault")
            {
                records[1]["kind"] = "DrawFault";
                timing["fault"] = true;
                timing["noOp"] = null;
                timing["geometryTicks"] = null;
                timing["labelsTicks"] = null;
            }
            if (shape == "incomplete") timing["isComplete"] = false;
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            var output = await Inspect(path);
            Assert.Contains("status=valid", output);
            Assert.Contains(shape switch
            {
                "noop" => "complete=True noop=True fault=False",
                "fault" => "complete=True noop= fault=True",
                _ => "complete=False noop=False fault=False",
            }, output);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static readonly string[] GeometryFields = ["geometryTimingValid", "geometryPrepareTicks", "geometryDrawTicks", "geometryCleanupTicks", "geometryPrepareCount", "geometryDrawCount", "geometryCleanupCount"];

    [WindowsPowerShellTheory]
    [InlineData("normal")]
    [InlineData("invalid-clock")]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("count-type")]
    [InlineData("count-overflow")]
    [InlineData("count-null")]
    [InlineData("draw-count")]
    [InlineData("cleanup-count")]
    [InlineData("planned-count")]
    [InlineData("outer")]
    [InlineData("missing-outer")]
    [InlineData("sum-overflow")]
    [InlineData("invalid-shape")]
    [InlineData("valid-type")]
    [InlineData("producer-ledger")]
    public async Task R0_D1_InspectorValidatesV3CountsAndExcludesInvalidSamples(string shape)
    {
        var (directory, path, records) = await CreateRaw();
        try
        {
            var timing = records[1]["renderTiming"]!.AsObject();
            foreach (var field in GeometryFields.Where(f => f.EndsWith("Count"))) timing[field] = 2;
            timing["geometryPrepareTicks"] = 0; timing["geometryDrawTicks"] = 1; timing["geometryCleanupTicks"] = 0;
            switch (shape)
            {
                case "invalid-clock":
                    timing["geometryTimingValid"] = false;
                    foreach (var field in GeometryFields.Where(f => f.EndsWith("Count"))) timing[field] = 0;
                    foreach (var field in GeometryFields.Where(f => f.EndsWith("Ticks"))) timing[field] = null;
                    break;
                case "missing": timing.Remove("geometryTimingValid"); break;
                case "negative": timing["geometryPrepareCount"] = -1; break;
                case "count-type": timing["geometryPrepareCount"] = "2"; break;
                case "count-overflow": timing["geometryPrepareCount"] = (long)int.MaxValue + 1; break;
                case "count-null": timing["geometryDrawTicks"] = null; break;
                case "draw-count": timing["geometryDrawCount"] = 3; break;
                case "cleanup-count": timing["geometryCleanupCount"] = 1; break;
                case "planned-count": timing["geometrySliceCount"] = 1; break;
                case "outer": timing["geometryDrawTicks"] = 3; break;
                case "missing-outer": timing["geometryTicks"] = null; break;
                case "sum-overflow": timing["geometryPrepareTicks"] = long.MaxValue; break;
                case "invalid-shape": timing["geometryTimingValid"] = false; break;
                case "valid-type": timing["geometryTimingValid"] = "true"; break;
                case "producer-ledger": records[^1]["producerFailureCount"] = 1; break;
            }
            File.WriteAllLines(path, records.Select(r => r.ToJsonString()));
            var output = await Inspect(path);
            Assert.Contains(shape is "normal" or "invalid-clock" ? "status=valid" : "status=invalid", output);
            if (shape == "normal")
            {
                Assert.Contains("prepare=2 draw=2 cleanup=2", output);
                Assert.Contains("stage=geometryPrepareTicks n=1", output);
                Assert.Contains("stage=geometryUnclassifiedTicks n=1", output);
            }
            if (shape == "invalid-clock")
            {
                Assert.Contains("valid=0 invalid=1", output);
                Assert.Contains("stage=geometryPrepareTicks n=0", output);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task<(string Directory, string Path, JsonNode[] Records)> CreateRaw(string terminal = "SkiaDrawCompleted")
    {
        var directory = Directory.CreateTempSubdirectory("mosaica-r0-c1-").FullName;
        var path = Path.Combine(directory, "raw.jsonl");
        var capture = new SampleRawCapture(path, 100);
        capture.SetCollectionStartTick(110);
        capture.Record(new SampleRawEvent(terminal, 119, 1, 1, 2, 3, 40, 30, 1,
            1, 2, 3, "camera", "viewport", new SampleRenderTiming(1, 2, 3, 4, 15, 2, 7, true, false, false)));
        capture.MarkStopped(120);
        var result = await capture.FinalizeForTestingAsync(Task.CompletedTask,
            () => new SampleRawLedgerSnapshot(0, null, 0, null, 0, null, null, false, 0));
        Assert.True(result.IsValid);
        return (directory, path, File.ReadAllLines(path).Select(line => JsonNode.Parse(line)!).ToArray());
    }

    private static async Task<string> Inspect(string path)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "tools", "r0-short-raw-inspect.ps1")))
            root = root.Parent;
        Assert.NotNull(root);
        var start = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-File", Path.Combine(root!.FullName, "tools", "r0-short-raw-inspect.ps1"), "-InputPath", path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, process.ExitCode);
        Assert.Equal("", await error);
        var result = await output;
        // Optional local evidence only: retain synthetic inputs and exact inspector commands/results.
        if (Environment.GetEnvironmentVariable("MOSAICA_R0_C1_EVIDENCE") is { Length: > 0 } evidence)
        {
            Directory.CreateDirectory(evidence);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            File.Copy(path, Path.Combine(evidence, digest + ".jsonl"), overwrite: true);
            File.WriteAllText(Path.Combine(evidence, digest + ".output.txt"), result);
            File.WriteAllText(Path.Combine(evidence, digest + ".command.json"),
                System.Text.Json.JsonSerializer.Serialize(new { start.FileName, Arguments = start.ArgumentList.ToArray(), process.ExitCode }));
        }
        return result;
    }
}
