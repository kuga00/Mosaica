using System.Text.Json;

namespace Mosaica.Packaging.Tests;

public sealed class ReleaseReadinessTests
{
    [Fact]
    public void A2_PackageProvenanceAndSourceLinkAuditAreIndependentContracts()
    {
        AssertSourceLinkProps(File.ReadAllText(Path.Combine(Root(), "Directory.Build.props")));
        for (var flags = 0; flags < 8; flags++)
        {
            var state = PackageTool.Provenance((flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
            Assert.Equal(flags == 7, state.Eligible);
            var manifest = JsonSerializer.SerializeToElement(
                PackageTool.Manifest("head", "tree", "notes", state, Array.Empty<object>()));
            var expected = flags == 7 ? "passed" : "audit-only";
            Assert.Equal(expected, manifest.GetProperty("sourceLink").GetProperty("status").GetString());
            Assert.Equal(expected, manifest.GetProperty("releaseNotes").GetProperty("status").GetString());
            Assert.Equal("hold", manifest.GetProperty("decision").GetProperty("outcome").GetString());
        }
    }

    [Fact]
    public void A5_PackageOnlyConsumerUsesExactLocalBoundary()
    {
        PackagingTests.AssertPublicReferences(Root(), "eng/fixtures/s7b-consumer/PackageOnlyConsumer.csproj");
    }

    private static void AssertSourceLinkProps(string props)
    {
        foreach (var phrase in new[] { "<PublishRepositoryUrl>true</PublishRepositoryUrl>", "<EmbedUntrackedSources>true</EmbedUntrackedSources>" })
            if (!props.Contains(phrase, StringComparison.Ordinal))
                throw new InvalidDataException($"common Source Link property is missing: {phrase}");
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
