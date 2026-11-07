using System.Text.RegularExpressions;

namespace Mosaica.Demo.Avalonia.Tests;

[Trait("Category", "P8Acceptance")]
public sealed class CanonicalSampleDocumentationTests
{
    [Fact]
    public void A9_PublicCompositionRejectsInternalLegacyAndReflectionShapes()
    {
        var readme = File.ReadAllText(Repo("samples/Mosaica.Demo.Avalonia/README.md"));
        var composition = Assert.Single(ExtractBlocks(readme), static block =>
            string.Equals(block.Info.Trim(), "csharp public-composition", StringComparison.Ordinal));
        AssertPublicOnly(composition.Body);

        Assert.Throws<InvalidDataException>(() => AssertPublicOnly(composition.Body + "\ncontrol.Controller;"));
        Assert.Throws<InvalidDataException>(() => AssertPublicOnly(composition.Body + "\nvar t = typeof(MapControl);"));
        Assert.Throws<InvalidDataException>(() => AssertPublicOnly(composition.Body + "\ncontrol.Source = null;"));
    }

    private static void AssertPublicOnly(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidDataException("The public composition block is empty.");
        var forbidden = new[]
        {
            "Mosaica.Demo.Avalonia",
            "ForTesting",
            "System.Reflection",
            "BindingFlags",
            "GetType(",
            "typeof(",
            "Controller",
        };
        foreach (var value in forbidden)
        {
            if (source.Contains(value, StringComparison.Ordinal))
                throw new InvalidDataException($"The composition contains forbidden internal shape: {value}");
        }

        if (Regex.IsMatch(source, @"(?im)\b(?:control|mapControl)\.(?:Source|Style|Center|Zoom)\s*=\s*",
            RegexOptions.CultureInvariant))
            throw new InvalidDataException("The composition assigns a legacy MapControl property.");

        foreach (var required in new[]
        {
            "MapControl", "MapModel", "MapContent", "MapAssetBinding", "CreatePresentationAdapter", "MapCamera", "MapViewport",
            "SetContent", "MapOverlay", "ReplaceOverlays", "PmTilesMapSourceBinding", "StartAsync", "HitTest", "DisposeAsync",
        })
        {
            if (!source.Contains(required, StringComparison.Ordinal))
                throw new InvalidDataException($"The composition is missing public API {required}.");
        }
    }

    private static IReadOnlyList<FencedBlock> ExtractBlocks(string text)
    {
        var matches = Regex.Matches(
            text,
            @"(?ms)^```(?<info>[^\r\n]*)\r?\n(?<body>.*?)^```[ \t]*$",
            RegexOptions.CultureInvariant);
        return matches.Select(match => new FencedBlock(
            match.Groups["info"].Value,
            match.Groups["body"].Value)).ToArray();
    }

    private static string Repo(string relativePath) => Path.Combine(RepoDirectory(), relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static string RepoDirectory() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private sealed record FencedBlock(string Info, string Body);
}
