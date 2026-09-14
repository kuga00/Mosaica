using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mosaica.Control.Tests;

/// <summary>
/// Small source-shape gates for the P8-5c-2 desktop evidence boundary.  The
/// runtime harness is intentionally package-only, so these checks live in the
/// existing lightweight contract-test assembly and do not become a harness
/// dependency.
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
    }

    [Fact]
    public void A4_WorkflowMatrixUsesExactOsRidPairs()
    {
        var workflow = Read(".github/workflows/release-readiness.yml");
        ValidateMatrixPairs(workflow);

        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("rid: osx-arm64", "rid: osx-x64", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("rid: linux-x64", "rid: win-x64", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidateMatrixPairs(workflow.Replace("- os: ubuntu-latest", "- os: windows-latest", StringComparison.Ordinal)));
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
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace(".nupkg.metadata", ".metadata-omitted", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("Get-FileHash -LiteralPath $cachedArchive", "Get-FileHash -LiteralPath $archivePath", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("<package pattern=\"Mosaica.*\" />", "<package pattern=\"*\" />", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("-p:RepositoryCommit=$head", "-p:RepositoryCommit=unknown", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("cacheRoot = $sourceCache", "cacheRoot = Get-CacheRoot", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("nuget.org-preseed", "mosaica-only", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ValidatePrepareIsolation(script.Replace("expectedPackageFiles", "seedPackageFilesOmitted", StringComparison.Ordinal)));
    }

    [Fact]
    public void A4_PackageOnlyHarnessHasNoRepositoryEscapeOrTestSeam()
    {
        var project = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Mosaica.UI.Avalonia.RuntimeHarness.csproj");
        var program = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Program.cs");
        var content = Read("tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/SyntheticMapContent.cs");
        ValidatePackageOnlyProject(project, program + Environment.NewLine + content);

        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("<IsPackable>false</IsPackable>", "<IsPackable>true</IsPackable>", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("Version=\"0.1.0-preview.1\"", "Version=\"0.1.0-preview.2\"", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project + "<ProjectReference Include=\"..\\..\\src\\Mosaica.Core\\Mosaica.Core.csproj\" />", program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project, program + "typeof(object).GetType(); System.Reflection.BindingFlags.Public;"));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("Include=\"Mosaica.PmTiles.Io\"", "Include=\"Mosaica.PmTiles.Http\"", StringComparison.Ordinal), program));
        Assert.Throws<InvalidDataException>(() => ValidatePackageOnlyProject(
            project.Replace("Include=\"Mosaica.PmTiles.Io\"", "Include=\"Mosaica.UI.Avalonia\"", StringComparison.Ordinal), program));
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
        if (value.Split("-RuntimeIdentifier '${{ matrix.rid }}'", StringSplitOptions.None).Length - 1 != 3)
            throw new InvalidDataException("each desktop OS must pass its matrix RID to prepare-desktop-probe");
        if (value.Contains("RuntimeIdentifier osx-x64", StringComparison.Ordinal))
            throw new InvalidDataException("macOS must use the arm64 matrix RID");
        if (Regex.IsMatch(value, "(?i)(nuget\\s+push|upload-artifact|git\\s+(?:commit|push|tag)|secret|credential)"))
            throw new InvalidDataException("workflow has an external publication boundary");
    }

    private static void ValidateMatrixPairs(string value)
    {
        var matches = Regex.Matches(
            value,
            @"-\s+os:\s*(?<os>[^\r\n]+)\r?\n\s+rid:\s*(?<rid>[^\r\n]+)",
            RegexOptions.CultureInvariant);
        if (matches.Count != 3) throw new InvalidDataException("desktop matrix must contain exactly three OS/RID pairs");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["windows-latest"] = "win-x64",
            ["macos-latest"] = "osx-arm64",
            ["ubuntu-latest"] = "linux-x64",
        };
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in matches)
        {
            var os = match.Groups["os"].Value.Trim();
            var rid = match.Groups["rid"].Value.Trim();
            if (!actual.TryAdd(os, rid)) throw new InvalidDataException("desktop matrix contains a duplicate OS");
        }
        if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var rid) || !string.Equals(rid, pair.Value, StringComparison.Ordinal)))
            throw new InvalidDataException("desktop matrix OS/RID pairs do not match the canonical host mapping");
    }

    private static void ValidatePrepareIsolation(string value)
    {
        Require(value, "mosaica-local");
        Require(value, "external-seed");
        Require(value, "<clear />");
        Require(value, "<package pattern=\"Mosaica.*\" />");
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
        Require(value, "fresh-job-owned-source-cache");
        Require(value, "evaluated runtime pack");
        Require(value, "cacheRoot = $sourceCache");
        Require(value, "$env:USERPROFILE = $isolatedProfile");
        Require(value, "$env:DOTNET_CLI_HOME = $isolatedDotNetHome");
        Require(value, "$env:NUGET_PACKAGES = $globalPackages");
        Require(value, "$env:APPDATA = $isolatedAppData");
        Require(value, "$env:LOCALAPPDATA = $isolatedAppData");
        Require(value, "rev-parse --verify HEAD");
        Require(value, "-p:RepositoryCommit=$head");
        Require(value, "repositoryHead = $head");
        Require(value, "Test-RuntimeIdentifierCompatible");
        Require(value, "record.RuntimeIdentifier");
        Require(value, "OverlayPresentations");
        Require(value, "AfterCallbacks");
        Require(value, "AfterSequence");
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

    private static void ValidatePackageOnlyProject(string project, string sources)
    {
        if (Regex.IsMatch(project, "(?i)<\\s*ProjectReference\\b|<\\s*InternalsVisibleTo\\b"))
            throw new InvalidDataException("package-only project references repository internals");
        Require(project, "<IsPackable>false</IsPackable>");
        Require(project, "<IsPublishable>false</IsPublishable>");
        var mosaicaReferences = Regex.Matches(project, "<PackageReference\\s+Include=\"(Mosaica\\.[^\"]+)\"\\s+Version=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        if (mosaicaReferences.Count != 5) throw new InvalidDataException("expected five exact Mosaica package roots");
        var expectedIds = new[]
        {
            "Mosaica.UI.Avalonia",
            "Mosaica.Control.Http",
            "Mosaica.Control.PmTiles",
            "Mosaica.PmTiles.Http",
            "Mosaica.PmTiles.Io",
        };
        var ids = mosaicaReferences.Select(match => match.Groups[1].Value).ToArray();
        if (!ids.SequenceEqual(expectedIds, StringComparer.Ordinal) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException("package-only project does not use the exact canonical Mosaica package ID set");
        foreach (Match match in mosaicaReferences)
        {
            if (!string.Equals(match.Groups[2].Value, "0.1.0-preview.1", StringComparison.Ordinal))
                throw new InvalidDataException("Mosaica package version is not fixed");
        }
        if (Regex.IsMatch(sources, "(?i)System\\.Reflection|BindingFlags|GetType\\s*\\(|<Compile\\s+Include="))
            throw new InvalidDataException("harness uses reflection or source inclusion");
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
