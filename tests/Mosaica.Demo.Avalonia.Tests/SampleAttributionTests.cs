using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Threading;
using Mosaica.Demo.Avalonia;
using Mosaica.PmTiles;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Demo.Avalonia.Tests;

[Trait("Category", "P8Acceptance")]
public sealed class SampleAttributionTests
{
    [Fact]
    public void A7_ReadmeAndProjectExposeCanonicalSourceOnlyPublication()
    {
        var readme = File.ReadAllText(Repo("README.md"));
        PublicationBoundary.AssertRootReadme(readme);
        var sampleReadme = File.ReadAllText(Repo("samples/Mosaica.Demo.Avalonia/README.md"));
        PublicationBoundary.AssertSampleReadme(sampleReadme);
        var project = File.ReadAllText(Repo("samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", project, StringComparison.Ordinal);
        Assert.Contains("<IsPublishable>false</IsPublishable>", project, StringComparison.Ordinal);
        var mediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".mp4", ".webm", ".mp3", ".wav",
        };
        Assert.DoesNotContain(Directory.EnumerateFiles(RepoDirectory(), "*", SearchOption.AllDirectories),
            path => mediaExtensions.Contains(Path.GetExtension(path))
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    [Fact]
    public void A1_FixtureInventoryIsRemovedAndDocsAreUniformlyIgnored()
    {
        var root = RepoDirectory();
        var provenance = "docs/licenses/sample-data-provenance.md";
        Assert.False(File.Exists(Path.Combine(root, provenance)));
        var ignored = Git(root, "check-ignore", "--no-index", provenance);
        Assert.Equal(0, ignored.ExitCode);
        var ignoreText = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.Contains("docs/", ignoreText, StringComparison.Ordinal);
        Assert.DoesNotContain("!docs", ignoreText, StringComparison.Ordinal);

        var tracked = Git(root, "ls-files", "--", provenance);
        var deleted = Git(root, "ls-files", "--deleted", "--", provenance);
        Assert.True(string.IsNullOrWhiteSpace(tracked.Output)
            || deleted.Output.Replace('\\', '/').Contains(provenance, StringComparison.Ordinal));

        var fixtureProbes = new[]
        {
            (Value: "japan-" + "20260806.attribution.json", Allowed: Array.Empty<string>()),
            (Value: "5bfd3dcd24ea8bff" + "8f0e02eb228a20c3a8cd5d26a3eee104a42f8d50c18348c1", Allowed: new[]
            {
                "tests/Mosaica.Style.Tests/StyleCompilerB1Tests.cs",
                "tests/Mosaica.Style.Tests/StyleCompilerS2Tests.cs",
            }),
            (Value: "ee42e18b87cf0145" + "8f25885ad92873baec31e2fe0c141b0857e7ba47e0dfafd3", Allowed: Array.Empty<string>()),
            (Value: "Zone." + "Identifier", Allowed: Array.Empty<string>()),
        };
        Assert.All(fixtureProbes, probe =>
        {
            var grep = Git(root, "grep", "-l", "--fixed-strings", probe.Value, "--");
            var matches = grep.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static path => path.Replace('\\', '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(probe.Allowed.Order(StringComparer.Ordinal), matches);
            Assert.Equal(matches.Length == 0 ? 1 : 0, grep.ExitCode);
        });
    }

    [Fact]
    public void A2_ExplicitOsmGsiCustomAndOpenmaptilesNamedProvidersRemainLossless()
    {
        var cases = new[]
        {
            (Provider: "osm-declared", Display: "© OpenStreetMap contributors", Label: "Copyright and ODbL", Uri: "https://synthetic.invalid/osm-copyright", IsOsm: true),
            (Provider: "gsi-declared", Display: "国土地理院 synthetic credit", Label: "GSI synthetic terms", Uri: "https://synthetic.invalid/gsi-terms", IsOsm: false),
            (Provider: "custom-declared", Display: "Acme survey data", Label: "Acme data license", Uri: "https://synthetic.invalid/acme-license", IsOsm: false),
            (Provider: "openmaptiles", Display: "Private non-OSM tiles", Label: "Private tile license", Uri: "https://synthetic.invalid/private-license", IsOsm: false),
        };

        foreach (var value in cases)
        {
            var entries = $$"""
              {"providerId":"{{value.Provider}}","displayText":"{{value.Display}}","appliesTo":["data","style"],"links":[{"kind":"License","label":"{{value.Label}}","uri":"{{value.Uri}}"}]}
            """;
            var entry = Assert.Single(SampleAttributionManifest.Parse(
                Encoding.UTF8.GetBytes(ValidManifest(entries: entries))).Snapshot.Entries);
            Assert.Equal(value.Provider, entry.ProviderId);
            Assert.Equal(value.Display, entry.DisplayText);
            var link = Assert.Single(entry.Links);
            Assert.Equal(value.Label, link.Label);
            Assert.Equal(value.Uri, link.Uri.AbsoluteUri.TrimEnd('/'));
            Assert.Equal(value.IsOsm, entry.DisplayText.Contains("OpenStreetMap", StringComparison.Ordinal));
            if (!value.IsOsm)
            {
                Assert.DoesNotContain("OpenStreetMap", entry.DisplayText, StringComparison.Ordinal);
                Assert.DoesNotContain("OpenStreetMap", link.Label, StringComparison.Ordinal);
                Assert.DoesNotContain("osm", link.Uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void A2_MaximumArbitraryProviderFieldsRemainLosslessAndDoNotInferOsm()
    {
        var provider = "openmaptiles" + new string('p', 116);
        var display = new string('d', 512);
        var label = new string('l', 128);
        var identity = new string('i', 512);
        var json = ValidManifest(entries: $$"""
          {"providerId":"{{provider}}","displayText":"{{display}}","appliesTo":["data","style"],"links":[{"kind":"License","label":"{{label}}","uri":"https://synthetic.invalid/arbitrary-license"}]}
        """).Replace("Synthetic data", identity, StringComparison.Ordinal);

        var parsed = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(identity, parsed.Snapshot.Resources[0].Identity);
        var entry = Assert.Single(parsed.Snapshot.Entries);
        Assert.Equal(provider, entry.ProviderId);
        Assert.Equal(display, entry.DisplayText);
        Assert.Equal(label, Assert.Single(entry.Links).Label);
        Assert.DoesNotContain("OpenStreetMap", entry.DisplayText, StringComparison.Ordinal);
    }

    [Fact]
    public void A3_A4_ValidManifestPreservesOrderAndOnlyExactDuplicatesCollapse()
    {
        var json = ValidManifest(entries: """
          {"providerId":"p","displayText":"Data credit","appliesTo":["data","style"],"links":[{"kind":"Origin","label":"Origin","uri":"https://example.invalid/origin"},{"kind":"License","label":"Licence","uri":"https://example.invalid/license"}]},
          {"providerId":"p","displayText":"Data credit","appliesTo":["data","style"],"links":[{"kind":"Origin","label":"Origin","uri":"https://example.invalid/origin"},{"kind":"License","label":"Licence","uri":"https://example.invalid/license"}]},
          {"providerId":"p","displayText":"Terms credit","appliesTo":["style"],"links":[{"kind":"Terms","label":"Terms","uri":"https://example.invalid/terms"}]}
        """);
        var parsed = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(2, parsed.Snapshot.Entries.Count);
        Assert.Equal(new[] { "Data credit", "Terms credit" }, parsed.Snapshot.Entries.Select(static value => value.DisplayText));
        Assert.Equal(new[] { SampleAttributionLinkKind.Origin, SampleAttributionLinkKind.License }, parsed.Snapshot.Entries[0].Links.Select(static value => value.Kind));
    }

    [Fact]
    public void A5_DisplayTextRemainsLiteralPlainText()
    {
        var parsed = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("Synthetic fixture", "&lt;b&gt; literal <not-xaml>", StringComparison.Ordinal)));
        Assert.Equal("&lt;b&gt; literal <not-xaml>", Assert.Single(parsed.Snapshot.Entries).DisplayText);
    }

    [Fact]
    public Task A2_A5_PresenterRendersOnlyExplicitGsiAndCustomDeclarations() =>
        SampleLifecycleTests.RunOnUiThread(() =>
    {
        var snapshot = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest(entries: """
          {"providerId":"gsi","displayText":"国土地理院 synthetic credit","appliesTo":["data"],"links":[{"kind":"License","label":"GSI synthetic terms","uri":"https://synthetic.invalid/gsi"}]},
          {"providerId":"custom","displayText":"Acme survey credit","appliesTo":["style"],"links":[{"kind":"Terms","label":"Acme synthetic terms","uri":"https://synthetic.invalid/acme"}]}
        """))).Snapshot;
        var presenter = new SampleAttributionPresenter();
        presenter.Configure(new RecordingLauncher(), static _ => { });
        presenter.SetAttribution(snapshot);

        var content = (StackPanel)typeof(SampleAttributionPresenter).GetField(
            "_content", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(presenter)!;
        var text = content.Children.SelectMany(static child => child switch
        {
            TextBlock block => [block.Text ?? string.Empty],
            Button { Content: TextBlock block } => [block.Text ?? string.Empty],
            _ => Array.Empty<string>(),
        }).ToArray();
        Assert.Contains("国土地理院 synthetic credit", text);
        Assert.Contains("Acme survey credit", text);
        Assert.Contains("License: GSI synthetic terms", text);
        Assert.Contains("Terms: Acme synthetic terms", text);
        Assert.DoesNotContain(text, static value => value.Contains("OpenStreetMap", StringComparison.Ordinal));
        Assert.DoesNotContain(text, static value => value.Contains("OpenMapTiles", StringComparison.Ordinal));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("\"unknown\":1,", "$.unknown")]
    [InlineData("\"version\":1,", "$.version")]
    public void A3_UnknownAndDuplicatePropertiesAreRejectedWithPath(string prefix, string path)
    {
        var json = ValidManifest();
        json = json.Replace("{\"version\":1,", "{" + prefix + "\"version\":1,", StringComparison.Ordinal);
        var error = Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A3_BomIsAcceptedButInvalidUtf8TrailingCommaAndUnsafeUrisAreRejected()
    {
        var valid = Encoding.UTF8.GetBytes(ValidManifest());
        var bom = Encoding.UTF8.Preamble.ToArray().Concat(valid).ToArray();
        Assert.NotNull(SampleAttributionManifest.Parse(bom));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse([0xff]));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(
            Encoding.UTF8.GetBytes(ValidManifest().Replace("}]}", "},]}", StringComparison.Ordinal))));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(
            Encoding.UTF8.GetBytes(ValidManifest().Replace("https://example.invalid/license", "http://example.invalid/license", StringComparison.Ordinal))));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(
            Encoding.UTF8.GetBytes(ValidManifest().Replace("https://example.invalid/license", "https://user@example.invalid/license", StringComparison.Ordinal))));
    }

    [Fact]
    public void A3_ManifestByteLimitAcceptsExactBoundaryAndRejectsOneByteOver()
    {
        var json = Encoding.UTF8.GetBytes(ValidManifest());
        var exact = new byte[SampleAttributionManifest.MaxBytes];
        json.CopyTo(exact, 0);
        Array.Fill(exact, (byte)' ', json.Length, exact.Length - json.Length);
        Assert.NotNull(SampleAttributionManifest.Parse(exact));

        var over = new byte[SampleAttributionManifest.MaxBytes + 1];
        exact.CopyTo(over, 0);
        over[^1] = (byte)' ';
        var error = Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(over));
        Assert.Contains("manifest exceeds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A3_DepthCommentsAndCollectionStringBoundsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(
            Encoding.UTF8.GetBytes(ValidManifest().Replace("{\"version\":1,", "{/*comment*/\"version\":1,", StringComparison.Ordinal))));
        var deeplyNested = "{\"version\":1,\"binding\":{" + string.Concat(Enumerable.Repeat("\"x\":{", 9)) + "}}}}}}}}}}";
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(deeplyNested)));

        var tooManyResources = string.Join(',', Enumerable.Range(0, 33)
            .Select(index => "{\"id\":\"r" + index + "\",\"kind\":\"Data\",\"identity\":\"resource\"}"));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("{\"id\":\"data\",\"kind\":\"Data\",\"identity\":\"Synthetic data\"},{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", tooManyResources, StringComparison.Ordinal))));

        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("Synthetic fixture", new string('x', 513), StringComparison.Ordinal))));
        var nineLinks = string.Join(',', Enumerable.Range(0, 9)
            .Select(index => "{\"kind\":\"License\",\"label\":\"L" + index + "\",\"uri\":\"https://example.invalid/" + index + "\"}"));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("{\"kind\":\"License\",\"label\":\"Licence\",\"uri\":\"https://example.invalid/license\"}", nineLinks, StringComparison.Ordinal))));
    }

    [Fact]
    public void A3_NestedDuplicatePropertiesReportTheirExactPath()
    {
        var cases = new[]
        {
            ("\"sourceId\":\"source\",", "\"sourceId\":\"source\",\"sourceId\":\"source\",", "$.binding.sourceId"),
            ("\"id\":\"data\",", "\"id\":\"data\",\"id\":\"data\",", "$.resources[0].id"),
            ("\"kind\":\"Schema\",", "\"kind\":\"Schema\",\"kind\":\"Schema\",", "$.notApplicable[0].kind"),
            ("\"providerId\":\"synthetic\",", "\"providerId\":\"synthetic\",\"providerId\":\"synthetic\",", "$.entries[0].providerId"),
            ("\"label\":\"Licence\",", "\"label\":\"Licence\",\"label\":\"Licence\",", "$.entries[0].links[0].label"),
        };
        foreach (var (from, to, path) in cases)
        {
            var error = Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(
                Encoding.UTF8.GetBytes(ValidManifest().Replace(from, to, StringComparison.Ordinal))));
            Assert.Contains(path, error.Message, StringComparison.Ordinal);
            Assert.Contains("duplicate property", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A3_A4_SourceAttributionIsRawOrdinalNullableBindingOnly()
    {
        string?[] values = [null, "", "   ", " leading and trailing ", "<a href='x'>&credit;</a>", new string('界', 300)];
        foreach (var value in values)
        {
            var encoded = value is null ? "null" : JsonSerializer.Serialize(value);
            var style = Encoding.UTF8.GetBytes("{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://tiles.test/{z}/{x}/{y}.pbf\"],\"attribution\":" + encoded + "}},\"layers\":[]}");
            var manifest = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
                ValidManifest(styleSha: Hex(style), sourceAttribution: encoded)));
            Assert.Equal(value, manifest.Binding.SourceAttribution);
            var context = StyleDocumentContext.Load(style, new StyleBaseLocation("https://example.invalid/style.json"));
            var options = new SampleOptions("C:\\style.json", "C:\\map.pmtiles", "source", 0, 0, 0,
                AttributionManifestPath: "C:\\attribution.json");
            SampleAttributionManifest.ValidateStyleBinding(manifest, options, context, style);
            if (value is not null)
            {
                var changed = value + "x";
                var changedManifest = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
                    ValidManifest(styleSha: Hex(style), sourceAttribution: JsonSerializer.Serialize(changed))));
                var error = Assert.Throws<InvalidDataException>(() =>
                    SampleAttributionManifest.ValidateStyleBinding(changedManifest, options, context, style));
                Assert.Contains("$.binding.sourceAttribution", error.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void A3_CollectionAndUtf8FieldBoundsAreExactAndOrdered()
    {
        var resources32 = string.Join(',', Enumerable.Range(0, 32).Select(index =>
            index switch
            {
                0 => ResourceJson("data", "Data", "d"),
                1 => ResourceJson("style", "Style", "s"),
                _ => ResourceJson("r" + index, "Schema", "x"),
            }));
        var applies32 = string.Join(',', Enumerable.Range(0, 32).Select(index => JsonSerializer.Serialize(index switch { 0 => "data", 1 => "style", _ => "r" + index })));
        var exactResources = ValidManifest()
            .Replace("{\"id\":\"data\",\"kind\":\"Data\",\"identity\":\"Synthetic data\"},{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", resources32, StringComparison.Ordinal)
            .Replace("{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"},", "", StringComparison.Ordinal)
            .Replace("[\"data\",\"style\"]", "[" + applies32 + "]", StringComparison.Ordinal);
        var parsedResources = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(exactResources));
        Assert.Equal(32, parsedResources.Snapshot.Resources.Count);
        var resources33 = exactResources.Replace("] ,\"notApplicable\"", "] ,\"notApplicable\"", StringComparison.Ordinal);
        resources33 = exactResources.Replace(resources32, resources32 + "," + ResourceJson("r32", "Schema", "x"), StringComparison.Ordinal);
        AssertPathFailure(resources33, "$.resources", "count exceeds 32");

        var entries32 = string.Join(',', Enumerable.Range(0, 32).Select(index => EntryJson("p" + index, "e" + index,
            "[\"data\",\"style\"]", "[" + LinkJson("License", "l", "https://example.invalid/" + index) + "]")));
        Assert.Equal(32, SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest(entries: entries32))).Snapshot.Entries.Count);
        AssertPathFailure(ValidManifest(entries: entries32 + "," + EntryJson("p32", "e32", "[\"data\",\"style\"]", "[" + LinkJson("License", "l", "https://example.invalid/32") + "]")), "$.entries", "count exceeds 32");

        var links64Entries = string.Join(',', Enumerable.Range(0, 8).Select(entry => EntryJson("p" + entry, "e" + entry,
            "[\"data\",\"style\"]", "[" + string.Join(',', Enumerable.Range(0, 8).Select(link => LinkJson(link % 2 == 0 ? "Terms" : "License", "l" + link, $"https://example.invalid/{entry}/{link}"))) + "]")));
        var links64 = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest(entries: links64Entries)));
        Assert.Equal(64, links64.Snapshot.TotalLinkCount);
        var links65 = links64Entries + "," + EntryJson("p8", "e8", "[\"data\",\"style\"]", "[" + LinkJson("License", "l", "https://example.invalid/8/0") + "]");
        AssertPathFailure(ValidManifest(entries: links65), "$.entries[8].links", "total link count exceeds 64");

        AssertUtf8Boundary("providerId", 128, value => ValidManifest().Replace("\"providerId\":\"synthetic\"", "\"providerId\":" + JsonSerializer.Serialize(value), StringComparison.Ordinal));
        AssertUtf8Boundary("resource id", 128, value => ValidManifest().Replace("\"id\":\"data\"", "\"id\":" + JsonSerializer.Serialize(value), StringComparison.Ordinal).Replace("[\"data\",\"style\"]", "[" + JsonSerializer.Serialize(value) + ",\"style\"]", StringComparison.Ordinal));
        AssertUtf8Boundary("identity", 512, value => ValidManifest().Replace("Synthetic data", value, StringComparison.Ordinal));
        AssertUtf8Boundary("displayText", 512, value => ValidManifest().Replace("Synthetic fixture", value, StringComparison.Ordinal));
        AssertUtf8Boundary("label", 128, value => ValidManifest().Replace("Licence", value, StringComparison.Ordinal));

        var reversed = ValidManifest(entries: EntryJson("p", "e", "[\"style\",\"data\"]", "[" + LinkJson("Provider", "P", "https://example.invalid/p") + "," + LinkJson("License", "L", "https://example.invalid/l") + "," + LinkJson("Origin", "O", "https://example.invalid/o") + "]"));
        var ordered = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(reversed)).Snapshot.Entries[0];
        Assert.Equal(new[] { "style", "data" }, ordered.AppliesTo);
        Assert.Equal(new[] { SampleAttributionLinkKind.Provider, SampleAttributionLinkKind.License, SampleAttributionLinkKind.Origin }, ordered.Links.Select(static link => link.Kind));

        var uriPrefix = "https://example.invalid/";
        AssertUtf8Boundary("URI", 2048, value => ValidManifest().Replace(
            "https://example.invalid/license", uriPrefix + new string('x', value.Length - uriPrefix.Length), StringComparison.Ordinal));
    }

    [Fact]
    public void A3_NotApplicableArrayBoundIsSevenBeforeClosedSemanticValidation()
    {
        var seven = string.Join(',', new[]
        {
            "{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"}",
            "{\"kind\":\"Glyphs\",\"reason\":\"NoRuntimeGlyphReference\"}",
            "{\"kind\":\"Sprite\",\"reason\":\"NoRuntimeSpriteReference\"}",
            "{\"kind\":\"Font\",\"reason\":\"NoIndependentFontAsset\"}",
            "{\"kind\":\"Icon\",\"reason\":\"NoIndependentIconAsset\"}",
            "{\"kind\":\"Data\",\"reason\":\"x\"}",
            "{\"kind\":\"Style\",\"reason\":\"x\"}",
        });
        var sevenJson = ReplaceArray(ValidManifest(), "notApplicable", seven);
        var semantic = Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(sevenJson)));
        Assert.DoesNotContain("count exceeds 7", semantic.Message, StringComparison.Ordinal);
        var eightJson = ReplaceArray(ValidManifest(), "notApplicable", seven + ",{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"}");
        AssertPathFailure(eightJson, "$.notApplicable", "count exceeds 7");
    }

    [Fact]
    public async Task A4_StyleAndSameReaderPmTilesDigestsBindExactBytes()
    {
        var style = "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://tiles.test/{z}/{x}/{y}.pbf\"],\"attribution\":\"raw\"}},\"layers\":[{\"id\":\"l\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"x\"}]}"u8.ToArray();
        var pm = new byte[] { 1, 2, 3, 4 };
        var json = ValidManifest(
            styleSha: Hex(style), pmSha: Hex(pm), pmLength: pm.Length,
            sourceAttribution: "\"raw\"");
        var manifest = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json));
        var context = StyleDocumentContext.Load(style, new StyleBaseLocation("https://example.invalid/style.json"));
        var options = new SampleOptions("C:\\style.json", "C:\\map.pmtiles", "source", 0, 0, 0,
            AttributionManifestPath: "C:\\attribution.json");
        SampleAttributionManifest.ValidateStyleBinding(manifest, options, context, style);
        await SampleAttributionManifest.ValidatePmTilesBindingAsync(manifest, new MemoryReader(pm), CancellationToken.None);

        var changed = style.ToArray();
        changed[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() =>
            SampleAttributionManifest.ValidateStyleBinding(manifest, options, context, changed));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await SampleAttributionManifest.ValidatePmTilesBindingAsync(manifest, new MemoryReader([1, 2, 3, 5]), CancellationToken.None));
    }

    [Fact]
    public void A4_AllRolesMustBeCoveredExactlyOnceByResourceOrNotApplicable()
    {
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"},", "", StringComparison.Ordinal))));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"", "\"kind\":\"Schema\",\"reason\":\"NoIndependentFontAsset\"", StringComparison.Ordinal))));
        Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(
            ValidManifest().Replace("\"kind\":\"License\"", "\"kind\":\"Terms\"", StringComparison.Ordinal))));
    }

    [Fact]
    public void A4_EachCoverageBranchFailsBeforeAnySourceCommit()
    {
        var baseJson = ValidManifest();
        var cases = new[]
        {
            (baseJson.Replace("{\"id\":\"data\",\"kind\":\"Data\",\"identity\":\"Synthetic data\"},", "", StringComparison.Ordinal), "$.resources", "Data must have exactly one resource"),
            (baseJson.Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"style2\",\"kind\":\"Style\",\"identity\":\"Other\"}", StringComparison.Ordinal), "$.resources", "Style must have exactly one resource"),
            (baseJson.Replace("{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"},", "", StringComparison.Ordinal), "$.resources", "Schema must have resources or one NotApplicable"),
            (baseJson.Replace("{\"kind\":\"Glyphs\",\"reason\":\"NoRuntimeGlyphReference\"},", "", StringComparison.Ordinal), "$.resources", "Glyphs must have resources or one NotApplicable"),
            (baseJson.Replace("{\"kind\":\"Sprite\",\"reason\":\"NoRuntimeSpriteReference\"},", "", StringComparison.Ordinal), "$.resources", "Sprite must have resources or one NotApplicable"),
            (baseJson.Replace("{\"kind\":\"Font\",\"reason\":\"NoIndependentFontAsset\"},", "", StringComparison.Ordinal), "$.resources", "Font must have resources or one NotApplicable"),
            (baseJson.Replace(",{\"kind\":\"Icon\",\"reason\":\"NoIndependentIconAsset\"}", "", StringComparison.Ordinal), "$.resources", "Icon must have resources or one NotApplicable"),
            (baseJson.Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"schema\",\"kind\":\"Schema\",\"identity\":\"Schema\"}", StringComparison.Ordinal).Replace("[\"data\",\"style\"]", "[\"data\",\"style\",\"schema\"]", StringComparison.Ordinal), "$.resources", "Schema must have resources or one NotApplicable"),
            (baseJson.Replace("[\"data\",\"style\"]", "[\"data\",\"style\",\"missing\"]", StringComparison.Ordinal), "$.entries[0].appliesTo", "references unknown resource id"),
            (baseJson.Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"schema\",\"kind\":\"Schema\",\"identity\":\"Schema\"}", StringComparison.Ordinal).Replace("{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"},", "", StringComparison.Ordinal), "$.entries", "resource 'schema' is uncovered"),
            (baseJson.Replace("\"kind\":\"License\"", "\"kind\":\"Terms\"", StringComparison.Ordinal), "$.entries", "Data coverage requires a License link"),
        };

        foreach (var (json, path, reason) in cases)
        {
            var sourceCommits = 0;
            var error = Assert.Throws<InvalidDataException>(() =>
            {
                _ = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json));
                sourceCommits++;
            });
            Assert.Contains(path, error.Message, StringComparison.Ordinal);
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
            Assert.Equal(0, sourceCommits);
        }
    }

    [Fact]
    public void A4_ResourceAndNotApplicableAreMutuallyExclusive()
    {
        var json = ValidManifest()
            .Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"schema\",\"kind\":\"Schema\",\"identity\":\"Schema\"}", StringComparison.Ordinal)
            .Replace("[\"data\",\"style\"]", "[\"data\",\"style\",\"schema\"]", StringComparison.Ordinal);
        AssertPathFailure(json, "$.resources", "Schema must have resources or one NotApplicable");
    }

    [Fact]
    public void A4_DanglingCoverageIsRejected()
    {
        var json = ValidManifest().Replace("[\"data\",\"style\"]", "[\"data\",\"style\",\"missing\"]", StringComparison.Ordinal);
        AssertPathFailure(json, "$.entries[0].appliesTo", "references unknown resource id");
    }

    [Fact]
    public void A4_UncoveredResourceIsRejected()
    {
        var json = ValidManifest()
            .Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"schema\",\"kind\":\"Schema\",\"identity\":\"Schema\"}", StringComparison.Ordinal)
            .Replace("{\"kind\":\"Schema\",\"reason\":\"NoSchemaDependency\"},", "", StringComparison.Ordinal);
        AssertPathFailure(json, "$.entries", "resource 'schema' is uncovered");
    }

    [Fact]
    public void A4_DataRequiresLicenseLink()
    {
        var json = ValidManifest().Replace("\"kind\":\"License\"", "\"kind\":\"Terms\"", StringComparison.Ordinal);
        AssertPathFailure(json, "$.entries", "Data coverage requires a License link");
    }

    [Fact]
    public void A2_A3_NamesAndUrisNeverInventOsmWhileEveryBindingFieldRemainsExact()
    {
        var style = "{\"version\":8,\"glyphs\":\"https://example.invalid/glyphs.pbf\",\"sprite\":\"https://example.invalid/sprite\",\"sources\":{\"openmaptiles\":{\"type\":\"vector\",\"tiles\":[\"https://openstreetmap.example.invalid/{z}/{x}/{y}.pbf\"],\"attribution\":\"Private survey credit\"}},\"layers\":[]}"u8.ToArray();
        var json = ValidManifest(styleSha: Hex(style), sourceAttribution: "\"raw\"")
            .Replace("\"sourceId\":\"source\"", "\"sourceId\":\"openmaptiles\"", StringComparison.Ordinal)
            .Replace("\"sourceAttribution\":\"raw\"", "\"sourceAttribution\":\"Private survey credit\"", StringComparison.Ordinal)
            .Replace("\"pmTilesFileName\":\"map.pmtiles\"", "\"pmTilesFileName\":\"openstreetmap-map.pmtiles\"", StringComparison.Ordinal)
            .Replace("\"glyphsUri\":null", "\"glyphsUri\":\"https://example.invalid/glyphs.pbf\"", StringComparison.Ordinal)
            .Replace("\"spriteUri\":null", "\"spriteUri\":\"https://example.invalid/sprite\"", StringComparison.Ordinal)
            .Replace("{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"}", "{\"id\":\"style\",\"kind\":\"Style\",\"identity\":\"Synthetic style\"},{\"id\":\"glyphs\",\"kind\":\"Glyphs\",\"identity\":\"Glyphs\"},{\"id\":\"sprite\",\"kind\":\"Sprite\",\"identity\":\"Sprite\"}", StringComparison.Ordinal)
            .Replace("{\"kind\":\"Glyphs\",\"reason\":\"NoRuntimeGlyphReference\"},", "", StringComparison.Ordinal)
            .Replace("{\"kind\":\"Sprite\",\"reason\":\"NoRuntimeSpriteReference\"},", "", StringComparison.Ordinal)
            .Replace("[\"data\",\"style\"]", "[\"data\",\"style\",\"glyphs\",\"sprite\"]", StringComparison.Ordinal);
        var manifest = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json));
        var context = StyleDocumentContext.Load(style, new StyleBaseLocation("file:///style.json"));
        var options = new SampleOptions("C:\\style.json", "C:\\openstreetmap-map.pmtiles", "openmaptiles", 0, 0, 0,
            AttributionManifestPath: "C:\\attribution.json");
        SampleAttributionManifest.ValidateStyleBinding(manifest, options, context, style);

        foreach (var replacement in new[]
        {
            ("\"sourceId\":\"openmaptiles\"", "\"sourceId\":\"other\""),
            ("\"sourceAttribution\":\"Private survey credit\"", "\"sourceAttribution\":\"changed\""),
            ("\"glyphsUri\":\"https://example.invalid/glyphs.pbf\"", "\"glyphsUri\":\"https://example.invalid/other-glyphs\""),
            ("\"spriteUri\":\"https://example.invalid/sprite\"", "\"spriteUri\":\"https://example.invalid/other-sprite\""),
            ("\"pmTilesFileName\":\"openstreetmap-map.pmtiles\"", "\"pmTilesFileName\":\"other.pmtiles\""),
        })
        {
            var changed = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json.Replace(replacement.Item1, replacement.Item2, StringComparison.Ordinal)));
            Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.ValidateStyleBinding(changed, options, context, style));
        }
        Assert.DoesNotContain(manifest.Snapshot.Entries, static entry => entry.ProviderId.Contains("osm", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A5_ModelDefensivelySnapshotsCallerCollections()
    {
        var applies = new List<string> { "data" };
        var links = new List<SampleAttributionLink>
        {
            new(SampleAttributionLinkKind.License, "Licence", new Uri("https://example.invalid/license")),
        };
        var entry = new SampleAttributionEntry("provider", "credit", applies, links);
        applies[0] = "changed";
        links.Clear();
        Assert.Equal("data", Assert.Single(entry.AppliesTo));
        Assert.Single(entry.Links);
    }

    [Fact]
    public Task A7_A8_FullCompactPresenterRetainsSnapshotAndLaunchesTypedLinks() =>
        SampleLifecycleTests.RunOnUiThread(() =>
    {
        var snapshot = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest(entries: """
          {"providerId":"synthetic","displayText":"Synthetic fixture","appliesTo":["data","style"],"links":[{"kind":"Origin","label":"Origin","uri":"https://example.invalid/origin"},{"kind":"License","label":"Licence","uri":"https://example.invalid/license"}]}
        """))).Snapshot;
        var launcher = new RecordingLauncher();
        var statuses = new List<string>();
        var presenter = new SampleAttributionPresenter();
        var window = new Window { Width = 1024, Height = 720, Content = presenter };
        window.Show();
        presenter.Measure(new Size(1024, 720));
        presenter.Arrange(new Rect(0, 0, 1024, 720));
        presenter.Configure(launcher, statuses.Add);
        presenter.SetAttribution(snapshot);
        presenter.Measure(new Size(1024, 720));
        presenter.Arrange(new Rect(0, 0, 1024, 720));
        presenter.Measure(new Size(1024, 720));
        presenter.Arrange(new Rect(0, 0, 1024, 720));
        Assert.True(presenter.IsPanelVisible);
        Assert.False(presenter.IsInformationButtonVisible);
        Assert.Same(snapshot, presenter.Snapshot);
        Assert.All(presenter.LinkButtons, static button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));
        presenter.ActivateLinkForTesting(0);
        presenter.ActivateLinkForTesting(1);
        Assert.Equal(
            new[] { SampleAttributionLinkKind.Origin, SampleAttributionLinkKind.License },
            launcher.Links.Select(static link => link.Kind));
        Assert.Equal(
            new[] { "https://example.invalid/origin", "https://example.invalid/license" },
            launcher.Links.Select(static link => link.Uri.AbsoluteUri.TrimEnd('/')));
        Assert.True(presenter.FocusLinkForTesting(1));

        presenter.Measure(new Size(559, 319));
        presenter.Arrange(new Rect(0, 0, 559, 319));
        Assert.True(presenter.IsInformationButtonVisible);
        Assert.True(presenter.IsInformationButtonFocused);
        presenter.OpenCompactForTesting();
        Assert.True(presenter.IsPanelVisible);
        Assert.True(presenter.IsCloseButtonVisible);
        Assert.True(presenter.HasCloseControl);
        Assert.True(presenter.FocusLinkForTesting(1));
        Assert.True(presenter.IsLinkFocusedForTesting(1));
        presenter.CloseCompactForTesting();
        Assert.False(presenter.IsPanelVisible);
        Assert.True(presenter.IsInformationButtonFocused);
        presenter.OpenCompactForTesting();
        presenter.EscapeCompactForTesting();
        Assert.False(presenter.IsPanelVisible);
        Assert.True(presenter.IsInformationButtonFocused);
        presenter.OpenCompactForTesting();
        Assert.Same(snapshot, presenter.Snapshot);
        presenter.Measure(new Size(1024, 319));
        presenter.Arrange(new Rect(0, 0, 1024, 319));
        Assert.True(presenter.IsInformationButtonVisible);
        Assert.Same(snapshot, presenter.Snapshot);
        presenter.Measure(new Size(560, 320));
        presenter.Arrange(new Rect(0, 0, 560, 320));
        Assert.False(presenter.IsInformationButtonVisible);
        Assert.True(presenter.IsLinkFocusedForTesting(0));
        presenter.Measure(new Size(360, 240));
        presenter.Arrange(new Rect(0, 0, 360, 240));
        Assert.True(presenter.IsInformationButtonVisible);
        presenter.Measure(new Size(1200, 240));
        presenter.Arrange(new Rect(0, 0, 1200, 240));
        Assert.True(presenter.IsInformationButtonVisible);
        Assert.Empty(statuses);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A7_A8_MaximumManifestRemainsBoundedScrollableFocusableAndActivatable() =>
        SampleLifecycleTests.RunOnUiThread(() =>
    {
        var resources = Enumerable.Range(0, 32)
            .Select(index => new SampleAttributionResource(
                "resource-" + index,
                index == 0 ? SampleAttributionResourceKind.Data :
                    index == 1 ? SampleAttributionResourceKind.Style : SampleAttributionResourceKind.Schema,
                "Resource " + index))
            .ToArray();
        var entries = Enumerable.Range(0, 32)
            .Select(index => new SampleAttributionEntry(
                "provider-" + index,
                new string((char)('a' + index % 26), 512),
                new[] { resources[index].Id },
                new[]
                {
                    new SampleAttributionLink(
                        index % 2 == 0 ? SampleAttributionLinkKind.Origin : SampleAttributionLinkKind.License,
                        new string((char)('A' + index % 26), 128),
                        new Uri("https://example.invalid/" + index + "/0")),
                    new SampleAttributionLink(
                        index % 2 == 0 ? SampleAttributionLinkKind.Terms : SampleAttributionLinkKind.Provider,
                        new string((char)('Z' - index % 26), 128),
                        new Uri("https://example.invalid/" + index + "/1")),
                }))
            .ToArray();
        var snapshot = new SampleAttributionSnapshot(resources, entries);
        var launcher = new RecordingLauncher();
        var presenter = new SampleAttributionPresenter();
        var mapPlaceholder = new Border();
        var mapRow = new Grid();
        mapRow.Children.Add(mapPlaceholder);
        mapRow.Children.Add(presenter);
        var status = new Border { Height = 40 };
        Grid.SetRow(status, 1);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(mapRow);
        root.Children.Add(status);
        var window = new Window { Width = 1024, Height = 720, Content = root };
        window.Show();
        root.Measure(new Size(1024, 720));
        root.Arrange(new Rect(0, 0, 1024, 720));
        Dispatcher.UIThread.RunJobs();
        root.Measure(new Size(1024, 720));
        root.Arrange(new Rect(0, 0, 1024, 720));
        presenter.Configure(launcher, static _ => { });
        presenter.SetAttribution(snapshot);
        root.Measure(new Size(1024, 720));
        root.Arrange(new Rect(0, 0, 1024, 720));
        root.Measure(new Size(1024, 720));
        root.Arrange(new Rect(0, 0, 1024, 720));
        Dispatcher.UIThread.RunJobs();
        root.Measure(new Size(1024, 720));
        root.Arrange(new Rect(0, 0, 1024, 720));

        Assert.Same(snapshot, presenter.Snapshot);
        Assert.Equal(64, presenter.LinkButtons.Count);
        Assert.InRange(presenter.PanelBounds.Width, 0, 480);
        Assert.InRange(presenter.PanelBounds.Height, 0, 360);
        Assert.Equal(mapPlaceholder.Bounds, presenter.Bounds);
        Assert.True(status.Bounds.Top >= mapRow.Bounds.Bottom);
        Assert.True(presenter.PanelBounds.Right <= presenter.Bounds.Width);
        Assert.True(presenter.PanelBounds.Bottom <= presenter.Bounds.Height);
        Assert.True(presenter.ContentMinimumHeight > presenter.PanelBounds.Height,
            $"contentMin={presenter.ContentMinimumHeight}; desired={presenter.ContentDesiredHeight}; panel={presenter.PanelBounds}; fallback={presenter.IsContentFallback}");
        for (var index = 0; index < presenter.LinkButtons.Count; index++)
        {
            presenter.BringLinkIntoViewForTesting(index);
            var button = presenter.LinkButtons[index];
            Assert.True(presenter.FocusLinkForTesting(index),
                $"forward index {index}; visible={button.IsVisible}; enabled={button.IsEnabled}; bounds={button.Bounds}; panel={presenter.IsPanelVisible}; fallback={presenter.IsContentFallback}");
            Assert.True(presenter.IsLinkFocusedForTesting(index));
        }
        for (var index = presenter.LinkButtons.Count - 1; index >= 0; index--)
        {
            presenter.BringLinkIntoViewForTesting(index);
            Assert.True(presenter.FocusLinkForTesting(index), "reverse index " + index);
            Assert.True(presenter.IsLinkFocusedForTesting(index));
        }
        presenter.BringLinkIntoViewForTesting(63);
        presenter.ScrollToEndForTesting();
        if (presenter.ScrollExtent.Height > presenter.ScrollViewport.Height)
            Assert.True(presenter.ScrollOffset.Y > 0);
        presenter.ActivateLinkForTesting(63);
        var last = Assert.Single(launcher.Links);
        Assert.Equal("https://example.invalid/31/1", last.Uri.AbsoluteUri.TrimEnd('/'));

        presenter.Measure(new Size(1200, 240));
        presenter.Arrange(new Rect(0, 0, 1200, 240));
        Assert.True(presenter.IsInformationButtonVisible);
        presenter.OpenCompactForTesting();
        Assert.True(presenter.IsCloseButtonVisible);
        presenter.FocusLinkForTesting(63);
        presenter.CloseCompactForTesting();
        Assert.True(presenter.IsInformationButtonFocused);
        Assert.Same(snapshot, presenter.Snapshot);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public void A5_DistinctProvidersNeverCollapse()
    {
        var parsed = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest(entries: """
          {"providerId":"openstreetmap","displayText":"Data credit","appliesTo":["data","style"],"links":[{"kind":"License","label":"Licence","uri":"https://example.invalid/license"}]},
          {"providerId":"openmaptiles","displayText":"Data credit","appliesTo":["data","style"],"links":[{"kind":"License","label":"Licence","uri":"https://example.invalid/license"}]}
        """)));

        Assert.Equal(new[] { "openstreetmap", "openmaptiles" },
            parsed.Snapshot.Entries.Select(static entry => entry.ProviderId));
    }

    [Fact]
    public void A6_P8AcceptanceCategoryIsFixtureIndependent()
    {
        var methods = typeof(SampleAttributionTests).GetMethods(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(methods, method => method.GetCustomAttributes(inherit: true)
            .Any(static attribute => string.Equals(attribute.GetType().Name, "FixtureFactAttribute", StringComparison.Ordinal)));
        var source = File.ReadAllText(Repo("tests/Mosaica.Demo.Avalonia.Tests/SampleAttributionTests.cs"));
        Assert.DoesNotContain("MOSAICA_" + "SAMPLE_", source, StringComparison.Ordinal);
        var trait = Assert.Single(typeof(SampleAttributionTests).CustomAttributes,
            static attribute => attribute.AttributeType == typeof(TraitAttribute));
        Assert.Equal("Category", trait.ConstructorArguments[0].Value);
        Assert.Equal("P8Acceptance", trait.ConstructorArguments[1].Value);
    }

    [Fact]
    public void A8_AttributionTypesRemainInternalToSampleAssembly()
    {
        var assembly = typeof(SampleOptions).Assembly;
        Assert.False(typeof(SampleAttributionSnapshot).IsPublic);
        Assert.False(typeof(SampleAttributionManifest).IsPublic);
        Assert.False(typeof(IAttributionLinkLauncher).IsPublic);
        Assert.DoesNotContain(assembly.GetExportedTypes(), static type => type.Name.Contains("Attribution", StringComparison.Ordinal));
        var constructor = Assert.Single(typeof(MapControlCommitTarget).GetConstructors(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
        var setter = Assert.Single(constructor.GetParameters());
        Assert.False(setter.HasDefaultValue);
        Assert.Equal(
            System.Reflection.NullabilityState.NotNull,
            new System.Reflection.NullabilityInfoContext().Create(setter).ReadState);
    }

    [Fact]
    public void A6_CanonicalCommitBuildsCompleteContentBeforeOneTargetCall()
    {
        var resources = File.ReadAllText(Path.Combine(RepoDirectory(), "samples/Mosaica.Demo.Avalonia/SampleMapResources.cs"));
        var coordinator = File.ReadAllText(Path.Combine(RepoDirectory(), "samples/Mosaica.Demo.Avalonia/SampleCompositionCoordinator.cs"));
        Assert.Contains("new MapContent(", resources, StringComparison.Ordinal);
        Assert.Contains("CommitCoreAsync(target, options, _content", resources, StringComparison.Ordinal);
        Assert.Contains("PmTilesMapSourceBinding.Create(source", resources, StringComparison.Ordinal);
        Assert.Contains("PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(", resources, StringComparison.Ordinal);
        Assert.Contains("manifest.Binding.SourceAttribution", resources, StringComparison.Ordinal);
        Assert.Contains("SampleAttributionResourceKind.Schema", resources, StringComparison.Ordinal);
        Assert.Contains("SampleAttributionResourceKind.Font", resources, StringComparison.Ordinal);
        Assert.Contains("SampleAttributionResourceKind.Icon", resources, StringComparison.Ordinal);
        Assert.Contains("if (context.Style.Glyphs is { } glyphs)", resources, StringComparison.Ordinal);
        Assert.Contains("if (context.Style.Sprite is { } sprite)", resources, StringComparison.Ordinal);
        Assert.Contains("glyphs,\n                glyphs,", resources, StringComparison.Ordinal);
        Assert.Contains("sprite,\n                sprite,", resources, StringComparison.Ordinal);
        Assert.Contains("entry.ProviderId", resources, StringComparison.Ordinal);
        Assert.Contains(".Distinct()", resources, StringComparison.Ordinal);
        Assert.DoesNotContain("AttributionDeclaration.NotRequired", resources, StringComparison.Ordinal);
        Assert.Contains("AttributionResourceOriginKind.Uri", resources, StringComparison.Ordinal);
        Assert.Contains("AttributionPolicy.RequireResolved", resources, StringComparison.Ordinal);
        Assert.Contains("AttributionInputKind.Caller", resources, StringComparison.Ordinal);
        Assert.Contains("CreateOverlays(new LngLat", resources, StringComparison.Ordinal);
        Assert.DoesNotContain("LabelTrace", resources, StringComparison.Ordinal);
        Assert.DoesNotContain("LabelPathDiagnostic", resources, StringComparison.Ordinal);
        Assert.DoesNotContain("CommitCore(", resources, StringComparison.Ordinal);
        Assert.Contains("composed.CommitAsync(_target, options)", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A2_ProductionCreateContentBuildsExactFourAttributionBuckets()
    {
        const string glyphs = "https://assets.test/fonts/{fontstack}/{range}.pbf?raw=opaque";
        const string sprite = "https://assets.test/sprite-root";
        var styleJson = "{\"version\":8,\"glyphs\":" + JsonSerializer.Serialize(glyphs)
            + ",\"sprite\":" + JsonSerializer.Serialize(sprite)
            + ",\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"pmtiles://map\",\"attribution\":\"Raw source\"}},"
            + "\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}";
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("file:///style.json"));
        var runtime = new StyleRuntimeBinding(context, new MissingAssetResolver());
        await using var source = await OpenSyntheticSource(null);
        var shared = new SampleAttributionEntry(
            "custom-style",
            "Custom style and schema",
            ["style", "schema"],
            [new SampleAttributionLink(SampleAttributionLinkKind.License, "Style licence", new Uri("https://example.test/style"))]);
        var snapshot = new SampleAttributionSnapshot(
            [
                new("data", SampleAttributionResourceKind.Data, "Data"),
                new("style", SampleAttributionResourceKind.Style, "Style"),
                new("schema", SampleAttributionResourceKind.Schema, "Schema"),
                new("glyphs", SampleAttributionResourceKind.Glyphs, "Glyphs"),
                new("font", SampleAttributionResourceKind.Font, "Font"),
                new("sprite", SampleAttributionResourceKind.Sprite, "Sprite"),
                new("icon", SampleAttributionResourceKind.Icon, "Icon"),
            ],
            [
                new("gsi-data", "GSI data", ["data"], [new(SampleAttributionLinkKind.Provider, "GSI", new Uri("https://example.test/gsi"))]),
                new("style-provider", "Style credit", ["style"], [new(SampleAttributionLinkKind.License, "Style", new Uri("https://example.test/style-only"))]),
                new("schema-provider", "Schema credit", ["schema"], [new(SampleAttributionLinkKind.License, "Schema", new Uri("https://example.test/schema"))]),
                shared,
                shared,
                new("glyph-provider", "Glyph credit", ["glyphs"], [new(SampleAttributionLinkKind.License, "Glyph", new Uri("https://example.test/glyph"))]),
                new("font-provider", "Font credit", ["font"], [new(SampleAttributionLinkKind.License, "Font", new Uri("https://example.test/font"))]),
                new("sprite-provider", "Sprite credit", ["sprite"], [new(SampleAttributionLinkKind.License, "Sprite", new Uri("https://example.test/sprite"))]),
                new("icon-provider", "Icon credit", ["icon"], [new(SampleAttributionLinkKind.License, "Icon", new Uri("https://example.test/icon"))]),
            ]);

        var content = SampleMapResources.CreateContentObservationForTesting(
            context, source, runtime, snapshot, "Raw source");

        Assert.Equal("RequireResolved", content.AttributionPolicy, StringComparer.Ordinal);
        Assert.Equal(4, content.Bindings.Count);
        var data = Assert.Single(content.Bindings, static binding => binding.Kind == "Data");
        Assert.Equal(source.Metadata.ContentIdentity, data.ContentIdentity, StringComparer.Ordinal);
        Assert.Equal("Archive", data.Origin, StringComparer.Ordinal);
        Assert.Equal(new[] { "gsi-data" }, Assert.Single(data.Inputs).ProviderIds);
        var style = Assert.Single(content.Bindings, static binding => binding.Kind == "Style");
        Assert.Equal(new[] { "style-provider", "schema-provider", "custom-style" },
            Assert.Single(style.Inputs).ProviderIds);
        var glyph = Assert.Single(content.Bindings, static binding => binding.Kind == "Glyphs");
        var icon = Assert.Single(content.Bindings, static binding => binding.Kind == "Sprite");
        Assert.Equal((glyphs, glyphs, "Uri"), (glyph.ResourceId, glyph.ContentIdentity, glyph.Origin));
        Assert.Equal((sprite, sprite, "Uri"), (icon.ResourceId, icon.ContentIdentity, icon.Origin));
        Assert.Equal(new[] { "glyph-provider", "font-provider" }, Assert.Single(glyph.Inputs).ProviderIds);
        Assert.Equal(new[] { "sprite-provider", "icon-provider" }, Assert.Single(icon.Inputs).ProviderIds);
        Assert.All(content.Bindings.Select(static binding => Assert.Single(binding.Inputs)), input =>
        {
            Assert.Equal("Caller", input.Kind, StringComparer.Ordinal);
            Assert.Equal(0, input.Sequence);
            Assert.Equal("Declared", input.DeclarationKind, StringComparer.Ordinal);
        });
        Assert.DoesNotContain(
            content.Bindings.SelectMany(static binding => binding.Inputs).SelectMany(static input => input.ProviderIds),
            static provider => provider.Contains("openstreetmap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A2_ProductionCreateContentRejectsAnActiveBucketWithoutDeclaration()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"https://assets.test/{fontstack}/{range}.pbf\",\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"pmtiles://map\"}},\"layers\":[{\"id\":\"water\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"water\"}]}"u8,
            new StyleBaseLocation("file:///style.json"));
        var runtime = new StyleRuntimeBinding(context, new MissingAssetResolver());
        await using var source = await OpenSyntheticSource(null);
        var snapshot = new SampleAttributionSnapshot(
            [
                new("data", SampleAttributionResourceKind.Data, "Data"),
                new("style", SampleAttributionResourceKind.Style, "Style"),
                new("glyphs", SampleAttributionResourceKind.Glyphs, "Glyphs"),
            ],
            [new("base", "Base", ["data", "style"], [new(SampleAttributionLinkKind.License, "Base", new Uri("https://example.test/base"))])]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.CreateContentObservationForTesting(
                context, source, runtime, snapshot, expectedStyleAttribution: null));
        Assert.Contains("Glyphs+Font", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P8B_P1_ActiveGlyphAndSpriteBindingsResolveAndMissingBindingFailsClosed()
    {
        const string glyphs = "https://assets.test/fonts/{fontstack}/{range}.pbf?raw=opaque";
        const string sprite = "https://assets.test/sprite-root";
        var styleJson = "{\"version\":8,\"glyphs\":" + JsonSerializer.Serialize(glyphs)
            + ",\"sprite\":" + JsonSerializer.Serialize(sprite)
            + ",\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\"pmtiles://map\"}},"
            + "\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"places\","
            + "\"layout\":{\"text-field\":\"{name}\",\"icon-image\":\"marker\"}}]}";
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(styleJson),
            new StyleBaseLocation("file:///style.json"));
        var runtime = new StyleRuntimeBinding(context, new MissingAssetResolver());
        await using var source = await OpenSyntheticSource(null);
        var attribution = new SampleAttributionSnapshot(
            [
                new("data", SampleAttributionResourceKind.Data, "Data"),
                new("style", SampleAttributionResourceKind.Style, "Style"),
                new("glyphs", SampleAttributionResourceKind.Glyphs, glyphs),
                new("font", SampleAttributionResourceKind.Font, "Font"),
                new("sprite", SampleAttributionResourceKind.Sprite, sprite),
                new("icon", SampleAttributionResourceKind.Icon, "Icon"),
            ],
            [
                new("data-provider", "Data credit", ["data"], [new(SampleAttributionLinkKind.Provider, "Data", new Uri("https://example.test/data"))]),
                new("style-provider", "Style credit", ["style"], [new(SampleAttributionLinkKind.License, "Style", new Uri("https://example.test/style"))]),
                new("glyph-provider", "Glyph credit", ["glyphs", "font"], [new(SampleAttributionLinkKind.License, "Glyph", new Uri("https://example.test/glyph"))]),
                new("sprite-provider", "Sprite credit", ["sprite", "icon"], [new(SampleAttributionLinkKind.License, "Sprite", new Uri("https://example.test/sprite"))]),
            ]);

        var observation = SampleMapResources.CreateContentObservationForTesting(
            context, source, runtime, attribution, expectedStyleAttribution: null);
        Assert.Equal("RequireResolved", observation.AttributionPolicy, StringComparer.Ordinal);
        Assert.Equal(new[] { "Glyphs", "Sprite" },
            observation.Bindings.Where(static binding => binding.Kind is "Glyphs" or "Sprite")
                .Select(static binding => binding.Kind));
        Assert.Contains("glyph-provider", observation.Bindings
            .Single(static binding => binding.Kind == "Glyphs").Inputs.SelectMany(static input => input.ProviderIds));
        Assert.Contains("sprite-provider", observation.Bindings
            .Single(static binding => binding.Kind == "Sprite").Inputs.SelectMany(static input => input.ProviderIds));

        // Resolve the same content through its internal MapContent seam without widening this test project's
        // project references.  The resulting resolution is the attribution snapshot consumed by MapModel.
        var createContent = typeof(SampleMapResources).GetMethod(
            "CreateContent",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(createContent);
        dynamic content = createContent!.Invoke(null, [context, source, runtime, attribution, null])!;
        var resolve = content.GetType().GetMethod("Resolve", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(resolve);
        dynamic resolved = resolve!.Invoke(content, new object?[] { 2d })!;
        dynamic resolution = resolved.Item2;
        Assert.Equal("Resolved", resolution.ComplianceState.ToString(), StringComparer.Ordinal);
        var resolvedEntries = (System.Collections.IEnumerable)resolution.Entries;
        var linksByProvider = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in resolvedEntries)
        {
            dynamic entry = item!;
            var links = new HashSet<string>(StringComparer.Ordinal);
            foreach (var linkItem in (System.Collections.IEnumerable)entry.Links)
            {
                dynamic link = linkItem!;
                links.Add(link.Uri.OriginalString);
            }
            linksByProvider[(string)entry.ProviderId] = links;
        }
        Assert.Contains("https://example.test/glyph", linksByProvider["glyph-provider"]);
        Assert.Contains("https://example.test/sprite", linksByProvider["sprite-provider"]);

        var contentType = ((object)content).GetType();
        var constructor = contentType.GetConstructors()
            .Single(static candidate => candidate.GetParameters().Length == 5);
        var parameters = constructor.GetParameters();
        var keptAssets = ((System.Collections.IEnumerable)contentType.GetProperty("Assets")!.GetValue(content)!)
            .Cast<object>()
            .Where(static asset => !string.Equals(
                asset.GetType().GetProperty("Kind")!.GetValue(asset)!.ToString(),
                "Sprite",
                StringComparison.Ordinal))
            .ToArray();
        var assetElementType = parameters[3].ParameterType.GetGenericArguments()[0];
        var missingBindingAssets = Array.CreateInstance(assetElementType, keptAssets.Length);
        for (var index = 0; index < keptAssets.Length; index++)
            missingBindingAssets.SetValue(keptAssets[index], index);
        var requireResolved = Enum.Parse(parameters[4].ParameterType, "RequireResolved");
        var missingBinding = Assert.Throws<System.Reflection.TargetInvocationException>(() => constructor.Invoke(
            new object?[]
            {
                contentType.GetProperty("Sources")!.GetValue(content),
                contentType.GetProperty("Style")!.GetValue(content),
                contentType.GetProperty("RuntimeBinding")!.GetValue(content),
                missingBindingAssets,
                requireResolved,
            }));
        Assert.IsType<ArgumentException>(missingBinding.InnerException);
        Assert.Contains("Asset binding", missingBinding.InnerException!.Message, StringComparison.Ordinal);

        var missingDeclaration = new SampleAttributionSnapshot(
            attribution.Resources,
            attribution.Entries.Where(static entry => entry.ProviderId != "sprite-provider").ToArray());
        var missing = Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.CreateContentObservationForTesting(
                context, source, runtime, missingDeclaration, expectedStyleAttribution: null));
        Assert.Contains("Sprite+Icon", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public Task A8_LauncherFaultReportsStatusWithoutClearingSnapshot() =>
        SampleLifecycleTests.RunOnUiThread(() =>
    {
        var snapshot = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest())).Snapshot;
        var statuses = new List<string>();
        var presenter = new SampleAttributionPresenter();
        presenter.Configure(new ThrowingLauncher(), statuses.Add);
        presenter.SetAttribution(snapshot);
        presenter.ActivateLinkForTesting(0);
        Assert.Equal("AttributionLinkFailed", Assert.Single(statuses));
        Assert.Same(snapshot, presenter.Snapshot);
        return Task.CompletedTask;
    });

    [Fact]
    public void P8B_A1_ReadmeDescribesOnlyACanonicalSourceExample()
    {
        var readme = File.ReadAllText(Repo("README.md"));
        PublicationBoundary.AssertRootReadme(readme);
        PublicationBoundary.AssertSampleReadme(File.ReadAllText(Repo("samples/Mosaica.Demo.Avalonia/README.md")));
    }

    [Fact]
    public void P8B_A2_TrackedPublicationSurfaceIsClosedAndSyntheticClassifierHasBothSigns()
    {
        var root = RepoDirectory();
        var sampleReadmePath = Repo("samples/Mosaica.Demo.Avalonia/README.md");
        var sampleReadme = File.ReadAllText(sampleReadmePath);
        var tracked = GitLines(root, "ls-files");
        foreach (var path in tracked.Where(PublicationBoundary.IsTextSurface))
        {
            var fullPath = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath)) continue;
            PublicationBoundary.AssertTextAllowed(path, File.ReadAllText(fullPath));
        }

        PublicationBoundary.AssertTextAllowed(
            "samples/Mosaica.Demo.Avalonia/README.md", sampleReadme);
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleReadme(
            MutatePowerShellCommand(sampleReadme, static body => body.TrimEnd() + "\ndotnet test\n")));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleReadme(
            MutatePowerShellCommand(sampleReadme, static body => body.Replace("--style ", "--style-extra ", StringComparison.Ordinal))));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleReadme(
            MutatePowerShellCommand(sampleReadme, static body => body.TrimEnd() + "\ngh release create\n")));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "samples/Mosaica.Demo.Avalonia/README.md", "```powershell\ndotnet pack samples/Mosaica.Demo.Avalonia\n```"));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "docs/index.md", "samples/Mosaica.Demo.Avalonia"));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            ".github/workflows/release.yml", "steps:\n- run: dotnet publish samples/Mosaica.Demo.Avalonia"));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "scripts/release.ps1", "git archive HEAD"));
        PublicationBoundary.AssertTextAllowed("scripts/verify.ps1", "dotnet build; dotnet test");
        PublicationBoundary.AssertTextAllowed("docs/architecture.md", "unrelated architecture diagram");
        PublicationBoundary.AssertTextAllowed("src/Product/Product.csproj", "<Project><ItemGroup><Compile Include=\"../../samples/Mosaica.Demo.Avalonia/App.axaml.cs\" /></ItemGroup></Project>");
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "src/Product/Product.csproj", "<Project><PropertyGroup><PackageDescription>Copy samples/Mosaica.Demo.Avalonia</PackageDescription></PropertyGroup></Project>"));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "src/Product/Product.csproj", "<Project><ItemGroup><None Include=\"../../samples/Mosaica.Demo.Avalonia/App.axaml\" Pack=\"true\" PackagePath=\"proof.axaml\" /></ItemGroup></Project>"));
        Assert.False(PublicationBoundary.IsTextSurface("src/Product.cs"));
        Assert.False(PublicationBoundary.IsTextSurface("tests/ProductTests.cs"));
    }

    [Fact]
    public void P8B_A3_EvaluatedSamplePropertiesRemainQuarantined()
    {
        var root = RepoDirectory();
        var sample = MsBuildEvaluation.Read(root, "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", includeItems: false);
        PublicationBoundary.AssertSampleProperties(sample.Properties);
        var tests = MsBuildEvaluation.Read(root, "tests/Mosaica.Demo.Avalonia.Tests/Mosaica.Demo.Avalonia.Tests.csproj", includeItems: false);
        Assert.Equal("false", tests.RequiredProperty("IsPackable"), ignoreCase: true);

        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleProperties(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["IsPackable"] = "true", ["IsPublishable"] = "false", ["OutputType"] = "Exe" }));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleProperties(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["IsPackable"] = "false", ["IsPublishable"] = "true", ["OutputType"] = "Exe" }));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertSampleProperties(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["IsPackable"] = "false", ["OutputType"] = "Exe" }));
    }

    [Fact]
    public void P8B_A4_SolutionGraphAndEvaluatedItemsCannotReachSampleFiles()
    {
        var root = RepoDirectory();
        var solution = File.ReadAllText(Path.Combine(root, "Mosaica.slnx"));
        Assert.Contains("samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", solution, StringComparison.Ordinal);
        Assert.Contains("tests/Mosaica.Demo.Avalonia.Tests/Mosaica.Demo.Avalonia.Tests.csproj", solution, StringComparison.Ordinal);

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
            if (project.StartsWith("src/", StringComparison.Ordinal))
                Assert.DoesNotContain(evaluated.ProjectReferences, PublicationBoundary.IsSamplePath);
        }

        var testEvaluation = MsBuildEvaluation.Read(root, "tests/Mosaica.Demo.Avalonia.Tests/Mosaica.Demo.Avalonia.Tests.csproj", includeItems: true);
        Assert.Contains(testEvaluation.ProjectReferences, PublicationBoundary.IsSamplePath);

        var good = Path.Combine(root, "src", "Product", "Good.cs");
        PublicationBoundary.AssertNoSampleItems(root, new Dictionary<string, EvaluatedItem[]>
        {
            ["Compile"] = [new EvaluatedItem("Compile", "Good.cs", good)],
        }, requireExistingFiles: false);
        foreach (var itemType in new[] { "Compile", "EmbeddedResource", "AdditionalFiles" })
        {
            var hidden = Path.Combine(root, "samples", "Mosaica.Demo.Avalonia", "MainWindow.axaml");
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertNoSampleItems(
                root, new Dictionary<string, EvaluatedItem[]>
                {
                    [itemType] = [new EvaluatedItem(itemType, "../../samples/Mosaica.Demo.Avalonia/MainWindow.axaml", hidden)],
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
                ["None"] = [new EvaluatedItem("None", "../../samples/Mosaica.Demo.Avalonia/../../../README.md", Repo("README.md"))],
            }));
    }

    [Fact]
    public void P8B_A5_TrackedArtifactAndMediaRulesAreSampleSpecific()
    {
        var root = RepoDirectory();
        var tracked = GitLines(root, "ls-files");
        PublicationBoundary.AssertArtifactPaths(tracked);
        PublicationBoundary.AssertArtifactPaths(["docs/architecture.png", "docs/system-design.svg"]);
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertArtifactPaths(
            ["samples/Mosaica.Demo.Avalonia/screenshot.png"]));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertArtifactPaths(
            ["artifacts/Mosaica.Demo.Avalonia.nupkg"]));
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertArtifactPaths(
            ["release/Mosaica.Demo.Avalonia.zip"]));
    }

    [Fact]
    public async Task P8B_A6_AllPackableProjectsProduceSampleFreePackagesAndSampleProducesNothing()
    {
        var root = RepoDirectory();
        var projects = GitLines(root, "ls-files", "*.csproj");
        var projectEvaluations = projects.ToDictionary(
            static project => project,
            project => MsBuildEvaluation.Read(root, project, includeItems: false),
            StringComparer.Ordinal);
        var packable = projects.Where(project => string.Equals(
            projectEvaluations[project].RequiredProperty("IsPackable"),
            "true", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(packable);

        var temp = Path.Combine(Path.GetTempPath(), "mosaica-p8-0b-" + Guid.NewGuid().ToString("N"));
        Assert.False(PublicationBoundary.IsWithin(root, temp));
        Assert.False(Directory.Exists(temp));
        Directory.CreateDirectory(temp);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
        var sampleResults = new List<CommandResult>();
        var packResults = new List<CommandResult>();
        try
        {
            var samplePack = Path.Combine(temp, "sample-pack");
            var samplePublish = Path.Combine(temp, "sample-publish");
            Directory.CreateDirectory(samplePack);
            Directory.CreateDirectory(samplePublish);
            Assert.Empty(Directory.EnumerateFileSystemEntries(samplePack));
            Assert.Empty(Directory.EnumerateFileSystemEntries(samplePublish));

            sampleResults.Add(await CommandRunner.RunDotNetAsync(root, 120_000,
                "pack", "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", "--no-restore", "--output", samplePack));
            sampleResults.Add(await CommandRunner.RunDotNetAsync(root, 120_000,
                "publish", "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", "--no-restore", "--output", samplePublish));
            for (var index = 0; index < packable.Length; index++)
            {
                var output = Path.Combine(temp, $"package-{index:D2}");
                Directory.CreateDirectory(output);
                Assert.Empty(Directory.EnumerateFileSystemEntries(output));
                packResults.Add(await CommandRunner.RunDotNetAsync(root, 120_000,
                    "pack", packable[index], "--no-restore", "--output", output));
            }

            PublicationBoundary.AssertCommandResults(sampleResults, 2);
            Assert.Empty(Directory.EnumerateFileSystemEntries(samplePack));
            Assert.Empty(Directory.EnumerateFileSystemEntries(samplePublish));
            var expectedPackages = packable.ToDictionary(
                static project => project,
                project => projectEvaluations[project].RequiredProperty("PackageId"),
                StringComparer.Ordinal);
            var archives = PublicationBoundary.AssertPackResults(packResults, expectedPackages);
            var sampleDigests = GitLines(root, "ls-files", "samples/Mosaica.Demo.Avalonia")
                .Select(path => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
                .Where(File.Exists)
                .Select(path => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var archive in archives)
                PublicationBoundary.AssertPackageClean(archive.ArchivePath, sampleDigests, archive.PackageId);

            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertCommandResults([], 1));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertCommandResults(
                [new CommandResult(false, 0, false, "project.csproj", ["pack", "project.csproj"], temp, "not started")], 1));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertCommandResults(
                [new CommandResult(true, 1, false, "project.csproj", ["pack", "project.csproj"], temp, "failed")], 1));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertCommandResults(
                [new CommandResult(true, 0, true, "project.csproj", ["pack", "project.csproj"], temp, "timeout")], 1));

            var noPackage = Path.Combine(temp, "no-package");
            Directory.CreateDirectory(noPackage);
            var expectedPair = new Dictionary<string, string>(StringComparer.Ordinal) { ["a.csproj"] = "A" };
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPackResults(
                [new CommandResult(true, 0, false, "a.csproj", ["pack", "a.csproj", "--no-restore", "--output", noPackage], noPackage, "")], expectedPair));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPackResults(
                [
                    new CommandResult(true, 0, false, "a.csproj", ["pack", "a.csproj", "--no-restore", "--output", noPackage], noPackage, ""),
                    new CommandResult(true, 0, false, "a.csproj", ["pack", "a.csproj", "--no-restore", "--output", noPackage], noPackage, ""),
                ], new Dictionary<string, string>(StringComparer.Ordinal) { ["a.csproj"] = "A", ["b.csproj"] = "B" }));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
        Assert.False(Directory.Exists(temp));
    }

    [Fact]
    public async Task P8B_A7_RuntimeProofRemainsBuildableAndAcceptanceHasNoFixtureGate()
    {
        var root = RepoDirectory();
        var binlog = Path.Combine(Path.GetTempPath(), "mosaica-p8-b6-" + Guid.NewGuid().ToString("N") + ".binlog");
        var arguments = new[]
        {
            "build", "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj",
            "--no-restore", "--nologo", "-bl:" + binlog,
        };
        Assert.False(PublicationBoundary.IsWithin(root, binlog));
        Assert.False(File.Exists(binlog));
        var startedUtc = DateTime.UtcNow;
        try
        {
            var result = await CommandRunner.RunDotNetAsync(root, 120_000, arguments);
            PublicationBoundary.AssertCommandResults([result], 1);
            Assert.True(result.Started);
            Assert.False(result.TimedOut);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal("samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", result.Project);
            Assert.Equal(arguments, result.Arguments);
            Assert.True(File.Exists(binlog));
            var witness = new FileInfo(binlog);
            Assert.True(witness.Length > 0);
            Assert.True(witness.CreationTimeUtc >= startedUtc);

            var methods = typeof(SampleAttributionTests).GetMethods(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly);
            Assert.DoesNotContain(methods, method => method.GetCustomAttributes(inherit: true)
                .Any(static attribute => string.Equals(attribute.GetType().Name, "FixtureFactAttribute", StringComparison.Ordinal)));
        }
        finally
        {
            if (File.Exists(binlog)) File.Delete(binlog);
        }
        Assert.False(File.Exists(binlog));
    }

    [Fact]
    public void P8B_A8_SampleAttributionTypesRemainInternalAndExact()
    {
        var assembly = typeof(SampleAttributionSnapshot).Assembly;
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "Mosaica.Demo.Avalonia.SampleAttributionResourceKind",
            "Mosaica.Demo.Avalonia.SampleAttributionLinkKind",
            "Mosaica.Demo.Avalonia.SampleAttributionResource",
            "Mosaica.Demo.Avalonia.SampleAttributionLink",
            "Mosaica.Demo.Avalonia.SampleAttributionEntry",
            "Mosaica.Demo.Avalonia.SampleAttributionSnapshot",
            "Mosaica.Demo.Avalonia.SampleAttributionBinding",
            "Mosaica.Demo.Avalonia.SampleAttributionManifestDocument",
            "Mosaica.Demo.Avalonia.SampleAttributionManifest",
            "Mosaica.Demo.Avalonia.IAttributionLinkLauncher",
            "Mosaica.Demo.Avalonia.DesktopAttributionLinkLauncher",
            "Mosaica.Demo.Avalonia.SampleAttributionPresenter",
        };
        var actual = assembly.GetTypes()
            .Where(static type => type.Name.Contains("Attribution", StringComparison.Ordinal))
            .ToDictionary(static type => type.FullName!, StringComparer.Ordinal);
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        Assert.All(actual.Values, static type =>
        {
            Assert.False(type.IsPublic);
            Assert.False(type.IsNestedPublic);
        });
        Assert.DoesNotContain(
            assembly.GetExportedTypes(),
            static type => type.Name.Contains("Attribution", StringComparison.Ordinal));

        var source = File.ReadAllText(Repo("tests/Mosaica.Demo.Avalonia.Tests/SampleAttributionTests.cs"));
        Assert.DoesNotContain("Worktree" + "Scope", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Approved" + "Paths", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"diff\", \"--name-only\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ls-files\", \"--others\", \"--exclude-standard\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void P8B_A9_ClosedHelpersRejectCorruptArchiveAndUnknownDimensions()
    {
        var temp = Path.Combine(Path.GetTempPath(), "mosaica-p8-corrupt-" + Guid.NewGuid().ToString("N") + ".nupkg");
        var contaminated = Path.Combine(Path.GetTempPath(), "mosaica-p8-contaminated-" + Guid.NewGuid().ToString("N") + ".nupkg");
        try
        {
            File.WriteAllBytes(temp, [1, 2, 3, 4]);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPackageClean(temp, new HashSet<string>(StringComparer.Ordinal)));
            var sampleBytes = File.ReadAllBytes(Repo("samples/Mosaica.Demo.Avalonia/App.axaml"));
            using (var archive = ZipFile.Open(contaminated, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("flattened/internal-proof.axaml");
                using var stream = entry.Open();
                stream.Write(sampleBytes);
            }
            var digests = new HashSet<string>(StringComparer.Ordinal)
            {
                Convert.ToHexStringLower(SHA256.HashData(sampleBytes)),
            };
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertPackageClean(contaminated, digests));
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(contaminated)) File.Delete(contaminated);
        }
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
            foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            try
            {
                if (!process.Start()) return new CommandResult(false, -1, false, project, arguments.ToArray(), outputDirectory, "start returned false");
            }
            catch (Exception exception)
            {
                return new CommandResult(false, -1, false, project, arguments.ToArray(), outputDirectory, exception.GetType().Name + ": " + exception.Message);
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(timeoutMilliseconds);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new CommandResult(true, -1, true, project, arguments.ToArray(), outputDirectory, (await stdout) + (await stderr));
            }
            return new CommandResult(true, process.ExitCode, false, project, arguments.ToArray(), outputDirectory, (await stdout) + (await stderr));
        }
    }

    private sealed record EvaluatedItem(string ItemType, string Identity, string FullPath);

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
                arguments.Add("-getItem:ProjectReference,Compile,Content,None,EmbeddedResource,AdditionalFiles,Analyzer,ContentWithTargetPath,TfmSpecificPackageFile,BuildOutputInPackage,ResolvedFileToPublish");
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
                            return new EvaluatedItem(itemType.Name, identity.GetString()!, fullPath.GetString()!);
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
            "samples/Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.csproj", "Mosaica.Demo.Avalonia",
        ];
        private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".yml", ".yaml", ".ps1", ".sh", ".cmd", ".bat", ".py" };
        private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".mp4", ".webm", ".mp3", ".wav" };
        private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".nupkg", ".snupkg", ".zip", ".tar", ".gz", ".7z", ".exe", ".dll" };
        private static readonly HashSet<string> PublicationProperties = new(StringComparer.Ordinal)
        {
            "PackageId", "Title", "Description", "PackageDescription", "Summary", "PackageReleaseNotes",
            "PackageTags", "PackageReadmeFile", "PackageIcon", "PackageLicenseFile", "PackageProjectUrl",
            "RepositoryUrl", "PublishUrl",
        };
        private static readonly HashSet<string> PublicationItemMetadata = new(StringComparer.Ordinal)
        {
            "Pack", "PackagePath", "Publish", "CopyToPublishDirectory", "TargetPath", "Link",
        };
        private static readonly Regex PromotionAction = new(
            @"(?ix)(?<![\w-])(?:dotnet\s+(?:pack|publish)|(?:dotnet\s+)?nuget\s+push|upload-artifact|Compress-Archive|git\s+archive|tar|zip)(?![\w-])",
            RegexOptions.CultureInvariant);
        private static readonly string[] CanonicalRunTokens =
        [
            "dotnet", "run", "--project", "samples/Mosaica.Demo.Avalonia", "--",
            "--style", "<absolute-path-to-style.json>",
            "--pmtiles", "<absolute-path-to-map.pmtiles>",
            "--attribution-manifest", "<absolute-path-to-attribution.json>",
            "--source-id", "<style-source-id>",
            "--longitude", "<longitude>",
            "--latitude", "<latitude>",
            "--zoom", "<zoom>",
        ];

        internal static void AssertRootReadme(string text)
        {
            var required = new[]
            {
                "canonical source example",
                "samples/Mosaica.Demo.Avalonia/README.md",
                "IsPackable=false",
                "IsPublishable=false",
                "not packaged",
                "not release-ready",
            };
            foreach (var value in required)
            {
                if (!text.Contains(value, StringComparison.Ordinal))
                    throw new InvalidDataException($"Root README is missing canonical source boundary: {value}");
            }
            AssertNoPositivePlatformOrReleaseClaims(text);

            var forbidden = new[]
            {
                "canonical sampleではありません",
                "再配布や利用例へのコピーをしない",
                "利用者コードの実例、正式・supported・copy-ready sample ではない",
                "内部回帰・実機確認専用",
            };
            foreach (var value in forbidden)
            {
                if (text.Contains(value, StringComparison.Ordinal))
                    throw new InvalidDataException($"Root README retains the old quarantine wording: {value}");
            }

            if (!Regex.IsMatch(text, @"\[[^\]]+\]\(samples/Mosaica\.Demo\.Avalonia/README\.md\)",
                RegexOptions.CultureInvariant))
                throw new InvalidDataException("Root README must link the canonical sample README.");
        }

        internal static void AssertSampleReadme(string text)
        {
            var blocks = Regex.Matches(
                    text,
                    @"(?ms)^```(?<info>[^\r\n]*)\r?\n(?<body>.*?)^```[ \t]*$",
                    RegexOptions.CultureInvariant)
                .Select(match => (
                    Info: match.Groups["info"].Value.Trim(),
                    Body: match.Groups["body"].Value))
                .ToArray();
            if (blocks.Length != 3)
                throw new InvalidDataException($"Sample README must contain exactly three fenced blocks, observed {blocks.Length}.");
            if (blocks.Count(block => block.Info == "csharp public-composition") != 1)
                throw new InvalidDataException("Sample README must contain exactly one public-composition block.");
            if (blocks.Count(block => block.Info == "powershell") != 1
                || blocks.Count(block => block.Info == "bash") != 1)
                throw new InvalidDataException("Sample README must contain exactly one PowerShell and one Bash command block.");
            if (PromotionAction.IsMatch(text))
                throw new InvalidDataException("Sample README contains an unapproved promotion command.");

            var options = new[]
            {
                "--style", "--pmtiles", "--attribution-manifest", "--source-id",
                "--longitude", "--latitude", "--zoom",
            };
            foreach (var block in blocks.Where(block => block.Info is "powershell" or "bash"))
            {
                AssertCanonicalShellBlock(block.Info, block.Body, options);
            }

            var headings = new[]
            {
                "# Mosaica Avalonia source example",
                "## 前提",
                "## public-only composition",
                "## attribution manifest",
                "## 起動例",
                "## UI で確認できること",
                "## ownership と終了",
                "## unsupported / not claimed",
            };
            var position = -1;
            foreach (var heading in headings)
            {
                var next = text.IndexOf(heading, StringComparison.Ordinal);
                if (next <= position)
                    throw new InvalidDataException($"Sample README headings are out of order: {heading}");
                position = next;
            }

            var required = new[]
            {
                "canonical source example", "not packaged", "not release-ready", ".NET 10", "Style JSON", "PMTiles",
                "attribution manifest", "Data", "Style", "Glyphs", "Sprite", "RequireResolved", "MapControl",
                "pan", "HitTest", "runtime status/diagnostic", "caller-owned", "OpenStreetMap", "GSI", "custom",
                "WPF", "mobile", "Blazor", "Unity", "Kitty", "3D extrusion", "package release",
            };
            foreach (var value in required)
            {
                if (!text.Contains(value, StringComparison.Ordinal))
                    throw new InvalidDataException($"Sample README is missing required contract text: {value}");
            }
            AssertNoPositivePlatformOrReleaseClaims(text);

            var normalized = Normalize(text);
            if (normalized.Contains("japan-20260806", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:/Users/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:\\Users\\", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(normalized, @"(?i)(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.CultureInvariant)
                || normalized.Contains("AttributionDeclaration.NotRequired", StringComparison.Ordinal))
                throw new InvalidDataException("Sample README contains a fixture, absolute path, digest, or NotRequired example.");

            foreach (Match match in Regex.Matches(text, @"\[[^\]]*\]\((?<target>[^)]+)\)", RegexOptions.CultureInvariant))
            {
                var target = Normalize(match.Groups["target"].Value);
                if (Regex.IsMatch(target, @"(?i)(?:\.nupkg|\.snupkg|\.zip|\.tar|\.gz|\.7z|\.exe|\.dll|\.png|\.jpg|\.jpeg|\.gif|\.webp|\.svg|\.mp4|\.webm|\.mp3|\.wav)$", RegexOptions.CultureInvariant)
                    || Regex.IsMatch(target, @"(?i)(?:binary|package|media|archive|download|release)", RegexOptions.CultureInvariant))
                    throw new InvalidDataException($"Sample README links a publication artifact: {target}");
            }
        }

        private static void AssertCanonicalShellBlock(string info, string body, IReadOnlyList<string> options)
        {
            var lines = body
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(static line => line.Length != 0)
                .ToArray();
            if (lines.Length != 1)
                throw new InvalidDataException($"{info} must contain exactly one non-empty command line.");
            if (PromotionAction.IsMatch(lines[0]))
                throw new InvalidDataException($"{info} contains a promotion command.");

            var tokens = Regex.Split(lines[0], @"\s+", RegexOptions.CultureInvariant)
                .Where(static token => token.Length != 0)
                .ToArray();
            if (!tokens.SequenceEqual(CanonicalRunTokens, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"{info} must contain exactly the canonical dotnet run command and approved placeholder values.");
            }

            foreach (var option in options)
            {
                if (tokens.Count(token => string.Equals(token, option, StringComparison.Ordinal)) != 1)
                    throw new InvalidDataException($"{info} must contain option exactly once: {option}");
            }
        }

        private static void AssertNoPositivePlatformOrReleaseClaims(string text)
        {
            var releaseNeutralized = Regex.Replace(
                text,
                @"(?i)\bnot\s+release-ready\b",
                string.Empty,
                RegexOptions.CultureInvariant);
            if (Regex.IsMatch(releaseNeutralized, @"(?i)\brelease-ready\b", RegexOptions.CultureInvariant))
                throw new InvalidDataException("README makes a positive release-ready claim.");

            var platformNeutralized = text.Replace(
                "WPF、mobile、Blazor、Unity、Kitty 対応済みとも宣言しません",
                string.Empty,
                StringComparison.Ordinal);
            if (Regex.IsMatch(
                    platformNeutralized,
                    @"(?is)\b(?:WPF|mobile|Blazor|Unity|Kitty)\b.{0,48}\b(?:supported|support(?:ed)?|対応済み|対応|ready)\b",
                    RegexOptions.CultureInvariant))
                throw new InvalidDataException("README makes a positive platform-support claim.");
            if (Regex.IsMatch(text, @"(?i)\bsupported\s+package\b", RegexOptions.CultureInvariant))
                throw new InvalidDataException("README makes a supported-package claim.");
        }

        internal static bool IsTextSurface(string input)
        {
            var path = Normalize(input);
            var extension = Path.GetExtension(path);
            var fileName = Path.GetFileName(path);
            var rootFile = !path.Contains('/');
            if (rootFile && (fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("CHANGELOG", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("RELEASE", StringComparison.OrdinalIgnoreCase))
                && (extension.Length == 0 || extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".html", StringComparison.OrdinalIgnoreCase))) return true;
            if (path.StartsWith("docs/", StringComparison.Ordinal) && (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".html", StringComparison.OrdinalIgnoreCase))) return true;
            if (path.StartsWith("samples/", StringComparison.Ordinal) && fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase)) return true;
            if ((path.StartsWith(".github/workflows/", StringComparison.Ordinal) || path.StartsWith(".github/actions/", StringComparison.Ordinal)
                || path.StartsWith("scripts/", StringComparison.Ordinal) || path.StartsWith("eng/", StringComparison.Ordinal)) && ScriptExtensions.Contains(extension)) return true;
            if (rootFile && ScriptExtensions.Contains(extension))
            {
                var stem = Path.GetFileNameWithoutExtension(fileName);
                if (new[] { "build", "pack", "publish", "release" }.Any(prefix => stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase);
        }

        internal static void AssertTextAllowed(string input, string text)
        {
            var path = Normalize(input);
            if (!IsTextSurface(path)) return;
            if (path.Equals("README.md", StringComparison.Ordinal))
            {
                AssertRootReadme(text);
                return;
            }
            if (path.Equals("samples/Mosaica.Demo.Avalonia/README.md", StringComparison.Ordinal))
            {
                AssertSampleReadme(text);
                return;
            }
            var extension = Path.GetExtension(path);
            var isProjectInput = extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase);
            if (isProjectInput)
            {
                AssertProjectPublicationMetadata(path, text);
                return;
            }
            if (SampleIdentities.Any(identity => Normalize(text).Contains(identity, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{path} publishes the internal sample identity.");
            var isCommandSurface = path.StartsWith(".github/", StringComparison.Ordinal)
                || path.StartsWith("scripts/", StringComparison.Ordinal) || path.StartsWith("eng/", StringComparison.Ordinal)
                || (!path.Contains('/') && ScriptExtensions.Contains(extension));
            if (isCommandSurface && PromotionAction.IsMatch(text))
                throw new InvalidDataException($"{path} contains an unapproved promotion action.");
        }

        internal static void AssertProjectPublicationMetadata(string path, string text)
        {
            XDocument document;
            try { document = XDocument.Parse(text, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo); }
            catch (Exception exception) { throw new InvalidDataException($"{path} is not valid project XML.", exception); }
            foreach (var element in document.Descendants())
            {
                var name = element.Name.LocalName;
                if (PublicationProperties.Contains(name)) AssertMetadataText(path, element.Value);
                var hasPublicationMetadata = element.Attributes().Any(attribute =>
                        PublicationItemMetadata.Contains(attribute.Name.LocalName)
                        && !string.Equals(attribute.Value, "false", StringComparison.OrdinalIgnoreCase))
                    || element.Elements().Any(child => PublicationItemMetadata.Contains(child.Name.LocalName));
                if (!hasPublicationMetadata) continue;
                foreach (var attribute in element.Attributes()) AssertMetadataText(path, attribute.Value);
                foreach (var child in element.Elements()) AssertMetadataText(path, child.Value);
            }
        }

        internal static void AssertMetadataText(string source, string text)
        {
            var normalized = Normalize(text);
            if (SampleIdentities.Any(identity => normalized.Contains(identity, StringComparison.OrdinalIgnoreCase))
                || normalized.Contains("copy-ready", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("supported sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("canonical sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("利用者コードの実例", StringComparison.Ordinal))
                throw new InvalidDataException($"{source} contains internal-sample publication metadata.");
        }

        internal static void AssertSampleProperties(IReadOnlyDictionary<string, string> properties)
        {
            Require(properties, "IsPackable", "false");
            Require(properties, "IsPublishable", "false");
            Require(properties, "OutputType", "Exe");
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
                if (identity.Contains("samples/Mosaica.Demo.Avalonia/", StringComparison.OrdinalIgnoreCase)
                    || identity.EndsWith("samples/Mosaica.Demo.Avalonia", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{itemType} identity traverses the internal sample: {identity}");
                if (string.IsNullOrWhiteSpace(item.FullPath) || !Path.IsPathFullyQualified(item.FullPath))
                    throw new InvalidDataException($"{itemType} has an invalid FullPath.");
                var fullPath = Path.GetFullPath(item.FullPath);
                if (IsWithin(Path.Combine(root, "samples", "Mosaica.Demo.Avalonia"), fullPath))
                    throw new InvalidDataException($"{itemType} reaches the internal sample: {fullPath}");
                if (requireExistingFiles && !File.Exists(fullPath))
                    throw new InvalidDataException($"{itemType} FullPath is not an existing regular file: {fullPath}");
            }
        }

        internal static void AssertArtifactPaths(IEnumerable<string> paths)
        {
            foreach (var input in paths)
            {
                var path = Normalize(input);
                var extension = Path.GetExtension(path);
                var sampleNamed = IsSamplePath(path) || path.Contains("Mosaica.Demo.Avalonia", StringComparison.OrdinalIgnoreCase);
                if (sampleNamed && (MediaExtensions.Contains(extension) || ArchiveExtensions.Contains(extension)))
                    throw new InvalidDataException($"Tracked sample artifact is forbidden: {path}");
            }
        }

        internal static void AssertCommandResults(IReadOnlyCollection<CommandResult> results, int expected)
        {
            if (results.Count != expected) throw new InvalidDataException($"Expected {expected} commands, observed {results.Count}.");
            var failure = results.FirstOrDefault(static result => !result.Started || result.TimedOut || result.ExitCode != 0);
            if (failure is not null) throw new InvalidDataException($"Command failed or timed out: {failure.Output}");
        }

        internal static IReadOnlyList<(string ArchivePath, string PackageId)> AssertPackResults(
            IReadOnlyCollection<CommandResult> results,
            IReadOnlyDictionary<string, string> expectedProjects)
        {
            AssertCommandResults(results, expectedProjects.Count);
            var byProject = new Dictionary<string, CommandResult>(StringComparer.Ordinal);
            var outputs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var result in results)
            {
                if (!byProject.TryAdd(result.Project, result)) throw new InvalidDataException($"Project was packed more than once: {result.Project}");
                if (!expectedProjects.ContainsKey(result.Project)) throw new InvalidDataException($"Unexpected packed project: {result.Project}");
                if (result.Arguments.Length != 5
                    || result.Arguments[0] != "pack" || result.Arguments[1] != result.Project
                    || result.Arguments[2] != "--no-restore" || result.Arguments[3] != "--output"
                    || string.IsNullOrWhiteSpace(result.OutputDirectory)
                    || !Path.GetFullPath(result.Arguments[4]).Equals(Path.GetFullPath(result.OutputDirectory),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException($"Pack arguments/output do not match project {result.Project}.");
                if (!outputs.Add(Path.GetFullPath(result.OutputDirectory)))
                    throw new InvalidDataException("Pack projects must use distinct output directories.");
            }
            if (!byProject.Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedProjects.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidDataException("Packable project set has a missing or substituted project.");

            var archives = new List<(string ArchivePath, string PackageId)>();
            foreach (var (project, packageId) in expectedProjects)
            {
                var result = byProject[project];
                if (!Directory.Exists(result.OutputDirectory)) throw new InvalidDataException($"Pack output directory is missing: {project}");
                var projectArchives = Directory.EnumerateFiles(result.OutputDirectory, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(static path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase)).ToArray();
                var primary = projectArchives.Where(static path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (primary.Length != 1) throw new InvalidDataException($"Expected exactly one nupkg for {project}, observed {primary.Length}.");
                var actualPackageId = ReadPackageId(primary[0]);
                if (!string.Equals(packageId, actualPackageId, StringComparison.Ordinal))
                    throw new InvalidDataException($"PackageId mismatch for {project}: expected {packageId}, actual {actualPackageId}.");
                archives.AddRange(projectArchives.Select(path => (path, packageId)));
            }
            return archives;
        }

        internal static void AssertPackageClean(string archivePath, IReadOnlySet<string> sampleDigests, string? expectedPackageId = null)
        {
            try
            {
                using var archive = ZipFile.OpenRead(archivePath);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string? actualPackageId = null;
                foreach (var entry in archive.Entries)
                {
                    var name = Normalize(entry.FullName);
                    if (!names.Add(name)) throw new InvalidDataException($"Duplicate ZIP entry: {name}");
                    if (SampleIdentities.Any(identity => name.Contains(identity, StringComparison.OrdinalIgnoreCase))
                        || Regex.IsMatch(name, @"(?i)Mosaica\.Demo\.Avalonia\.(?:dll|pdb|deps\.json|runtimeconfig\.json)$"))
                        throw new InvalidDataException($"Package contains sample identity: {name}");
                    if (entry.FullName.EndsWith('/')) continue;
                    using var stream = entry.Open();
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    var bytes = memory.ToArray();
                    var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (sampleDigests.Contains(digest)) throw new InvalidDataException($"Package contains a tracked sample file: {name}");
                    if (IsPackageTextMetadata(name))
                    {
                        string text;
                        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
                        catch (DecoderFallbackException exception) { throw new InvalidDataException($"Package metadata is not valid UTF-8: {name}", exception); }
                        AssertMetadataText(name, text);
                        if (name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                        {
                            if (actualPackageId is not null) throw new InvalidDataException("Package contains multiple nuspec files.");
                            actualPackageId = ParsePackageId(text, name);
                        }
                    }
                }
                if (expectedPackageId is not null && !string.Equals(expectedPackageId, actualPackageId, StringComparison.Ordinal))
                    throw new InvalidDataException($"Expected package id {expectedPackageId}, actual {actualPackageId ?? "<missing>"}.");
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception) { throw new InvalidDataException("Package ZIP inspection failed closed.", exception); }
        }

        private static string ReadPackageId(string archivePath)
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var nuspec = Assert.Single(archive.Entries, static entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
            using var reader = new StreamReader(nuspec.Open(), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            AssertMetadataText(nuspec.FullName, text);
            return ParsePackageId(text, nuspec.FullName);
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
                || Path.GetFileName(name).StartsWith("README", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSamplePath(string path) =>
            Normalize(path).Contains("samples/Mosaica.Demo.Avalonia", StringComparison.OrdinalIgnoreCase)
            || Normalize(path).EndsWith("Mosaica.Demo.Avalonia.csproj", StringComparison.OrdinalIgnoreCase);

        internal static bool IsWithin(string parent, string candidate)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var parentPath = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidatePath = Path.GetFullPath(candidate);
            return candidatePath.StartsWith(parentPath, comparison);
        }

        private static string Normalize(string value) => value.Replace('\\', '/');

        private static void Require(IReadOnlyDictionary<string, string> properties, string name, string expected)
        {
            if (!properties.TryGetValue(name, out var actual) || !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Expected evaluated {name}={expected}, actual={actual ?? "<missing>"}.");
        }
    }

    private static string[] GitLines(string root, params string[] arguments)
    {
        var result = Git(root, arguments);
        if (result.ExitCode != 0) throw new InvalidDataException(result.Output);
        return result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static path => path.Replace('\\', '/')).ToArray();
    }

    private static string ValidManifest(
        string? entries = null,
        string? styleSha = null,
        string? pmSha = null,
        int pmLength = 4,
        string sourceAttribution = "null") => $$"""
    {"version":1,"binding":{"sourceId":"source","sourceAttribution":{{sourceAttribution}},"styleSha256":"{{styleSha ?? new string('a', 64)}}","glyphsUri":null,"spriteUri":null,"pmTilesFileName":"map.pmtiles","pmTilesByteLength":{{pmLength}},"pmTilesSha256":"{{pmSha ?? new string('b', 64)}}"},"resources":[{"id":"data","kind":"Data","identity":"Synthetic data"},{"id":"style","kind":"Style","identity":"Synthetic style"}],"notApplicable":[{"kind":"Schema","reason":"NoSchemaDependency"},{"kind":"Glyphs","reason":"NoRuntimeGlyphReference"},{"kind":"Sprite","reason":"NoRuntimeSpriteReference"},{"kind":"Font","reason":"NoIndependentFontAsset"},{"kind":"Icon","reason":"NoIndependentIconAsset"}],"entries":[{{entries ?? "{\"providerId\":\"synthetic\",\"displayText\":\"Synthetic fixture\",\"appliesTo\":[\"data\",\"style\"],\"links\":[{\"kind\":\"License\",\"label\":\"Licence\",\"uri\":\"https://example.invalid/license\"}]}"}}]}
    """;

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ResourceJson(string id, string kind, string identity) =>
        $"{{\"id\":{JsonSerializer.Serialize(id)},\"kind\":{JsonSerializer.Serialize(kind)},\"identity\":{JsonSerializer.Serialize(identity)}}}";

    private static string LinkJson(string kind, string label, string uri) =>
        $"{{\"kind\":{JsonSerializer.Serialize(kind)},\"label\":{JsonSerializer.Serialize(label)},\"uri\":{JsonSerializer.Serialize(uri)}}}";

    private static string EntryJson(string providerId, string displayText, string appliesTo, string links) =>
        $"{{\"providerId\":{JsonSerializer.Serialize(providerId)},\"displayText\":{JsonSerializer.Serialize(displayText)},\"appliesTo\":{appliesTo},\"links\":{links}}}";

    private static string ReplaceArray(string json, string property, string contents)
    {
        var marker = "\"" + property + "\":[";
        var start = json.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        Assert.True(start >= marker.Length);
        var depth = 1;
        var inString = false;
        var escaped = false;
        var end = start;
        for (; end < json.Length; end++)
        {
            var character = json[end];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inString = false;
                continue;
            }
            if (character == '"') inString = true;
            else if (character == '[') depth++;
            else if (character == ']' && --depth == 0) break;
        }
        return json[..start] + contents + json[end..];
    }

    private static void AssertPathFailure(string json, string path, string reason)
    {
        var error = Assert.Throws<InvalidDataException>(() => SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    private static void AssertUtf8Boundary(string field, int maxBytes, Func<string, string> create)
    {
        var exact = new string('x', maxBytes);
        Assert.NotNull(SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(create(exact))));
        var error = Assert.Throws<InvalidDataException>(() =>
            SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(create(exact + "x"))));
        Assert.Contains($"exceeds {maxBytes} UTF-8 bytes", error.Message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(field));
    }

    private static string MutatePowerShellCommand(string readme, Func<string, string> mutation)
    {
        var match = Regex.Match(
            readme,
            @"(?ms)^```powershell[^\r\n]*\r?\n(?<body>.*?)^```[ \t]*$",
            RegexOptions.CultureInvariant);
        Assert.True(match.Success, "The sample README must contain a PowerShell command block.");
        var body = mutation(match.Groups["body"].Value);
        var start = match.Groups["body"].Index;
        var end = start + match.Groups["body"].Length;
        return readme[..start] + body + readme[end..];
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
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000));
        return (process.ExitCode, process.ExitCode == 0 ? output : output + error);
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

    private sealed class RecordingLauncher : IAttributionLinkLauncher
    {
        internal List<SampleAttributionLink> Links { get; } = [];
        public void Launch(SampleAttributionLink link) => Links.Add(link);
    }

    private sealed class ThrowingLauncher : IAttributionLinkLauncher
    {
        public void Launch(SampleAttributionLink link) => throw new InvalidOperationException("launcher");
    }

    private sealed class CommitTarget : ISampleMapCommitTarget
    {
        internal List<string> Events { get; } = [];
        internal bool ThrowAttribution { get; init; }
        public Task CommitAsync(SampleCanonicalCommit commit)
        {
            Events.Add("commit");
            return Task.CompletedTask;
        }
        public void SetAttribution(SampleAttributionSnapshot attribution)
        {
            Events.Add("attribution");
            if (ThrowAttribution) throw new InvalidOperationException("attribution");
        }
        public void SetCenter(LngLat center) => Events.Add("center");
        public void SetZoom(double zoom) => Events.Add("zoom");
        public void SetSource(IMvtTileSource? source) => Events.Add("source");
        public void SetRuntimeBinding(StyleRuntimeBinding? binding) => Events.Add("runtime");
        public void SetTileVisibilityDiagnosticsEnabled(bool enabled) => Events.Add("diagnostics");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemoryReader(byte[] bytes) : IRandomAccessReader
    {
        private readonly byte[] _bytes = bytes.ToArray();
        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset >= _bytes.Length) return ValueTask.FromResult(0);
            var count = Math.Min(destination.Length, _bytes.Length - (int)offset);
            _bytes.AsMemory((int)offset, count).CopyTo(destination);
            return ValueTask.FromResult(count);
        }
        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(_bytes.Length);
    }

    private static ValueTask<PmTilesTileSource> OpenSyntheticSource(string? metadata) =>
        PmTilesTileSource.OpenAsync(new MemoryReader(SyntheticArchive(metadata)), "source", CancellationToken.None);

    private static byte[] SyntheticArchive(string? metadata)
    {
        var root = new byte[] { 1, 0, 1, 1, 1 };
        var json = metadata is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(metadata);
        var rootOffset = PmTilesHeader.SerializedLength;
        var metadataOffset = rootOffset + root.Length;
        var tileOffset = metadataOffset + json.Length;
        var bytes = new byte[tileOffset + 1];
        "PMTiles"u8.CopyTo(bytes);
        bytes[7] = 3;
        WriteUInt64(bytes, 8, rootOffset); WriteUInt64(bytes, 16, root.Length);
        WriteUInt64(bytes, 24, metadataOffset); WriteUInt64(bytes, 32, json.Length);
        WriteUInt64(bytes, 40, tileOffset); WriteUInt64(bytes, 48, 0);
        WriteUInt64(bytes, 56, tileOffset); WriteUInt64(bytes, 64, 1);
        WriteUInt64(bytes, 72, 1); WriteUInt64(bytes, 80, 1); WriteUInt64(bytes, 88, 1);
        bytes[96] = 1; bytes[97] = 1; bytes[98] = 1; bytes[99] = 1;
        bytes[100] = 0; bytes[101] = 0; bytes[118] = 0;
        root.CopyTo(bytes, rootOffset); json.CopyTo(bytes, metadataOffset); bytes[tileOffset] = 1;
        return bytes;
    }

    private static void WriteUInt64(byte[] destination, int offset, long value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), checked((ulong)value));

    private sealed class MissingAssetResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());
    }
}
