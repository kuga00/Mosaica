using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mosaica.Control.Tests;

public sealed class PlatformArchitectureFreezeTests
{
    private const string DocumentationBaselineCommit = "db4b580e5268505df79a9650b219de63706cc93a";

    private static readonly string[] WpfProofChangedPaths =
    [
        "Mosaica.slnx",
        "PLATFORM_SUPPORT.md",
        "platform-support.json",
        "src/Mosaica.Hosting.Skia/Mosaica.Hosting.Skia.csproj",
        "src/Mosaica.Hosting.Skia/SourceTileBranch.cs",
        "src/Mosaica.UI.Wpf/Mosaica.UI.Wpf.csproj",
        "src/Mosaica.UI.Wpf/WpfAttributionPresentation.cs",
        "src/Mosaica.UI.Wpf/WpfInputEventBridge.cs",
        "src/Mosaica.UI.Wpf/WpfInputReducer.cs",
        "src/Mosaica.UI.Wpf/WpfMapControl.cs",
        "src/Mosaica.UI.Wpf/WpfMapPresentationAdapter.cs",
        "src/Mosaica.UI.Wpf/WpfSkiaBackBuffer.cs",
        "tests/Mosaica.Control.Tests/ControlBoundaryTests.cs",
        "tests/Mosaica.Control.Tests/PlatformArchitectureFreezeTests.cs",
        "tests/Mosaica.Hosting.Skia.Tests/MultiSourceMapSessionTests.cs",
        "tests/Mosaica.Hosting.Skia.Tests/PublicApiAllowlistTests.cs",
        "tests/Mosaica.UI.Wpf.Tests/Mosaica.UI.Wpf.Tests.csproj",
        "tests/Mosaica.UI.Wpf.Tests/WpfInputAndLifetimeTests.cs",
        "tests/Mosaica.UI.Wpf.Tests/WpfMapPresentationTests.cs",
        "tests/Mosaica.UI.Wpf.Tests/WpfSkiaBackBufferTests.cs",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/App.xaml.cs",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/MainWindow.xaml",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/MainWindow.xaml.cs",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/SyntheticMapContent.cs",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/WpfHarnessRunPolicy.cs",
        "tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/WpfHarnessSupervisor.cs",
        "tests/PlatformProbes/probe-results.json",
    ];

    private static readonly string[] CapabilityIds =
    [
        "control-dotnet10-windows", "avalonia-windows", "headless-windows", "wpf-windows",
        "avalonia-macos", "avalonia-linux", "avalonia-ios", "avalonia-android",
        "blazor-wasm-control", "blazor-hybrid", "unity-managed", "kitty-terminal", "cli-static-image",
    ];

    private static readonly string[] RiskIds =
    [
        "R-thread-worker", "R-thread-static", "R-transitive-rendering", "R-net10-unity",
        "R-avalonia-desktop", "R-native-skia", "R-trimming-aot", "R-no-cli-kitty",
        "R-p8-5c-windows-restore", "R-p8-5c-macos-overlay", "R-p8-5c-hold",
    ];

    [Fact]
    public void A1_A3_A10_ControlAndProbeProjectBoundariesRemainFrozen()
    {
        var root = Root();
        var control = File.ReadAllText(Path.Combine(root, "src", "Mosaica.Control", "Mosaica.Control.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", control, StringComparison.Ordinal);
        Assert.Equal(new[] { "Mosaica.Core", "Mosaica.Rendering", "Mosaica.Style" },
            Regex.Matches(control, "ProjectReference Include=\"..\\\\([^\\\\]+)")
                .Select(static match => match.Groups[1].Value).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("PackageReference", control, StringComparison.Ordinal);
        var avaloniaRuntimeHarnessDirectory = Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Avalonia.RuntimeHarness");
        var avaloniaRuntimeHarnessPrefix = avaloniaRuntimeHarnessDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var probeFiles = Directory.GetFiles(Path.Combine(root, "tests", "PlatformProbes"), "*", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.StartsWith(avaloniaRuntimeHarnessPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // The WPF runtime harness is the single intentional probe-side friend
        // exception: the WPF test project consumes its internal run policy
        // without the harness referencing the test assembly as a project.
        var runtimeHarnessProject = Path.Combine(root, "tests", "PlatformProbes",
            "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.RuntimeHarness.csproj");
        var source = string.Join('\n', probeFiles
            .Where(path => Path.GetExtension(path) is ".cs" or ".csproj")
            .Where(path => !string.Equals(path, runtimeHarnessProject, StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText));
        Assert.DoesNotContain("InternalsVisibleTo", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PackageReference", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPackable>true", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.UI.Avalonia", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Hosting.Skia", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Rendering.Skia", source, StringComparison.Ordinal);
        Assert.DoesNotContain("workload install", source, StringComparison.OrdinalIgnoreCase);
        var publicProbe = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes", "Mosaica.Control.PublicProbe", "Program.cs"));
        Assert.DoesNotContain("member.ToString()", publicProbe, StringComparison.Ordinal);
        foreach (var token in new[]
        {
            "GetExportedTypes()", "VisitAssemblyReferences", "Assembly.Load(reference)", "type.BaseType",
            "type.GetInterfaces()", "GetGenericParameterConstraints()", "GetFields(flags)", "GetProperties(flags)",
            "GetEvents(flags)", "GetMethods(flags)", "GetCustomAttributesData()", "CustomAttributeTypedArgument",
            "ForbiddenNamespaceRoots", "ForbiddenAssemblyRoots", "ForbiddenTypeNames", "VisitType(argument)",
            "typeof(IntPtr)", "typeof(UIntPtr)", "typeof(System.Runtime.InteropServices.SafeHandle).IsAssignableFrom(type)",
            "RecursiveConstraint<RecursiveNode>",
        }) Assert.Contains(token, publicProbe, StringComparison.Ordinal);
        Assert.True(publicProbe.IndexOf("if (!_types.Add(type)) return;", StringComparison.Ordinal)
            < publicProbe.IndexOf("CheckType(type);", StringComparison.Ordinal));
        Assert.Equal(2, Regex.Matches(publicProbe, Regex.Escape("VisitType(argument)"), RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("foreach (var argument in type.GetGenericArguments()) CheckType(argument)", publicProbe, StringComparison.Ordinal);

        var runtimeHarness = File.ReadAllText(runtimeHarnessProject);
        Assert.Single(Regex.Matches(runtimeHarness, "<InternalsVisibleTo Include=\"Mosaica.UI.Wpf.Tests\"", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("InternalsVisibleTo Include=\"Mosaica.UI.Wpf.RuntimeHarness\"", runtimeHarness, StringComparison.Ordinal);
    }

    [Fact]
    public void A4_A5_A7_ProbeDecisionTableAndCapabilityMatrixAreExact()
    {
        using var probesDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "PlatformProbes", "probe-results.json")));
        using var manifestDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "platform-support.json")));
        var probes = probesDocument.RootElement.GetProperty("probes").EnumerateArray().ToArray();
        Assert.Equal(new[] { "public-control-runtime", "wpf-control-build", "wpf-runtime-proof", "browser-control-compile", "browser-control-trimmed-publish" },
            probes.Select(static probe => probe.GetProperty("id").GetString()));
        Assert.Equal(new[] { "restore", "build", "run" }, PhaseIds(probes[0]));
        Assert.Equal(new[] { "restore", "build" }, PhaseIds(probes[1]));
        Assert.Equal(new[] { "build", "automated-smoke", "interactive-launch" }, PhaseIds(probes[2]));
        Assert.Equal(new[] { "restore", "build" }, PhaseIds(probes[3]));
        Assert.Equal(new[] { "publish", "cleanup" }, PhaseIds(probes[4]));
        Assert.Equal("passed", probes[0].GetProperty("status").GetString());
        Assert.All(probes[0].GetProperty("phases").EnumerateArray(), AssertPassedPhase);
        Assert.Equal("passed", probes[2].GetProperty("status").GetString());
        Assert.All(probes[2].GetProperty("phases").EnumerateArray(), AssertPassedPhase);
        var wpfSource = File.ReadAllText(Path.Combine(Root(), "tests", "PlatformProbes", "Mosaica.Control.WpfProbe", "PublicControlProbe.cs"));
        foreach (var token in new[]
        {
            "ExercisePublicModel(MapModel model)", "model.Camera", "model.SetCamera(",
            "model.LoadState;", "model.LoadFailures;",
        }) Assert.Single(Regex.Matches(wpfSource, Regex.Escape(token), RegexOptions.CultureInvariant));
        foreach (var internalEntry in new[] { "new MapModel(", ".SetContent(", ".StartAsync(", ".SetViewport(", ".StopAsync(", ".DisposeAsync(" })
            Assert.DoesNotContain(internalEntry, wpfSource, StringComparison.Ordinal);

        var capabilities = manifestDocument.RootElement.GetProperty("capabilities").EnumerateArray().ToArray();
        Assert.Equal(CapabilityIds, capabilities.Select(static capability => capability.GetProperty("id").GetString()));
        Assert.Equal(RiskIds, manifestDocument.RootElement.GetProperty("risks").EnumerateArray()
            .Select(static risk => risk.GetProperty("id").GetString()));
        Assert.Equal(new[] { "preview", "compile-only", "not-tested" },
            manifestDocument.RootElement.GetProperty("statuses").EnumerateObject().Select(static property => property.Name));
        Assert.All(capabilities, static capability =>
        {
            Assert.Contains(capability.GetProperty("status").GetString(), new[] { "preview", "compile-only", "not-tested" });
            Assert.NotEmpty(capability.GetProperty("evidence").EnumerateArray());
            Assert.NotEmpty(capability.GetProperty("limitations").EnumerateArray());
        });
        Assert.Equal(new[]
        {
            "preview", "preview", "preview", "preview",
            "not-tested", "preview", "not-tested", "not-tested",
            "not-tested", "not-tested", "not-tested", "not-tested", "not-tested",
        }, capabilities.Select(static capability => capability.GetProperty("status").GetString()));
        var wpfStatus = capabilities.Single(static row => row.GetProperty("id").GetString() == "wpf-windows")
            .GetProperty("status").GetString();
        Assert.Equal(new[] { "tests/Mosaica.UI.Wpf.Tests", "wpf-runtime-proof" }, capabilities.Single(static row => row.GetProperty("id").GetString() == "wpf-windows")
            .GetProperty("evidence").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal("preview", wpfStatus);
        var browserStatus = capabilities.Single(static row => row.GetProperty("id").GetString() == "blazor-wasm-control")
            .GetProperty("status").GetString();
        Assert.Equal(new[] { "browser-control-compile", "browser-control-trimmed-publish" },
            capabilities.Single(static row => row.GetProperty("id").GetString() == "blazor-wasm-control")
                .GetProperty("evidence").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(probes[3].GetProperty("status").GetString() == "passed"
            && probes[4].GetProperty("status").GetString() == "passed" ? "compile-only" : "not-tested", browserStatus);
        var hybrid = capabilities.Single(static row => row.GetProperty("id").GetString() == "blazor-hybrid");
        Assert.Equal("not-tested", hybrid.GetProperty("status").GetString());
        Assert.Equal(new[] { "no Hybrid runtime evidence" },
            hybrid.GetProperty("evidence").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(new[] { "Control compile evidence is not Hybrid support; next owner P10" },
            hybrid.GetProperty("limitations").EnumerateArray().Select(static item => item.GetString()));
        Assert.DoesNotContain(capabilities, static row => row.GetProperty("status").GetString() == "supported");
    }

    [Fact]
    public void A2_A9_ProbeRecordIsOfflineSanitizedAndPublicRuntimeWasExecuted()
    {
        var root = Root();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes", "probe-results.json")));
        var value = document.RootElement;
        Assert.Equal(1, value.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("1ed2b3bcd7a3014d3d7caf81d33b69c931a40228", value.GetProperty("baselineCommit").GetString());
        Assert.False(string.IsNullOrWhiteSpace(value.GetProperty("hostOs").GetString()));
        Assert.Matches("^10\\.", value.GetProperty("dotnetSdk").GetString()!);
        Assert.Equal(new[] { "schemaVersion", "baselineCommit", "hostOs", "dotnetSdk", "verification", "probes" },
            value.EnumerateObject().Select(static property => property.Name));
        var verification = value.GetProperty("verification");
        Assert.Equal("1ed2b3bcd7a3014d3d7caf81d33b69c931a40228", verification.GetProperty("head").GetString());
        Assert.Equal("d451a05e466821a64fe6d8576183171b9169219b", verification.GetProperty("baselineTree").GetString());
        Assert.Equal(value.GetProperty("hostOs").GetString(), verification.GetProperty("hostOs").GetString());
        Assert.Equal(value.GetProperty("dotnetSdk").GetString(), verification.GetProperty("dotnetSdk").GetString());
        Assert.True(DateTimeOffset.TryParseExact(verification.GetProperty("verifiedAtUtc").GetString(), "O",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        var worktree = verification.GetProperty("worktreeSnapshot");
        Assert.False(worktree.GetProperty("staged").GetBoolean());
        Assert.Equal("passed", worktree.GetProperty("diffCheck").GetString());
        Assert.Equal(WpfProofChangedPaths.Length, worktree.GetProperty("changedPathCount").GetInt32());
        Assert.Equal(WpfProofChangedPaths, worktree.GetProperty("changedPaths").EnumerateArray()
            .Select(static path => path.GetString()));
        Assert.Equal(new[]
        {
            "dotnet build tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-restore --nologo",
            "dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build -- --automated-smoke",
            "dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build --no-restore",
            "dotnet build Mosaica.slnx --no-restore --nologo -m:1",
            "dotnet test Mosaica.slnx --no-build --no-restore -m:1 --logger console;verbosity=minimal",
        }, verification.GetProperty("commands").EnumerateArray().Select(static command => command.GetString()));
        var interactive = verification.GetProperty("interactiveLaunch");
        Assert.Equal("WPF architecture proof — not a public sample — interactive-ready",
            interactive.GetProperty("readySignal").GetString());
        Assert.Equal(new[] { "map", "marker", "polyline", "polygon", "attribution" },
            interactive.GetProperty("visualElements").EnumerateArray().Select(static element => element.GetString()));
        Assert.Equal("not exercised", interactive.GetProperty("manualInput").GetString());
        Assert.Equal("CloseMainWindow", interactive.GetProperty("closeOperation").GetString());
        Assert.Equal(0, interactive.GetProperty("processExitCode").GetInt32());
        var expectedCommands = new[]
        {
            "dotnet restore tests/PlatformProbes/Mosaica.Control.PublicProbe/Mosaica.Control.PublicProbe.csproj --configfile tests/PlatformProbes/NuGet.offline.config -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo",
            "dotnet build tests/PlatformProbes/Mosaica.Control.PublicProbe/Mosaica.Control.PublicProbe.csproj --no-restore --nologo",
            "dotnet run --project tests/PlatformProbes/Mosaica.Control.PublicProbe/Mosaica.Control.PublicProbe.csproj --no-build --no-restore",
            "dotnet restore tests/PlatformProbes/Mosaica.Control.WpfProbe/Mosaica.Control.WpfProbe.csproj --configfile tests/PlatformProbes/NuGet.offline.config -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo",
            "dotnet build tests/PlatformProbes/Mosaica.Control.WpfProbe/Mosaica.Control.WpfProbe.csproj --no-restore --nologo",
            "dotnet build tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-restore --nologo",
            "dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build -- --automated-smoke",
            "dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build --no-restore",
            "dotnet restore tests/PlatformProbes/Mosaica.Control.BrowserProbe/Mosaica.Control.BrowserProbe.csproj --configfile tests/PlatformProbes/NuGet.offline.config -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=false --nologo",
            "dotnet build tests/PlatformProbes/Mosaica.Control.BrowserProbe/Mosaica.Control.BrowserProbe.csproj --no-restore --nologo -c Release",
            "dotnet publish tests/PlatformProbes/Mosaica.Control.BrowserProbe/Mosaica.Control.BrowserProbe.csproj --no-restore --nologo -c Release -o artifacts/unit-f/browser-publish",
            "Remove-Item -LiteralPath artifacts/unit-f/browser-publish -Recurse -Force -ErrorAction SilentlyContinue",
        };
        Assert.Equal(expectedCommands, value.GetProperty("probes").EnumerateArray()
            .SelectMany(static probe => probe.GetProperty("phases").EnumerateArray())
            .Select(static phase => phase.GetProperty("plannedCommand").GetString()));
        foreach (var probe in value.GetProperty("probes").EnumerateArray())
        {
            Assert.Equal(new[] { "id", "kind", "availability", "status", "prerequisite", "phases" },
                probe.EnumerateObject().Select(static property => property.Name));
            var prerequisite = probe.GetProperty("prerequisite");
            Assert.Equal(new[] { "required", "present", "missing", "summary" },
                prerequisite.EnumerateObject().Select(static property => property.Name));
            Assert.False(string.IsNullOrWhiteSpace(prerequisite.GetProperty("summary").GetString()));
            var required = prerequisite.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray();
            var present = prerequisite.GetProperty("present").EnumerateArray().Select(static item => item.GetString()).ToArray();
            var missing = prerequisite.GetProperty("missing").EnumerateArray().Select(static item => item.GetString()).ToArray();
            Assert.Equal(required, required.Where(item => present.Contains(item) || missing.Contains(item)));
            Assert.Empty(present.Intersect(missing));
            Assert.Equal(missing.Length == 0 ? "available" : "unavailable", probe.GetProperty("availability").GetString());
        foreach (var phase in probe.GetProperty("phases").EnumerateArray())
        {
            Assert.Equal(new[] { "id", "plannedCommand", "command", "status", "processExitCode", "gateCode", "stdoutSha256", "stderrSha256", "warnings", "reason" },
                phase.EnumerateObject().Select(static property => property.Name));
            var planned = phase.GetProperty("plannedCommand").GetString()!;
            Assert.DoesNotContain("C:\\Users", planned, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http://", planned, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", planned, StringComparison.OrdinalIgnoreCase);
            if (phase.GetProperty("status").GetString() == "passed") AssertPassedPhase(phase);
            else
            {
                Assert.Equal("not-started", phase.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, phase.GetProperty("command").ValueKind);
                Assert.Equal(JsonValueKind.Null, phase.GetProperty("processExitCode").ValueKind);
                Assert.Equal(JsonValueKind.Null, phase.GetProperty("gateCode").ValueKind);
                Assert.Equal(JsonValueKind.Null, phase.GetProperty("stdoutSha256").ValueKind);
                Assert.Equal(JsonValueKind.Null, phase.GetProperty("stderrSha256").ValueKind);
                Assert.Empty(phase.GetProperty("warnings").EnumerateArray());
                Assert.Matches("^(prerequisite-unavailable:|blocked-by:).+", phase.GetProperty("reason").GetString()!);
            }
        }
        }
        var probes = value.GetProperty("probes").EnumerateArray().ToArray();
        var publicRequirements = new[]
        {
            "dotnet-sdk-10.0.302", "microsoft.netcore.app.ref-10.0.10", "google.protobuf-3.35.1",
            "grpc.tools-2.83.0", "local-project-graph",
        };
        Assert.Equal(publicRequirements, probes[0].GetProperty("prerequisite").GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(publicRequirements.Append("microsoft.windowsdesktop.app.ref-10.0.10"),
            probes[1].GetProperty("prerequisite").GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(publicRequirements.Append("microsoft.windowsdesktop.app.ref-10.0.10"),
            probes[2].GetProperty("prerequisite").GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(publicRequirements.Concat(new[]
        {
            "workload-install-record-wasm-tools", "workload-manifest-mono-toolchain-10.0.110",
            "workload-manifest-emscripten-10.0.110", "microsoft.net.runtime.webassembly.sdk.net10-10.0.10",
            "microsoft.net.sdk.webassembly.pack.net10-10.0.10", "microsoft.netcore.app.runtime.mono.net10.browser-wasm-10.0.10",
            "microsoft.netcore.app.runtime.aot.cross.net10.browser-wasm-10.0.10", "microsoft.net.runtime.emscripten.node.net10-10.0.10",
            "microsoft.net.runtime.emscripten.python.net10-10.0.10", "microsoft.net.runtime.emscripten.cache.net10-10.0.10",
            "microsoft.net.runtime.emscripten.sdk.net10-10.0.10",
        }), probes[3].GetProperty("prerequisite").GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(probes[3].GetProperty("prerequisite").GetRawText(), probes[4].GetProperty("prerequisite").GetRawText());
        Assert.Equal("166eaeb08f4938dbcdaf2704c8f1e73a204e4331ad78fde45fa5f4451050bfaa",
            probes[0].GetProperty("phases")[2].GetProperty("stdoutSha256").GetString());
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            probes[0].GetProperty("phases")[2].GetProperty("stderrSha256").GetString());
        var runner = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes", "Invoke-PlatformProbes.ps1"));
        foreach (var variable in new[] { "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO", "NUGET_XMLDOC_MODE" })
            Assert.Contains(variable, runner, StringComparison.Ordinal);
        Assert.DoesNotContain("--ignore-failed-sources", runner, StringComparison.Ordinal);
        Assert.Contains("StandardOutput.BaseStream.CopyToAsync", runner, StringComparison.Ordinal);
        Assert.Contains("StandardError.BaseStream.CopyToAsync", runner, StringComparison.Ordinal);
        Assert.Contains("Get-Command -Name $DotNet -CommandType Application", runner, StringComparison.Ordinal);
        Assert.Contains("Get-PreflightSnapshot", runner, StringComparison.Ordinal);
        Assert.Contains("Get-LinkerWarnings", runner, StringComparison.Ordinal);
        Assert.Contains("-CaptureLinkerWarnings", runner, StringComparison.Ordinal);
        Assert.Contains("Invoke-WorkloadInventory", runner, StringComparison.Ordinal);
        Assert.Contains("ArgumentList.Add(\"--machine-readable\")", runner, StringComparison.Ordinal);
        Assert.Contains("Test-LocalProjectGraph", runner, StringComparison.Ordinal);
        Assert.Contains("Google.Protobuf=3.35.1", runner, StringComparison.Ordinal);
        Assert.Contains("Grpc.Tools=2.83.0", runner, StringComparison.Ordinal);
        Assert.Contains("gateCode = 86", runner, StringComparison.Ordinal);
        Assert.DoesNotContain("Resolve-Path $DotNet", runner, StringComparison.Ordinal);
        var resolvedDefault = ResolveDotNet(null);
        Assert.EndsWith("dotnet.exe", resolvedDefault, StringComparison.OrdinalIgnoreCase);
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        Assert.False(string.IsNullOrWhiteSpace(dotnetRoot));
        var explicitDotNet = Path.Combine(dotnetRoot!, "dotnet.exe");
        Assert.True(File.Exists(explicitDotNet));
        Assert.Equal(Path.GetFullPath(explicitDotNet), ResolveDotNet(explicitDotNet), ignoreCase: true);
        var config = File.ReadAllText(Path.Combine(root, "tests", "PlatformProbes", "NuGet.offline.config"));
        Assert.Equal(2, Regex.Matches(config, "<clear />", RegexOptions.CultureInvariant).Count);
        Assert.False(Directory.Exists(Path.Combine(root, "artifacts", "unit-f", "browser-publish")));

        AssertPreflight(["sdk-10", "pack-10", "package-1"], new JsonObject
        {
            ["sdk-10"] = true, ["pack-10"] = true, ["package-1"] = true,
        }, ["sdk-10", "pack-10", "package-1"], []);
        AssertPreflight(["sdk-10", "pack-10", "package-1"], new JsonObject
        {
            ["sdk-10"] = true, ["pack-10"] = false, ["package-1"] = true,
        }, ["sdk-10", "package-1"], ["pack-10"]);
        AssertPreflight(["sdk-10"], new JsonObject { ["sdk-9"] = true }, [], ["sdk-10"]);
        AssertPreflight(["package-1"], new JsonObject(), [], ["package-1"]);
        AssertPreflight(["wasm-record", "mono-manifest", "emscripten-manifest", "wasm-pack"], new JsonObject
        {
            ["wasm-record"] = true, ["mono-manifest"] = true, ["emscripten-manifest"] = false, ["wasm-pack"] = false,
        }, ["wasm-record", "mono-manifest"], ["emscripten-manifest", "wasm-pack"]);

        var captured = RunJsonFixture("-WarningCaptureFixturePath", new JsonObject
        {
            ["stdout"] = "warning IL2026: fixture", ["stderr"] = "", ["captureAvailable"] = true,
        });
        Assert.Equal(0, captured.GetProperty("gateCode").GetInt32());
        Assert.Equal(new[] { "warning IL2026: fixture" }, captured.GetProperty("warnings").EnumerateArray().Select(static item => item.GetString()));
        var unavailableCapture = RunJsonFixture("-WarningCaptureFixturePath", new JsonObject
        {
            ["stdout"] = "", ["stderr"] = "", ["captureAvailable"] = false,
        });
        Assert.Equal(86, unavailableCapture.GetProperty("gateCode").GetInt32());
        Assert.Equal("post-process-gate-failed", unavailableCapture.GetProperty("reason").GetString());

        var workloadOk = RunJsonFixture("-WorkloadInventoryFixturePath", new JsonObject
        {
            ["processExitCode"] = 0,
            ["stdout"] = "{\"installed\":[\"wasm-tools\"],\"updateAvailable\":[\"maui\"]}",
            ["stderr"] = "",
        });
        Assert.True(workloadOk.GetProperty("valid").GetBoolean());
        Assert.Equal(new[] { "wasm-tools" }, workloadOk.GetProperty("installed").EnumerateArray().Select(static item => item.GetString()));
        var workloadNonzero = RunJsonFixture("-WorkloadInventoryFixturePath", new JsonObject
        {
            ["processExitCode"] = 17, ["stdout"] = "", ["stderr"] = "inventory failed",
        });
        Assert.False(workloadNonzero.GetProperty("valid").GetBoolean());
        Assert.Equal("workload-inventory-process-failed:17", workloadNonzero.GetProperty("reason").GetString());
        foreach (var invalidOutput in new[]
        {
            "", "not-json", "null", "[]", "\"root-scalar\"", "{}", "{\"installed\":[]}",
            "{\"installed\":\"wasm-tools\",\"updateAvailable\":[]}",
            "{\"installed\":null,\"updateAvailable\":[]}",
            "{\"installed\":{},\"updateAvailable\":[]}",
            "{\"installed\":[],\"updateAvailable\":\"maui\"}",
            "{\"installed\":[],\"updateAvailable\":null}",
            "{\"installed\":[],\"updateAvailable\":{}}",
            "{\"installed\":[null],\"updateAvailable\":[]}",
            "{\"installed\":[1],\"updateAvailable\":[]}",
            "{\"installed\":[\"\"],\"updateAvailable\":[]}",
            "{\"installed\":[\"  \"],\"updateAvailable\":[]}",
            "{\"installed\":[],\"updateAvailable\":[null]}",
            "{\"installed\":[],\"updateAvailable\":[1]}",
            "{\"installed\":[],\"updateAvailable\":[\"\"]}",
            "{\"installed\":[],\"updateAvailable\":[\"  \"]}",
        })
        {
            var invalidInventory = RunJsonFixture("-WorkloadInventoryFixturePath", new JsonObject
            {
                ["processExitCode"] = 0, ["stdout"] = invalidOutput, ["stderr"] = "",
            });
            Assert.False(invalidInventory.GetProperty("valid").GetBoolean());
            Assert.Equal("workload-inventory-unparseable", invalidInventory.GetProperty("reason").GetString());
        }

        AssertPublishGate(Convert.ToBase64String("warning IL2026: fixture\n"u8.ToArray()), true, 0, "passed");
        AssertPublishGate(Convert.ToBase64String("warning ILBROKEN: fixture\n"u8.ToArray()), true, 86, "post-process-gate-failed");
        AssertPublishGate("/w==", true, 86, "post-process-gate-failed");
        AssertPublishGate(Convert.ToBase64String(Array.Empty<byte>()), false, 86, "post-process-gate-failed");
    }

    [Fact]
    public void A11_DecisionFixtureCoversEveryAllowedBlockedAndInvalidBranch()
    {
        var runner = File.ReadAllText(Path.Combine(Root(), "tests", "PlatformProbes", "Invoke-PlatformProbes.ps1"));
        Assert.DoesNotContain("Browser prerequisites were detected", runner, StringComparison.Ordinal);
        Assert.Contains("$browserCompilePhases += Invoke-DotNetPhase \"restore\"", runner, StringComparison.Ordinal);
        Assert.Contains("$browserCompilePhases += Invoke-DotNetPhase \"build\"", runner, StringComparison.Ordinal);
        Assert.Contains("$browserPublishPhases += Invoke-DotNetPhase \"publish\"", runner, StringComparison.Ordinal);
        Assert.Contains("finally {", runner, StringComparison.Ordinal);
        Assert.Contains("Invoke-CleanupPhase $browserCleanup", runner, StringComparison.Ordinal);
        Assert.Contains("elseif($browserAvailable){\"failed\"}", runner, StringComparison.Ordinal);
        Assert.Contains("\"workload-install-record-wasm-tools\"", runner, StringComparison.Ordinal);
        Assert.Contains("\"workload-manifest-mono-toolchain-10.0.110\"", runner, StringComparison.Ordinal);
        Assert.Contains("\"microsoft.net.runtime.emscripten.sdk.net10-10.0.10\"", runner, StringComparison.Ordinal);

        var original = JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "PlatformProbes", "probe-results.json")))!;
        AssertDecision(original.DeepClone(), "compile-only", "not-tested", true);

        var wpfUnavailable = original.DeepClone();
        SetUnavailable(Probe(wpfUnavailable, 1), ["windowsdesktop-targeting-pack"], [], ["windowsdesktop-targeting-pack"],
            "prerequisite-unavailable:windowsdesktop-targeting-pack");
        AssertDecision(wpfUnavailable, "not-tested", "not-tested", true);

        var wpfFailed = original.DeepClone();
        SetFailedChain(Probe(wpfFailed, 1), 0);
        AssertDecision(wpfFailed, "not-tested", "not-tested", false);

        var browserPassed = original.DeepClone();
        SetBrowserAvailable(browserPassed);
        AssertDecision(browserPassed, "compile-only", "compile-only", true);

        var browserCompileFailed = original.DeepClone();
        SetBrowserAvailable(browserCompileFailed);
        SetFailedChain(Probe(browserCompileFailed, 3), 0);
        SetBlocked(Probe(browserCompileFailed, 4), "blocked-by:browser-control-compile");
        AssertDecision(browserCompileFailed, "compile-only", "not-tested", false);

        var browserPublishFailed = original.DeepClone();
        SetBrowserAvailable(browserPublishFailed);
        SetFailed(Phase(Probe(browserPublishFailed, 4), 0));
        Probe(browserPublishFailed, 4)["status"] = "failed";
        AssertDecision(browserPublishFailed, "compile-only", "not-tested", false);

        var browserCleanupFailed = original.DeepClone();
        SetBrowserAvailable(browserCleanupFailed);
        SetFailed(Phase(Probe(browserCleanupFailed, 4), 1));
        Probe(browserCleanupFailed, 4)["status"] = "failed";
        AssertDecision(browserCleanupFailed, "compile-only", "not-tested", false);

        var partialPrerequisite = original.DeepClone();
        SetUnavailable(Probe(partialPrerequisite, 3), ["wasm-tools", "browser-wasm-runtime-pack"], ["wasm-tools"], ["browser-wasm-runtime-pack"],
            "prerequisite-unavailable:browser-wasm-runtime-pack");
        SetUnavailable(Probe(partialPrerequisite, 4), ["wasm-tools", "browser-wasm-runtime-pack"], ["wasm-tools"], ["browser-wasm-runtime-pack"],
            "prerequisite-unavailable:browser-wasm-runtime-pack");
        AssertDecision(partialPrerequisite, "compile-only", "not-tested", true);

        var mixed = original.DeepClone();
        SetBrowserAvailable(mixed);
        Probe(mixed, 4)["availability"] = "unavailable";
        AssertInvalidDecision(mixed, "invalid-prerequisite");

        var badPartition = partialPrerequisite.DeepClone();
        Probe(badPartition, 3)["prerequisite"]!["missing"] = new JsonArray("wasm-tools", "browser-wasm-runtime-pack");
        AssertInvalidDecision(badPartition, "invalid-prerequisite");

        var omittedCleanup = browserPassed.DeepClone();
        ((JsonArray)Probe(omittedCleanup, 4)["phases"]!).RemoveAt(1);
        AssertInvalidDecision(omittedCleanup, "invalid-browser-combination");
    }

    [Fact]
    public void A6_A8_HumanMatrixIsDeterministicAndMakesNoCompatibilityInference()
    {
        var root = Root();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "platform-support.json")));
        var rootValue = document.RootElement;
        Assert.Equal(new[] { "schemaVersion", "baselineCommit", "generatedAtUtc", "verification", "statuses", "capabilities", "risks" },
            rootValue.EnumerateObject().Select(static property => property.Name));
        Assert.True(DateTimeOffset.TryParseExact(rootValue.GetProperty("generatedAtUtc").GetString(), ["O", "yyyy-MM-dd'T'HH:mm:ss'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        var verification = rootValue.GetProperty("verification");
        Assert.Equal(rootValue.GetProperty("baselineCommit").GetString(), verification.GetProperty("head").GetString());
        Assert.Equal(rootValue.GetProperty("generatedAtUtc").GetString(), verification.GetProperty("verifiedAtUtc").GetString());
        Assert.Equal(WpfProofChangedPaths, verification.GetProperty("worktreeSnapshot").GetProperty("changedPaths")
            .EnumerateArray().Select(static path => path.GetString()));
        var expected = Render(rootValue);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(root, "PLATFORM_SUPPORT.md")));
        Assert.Contains("No NuGet/package/general sample release is approved", expected, StringComparison.Ordinal);
        Assert.Contains("- `preview`: " + rootValue.GetProperty("statuses").GetProperty("preview").GetString() + ".", expected, StringComparison.Ordinal);
        Assert.Contains("| blazor-hybrid | native host + web UI | hybrid adapter/rendering | not-tested | no Hybrid runtime evidence | Control compile evidence is not Hybrid support; next owner P10 |", expected, StringComparison.Ordinal);
        Assert.Contains("ProGPU is intentionally out of scope", expected, StringComparison.Ordinal);
    }

    private static string[] PhaseIds(JsonElement probe) => probe.GetProperty("phases").EnumerateArray()
        .Select(static phase => phase.GetProperty("id").GetString()!).ToArray();

    private static void AssertPassedPhase(JsonElement phase)
    {
        Assert.Equal("passed", phase.GetProperty("status").GetString());
        Assert.Equal(0, phase.GetProperty("processExitCode").GetInt32());
        Assert.Equal(0, phase.GetProperty("gateCode").GetInt32());
        Assert.Equal(phase.GetProperty("plannedCommand").GetString(), phase.GetProperty("command").GetString());
        Assert.Matches("^[0-9a-f]{64}$", phase.GetProperty("stdoutSha256").GetString()!);
        Assert.Matches("^[0-9a-f]{64}$", phase.GetProperty("stderrSha256").GetString()!);
    }

    private static void AssertDecision(JsonNode fixture, string wpf, string browser, bool complete)
    {
        var result = RunDecision(fixture);
        Assert.True(result.ExitCode == 0, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal(wpf, document.RootElement.GetProperty("wpfStatus").GetString());
        Assert.Equal(browser, document.RootElement.GetProperty("browserStatus").GetString());
        Assert.Equal(complete, document.RootElement.GetProperty("unitComplete").GetBoolean());
    }

    private static void AssertInvalidDecision(JsonNode fixture, string error)
    {
        var result = RunDecision(fixture);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(error, result.Error, StringComparison.Ordinal);
    }

    private static void AssertPreflight(string[] required, JsonObject inventory, string[] present, string[] missing)
    {
        var result = RunJsonFixture("-PreflightFixturePath", new JsonObject
        {
            ["required"] = new JsonArray(required.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["inventory"] = inventory,
        });
        Assert.Equal(required, result.GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(present, result.GetProperty("present").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal(missing, result.GetProperty("missing").EnumerateArray().Select(static item => item.GetString()));
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("summary").GetString()));
    }

    private static JsonElement RunJsonFixture(string argument, JsonNode fixture)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mosaica-unit-f-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, fixture.ToJsonString());
            var info = NewPowerShellStartInfo();
            info.ArgumentList.Add(argument);
            info.ArgumentList.Add(path);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(15_000), "PowerShell fixture runner timed out.");
            Assert.True(process.ExitCode == 0, error);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
        finally { File.Delete(path); }
    }

    private static void AssertPublishGate(string stdoutBase64, bool captureSucceeded, int gateCode, string reason)
    {
        var phase = RunJsonFixture("-PublishPhaseFixturePath", new JsonObject
        {
            ["processExitCode"] = 0,
            ["stdoutBase64"] = stdoutBase64,
            ["stderrBase64"] = Convert.ToBase64String(Array.Empty<byte>()),
            ["captureSucceeded"] = captureSucceeded,
        });
        Assert.Equal(gateCode, phase.GetProperty("gateCode").GetInt32());
        Assert.Equal(reason, phase.GetProperty("reason").GetString());
        Assert.Equal(gateCode == 0 ? "passed" : "failed", phase.GetProperty("status").GetString());
        Assert.Equal(0, phase.GetProperty("processExitCode").GetInt32());
    }

    private static string ResolveDotNet(string? explicitPath)
    {
        var info = NewPowerShellStartInfo();
        if (explicitPath is not null)
        {
            info.ArgumentList.Add("-DotNet");
            info.ArgumentList.Add(explicitPath);
        }
        info.ArgumentList.Add("-ResolveDotNetOnly");
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15_000), "dotnet resolution runner timed out.");
        Assert.True(process.ExitCode == 0, error);
        Assert.True(Path.IsPathFullyQualified(output));
        return output;
    }

    private static (int ExitCode, string Output, string Error) RunDecision(JsonNode fixture)
    {
        var fixtureCopy = fixture.DeepClone();
        if (fixtureCopy["probes"] is JsonArray probes)
        {
            for (var index = probes.Count - 1; index >= 0; index--)
            {
                if (probes[index]?["id"]?.GetValue<string>() == "wpf-runtime-proof")
                    probes.RemoveAt(index);
            }
        }
        var path = Path.Combine(Path.GetTempPath(), $"mosaica-unit-f-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, fixtureCopy.ToJsonString());
            var info = NewPowerShellStartInfo();
            info.ArgumentList.Add("-DecisionFixturePath");
            info.ArgumentList.Add(path);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(15_000), "Decision fixture runner timed out.");
            return (process.ExitCode, output, error);
        }
        finally { File.Delete(path); }
    }

    private static ProcessStartInfo NewPowerShellStartInfo()
    {
        var info = new ProcessStartInfo
        {
            FileName = "pwsh",
            WorkingDirectory = Root(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-File");
        info.ArgumentList.Add(Path.Combine(Root(), "tests", "PlatformProbes", "Invoke-PlatformProbes.ps1"));
        return info;
    }

    private static JsonObject Probe(JsonNode root, int index) =>
        (JsonObject)((JsonArray)root["probes"]!)[index]!;

    private static JsonObject Phase(JsonObject probe, int index) =>
        (JsonObject)((JsonArray)probe["phases"]!)[index]!;

    private static void SetBrowserAvailable(JsonNode root)
    {
        foreach (var index in new[] { 3, 4 })
        {
            var probe = Probe(root, index);
            probe["availability"] = "available";
            probe["status"] = "passed";
            probe["prerequisite"] = new JsonObject
            {
                ["required"] = new JsonArray("wasm-tools", "browser-wasm-runtime-pack"),
                ["present"] = new JsonArray("wasm-tools", "browser-wasm-runtime-pack"),
                ["missing"] = new JsonArray(),
                ["summary"] = "browser prerequisites are present",
            };
            foreach (var phase in (JsonArray)probe["phases"]!) SetPassed((JsonObject)phase!);
        }
    }

    private static void SetUnavailable(JsonObject probe, string[] required, string[] present, string[] missing, string reason)
    {
        probe["availability"] = "unavailable";
        probe["status"] = "unavailable";
        probe["prerequisite"] = new JsonObject
        {
            ["required"] = new JsonArray(required.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["present"] = new JsonArray(present.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["missing"] = new JsonArray(missing.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["summary"] = "fixture prerequisite snapshot",
        };
        foreach (var phase in (JsonArray)probe["phases"]!) SetNotStarted((JsonObject)phase!, reason);
    }

    private static void SetBlocked(JsonObject probe, string reason)
    {
        probe["status"] = "blocked";
        foreach (var phase in (JsonArray)probe["phases"]!) SetNotStarted((JsonObject)phase!, reason);
    }

    private static void SetFailedChain(JsonObject probe, int failedIndex)
    {
        probe["availability"] = "available";
        probe["status"] = "failed";
        var phases = (JsonArray)probe["phases"]!;
        for (var index = 0; index < phases.Count; index++)
        {
            if (index < failedIndex) SetPassed((JsonObject)phases[index]!);
            else if (index == failedIndex) SetFailed((JsonObject)phases[index]!);
            else SetNotStarted((JsonObject)phases[index]!, $"blocked-by:{probe["id"]!.GetValue<string>()}/{((JsonObject)phases[failedIndex]!)["id"]!.GetValue<string>()}");
        }
    }

    private static void SetPassed(JsonObject phase)
    {
        phase["command"] = phase["plannedCommand"]!.GetValue<string>();
        phase["status"] = "passed";
        phase["processExitCode"] = 0;
        phase["gateCode"] = 0;
        phase["stdoutSha256"] = new string('a', 64);
        phase["stderrSha256"] = new string('b', 64);
        phase["warnings"] = new JsonArray();
        phase["reason"] = "passed";
    }

    private static void SetFailed(JsonObject phase)
    {
        SetPassed(phase);
        phase["status"] = "failed";
        phase["processExitCode"] = 1;
        phase["reason"] = "process-failed";
    }

    private static void SetNotStarted(JsonObject phase, string reason)
    {
        phase["command"] = null;
        phase["status"] = "not-started";
        phase["processExitCode"] = null;
        phase["gateCode"] = null;
        phase["stdoutSha256"] = null;
        phase["stderrSha256"] = null;
        phase["warnings"] = new JsonArray();
        phase["reason"] = reason;
    }

    private static string Render(JsonElement value)
    {
        var lines = new List<string>
        {
            "# Platform support (pre-release)", "",
            "> **Pre-release evidence only. No NuGet/package/general sample release is approved.**", "",
            $"Historical WPF baseline: `{S(value,"baselineCommit")}`",
            $"Historical provenance timestamp (not this documentation update): `{S(value,"generatedAtUtc")}`", "",
        };
        lines.Add("Verification provenance:");
        lines.AddRange([
            "- Baseline tree and host evidence are retained in `platform-support.json`; this document is rendered from that canonical source.",
            "- P8-5c release audit is local and audit-only while the worktree is dirty; Source Link/release-notes provenance is not promoted to a candidate.",
            $"- `preview`: {S(value.GetProperty("statuses"),"preview")}.",
            $"- `compile-only`: {S(value.GetProperty("statuses"),"compile-only")}.",
            $"- `not-tested`: {S(value.GetProperty("statuses"),"not-tested")}.",
            "- Status applies only to the named surface, not the whole platform. ProGPU is intentionally out of scope.", "",
        ]);
        var hosted = value.GetProperty("verification").GetProperty("desktopEvidence").GetProperty("hostedWindowsFollowUp");
        lines.AddRange([
            "Earlier hosted Windows evidence:",
            $"- Run `{S(hosted,"runId")}`, source `{S(hosted,"commit")}`, completed `{S(hosted,"completedAtUtc")}`.",
            $"- Windows `{S(hosted,"windows")}`, macOS `{S(hosted,"macos")}`, Linux `{S(hosted,"linux")}`, collector `{S(hosted,"collector")}`.",
            $"- Scope: {S(hosted,"limitation")}.", "",
        ]);
        var desktop = value.GetProperty("verification").GetProperty("desktopEvidence");
        var pair = desktop.GetProperty("hostedWindowsLinuxFollowUp");
        lines.AddRange([
            "Latest hosted Windows/Linux evidence:",
            $"- Run `{S(pair,"runId")}`, source `{S(pair,"commit")}`, completed `{S(pair,"completedAtUtc")}`.",
            $"- Windows `{S(pair,"windows")}`, Linux `{S(pair,"linux")}`, macOS `{S(pair,"macos")}`, collector `{S(pair,"collector")}`.",
            $"- Scope: {S(pair,"limitation")}.",
            $"- Old reopen conditions: {S(desktop,"reopenConditionsScope")}.",
            "- Initial release target: Windows + Linux; macOS excluded. Candidate requires both OSes on the same final evidence commit, matching metadata, clean HEAD and existing package audits. Publication requires explicit authorization.", "",
            "| Id | Platform | Surface | Status | Evidence | Limitations / next owner |",
            "|---|---|---|---|---|---|",
        ]);
        foreach (var row in value.GetProperty("capabilities").EnumerateArray())
            lines.Add($"| {S(row,"id")} | {S(row,"platform")} | {S(row,"surface")} | {S(row,"status")} | {Join(row,"evidence")} | {Join(row,"limitations")} |");
        lines.Add(""); lines.Add("## Portability risks"); lines.Add("");
        lines.Add("| Id | Scope | Current fact | Handoff |"); lines.Add("|---|---|---|---|");
        foreach (var row in value.GetProperty("risks").EnumerateArray())
            lines.Add($"| {S(row,"id")} | {S(row,"scope")} | {S(row,"fact")} | {S(row,"handoff")} |");
        lines.Add("");
        lines.Add("The `0.1.0-preview.1` package set remains local preview material. P8-5c-3 remains a candidate-free hold: Windows/Linux run 40905448122 passed, historical Windows run 34858001857 failed, macOS is outside the initial target, and no candidate selection, NuGet publication or general desktop release is approved.");
        return string.Join('\n', lines) + "\n";
    }

    private static string S(JsonElement value, string name) => value.GetProperty(name).GetString()!;
    private static string Join(JsonElement value, string name) => string.Join("; ", value.GetProperty(name).EnumerateArray().Select(static item => item.GetString()));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException();
    }
}
