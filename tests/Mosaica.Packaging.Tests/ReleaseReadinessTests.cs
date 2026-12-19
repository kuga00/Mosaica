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

    [Fact]
    public void DesktopRestoreAcceptsLocalPathsWithAtSigns()
    {
        var path = Path.Combine(Path.GetTempPath(), "dev@example", "mosaica-local");
        Assert.Equal(path, DesktopCheck.LocalSource(path));
        Assert.Equal(path, DesktopCheck.LocalSource(new Uri(path).AbsoluteUri));
    }

    [Theory]
    [InlineData("https://user:secret@example.org/feed")]
    [InlineData("file://user:secret@example.org/feed")]
    [InlineData("https://example.org/feed")]
    [InlineData("file:///tmp/../feed")]
    public void DesktopRestoreRejectsUnsafeSources(string source)
    {
        var error = Assert.Throws<InvalidDataException>(() => DesktopCheck.LocalSource(source));
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void DesktopRestoreRespectsLocalPathCasing()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var feed = directory.CreateSubdirectory("feed").FullName;
            var other = Path.Combine(directory.FullName, "FEED");
            Assert.Equal(Directory.Exists(other), DesktopCheck.SamePath(feed, other));
        }
        finally { directory.Delete(true); }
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
