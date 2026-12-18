using System.Text.RegularExpressions;

namespace Mosaica.Packaging.Tests;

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
    public void A5_PackageOnlyConsumerUsesExactLocalBoundary()
    {
        PackagingTests.AssertPublicReferences(Root(), "eng/fixtures/s7b-consumer/PackageOnlyConsumer.csproj");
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
        var assignments = Regex.Matches(script, @"(?im)^\s*\$candidateEligible\s*=\s*([^\r\n]+)");
        if (assignments.Count != 1 || assignments[0].Groups[1].Value.Trim() !=
            "$worktreeClean -and $changelogTrackedInHead -and $sourceTreeMatchesHead")
            throw new InvalidDataException("Unexpected candidate eligibility expression.");
        PackagingTests.CheckEligibility(assignments[0].Groups[1].Value.Trim());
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
