using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Mosaica.Packaging.Tests;

[Trait("Category", "P8Acceptance")]
public sealed partial class PackagingTests
{
    private static readonly TimeSpan CanonicalScriptWatchdog = TimeSpan.FromMinutes(8);


    [Fact]
    public void P8_5a_A1_PackableProjectSetIsExactlyTheReleaseCandidateManifest()
    {
        var root = RepoDirectory();
        string[] expected =
        [
            "packaging/Mosaica.Avalonia/Mosaica.Avalonia.Package.csproj",
            "packaging/Mosaica/Mosaica.Package.csproj",
        ];
        // The two new pack entry points must also be checked before their first commit.
        var projects = GitLines(root, "ls-files", "*.csproj").Concat(expected).Distinct(StringComparer.Ordinal);
        var packable = projects
            .Where(project => string.Equals(
                MsBuildEvaluation.Read(root, project, includeItems: false).RequiredProperty("IsPackable"),
                "true", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, packable);
    }

    [Fact]
    public void P8_5a_A2_CommonMetadataAndPackageInputsAreExplicit()
    {
        var props = File.ReadAllText(Repo("Directory.Build.props"));
        foreach (var token in new[]
        {
            "PackageVersion>0.1.0-preview.1<", "Authors>kuga00<", "PackageLicenseExpression>MIT<",
            "RepositoryUrl>https://github.com/kuga00/Mosaica<", "RepositoryType>git<",
            "PackageReadmeFile>README.md<", "IncludeSymbols>true<", "SymbolPackageFormat>snupkg<",
            "DebugType>portable<", "Deterministic>true<",
        })
            Assert.Contains(token, props, StringComparison.Ordinal);

        var targets = File.ReadAllText(Repo("Directory.Build.targets"));
        Assert.Contains("PackageReadmeFile>README.md<", props, StringComparison.Ordinal);
        Assert.Contains("PACKAGE_README.md", targets, StringComparison.Ordinal);
        Assert.Contains("LICENSE", targets, StringComparison.Ordinal);
        Assert.Contains("THIRD-PARTY-NOTICES.md", targets, StringComparison.Ordinal);
        foreach (var id in new[] { "Mosaica", "Mosaica.Avalonia" })
        {
            var project = File.ReadAllText(Repo($"packaging/{id}/{id}.Package.csproj"));
            Assert.Contains($"<PackageId>{id}</PackageId>", project, StringComparison.Ordinal);
            var topic = id == "Mosaica" ? "vector map rendering" : "Avalonia map control";
            Assert.Contains(topic, project, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static async Task<(bool TimedOut, string Output, string Error)> WaitForCommandAsync(Process process, TimeSpan timeout)
    {
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await WaitForCleanupAsync(process.WaitForExitAsync(), "exit after kill").ConfigureAwait(false);
        }

        await WaitForCleanupAsync(Task.WhenAll(stdout, stderr), "stdout/stderr drain").ConfigureAwait(false);
        return (timedOut, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));

        async Task WaitForCleanupAsync(Task task, string stage)
        {
            var limit = TimeSpan.FromSeconds(10);
            try { await task.WaitAsync(limit).ConfigureAwait(false); }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{process.StartInfo.FileName}: {stage} exceeded {limit}.", ex);
            }
        }
    }

    private static void DeleteWorkspace(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Temporary directory retained: {path} ({ex.Message})");
        }
    }

    /// <summary>
    /// Generates the canonical package set once for the package acceptance
    /// tests.  The fixture owns the output directory and removes it after all
    /// consumer checks have completed, so no test repeats the fourteen-pack
    /// process sequence.
    /// </summary>
    public sealed class CanonicalPackageFixture : IAsyncLifetime
    {
        internal string OutputDirectory { get; private set; } = string.Empty;
        internal string OutputText { get; private set; } = string.Empty;
        internal int ExitCode { get; private set; } = -1;
        internal string Evidence { get; private set; } = string.Empty;
        internal string ManifestText => File.ReadAllText(Path.Combine(OutputDirectory, "release-manifest.json"));

        internal IReadOnlyList<string> PackageArchives =>
            Directory.Exists(OutputDirectory)
                ? Directory.EnumerateFiles(OutputDirectory, "*.nupkg", SearchOption.TopDirectoryOnly)
                    .Where(static path => !path.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];

        internal IReadOnlyList<string> SymbolArchives =>
            Directory.Exists(OutputDirectory)
                ? Directory.EnumerateFiles(OutputDirectory, "*.snupkg", SearchOption.TopDirectoryOnly)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];

        public async Task InitializeAsync()
        {
            // xUnit initializes the shared fixture even for skipped package tests.
            if (!OperatingSystem.IsWindows()) return;
            var root = RepoDirectory();
            var output = Path.Combine(Path.GetTempPath(), "mosaica-p8-5a-shared-" + Guid.NewGuid().ToString("N"));
            OutputDirectory = output;
            Evidence = Directory.CreateTempSubdirectory("mosaica-evidence-").FullName;
            Assert.False(PublicationBoundary.IsWithin(root, output));
            Directory.CreateDirectory(output);
            Assert.Empty(Directory.EnumerateFileSystemEntries(output));

            var userDotNet = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (string.IsNullOrWhiteSpace(userDotNet) || !Directory.Exists(Path.Combine(userDotNet, "sdk")))
            {
                var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
                userDotNet = !string.IsNullOrWhiteSpace(host)
                    ? Path.GetDirectoryName(host)
                    : Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty, ".dotnet");
            }
            Assert.False(string.IsNullOrWhiteSpace(userDotNet));
            Assert.True(Directory.Exists(Path.Combine(userDotNet!, "sdk")), $"Expected a .NET SDK under {userDotNet}.");

            var script = Path.Combine(root, "eng", "pack-local-release-candidate.ps1");
            var startInfo = new ProcessStartInfo("pwsh")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.Environment["TEMP"] = startInfo.Environment["TMP"] = Evidence;
            startInfo.Environment["PACK_SCRIPT"] = script;
            startInfo.Environment["PACK_OUTPUT"] = output;
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            // Observe the unmodified script after restore/build and before its finally.
            startInfo.ArgumentList.Add("""
                $ErrorActionPreference = 'Stop'
                $line = (Select-String -LiteralPath $env:PACK_SCRIPT -SimpleMatch '$assets = Get-Content -Raw $assetsPath').LineNumber
                Set-PSBreakpoint -Script $env:PACK_SCRIPT -Line $line -Action {
                    $probe = @(Get-ChildItem -LiteralPath $env:TEMP -Directory -Filter 'mosaica-package-probe-*')
                    if ($probe.Count -eq 1) {
                        $probe.FullName | Set-Content -LiteralPath (Join-Path $env:TEMP 'probe.txt')
                        foreach ($file in 'obj/project.assets.json','NuGet.Config','PublicPackageComposition.cs') {
                            Copy-Item -LiteralPath (Join-Path $probe.FullName "consumer/$file") -Destination $env:TEMP
                        }
                    }
                } | Out-Null
                & $env:PACK_SCRIPT -OutputDirectory $env:PACK_OUTPUT
                """);
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            startInfo.Environment["PATH"] = userDotNet + Path.PathSeparator + path;
            startInfo.Environment["DOTNET_ROOT"] = userDotNet;
            startInfo.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new Xunit.Sdk.XunitException("Canonical package script process did not start.");

            var result = await WaitForCommandAsync(process, CanonicalScriptWatchdog);
            OutputText = result.Output + result.Error;
            if (result.TimedOut)
                throw new Xunit.Sdk.XunitException(
                    $"Canonical package script exceeded its {CanonicalScriptWatchdog.TotalMinutes:0} minute watchdog.\n{OutputText}");
            ExitCode = process.ExitCode;
            if (ExitCode != 0)
                throw new Xunit.Sdk.XunitException($"Canonical package script failed with exit code {ExitCode}.\n{OutputText}");
        }

        public Task DisposeAsync()
        {
            DeleteWorkspace(Evidence);
            DeleteWorkspace(OutputDirectory);
            return Task.CompletedTask;
        }

    }

    /// <summary>
    /// Consumer and archive assertions share the artifacts built by CanonicalPackageFixture.
    /// </summary>
    public sealed class PackageAcceptanceTests : IClassFixture<CanonicalPackageFixture>
    {
        private static readonly string[] ExpectedPackageIds = ["Mosaica", "Mosaica.Avalonia"];


        private readonly CanonicalPackageFixture _fixture;

        public PackageAcceptanceTests(CanonicalPackageFixture fixture) => _fixture = fixture;

        [WindowsPowerShellFact]
        public void P8_5a_A5_CanonicalScriptBuildsTheOfflinePackageConsumer()
        {
            Assert.Equal(0, _fixture.ExitCode);
            AssertMarkerMatchesManifest(_fixture.OutputText, _fixture.ManifestText);
            Assert.Equal(2, _fixture.PackageArchives.Count);
            Assert.Equal(2, _fixture.SymbolArchives.Count);
        }

        private static void AssertMarkerMatchesManifest(string output, string manifestJson)
        {
            using var document = JsonDocument.Parse(manifestJson);
            var root = document.RootElement;
            var sourceState = root.GetProperty("sourceState");
            var candidate = sourceState.GetProperty("worktreeClean").GetBoolean()
                && sourceState.GetProperty("changelogTrackedInHead").GetBoolean()
                && sourceState.GetProperty("sourceTreeMatchesHead").GetBoolean();
            var expectedWord = candidate ? "candidate" : "audit-only";
            var expectedProvenance = candidate ? "passed" : "audit-only";
            if (root.GetProperty("sourceLink").GetProperty("status").GetString() != expectedProvenance
                || root.GetProperty("releaseNotes").GetProperty("status").GetString() != expectedProvenance
                || root.GetProperty("decision").GetProperty("outcome").GetString() != "hold")
                throw new InvalidDataException("manifest provenance is inconsistent with source state");

            var matches = Regex.Matches(output,
                @"(?m)^local release (?<word>candidate|audit-only) verified: packages=(?<packages>\d+) symbols=(?<symbols>\d+) consumerRoots=(?<roots>\d+) mosaicaClosure=(?<closure>\d+) provenance=(?<provenance>passed|audit-only) decision=hold\r?$",
                RegexOptions.CultureInvariant);
            if (matches.Count != 1) throw new InvalidDataException("release verification marker is missing or duplicated");
            var match = matches[0];
            if (match.Groups["word"].Value != expectedWord || match.Groups["provenance"].Value != expectedProvenance)
                throw new InvalidDataException("release verification marker does not match manifest provenance");
            var packageCount = root.GetProperty("packages").GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (match.Groups["packages"].Value != packageCount || match.Groups["symbols"].Value != packageCount
                || match.Groups["roots"].Value != "1" || match.Groups["closure"].Value != packageCount)
                throw new InvalidDataException("release verification marker counts do not match manifest");
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerHasOneDirectRootAndTwoPackageClosure()
        {
            Assert.Contains("consumerRoots=1", _fixture.OutputText, StringComparison.Ordinal);
            Assert.Contains("mosaicaClosure=2", _fixture.OutputText, StringComparison.Ordinal);
            AssertConsumerAssets(_fixture.Evidence);
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerUsesCanonicalPublicOnlyCompositionAndAllPackageRoots()
        {
            Assert.Equal(0, _fixture.ExitCode);
            var consumerSource = File.ReadAllText(Path.Combine(_fixture.Evidence, "PublicPackageComposition.cs"));
            PublicationBoundary.AssertPublicCompositionSource(consumerSource);

            foreach (var contract in new[]
            {
                "MapStyle.LoadAsync(", "control.SetMapStyle(", "control.StyleUri =",
                "MapRangeSource(", "control.CurrentAttribution", "MapMarker", "MapPolyline", "MapPolygon",
                "model.HitTest(", "model.Clicked +=", "model.LoadStateChanged +=", "model.CameraChanged +=",
            })
            {
                var mutated = consumerSource.Replace(contract, string.Empty, StringComparison.Ordinal);
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPublicCompositionSource(mutated));
            }
            foreach (var mutation in new[]
            {
                ("MapControl control", "object control"),
                ("IMapResourceResolver resolver", "object resolver"),
                ("ValueTask<MapRangeSource?> OpenRangeAsync(", "ValueTask<object?> OpenRangeAsync("),
            })
            {
                var mutated = consumerSource.Replace(mutation.Item1, mutation.Item2, StringComparison.Ordinal);
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPublicCompositionSource(mutated));
            }


        }

        [Fact]
        public void P8_5a_A3_EvaluatedPackageReferencesDriveExternalDependencyClosure()
        {
            var root = RepoDirectory();
            var expected = new Dictionary<string, (string Id, string Version, string PrivateAssets, string IncludeAssets)[]>(StringComparer.Ordinal)
            {
                ["src/Mosaica.Core/Mosaica.Core.csproj"] =
                [
                    ("Google.Protobuf", "3.35.1", "", ""),
                    ("Grpc.Tools", "2.83.0", "All", ""),
                ],
                ["src/Mosaica.Rendering.Skia/Mosaica.Rendering.Skia.csproj"] =
                [
                    ("SkiaSharp", "3.119.4", "", ""),
                ],
                ["src/Mosaica.UI.Avalonia/Mosaica.UI.Avalonia.csproj"] =
                [
                    ("Avalonia", "12.1.1", "", ""),
                    ("Avalonia.Desktop", "12.1.1", "", ""),
                    ("Avalonia.Skia", "12.1.1", "", ""),
                    ("SkiaSharp", "3.119.4", "", ""),
                ],
            };
            var packageProjects = new[]
            {
                "src/Mosaica.Control.Http/Mosaica.Control.Http.csproj",
                "src/Mosaica.Control.PmTiles/Mosaica.Control.PmTiles.csproj",
                "src/Mosaica.Control/Mosaica.Control.csproj",
                "src/Mosaica.Core.Http/Mosaica.Core.Http.csproj",
                "src/Mosaica.Core/Mosaica.Core.csproj",
                "src/Mosaica.Hosting.Skia/Mosaica.Hosting.Skia.csproj",
                "src/Mosaica.PmTiles.Http/Mosaica.PmTiles.Http.csproj",
                "src/Mosaica.PmTiles.Io/Mosaica.PmTiles.Io.csproj",
                "src/Mosaica.PmTiles/Mosaica.PmTiles.csproj",
                "src/Mosaica.Rendering.Skia/Mosaica.Rendering.Skia.csproj",
                "src/Mosaica.Rendering/Mosaica.Rendering.csproj",
                "src/Mosaica.Style.Http/Mosaica.Style.Http.csproj",
                "src/Mosaica.Style/Mosaica.Style.csproj",
                "src/Mosaica.UI.Avalonia/Mosaica.UI.Avalonia.csproj",
            };
            foreach (var project in packageProjects)
            {
                var evaluation = MsBuildEvaluation.Read(root, project, includeItems: true);
                Assert.True(evaluation.Items.TryGetValue("PackageReference", out var items), project);
                var expectedReferences = expected.TryGetValue(project, out var values)
                    ? values
                    : Array.Empty<(string Id, string Version, string PrivateAssets, string IncludeAssets)>();
                PublicationBoundary.AssertEvaluatedExternalManifest(project, items!, expectedReferences);
            }

            var script = File.ReadAllText(Repo("eng/pack-local-release-candidate.ps1"));
            Assert.Contains("Get-EvaluatedPackageReferences", script, StringComparison.Ordinal);
            Assert.Contains("$externalManifest", script, StringComparison.Ordinal);
            Assert.Contains("$manifestIds", script, StringComparison.Ordinal);
            Assert.Contains("$shippingProjects", script, StringComparison.Ordinal);
            Assert.Contains("The external dependency manifest does not cover all fourteen shipping projects", script, StringComparison.Ordinal);
            Assert.Contains("Missing external policy for $id", script, StringComparison.Ordinal);
            Assert.Contains("Assert-ExternalManifest", script, StringComparison.Ordinal);
            Assert.Contains("PrivateAssets", script, StringComparison.Ordinal);
            Assert.Contains("IncludeAssets", script, StringComparison.Ordinal);
            Assert.Contains("External dependency closure mismatch", script, StringComparison.Ordinal);
            Assert.Contains("Private/build-only PackageReference leaked", script, StringComparison.Ordinal);
        }

        [Fact]
        public void P8_5a_A3_IndependentManifestRejectsRealProjectMutations()
        {
            var root = RepoDirectory();
            var temp = Path.Combine(Path.GetTempPath(), "mosaica-p8-manifest-mutation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var project = Path.Combine(temp, "Mutation.csproj");
                const string prefix = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>";
                const string suffix = "</ItemGroup></Project>";
                static string Ref(string id, string version, string? privateAssets = null) =>
                    $"<PackageReference Include=\"{id}\" Version=\"{version}\"{(privateAssets is null ? string.Empty : $" PrivateAssets=\"{privateAssets}\"")} />";
                var expected = new[]
                {
                    ("Google.Protobuf", "3.35.1", "", ""),
                    ("Grpc.Tools", "2.83.0", "All", ""),
                };
                void AssertMutation(string references)
                {
                    File.WriteAllText(project, prefix + references + suffix, new UTF8Encoding(false));
                    var evaluation = MsBuildEvaluation.Read(temp, "Mutation.csproj", includeItems: true);
                    Assert.True(evaluation.Items.TryGetValue("PackageReference", out var items));
                    Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertEvaluatedExternalManifest("Mutation", items!, expected));
                }

                AssertMutation(Ref("Google.Protobuf", "3.35.1")); // missing build-only reference
                AssertMutation(Ref("Google.Protobuf", "3.35.1") + Ref("Grpc.Tools", "2.83.0", "All") + Ref("Newtonsoft.Json", "13.0.3")); // extra
                AssertMutation(Ref("Google.Protobuf", "3.35.2") + Ref("Grpc.Tools", "2.83.0", "All")); // version drift
                AssertMutation(Ref("Google.Protobuf", "3.35.1", "All") + Ref("Grpc.Tools", "2.83.0", "All")); // policy drift
            }
            finally
            {
                DeleteWorkspace(temp);
            }
        }

        [Fact]
        public void P8_5a_A4_PortablePdbAndTextMetadataBoundariesRejectLocalPathsAndSecrets_SupplementaryDetection()
        {
            Assert.True(PublicationBoundary.IsSafePortablePdbDocumentPath("/_/src/Mosaica/Core.cs"));
            Assert.True(PublicationBoundary.IsSafePortablePdbDocumentPath("src/Mosaica/Core.cs"));
            var commit = new string('a', 40);
            PublicationBoundary.AssertSourceLinkMapping(
                new[] { "/_/src/Mosaica/Core.cs", "/_/src/Mosaica/Style.cs" },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["/_/*"] = $"https://raw.githubusercontent.com/kuga00/Mosaica/{commit}/*",
                }, commit);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSourceLinkMapping(
                new[] { "/_/src/Mosaica/Core.cs" },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["/_/*"] = "https://raw.githubusercontent.com/kuga00/Mosaica/main/*",
                }, commit));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSourceLinkMapping(
                new[] { "/_/src/Mosaica/Core.cs" },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["C:/Users/alex/*"] = $"https://raw.githubusercontent.com/kuga00/Mosaica/{commit}/*",
                }, commit));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSourceLinkMapping(
                new[] { "src/Mosaica/Core.cs" },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["/_/*"] = $"https://raw.githubusercontent.com/kuga00/Mosaica/{commit}/*",
                }, commit));
            foreach (var path in new[]
            {
                @"C:\Users\alex\secret.cs", "/home/alex/secret.cs", "/tmp/build.cs", "../outside.cs", "./local.cs", @"\\server\share\file.cs",
            })
                Assert.False(PublicationBoundary.IsSafePortablePdbDocumentPath(path), path);

            PublicationBoundary.AssertMetadataText("safe.nuspec", "repository metadata");
            foreach (var value in new[]
            {
                "source=C:\\Users\\alex\\private", "api_key=abcdef12345678", "-----BEGIN PRIVATE KEY-----",
            })
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertMetadataText("unsafe.nuspec", value));

            var script = File.ReadAllText(Repo("eng/pack-local-release-candidate.ps1"));
            foreach (var token in new[] { "MetadataReaderProvider", "GetDocument", "GetString", "PathMap", "Assert-TextMetadataSafe" })
                Assert.Contains(token, script, StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertMetadataText(
                "mutation.nuspec", "api_key=abcdef12345678"));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertMetadataText(
                "mutation.nuspec", @"C:\Users\alex\private"));
            foreach (var value in new[]
            {
                @"D:\build\private", @"\\server\share\private", "/opt/build/private", "/mnt/c/build/private",
                "path=../outside", "path=./local",
            })
            {
                var exception = Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertMetadataText("rooted-mutation.nuspec", value));
                Assert.Contains("rooted-mutation.nuspec", exception.Message, StringComparison.Ordinal);
            }

            var archiveMutations = new[]
            {
                "/leading/file.txt", "//server/share/file.txt", @"dir\separator.txt", @"C:\rooted.txt",
                "dir/./file.txt", "dir/../file.txt", "dir//file.txt", "https://host/file.txt",
            };
            foreach (var entryName in archiveMutations)
            {
                var archivePath = Path.Combine(Path.GetTempPath(), "mosaica-p8-archive-name-" + Guid.NewGuid().ToString("N") + ".nupkg");
                try
                {
                    using (var stream = File.Create(archivePath))
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
                        archive.CreateEntry(entryName);
                    var exception = Assert.Throws<InvalidDataException>(
                        () => PublicationBoundary.AssertPackageClean(archivePath, "Mosaica"));
                    Assert.Contains("Unsafe ZIP entry name", exception.Message, StringComparison.Ordinal);
                }
                finally
                {
                    if (File.Exists(archivePath)) File.Delete(archivePath);
                }
            }
            Assert.True(PublicationBoundary.IsSafeArchiveEntryName("lib/net10.0/Mosaica.Core.dll"));
            Assert.True(PublicationBoundary.IsSafeArchiveEntryName("lib/net10.0/"));
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerRestoreUsesOnlyMappedOfflineSources() => AssertOfflineRestore(_fixture.Evidence);

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerArchivesHaveExactIdsVersionsAndNoSampleContent_SupplementaryDetection()
        {

            var observed = _fixture.PackageArchives
                .Select(path => Path.GetFileNameWithoutExtension(path).Replace(".0.1.0-preview.1", string.Empty, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(ExpectedPackageIds.Order(StringComparer.Ordinal), observed);
            foreach (var archive in _fixture.PackageArchives)
            {
                var packageId = Path.GetFileNameWithoutExtension(archive).Replace(".0.1.0-preview.1", string.Empty, StringComparison.Ordinal);
                PublicationBoundary.AssertPackageClean(archive, packageId);
            }
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerArchivesCarryReadmeLicenseAssemblyAndSymbols_SupplementaryDetection()
        {
            foreach (var packageId in ExpectedPackageIds)
            {
                var archive = Path.Combine(_fixture.OutputDirectory, $"{packageId}.0.1.0-preview.1.nupkg");
                var symbols = Path.Combine(_fixture.OutputDirectory, $"{packageId}.0.1.0-preview.1.snupkg");
                Assert.True(File.Exists(archive), archive);
                Assert.True(File.Exists(symbols), symbols);
                using (var package = ZipFile.OpenRead(archive))
                {
                    Assert.Contains(package.Entries, entry => entry.FullName.Equals("README.md", StringComparison.Ordinal));
                    foreach (var name in new[] { "README.md", "LICENSE", "THIRD-PARTY-NOTICES.md" })
                    {
                        var entry = Assert.Single(package.Entries, e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        Assert.Equal(name, entry.FullName);
                        using var stream = entry.Open();
                        using var contents = new MemoryStream();
                        stream.CopyTo(contents);
                        Assert.Equal(File.ReadAllBytes(Repo(name == "README.md" ? "PACKAGE_README.md" : name)), contents.ToArray());
                    }
                    var dlls = package.Entries.Where(entry => entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(packageId == "Mosaica" ? 13 : 1, dlls.Count());
                }
                using (var symbolPackage = ZipFile.OpenRead(symbols))
                {
                    Assert.Contains(symbolPackage.Entries, entry => entry.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
                    PublicationBoundary.AssertSymbolArchiveClean(symbols, packageId);
                }
            }
        }

        [WindowsPowerShellFact]
        public void PackageAssembliesExposeOnlyTheApprovedShippingFriends()
        {
            var expected = Shipping;
            Assert.Equal(14, expected.Length);
            Assert.Equal(41, expected.Sum(row => row.Friends.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
            foreach (var packageId in ExpectedPackageIds)
            {
                var members = expected.Where(row => (row.Assembly == "UI.Avalonia") == (packageId == "Mosaica.Avalonia"))
                    .Select(row => "Mosaica." + row.Assembly).Order(StringComparer.Ordinal).ToArray();
                var packageStem = Path.Combine(_fixture.OutputDirectory, $"{packageId}.0.1.0-preview.1");
                using var archive = ZipFile.OpenRead(packageStem + ".nupkg");
                using var symbols = ZipFile.OpenRead(packageStem + ".snupkg");
                Assert.Equal(members.Select(name => $"lib/net10.0/{name}.dll").Order(StringComparer.Ordinal), archive.Entries
                    .Where(entry => entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    .Select(entry => entry.FullName).Order(StringComparer.Ordinal));
                foreach (var name in members)
                {
                    using var stream = Assert.Single(archive.Entries, e => e.FullName == $"lib/net10.0/{name}.xml").Open();
                    var doc = XDocument.Load(stream).Root!;
                    Assert.Equal(name, doc.Element("assembly")!.Element("name")!.Value);
                    // Exclude synthesized record methods and implicit default constructors.
                    var expectedEntries = name switch
                    {
                        "Mosaica.Core" => 4,
                        "Mosaica.Control" => 141,
                        "Mosaica.Hosting.Skia" => 51,
                        "Mosaica.UI.Avalonia" => 25,
                        _ => 0,
                    };
                    var entries = doc.Element("members")!.Elements("member").ToArray();
                    Assert.Equal(expectedEntries, entries.Length);
                    Assert.All(entries, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Element("summary")?.Value)));
                }

                Assert.Equal(members.Select(name => $"lib/net10.0/{name}.pdb").Order(StringComparer.Ordinal), symbols.Entries
                    .Where(entry => entry.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    .Select(entry => entry.FullName).Order(StringComparer.Ordinal));
            }
            foreach (var (assembly, friends) in expected)
            {
                var name = "Mosaica." + assembly;
                var packageId = assembly == "UI.Avalonia" ? "Mosaica.Avalonia" : "Mosaica";
                var stem = Path.Combine(_fixture.OutputDirectory, $"{packageId}.0.1.0-preview.1");
                AssertPackagedFriends(stem + ".nupkg", stem + ".snupkg", name,
                    friends.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(friend => "Mosaica." + friend));
            }
        }

        private static void AssertPackagedFriends(string archive, string symbolsArchive, string assembly, IEnumerable<string> friends)
        {
            using var package = ZipFile.OpenRead(archive);
            // The caller already checked the membership of the entire archive,
            // including ref/, runtimes/ and satellite folders.
            var dll = Assert.Single(package.Entries, entry =>
                entry.FullName.Equals($"lib/net10.0/{assembly}.dll", StringComparison.Ordinal));
            using var stream = dll.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            buffer.Position = 0;
            using var pe = new PEReader(buffer);
            var metadata = pe.GetMetadataReader();
            var definition = metadata.GetAssemblyDefinition();
            Assert.Equal(assembly, metadata.GetString(definition.Name));
            var actual = new List<string>();
            foreach (var handle in definition.GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
                var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (!metadata.StringComparer.Equals(type.Namespace, "System.Runtime.CompilerServices") ||
                    !metadata.StringComparer.Equals(type.Name, "InternalsVisibleToAttribute")) continue;
                var blob = metadata.GetBlobReader(attribute.Value);
                Assert.Equal((ushort)1, blob.ReadUInt16());
                actual.Add(Assert.IsType<string>(blob.ReadSerializedString()));
            }

            var expected = friends.Order(StringComparer.Ordinal).ToArray();
            Assert.True(expected.SequenceEqual(actual.Order(StringComparer.Ordinal), StringComparer.Ordinal),
                $"{assembly} packaged InternalsVisibleTo: expected [{string.Join(", ", expected)}]; actual [{string.Join(", ", actual.Order(StringComparer.Ordinal))}].");

            using var symbols = ZipFile.OpenRead(symbolsArchive);
            var pdb = Assert.Single(symbols.Entries, entry =>
                entry.FullName.Equals($"lib/net10.0/{assembly}.pdb", StringComparison.Ordinal));
            using var pdbStream = pdb.Open();
            using var pdbBuffer = new MemoryStream();
            pdbStream.CopyTo(pdbBuffer);
            pdbBuffer.Position = 0;
            using var provider = MetadataReaderProvider.FromPortablePdbStream(pdbBuffer);
            var pdbIdentity = new BlobContentId(provider.GetMetadataReader().DebugMetadataHeader!.Id);
            var codeView = Assert.Single(pe.ReadDebugDirectory(), entry => entry.Type == DebugDirectoryEntryType.CodeView);
            var dllIdentity = pe.ReadCodeViewDebugDirectoryData(codeView);
            Assert.True(codeView.IsPortableCodeView && dllIdentity.Age == 1 &&
                dllIdentity.Guid == pdbIdentity.Guid && codeView.Stamp == pdbIdentity.Stamp,
                $"{assembly} packaged Portable PDB ID does not match the packaged DLL.");
        }
    }

    [Fact]
    public void P8B_A4_SolutionGraphAndEvaluatedItemsCannotReachSampleFiles()
    {
        var root = RepoDirectory();

        var projects = GitLines(root, "ls-files", "*.csproj");
        var evaluations = projects.ToDictionary(
            static project => project,
            project => MsBuildEvaluation.Read(root, project, includeItems: false),
            StringComparer.Ordinal);
        var audited = projects.Where(project => project.StartsWith("src/", StringComparison.Ordinal)
            || string.Equals(evaluations[project].RequiredProperty("IsPackable"), "true", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(audited);

        foreach (var project in audited)
        {
            var evaluated = MsBuildEvaluation.Read(root, project, includeItems: true);
            PublicationBoundary.AssertSingleTargetFramework(evaluated.Properties);
            PublicationBoundary.AssertNoSampleItems(root, evaluated.Items);
            AssertReferences(root, project, evaluated.ProjectReferences);
        }
        Assert.Throws<InvalidDataException>(() => AssertReferences(root, "src/Mosaica.Core/Mosaica.Core.csproj", [Repo(SampleProject)]));
        var good = Path.Combine(root, "src", "Product", "Good.cs");
        PublicationBoundary.AssertNoSampleItems(root, new Dictionary<string, EvaluatedItem[]>
        {
            ["Compile"] = [new EvaluatedItem("Compile", "Good.cs", good)],
        }, requireExistingFiles: false);
        foreach (var itemType in new[] { "Compile", "EmbeddedResource", "AdditionalFiles" })
        {
            var hidden = Path.Combine(root, "samples", "Mosaica.Sample.Avalonia", "MainWindow.axaml");
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertNoSampleItems(
                root, new Dictionary<string, EvaluatedItem[]>
                {
                    [itemType] = [new EvaluatedItem(itemType, "../../samples/Mosaica.Sample.Avalonia/MainWindow.axaml", hidden)],
                }, requireExistingFiles: false));
        }

        var missing = Path.Combine(root, "src", "Product", "missing.cs");
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertNoSampleItems(
            root, new Dictionary<string, EvaluatedItem[]>
            {
                ["Compile"] = [new EvaluatedItem("Compile", "missing.cs", missing)],
            }));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertNoSampleItems(
            root, new Dictionary<string, EvaluatedItem[]>
            {
                ["None"] = [new EvaluatedItem("None", "../../samples/Mosaica.Sample.Avalonia/../../../README.md", Repo("README.md"))],
            }));
    }

    [Fact]
    public void P8B_A9_ClosedHelpersRejectCorruptArchiveAndUnknownDimensions()
    {
        CheckArchiveMutations();
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSingleTargetFramework(
            new Dictionary<string, string> { ["TargetFrameworks"] = "net9.0;net10.0", ["TargetFramework"] = "" }));
    }

    private sealed record CommandResult(
        bool Started,
        int ExitCode,
        bool TimedOut,
        string Project,
        string[] Arguments,
        string? OutputDirectory,
        string Output);

    private static class CommandRunner
    {
        internal static async Task<CommandResult> RunDotNetAsync(string workingDirectory, int timeoutMilliseconds, params string[] arguments)
        {
            var project = arguments.Length > 1 ? arguments[1].Replace('\\', '/') : string.Empty;
            var outputIndex = Array.IndexOf(arguments, "--output");
            var outputDirectory = outputIndex >= 0 && outputIndex + 1 < arguments.Length
                ? Path.GetFullPath(arguments[outputIndex + 1])
                : null;
            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrWhiteSpace(host))
            {
                var userHost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
                host = File.Exists(userHost) ? userHost : "dotnet";
            }
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(host)
                {
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            process.StartInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            process.StartInfo.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
            foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            try
            {
                if (!process.Start()) return new CommandResult(false, -1, false, project, arguments.ToArray(), outputDirectory, "start returned false");
            }
            catch (Exception exception)
            {
                return new CommandResult(false, -1, false, project, arguments.ToArray(), outputDirectory, exception.GetType().Name + ": " + exception.Message);
            }
            var result = await WaitForCommandAsync(process, TimeSpan.FromMilliseconds(timeoutMilliseconds));
            return new CommandResult(true, result.TimedOut ? -1 : process.ExitCode, result.TimedOut,
                project, arguments.ToArray(), outputDirectory, result.Output + result.Error);
        }
    }

    private sealed record EvaluatedItem(
        string ItemType,
        string Identity,
        string FullPath,
        IReadOnlyDictionary<string, string>? Metadata = null);

    private sealed record MsBuildEvaluation(
        IReadOnlyDictionary<string, string> Properties,
        IReadOnlyDictionary<string, EvaluatedItem[]> Items,
        string[] ProjectReferences)
    {
        internal string RequiredProperty(string name) =>
            Properties.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new InvalidDataException($"MSBuild property {name} is missing.");

        internal static MsBuildEvaluation Read(string root, string project, bool includeItems)
        {
            var arguments = new List<string>
            {
                "msbuild", project, "-nologo", "-nodeReuse:false",
                "-getProperty:IsPackable,IsPublishable,OutputType,TargetFramework,TargetFrameworks,PackageId",
            };
            if (includeItems)
            {
                arguments.Add("-target:GetCopyToPublishDirectoryItems");
                arguments.Add("-getItem:ProjectReference,PackageReference,Compile,Content,None,EmbeddedResource,AdditionalFiles,Analyzer,ContentWithTargetPath,TfmSpecificPackageFile,BuildOutputInPackage,ResolvedFileToPublish");
            }
            var result = CommandRunner.RunDotNetAsync(root, 120_000, arguments.ToArray()).GetAwaiter().GetResult();
            PublicationBoundary.AssertCommandResults([result], 1);
            var first = result.Output.IndexOf('{');
            var last = result.Output.LastIndexOf('}');
            if (first < 0 || last <= first) throw new InvalidDataException("MSBuild JSON output is missing.");
            try
            {
                using var document = JsonDocument.Parse(result.Output[first..(last + 1)]);
                var properties = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.GetProperty("Properties").EnumerateObject())
                    properties[property.Name] = property.Value.GetString() ?? string.Empty;
                var items = new Dictionary<string, EvaluatedItem[]>(StringComparer.Ordinal);
                var references = Array.Empty<string>();
                if (includeItems)
                {
                    foreach (var itemType in document.RootElement.GetProperty("Items").EnumerateObject())
                    {
                        var paths = itemType.Value.EnumerateArray().Select(item =>
                        {
                            if (!item.TryGetProperty("FullPath", out var fullPath) || string.IsNullOrWhiteSpace(fullPath.GetString()))
                                throw new InvalidDataException($"{itemType.Name} item has no FullPath.");
                            if (!item.TryGetProperty("Identity", out var identity) || string.IsNullOrWhiteSpace(identity.GetString()))
                                throw new InvalidDataException($"{itemType.Name} item has no Identity.");
                            var metadata = item.EnumerateObject()
                                .Where(static property => property.Name is not "Identity" and not "FullPath")
                                .ToDictionary(static property => property.Name, static property => property.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
                            return new EvaluatedItem(itemType.Name, identity.GetString()!, fullPath.GetString()!, metadata);
                        }).ToArray();
                        items[itemType.Name] = paths;
                    }
                    references = items.TryGetValue("ProjectReference", out var projectReferences)
                        ? projectReferences.Select(static item => item.FullPath).ToArray()
                        : [];
                }
                return new MsBuildEvaluation(properties, items, references);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("MSBuild JSON output is invalid.", exception);
            }
        }
    }

    private static class PublicationBoundary
    {
        private static readonly string[] SampleIdentities =
        [
            "samples/Mosaica.Sample.Avalonia", "Mosaica.Sample.Avalonia.csproj", "Mosaica.Sample.Avalonia",
        ];
        internal static string RunParser(string parser, string source, string path = "eng/pack-local-release-candidate.ps1")
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("pwsh")
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-NonInteractive");
            process.StartInfo.ArgumentList.Add("-Command");
            process.StartInfo.ArgumentList.Add(parser);
            try
            {
                if (!process.Start()) throw new InvalidDataException($"{path}: PowerShell AST policy process did not start.");
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                // The canonical script is large enough to exceed a Windows
                // anonymous-pipe buffer.  Use the asynchronous writer so the
                // child parser can consume stdin while the full source is
                // being delivered; a synchronous Write would deadlock before
                // the bounded process timeout.
                process.StandardInput.WriteAsync(source).GetAwaiter().GetResult();
                process.StandardInput.Close();
                if (!process.WaitForExit(180_000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    var timeoutError = stderrTask.GetAwaiter().GetResult();
                    var timeoutOutput = stdoutTask.GetAwaiter().GetResult();
                    throw new InvalidDataException(
                        $"{path}: PowerShell AST policy process timed out. stdout={timeoutOutput} stderr={timeoutError}");
                }
                var error = stderrTask.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                    throw new InvalidDataException($"{path} failed the PowerShell AST policy: {error}");
                return stdoutTask.GetAwaiter().GetResult();
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                throw new InvalidDataException($"{path}: PowerShell AST policy could not start; failing closed.", exception);
            }
        }

        private static string SanitizeMetadataPlaceholders(string text)
        {
            var normalized = Normalize(text);
            normalized = Regex.Replace(
                normalized,
                @"(?i)(?<![A-Za-z0-9])C:/absolute/empty/directory(?![A-Za-z0-9])",
                "canonical-empty-output-directory",
                RegexOptions.CultureInvariant);
            return Regex.Replace(
                normalized,
                @"(?i)(?<![A-Za-z0-9:/<])/(?:LICENSE|[A-Za-z0-9_.-]+\.nuspec|package/services/metadata/core-properties/[0-9a-f-]+\.psmdcp)(?![A-Za-z0-9])",
                "archive-internal-part",
                RegexOptions.CultureInvariant);
        }

        private static bool ContainsUnsafeLocalPath(string normalized)
        {
            // Keep ordinary https:// links and XML closing tags valid while
            // rejecting every rooted Windows/UNC/POSIX path shape.  The
            // placeholder is removed by SanitizeMetadataPlaceholders before
            // this helper is called.
            return Regex.IsMatch(normalized,
                       @"(?i)(?<![A-Za-z0-9:/])[A-Za-z]:/",
                       RegexOptions.CultureInvariant)
                || Regex.IsMatch(normalized,
                    @"(?i)(?<![A-Za-z0-9:])//[^/\s]+/[^/\s]+",
                    RegexOptions.CultureInvariant)
                || Regex.IsMatch(normalized,
                    @"(?i)(?<![A-Za-z0-9:/<])/(?!/)[^\s<>""']+",
                    RegexOptions.CultureInvariant)
                || Regex.IsMatch(normalized,
                    @"(?i)(?:^|[\s""'=])(?:\./|\.\./)",
                    RegexOptions.CultureInvariant);
        }

        internal static void AssertMetadataText(string source, string text)
        {
            var normalized = SanitizeMetadataPlaceholders(text);
            if (normalized.Contains("copy-ready", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("supported sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("canonical sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("利用者コードの実例", StringComparison.Ordinal))
                throw new InvalidDataException($"{source} contains internal-sample publication metadata.");
            AssertMetadataSafety(source, normalized);
        }

        private static void AssertMetadataSafety(string source, string normalized)
        {
            if (SampleIdentities.Any(identity => normalized.Contains(identity, StringComparison.OrdinalIgnoreCase))
                || ContainsUnsafeLocalPath(normalized)
                || Regex.IsMatch(normalized,
                    @"(?i)(?:AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|npm_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9]{20,}|BEGIN\s+(?:RSA|OPENSSH|EC|PRIVATE)\s+KEY|(?:api[_-]?key|secret|password|token)\s*[:=]\s*[^\s<]{8,})",
                    RegexOptions.CultureInvariant))
                throw new InvalidDataException($"{source} contains internal-sample publication metadata.");
        }

        internal static void AssertPackageReadmeText(string source, string text)
        {
            AssertMetadataSafety(source, SanitizeMetadataPlaceholders(text));
            var normalized = Normalize(text);
            if (normalized.Contains("japan-20260806", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:/Users/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:\\Users\\", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(normalized, @"(?i)(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"{source} contains a fixture, absolute path, or digest.");
        }

        internal static void AssertSingleTargetFramework(IReadOnlyDictionary<string, string> properties)
        {
            if (properties.TryGetValue("TargetFrameworks", out var frameworks) && frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries).Length > 1)
                throw new InvalidDataException("Multi-target dimensions require explicit inner-build evaluation.");
            if ((!properties.TryGetValue("TargetFramework", out var framework) || string.IsNullOrWhiteSpace(framework))
                && string.IsNullOrWhiteSpace(frameworks))
                throw new InvalidDataException("TargetFramework metadata is missing.");
        }

        internal static void AssertNoSampleItems(
            string root,
            IReadOnlyDictionary<string, EvaluatedItem[]> items,
            bool requireExistingFiles = true)
        {
            foreach (var (itemType, values) in items)
            foreach (var item in values)
            {
                if (!string.Equals(itemType, item.ItemType, StringComparison.Ordinal))
                    throw new InvalidDataException($"{itemType} item type metadata is inconsistent.");
                if (string.IsNullOrWhiteSpace(item.Identity))
                    throw new InvalidDataException($"{itemType} has an empty evaluated identity.");
                var identity = Normalize(item.Identity);
                if (IsSamplePath(identity))
                    throw new InvalidDataException($"{itemType} identity traverses the internal sample: {identity}");
                if (string.Equals(itemType, "PackageReference", StringComparison.Ordinal))
                {
                    // PackageReference.FullPath is the synthetic MSBuild item
                    // path (e.g. <project>/Google.Protobuf), not a source file.
                    // Its identity/metadata are audited by the package graph
                    // gate; do not require that synthetic path to exist.
                    continue;
                }
                if (string.IsNullOrWhiteSpace(item.FullPath) || !Path.IsPathFullyQualified(item.FullPath))
                    throw new InvalidDataException($"{itemType} has an invalid FullPath.");
                var fullPath = Path.GetFullPath(item.FullPath);
                AssertAllowedRoot(root, itemType, fullPath);
                if (requireExistingFiles && !File.Exists(fullPath))
                    throw new InvalidDataException($"{itemType} FullPath is not an existing regular file: {fullPath}");
            }
        }

        internal static void AssertCommandResults(IReadOnlyCollection<CommandResult> results, int expected)
        {
            if (results.Count != expected) throw new InvalidDataException($"Expected {expected} commands, observed {results.Count}.");
            var failure = results.FirstOrDefault(static result => !result.Started || result.TimedOut || result.ExitCode != 0);
            if (failure is not null) throw new InvalidDataException($"Command failed or timed out: {failure.Output}");
        }

        internal static void AssertEvaluatedExternalManifest(
            string project,
            IReadOnlyCollection<EvaluatedItem> evaluated,
            IReadOnlyCollection<(string Id, string Version, string PrivateAssets, string IncludeAssets)> expected)
        {
            static string Metadata(EvaluatedItem item, string name) =>
                item.Metadata is not null && item.Metadata.TryGetValue(name, out var value) ? value : string.Empty;

            var actualExternal = evaluated
                .Where(item => !item.Identity.StartsWith("Mosaica.", StringComparison.Ordinal))
                .Select(item => (item.Identity, Version: Metadata(item, "Version"), PrivateAssets: Metadata(item, "PrivateAssets"), IncludeAssets: Metadata(item, "IncludeAssets")))
                .ToArray();
            if (actualExternal.Select(item => item.Identity).Distinct(StringComparer.Ordinal).Count() != actualExternal.Length)
                throw new InvalidDataException($"Duplicate external PackageReference identity in {project}.");

            var actualKeys = actualExternal
                .Select(item => $"{item.Identity}|{item.Version}|{item.PrivateAssets}|{item.IncludeAssets}")
                .Order(StringComparer.Ordinal)
                .ToArray();
            var expectedKeys = expected
                .Select(item => $"{item.Id}|{item.Version}|{item.PrivateAssets}|{item.IncludeAssets}")
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (!actualKeys.SequenceEqual(expectedKeys, StringComparer.Ordinal))
                throw new InvalidDataException($"Evaluated external PackageReference manifest mismatch for {project}: expected {string.Join(",", expectedKeys)}, actual {string.Join(",", actualKeys)}");
        }

        internal static void AssertDotNetArgumentSchema(IReadOnlyList<string> arguments, string expectedVerb)
        {
            if (arguments.Count == 0 || !string.Equals(arguments[0], expectedVerb, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected dotnet verb.");
            var expectedCount = expectedVerb switch
            {
                "msbuild" => 4,
                "pack" => 15,
                "restore" => 9,
                "build" => 4,
                _ => throw new InvalidDataException("Unsupported dotnet verb."),
            };
            if (arguments.Count != expectedCount)
                throw new InvalidDataException($"Unexpected argument count for {expectedVerb}: {arguments.Count}");
        }

        internal static void AssertPublicCompositionSource(string source)
        {
            ArgumentNullException.ThrowIfNull(source);
            foreach (var token in new[]
            {
                "MapControl control", "IMapResourceResolver resolver", "new MapStyleLoadOptions",
                "MapStyle.LoadAsync(", "control.Map", "control.SetMapStyle(", "control.StyleUri =",
                "ValueTask<HttpResponseMessage?> FetchAsync(", "ValueTask<MapRangeSource?> OpenRangeAsync(",
                "new MapRangeSource(", "MapResourceKind.PmTilesArchive", "new MapCustomAttribution",
                "control.CurrentAttribution", "model.SetCamera(", "model.ReplaceOverlays(",
                "MapMarker", "MapPolyline", "MapPolygon", "model.HitTest(", "model.Clicked +=",
                "model.LoadStateChanged +=", "model.CameraChanged +=", "control.DisposeAsync()",
            })
            {
                if (!source.Contains(token, StringComparison.Ordinal))
                    throw new InvalidDataException($"Package-only consumer is missing public contract: {token}");
            }


        }

        internal static void AssertPackageClean(string archivePath, string expectedPackageId)
        {
            try
            {
                using var archive = ZipFile.OpenRead(archivePath);
                CheckEntries(archive, expectedPackageId, symbols: false);
                string? actualPackageId = null;
                foreach (var entry in archive.Entries)
                {
                    var name = entry.FullName;
                    using var stream = entry.Open();
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    var bytes = memory.ToArray();

                    if (IsPackageTextMetadata(name))
                    {
                        string text;
                        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
                        catch (DecoderFallbackException exception) { throw new InvalidDataException($"Package metadata is not valid UTF-8: {name}", exception); }
                        if (Path.GetFileName(name).Equals("README.md", StringComparison.OrdinalIgnoreCase))
                            AssertPackageReadmeText(name, text);
                        else
                            AssertMetadataText(name, text);
                        if (name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                        {
                            if (actualPackageId is not null) throw new InvalidDataException("Package contains multiple nuspec files.");
                            actualPackageId = ParsePackageId(text, name);
                        }
                    }
                    if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                        AssertPortablePdbDocuments(name, bytes);
                }
                if (expectedPackageId is not null && !string.Equals(expectedPackageId, actualPackageId, StringComparison.Ordinal))
                    throw new InvalidDataException($"Expected package id {expectedPackageId}, actual {actualPackageId ?? "<missing>"}.");
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception) { throw new InvalidDataException("Package ZIP inspection failed closed.", exception); }
        }

        internal static void AssertSymbolArchiveClean(string archivePath, string packageId)
        {
            try
            {
                using var archive = ZipFile.OpenRead(archivePath);
                CheckEntries(archive, packageId, symbols: true);
                foreach (var entry in archive.Entries)
                {
                    var name = entry.FullName;
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    using var input = entry.Open();
                    using var memory = new MemoryStream();
                    input.CopyTo(memory);
                    var bytes = memory.ToArray();
                    if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                        AssertPortablePdbDocuments(name, bytes);
                    if (IsPackageTextMetadata(name))
                    {
                        string text;
                        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
                        catch (DecoderFallbackException exception) { throw new InvalidDataException($"Symbol metadata is not valid UTF-8: {name}", exception); }
                        AssertMetadataText(name, text);
                    }
                }
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception) { throw new InvalidDataException("Symbol ZIP inspection failed closed.", exception); }
        }

        private static string ParsePackageId(string text, string source)
        {
            try
            {
                var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
                var ids = document.Descendants().Where(static element => element.Name.LocalName == "id")
                    .Select(static element => element.Value).Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
                if (ids.Length != 1) throw new InvalidDataException($"{source} must contain exactly one package metadata id.");
                return ids[0];
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception) { throw new InvalidDataException($"Invalid nuspec metadata: {source}", exception); }
        }

        private static bool IsPackageTextMetadata(string name)
        {
            var extension = Path.GetExtension(name);
            return extension.Equals(".nuspec", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".config", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(name).StartsWith("README", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSafeArchiveEntryName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('\0')) return false;
            // Archive names are slash-separated and must be checked before any
            // normalization.  Backslash separators, roots, URI/drive forms,
            // duplicate separators, and dot segments are never safe.
            if (rawName.Contains('\\') || rawName.StartsWith("/", StringComparison.Ordinal)) return false;
            if (Regex.IsMatch(rawName, @"^[A-Za-z]:", RegexOptions.CultureInvariant)
                || Regex.IsMatch(rawName, @"^[A-Za-z][A-Za-z0-9+.-]*://", RegexOptions.CultureInvariant)) return false;
            var segments = rawName.Split('/');
            for (var index = 0; index < segments.Length; index++)
            {
                if (segments[index] is "." or "..") return false;
                if (segments[index].Length == 0 && index != segments.Length - 1) return false;
            }
            return true;
        }

        internal static bool IsSafePortablePdbDocumentPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var normalized = Normalize(path);
            if (normalized.StartsWith("/_/", StringComparison.Ordinal)) normalized = normalized[3..];
            if (Regex.IsMatch(normalized, @"^[A-Za-z][A-Za-z0-9+.-]*://", RegexOptions.CultureInvariant)) return false;
            if (normalized.StartsWith("/", StringComparison.Ordinal)
                || Regex.IsMatch(normalized, @"^[A-Za-z]:/", RegexOptions.CultureInvariant)
                || normalized.StartsWith("//", StringComparison.Ordinal)) return false;
            return normalized.Split('/').All(segment => segment is not ".." and not ".")
                && !string.IsNullOrWhiteSpace(normalized);
        }

        internal static void AssertPortablePdbDocuments(string source, byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var provider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream(stream);
                var reader = provider.GetMetadataReader();
                foreach (var documentHandle in reader.Documents)
                {
                    var document = reader.GetDocument(documentHandle);
                    var path = reader.GetString(document.Name);
                    if (!IsSafePortablePdbDocumentPath(path))
                        throw new InvalidDataException($"{source} contains a rooted/local PDB document path: {path}");
                }
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception)
            {
                throw new InvalidDataException($"{source} is not a valid portable PDB or could not be inspected.", exception);
            }
        }

        internal static void AssertSourceLinkMapping(
            IReadOnlyCollection<string> documentPaths,
            IReadOnlyDictionary<string, string> mappings,
            string expectedCommit)
        {
            if (documentPaths.Count == 0 || mappings.Count != 1 || !mappings.TryGetValue("/_/*", out var url)
                || !string.Equals(url, $"https://raw.githubusercontent.com/kuga00/Mosaica/{expectedCommit}/*", StringComparison.Ordinal))
                throw new InvalidDataException("Source Link mapping is not the canonical commit mapping.");
            foreach (var path in documentPaths)
            {
                if (!path.StartsWith("/_/", StringComparison.Ordinal)
                    || !IsSafePortablePdbDocumentPath(path))
                    throw new InvalidDataException($"PDB document has no canonical Source Link mapping: {path}");
            }
        }

        internal static bool IsSamplePath(string path) =>
            Normalize(path).Split('/').Contains("samples", StringComparer.OrdinalIgnoreCase);

        internal static bool IsWithin(string parent, string candidate)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var parentPath = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidatePath = Path.GetFullPath(candidate);
            return candidatePath.StartsWith(parentPath, comparison);
        }


        private static string Normalize(string value) => value.Replace('\\', '/');

    }

    private static string[] GitLines(string root, params string[] arguments)
    {
        var result = Git(root, arguments);
        if (result.ExitCode != 0) throw new InvalidDataException(result.Output);
        return result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static path => path.Replace('\\', '/')).ToArray();
    }


    private static (int ExitCode, string Output) Git(string workingDirectory, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("safe.directory=" + workingDirectory.Replace('\\', '/'));
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        Assert.True(process.Start());
        var timeout = TimeSpan.FromSeconds(10);
        var result = WaitForCommandAsync(process, timeout).GetAwaiter().GetResult();
        if (result.TimedOut)
            throw new TimeoutException($"git exceeded {timeout}. {result.Error}");
        return (process.ExitCode, process.ExitCode == 0 ? result.Output : result.Output + result.Error);
    }

    private static string Repo(string path)
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
            directory = Directory.GetParent(directory)?.FullName;
        }
        throw new FileNotFoundException(path);
    }

    private static string RepoDirectory()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory, "Mosaica.slnx"))) return directory;
            directory = Directory.GetParent(directory)?.FullName;
        }
        throw new DirectoryNotFoundException();
    }

}
