using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Mosaica.Hosting.Skia;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void HostingFriendAssembliesIncludeOnlyTheApprovedInternalConsumers()
    {
        var friends = typeof(MapSession).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Mosaica.Hosting.Skia.Tests", "Mosaica.UI.Avalonia" },
            friends);
    }

    [Fact]
    public void HostingSurfaceIsLimitedToSessionFrameAndInvalidationPayload()
    {
        var actual = typeof(MapSession).Assembly
            .GetExportedTypes()
            .Where(static type => type.Namespace == "Mosaica.Hosting.Skia")
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                typeof(MapFrame),
                typeof(MapFrameInvalidatedEventArgs),
                typeof(MapSession),
            }.OrderBy(static type => type.FullName, StringComparer.Ordinal),
            actual);
    }

    [Fact]
    public void InvalidationPayloadContainsOnlyGenerationAndSubmissionRevision()
    {
        var properties = typeof(MapFrameInvalidatedEventArgs)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static property => property.Name)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "Generation", "SubmissionRevision" }, properties);
    }

    [Fact]
    public void ScopeManifestLeavesExistingWorldXyUserArtifactUntouched()
    {
        const string worldXyRelativePath = "src/Mosaica.Core/WorldXY.cs";
        const string expectedHash =
            "8f1b5cc5cef40c79fd71e32ac576fdc3aaee9d30229291f39a8a8bff4b445c75";
        var root = FindRepositoryRoot();
        var manifest = new[]
        {
            "src/Mosaica.Hosting.Skia/MapSession.cs",
            "tests/Mosaica.Hosting.Skia.Tests/PerformanceProtocolTests.cs",
        };

        Assert.DoesNotContain(worldXyRelativePath, manifest, StringComparer.Ordinal);
        var hash = Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(Path.Combine(root, worldXyRelativePath))))
            .ToLowerInvariant();
        Assert.Equal(expectedHash, hash);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Mosaica repository root was not found.");
    }
}
