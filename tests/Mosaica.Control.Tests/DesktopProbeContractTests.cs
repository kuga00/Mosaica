using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace Mosaica.Control.Tests;

/// <summary>
/// Source-shape gates for the independent package-only startup and
/// source-only synthetic rendering checks.
/// </summary>
public sealed class DesktopProbeContractTests
{
    [Fact]
    public void A4_WorkflowUsesAllOsesAndPreservesRawConclusions()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        ValidateWorkflow(workflow);

        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("macos-latest", "windows-latest", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("fail-fast: false", "fail-fast: true", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("if: always()", "if: success()", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("'skipped' { return 'not-run' }", "'skipped' { return 'success' }", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("if ($failed) { throw", "# failure is ignored\n          if ($false) { throw", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("windows: ${{ steps.capture-conclusion.outputs.windows }}", "windows: ${{ steps.capture-conclusion.outputs.missing }}", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace("if ((Normalize-Conclusion $aggregateRaw) -eq 'failure') { $failed = $true }", "# aggregate fallback removed", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace(
            "        id: package-probe", "        id: package-probe\n        continue-on-error: true", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(workflow.Replace(
            "      - name: Run source-only synthetic map rendering probe",
            "      - name: Run source-only synthetic map rendering probe\n        continue-on-error: true", StringComparison.Ordinal)));
    }

    [Fact]
    public void A4_WorkflowRejectsSkippingEitherRequiredDesktopProbe()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        ValidateWorkflow(workflow);

        foreach (var id in new[] { "package-probe", "render-probe" })
        {
            var skipped = workflow.Replace($"        id: {id}",
                $"        id: {id}\n        if: false", StringComparison.Ordinal);
            Assert.NotEqual(workflow, skipped);
            var failure = Assert.Throws<InvalidDataException>(() => ValidateWorkflow(skipped));
            Assert.Contains(id, failure.Message, StringComparison.Ordinal);
        }

        const string reject = "if ($requiredProbeMissing) { $conclusion = 'failure' }";
        var acceptsSkippedOutcome = workflow.Replace(reject, "# skipped outcome ignored", StringComparison.Ordinal);
        Assert.NotEqual(workflow, acceptsSkippedOutcome);
        Assert.Throws<InvalidDataException>(() => ValidateWorkflow(acceptsSkippedOutcome));
    }

    [Fact]
    public void A4_WorkflowMatrixUsesExactOsRidPairs()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        ValidateMatrixPairs(workflow);

        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("\"rid\":\"osx-arm64\"", "\"rid\":\"osx-x64\"", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("\"rid\":\"linux-x64\"", "\"rid\":\"win-x64\"", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("\"os\":\"ubuntu-latest\"", "\"os\":\"windows-latest\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void A4_WorkflowDispatchTargetSelectsExactMatrixAndPreservesNotRunRecords()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        ValidateDispatchSelection(workflow, "all");
        ValidateDispatchSelection(workflow, "windows");
        ValidateDispatchSelection(workflow, "linux");
        ValidateDispatchSelection(workflow, "windows-linux");

        const string allMatrix = "[{\"os\":\"windows-latest\",\"rid\":\"win-x64\"},{\"os\":\"macos-latest\",\"rid\":\"osx-arm64\"},{\"os\":\"ubuntu-latest\",\"rid\":\"linux-x64\"}]";
        Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(
            workflow.Replace("inputs.target == 'windows' && '[{\"os\":\"windows-latest\",\"rid\":\"win-x64\"}]'", $"inputs.target == 'windows' && '{allMatrix}'", StringComparison.Ordinal),
            "windows"));
        Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(
            workflow.Replace("if ($target -eq 'windows' -and $os -ne 'windows-latest') { return 'skipped' }", "if ($false) { return 'skipped' }", StringComparison.Ordinal),
            "windows"));
        Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(
            workflow.Replace("runs-on: ${{ inputs.target == 'windows' && 'windows-latest' || 'ubuntu-latest' }}", "runs-on: ubuntu-latest", StringComparison.Ordinal),
            "windows"));
        Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(
            workflow.Replace("inputs.target == 'linux' && '[{\"os\":\"ubuntu-latest\",\"rid\":\"linux-x64\"}]'", $"inputs.target == 'linux' && '{allMatrix}'", StringComparison.Ordinal), "linux"));
        Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(
            workflow.Replace("inputs.target == 'windows-linux' && '[{\"os\":\"windows-latest\",\"rid\":\"win-x64\"},{\"os\":\"ubuntu-latest\",\"rid\":\"linux-x64\"}]'", $"inputs.target == 'windows-linux' && '{allMatrix}'", StringComparison.Ordinal), "windows-linux"));
        foreach (var guard in new[]
        {
            "if ($target -eq 'linux' -and $os -ne 'ubuntu-latest') { return 'skipped' }",
            "if ($target -eq 'windows-linux' -and $os -eq 'macos-latest') { return 'skipped' }",
        })
            Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(workflow.Replace(guard, "# guard removed", StringComparison.Ordinal), "all"));
        foreach (var target in new[] { "all", "windows", "linux", "windows-linux" })
            Assert.Throws<InvalidDataException>(() => ValidateDispatchSelection(workflow.Replace(
                "if ([string]::IsNullOrWhiteSpace($value)) { return $aggregateRaw }",
                "if ([string]::IsNullOrWhiteSpace($value)) { return 'success' }", StringComparison.Ordinal), target));
    }

    [Fact]
    public void A4_WorkflowCollectorNormalizesSyntheticMatrixFixture()
    {
        var raw = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["windows-latest"] = "success",
            ["macos-latest"] = "failure",
            ["ubuntu-latest"] = "skipped",
        };
        var records = NormalizeSyntheticConclusions(raw);
        Assert.Equal(3, records.Count);
        Assert.Equal("success", records["windows-latest"]);
        Assert.Equal("failure", records["macos-latest"]);
        Assert.Equal("not-run", records["ubuntu-latest"]);
        Assert.Contains("failure", records.Values, StringComparer.Ordinal);

        raw["macos-latest"] = "cancelled";
        records = NormalizeSyntheticConclusions(raw);
        Assert.Equal("cancelled", records["macos-latest"]);
        raw["macos-latest"] = "unexpected";
        records = NormalizeSyntheticConclusions(raw);
        Assert.Equal("not-run", records["macos-latest"]);
    }

    [Fact]
    public void A4_PrepareScriptIsolatesFeedsCachesAndVerifiesArchiveProvenance()
    {
        var script = Read("eng/prepare-desktop-probe.ps1");
        ValidatePrepareIsolation(script);

        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("--no-cache", "", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("$env:DOTNET_CLI_HOME = $isolatedDotNetHome", "", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'", "", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath", "", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace(".nupkg.metadata", ".metadata-omitted", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("Get-FileHash -LiteralPath $cachedArchive", "Get-FileHash -LiteralPath $archivePath", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("<package pattern=\"Mosaica.*\" />", "<package pattern=\"*\" />", StringComparison.Ordinal)));
        var pack = Read("eng/s7b-pack.ps1");
        ValidateSharedPack(pack);
        Assert.Throws<InvalidDataException>(() => ValidateSharedPack(pack.Replace("-p:RepositoryCommit=$head", "-p:RepositoryCommit=unknown", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateSharedPack(pack.Replace("'restore', $project", "'build', $project", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("cacheRoot = $sourceCache", "cacheRoot = Get-CacheRoot", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("nuget.org-preseed", "mosaica-only", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("expectedPackageFiles", "seedPackageFilesOmitted", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("Get-RestoreSourceValues", "Get-RestoreSourceValuesMissing", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("$expectedRestoreSources", "$expectedRestoreSourcesMissing", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("if ($unexpectedNetworkSources.Count -gt 0)", "if ($false)", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("Get-RestoreSourceComparer", "Get-RestoreSourceComparerMissing", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("Test-RestoreSourceNetwork", "Test-RestoreSourceNetworkMissing", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("if (-not [String]::IsNullOrEmpty($uri.UserInfo)) { return $true }", "if ($false) { return $true }", StringComparison.Ordinal)));
    }

    [Fact]
    public void A4_OnlyIsolatedConsumerRestoreAndBuildDisableImplicitLibraryPacks()
    {
        var script = Read("eng/prepare-desktop-probe.ps1");
        ValidateImplicitLibraryPacksBoundary(script);

        const string option = "'-p:DisableImplicitLibraryPacksFolder=true', ";
        foreach (var command in new[] { "restore", "build" })
        {
            var call = Regex.Match(script, $@"Invoke-DotNet @\('{command}', \$consumerProject,[^\r\n]*").Value;
            Assert.NotEmpty(call);
            Assert.Contains(option, call);
            Assert.Throws<InvalidDataException>(() => ValidateImplicitLibraryPacksBoundary(
                script.Replace(call, call.Replace(option, "", StringComparison.Ordinal), StringComparison.Ordinal)));
            Assert.Throws<InvalidDataException>(() => ValidateImplicitLibraryPacksBoundary(
                script.Replace(call, call.Replace("Folder=true", "Folder=false", StringComparison.Ordinal), StringComparison.Ordinal)));
            Assert.Throws<InvalidDataException>(() => ValidateImplicitLibraryPacksBoundary(
                script.Replace(call, call.Replace(option, "", StringComparison.Ordinal), StringComparison.Ordinal)
                    .Replace("'restore', $seedProjectFile, ", "'restore', $seedProjectFile, " + option, StringComparison.Ordinal)));
        }
        Assert.Throws<InvalidDataException>(() => ValidateImplicitLibraryPacksBoundary(
            script.Replace("'restore', $seedProjectFile, ", "'restore', $seedProjectFile, " + option, StringComparison.Ordinal)));
    }

    [Fact]
    public void A4_RestoreSourceFixtureNormalizesWindowsFormsAndRejectsUnsafeSources()
    {
        const string local = @"C:\agent\_work\mosaica-local";
        const string external = @"C:\agent\_work\external-seed";

        ValidateRestoreSourcesFixture(
            ["c:/agent/_work/mosaica-local/", "file:///C:/agent/_work/external-seed/"],
            local,
            external,
            windowsPathComparison: true);

        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, @"C:\agent\_work\third-feed"],
            local,
            external));
        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "https://api.nuget.org/v3/index.json"],
            local,
            external));
        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "file:///C:/agent/_work/external-seed/"],
            local,
            external));
        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [@"C:\agent\_work\mosaica-local\..\mosaica-local", external],
            local,
            external));
        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "https://user:secret@example.invalid/feed"],
            local,
            external));

        var sftpCredential = Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "sftp://user:secret@example.invalid/feed"],
            local,
            external));
        Assert.DoesNotContain("secret", sftpCredential.Message, StringComparison.Ordinal);

        var malformedCredential = Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "sftp://user:secret@["],
            local,
            external));
        Assert.DoesNotContain("secret", malformedCredential.Message, StringComparison.Ordinal);

        var opaqueCredential = Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "sftp:user:secret@example.invalid/feed"],
            local,
            external));
        Assert.DoesNotContain("secret", opaqueCredential.Message, StringComparison.Ordinal);

        var opaqueCredentialless = Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "sftp:opaque@example.invalid/feed"],
            local,
            external));
        Assert.DoesNotContain("opaque@example.invalid", opaqueCredentialless.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            [local, external, "sftp://example.invalid/feed"],
            local,
            external));
    }

    [Fact]
    public void A4_RestoreSourceFixtureUsesOsAwareCaseComparers()
    {
        const string local = "/tmp/mosaica-local";
        const string external = "/tmp/external-seed";
        var caseVariant = new[] { "/tmp/Mosaica-Local", external };

        ValidateRestoreSourcesFixture(caseVariant, local, external, windowsPathComparison: true);
        Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(
            caseVariant,
            local,
            external,
            windowsPathComparison: false));

        var hostUsesWindowsComparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (hostUsesWindowsComparison)
        {
            ValidateRestoreSourcesFixture(caseVariant, local, external);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => ValidateRestoreSourcesFixture(caseVariant, local, external));
        }
    }

    [Fact]
    public void A4_PackageOnlyHarnessHasNoRepositoryEscapeOrTestSeam()
    {
        var project = Read("eng/fixtures/s7b-consumer/PackageOnlyConsumer.csproj");
        var program = Read("eng/fixtures/s7b-consumer/Program.cs");
        ValidatePackageOnlyProject(project, program);
        var xaml = Read("eng/fixtures/s7b-consumer/ProbeWindow.axaml");
        Require(xaml, "<mosaica:MapControl");
        var sourceHarness = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Mosaica.UI.Avalonia.RuntimeHarness.csproj");
        Assert.Contains("<ProjectReference ", sourceHarness, StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageReference ", sourceHarness, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("<IsPackable>false</IsPackable>", "<IsPackable>true</IsPackable>", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("Version=\"[0.1.0-preview.1]\"", "Version=\"[0.1.0-preview.2]\"", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project + "<ProjectReference Include=\"..\\..\\src\\Mosaica.Core\\Mosaica.Core.csproj\" />", program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project, program + "typeof(object).GetType(); System.Reflection.BindingFlags.Public;"));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("Include=\"Mosaica.Avalonia\"", "Include=\"Mosaica.UI.Avalonia\"", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("</ItemGroup>", "<PackageReference Include=\"Mosaica\" Version=\"[0.1.0-preview.1]\" /></ItemGroup>", StringComparison.Ordinal), program));
    }

    [Fact]
    public void A4_RuntimeRecordRequiresActualWindowPresentationAndInputObservations()
    {
        var program = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Program.cs");
        ValidateRuntimeObservation(program);

        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("RenderTargetBitmap", "SyntheticBitmap", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("NonBackgroundPixels", "RemovedPixels", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("2.5", "2", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("await _map.DisposeAsync();", "cleanupCompleted = true;", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("ReplaceOverlaysAndCaptureAsync(model, \"marker\", [marker], presentation)", "CaptureFrame()", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("_map.AttributionDisplayMode = AttributionDisplayMode.HostProvided;", "// attribution mode omitted", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("tracker.CallbackCount > beforeCallbacks", "false", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("tracker.LastSequence > beforeSequence", "true", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("model.SetCamera(nudgedCamera);", "// nudge omitted", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateRuntimeObservation(program.Replace("await Task.Delay(75).ConfigureAwait(true);", "// fixed delay omitted", StringComparison.Ordinal)));
    }

    [Fact]
    public void A3_PublicationBoundaryRejectsPublishPushUploadAndSecrets()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        var script = Read("eng/prepare-desktop-probe.ps1");
        var project = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Mosaica.UI.Avalonia.RuntimeHarness.csproj");
        ValidateNoPublication(workflow, script, project);

        Assert.Throws<InvalidDataException>(() => ValidateNoPublication(workflow + "dotnet nuget push package.nupkg", script, project));
        Assert.Throws<InvalidDataException>(() => ValidateNoPublication(workflow + "uses: actions/upload-artifact@v4", script, project));
        Assert.Throws<InvalidDataException>(() => ValidateNoPublication(workflow, script + "git commit -m probe", project));
        Assert.Throws<InvalidDataException>(() => ValidateNoPublication(workflow, script, project + "<IsPackable>true</IsPackable>"));
    }

    [Fact]
    public void A5_FrameworkDependentPublishChecksNativeAssetsAndKeepsTrimAotUntested()
    {
        var script = Read("eng/prepare-desktop-probe.ps1");
        ValidateNativeContract(script);

        Assert.Throws<InvalidDataException>(() => ValidateNativeContract(script.Replace("'false'", "'true'", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateNativeContract(script.Replace("trimming = 'not-tested'", "trimming = 'passed'", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateNativeContract(script.Replace("nativeAot = 'not-tested'", "nativeAot = 'passed'", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateNativeContract(script + "<PublishTrimmed>true</PublishTrimmed>"));
    }

    [Fact]
    public void A5_NativeDepsFixtureRequiresRidNativeFilesAndRejectsManagedOnlyOrMissing()
    {
        const string fixture = "{\"runtimeTarget\":{\"name\":\"net10.0/win-x64\"},\"targets\":{\"net10.0/win-x64\":{\"Avalonia.Skia/11.3.2\":{\"runtime\":{}},\"SkiaSharp.NativeAssets.Win32/3.119.1\":{\"native\":{\"runtimes/win-x64/native/libSkiaSharp.dll\":{}}}}}}";
        ValidateNativeDepsFixture(fixture, "win-x64", ["libSkiaSharp.dll"]);
        Assert.Throws<InvalidDataException>(() => ValidateNativeDepsFixture(fixture, "linux-x64", ["libSkiaSharp.dll"]));
        Assert.Throws<InvalidDataException>(() => ValidateNativeDepsFixture(fixture.Replace("\"native\":{\"runtimes/win-x64/native/libSkiaSharp.dll\":{}}", "\"runtime\":{\"libSkiaSharp.dll\":{}}", StringComparison.Ordinal), "win-x64", ["libSkiaSharp.dll"]));
        Assert.Throws<InvalidDataException>(() => ValidateNativeDepsFixture(fixture, "win-x64", Array.Empty<string>()));

        const string osxFixture = "{\"runtimeTarget\":{\"name\":\"net10.0/osx-arm64\"},\"targets\":{\"net10.0/osx-arm64\":{\"Avalonia.Skia/12.1.1\":{\"runtime\":{}},\"SkiaSharp.NativeAssets.macOS/3.119.4\":{\"native\":{\"runtimes/osx/native/libSkiaSharp.dylib\":{}}}}}}";
        ValidateNativeDepsFixture(osxFixture, "osx-arm64", ["libSkiaSharp.dylib"]);
        var osxX64Only = osxFixture.Replace("runtimes/osx/native", "runtimes/osx-x64/native", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => ValidateNativeDepsFixture(osxX64Only, "osx-arm64", ["libSkiaSharp.dylib"]));
        var otherPlatform = osxFixture.Replace("runtimes/osx/native", "runtimes/linux-x64/native", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => ValidateNativeDepsFixture(otherPlatform, "osx-arm64", ["libSkiaSharp.dylib"]));
    }

    [Fact]
    public void A5_PreseedClosureFixtureRequiresFreshSourceCacheAndRuntimePack()
    {
        var sourceCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Avalonia/12.1.1"] = "preseed",
            ["SkiaSharp/3.119.4"] = "preseed",
            ["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"] = "preseed",
        };
        var externalSeed = new Dictionary<string, string>(sourceCache, StringComparer.OrdinalIgnoreCase);
        var seedLibraries = new[]
        {
            "Avalonia/12.1.1",
            "SkiaSharp/3.119.4",
            "Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12",
        };
        ValidatePreseedClosureFixture(sourceCache, externalSeed, seedLibraries, "osx-arm64", ["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"]);

        sourceCache.Remove("Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12");
        Assert.Throws<InvalidDataException>(() => ValidatePreseedClosureFixture(sourceCache, externalSeed, seedLibraries, "osx-arm64", ["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"]));
        sourceCache["Microsoft.NETCore.App.Runtime.win-x64/10.0.12"] = "preseed";
        Assert.Throws<InvalidDataException>(() => ValidatePreseedClosureFixture(sourceCache, externalSeed, seedLibraries, "osx-arm64", ["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"]));
        sourceCache["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"] = "preseed";
        var installedVersionMutation = seedLibraries.Select(static value => value.Replace("10.0.12", "10.0.8", StringComparison.Ordinal)).ToArray();
        Assert.Throws<InvalidDataException>(() => ValidatePreseedClosureFixture(sourceCache, externalSeed, installedVersionMutation, "osx-arm64", ["Microsoft.NETCore.App.Runtime.osx-arm64/10.0.12"]));
    }

    [Fact]
    public void A4_TempRootCleanupIsScopedAndAlwaysRuns()
    {
        var script = Read("eng/prepare-desktop-probe.ps1");
        ValidateCleanup(script);
        Assert.Throws<InvalidDataException>(() => ValidateCleanup(script.Replace("finally {", "{", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateCleanup(script.Replace("Remove-Item -LiteralPath $probeRoot -Recurse -Force", "Remove-Item -LiteralPath $repositoryRoot -Recurse -Force", StringComparison.Ordinal)));
    }

    private static string Read(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
        {
            directory = directory.Parent;
        }

        if (directory is null) throw new DirectoryNotFoundException("Mosaica repository root was not found.");
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }

    private static void ValidateWorkflow(string value)
    {
        Require(value, "windows-latest");
        Require(value, "macos-latest");
        Require(value, "ubuntu-latest");
        Require(value, "fail-fast: false");
        ValidateRequiredProbe(value, "Run package-only desktop probe", "package-probe",
            "prepare-desktop-probe.ps1", "packageArgs");
        ValidateRequiredProbe(value, "Run source-only synthetic map rendering probe", "render-probe",
            "run-desktop-render-probe.ps1", "renderArgs");
        var capture = Regex.Match(value, @"(?ms)^      - name: Capture raw OS conclusion\r?\n(?<body>.*?)(?=^  desktop-conclusions:)");
        var captureBody = capture.Groups["body"].Value;
        Require(captureBody, "if: always()");
        Require(captureBody, "$packageOutcome = '${{ steps.package-probe.outcome }}'");
        Require(captureBody, "$renderOutcome = '${{ steps.render-probe.outcome }}'");
        Require(captureBody, "$requiredProbeMissing = $conclusion -eq 'success' -and ($packageOutcome -ne 'success' -or $renderOutcome -ne 'success')");
        Require(captureBody, "if ($requiredProbeMissing) { $conclusion = 'failure' }");
        Require(captureBody, "if ($requiredProbeMissing) { throw ");
        Require(value, "timeout-minutes: 10");
        Require(value, "outputs:");
        Require(value, "windows: ${{ steps.capture-conclusion.outputs.windows }}");
        Require(value, "macos: ${{ steps.capture-conclusion.outputs.macos }}");
        Require(value, "ubuntu: ${{ steps.capture-conclusion.outputs.ubuntu }}");
        Require(value, "id: capture-conclusion");
        Require(value, "'${{ job.status }}'");
        Require(value, "GITHUB_OUTPUT");
        Require(value, "desktop-conclusions:");
        Require(value, "needs: desktop");
        Require(value, "if: always()");
        Require(value, "Normalize-Conclusion");
        Require(value, "'success' { return 'success' }");
        Require(value, "'failure' { return 'failure' }");
        Require(value, "'cancelled' { return 'cancelled' }");
        Require(value, "'skipped' { return 'not-run' }");
        Require(value, "default { return 'not-run' }");
        Require(value, "'${{ needs.desktop.outputs.windows }}'");
        Require(value, "'${{ needs.desktop.outputs.macos }}'");
        Require(value, "'${{ needs.desktop.outputs.ubuntu }}'");
        Require(value, "$aggregateRaw = '${{ needs.desktop.result }}'");
        Require(value, "Resolve-Raw");
        Require(value, "desktop-os=$($record.os) raw=$($record.raw) conclusion=$($record.conclusion)");
        Require(value, "windows-latest'; raw");
        Require(value, "macos-latest'; raw");
        Require(value, "ubuntu-latest'; raw");
        Require(value, "if ($record.conclusion -eq 'failure')");
        Require(value, "if ((Normalize-Conclusion $aggregateRaw) -eq 'failure') { $failed = $true }");
        Require(value, "if ($failed) { throw");
        ValidateMatrixPairs(value);
        if (value.Contains("RuntimeIdentifier osx-x64", StringComparison.Ordinal))
            throw new InvalidDataException("macOS must use the arm64 matrix RID");
        if (Regex.IsMatch(value, "(?i)(nuget\\s+push|upload-artifact|git\\s+(?:commit|push|tag)|secret|credential)"))
            throw new InvalidDataException("workflow has an external publication boundary");
        ValidateDispatchSelection(value, "all");
    }

    private static void ValidateRequiredProbe(string workflow, string title, string id, string script, string arguments)
    {
        var steps = Regex.Matches(workflow, $@"(?ms)^      - name: {Regex.Escape(title)}\r?\n(?<body>.*?)(?=^      - name:)");
        if (steps.Count != 1)
            throw new InvalidDataException($"expected one required {id} step");
        var body = steps[0].Groups["body"].Value;
        Require(body, $"        id: {id}");
        if (Regex.IsMatch(body, @"(?m)^        (?:if:|continue-on-error:)"))
            throw new InvalidDataException($"required {id} step can be skipped or ignored");
        Require(body, "RuntimeIdentifier = '${{ matrix.rid }}'");
        Require(body, $"if ('${{{{ matrix.os }}}}' -eq 'ubuntu-latest') {{ ${arguments}.UseXvfb = $true }}");
        Require(body, $"& ./eng/{script} @{arguments}");
    }

    private static void ValidateMatrixPairs(string value)
    {
        var allPairs = ParseDispatchMatrix(value, "all");
        if (allPairs.Count != 3) throw new InvalidDataException("desktop matrix must contain exactly three OS/RID pairs");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["windows-latest"] = "win-x64",
            ["macos-latest"] = "osx-arm64",
            ["ubuntu-latest"] = "linux-x64",
        };
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in allPairs)
        {
            if (!actual.TryAdd(pair.Os, pair.Rid)) throw new InvalidDataException("desktop matrix contains a duplicate OS");
        }
        if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var rid) || !string.Equals(rid, pair.Value, StringComparison.Ordinal)))
            throw new InvalidDataException("desktop matrix OS/RID pairs do not match the canonical host mapping");
    }

    private static void ValidateDispatchSelection(string value, string target)
    {
        const string expressionPrefix = "$" + "{{";
        const string expressionSuffix = "}}";
        if (target is not ("all" or "windows" or "linux" or "windows-linux"))
            throw new InvalidDataException("unsupported workflow dispatch target fixture");
        Require(value, "workflow_dispatch:");
        Require(value, "target:");
        Require(value, "default: all");
        Require(value, "type: choice");
        Require(value, "- all");
        Require(value, "- windows");
        Require(value, "- linux");
        Require(value, "- windows-linux");
        Require(value, "runs-on: " + expressionPrefix + " matrix.os " + expressionSuffix);
        Require(value, "runs-on: " + expressionPrefix + " inputs.target == 'windows' && 'windows-latest' || 'ubuntu-latest' " + expressionSuffix);
        if (Regex.IsMatch(value, @"(?m)^\s*runs-on:\s*ubuntu-latest\s*$"))
            throw new InvalidDataException("Windows-only dispatch still starts an unconditional Ubuntu runner");

        var windowsPairs = ParseDispatchMatrix(value, "windows");
        var allPairs = ParseDispatchMatrix(value, "all");
        ValidateExactDispatchPairs(windowsPairs, [("windows-latest", "win-x64")], "Windows-only");
        ValidateExactDispatchPairs(ParseDispatchMatrix(value, "linux"), [("ubuntu-latest", "linux-x64")], "Linux-only");
        ValidateExactDispatchPairs(ParseDispatchMatrix(value, "windows-linux"),
            [("windows-latest", "win-x64"), ("ubuntu-latest", "linux-x64")], "Windows+Linux");
        ValidateExactDispatchPairs(
            allPairs,
            [("windows-latest", "win-x64"), ("macos-latest", "osx-arm64"), ("ubuntu-latest", "linux-x64")],
            "all");

        Require(value, "$target = '" + expressionPrefix + " inputs.target " + expressionSuffix + "'");
        Require(value, "if ([string]::IsNullOrWhiteSpace($target)) { $target = 'all' }");
        Require(value, "function Resolve-Raw([string] $value, [string] $os)");
        Require(value, "if ($target -eq 'windows' -and $os -ne 'windows-latest') { return 'skipped' }");
        Require(value, "if ($target -eq 'linux' -and $os -ne 'ubuntu-latest') { return 'skipped' }");
        Require(value, "if ($target -eq 'windows-linux' -and $os -eq 'macos-latest') { return 'skipped' }");
        Require(value, "if ((Normalize-Conclusion $aggregateRaw) -eq 'failure') { $failed = $true }");
        Require(value, "$windowsRaw = Resolve-Raw '" + expressionPrefix + " needs.desktop.outputs.windows " + expressionSuffix + "' 'windows-latest'");
        Require(value, "$macosRaw = Resolve-Raw '" + expressionPrefix + " needs.desktop.outputs.macos " + expressionSuffix + "' 'macos-latest'");
        Require(value, "$ubuntuRaw = Resolve-Raw '" + expressionPrefix + " needs.desktop.outputs.ubuntu " + expressionSuffix + "' 'ubuntu-latest'");
        var emptyIndex = value.IndexOf("if ([string]::IsNullOrWhiteSpace($value)) { return $aggregateRaw }", StringComparison.Ordinal);
        foreach (var selection in new[] { "windows", "linux", "windows-linux" })
        {
            var targetIndex = value.IndexOf($"if ($target -eq '{selection}' -and", StringComparison.Ordinal);
            if (targetIndex < 0 || emptyIndex < 0 || targetIndex > emptyIndex)
                throw new InvalidDataException("unselected OS not-run normalization occurs after aggregate fallback");
        }

        var selected = ParseDispatchMatrix(value, target).Select(pair => pair.Os).ToHashSet(StringComparer.Ordinal);
        foreach (var aggregate in new[] { "success", "failure" })
        {
            // Missing selected child outputs must retain aggregate failure;
            // missing unselected child outputs are always not-run.
            var raw = new[] { "windows-latest", "macos-latest", "ubuntu-latest" }
                .ToDictionary(os => os, os => selected.Contains(os) ? aggregate : "skipped", StringComparer.Ordinal);
            var records = NormalizeSyntheticConclusions(raw);
            foreach (var os in raw.Keys)
                if (records[os] != (selected.Contains(os) ? aggregate : "not-run"))
                    throw new InvalidDataException("collector fixture lost selection or aggregate result");
        }
    }

    private static List<(string Os, string Rid)> ParseDispatchMatrix(string value, string target)
    {
        var match = Regex.Match(
            value,
            @"include:\s*\$\{\{\s*fromJSON\(inputs\.target\s*==\s*'windows'\s*&&\s*'(?<windows>\[[^']*\])'\s*\|\|\s*inputs\.target\s*==\s*'linux'\s*&&\s*'(?<linux>\[[^']*\])'\s*\|\|\s*inputs\.target\s*==\s*'windows-linux'\s*&&\s*'(?<windowsLinux>\[[^']*\])'\s*\|\|\s*'(?<all>\[[^']*\])'\)\s*\}\}",
            RegexOptions.CultureInvariant);
        if (!match.Success) throw new InvalidDataException("workflow dispatch matrix expression is missing");
        var json = match.Groups[target == "windows-linux" ? "windowsLinux" : target].Value;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("workflow dispatch matrix is not an array");
        var pairs = new List<(string Os, string Rid)>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("os", out var osElement)
                || !item.TryGetProperty("rid", out var ridElement)
                || osElement.ValueKind != JsonValueKind.String
                || ridElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("workflow dispatch matrix pair is malformed");
            pairs.Add((osElement.GetString()!, ridElement.GetString()!));
        }
        return pairs;
    }

    private static void ValidateExactDispatchPairs(
        IReadOnlyList<(string Os, string Rid)> actual,
        IReadOnlyList<(string Os, string Rid)> expected,
        string label)
    {
        if (actual.Count != expected.Count)
            throw new InvalidDataException($"{label} dispatch matrix has an unexpected pair count");
        for (var index = 0; index < expected.Count; index++)
        {
            if (!string.Equals(actual[index].Os, expected[index].Os, StringComparison.Ordinal)
                || !string.Equals(actual[index].Rid, expected[index].Rid, StringComparison.Ordinal))
                throw new InvalidDataException($"{label} dispatch matrix is not the canonical OS/RID set");
        }
    }

    private static void ValidateImplicitLibraryPacksBoundary(string value)
    {
        var calls = Regex.Matches(value, @"Invoke-DotNet\s+@\((?<args>[^)]*)\)");
        var consumers = 0;
        foreach (Match call in calls)
        {
            var args = Regex.Matches(call.Groups["args"].Value, @"'(?<literal>[^']*)'|(?<variable>\$\w+)|""[^""]*""")
                .Select(token => token.Value).ToArray();
            var isConsumer = args.Length >= 2 && args[1] == "$consumerProject"
                && args[0] is "'restore'" or "'build'";
            var options = args.Where(arg => arg.Contains("DisableImplicitLibraryPacksFolder", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (isConsumer)
            {
                consumers++;
                if (options.Length != 1 || options[0] != "'-p:DisableImplicitLibraryPacksFolder=true'")
                    throw new InvalidDataException("isolated consumer restore/build must each disable the implicit library-packs source");
            }
            else if (options.Length != 0)
                throw new InvalidDataException("implicit library-packs suppression must not change preseed, pack, or publish");
        }
        if (consumers != 2)
            throw new InvalidDataException("expected one isolated consumer restore and one build");
    }

    private static void ValidatePrepareIsolation(string value)
    {
        Require(value, "mosaica-local");
        Require(value, "external-seed");
        Require(value, "<clear />");
        Require(value, "<package pattern=\"Mosaica.*\" />");
        Require(value, "<package pattern=\"Mosaica\" />");
        Require(value, "<package pattern=\"*\" />");
        Require(value, "--configfile");
        Require(value, "--packages");
        Require(value, "--no-cache");
        Require(value, "source-cache");
        Require(value, "external-preseed");
        Require(value, "preseedSource = 'https://api.nuget.org/v3/index.json'");
        Require(value, "$seedConfigPath");
        Require(value, "nuget.org-preseed");
        Require(value, "preseedConfig");
        Require(value, "seedProjectFile");
        Require(value, "Copy-Item -LiteralPath (Join-Path $harnessSource $harnessProjectName)");
        Require(value, "'--configfile', $seedConfigPath");
        Require(value, "'--packages', $sourceCache");
        Require(value, "seedAssetsPath");
        Require(value, "seedLibraries");
        Require(value, "seedNuGetCachePath");
        Require(value, "expectedPackageFiles");
        Require(value, "runtimePackLibraries");
        Require(value, "runtimePackSpecs");
        Require(value, "preseedRuntimePackCount");
        Require(value, "preseedRuntimePacks");
        Require(value, "offlineRestore = 'exact-two-feeds-no-cache'");
        Require(value, "Normalize-RestoreSource");
        Require(value, "Get-RestoreSourceValues");
        Require(value, "Get-RestoreSourceComparer");
        Require(value, "Test-RestoreSourceCredential");
        Require(value, "Test-RestoreSourceNetwork");
        Require(value, "Format-RestoreSourceForDiagnostic");
        Require(value, "Join-RestoreSourceDiagnostics");
        Require(value, "Runtime.InteropServices.RuntimeInformation");
        Require(value, "Runtime.InteropServices.OSPlatform");
        Require(value, "StringComparer]::OrdinalIgnoreCase");
        Require(value, "StringComparer]::Ordinal");
        Require(value, "UriKind]::Absolute");
        Require(value, "if (-not [String]::IsNullOrEmpty($uri.UserInfo)) { return $true }");
        Require(value, "if (-not $uri.IsFile -and $candidate -match");
        Require(value, "if ($uri.IsFile -or $candidate -match");
        Require(value, "return \"$($uri.Scheme):<redacted>\"");
        Require(value, "<redacted-authority>");
        Require(value, "$normalizedRestoreSources");
        Require(value, "$expectedRestoreSources");
        Require(value, "$credentialSources");
        Require(value, "$unexpectedNetworkSources");
        Require(value, "$missingSources");
        Require(value, "$extraSources");
        Require(value, "$restoreSourcesObserved");
        Require(value, "actual=$(Join-RestoreSourceDiagnostics $restoreSources)");
        Require(value, "normalized=$($normalizedRestoreSources -join ' | ')");
        Require(value, "expected=$($expectedRestoreSources -join ' | ')");
        Require(value, "if ($unexpectedNetworkSources.Count -gt 0)");
        Require(value, "if ($normalizedRestoreSources.Count -ne 2");
        if (value.Contains("Get-RestoreSourceValuesMissing", StringComparison.Ordinal)
            || value.Contains("$expectedRestoreSourcesMissing", StringComparison.Ordinal)
            || value.Contains("Get-RestoreSourceComparerMissing", StringComparison.Ordinal)
            || value.Contains("Test-RestoreSourceNetworkMissing", StringComparison.Ordinal))
        {
            throw new InvalidDataException("restore source identity helper was mutated");
        }
        Require(value, "fresh-job-owned-source-cache");
        Require(value, "evaluated runtime pack");
        Require(value, "cacheRoot = $sourceCache");
        Require(value, "$env:USERPROFILE = $isolatedProfile");
        Require(value, "$env:DOTNET_CLI_HOME = $isolatedDotNetHome");
        Require(value, "$originalAddGlobalToolsToPath = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH");
        const string disablePathRegistration = "$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'";
        const string restorePathRegistration = "$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath";
        var normalized = value.ReplaceLineEndings("\n");
        Require(normalized, "$env:DOTNET_CLI_HOME = $seedDotNetHome\n    " + disablePathRegistration);
        Require(normalized, "$env:DOTNET_CLI_HOME = $isolatedDotNetHome\n    " + disablePathRegistration);
        Require(normalized, "$env:DOTNET_CLI_HOME = $originalDotNetHome\n        " + restorePathRegistration);
        Require(normalized, "$env:DOTNET_CLI_HOME = $originalDotNetHome\n    " + restorePathRegistration);
        Require(value, "$env:NUGET_PACKAGES = $globalPackages");
        Require(value, "$env:APPDATA = $isolatedAppData");
        Require(value, "$env:LOCALAPPDATA = $isolatedAppData");
        Require(value, "rev-parse --verify HEAD");
        Require(value, "Invoke-MosaicaPackageBuild $packageSpecs $repositoryRoot $packScratch $version $head $releaseNotesUrl");
        Require(value, "repositoryHead = $head");
        Require(value, "Test-RuntimeIdentifierCompatible");
        Require(value, "PACKAGE_XAML_WINDOW_OK");
        Require(value, "PACKAGE_SKIA_NATIVE_PIXEL_OK");
        Require(value, "PACKAGE_PUBLIC_API_OK assemblies=14 exportedTypes=34");
        Require(value, "project.assets.json");
        Require(value, ".nupkg.metadata");
        Require(value, "Get-FileHash -LiteralPath $archivePath");
        Require(value, "Get-FileHash -LiteralPath $cachedArchive");
        Require(value, "mosaica-desktop-probe-");
        Require(value, "finally {");
        if (Regex.IsMatch(value, "(?i)RestoreFallbackFolders|/bin/|\\\\bin\\\\"))
            throw new InvalidDataException("package-only phase has an uncontrolled fallback");
        Require(value, "https://api.nuget.org/v3/index.json");
        if (value.Split("$preseedSource", StringSplitOptions.None).Length - 1 < 3)
            throw new InvalidDataException("network preseed source is not used by the dedicated seed phase");
        if (Regex.IsMatch(value, "(?i)--list-runtimes|runtimeVersion|runtimePackIds|PackageDownload"))
            throw new InvalidDataException("runtime pack versions were inferred or manually enumerated");
        if (value.Contains("$cacheRoot = Get-CacheRoot", StringComparison.Ordinal))
            throw new InvalidDataException("package-only phase fell back to the user cache");
    }

    private static void ValidateSharedPack(string value)
    {
        Require(value, "-p:RepositoryCommit=$head");
        var restore = value.IndexOf("'restore', $project", StringComparison.Ordinal);
        var pack = value.IndexOf("'pack', $project", StringComparison.Ordinal);
        if (restore < 0 || pack <= restore) throw new InvalidDataException("explicit restore must precede packaging");
    }

    private static void ValidateRestoreSourcesFixture(
        IReadOnlyCollection<string> actual,
        string local,
        string external,
        bool? windowsPathComparison = null)
    {
        var expected = new[]
        {
            NormalizeRestoreSourceFixture(local),
            NormalizeRestoreSourceFixture(external),
        };
        if (actual.Any(IsRestoreSourceCredential))
        {
            throw new InvalidDataException(
                "restore source credentials must be rejected. actual="
                + string.Join(" | ", actual.Select(FormatRestoreSourceFixtureForDiagnostic)));
        }
        if (actual.Any(IsRestoreNetworkSource))
        {
            throw new InvalidDataException(
                "restore network sources must be rejected. actual="
                + string.Join(" | ", actual.Select(FormatRestoreSourceFixtureForDiagnostic)));
        }

        var normalized = actual.Select(NormalizeRestoreSourceFixture).ToArray();
        var useWindowsComparison = windowsPathComparison
            ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var comparer = useWindowsComparison
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var normalizedSet = new HashSet<string>(normalized, comparer);
        var expectedSet = new HashSet<string>(expected, comparer);
        if (normalized.Length != 2
            || normalizedSet.Count != normalized.Length
            || expected.Any(value => !normalizedSet.Contains(value))
            || normalized.Any(value => !expectedSet.Contains(value)))
        {
            throw new InvalidDataException("restore sources do not equal the exact local and external feeds");
        }
    }

    private static bool IsRestoreSourceCredential(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        var candidate = source.Trim();
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo)) return true;
            return !uri.IsFile && Regex.IsMatch(candidate, @"(?i)^[a-z][a-z0-9+.-]*:[^/?#]*@");
        }
        return Regex.IsMatch(candidate, @"(?i)^[a-z][a-z0-9+.-]*:(?:\/\/)?[^/?#]*@");
    }

    private static bool IsRestoreNetworkSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        var candidate = source.Trim();
        if (Regex.IsMatch(candidate, @"(?i)nuget\.org")) return true;
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return !uri.IsFile && !Regex.IsMatch(candidate, @"(?i)^[A-Za-z]:[\\/]");
        if (Regex.IsMatch(candidate, @"(?i)^[a-z][a-z0-9+.-]*:\/\/")) return true;
        if (Regex.IsMatch(candidate, @"(?i)^[a-z][a-z0-9+.-]*:"))
            return !Regex.IsMatch(candidate, @"(?i)^[A-Za-z]:[\\/]");
        return false;
    }

    private static string FormatRestoreSourceFixtureForDiagnostic(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "<empty>";
        var candidate = Regex.Replace(source.Trim(), @"[\r\n\t]", " ");
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile || Regex.IsMatch(candidate, @"(?i)^[A-Za-z]:[\\/]" ))
            {
                if (Regex.IsMatch(candidate, @"(?i)^[a-z][a-z0-9+.-]*:\/\/"))
                {
                    var userInfo = string.IsNullOrWhiteSpace(uri.UserInfo) ? "" : "<redacted>@";
                    var host = string.IsNullOrWhiteSpace(uri.Host) ? "<invalid-host>" : uri.Host;
                    return $"{uri.Scheme}://{userInfo}{host}{uri.AbsolutePath}";
                }
                return candidate;
            }
            return $"{uri.Scheme}:<redacted>";
        }
        var schemeMatch = Regex.Match(candidate, @"(?i)^(?<scheme>[a-z][a-z0-9+.-]*):\/\/");
        if (schemeMatch.Success)
            return $"{schemeMatch.Groups["scheme"].Value}://<redacted-authority>";
        schemeMatch = Regex.Match(candidate, @"(?i)^(?<scheme>[a-z][a-z0-9+.-]*):");
        if (schemeMatch.Success && !Regex.IsMatch(candidate, @"(?i)^[A-Za-z]:[\\/]" ))
            return $"{schemeMatch.Groups["scheme"].Value}:<redacted>";
        return candidate;
    }

    private static string NormalizeRestoreSourceFixture(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidDataException("restore source is empty");
        var candidate = source.Trim();
        if (IsRestoreSourceCredential(candidate) || IsRestoreNetworkSource(candidate))
            throw new InvalidDataException("restore source is not a local feed");
        if (Regex.IsMatch(candidate, @"(?i)(?:^|[\\/])\.\.(?:[\\/]|$)"))
            throw new InvalidDataException("restore source contains path traversal");
        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || !uri.IsFile)
                throw new InvalidDataException("restore file URI is invalid");
            candidate = uri.LocalPath;
        }
        if (Regex.IsMatch(candidate, @"(?i)(?:^|[\\/])\.\.(?:[\\/]|$)"))
            throw new InvalidDataException("restore source contains path traversal");
        if (Regex.IsMatch(candidate, @"(?i)^/[A-Za-z]:[\\/]")) candidate = candidate[1..];
        candidate = candidate.Replace('\\', '/').TrimEnd('/');
        if (candidate.Length == 0) throw new InvalidDataException("restore source is empty");
        return candidate;
    }

    private static void ValidatePackageOnlyProject(string project, string sources)
    {
        if (Regex.IsMatch(project, "(?i)<\\s*ProjectReference\\b|<\\s*InternalsVisibleTo\\b"))
            throw new InvalidDataException("package-only project references repository internals");
        Require(project, "<IsPackable>false</IsPackable>");
        Require(project, "<IsPublishable>false</IsPublishable>");
        var references = Regex.Matches(project, "<PackageReference\\s+Include=\"([^\"]+)\"\\s+Version=\"([^\"]+)\"");
        if (references.Count != 1 || references[0].Groups[1].Value != "Mosaica.Avalonia" ||
            references[0].Groups[2].Value != "[0.1.0-preview.1]")
            throw new InvalidDataException("expected one exact Mosaica.Avalonia package root");
        if (Regex.IsMatch(sources, "(?i)BindingFlags|GetType\\s*\\(|<Compile\\s+Include=|CreatePresentationAdapter\\s*\\("))
            throw new InvalidDataException("package consumer uses a private access or source inclusion seam");
        foreach (var token in new[] { "SHA256.HashData", "assembly.Location", "ShippingAssembliesExposeOnlyApprovedTypes",
            "ShippingTypesExposeOnlyApprovedMembersAndSignatures", "PACKAGE_XAML_WINDOW_OK", "PACKAGE_SKIA_NATIVE_PIXEL_OK" })
            Require(sources, token);
    }

    private static void ValidateRuntimeObservation(string value)
    {
        foreach (var token in new[]
        {
            "CreatePresentationAdapter()", "VisualRoot", "RenderTargetBitmap", ".Render(this)",
            "SKBitmap.Decode", "NonBackgroundPixels", "CurrentAttribution", "MapMarker", "MapPolyline", "MapPolygon",
            "FrameInvalidated", "SetCamera(new MapCamera", "2.5", "CleanupCompleted", "_map.DisposeAsync()",
            "MOSAICA_DESKTOP_PROBE_RECORD", "WriteRecord(result)", "Errors: errors",
            "MarkerPixels", "PolylinePixels", "PolygonPixels", "AttributionRegionChangedPixels", "CameraFrameChangedPixels",
            "BeforePresentationCallbacks", "AfterPresentationCallbacks", "BeforePresentationSequence", "AfterPresentationSequence",
            "CountRegionDifferences", "ReplaceOverlaysAndCaptureAsync", "AttributionDisplayMode.HostProvided", "AttributionDisplayMode.Default",
            "IsMarkerPixel", "IsPolylinePixel", "IsPolygonPixel", "PresentationTracker", "OverlayCapture", "OverlayPresentationSample",
            "OverlayPresentations", "tracker.CallbackCount > beforeCallbacks", "tracker.LastSequence > beforeSequence",
            "var originalCamera = model.Snapshot.Camera", "model.SetCamera(nudgedCamera);", "RestoreCameraAsync",
            "overlayBaseCamera", "await Task.Delay(75).ConfigureAwait(true);",
            "markerCapture = await ReplaceOverlaysAndCaptureAsync(model, \"marker\", [marker], presentation)",
            "polylineCapture = await ReplaceOverlaysAndCaptureAsync(model, \"polyline\", [polyline], presentation)",
            "polygonCapture = await ReplaceOverlaysAndCaptureAsync(model, \"polygon\", [polygon], presentation)",
            "markerPixels > 0", "polylinePixels > 0", "polygonPixels > 0",
            "sample.AfterCallbacks > sample.BeforeCallbacks", "sample.AfterSequence > sample.BeforeSequence",
            "CaptureUntilOverlayAsync", "GetOverlayPixels",
        })
        {
            Require(value, token);
        }
        if (Regex.IsMatch(value, "(?i)fixed\\s+(?:success|passed)|success\\s*[:=]\\s*true"))
            throw new InvalidDataException("semantic result is self-declared");
    }

    private static void ValidateNoPublication(string workflow, string script, string project)
    {
        var combined = workflow + Environment.NewLine + script + Environment.NewLine + project;
        if (Regex.IsMatch(combined, "(?i)(nuget\\s+push|actions/upload-artifact|gh\\s+release|git\\s+(?:push|commit|tag)|\\$env:[A-Za-z0-9_]*(?:SECRET|TOKEN|PASSWORD|CREDENTIAL))"))
            throw new InvalidDataException("publication or credential operation is present");
        Require(project, "<IsPackable>false</IsPackable>");
        Require(project, "<IsPublishable>false</IsPublishable>");
        if (Regex.IsMatch(project, "(?i)<IsPackable>\\s*true\\s*</IsPackable>|<IsPublishable>\\s*true\\s*</IsPublishable>"))
            throw new InvalidDataException("harness publication flags are enabled");
    }

    private static void ValidateNativeContract(string value)
    {
        Require(value, "--runtime");
        Require(value, "--self-contained");
        Require(value, "'false'");
        Require(value, ".deps.json");
        Require(value, "ConvertFrom-Json");
        Require(value, "runtimeTarget.name");
        Require(value, "targets.PSObject.Properties[$runtimeTargetName]");
        Require(value, ".PSObject.Properties['native']");
        Require(value, "Get-ChildItem -LiteralPath $publish -File -Recurse");
        Require(value, "Test-Path -LiteralPath $publish");
        Require(value, "$RuntimeIdentifier");
        Require(value, "Get-NativeAssetRid");
        Require(value, "Test-NativeAssetRidCompatible");
        Require(value, "osx-arm64");
        Require(value, "osx");
        Require(value, "win-x64");
        Require(value, "linux-x64");
        Require(value, "AssetRid");
        Require(value, "nativeAssetFiles");
        Require(value, "Avalonia");
        Require(value, "SkiaSharp");
        Require(value, "trimming = 'not-tested'");
        Require(value, "nativeAot = 'not-tested'");
        if (Regex.IsMatch(value, "(?i)<PublishTrimmed>\\s*true|<PublishAot>\\s*true|PublishTrimmed\\s*[=:]>?\\s*true|PublishAot\\s*[=:]>?\\s*true|trimming\\s*=\\s*'passed'|nativeAot\\s*=\\s*'passed'"))
            throw new InvalidDataException("trim/AOT was claimed as tested");
    }

    private static void ValidateCleanup(string value)
    {
        Require(value, "try {");
        Require(value, "finally {");
        Require(value, "$probeRootCreated");
        Require(value, "Remove-Item -LiteralPath $probeRoot -Recurse -Force");
        if (value.Contains("Remove-Item -LiteralPath $repositoryRoot -Recurse -Force", StringComparison.Ordinal))
            throw new InvalidDataException("cleanup target escapes the job-owned temp root");
    }

    private static void Require(string value, string token)
    {
        if (!value.Contains(token, StringComparison.Ordinal))
            throw new InvalidDataException($"missing contract token: {token}");
    }

    private static Dictionary<string, string> NormalizeSyntheticConclusions(IReadOnlyDictionary<string, string> raw)
    {
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var os in new[] { "windows-latest", "macos-latest", "ubuntu-latest" })
        {
            var value = raw.TryGetValue(os, out var candidate) ? candidate : "not-run";
            records[os] = value switch
            {
                "success" => "success",
                "failure" => "failure",
                "cancelled" => "cancelled",
                "skipped" => "not-run",
                _ => "not-run",
            };
        }

        return records;
    }

    private static void ValidateNativeDepsFixture(string json, string runtimeIdentifier, IReadOnlyCollection<string> publishedFiles)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var targetName = root.GetProperty("runtimeTarget").GetProperty("name").GetString();
        if (string.IsNullOrWhiteSpace(targetName) || !targetName.EndsWith('/' + runtimeIdentifier, StringComparison.Ordinal))
            throw new InvalidDataException("fixture runtime target does not match requested RID");
        if (!root.GetProperty("targets").TryGetProperty(targetName, out var target))
            throw new InvalidDataException("fixture target missing");
        var sawAvalonia = false;
        var sawSkia = false;
        var nativeCount = 0;
        foreach (var library in target.EnumerateObject())
        {
            sawAvalonia |= library.Name.StartsWith("Avalonia.", StringComparison.Ordinal);
            sawSkia |= library.Name.Contains("SkiaSharp", StringComparison.Ordinal);
            if (!library.Value.TryGetProperty("native", out var native)) continue;
            foreach (var asset in native.EnumerateObject())
            {
                var match = Regex.Match(asset.Name, @"(?:^|/)runtimes/(?<rid>[^/]+)/native(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success || !IsNativeAssetRidCompatible(runtimeIdentifier, match.Groups["rid"].Value))
                    throw new InvalidDataException("fixture native asset RID mismatch");
                var leaf = asset.Name[(asset.Name.LastIndexOf('/') + 1)..];
                if (!publishedFiles.Contains(leaf, StringComparer.Ordinal))
                    throw new InvalidDataException("fixture native asset is not published");
                nativeCount++;
            }
        }

        if (!sawAvalonia || !sawSkia || nativeCount == 0) throw new InvalidDataException("fixture lacks required native runtime evidence");
    }

    private static bool IsNativeAssetRidCompatible(string requested, string assetRid)
    {
        var compatibility = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["osx-arm64"] = ["osx-arm64", "osx"],
            ["win-x64"] = ["win-x64"],
            ["linux-x64"] = ["linux-x64"],
        };
        return compatibility.TryGetValue(requested, out var allowed)
            ? allowed.Contains(assetRid, StringComparer.OrdinalIgnoreCase)
            : string.Equals(requested, assetRid, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidatePreseedClosureFixture(
        IReadOnlyDictionary<string, string> sourceCache,
        IReadOnlyDictionary<string, string> externalSeed,
        IReadOnlyCollection<string> seedLibraries,
        string runtimeIdentifier,
        IReadOnlyCollection<string> requiredRuntimeArchives)
    {
        if (sourceCache.Count == 0) throw new InvalidDataException("the source cache must be populated by preseed");
        if (seedLibraries.Count == 0) throw new InvalidDataException("the seed assets closure is empty");
        foreach (var library in seedLibraries)
        {
            if (!sourceCache.ContainsKey(library)) throw new InvalidDataException($"seed archive is missing: {library}");
        }
        foreach (var required in requiredRuntimeArchives)
        {
            if (!sourceCache.ContainsKey(required)) throw new InvalidDataException($"required runtime pack is missing: {required}");
            var separator = required.IndexOf('/');
            if (separator <= 0 || !required.StartsWith("Microsoft.NETCore.App.Runtime." + runtimeIdentifier + "/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("runtime pack identity is not exact for the requested RID");
            if (!seedLibraries.Contains(required, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("runtime pack is not present in the evaluated seed closure");
        }
        if (externalSeed.Count != seedLibraries.Count || externalSeed.Keys.Any(key => !seedLibraries.Contains(key, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("external-seed is not the evaluated source-cache closure");
        if (sourceCache.Keys.Any(key => key.Contains("user-cache", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("the preseed fixture used a user cache fallback");
    }
}
