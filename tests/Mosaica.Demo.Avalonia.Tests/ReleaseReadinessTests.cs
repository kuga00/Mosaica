using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class ReleaseReadinessTests
{
    private static readonly string[] PackageIds = ["Mosaica", "Mosaica.Avalonia"];

    [Fact]
    public void A2_PackageProvenanceAndSourceLinkAuditAreIndependentContracts()
    {
        var root = Root();
        var script = File.ReadAllText(Path.Combine(root, "eng", "pack-local-release-candidate.ps1"));
        AssertPackAuditContract(script);
        AssertProvenanceContract(script);
        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        AssertSourceLinkProps(props);

        var packageMutation = script.Replace("$packageSpecs.Count -ne 2", "$packageSpecs.Count -ne 3", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertPackAuditContract(packageMutation));
        var sourceLinkMutation = script.Replace("$sourceLinkKind", "sourceLinkRecordKindRemoved", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertPackAuditContract(sourceLinkMutation));
        var propsMutation = props.Replace("<EmbedUntrackedSources>true</EmbedUntrackedSources>", string.Empty, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertSourceLinkProps(propsMutation));
        var provenanceMutation = script.Replace(
            "$candidateEligible = $worktreeClean -and $changelogTrackedInHead -and $sourceTreeMatchesHead",
            "$candidateEligible = $true",
            StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertProvenanceContract(provenanceMutation));
    }

    [Fact]
    public void A2_ReleaseManifestSchemaKeepsTwoPackagePairsAndUntestedFields()
    {
        var fixture = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["version"] = "0.1.0-preview.1",
            ["repository"] = "https://github.com/kuga00/Mosaica",
            ["head"] = new string('a', 40),
            ["tree"] = new string('b', 40),
            ["sourceState"] = new JsonObject { ["worktreeClean"] = true, ["changelogTrackedInHead"] = true, ["sourceTreeMatchesHead"] = true },
            ["signature"] = new JsonObject { ["status"] = "unsigned-preview" },
            ["sourceLink"] = new JsonObject { ["status"] = "passed" },
            ["releaseNotes"] = new JsonObject { ["status"] = "passed" },
            ["nativeRuntime"] = new JsonObject { ["status"] = "not-tested" },
            ["trimming"] = new JsonObject { ["status"] = "not-tested" },
            ["nativeAot"] = new JsonObject { ["status"] = "not-tested" },
            ["decision"] = new JsonObject { ["outcome"] = "hold" },
        };
        var packages = new JsonArray();
        foreach (var id in PackageIds.Order(StringComparer.Ordinal))
        {
            packages.Add(new JsonObject
            {
                ["id"] = id,
                ["version"] = "0.1.0-preview.1",
                ["nupkg"] = new JsonObject { ["file"] = $"{id}.0.1.0-preview.1.nupkg", ["sha256"] = new string('c', 64) },
                ["snupkg"] = new JsonObject { ["file"] = $"{id}.0.1.0-preview.1.snupkg", ["sha256"] = new string('d', 64) },
            });
        }
        fixture["packages"] = packages;
        var json = fixture.ToJsonString();
        AssertManifestContract(json);

        // Provenance is a semantic union of the three source-state facts, not
        // an independent status string.  Exercise both branches so a marker
        // or manifest cannot promote a dirty/untracked source (or hide a
        // clean, commit-addressed source) by wording alone.
        var dirtyAudit = JsonNode.Parse(json)!.AsObject();
        dirtyAudit["sourceState"] = new JsonObject
        {
            ["worktreeClean"] = false, ["changelogTrackedInHead"] = false, ["sourceTreeMatchesHead"] = false,
        };
        dirtyAudit["sourceLink"]!["status"] = "audit-only";
        dirtyAudit["releaseNotes"]!["status"] = "audit-only";
        AssertManifestContract(dirtyAudit.ToJsonString());

        var dirtyPromoted = dirtyAudit.DeepClone().AsObject();
        dirtyPromoted["sourceLink"]!["status"] = "passed";
        dirtyPromoted["releaseNotes"]!["status"] = "passed";
        Assert.Throws<InvalidDataException>(() => AssertManifestContract(dirtyPromoted.ToJsonString()));

        var cleanAudit = JsonNode.Parse(json)!.AsObject();
        cleanAudit["sourceLink"]!["status"] = "audit-only";
        cleanAudit["releaseNotes"]!["status"] = "audit-only";
        Assert.Throws<InvalidDataException>(() => AssertManifestContract(cleanAudit.ToJsonString()));

        packages.RemoveAt(PackageIds.Length - 1);
        Assert.Throws<InvalidDataException>(() => AssertManifestContract(fixture.ToJsonString()));
        packages.Add(new JsonObject
        {
            ["id"] = PackageIds[^1],
            ["version"] = "0.1.0-preview.1",
            ["nupkg"] = new JsonObject { ["file"] = "x.nupkg", ["sha256"] = new string('c', 64) },
            ["snupkg"] = new JsonObject { ["file"] = "x.snupkg", ["sha256"] = new string('d', 64) },
        });
        ((JsonObject)fixture["nativeRuntime"]!)!["status"] = "passed";
        Assert.Throws<InvalidDataException>(() => AssertManifestContract(fixture.ToJsonString()));
    }

    [Fact]
    public void A2_ReleaseManifestDigestsMatchArchiveBytesAndRejectCrossFileDigest()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mosaica-release-digest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var packages = new JsonArray();
            foreach (var id in PackageIds.Order(StringComparer.Ordinal))
            {
                var nupkg = $"{id}.0.1.0-preview.1.nupkg";
                var snupkg = $"{id}.0.1.0-preview.1.snupkg";
                var nupkgBytes = System.Text.Encoding.UTF8.GetBytes("nupkg:" + id);
                var snupkgBytes = System.Text.Encoding.UTF8.GetBytes("snupkg:" + id);
                File.WriteAllBytes(Path.Combine(directory, nupkg), nupkgBytes);
                File.WriteAllBytes(Path.Combine(directory, snupkg), snupkgBytes);
                packages.Add(new JsonObject
                {
                    ["id"] = id,
                    ["version"] = "0.1.0-preview.1",
                    ["nupkg"] = new JsonObject { ["file"] = nupkg, ["sha256"] = Convert.ToHexString(SHA256.HashData(nupkgBytes)).ToLowerInvariant() },
                    ["snupkg"] = new JsonObject { ["file"] = snupkg, ["sha256"] = Convert.ToHexString(SHA256.HashData(snupkgBytes)).ToLowerInvariant() },
                });
            }

            var fixture = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["version"] = "0.1.0-preview.1",
                ["head"] = new string('a', 40),
                ["tree"] = new string('b', 40),
                ["sourceState"] = new JsonObject { ["worktreeClean"] = true, ["changelogTrackedInHead"] = true, ["sourceTreeMatchesHead"] = true },
                ["signature"] = new JsonObject { ["status"] = "unsigned-preview" },
                ["sourceLink"] = new JsonObject { ["status"] = "passed" },
                ["releaseNotes"] = new JsonObject { ["status"] = "passed" },
                ["nativeRuntime"] = new JsonObject { ["status"] = "not-tested" },
                ["trimming"] = new JsonObject { ["status"] = "not-tested" },
                ["nativeAot"] = new JsonObject { ["status"] = "not-tested" },
                ["decision"] = new JsonObject { ["outcome"] = "hold" },
                ["packages"] = packages,
            };
            AssertManifestDigests(fixture.ToJsonString(), directory);

            var first = (JsonObject)packages[0]!;
            first["nupkg"]!["sha256"] = ((JsonObject)packages[1]!["nupkg"]!)!["sha256"]!.GetValue<string>();
            Assert.Throws<InvalidDataException>(() => AssertManifestDigests(fixture.ToJsonString(), directory));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void A3_AuditSurfaceCannotPublishOrPackageSamples()
    {
        var root = Root();
        var script = File.ReadAllText(Path.Combine(root, "eng", "pack-local-release-candidate.ps1"));
        AssertNonPublication(script);

        var sample = File.ReadAllText(Path.Combine(root, "samples", "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", sample, StringComparison.Ordinal);
        Assert.Contains("<IsPublishable>false</IsPublishable>", sample, StringComparison.Ordinal);

        var mutation = script + "\n dotnet nuget push candidate.nupkg\n";
        Assert.Throws<InvalidDataException>(() => AssertNonPublication(mutation));
        var sampleMutation = sample.Replace("<IsPackable>false</IsPackable>", "<IsPackable>true</IsPackable>", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertSampleBoundary(sampleMutation));
    }

    [Fact]
    public void PackageProbeDisablesUserPathRegistrationAndRestoresCallerValue()
    {
        var script = File.ReadAllText(Path.Combine(Root(), "eng", "pack-local-release-candidate.ps1")).ReplaceLineEndings("\n");
        const string save = "$originalAddGlobalToolsToPath = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";
        const string disable = "$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'";
        const string restore = "if ($null -eq $originalAddGlobalToolsToPath) { Remove-Item Env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ErrorAction SilentlyContinue } else { $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $originalAddGlobalToolsToPath }";
        var saveIndex = script.IndexOf(save, StringComparison.Ordinal);
        var homeIndex = script.IndexOf("$env:DOTNET_CLI_HOME = $isolatedDotNetHome", StringComparison.Ordinal);
        var disableIndex = script.IndexOf(disable, StringComparison.Ordinal);
        var restoreCommandIndex = script.IndexOf("Invoke-DotNet @('restore', $consumerProject", StringComparison.Ordinal);
        var finallyIndex = script.LastIndexOf("finally {", StringComparison.Ordinal);
        var restoreIndex = script.IndexOf(restore, StringComparison.Ordinal);
        Assert.True(saveIndex >= 0 && saveIndex < homeIndex && homeIndex < disableIndex
            && disableIndex < restoreCommandIndex && restoreCommandIndex < finallyIndex && finallyIndex < restoreIndex);
    }

    [Fact]
    public void A5_PackageOnlyConsumerUsesExactLocalBoundary()
    {
        var script = File.ReadAllText(Path.Combine(Root(), "eng", "pack-local-release-candidate.ps1"));
        var start = script.IndexOf("$consumerCode = @'", StringComparison.Ordinal);
        var end = script.IndexOf("'@", start + 1, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "consumer source here-string is missing");
        var consumer = script[(start + "$consumerCode = @'".Length)..end];
        AssertConsumerBoundary(consumer, script);

        var mutation = consumer.Replace("using Mosaica.Control;", "<ProjectReference Include=\"repo.csproj\" />\nusing Mosaica.Control;", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertConsumerBoundary(mutation, script));
    }

    private static void AssertPackAuditContract(string script)
    {
        var shared = File.ReadAllText(Path.Combine(Root(), "eng", "s7b-pack.ps1"));
        foreach (var id in PackageIds)
            if (!shared.Contains($"Id = '{id}'", StringComparison.Ordinal))
                throw new InvalidDataException($"package id missing: {id}");
        foreach (var phrase in new[]
        {
            "$packageSpecs.Count -ne 2", "Expected exactly two package specifications",
            "release-manifest.json", "$sourceLinkKind", "Source Link document",
            "PackageReleaseNotes=$releaseNotesUrl", "PublishRepositoryUrl=true",
            "EmbedUntrackedSources=true", "worktreeClean", "changelogTrackedInHead", "sourceTreeMatchesHead",
            "audit-only", "noncandidate", "releaseNotes", "nativeRuntime",
            "trimming", "nativeAot", "unsigned-preview", "decision =",
            "HEAD^{tree}", "git diff --check",
        })
            if (!script.Contains(phrase, StringComparison.OrdinalIgnoreCase) &&
                !shared.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"pack audit contract is missing '{phrase}'");
    }

    private static void AssertSourceLinkProps(string props)
    {
        foreach (var phrase in new[] { "<PublishRepositoryUrl>true</PublishRepositoryUrl>", "<EmbedUntrackedSources>true</EmbedUntrackedSources>" })
            if (!props.Contains(phrase, StringComparison.Ordinal))
                throw new InvalidDataException($"common Source Link property is missing: {phrase}");
    }

    private static void AssertProvenanceContract(string script)
    {
        foreach (var phrase in new[]
        {
            "$candidateEligible = $worktreeClean -and $changelogTrackedInHead -and $sourceTreeMatchesHead",
            "$provenanceStatus = if ($candidateEligible) { 'passed' } else { 'audit-only' }",
            "$sourceLinkManifestStatus = $provenanceStatus",
            "$releaseNotesManifestStatus = $provenanceStatus",
            "audit-only noncandidate",
            "worktreeClean = $worktreeClean; changelogTrackedInHead = $changelogTrackedInHead; sourceTreeMatchesHead = $sourceTreeMatchesHead",
        })
            if (!script.Contains(phrase, StringComparison.Ordinal))
                throw new InvalidDataException($"provenance contract is missing '{phrase}'");
        if (script.Contains("$candidateEligible = $true", StringComparison.Ordinal))
            throw new InvalidDataException("dirty worktree was promoted to candidate");
    }

    private static void AssertNonPublication(string script)
    {
        if (Regex.IsMatch(script, "(?i)\\b(?:dotnet\\s+)?nuget\\s+push\\b|\\bgh\\s+release\\b|\\bgit\\s+(?:tag|push|commit)\\b|Get-Credential|ConvertTo-SecureString"))
            throw new InvalidDataException("release audit contains a publication or credential operation");
        if (script.Contains("$env:", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(script, "(?i)env:(?:NUGET|GITHUB|API|TOKEN|SECRET|PASSWORD)"))
            throw new InvalidDataException("release audit reads publication credentials");
    }

    private static void AssertManifestContract(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("version").GetString() != "0.1.0-preview.1" ||
            root.GetProperty("head").GetString() is not { Length: 40 } head ||
            !Regex.IsMatch(head, "^[0-9a-f]{40}$") ||
            root.GetProperty("tree").GetString() is not { Length: 40 } tree ||
            !Regex.IsMatch(tree, "^[0-9a-f]{40}$"))
            throw new InvalidDataException("manifest identity is not canonical");
        var packages = root.GetProperty("packages").EnumerateArray().ToArray();
        if (packages.Length != PackageIds.Length ||
            !packages.Select(static package => package.GetProperty("id").GetString()!).SequenceEqual(PackageIds.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("manifest package set is not the exact two-package set");
        var packageIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in packages)
        {
            var id = package.GetProperty("id").GetString()!;
            if (!packageIds.Add(id) || package.GetProperty("version").GetString() != "0.1.0-preview.1" ||
                package.GetProperty("nupkg").GetProperty("file").GetString() != $"{id}.0.1.0-preview.1.nupkg" ||
                package.GetProperty("snupkg").GetProperty("file").GetString() != $"{id}.0.1.0-preview.1.snupkg" ||
                !Regex.IsMatch(package.GetProperty("nupkg").GetProperty("sha256").GetString() ?? string.Empty, "^[0-9a-f]{64}$") ||
                !Regex.IsMatch(package.GetProperty("snupkg").GetProperty("sha256").GetString() ?? string.Empty, "^[0-9a-f]{64}$"))
                throw new InvalidDataException("manifest package digest/version is invalid");
        }
        var sourceState = root.GetProperty("sourceState");
        var clean = sourceState.GetProperty("worktreeClean").GetBoolean();
        var changelogTracked = sourceState.GetProperty("changelogTrackedInHead").GetBoolean();
        var sourceTreeMatches = sourceState.GetProperty("sourceTreeMatchesHead").GetBoolean();
        var sourceLinkStatus = root.GetProperty("sourceLink").GetProperty("status").GetString();
        var releaseNotesStatus = root.GetProperty("releaseNotes").GetProperty("status").GetString();
        var expectedProvenance = clean && changelogTracked && sourceTreeMatches ? "passed" : "audit-only";
        if (sourceLinkStatus != expectedProvenance || releaseNotesStatus != expectedProvenance)
            throw new InvalidDataException("manifest provenance status is inconsistent with source state");
        if (root.GetProperty("signature").GetProperty("status").GetString() != "unsigned-preview" ||
            root.GetProperty("nativeRuntime").GetProperty("status").GetString() != "not-tested" ||
            root.GetProperty("trimming").GetProperty("status").GetString() != "not-tested" ||
            root.GetProperty("nativeAot").GetProperty("status").GetString() != "not-tested" ||
            root.GetProperty("decision").GetProperty("outcome").GetString() != "hold")
            throw new InvalidDataException("manifest release state is unsafe");
        AssertNoMachineData(json);
    }

    private static void AssertSampleBoundary(string project)
    {
        if (!project.Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal) ||
            !project.Contains("<IsPublishable>false</IsPublishable>", StringComparison.Ordinal))
            throw new InvalidDataException("sample/test project is packageable");
    }

    private static void AssertConsumerBoundary(string consumer, string script)
    {
        if (consumer.Contains("ProjectReference", StringComparison.OrdinalIgnoreCase) ||
            consumer.Contains("InternalsVisibleTo", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("package-only consumer crosses the repository boundary");
        foreach (var phrase in new[] { "MapStyle.LoadAsync(", "control.SetMapStyle(", "MapMarker", "MapPolyline", "MapPolygon", "HitTest(" })
            if (!consumer.Contains(phrase, StringComparison.Ordinal))
                throw new InvalidDataException($"consumer composition is missing '{phrase}'");
        foreach (var phrase in new[] { "<clear />", "mosaica-local", "external-seed", "Mosaica.*", "Write-MosaicaAssemblyHashes" })
            if (!script.Contains(phrase, StringComparison.Ordinal))
                throw new InvalidDataException($"isolated feed contract is missing '{phrase}'");
    }

    private static void AssertManifestDigests(string json, string directory)
    {
        using var document = JsonDocument.Parse(json);
        var packages = document.RootElement.GetProperty("packages").EnumerateArray().ToArray();
        if (packages.Length != PackageIds.Length) throw new InvalidDataException("manifest package count is not canonical");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in packages)
        {
            var id = package.GetProperty("id").GetString()!;
            if (!seen.Add(id) || !PackageIds.Contains(id, StringComparer.Ordinal)) throw new InvalidDataException("manifest package identity is not unique");
            foreach (var kind in new[] { "nupkg", "snupkg" })
            {
                var artifact = package.GetProperty(kind);
                var file = artifact.GetProperty("file").GetString()!;
                var expected = $"{id}.0.1.0-preview.1.{kind}";
                if (!string.Equals(file, expected, StringComparison.Ordinal) || Path.GetFileName(file) != file)
                    throw new InvalidDataException("manifest artifact filename is not canonical");
                var path = Path.Combine(directory, file);
                if (!File.Exists(path)) throw new InvalidDataException("manifest artifact is missing");
                var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                if (!string.Equals(actual, artifact.GetProperty("sha256").GetString(), StringComparison.Ordinal))
                    throw new InvalidDataException("manifest digest does not match archive bytes");
            }
        }
    }

    private static void AssertNoMachineData(string text)
    {
        if (Regex.IsMatch(text, "(?i)japan-20260806|C:\\\\Users\\\\|C:/Users/|/Users/[^ ]+|/home/[^ ]+|(?:api[_-]?key|secret|password|token)\\s*[:=]"))
            throw new InvalidDataException("release text contains machine, fixture, or secret-like data");
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Mosaica.slnx was not found");
    }
}
