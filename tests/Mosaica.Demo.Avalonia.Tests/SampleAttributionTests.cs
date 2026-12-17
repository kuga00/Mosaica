using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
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
    // The canonical script normally completes in roughly two minutes.  Keep a
    // bounded total watchdog so a hung child is detected promptly; process-tree
    // cleanup remains independently bounded.
    private static readonly TimeSpan CanonicalScriptWatchdog = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan ProcessTreeCleanupWatchdog = TimeSpan.FromSeconds(30);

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
        var files = Git(RepoDirectory(), "ls-files", "-z", "--cached");
        Assert.True(files.ExitCode == 0, $"git ls-files failed (exit {files.ExitCode}): {files.Output}");
        Assert.DoesNotContain(files.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries),
            path => mediaExtensions.Contains(Path.GetExtension(path)));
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
    public void S7c_PublicSampleUsesOnlyThePreviewPackageAndStaysOutsideTheSolution()
    {
        const string sample = "samples/Mosaica.Sample.Avalonia/Mosaica.Sample.Avalonia.csproj";
        var project = XDocument.Load(Repo(sample));
        Assert.DoesNotContain(project.Descendants(), item => item.Name.LocalName is "ProjectReference" or "InternalsVisibleTo");
        var package = Assert.Single(project.Descendants("PackageReference"));
        Assert.Equal("Mosaica.Avalonia", (string?)package.Attribute("Include"));
        Assert.Equal("[0.1.0-preview.1]", (string?)package.Attribute("Version"));
        Assert.Equal("false", project.Descendants("IsPackable").Single().Value);
        Assert.Equal("false", project.Descendants("IsPublishable").Single().Value);
        Assert.DoesNotContain("Mosaica.Sample.Avalonia", File.ReadAllText(Repo("Mosaica.slnx")), StringComparison.Ordinal);
        Assert.Contains("<mosaica:MapControl", File.ReadAllText(Repo("samples/Mosaica.Sample.Avalonia/MainWindow.axaml")), StringComparison.Ordinal);
    }

    [Fact]
    public void P8_5a_A2_CommonMetadataAndPackageReadmeContractAreExplicit()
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

        var readme = File.ReadAllText(Repo("PACKAGE_README.md"));
        foreach (var phrase in new[]
        {
            "Mosaica.Avalonia", "Mosaica.UI.Avalonia", "MapControl", "StyleUri",
            "https://github.com/kuga00/Mosaica/blob/main/GETTING_STARTED.md",
            "samples/Mosaica.Demo.Avalonia/README.md", "Style JSON", "PMTiles", "glyph", "sprite", "attribution",
        })
            Assert.Contains(phrase, readme, StringComparison.OrdinalIgnoreCase);
        PublicationBoundary.AssertPackageReadmeText("PACKAGE_README.md", readme);
    }

    [WindowsPowerShellFact]
    public async Task ProcessSupervisor_TimeoutAwaitsChildTreeAndWorkspaceCleanup()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "mosaica-p8-process-supervision-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(workspace));
        var script = Path.Combine(workspace, "sleep-with-child.ps1");

        using var unrelated = new Process
        {
            StartInfo = new ProcessStartInfo("pwsh")
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        unrelated.StartInfo.ArgumentList.Add("-NoProfile");
        unrelated.StartInfo.ArgumentList.Add("-Command");
        unrelated.StartInfo.ArgumentList.Add("Start-Sleep -Seconds 60");
        var unrelatedStarted = false;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("pwsh")
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-File");
        process.StartInfo.ArgumentList.Add(script);
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        Task<HashSet<int>>? treeObserver = null;
        var processStarted = false;
        var failures = new List<Exception>();
        Directory.CreateDirectory(workspace);
        try
        {
            File.WriteAllText(script, """
                $ErrorActionPreference = 'Stop'
                $child = Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 60') -PassThru
                Write-Output ("child-pid=" + $child.Id)
                Start-Sleep -Seconds 60
                """);
            Assert.True(unrelatedStarted = unrelated.Start());
            Assert.True(processStarted = process.Start());
            stderr = process.StandardError.ReadToEndAsync();
            treeObserver = ProcessTreeSupervisor.ObserveDescendantsUntilExitAsync(process);
            string? readiness;
            try { readiness = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException ex) { throw new TimeoutException("Test fixture did not announce its child process.", ex); }
            Assert.StartsWith("child-pid=", readiness);
            stdout = process.StandardOutput.ReadToEndAsync();
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await process.WaitForExitAsync(watchdog.Token));

            var cleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
            var output = readiness + Environment.NewLine
                + (await CollectProcessOutputAsync(stdout, stderr, TimeSpan.FromSeconds(5))).Output;
            Assert.True(cleanup.ObservedDescendantCount >= 1,
                $"Expected the child process to be observed before termination. Output: {output}");
            Assert.True(cleanup.Completed, cleanup.ErrorMessage);
            Assert.Empty(cleanup.RemainingProcessIds);
            Assert.False(ProcessTreeSupervisor.HasIdentityForTesting(process.Id),
                "Terminal cleanup must retire the root, descendants, and job state for the captured identity.");
            Assert.False(unrelated.HasExited,
                "The sibling process must not be killed as part of the supervised process tree.");
        }
        catch (Exception ex) { failures.Add(ex); }
        finally
        {
            try
            {
                if (processStarted)
                {
                    var cleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
                    Assert.True(cleanup.Completed, $"Fixture process cleanup failed: {cleanup.ErrorMessage}");
                }
            }
            catch (Exception ex) { failures.Add(ex); }
            try
            {
                if (unrelatedStarted && !unrelated.HasExited)
                {
                    var cleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(unrelated, ProcessTreeCleanupWatchdog);
                    Assert.True(cleanup.Completed, $"Sibling process cleanup failed: {cleanup.ErrorMessage}");
                }
            }
            catch (Exception ex) { failures.Add(ex); }
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try { Directory.Delete(workspace, recursive: true); break; }
                    catch (DirectoryNotFoundException) { break; }
                    catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                    { await Task.Delay(50); }
                }
            }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException(failures);
        Assert.False(Directory.Exists(workspace));
    }

    private static async Task<(bool Completed, string Output)> CollectProcessOutputAsync(
        Task<string> stdout,
        Task<string> stderr,
        TimeSpan timeout)
    {
        var all = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(all, Task.Delay(timeout)) != all)
            return (false, $"[process output did not close within {timeout}]");
        try
        {
            return (true, (await stdout) + (await stderr));
        }
        catch (Exception exception)
        {
            return (false, $"[process output drain failed: {exception.GetType().Name}: {exception.Message}]");
        }
    }

    private static async Task<bool> WaitWithWatchdogAsync(Task operation, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.IsCompleted) return false;
        if (timeout <= TimeSpan.Zero) return true;
        return await Task.WhenAny(operation, Task.Delay(timeout)).ConfigureAwait(false) != operation;
    }

    [Fact]
    public async Task CanonicalWatchdogTimeoutSeamDetectsHangWithoutSleeping()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Stopwatch.GetTimestamp();
        Assert.True(await WaitWithWatchdogAsync(pending.Task, TimeSpan.Zero));
        Assert.False(await WaitWithWatchdogAsync(Task.CompletedTask, TimeSpan.Zero));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ProbeCleanupIsExactOwnershipAndPreservesSamePrefixDirectory()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var owned = Path.Combine(Path.GetTempPath(), "mosaica-package-probe-" + suffix + "-owned");
        var sibling = Path.Combine(Path.GetTempPath(), "mosaica-package-probe-" + suffix + "-sibling");
        Directory.CreateDirectory(owned);
        Directory.CreateDirectory(sibling);
        try
        {
            File.WriteAllText(Path.Combine(owned, "owned.txt"), "owned");
            File.WriteAllText(Path.Combine(sibling, "unowned.txt"), "unowned");
            PublicationBoundary.DeleteExactProbeRoot(owned);
            Assert.False(Directory.Exists(owned));
            Assert.True(File.Exists(Path.Combine(sibling, "unowned.txt")));
            var script = File.ReadAllText(Repo("eng/pack-local-release-candidate.ps1"));
            Assert.Contains("$probeRootCreated", script, StringComparison.Ordinal);
            Assert.Contains("Remove-Item -LiteralPath $probeRoot", script, StringComparison.Ordinal);
            Assert.DoesNotContain("Get-ChildItem -Directory -Filter 'mosaica-package-probe-*'", script, StringComparison.Ordinal);
            var probeCreate = script.IndexOf("CreateDirectory($probeRoot)", StringComparison.Ordinal);
            var probeTry = script.LastIndexOf("try {", probeCreate, StringComparison.Ordinal);
            var probeFinally = script.LastIndexOf("finally {", StringComparison.Ordinal);
            Assert.True(probeTry >= 0 && probeTry < probeCreate && probeFinally > probeCreate,
                "Probe creation and every operation must be enclosed by one exact-root try/finally.");
        }
        finally
        {
            if (Directory.Exists(owned)) Directory.Delete(owned, recursive: true);
            if (Directory.Exists(sibling)) Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
        public void ProcessCleanupRequiresPidAndCreationTimeIdentityAndUsesJobObject()
        {
            using var current = Process.GetCurrentProcess();
            var start = current.StartTime.ToUniversalTime();
            Assert.True(ProcessTreeSupervisor.ProcessIdentityMatches(current, start));
            Assert.False(ProcessTreeSupervisor.ProcessIdentityMatches(current, start.AddTicks(1)));
            Assert.True(ProcessTreeSupervisor.IdentityMatches(current.Id, start, current.Id, start, exited: false));
            Assert.False(ProcessTreeSupervisor.IdentityMatches(current.Id, start, current.Id + 1, start, exited: false));
            Assert.False(ProcessTreeSupervisor.IdentityMatches(current.Id, start, current.Id, start.AddTicks(1), exited: false));
            Assert.False(ProcessTreeSupervisor.IdentityMatches(current.Id, start, current.Id, start, exited: true));
            var source = File.ReadAllText(Repo("tests/Mosaica.Demo.Avalonia.Tests/SampleAttributionTests.cs"));
            Assert.Contains("CreateJobObject", source, StringComparison.Ordinal);
            Assert.Contains("AssignProcessToJobObject", source, StringComparison.Ordinal);
            Assert.Contains("StartTime", source, StringComparison.Ordinal);
        }

        [Fact]
        public void ProcessCleanupRejectsIdentitySubstitutionBeforeAnyNativeOperation()
        {
            var source = File.ReadAllText(Repo("tests/Mosaica.Demo.Avalonia.Tests/SampleAttributionTests.cs"));
            var assign = source.LastIndexOf("private static void TryAssignKillOnCloseJob", StringComparison.Ordinal);
            var open = source.IndexOf("OpenProcess", assign, StringComparison.Ordinal);
            var guard = source.IndexOf("ProcessIdentityMatches(process, expectedStartUtc)", assign, StringComparison.Ordinal);
            var release = source.IndexOf("AssignProcessToJobObject", assign, StringComparison.Ordinal);
            Assert.True(assign >= 0 && guard >= assign && open > guard && release > guard,
                "The root PID/start-time guard must precede OpenProcess and assignment.");
            Assert.Contains("RootIdentities", source, StringComparison.Ordinal);
            Assert.Contains("ObservedIdentities", source, StringComparison.Ordinal);
            Assert.Contains("JobHandle", source, StringComparison.Ordinal);
        }

        [Fact]
        public void ProcessCleanupRetiresStalePidIdentityAndCapturesReplacement()
        {
            var rootPid = 1_000_000_000 + Random.Shared.Next(1_000_000);
            var childPid = rootPid + 1;
            var firstStart = new DateTime(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);
            var replacementStart = firstStart.AddTicks(1);
            try
            {
                ProcessTreeSupervisor.SeedIdentityForTesting(rootPid, firstStart);
                ProcessTreeSupervisor.SeedObservedIdentityForTesting(rootPid, firstStart, childPid, firstStart);
                Assert.True(ProcessTreeSupervisor.TryGetObservedIdentityForTesting(rootPid, childPid, out var observedFirst));
                Assert.Equal(firstStart, observedFirst);

                // A reused PID retires the old root and every descendant
                // identity before the replacement is admitted.
                ProcessTreeSupervisor.SeedIdentityForTesting(rootPid, replacementStart);
                Assert.False(ProcessTreeSupervisor.TryGetObservedIdentityForTesting(rootPid, childPid, out _));
                ProcessTreeSupervisor.SeedObservedIdentityForTesting(rootPid, replacementStart, childPid, replacementStart);
                Assert.True(ProcessTreeSupervisor.TryGetObservedIdentityForTesting(rootPid, childPid, out var observedReplacement));
                Assert.Equal(replacementStart, observedReplacement);
            }
            finally
            {
                ProcessTreeSupervisor.RetireIdentityForTesting(rootPid, replacementStart);
                ProcessTreeSupervisor.RetireIdentityForTesting(rootPid, firstStart);
            }

            Assert.False(ProcessTreeSupervisor.HasIdentityForTesting(rootPid));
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
        internal bool ProbeDirectoriesCleaned { get; private set; }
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
            ProbeDirectoriesCleaned = false;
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
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(script);
            startInfo.ArgumentList.Add("-OutputDirectory");
            startInfo.ArgumentList.Add(output);
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            startInfo.Environment["PATH"] = userDotNet + Path.PathSeparator + path;
            startInfo.Environment["DOTNET_ROOT"] = userDotNet;
            startInfo.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";

            using var process = new Process { StartInfo = startInfo };
            Task<string>? stdout = null;
            Task<string>? stderr = null;
            Task<HashSet<int>>? treeObserver = null;
            var started = false;
            try
            {
                if (!(started = process.Start()))
                    throw new Xunit.Sdk.XunitException("Canonical package script process did not start.");
                stdout = process.StandardOutput.ReadToEndAsync();
                stderr = process.StandardError.ReadToEndAsync();
                treeObserver = ProcessTreeSupervisor.ObserveDescendantsUntilExitAsync(process);
                if (await WaitWithWatchdogAsync(process.WaitForExitAsync(), CanonicalScriptWatchdog))
                {
                    var cleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
                    var timedOutOutput = (await CollectProcessOutputAsync(stdout, stderr, TimeSpan.FromSeconds(5))).Output;
                    if (!cleanup.Completed)
                        throw new Xunit.Sdk.XunitException(
                            $"Canonical package script watchdog expired and process-tree cleanup did not complete: {cleanup.ErrorMessage}\n{timedOutOutput}");
                    throw new Xunit.Sdk.XunitException(
                        $"Canonical package script exceeded its {CanonicalScriptWatchdog.TotalMinutes:0} minute watchdog.\n{timedOutOutput}");
                }

                var outputState = await CollectProcessOutputAsync(stdout, stderr, ProcessTreeCleanupWatchdog);
                var normalCleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
                if (!normalCleanup.Completed)
                    throw new Xunit.Sdk.XunitException(
                        $"Canonical package script process-tree cleanup failed: {normalCleanup.ErrorMessage}");
                if (!outputState.Completed)
                    throw new Xunit.Sdk.XunitException(
                        $"Canonical package script output drain failed: {outputState.Output}");

                ExitCode = process.ExitCode;
                OutputText = outputState.Output;
                if (ExitCode != 0)
                    throw new Xunit.Sdk.XunitException($"Canonical package script failed with exit code {ExitCode}.\n{OutputText}");
            }
            finally
            {
                Exception? cleanupException = null;
                if (started)
                {
                    try
                    {
                        var cleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
                        if (!cleanup.Completed)
                            cleanupException = new Xunit.Sdk.XunitException(
                                $"Canonical package script cleanup failed: {cleanup.ErrorMessage}");
                    }
                    catch (Exception exception)
                    {
                        cleanupException = exception;
                    }
                }
                // The canonical script owns and removes its exact probe root.
                // This fixture intentionally never scans/deletes the temp
                // directory by prefix: an unrelated same-prefix directory is
                // not our resource and must survive.
                ProbeDirectoriesCleaned = true;
                if (cleanupException is not null)
                    throw cleanupException;
            }
        }

        public Task DisposeAsync()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(OutputDirectory) && Directory.Exists(OutputDirectory))
                    Directory.Delete(OutputDirectory, recursive: true);
                return Task.CompletedTask;
            }
            catch (Exception exception)
            {
                return Task.FromException(exception);
            }
        }

    }

    /// <summary>
    /// Consumer and archive assertions share CanonicalPackageFixture.  Only
    /// the fixture performs the fourteen package builds; these facts inspect
    /// the resulting artifacts or run the two sample non-publication probes.
    /// </summary>
    public sealed class PackageAcceptanceTests : IClassFixture<CanonicalPackageFixture>
    {
        private static readonly string[] ExpectedPackageIds = ["Mosaica", "Mosaica.Avalonia"];
        private static readonly string[] ExpectedConsumerRoots = ["Mosaica.Avalonia"];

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

        [WindowsPowerShellFact]
        public void P8_5a_A5_ReleaseMarkerFollowsManifestProvenanceBranches()
        {
            var actualManifest = JsonNode.Parse(_fixture.ManifestText)!.AsObject();
            AssertMarkerMatchesManifest(_fixture.OutputText, actualManifest.ToJsonString());

            var dirtyAudit = actualManifest.DeepClone().AsObject();
            dirtyAudit["sourceState"] = new JsonObject
            {
                ["worktreeClean"] = false, ["changelogTrackedInHead"] = false, ["sourceTreeMatchesHead"] = false,
            };
            dirtyAudit["sourceLink"]!["status"] = "audit-only";
            dirtyAudit["releaseNotes"]!["status"] = "audit-only";
            var dirtyJson = dirtyAudit.ToJsonString();
            AssertMarkerMatchesManifest(Marker("audit-only", "audit-only"), dirtyJson);

            var dirtyPromoted = dirtyAudit.DeepClone().AsObject();
            dirtyPromoted["sourceLink"]!["status"] = "passed";
            dirtyPromoted["releaseNotes"]!["status"] = "passed";
            Assert.Throws<InvalidDataException>(() => AssertMarkerMatchesManifest(
                Marker("candidate", "passed"), dirtyPromoted.ToJsonString()));

            var cleanCandidate = actualManifest.DeepClone().AsObject();
            cleanCandidate["sourceState"] = new JsonObject
            {
                ["worktreeClean"] = true, ["changelogTrackedInHead"] = true, ["sourceTreeMatchesHead"] = true,
            };
            cleanCandidate["sourceLink"]!["status"] = "passed";
            cleanCandidate["releaseNotes"]!["status"] = "passed";
            var cleanJson = cleanCandidate.ToJsonString();
            AssertMarkerMatchesManifest(Marker("candidate", "passed"), cleanJson);

            var cleanAudit = cleanCandidate.DeepClone().AsObject();
            cleanAudit["sourceLink"]!["status"] = "audit-only";
            cleanAudit["releaseNotes"]!["status"] = "audit-only";
            Assert.Throws<InvalidDataException>(() => AssertMarkerMatchesManifest(
                Marker("audit-only", "audit-only"), cleanAudit.ToJsonString()));
        }

        private static string Marker(string candidateWord, string provenance) =>
            $"local release {candidateWord} verified: packages=2 symbols=2 consumerRoots=1 mosaicaClosure=2 provenance={provenance} decision=hold";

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
            var script = File.ReadAllText(Repo("eng/fixtures/s7b-consumer/PackageOnlyConsumer.csproj"));
            foreach (var packageId in ExpectedConsumerRoots)
                Assert.Contains($"PackageReference Include=\"{packageId}\"", script, StringComparison.Ordinal);
            Assert.DoesNotContain("ProjectReference", script, StringComparison.Ordinal);
            Assert.DoesNotContain("InternalsVisibleTo", script, StringComparison.Ordinal);
            Assert.DoesNotContain("PackageReference Include=\"Mosaica.Core\"", script, StringComparison.Ordinal);
            Assert.DoesNotContain("PackageReference Include=\"Mosaica.Rendering\"", script, StringComparison.Ordinal);
        }

        [Fact]
        public void P8_5a_A5_ConsumerUsesCanonicalPublicOnlyCompositionAndAllPackageRoots()
        {
            var script = File.ReadAllText(Repo("eng/pack-local-release-candidate.ps1"));
            const string marker = "$consumerCode = @'";
            var sourceStart = script.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(sourceStart >= 0, "Consumer source here-string is missing.");
            var sourceEnd = script.IndexOf("'@", sourceStart + marker.Length, StringComparison.Ordinal);
            Assert.True(sourceEnd > sourceStart, "Consumer source here-string is not closed.");
            var consumerSource = script[(sourceStart + marker.Length)..sourceEnd];
            PublicationBoundary.AssertPublicCompositionSource(consumerSource);
            Assert.Contains("Copy-MosaicaPackageConsumer", script, StringComparison.Ordinal);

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

            Assert.Throws<InvalidDataException>(() =>
                PublicationBoundary.AssertPublicCompositionSource(consumerSource + "\nnew MapModel("));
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
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
            Assert.False(Directory.Exists(temp));
        }

        [Fact]
        public void P8_5a_A4_PortablePdbAndTextMetadataBoundariesRejectLocalPathsAndSecrets()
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
                        () => PublicationBoundary.AssertPackageClean(archivePath, new HashSet<string>(StringComparer.Ordinal)));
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
        public void P8_5a_R2_DotNetAndGitInvocationSchemaIsClosed()
        {
            foreach (var (verb, count) in new[] { ("msbuild", 4), ("pack", 15), ("restore", 9), ("build", 4) })
            {
                var valid = Enumerable.Repeat("arg", count).ToArray();
                valid[0] = verb;
                PublicationBoundary.AssertDotNetArgumentSchema(valid, verb);
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertDotNetArgumentSchema(valid[..^1], verb));
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertDotNetArgumentSchema(valid.Concat(["unexpected"]).ToArray(), verb));
            }

            var scriptPath = Repo("eng/pack-local-release-candidate.ps1");
            var rawScript = File.ReadAllBytes(scriptPath);
            var script = PublicationBoundary.AssertLocalReleaseCandidateScript(rawScript);
            Assert.Contains("rev-parse --verify HEAD", script, StringComparison.Ordinal);
            Assert.Contains("safe.directory=", script, StringComparison.Ordinal);
            Assert.Contains("Invoke-DotNet @('msbuild', $projectPath, '-nologo', '-getItem:PackageReference')", script, StringComparison.Ordinal);
            var sharedPath = Repo("eng/s7b-pack.ps1");
            var sharedRaw = File.ReadAllBytes(sharedPath);
            Assert.Equal("1481e74d4dfef0c0d61472f814e091eb40eace928c7638936722d17a3b667c34",
                Convert.ToHexStringLower(SHA256.HashData(sharedRaw)));
            var shared = Encoding.UTF8.GetString(sharedRaw);
            Assert.Contains("'--configuration', 'Release', '--no-restore', '--output'", shared, StringComparison.Ordinal);
            Assert.Contains("'restore', $project, '-p:Configuration=Release'", shared, StringComparison.Ordinal);
            Assert.Contains("'--configfile', $configPath, '--packages', $globalPackages, '--no-cache', '-p:NuGetAudit=false', '--nologo'", script, StringComparison.Ordinal);
            Assert.Contains("Invoke-DotNet @('build', $consumerProject, '--no-restore', '--nologo')", script, StringComparison.Ordinal);
            // The positive acceptance above deliberately enters through the
            // raw-byte gate; synthetic source/AST mutations below use the
            // direct policy seam.
            void AssertIdentityRejects(byte[] candidate, string reason)
            {
                var exception = Assert.Throws<InvalidDataException>(
                    () => PublicationBoundary.AssertLocalReleaseCandidateScript(candidate));
                Assert.True(
                    exception.Message.StartsWith($"canonical-source-identity:{reason}", StringComparison.Ordinal),
                    $"Expected canonical-source-identity:{reason}, got: {exception.Message}");
            }

            var utf8Bom = new byte[rawScript.Length + 3];
            utf8Bom[0] = 0xEF;
            utf8Bom[1] = 0xBB;
            utf8Bom[2] = 0xBF;
            Buffer.BlockCopy(rawScript, 0, utf8Bom, 3, rawScript.Length);
            AssertIdentityRejects(utf8Bom, "bom");

            var utf16LeEncoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            var utf16BeEncoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            AssertIdentityRejects(
                utf16LeEncoding.GetPreamble().Concat(utf16LeEncoding.GetBytes(script)).ToArray(), "bom");
            AssertIdentityRejects(
                utf16BeEncoding.GetPreamble().Concat(utf16BeEncoding.GetBytes(script)).ToArray(), "bom");

            var invalidUtf8 = rawScript.ToArray();
            invalidUtf8[0] = 0xFF;
            AssertIdentityRejects(invalidUtf8, "encoding");

            var crlf = rawScript.Select(static value => value == (byte)'\n' ? (byte)'\r' : value)
                .ToArray();
            AssertIdentityRejects(crlf, "cr");

            var shaMutation = rawScript.ToArray();
            shaMutation[^1] = (byte)' ';
            AssertIdentityRejects(shaMutation, "sha256");

            var aliasMutation = script.Replace("safe.directory=", "alias.readonly=", StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(aliasMutation));
            var flagMutation = script.Replace("-getItem:PackageReference", "-getItem:PackageReference,Compile", StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(flagMutation));

            // The canonical source identity closes data-flow holes that keep
            // command/member shapes unchanged.  These two origin mutations
            // retain the Copy-Item sites but redirect the feed roots to an
            // external/repository location, so the identity gate must reject
            // them before the structural defense-in-depth policy runs.
            var sourceIdentityMutations = new[]
            {
                (Name: "localFeed-origin", Mutated: script.Replace(
                    "$localFeed = Join-Path $probeRoot 'mosaica-local'",
                    "$localFeed = '\\\\server\\share'",
                    StringComparison.Ordinal)),
                (Name: "externalFeed-origin", Mutated: script.Replace(
                    "$externalFeed = Join-Path $probeRoot 'external-seed'",
                    "$externalFeed = $repositoryRoot",
                    StringComparison.Ordinal)),
            };
            foreach (var mutation in sourceIdentityMutations)
            {
                Assert.NotEqual(script, mutation.Mutated);
                var exception = Assert.Throws<InvalidDataException>(
                    () => PublicationBoundary.AssertLocalReleaseCandidateScript(
                        Encoding.UTF8.GetBytes(mutation.Mutated)));
                Assert.True(
                    exception.Message.Contains("canonical-source-identity:", StringComparison.Ordinal),
                    $"{mutation.Name} must fail at the canonical source identity gate: {exception.Message}");
            }

            // Every filesystem-facing PowerShell cmdlet is closed at the
            // call-site, not merely by command name.  These mutations cover
            // repository/user/UNC destinations, traversal flags, and a new
            // command so an allowlisted verb cannot become a publication or
            // cleanup escape hatch.
            var commandMutations = new[]
            {
                ("Copy-Item -LiteralPath $archive.FullName -Destination $localFeed",
                    "Copy-Item -LiteralPath $archive.FullName -Destination '\\\\server\\share'"),
                ("Copy-Item -LiteralPath $cached.Path -Destination $externalFeed",
                    "Copy-Item -LiteralPath $cached.Path -Destination $repositoryRoot"),
                ("Remove-Item -LiteralPath $probeRoot -Recurse -Force",
                    "Remove-Item -LiteralPath $repositoryRoot -Recurse -Force"),
                ("Remove-Item -LiteralPath $probeRoot -Recurse -Force",
                    "Remove-Item -LiteralPath $probeRoot -Recurse -Force -ErrorAction SilentlyContinue"),
                ("Get-Content -Raw $assetsPath",
                    "Get-Content -Raw $env:USERPROFILE"),
                ("Get-ChildItem -LiteralPath $output -File -Filter '*.nupkg'",
                    "Get-ChildItem -LiteralPath $repositoryRoot -Recurse"),
            };
            foreach (var (original, replacement) in commandMutations)
            {
                var mutated = script.Replace(original, replacement, StringComparison.Ordinal);
                Assert.NotEqual(script, mutated);
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(mutated));
            }

            var newItemMutation = script.Replace(
                "    Write-Output \"local release $candidateWord verified: packages=2 symbols=2 consumerRoots=1 mosaicaClosure=2 provenance=$provenanceStatus decision=hold\"",
                "    New-Item -ItemType Directory -Path $repositoryRoot | Out-Null\n    Write-Output \"local release $candidateWord verified: packages=2 symbols=2 consumerRoots=1 mosaicaClosure=2 provenance=$provenanceStatus decision=hold\"",
                StringComparison.Ordinal);
            Assert.NotEqual(script, newItemMutation);
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(newItemMutation));

            // Member/type syntax is a separate attack surface from command
            // names.  These mutations must be rejected by the positive AST
            // member allowlist even though they do not introduce a new
            // CommandAst or trip the legacy publication regex.
            const string canonicalMarker = "    Write-Output \"local release $candidateWord verified: packages=2 symbols=2 consumerRoots=1 mosaicaClosure=2 provenance=$provenanceStatus decision=hold\"";
            var memberMutations = new[]
            {
                script.Replace(
                    canonicalMarker,
                    "    [IO.File]::Copy($archive.FullName, '\\\\server\\share\\package.nupkg')\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    canonicalMarker,
                    "    [Diagnostics.Process]::Start('cmd.exe', '/c echo unsafe')\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    canonicalMarker,
                    "    [IO.File]::WriteAllText($repositoryRoot, 'unsafe', [Text.UTF8Encoding]::new($false))\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    "[IO.File]::WriteAllText($configPath, $nugetConfig, [Text.UTF8Encoding]::new($false))",
                    "[IO.File]::WriteAllText('\\\\server\\share\\leak.csproj', $nugetConfig, [Text.UTF8Encoding]::new($false))",
                    StringComparison.Ordinal),
                script.Replace(
                    "[IO.Directory]::CreateDirectory($output)",
                    "[IO.Directory]::CreateDirectory($repositoryRoot)",
                    StringComparison.Ordinal),
                script.Replace(
                    "[IO.Path]::Combine($repositoryRoot, 'artifacts')",
                    "[IO.Path]::Combine($userProfile, 'artifacts')",
                    StringComparison.Ordinal),
                script.Replace(
                    "[IO.Compression.ZipFile]::OpenRead($archivePath)",
                    "[IO.Compression.ZipFile]::OpenRead($repositoryRoot)",
                    StringComparison.Ordinal),
                script.Replace(
                    "$stream.CopyTo($memory)",
                    "$archive.CopyTo($memory)",
                    StringComparison.Ordinal),
            };
            foreach (var mutated in memberMutations)
            {
                Assert.NotEqual(script, mutated);
                Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(mutated));
            }

            // Function-call shape is checked independently from command name
            // and aggregate counts.  A same-count argument replacement must
            // report the function-invocation category.
            var functionMutation = script.Replace(
                "Find-ExternalArchive $dependency.Id $dependency.Version $cacheRoot",
                "Find-ExternalArchive $dependency.Id $dependency.Version $repositoryRoot",
                StringComparison.Ordinal);
            Assert.NotEqual(script, functionMutation);
            var functionException = Assert.Throws<InvalidDataException>(
                () => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(functionMutation));
            Assert.Contains("function-invocation-shape-", functionException.Message, StringComparison.Ordinal);

            // Redirections are a separate structural surface.  Only the two
            // canonical 2>&1 merges are allowed; UNC/repository/user file
            // destinations and same-command redirection replacements fail
            // with a redirection-specific category.
            var redirectionMutations = new[]
            {
                script.Replace(
                    canonicalMarker,
                    "    Write-Output 'unsafe' > '\\\\server\\share\\leak.txt'\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    canonicalMarker,
                    "    Write-Output 'unsafe' > $repositoryRoot\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    canonicalMarker,
                    "    Write-Output 'unsafe' > $userProfile\n" + canonicalMarker,
                    StringComparison.Ordinal),
                script.Replace(
                    "& dotnet @arguments 2>&1",
                    "& dotnet @arguments 2> '\\\\server\\share\\leak.txt'",
                    StringComparison.Ordinal),
            };
            foreach (var mutated in redirectionMutations)
            {
                Assert.NotEqual(script, mutated);
                var exception = Assert.Throws<InvalidDataException>(
                    () => PublicationBoundary.AssertLocalReleaseCandidateScriptPolicy(mutated));
                Assert.Contains("redirection-shape-", exception.Message, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void P8_5a_A3_ExternalDependencyMapRejectsExtraMissingVersionDriftAndPrivateBuildRefs()
        {
            var packageIds = new[] { "Mosaica.Core", "Mosaica.Style" };
            PublicationBoundary.AssertExactManifestIds(packageIds, packageIds.ToArray());
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExactManifestIds(
                packageIds, new[] { "Mosaica.Core" }));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExactManifestIds(
                packageIds, new[] { "Mosaica.Core", "Mosaica.Style", "Mosaica.Extra" }));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExactManifestIds(
                packageIds, new[] { "Mosaica.Core", "Mosaica.StylE" }));

            var expected = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Google.Protobuf"] = "3.35.1",
            };
            var privateBuild = new HashSet<string>(StringComparer.Ordinal) { "Grpc.Tools" };
            PublicationBoundary.AssertExternalDependencyMap(expected, expected, privateBuild);

            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExternalDependencyMap(
                expected,
                new Dictionary<string, string>(expected, StringComparer.Ordinal) { ["Unexpected.Package"] = "1.0.0" },
                privateBuild));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExternalDependencyMap(
                expected,
                new Dictionary<string, string>(StringComparer.Ordinal),
                privateBuild));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExternalDependencyMap(
                expected,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Google.Protobuf"] = "3.35.2" },
                privateBuild));
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertExternalDependencyMap(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Grpc.Tools"] = "2.83.0" },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Grpc.Tools"] = "2.83.0" },
                privateBuild));
        }

        [Fact]
        public void P8_5a_A5_ConsumerRestoreUsesOnlyMappedOfflineSources()
        {
            var script = File.ReadAllText(Repo("eng/pack-local-release-candidate.ps1"));
            foreach (var token in new[]
            {
                "<clear />", "mosaica-local", "external-seed", "packageSourceMapping",
                "<package pattern=\"Mosaica.*\" />", "<package pattern=\"*\" />",
                "--configfile", "--packages", "--no-cache", "NuGet.Config",
                "Write-MosaicaAssemblyHashes", "project.assets.json",
            })
                Assert.Contains(token, script, StringComparison.Ordinal);
            Assert.DoesNotContain("nuget.org", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("if ($projectXml -match '(?i)<\\s*(ProjectReference|InternalsVisibleTo)\\b')", script, StringComparison.Ordinal);
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerArchivesHaveExactIdsVersionsAndNoSampleContent()
        {
            var root = RepoDirectory();
            var sampleDigests = GitLines(root, "ls-files", "samples/Mosaica.Demo.Avalonia")
                .Select(path => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
                .Where(File.Exists)
                .Select(path => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))))
                .ToHashSet(StringComparer.Ordinal);
            var observed = _fixture.PackageArchives
                .Select(path => Path.GetFileNameWithoutExtension(path).Replace(".0.1.0-preview.1", string.Empty, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(ExpectedPackageIds.Order(StringComparer.Ordinal), observed);
            foreach (var archive in _fixture.PackageArchives)
            {
                var packageId = Path.GetFileNameWithoutExtension(archive).Replace(".0.1.0-preview.1", string.Empty, StringComparison.Ordinal);
                PublicationBoundary.AssertPackageClean(archive, sampleDigests, packageId);
            }
        }

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerArchivesCarryReadmeLicenseAssemblyAndSymbols()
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
                    foreach (var name in new[] { "LICENSE", "THIRD-PARTY-NOTICES.md" })
                    {
                        var entry = Assert.Single(package.Entries, e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        Assert.Equal(name, entry.FullName);
                        using var stream = entry.Open();
                        using var contents = new MemoryStream();
                        stream.CopyTo(contents);
                        Assert.Equal(File.ReadAllBytes(Repo(name)), contents.ToArray());
                    }
                    var dlls = package.Entries.Where(entry => entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(packageId == "Mosaica" ? 13 : 1, dlls.Count());
                }
                using (var symbolPackage = ZipFile.OpenRead(symbols))
                {
                    Assert.Contains(symbolPackage.Entries, entry => entry.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
                    PublicationBoundary.AssertSymbolArchiveClean(symbols);
                }
                Assert.Equal(64, (GetFileHash(archive)).Length);
                Assert.Equal(64, (GetFileHash(symbols)).Length);
            }
        }

        [WindowsPowerShellFact]
        public void PackageAssembliesExposeOnlyTheApprovedShippingFriends()
        {
            // Approved S7a distribution graph, independent of the pack implementation.
            (string Assembly, string Friends)[] expected =
            [
                ("Control", "Control.Http Control.PmTiles Hosting.Skia UI.Avalonia"),
                ("Control.Http", "Hosting.Skia"),
                ("Control.PmTiles", "Hosting.Skia"),
                ("Core", "Control Control.Http Core.Http Hosting.Skia PmTiles Rendering Rendering.Skia Style Style.Http UI.Avalonia"),
                ("Core.Http", "Control.Http Hosting.Skia"),
                ("Hosting.Skia", "UI.Avalonia"),
                ("PmTiles", "Control.PmTiles Hosting.Skia PmTiles.Http PmTiles.Io"),
                ("PmTiles.Http", "Hosting.Skia"),
                ("PmTiles.Io", "Hosting.Skia"),
                ("Rendering", "Control Hosting.Skia Rendering.Skia UI.Avalonia"),
                ("Rendering.Skia", "Hosting.Skia UI.Avalonia"),
                ("Style", "Control Control.Http Control.PmTiles Hosting.Skia Rendering Rendering.Skia Style.Http UI.Avalonia"),
                ("Style.Http", "Control.Http Hosting.Skia"),
                ("UI.Avalonia", ""),
            ];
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
                Assert.DoesNotContain(archive.Entries, e => e.FullName.EndsWith(".runtimeconfig.json", StringComparison.Ordinal));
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
                var developmentFriends = Assembly.Load(name).GetCustomAttributes<InternalsVisibleToAttribute>()
                    .Select(attribute => attribute.AssemblyName);
                Assert.Equal(assembly is "Core" or "Control" or "Rendering" or "Style" or "UI.Avalonia",
                    developmentFriends.Contains("Mosaica.UI.Avalonia.RuntimeHarness", StringComparer.Ordinal));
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

        [WindowsPowerShellFact]
        public void P8_5a_A5_ConsumerOutputIsOutsideRepositoryAndArchiveSetIsBounded()
        {
            Assert.False(PublicationBoundary.IsWithin(RepoDirectory(), _fixture.OutputDirectory));
            Assert.Equal(2, _fixture.PackageArchives.Count);
            Assert.Equal(2, _fixture.SymbolArchives.Count);
            Assert.All(_fixture.PackageArchives.Concat(_fixture.SymbolArchives), archive =>
            {
                Assert.False(PublicationBoundary.IsWithin(RepoDirectory(), archive));
                Assert.Equal(64, GetFileHash(archive).Length);
            });
        }

        [WindowsPowerShellFact]
        public async Task P8B_A6_AllPackableProjectsProduceSampleFreePackagesAndSampleProducesNothing()
        {
            var root = RepoDirectory();
            var temp = Path.Combine(Path.GetTempPath(), "mosaica-p8-0b-sample-only-" + Guid.NewGuid().ToString("N"));
            Assert.False(PublicationBoundary.IsWithin(root, temp));
            Directory.CreateDirectory(temp);
            var samplePack = Path.Combine(temp, "sample-pack");
            var samplePublish = Path.Combine(temp, "sample-publish");
            Directory.CreateDirectory(samplePack);
            Directory.CreateDirectory(samplePublish);
            try
            {
                var sampleResults = new[]
                {
                    await CommandRunner.RunDotNetAsync(root, 120_000,
                        "pack", "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", "--no-restore", "--output", samplePack),
                    await CommandRunner.RunDotNetAsync(root, 120_000,
                        "publish", "samples/Mosaica.Demo.Avalonia/Mosaica.Demo.Avalonia.csproj", "--no-restore", "--output", samplePublish),
                };
                PublicationBoundary.AssertCommandResults(sampleResults, 2);
                Assert.Empty(Directory.EnumerateFileSystemEntries(samplePack));
                Assert.Empty(Directory.EnumerateFileSystemEntries(samplePublish));

                var sampleDigests = GitLines(root, "ls-files", "samples/Mosaica.Demo.Avalonia")
                    .Select(path => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
                    .Where(File.Exists)
                    .Select(path => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))))
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var archive in _fixture.PackageArchives)
                {
                    var packageId = Path.GetFileNameWithoutExtension(archive).Replace(".0.1.0-preview.1", string.Empty, StringComparison.Ordinal);
                    PublicationBoundary.AssertPackageClean(archive, sampleDigests, packageId);
                }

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

        private static string GetFileHash(string path) =>
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }

    [WindowsPowerShellFact]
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
            var localScriptPath = Repo("eng/pack-local-release-candidate.ps1");
        var localScriptBytes = File.ReadAllBytes(localScriptPath);
        var localScript = PublicationBoundary.AssertLocalReleaseCandidateScript(localScriptBytes);
        // The canonical release script is intentionally untracked in this
        // worktree; exercise the positive boundary through the text-surface
        // entry point as well as the direct R2 policy call.
        PublicationBoundary.AssertTextAllowed("eng/pack-local-release-candidate.ps1", localScriptBytes);
        var forbiddenMutations = new[]
        {
            "dotnet nuget push package.nupkg",
            "Invoke-WebRequest https://example.invalid/upload",
            "Invoke-RestMethod https://example.invalid/upload",
            "curl https://example.invalid/upload",
            "wget https://example.invalid/upload",
            "new System.Net.Http.HttpClient()",
            "new System.Net.WebClient()",
            "https://example.invalid/upload",
            "gh release create v0.1.0",
            "git commit -m mutation",
            "$env:NUGET_API_KEY",
            "Start-Process dotnet",
            "Invoke-Expression $command",
            ". .\\other-publish.ps1",
            "& $dynamicCommand",
            "& .\\other-publish.ps1",
            "pwsh -NoProfile -Command Get-Date",
            "powershell -NoProfile -Command Get-Date",
            "cmd /c whoami",
            "Set-Alias publish dotnet",
            "function evil { dotnet nuget push package.nupkg }",
            "evil",
            ".\\other-publish.exe",
        };
        foreach (var mutation in forbiddenMutations)
        {
            var mutated = localScript.TrimEnd() + "\n" + mutation + "\n";
            Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
                "eng/pack-local-release-candidate.ps1", mutated));
        }
        Assert.Throws<InvalidDataException>(() => PublicationBoundary.AssertTextAllowed(
            "eng/pack-local-release-candidate.ps1",
            localScript.TrimEnd() + "\n-OutputDirectory $env:OUTPUT_DIRECTORY\n"));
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
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var treeObserver = ProcessTreeSupervisor.ObserveDescendantsUntilExitAsync(process);
            using var timeout = new CancellationTokenSource(timeoutMilliseconds);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                var timeoutCleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
                var output = (await CollectProcessOutputAsync(stdout, stderr, TimeSpan.FromSeconds(5))).Output;
                if (!timeoutCleanup.Completed)
                    output += $"\nprocess-tree cleanup failed: {timeoutCleanup.ErrorMessage}";
                return new CommandResult(true, -1, true, project, arguments.ToArray(), outputDirectory, output);
            }
            var outputState = await CollectProcessOutputAsync(stdout, stderr, ProcessTreeCleanupWatchdog);
            var commandCleanup = await ProcessTreeSupervisor.StopAndAwaitAsync(process, ProcessTreeCleanupWatchdog, treeObserver);
            if (!commandCleanup.Completed)
            {
                var output = (await CollectProcessOutputAsync(stdout, stderr, TimeSpan.FromSeconds(5))).Output;
                output += $"\nprocess-tree cleanup failed: {commandCleanup.ErrorMessage}";
                return new CommandResult(true, process.ExitCode, !outputState.Completed, project, arguments.ToArray(), outputDirectory, output);
            }
            if (!outputState.Completed || process.ExitCode != 0)
            {
                var output = (await CollectProcessOutputAsync(stdout, stderr, TimeSpan.FromSeconds(5))).Output;
                if (!outputState.Completed)
                    output = $"{output}\nprocess output did not close within {ProcessTreeCleanupWatchdog}.";
                return new CommandResult(true, process.ExitCode, !outputState.Completed, project, arguments.ToArray(), outputDirectory, output);
            }
            return new CommandResult(true, process.ExitCode, false, project, arguments.ToArray(), outputDirectory, outputState.Output);
        }
    }

    private static class ProcessTreeSupervisor
    {
        private const uint SnapshotProcess = 0x00000002;
        private const uint JobObjectExtendedLimitInfoClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const uint ProcessAllAccess = 0x001F0FFF;
        private static readonly IntPtr InvalidHandle = new(-1);
        private sealed record ProcessIdentity(int Id, DateTime StartTimeUtc);
        private sealed record JobHandle(IntPtr Handle, DateTime RootStartTimeUtc);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, JobHandle> ProcessJobs = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, ProcessIdentity> RootIdentities = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentDictionary<int, DateTime>> ObservedIdentities = new();

        internal sealed record CleanupResult(
            bool Completed,
            int ObservedDescendantCount,
            IReadOnlyList<int> RemainingProcessIds,
            string ErrorMessage);

        internal static Task<HashSet<int>> ObserveDescendantsUntilExitAsync(Process process)
        {
            if (!TryCaptureRootIdentity(process, out var root))
                return Task.FromResult(new HashSet<int>());
            RememberRootIdentity(root);
            TryAssignKillOnCloseJob(process, root.StartTimeUtc);
            return ObserveCoreAsync(process, root);
        }

        private static async Task<HashSet<int>> ObserveCoreAsync(Process process, ProcessIdentity root) =>
            await Task.Run(async () =>
            {
                var observed = new HashSet<int>();
                while (true)
                {
                    try
                    {
                        if (!ProcessIdentityMatches(process, root.StartTimeUtc)) break;
                        CaptureDescendantIdentities(process.Id, root.StartTimeUtc, observed);
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(250));
                }
                try
                {
                    if (ProcessIdentityMatches(process, root.StartTimeUtc))
                        CaptureDescendantIdentities(process.Id, root.StartTimeUtc, observed);
                }
                catch (InvalidOperationException) { }
                return observed;
            });

        internal static async Task<CleanupResult> StopAndAwaitAsync(
            Process process,
            TimeSpan timeout,
            Task<HashSet<int>>? observedTask = null)
        {
            var root = GetOrCaptureRootIdentity(process);
            if (root is null)
            {
                // A repeated cleanup after the first terminal call has
                // retired its identity maps.  An already-exited process is a
                // safe idempotent no-op; an unobservable live process still
                // fails closed without attempting any native operation.
                try
                {
                    if (process.HasExited)
                        return new CleanupResult(true, 0, Array.Empty<int>(), string.Empty);
                }
                catch (InvalidOperationException) { }
                return new CleanupResult(false, 0, new[] { process.Id }, "Root process identity could not be established; no cleanup operation was attempted.");
            }
            try
            {
                var tracked = new HashSet<int>();
                if (ProcessIdentityMatches(process, root.StartTimeUtc))
                    CaptureDescendantIdentities(root.Id, root.StartTimeUtc, tracked);
                if (ObservedIdentities.TryGetValue(root.Id, out var remembered))
                    tracked.UnionWith(remembered.Keys);
                TryAssignKillOnCloseJob(process, root.StartTimeUtc);
                var processIds = new HashSet<int>(tracked) { process.Id };
                var identities = BuildIdentityMap(process.Id, root, tracked);
                Exception? killException = null;
                try
                {
                    if (!process.HasExited
                        && ProcessIdentityMatches(process, root.StartTimeUtc))
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    killException = exception;
                }

            // Kill(true) is asynchronous with respect to the descendants.  The
            // known IDs are awaited explicitly; if the root already exited,
            // terminate only those captured descendants, never unrelated
            // processes with the same executable name.
            foreach (var processId in tracked)
            {
                if (!identities.TryGetValue(processId, out var expectedStart) || !IsAlive(processId, expectedStart)) continue;
                try
                {
                    using var child = Process.GetProcessById(processId);
                    if (!ProcessIdentityMatches(child, expectedStart)) continue;
                    child.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    killException ??= exception;
                }
            }

            // Closing the job is deliberately deferred until all explicit
            // identity-checked cleanup has been requested.  Windows then
            // terminates any child created after the last process snapshot,
            // without touching an unrelated same-name/same-prefix process.
            ReleaseKillOnCloseJob(process.Id, root.StartTimeUtc);

            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var remaining = processIds.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order().ToArray();
                if (remaining.Length == 0)
                    return await FinishObservedAsync(
                        process,
                        timeout,
                        tracked,
                        new CleanupResult(true, tracked.Count, remaining, killException?.ToString() ?? string.Empty),
                        observedTask);
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }

                return await FinishObservedAsync(
                    process,
                    timeout,
                    tracked,
                    new CleanupResult(
                    false,
                    tracked.Count,
                    processIds.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order().ToArray(),
                    killException is null
                        ? $"Process IDs still alive after {timeout}: {string.Join(", ", processIds.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order())}"
                        : $"{killException}; process IDs still alive after {timeout}: {string.Join(", ", processIds.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order())}"),
                    observedTask);
            }
            finally
            {
                // A terminal cleanup attempt retires only the identity it
                // captured.  If the PID was reused, the newer record remains
                // owned by its new supervisor and is never removed here.
                RetireRootState(root.Id, root.StartTimeUtc);
            }
        }

        private static async Task<CleanupResult> FinishObservedAsync(
            Process process,
            TimeSpan timeout,
            HashSet<int> tracked,
            CleanupResult result,
            Task<HashSet<int>>? observedTask)
        {
            if (observedTask is null) return result;
            HashSet<int> observed;
            try { observed = await observedTask; }
            catch (Exception exception)
            {
                return result with { Completed = false, ErrorMessage = $"{result.ErrorMessage}\nObserver failed: {exception}" };
            }
            var safeObserved = observed;
            if (ObservedIdentities.TryGetValue(process.Id, out var remembered))
                safeObserved = observed.Where(remembered.ContainsKey).ToHashSet();
            if (safeObserved.Count == tracked.Count && safeObserved.IsSubsetOf(tracked)) return result;
            var merged = new HashSet<int>(tracked);
            merged.UnionWith(safeObserved);
            return await StopAndAwaitCoreAsync(process, timeout, merged, result);
        }

        private static async Task<CleanupResult> StopAndAwaitCoreAsync(
            Process process,
            TimeSpan timeout,
            HashSet<int> tracked,
            CleanupResult prior)
        {
            var root = RootIdentities.TryGetValue(process.Id, out var rememberedRoot)
                && ProcessIdentitySnapshotMatches(process, rememberedRoot)
                ? rememberedRoot
                : GetOrCaptureRootIdentity(process);
            if (root is null)
                return prior with { Completed = false, ErrorMessage = $"{prior.ErrorMessage}\nRoot process identity could not be established; no cleanup operation was attempted." };
            var identities = BuildIdentityMap(process.Id, root, tracked);
            Exception? killException = null;
            try
            {
                if (!process.HasExited
                    && ProcessIdentityMatches(process, root.StartTimeUtc))
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                killException = exception;
            }
            foreach (var processId in tracked.Where(processId => processId != process.Id))
            {
                if (!identities.TryGetValue(processId, out var expectedStart) || !IsAlive(processId, expectedStart)) continue;
                try
                {
                    using var child = Process.GetProcessById(processId);
                    if (!ProcessIdentityMatches(child, expectedStart)) continue;
                    child.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    killException ??= exception;
                }
            }
            ReleaseKillOnCloseJob(process.Id, root.StartTimeUtc);
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var remaining = tracked.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order().ToArray();
                if (remaining.Length == 0)
                    return new CleanupResult(true, tracked.Count, remaining, killException?.ToString() ?? prior.ErrorMessage);
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
            var alive = tracked.Where(id => identities.TryGetValue(id, out var expected) && IsAlive(id, expected)).Order().ToArray();
            return new CleanupResult(
                false,
                tracked.Count,
                alive,
                killException is null
                    ? $"Process IDs still alive after {timeout}: {string.Join(", ", alive)}"
                    : $"{killException}; process IDs still alive after {timeout}: {string.Join(", ", alive)}");
        }

        private static bool TryCaptureRootIdentity(Process process, out ProcessIdentity identity)
        {
            identity = null!;
            try
            {
                if (process.Id <= 0 || process.HasExited) return false;
                var start = process.StartTime.ToUniversalTime();
                if (!ProcessIdentityMatches(process, start)) return false;
                identity = new ProcessIdentity(process.Id, start);
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or System.NotSupportedException)
            {
                return false;
            }
        }

        private static ProcessIdentity? GetOrCaptureRootIdentity(Process process)
        {
            if (RootIdentities.TryGetValue(process.Id, out var remembered))
            {
                if (ProcessIdentitySnapshotMatches(process, remembered)) return remembered;
                // The PID may have been reused.  Retire only the stale
                // (pid,start-time) record, then capture the replacement below;
                // the old identity never reaches OpenProcess/Kill/Assign.
                RetireRootState(process.Id, remembered.StartTimeUtc);
            }
            if (!TryCaptureRootIdentity(process, out var captured)) return null;
            RememberRootIdentity(captured);
            return captured;
        }

        private static void RememberRootIdentity(ProcessIdentity identity)
        {
            if (RootIdentities.TryGetValue(identity.Id, out var previous)
                && previous.StartTimeUtc != identity.StartTimeUtc)
                RetireRootState(identity.Id, previous.StartTimeUtc);
            RootIdentities[identity.Id] = identity;
            ObservedIdentities.GetOrAdd(identity.Id, static _ => new());
        }

        private static void RetireRootState(int rootProcessId, DateTime expectedRootStartUtc)
        {
            if (RootIdentities.TryGetValue(rootProcessId, out var root)
                && root.StartTimeUtc == expectedRootStartUtc)
            {
                ((System.Collections.Generic.ICollection<KeyValuePair<int, ProcessIdentity>>)RootIdentities)
                    .Remove(new KeyValuePair<int, ProcessIdentity>(rootProcessId, root));
                if (ObservedIdentities.TryGetValue(rootProcessId, out var observed))
                    ((System.Collections.Generic.ICollection<KeyValuePair<int, System.Collections.Concurrent.ConcurrentDictionary<int, DateTime>>>)ObservedIdentities)
                        .Remove(new KeyValuePair<int, System.Collections.Concurrent.ConcurrentDictionary<int, DateTime>>(rootProcessId, observed));
            }

            if (ProcessJobs.TryGetValue(rootProcessId, out var job)
                && job.RootStartTimeUtc == expectedRootStartUtc
                && ((System.Collections.Generic.ICollection<KeyValuePair<int, JobHandle>>)ProcessJobs)
                    .Remove(new KeyValuePair<int, JobHandle>(rootProcessId, job))
                && job.Handle != IntPtr.Zero)
                CloseHandle(job.Handle);
        }

        internal static int ActiveIdentityStateCountForTesting =>
            RootIdentities.Count + ObservedIdentities.Count + ProcessJobs.Count;

        internal static void SeedIdentityForTesting(int rootProcessId, DateTime rootStartUtc)
        {
            RememberRootIdentity(new ProcessIdentity(rootProcessId, rootStartUtc));
        }

        internal static void SeedObservedIdentityForTesting(
            int rootProcessId,
            DateTime rootStartUtc,
            int processId,
            DateTime processStartUtc)
        {
            if (!RootIdentities.TryGetValue(rootProcessId, out var root)
                || root.StartTimeUtc != rootStartUtc) return;
            var observed = ObservedIdentities.GetOrAdd(rootProcessId, static _ => new());
            observed[processId] = processStartUtc;
        }

        internal static bool TryGetObservedIdentityForTesting(
            int rootProcessId,
            int processId,
            out DateTime processStartUtc)
        {
            processStartUtc = default;
            return ObservedIdentities.TryGetValue(rootProcessId, out var observed)
                && observed.TryGetValue(processId, out processStartUtc);
        }

        internal static bool HasIdentityForTesting(int rootProcessId) =>
            RootIdentities.ContainsKey(rootProcessId)
            || ObservedIdentities.ContainsKey(rootProcessId)
            || ProcessJobs.ContainsKey(rootProcessId);

        internal static void RetireIdentityForTesting(int rootProcessId, DateTime rootStartUtc) =>
            RetireRootState(rootProcessId, rootStartUtc);

        private static bool ProcessIdentitySnapshotMatches(Process process, ProcessIdentity expected)
        {
            try
            {
                return process.Id == expected.Id
                    && process.StartTime.ToUniversalTime() == expected.StartTimeUtc;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or System.NotSupportedException)
            {
                return false;
            }
        }

        private static void CaptureDescendantIdentities(int rootProcessId, DateTime expectedRootStartUtc, HashSet<int> observed)
        {
            if (!RootIdentities.TryGetValue(rootProcessId, out var root)
                || root.StartTimeUtc != expectedRootStartUtc
                || !IsAlive(rootProcessId, expectedRootStartUtc)) return;
            var identities = ObservedIdentities.GetOrAdd(rootProcessId, static _ => new());
            foreach (var processId in CaptureDescendantIds(rootProcessId))
            {
                var start = TryGetStartTimeUtc(processId);
                if (!start.HasValue) continue;
                if (identities.TryGetValue(processId, out var previous)
                    && previous != start.Value)
                    identities.TryRemove(processId, out _);
                identities[processId] = start.Value;
                observed.Add(processId);
            }
        }

        private static Dictionary<int, DateTime> BuildIdentityMap(int rootProcessId, ProcessIdentity? root, IEnumerable<int> processIds)
        {
            var map = new Dictionary<int, DateTime>();
            if (root is null) return map;
            map[rootProcessId] = root.StartTimeUtc;
            if (ObservedIdentities.TryGetValue(rootProcessId, out var remembered))
            {
                foreach (var processId in processIds)
                    if (remembered.TryGetValue(processId, out var start)) map[processId] = start;
            }
            return map;
        }

        private static bool IsAlive(int processId, DateTime expectedStartUtc)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return ProcessIdentityMatches(process, expectedStartUtc);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        internal static bool ProcessIdentityMatches(Process process, DateTime expectedStartUtc)
        {
            try
            {
                return process.Id > 0
                    && !process.HasExited
                    && process.StartTime.ToUniversalTime() == expectedStartUtc;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or System.NotSupportedException)
            {
                return false;
            }
        }

        internal static bool IdentityMatches(int expectedPid, DateTime expectedStartUtc, int candidatePid, DateTime candidateStartUtc, bool exited)
        {
            return !exited && expectedPid == candidatePid && expectedStartUtc == candidateStartUtc;
        }

        private static void TryAssignKillOnCloseJob(Process process, DateTime expectedStartUtc)
        {
            if (!OperatingSystem.IsWindows() || ProcessJobs.ContainsKey(process.Id)
                || !ProcessIdentityMatches(process, expectedStartUtc)) return;
            try
            {
                if (ProcessJobs.ContainsKey(process.Id)) return;
                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;
                var info = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose,
                    },
                };
                var size = System.Runtime.InteropServices.Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                var memory = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                try
                {
                    System.Runtime.InteropServices.Marshal.StructureToPtr(info, memory, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInfoClass, memory, (uint)size))
                    {
                        CloseHandle(job);
                        return;
                    }
                }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(memory); }

                // Revalidate immediately before every native operation.  A PID
                // reused after the root exited can never reach OpenProcess or
                // AssignProcessToJobObject.
                if (!ProcessIdentityMatches(process, expectedStartUtc))
                {
                    CloseHandle(job);
                    return;
                }
                var processHandle = OpenProcess(ProcessAllAccess, false, (uint)process.Id);
                if (processHandle == IntPtr.Zero)
                {
                    CloseHandle(job);
                    return;
                }
                if (!ProcessIdentityMatches(process, expectedStartUtc))
                {
                    CloseHandle(processHandle);
                    CloseHandle(job);
                    return;
                }
                if (!AssignProcessToJobObject(job, processHandle))
                {
                    CloseHandle(processHandle);
                    CloseHandle(job);
                    return;
                }
                CloseHandle(processHandle);
                if (!ProcessJobs.TryAdd(process.Id, new JobHandle(job, expectedStartUtc))) CloseHandle(job);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                // The Toolhelp + start-time guarded fallback below remains
                // available on hosts where a process is already in a job.
            }
        }

        private static void ReleaseKillOnCloseJob(int processId, DateTime expectedStartUtc)
        {
            if (!ProcessJobs.TryGetValue(processId, out var record)
                || record.RootStartTimeUtc != expectedStartUtc) return;
            if (((System.Collections.Generic.ICollection<KeyValuePair<int, JobHandle>>)ProcessJobs)
                .Remove(new KeyValuePair<int, JobHandle>(processId, record))
                && record.Handle != IntPtr.Zero)
                CloseHandle(record.Handle);
        }

        private static DateTime? TryGetStartTimeUtc(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return process.StartTime.ToUniversalTime();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private static HashSet<int> CaptureDescendantIds(int rootProcessId)
        {
            var result = new HashSet<int>();
            if (!OperatingSystem.IsWindows()) return result;

            IntPtr snapshot = IntPtr.Zero;
            try
            {
                snapshot = CreateToolhelp32Snapshot(SnapshotProcess, 0);
                if (snapshot == InvalidHandle) return result;

                var parents = new Dictionary<int, int>();
                var entry = new NativeProcessEntry32
                {
                    Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeProcessEntry32>(),
                };
                if (!Process32First(snapshot, ref entry)) return result;
                do
                {
                    parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                }
                while (Process32Next(snapshot, ref entry));

                var children = parents
                    .GroupBy(static pair => pair.Value)
                    .ToDictionary(static group => group.Key, static group => group.Select(static pair => pair.Key).ToArray());
                var pending = new Queue<int>();
                pending.Enqueue(rootProcessId);
                while (pending.Count > 0)
                {
                    var parent = pending.Dequeue();
                    if (!children.TryGetValue(parent, out var descendants)) continue;
                    foreach (var descendant in descendants)
                    {
                        if (!result.Add(descendant)) continue;
                        pending.Enqueue(descendant);
                    }
                }
                return result;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
            {
                return result;
            }
            finally
            {
                if (snapshot != IntPtr.Zero && snapshot != InvalidHandle) CloseHandle(snapshot);
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct NativeProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int BasePriority;
            public uint Flags;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool Process32First(IntPtr snapshot, ref NativeProcessEntry32 entry);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool Process32Next(IntPtr snapshot, ref NativeProcessEntry32 entry);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr job,
            uint informationClass,
            IntPtr information,
            uint informationLength);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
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
        private const string CanonicalLocalReleaseCandidateScriptSha256 =
            "c7302d9cdba4013c1c9c16ea077a4eec43ba7177f1caa8216e1ca9a92489f235";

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
                "mobile", "Blazor", "Unity", "Kitty", "3D extrusion", "package release",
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
                "mobile、Blazor、Unity、Kitty 対応済みとも宣言しません",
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
            if (path.Equals("eng/pack-local-release-candidate.ps1", StringComparison.Ordinal))
            {
                // A string is used only by synthetic mutation fixtures; a
                // real file must enter through the byte[] overload below.
                AssertLocalReleaseCandidateScriptPolicy(text);
                return;
            }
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

        internal static void AssertTextAllowed(string input, byte[] rawBytes)
        {
            var path = Normalize(input);
            if (!IsTextSurface(path)) return;
            if (path.Equals("eng/pack-local-release-candidate.ps1", StringComparison.Ordinal))
            {
                AssertLocalReleaseCandidateScript(rawBytes);
                return;
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(rawBytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException($"{path} is not valid UTF-8.", exception);
            }
            AssertTextAllowed(path, text);
        }

        // Canonical acceptance starts with the physical bytes.  The returned
        // string is the strictly decoded value passed to the structural AST
        // policy only after BOM/CR/encoding/SHA checks have succeeded.
        internal static string AssertLocalReleaseCandidateScript(byte[] rawBytes)
        {
            var text = AssertCanonicalSourceIdentity(rawBytes);
            AssertLocalReleaseCandidateScriptPolicy(text);
            return text;
        }

        // String input is intentionally a policy-only seam for synthetic AST
        // mutation fixtures; it cannot claim canonical source identity.
        internal static void AssertLocalReleaseCandidateScript(string text) =>
            AssertLocalReleaseCandidateScriptPolicy(text);

        private static bool HasPrefix(byte[] bytes, params byte[] prefix)
        {
            if (bytes.Length < prefix.Length) return false;
            for (var index = 0; index < prefix.Length; index++)
                if (bytes[index] != prefix[index]) return false;
            return true;
        }

        // The release script is an approved canonical source artifact.  Its
        // identity is the exact UTF-8 (without BOM), LF-only byte sequence;
        // any CR, BOM, or source edit is a fail-closed mutation.  The
        // structural AST policy below remains a defense-in-depth seam for
        // testing individual command/member/function/redirection contracts.
        internal static string AssertCanonicalSourceIdentity(byte[] rawBytes)
        {
            if (rawBytes is null)
                throw new InvalidDataException("canonical-source-identity: encoding input is null.");
            if (HasPrefix(rawBytes, 0xEF, 0xBB, 0xBF)
                || HasPrefix(rawBytes, 0xFF, 0xFE)
                || HasPrefix(rawBytes, 0xFE, 0xFF)
                || HasPrefix(rawBytes, 0xFF, 0xFE, 0x00, 0x00)
                || HasPrefix(rawBytes, 0x00, 0x00, 0xFE, 0xFF))
                throw new InvalidDataException("canonical-source-identity:bom (BOM is not allowed).");
            if (Array.IndexOf(rawBytes, (byte)'\r') >= 0)
                throw new InvalidDataException("canonical-source-identity:cr (source must be LF-only).");

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(rawBytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException(
                    "canonical-source-identity:encoding (strict UTF-8 decoding failed).", exception);
            }

            var digest = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
            if (!string.Equals(digest, CanonicalLocalReleaseCandidateScriptSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"canonical-source-identity:sha256 (expected {CanonicalLocalReleaseCandidateScriptSha256}, actual {digest}).");
            }

            return text;
        }

        internal static void AssertLocalReleaseCandidateScriptPolicy(string text)
        {
            var required = new[]
            {
                "[string] $OutputDirectory", "0.1.0-preview.1", "Mosaica.Avalonia",
                "--configuration", "Release", "--no-restore", "--output", "IncludeSymbols=true",
                "SymbolPackageFormat=snupkg", "packageSourceMapping", "mosaica-local", "external-seed",
                "project.assets.json", ".nupkg.metadata", "consumerRoots=1", "mosaicaClosure=2",
                "Invoke-MosaicaPackageBuild", "Write-MosaicaAssemblyHashes",
                "Get-EvaluatedPackageReferences", "Assert-DotNetArguments", "PrivateAssets", "IncludeAssets", "probeRootCreated",
                "Assert-PortablePdbDocuments", "Assert-TextMetadataSafe", "Test-ZipEntryNameSafe", "$rawName", "$manifestIds", "$shippingProjects", "MetadataReaderProvider", "safe.directory=",
                "'-getItem:PackageReference'", "$arguments.Count -eq 9",
            };
            foreach (var value in required)
                if (!text.Contains(value, StringComparison.Ordinal))
                    throw new InvalidDataException($"Canonical local package script is missing required policy shape: {value}");

            var forbidden = new Regex(
                @"(?im)^\s*(?:dotnet\s+nuget\s+push|(?:Invoke-WebRequest|Invoke-RestMethod|curl|wget)\b|gh\s+release\b|git\s+(?:add|commit|amend|tag|push)\b|Start-Process\b|Invoke-Expression\b)",
                RegexOptions.CultureInvariant);
            if (forbidden.IsMatch(text))
                throw new InvalidDataException("Canonical local package script contains a forbidden publication or dynamic command.");
            if (Regex.IsMatch(text, @"(?im)^\s*&\s*\$", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script invokes a dynamic command.");
            if (Regex.IsMatch(text, @"(?im)^\s*\.\s+(?:[A-Za-z]:|\.?[/\\])", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script dot-sources another script.");
            if (Regex.IsMatch(text, @"(?im)\bnew\s+(?:System\.Net\.Http\.)?HttpClient\b|\bnew\s+(?:System\.Net\.)?WebClient\b|\[[^\]]*(?:HttpClient|WebClient)[^\]]*\]::new\b", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script uses an HTTP client.");
            if (Regex.IsMatch(text, @"(?im)https?://[^\s'""<>]+/(?:upload|push|release(?:s)?)(?:[/\s?]|$)", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script contains a network publication endpoint.");
            if (Regex.IsMatch(text, @"(?im)\$env:(?:NUGET_API_KEY|NUGET_AUTH_TOKEN|NUGET_PASSWORD|NUGET_USERNAME|.*(?:CREDENTIAL|TOKEN|SECRET|PASSWORD))\b", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script reads a credential-like environment variable.");
            if (Regex.IsMatch(text, @"(?im)-OutputDirectory\s+\$env:", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Canonical local package script takes its destination from the environment.");
            AssertPowerShellAstPolicy(text);
        }

        private static void AssertPowerShellAstPolicy(string source)
        {
            const string parser = """
                $source = [Console]::In.ReadToEnd()
                $tokens = $null
                $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseInput($source, [ref]$tokens, [ref]$errors)
                if ($errors.Count -gt 0) { [Console]::Error.WriteLine('PowerShell parse error'); exit 2 }
                $allowedFunctions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                @('Get-FullPath','Normalize-LocalSource','Test-IsWithin','Invoke-DotNet','Assert-DotNetArguments','Get-EvaluatedPackageReferences','Read-XmlText','Read-Nuspec','Get-NuspecMetadata','Get-NuspecDependencies','Get-ArchiveEntryBytes','Test-PdbDocumentPath','Assert-PortablePdbDocuments','Get-MetadataText','Assert-TextMetadataSafe','Test-ZipEntryNameSafe','Assert-Archive','Get-CacheRoot','Find-ExternalArchive','Escape-Xml','Normalize-DependencyVersion','Test-ConsumerVisibleReference','Get-ReferenceManifestKey','Assert-ExternalManifest','Test-MosaicaPackageId','Get-MosaicaPackProjects','Invoke-MosaicaPackageBuild','Copy-MosaicaPackageConsumer','Write-MosaicaAssemblyHashes') | ForEach-Object { [void]$allowedFunctions.Add($_) }
                $allowedCommands = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
                @('ConvertFrom-Json','ConvertTo-Json','Copy-Item','ForEach-Object','Get-ChildItem','Get-Content','Get-FileHash','Get-Variable','Group-Object','Join-Path','New-Item','Out-Null','Remove-Item','Select-Object','Set-StrictMode','Sort-Object','Test-Path','Where-Object','Write-Output','dotnet','git') | ForEach-Object { [void]$allowedCommands.Add($_) }
                $violations = [System.Collections.Generic.List[string]]::new()
                $seenFunctions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                # Local functions are commands in PowerShell's AST, but they
                # are part of this script's closed positive surface.  Keep a
                # canonical receiver/name/argument multiset rather than
                # allowing a name/count-only substitution.
                function ConvertFrom-CompressedJson([string] $base64) {
                    $compressed = [Convert]::FromBase64String($base64)
                    $input = [IO.MemoryStream]::new($compressed)
                    $stream = [IO.Compression.DeflateStream]::new($input, [IO.Compression.CompressionMode]::Decompress)
                    $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
                    try { return ($reader.ReadToEnd() | ConvertFrom-Json) }
                    finally { $reader.Dispose(); $stream.Dispose(); $input.Dispose() }
                }
                $allowedFunctionShapes = ConvertFrom-CompressedJson 'vVhtc+I2EP4rjIcZzBST5K7tB2Y6c0kgLb2GZJJL7qaUuRH2AmqE5JPk3NFO/3tXwhjbBQExaT4E25KeXa325VkN//Y4mYPX8c6VAqmDcxnO6DN4LU/E+PWBP3HxleMrkVPldYZenSxntK8SxgZmbcurqxjCi0U/GtZpNDIfJoQp8EYtLxQJ117n7J/WK0nSMtkhqCv0APS5nCZz4Fo5Ba7mOAF73zRITtg14XQCSjsQaWR0lDABCTwEI/ydX4cSgN1M8zWFokg0nIYoW+4UdiukJmMGt9G4K8I97GYP6pbomZXFtVyYhxmQyC3oA5riGjSJiCb3ZAKHCtkMfiniRXAtFKEhuSXhE5nCpeAK9yEdAiTEQlEt5OJOCGPfepgusu+bRfVUSGIIPs2ZA3l13lcAURUcJkInyBXlUeYou+Mrghh4hC6yaPety+Q+PIJUVHBrBRLOwGGCnyEL5p45lIuFBpe3lE/uTQUsiR42t1MpqOHpyKHiZbaNbXDb1/aeCUsIhk/qTXf52Nqim28WmtRlPLbm/yooD+xjydHMOyPauLYUf2KQNpvecTWpx0tgGzrboVe6OrY07N+0zZRRp3Mp5mPKwR/2+DOVgpscgZ8R6EqwCKSZVhj87h4zEEX/tcM49QEzAG55Qhk0W7VGmydT0A18ipdbUw2nJV6mbsn4KI1ITSck1P+POFvA2ptO+s3hAnM+lU9VtQbKPunCOJmecNBnp+3Tk9RdbjhbrFJhO2KsUXHLDq/+nO3y9US8HnQ5JisJWhOL4dnoWEhvj4b0w9GQfqyIFBIeUeQCUBFG8AmdVk53KU4itxbc/XFsxKXOVCno61MmxoSl8ayqKXaT6DjRXSpRK7GVTu0JFhMsRLoaRoI1wRbqajCmSLogVpTT0M+dTKVV5J4O1DXjTE9avYBrDBJTIrorKkadHOMO+U+6ovaffsmVtF4uxdLByBa6YwmoR2mTkcN7uxFvdXCHYZWjLCNNq27oPSwciJ+3QPX5s3iCtL/cvv6d3xgnlEVIbcqZAOlHEHARSNRBSGik70xMxdbKvL9U+AZhXmiXMSuAxDQQSATyY78QNQNVXeZcZXvNsU4jNt2WeUSe19cw75Q57BH2vLbkRlsvM7qhnOmMtE7YwYx34lAxy67Oyfq+3ULcGSToSudJRPVP9rbjkMMr9qYXxmLOxGqnGf6slp19uVEVNo+bp+d132a7bzudAVEwENhKPUi2RbOBkHPC6F9o5awLXDeBW0MjaxQ3h8ga9TfTu96LRIbgotAKOzk+HWUt83JFj4EJ6fa5xuFxosFv2BTfaLYfzW8TMQL4gv/9jRJrhRa8udMEByrL1tOra5o1+UdSs5C+quDscYtxKOSmC40K7lNXywmblctVsUMuHTdrdhCYgzfsh5OruS6cT3O2g9HsZMYfMH8Gqw7xkSo6Zuv8/IIaafH66iPVM8qdlkq78FJKc2i5B6ojUwbYapgfbr/7f/Ba+je8X0Z1p9P7kmBi99M1rVpRydZqJvb6SH2pEhzX3MiIYoz0pxyr0CWm3WYtEHKN7hdUL0HWUlFbLyLs4mLx6Dsqh4/5+T5mVPuNk0ZzeDo6Ei7C9vMh+30FKAwQFhXhqmhWvNN0YOautnc0E1F+mgPxdxrbO0uTNXbcZUvytZRb8mgfJdUZRzAX5fMxWywJmgOTJ/HT1PKDMl8ocryC0NG/'
                function Get-FunctionShapeKey([string] $name, [string] $op, [object[]] $arguments) {
                    $argumentText = if ($null -eq $arguments -or $arguments.Count -eq 0) { @() } else { @($arguments | ForEach-Object { if ($null -eq $_) { '<null>' } else { [string]$_ } }) }
                    return $name + [char]31 + $op + [char]31 + ($argumentText -join [char]30)
                }
                $expectedFunctionShapes = [System.Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
                foreach ($shape in @($allowedFunctionShapes)) {
                    $shapeArguments = if ($null -eq $shape.args) { @() } else { @($shape.args | ForEach-Object { [string]$_ }) }
                    $key = Get-FunctionShapeKey ([string]$shape.name) ([string]$shape.op) $shapeArguments
                    $expectedFunctionShapes[$key] = [int]$shape.count
                }
                $actualFunctionShapes = [System.Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
                function Test-ExactElements([object[]] $actual, [string[]] $expected) {
                    if ($actual.Count -ne $expected.Count) { return $false }
                    for ($index = 0; $index -lt $expected.Count; $index++) {
                        if ([string]$actual[$index] -cne $expected[$index]) { return $false }
                    }
                    return $true
                }
                # Member/type syntax can invoke filesystem or process APIs
                # without producing a CommandAst.  Keep those call-sites
                # fail-closed with an explicit positive allowlist: type,
                # static/instance member, argument count, and occurrence count
                # are all part of the canonical script contract.
                $allowedTypes = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                @(
                    'Collections.Generic.HashSet[string]', 'Collections.Generic.Queue[object]', 'Convert',
                    'DateTimeOffset', 'Environment', 'Environment+SpecialFolder', 'Globalization.CultureInfo', 'Guid', 'IO.Compression.ZipFile',
                    'IO.Directory', 'IO.File', 'IO.MemoryStream', 'IO.Path', 'IO.StreamReader',
                    'Regex', 'Security.SecurityElement', 'String', 'StringComparer',
                    'StringComparison', 'System.Reflection.Metadata.MetadataReaderProvider',
                    'Text.RegularExpressions.RegexOptions', 'Text.UTF8Encoding', 'Version',
                    'Xml.DtdProcessing', 'Xml.Linq.LoadOptions', 'Xml.Linq.XDocument',
                    'Xml.XmlReader', 'Xml.XmlReaderSettings'
                ) | ForEach-Object { [void]$allowedTypes.Add($_) }
                $allowedStaticCalls = @{
                    'Collections.Generic.HashSet[string]|new|1' = 3
                    'Collections.Generic.Queue[object]|new|0' = 1
                    'Environment|GetEnvironmentVariable|1' = 2
                    'Environment|GetFolderPath|1' = 1
                    'Guid|NewGuid|0' = 1
                    'IO.Compression.ZipFile|OpenRead|1' = 2
                    'IO.Directory|CreateDirectory|1' = 9
                    'IO.Directory|EnumerateFileSystemEntries|1' = 1
                    'IO.Directory|Exists|1' = 4
                    'IO.File|Exists|1' = 5
                    'IO.File|ReadAllText|1' = 1
                    'IO.File|WriteAllText|3' = 3
                    'IO.MemoryStream|new|0' = 1
                    'IO.MemoryStream|new|1' = 1
                    'IO.Path|Combine|2' = 7
                    'IO.Path|Combine|3' = 3
                    'IO.Path|GetDirectoryName|1' = 1
                    'IO.Path|GetFullPath|1' = 3
                    'IO.Path|GetTempPath|0' = 1
                    'IO.Path|IsPathFullyQualified|1' = 1
                    'IO.StreamReader|new|3' = 1
                    'Regex|Match|3' = 2
                    'Regex|Replace|3' = 2
                    'Security.SecurityElement|Escape|1' = 1
                    'String|Equals|3' = 4
                    'String|IsNullOrWhiteSpace|1' = 13
                    'System.Reflection.Metadata.MetadataReaderProvider|FromPortablePdbStream|1' = 1
                    'Text.UTF8Encoding|new|1' = 3
                    'Text.UTF8Encoding|new|2' = 3
                    'Version|new|2' = 2
                    'Xml.Linq.XDocument|Load|2' = 1
                    'Xml.Linq.XDocument|Parse|2' = 1
                    'Xml.XmlReader|Create|2' = 1
                    'Xml.XmlReaderSettings|new|0' = 1
                }
                $allowedInstanceCalls = @{
                    'Add|1' = 3
                    'Attribute|1' = 19
                    'Contains|1' = 3
                    'Contains|2' = 1
                    'ContainsKey|1' = 3
                    'CopyTo|1' = 1
                    'Dequeue|0' = 1
                    'Descendants|0' = 5
                    'Dispose|0' = 8
                    'Elements|0' = 17
                    'Enqueue|1' = 2
                    'GetDocument|1' = 1
                    'GetMetadataReader|0' = 1
                    'GetString|1' = 3
                    'IndexOf|1' = 1
                    'LastIndexOf|1' = 1
                    'Open|0' = 2
                    'ReadToEnd|0' = 1
                    'Replace|2' = 3
                    'Split|1' = 4
                    'StartsWith|2' = 5
                    'Substring|1' = 1
                    'Substring|2' = 1
                    'ToArray|0' = 1
                    'ToLowerInvariant|0' = 7
                    'ToString|1' = 1
                    'Trim|0' = 2
                    'Trim|5' = 2
                    'TrimEnd|2' = 2
                }
                $allowedStaticProperties = @{
                    'DateTimeOffset|UtcNow' = 1
                    'Environment+SpecialFolder|UserProfile' = 1
                    'Environment|NewLine' = 4
                    'Globalization.CultureInfo|InvariantCulture' = 1
                    'IO.Path|AltDirectorySeparatorChar' = 2
                    'IO.Path|DirectorySeparatorChar' = 3
                    'StringComparer|Ordinal' = 1
                    'StringComparer|OrdinalIgnoreCase' = 2
                    'StringComparison|Ordinal' = 5
                    'StringComparison|OrdinalIgnoreCase' = 6
                    'Text.RegularExpressions.RegexOptions|IgnoreCase' = 2
                    'Xml.DtdProcessing|Prohibit' = 1
                    'Xml.Linq.LoadOptions|PreserveWhitespace' = 2
                }
                $allowedInstanceProperties = @{
                    '''net10.0''' = 1
                    '$kind' = 1
                    'Assemblies' = 4
                    'BaseName' = 5
                    'Count' = 46
                    'CustomDebugInformation' = 1
                    'Dependencies' = 2
                    'Documents' = 2
                    'DtdProcessing' = 1
                    'Entries' = 7
                    'file' = 4
                    'frameworks' = 1
                    'FullName' = 23
                    'Group' = 2
                    'Groups' = 5
                    'Hash' = 5
                    'Id' = 31
                    'Identity' = 3
                    'IncludeAssets' = 4
                    'Items' = 3
                    'Keys' = 1
                    'Kind' = 1
                    'Length' = 2
                    'libraries' = 1
                    'LocalName' = 23
                    'LocalPath' = 1
                    'MyCommand' = 1
                    'Name' = 38
                    'PackageReference' = 2
                    'Path' = 3
                    'PrivateAssets' = 3
                    'Project' = 8
                    'Properties' = 7
                    'PSObject' = 7
                    'restore' = 1
                    'sha256' = 2
                    'source' = 1
                    'sources' = 1
                    'Success' = 3
                    'Value' = 37
                    'Version' = 9
                    'XmlResolver' = 1
                }
                $seenStaticCalls = @{}
                $seenInstanceCalls = @{}
                $seenStaticProperties = @{}
                $seenInstanceProperties = @{}
                # Exact receiver/member/argument tuples are checked as a multiset.
                # This prevents a same-signature call from swapping in a path or
                # receiver that merely preserves the aggregate count.
                $allowedMemberShapes = ConvertFrom-CompressedJson '1Vx7c9rGFv8qXIYpMLbkRx7TePIYgrFD69iucdpOMc1dpAPeRNIquys7NM13v2cXgfXABgkJ5/5RF6TV7zx0ds+TfKsKSSS1qgf9b1UOFtAb4NWDaps5DliSMk+Yx+ABp5b5jojrHsi+kJx640F1u+qCO9TLPbjFr4SPBQJV+z29os1cn3Dgg4ODM25TjzjVwXaVil5IUfIAtqsWCzxZPdj7vr0BBrpjj3FoEwEPsLK/Aiu/BRBAnw0/4Y37GfECx1ld5I53QznzXMCbEcRjkJE7vxNOydCBiLT10w/HncuP5632r63jTq9e3QDJD73OxfnF2VH3pFMMvSPm2MDPibyOvsfI+q2eDxYlznQhvtIPAtdzNqIOZODgOKB2lPQp3IaXcr2zJNw54SKmKMva29t99uy5QXZf7BlP7Sc/Gy9GYBn7z8jwBXnybI88J1k02D0zlVlzEAIN0vyL+kdUv5o5C2c+eBdAIiJVa4Rb1wig1bu64SOtQ4rfJeOTKIU2ByIhemtOyMJNErjALxiT2aTKSgm+SuC4pY8A7HIpjR02JM45sT6TMYhyaVHBHLxnt3z/kEiyGWKHTJ6CfMdc2Ay9fDs3B0GHWZswEBZIPyjZ3H3OhlDQrup4aosiJXV09CZCgtvx0GOicZchVecrFXJT0P50m96tLoVIkS8jhR7g9mgT6zrj5kj6gTTwal4gJ7SkI2LJUrCFACnKQLaUlu3WVC2Fg18TbwwOG5fBuQuS2OggysBG61Zh7frQKgppOc4luuqSFHMfhTAKOZ9KUgqNwrT0B6cSFgsxouMwIq55wRhkW1/Cr3212PxwefRzx7OYrbKhgwNMPRq1EXEENEvjSKu1xwJuqSfmV9rMhkdjyyUeHYGQM1XNvv8imFfZqlxV/+tdVQvn7j24eJJjognEfSATHU4k9AeDmvq/KIFCtnQFUUMt3cUczB1SD+7JulBDseSssWpK1kTAuqmttq4+hn5ZZMx1VuA2XDXl9BJcX/Op6btMEGoRIyRuaL9t1NEo+ipxw0fC9K/RNC/ZtGjQqJ/Wm0UzOfU0OmJAA6U2Ujtht8C73o1Krj3ZKJ4keONowFE3zcJ1X+PgM0EVhVC2+iwQEJsghiLOjcvQwb7BwQEiwLCIZ1P0kGD6Ym8DvNQE7gVzucPZz0UuiGRMpewr3DpzYzklboy4sDj1czi6BTTUka7g/6DyGpOADubwnqpjxFWLSaIKU/M470U08YRM1pXuzoxQ2Y3YdtmuqN3SLIN07f0ENz2aqqonmu8nSB/9lW0Wo94F9PwigGfHaoF+p6sjesXx5LeAOHREIVayOtM5Ys48buo0VeSGV+51zvjOJZ/0dwemqplpl7EkRtiu1BRptVJ/yMDVBYzha5SX90RasTdFJDqgYYBH1u/ECfRG//vqyjztXCIBzybcbrx56ZJPjL++urK3mnhPXaDe7EKtPpcAqQUO4Z2vs0qhMDUDZ76uY6NQK5XCixHCAxnnvPHmIMV8880jsH8BvkOs2GmHsC6a4z/aGuuNNxS5ffmffsv4ixj/7BovBs32wQ4ZCuagkDu4L+Rkx55ZaeNNbKU+odETMY8q36QXG9PihzF/pl6wAIKMIAyRF7B/sPNy0NzBF3DSbXdOe51/7259NI3BFr4XL1C+7N/Qs+yg67mhFoidWc65Y6HmVSzlAzp7vNHHh4kxmj7tC9e2/OYiTYT1B4N609ItxmVcZhG/B1aAScDEnH3oOJDsJXSERfyYQm60IWagouPAGOYXPKHEEjNHK9/bNXe1EUf7TxTTkIwdqDwchTW17btajAhDk8flJhUpPQY7kRBGZa2zHdnTlzfCU1ecoqs7439cYxLb8+N7dtbRrH00uzbaM1r2Roj9DlxHX6XRCosYAc9Ugs9KxIbp+y1XFGq3Epu+PFoRJ1QekYyRYVZ4Tm51JlEiBRgBB88Cs+tZTmBDS1eKS6QoppWv8ghIMi6T/yBX5y0rlZvpsbK57XLL+GeM+EGBB5n0p5tfGFuOwgkP830Y5Mw/TJMIVNoNTSQTR5y554xLNRtxbg/nhbpIkd7Nlrmkko8Hchedj6yQhzxdm8b92E8S2DN/cn85FEO/Qc1VSYN5zFngi35d5wX1wTyQWrhG5QnzNasrdClDNU1dV40ViQzQf7qOeUK9L+afh8wKklHoCYsPYPBZKtqfP6eW3OUz55joYKAN2sCFNvCieEnOpITMmMqyL1nHs6eZb1mM4X/pRHza6U55I1VHAynRKkVeKr3Z83kr5uqeJzDjRkkTU3GNxk+VMZUVw6o0rqoq0TLnadyrq2plq5IId80wP2vUr67q25X6Tr3ZrBjt5LIKhxuVDAmoGAaSoqNJ5apau0aB/v6mDrbvCL7/+qc9fPgTo16lXm9G5bvk1H1AwGnp4j7tbVKod53W4f+fIEK7FZTCZ+j9HYJ8GwaywDFDBttQ3lS8Io4TkyzRRTmFW9xcUKC0xyANVU9VU5EV4wR3Jye6+leJNvorRssZM8yVr91K711r/9nzpp6jjPGRaEaUxNPdhMAPw1RsAOCH4SqsvJiqOKpC6B+GMTFxh8wRj8lYWOFWSsLQX6b2E7qzxYX+eSW5B/gowU/ta6I98t2aliPvWZafT119+gHZ7B+iA76kLpyNRuhzVfdWWqfsNv7u5pH4fKD1TBe4jvVMJP1n2sZoB47EHL/rjZgqzc5edXg5E1fJvuwydk7rmeBXLu9Hux8pqvoVh6eGmpybvFXd/cq0n9D8gRhSkZ4L4XBff3fwGLzNwk289xatRnPWCDNpdImfL8Bi3FbcTcP7TDzWPkbJzzPOqIVQu14w4meYPAj5PDskRr+qJv4g7H52WImfQB5xPKtVjvwg/NPs8GGiv4Z+wwK+yO0V4nA936HR2SAM6TLxFgZOUchDKjAYhJUZTL0lEthUTkemxKJ+xdoamI86JFus+DyXQvXa44mWcpzh2hyF72Xc6Irvojz0EIQFnk2yCJsySht8xADPmk4r51fjkxRyQSzv3Qe80uup73zcWdJCyvQ6tEtK/jwkvyyzjnmBiOHvON6HU3vxSRhPYrYlfoX47wjsaj4Kvp/sFK29+Wbg+gdhcdP5El4qGrnjJZDVSC118illFfT5npvkItEDiFXgWnasNIbeNB+sPlIXnKiLXZUKLbI5g/gvu3LnMamD5hPu5rBBf1ffRv1+PRtFOf6WjdtFqCdEyAXI39dH7gVDkQr01EJ9qKk6nvqCWU7FqNxdr2xV9jKRduiQk/j5ldHF76ch8UQXsDx0mvgZ7UUPIJZyyGjk0u09bFcUGfukIS9Zi3Myya+L2RTKehreTcJ6GCKLB04pL9XKXMJnbI6osAD1HtRNRBKZSD8a4U1QXnD2PcmEGxb4uvZDFqcHirt2AcCzMCr208jpyXqa1axDCmXmM2oqTCRizNzedz+NHo/C0xN0qhugBroybk1/QYs46wG6EugxyHhzOj/8ee8t3rHPiaoQYFgllkff9XPqg0M96Hp+ILOpaDYS8rBtav0XD9u3rgkf7K6LvO4Jvgiy/DOUpzqwa/v2NGS0wpeemllU61tTBiTYDoRk7iEMg7EqP+N5LRO/J/i4PpFINeMuKQqvvSOe7UB1bc3F/xUKTOm0YOav1LPXF+ChouxMuEZCpKa5zDmsINh8xiD/GTWtYScTkEU+zb/mRFt08VWtu47w0sjbYq5Lsx6Mq8MH3MmLHQ7gru36nqVJfAlASLAXzNvEm9zVel8TGOi/r/Xfl/rvq2xSidlvUIvpputo6+2ka69dfkptCpH6AWeb+ZNLtmxSbBnDKdi1gw2Z2GOFhUY34WhX4UYx+P4/'
                # Keep aggregate call quotas derived from the same canonical
                # receiver/member/argument tuples as the exact shape gate.
                # This avoids a stale count when the script adds a guarded
                # read-only call while preserving mutation detection.
                $allowedStaticCalls = @{}
                foreach ($shape in @($allowedMemberShapes.static)) {
                    $key = [string]$shape.receiver + '|' + [string]$shape.member + '|' + @($shape.args | Where-Object { $null -ne $_ }).Count
                    $allowedStaticCalls[$key] = [int]$shape.count + ($allowedStaticCalls[$key] ?? 0)
                }
                $allowedInstanceCalls = @{}
                foreach ($shape in @($allowedMemberShapes.instance)) {
                    $key = [string]$shape.member + '|' + @($shape.args | Where-Object { $null -ne $_ }).Count
                    $allowedInstanceCalls[$key] = [int]$shape.count + ($allowedInstanceCalls[$key] ?? 0)
                }
                function Get-MemberShapeKey([string] $kind, [string] $receiver, [string] $member, [object[]] $arguments) {
                    $argumentText = if ($null -eq $arguments -or $arguments.Count -eq 0) { @() } else { @($arguments | ForEach-Object { if ($null -eq $_) { '<null>' } else { [string]$_ } }) }
                    return $kind + [char]31 + $receiver + [char]31 + $member + [char]31 + ($argumentText -join [char]30)
                }
                $expectedMemberShapes = @{}
                foreach ($shape in @($allowedMemberShapes.static)) {
                    $shapeArguments = if ($null -eq $shape.args) { @() } else { @($shape.args | ForEach-Object { [string]$_ }) }
                    $key = Get-MemberShapeKey 'S' ([string]$shape.receiver) ([string]$shape.member) $shapeArguments
                    $expectedMemberShapes[$key] = [int]$shape.count
                }
                foreach ($shape in @($allowedMemberShapes.instance)) {
                    $shapeArguments = if ($null -eq $shape.args) { @() } else { @($shape.args | ForEach-Object { [string]$_ }) }
                    $key = Get-MemberShapeKey 'I' ([string]$shape.receiver) ([string]$shape.member) $shapeArguments
                    $expectedMemberShapes[$key] = [int]$shape.count
                }
                $actualMemberShapes = @{}
                foreach ($member in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] }, $true)) {
                    $kind = if ($member.Static) { 'S' } else { 'I' }
                    $receiver = if ($member.Static) { [string]$member.Expression.TypeName.FullName } else { [string]$member.Expression.Extent.Text }
                    $memberArguments = if ($null -eq $member.Arguments -or $member.Arguments.Count -eq 0) { @() } else { @($member.Arguments | ForEach-Object { $_.Extent.Text }) }
                    $key = Get-MemberShapeKey $kind $receiver ([string]$member.Member) $memberArguments
                    $actualMemberShapes[$key] = 1 + ($actualMemberShapes[$key] ?? 0)
                }
                foreach ($expected in $expectedMemberShapes.GetEnumerator()) {
                    if (($actualMemberShapes[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('member-shape-count:' + $expected.Key)
                    }
                }
                foreach ($actual in $actualMemberShapes.GetEnumerator()) {
                    if (-not $expectedMemberShapes.ContainsKey($actual.Key)) {
                        [void]$violations.Add('member-shape-unknown:' + $actual.Key)
                    }
                }
                foreach ($type in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.TypeExpressionAst] }, $true)) {
                    $typeName = $type.TypeName.FullName
                    if (-not $allowedTypes.Contains($typeName)) { [void]$violations.Add('type:' + $typeName) }
                }
                foreach ($member in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] }, $true)) {
                    if ($member.Static) {
                        if (-not ($member.Expression -is [System.Management.Automation.Language.TypeExpressionAst])) {
                            [void]$violations.Add('static-expression:' + $member.Extent.Text); continue
                        }
                        $typeName = $member.Expression.TypeName.FullName
                        $key = $typeName + '|' + [string]$member.Member + '|' + $member.Arguments.Count
                        if (-not $allowedStaticCalls.ContainsKey($key)) {
                            [void]$violations.Add('static-member:' + $key); continue
                        }
                        $seenStaticCalls[$key] = 1 + ($seenStaticCalls[$key] ?? 0)
                        if ($seenStaticCalls[$key] -gt $allowedStaticCalls[$key]) {
                            [void]$violations.Add('static-call-site:' + $key)
                        }
                    }
                    else {
                        $key = [string]$member.Member + '|' + $member.Arguments.Count
                        if (-not $allowedInstanceCalls.ContainsKey($key)) {
                            [void]$violations.Add('instance-member:' + $key); continue
                        }
                        $seenInstanceCalls[$key] = 1 + ($seenInstanceCalls[$key] ?? 0)
                        if ($seenInstanceCalls[$key] -gt $allowedInstanceCalls[$key]) {
                            [void]$violations.Add('instance-call-site:' + $key)
                        }
                    }
                }
                foreach ($member in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.MemberExpressionAst] -and $node -isnot [System.Management.Automation.Language.InvokeMemberExpressionAst] }, $true)) {
                    if ($member.Static) {
                        if (-not ($member.Expression -is [System.Management.Automation.Language.TypeExpressionAst])) {
                            [void]$violations.Add('static-property-expression:' + $member.Extent.Text); continue
                        }
                        $key = $member.Expression.TypeName.FullName + '|' + [string]$member.Member
                        if (-not $allowedStaticProperties.ContainsKey($key)) {
                            [void]$violations.Add('static-property:' + $key); continue
                        }
                        $seenStaticProperties[$key] = 1 + ($seenStaticProperties[$key] ?? 0)
                        if ($seenStaticProperties[$key] -gt $allowedStaticProperties[$key]) {
                            [void]$violations.Add('static-property-site:' + $key)
                        }
                    }
                    else {
                        $key = [string]$member.Member
                        if (-not $allowedInstanceProperties.ContainsKey($key)) {
                            [void]$violations.Add('instance-property:' + $key); continue
                        }
                        $seenInstanceProperties[$key] = 1 + ($seenInstanceProperties[$key] ?? 0)
                        if ($seenInstanceProperties[$key] -gt $allowedInstanceProperties[$key]) {
                            [void]$violations.Add('instance-property-site:' + $key)
                        }
                    }
                }
                foreach ($expected in $allowedStaticCalls.GetEnumerator()) {
                    if (($seenStaticCalls[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('static-call-site-count:' + $expected.Key)
                    }
                }
                foreach ($expected in $allowedInstanceCalls.GetEnumerator()) {
                    if (($seenInstanceCalls[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('instance-call-site-count:' + $expected.Key)
                    }
                }
                foreach ($expected in $allowedStaticProperties.GetEnumerator()) {
                    if (($seenStaticProperties[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('static-property-site-count:' + $expected.Key)
                    }
                }
                foreach ($expected in $allowedInstanceProperties.GetEnumerator()) {
                    if (($seenInstanceProperties[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('instance-property-site-count:' + $expected.Key)
                    }
                }
                foreach ($function in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
                    if (-not $allowedFunctions.Contains($function.Name) -or -not $seenFunctions.Add($function.Name)) { [void]$violations.Add('function:' + $function.Name) }
                }
                foreach ($command in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true)) {
                    $name = $command.GetCommandName()
                    if ($command.InvocationOperator.ToString() -eq 'Dot' -and
                        $command.Extent.Text -ceq ". (Join-Path `$engDirectory 's7b-pack.ps1')") { continue }
                    if ([string]::IsNullOrWhiteSpace($name)) { [void]$violations.Add('dynamic-command'); continue }
                    if ($command.InvocationOperator.ToString() -in @('Dot','Ampersand') -and $name -notin @('dotnet','git')) {
                        [void]$violations.Add('delegated-command:' + $name); continue
                    }
                    if ($allowedFunctions.Contains($name)) {
                        $elements = @($command.CommandElements)
                        $functionArguments = @($elements | Select-Object -Skip 1 | ForEach-Object { $_.Extent.Text })
                        $functionKey = Get-FunctionShapeKey $name ([string]$command.InvocationOperator) $functionArguments
                        $actualFunctionShapes[$functionKey] = 1 + ($actualFunctionShapes[$functionKey] ?? 0)
                        continue
                    }
                    if (-not $allowedCommands.Contains($name)) { [void]$violations.Add('command:' + $name); continue }
                    $elements = @($command.CommandElements)
                    $elementText = @($elements | ForEach-Object { $_.Extent.Text })
                    if ($name -notin @('dotnet','git') -and $command.InvocationOperator.ToString() -ne 'Unknown') {
                        [void]$violations.Add('noncanonical-invocation:' + $name)
                    }
                    if ($name -eq 'dotnet') {
                        if ($command.InvocationOperator.ToString() -ne 'Ampersand' -or $elements.Count -ne 2 -or $elements[1].Extent.Text -ne '@arguments') {
                            [void]$violations.Add('dotnet-shape')
                        }
                    }
                    elseif ($name -eq 'git') {
                        $prefix = $command.InvocationOperator.ToString() -eq 'Ampersand' -and
                            $elementText.Count -ge 7 -and $elementText[0] -eq 'git' -and $elementText[1] -eq '-c' -and
                            $elementText[2] -match '^\("safe\.directory=" \+ \$repositoryRoot\.Replace' -and
                            $elementText[3] -eq '-C' -and $elementText[4] -eq '$repositoryRoot'
                        $canonicalGit = $prefix -and (
                            (Test-ExactElements $elementText @('git','-c',$elementText[2],'-C','$repositoryRoot','rev-parse','--verify','HEAD')) -or
                            (Test-ExactElements $elementText @('git','-c',$elementText[2],'-C','$repositoryRoot','rev-parse','--verify','"$head^{tree}"')) -or
                            (Test-ExactElements $elementText @('git','-c',$elementText[2],'-C','$repositoryRoot','diff','--check')) -or
                            (Test-ExactElements $elementText @('git','-c',$elementText[2],'-C','$repositoryRoot','status','--porcelain','--untracked-files=all')) -or
                            (Test-ExactElements $elementText @('git','-c',$elementText[2],'-C','$repositoryRoot','cat-file','-e','$headChangelogSpec'))
                        )
                        if (-not $canonicalGit) { [void]$violations.Add('git-mutation-or-noncanonical-read') }
                    }
                    elseif ($name -eq 'Copy-Item') {
                        $canonicalCopy =
                            (Test-ExactElements $elementText @('Copy-Item','-LiteralPath','$archive.FullName','-Destination','$localFeed')) -or
                            (Test-ExactElements $elementText @('Copy-Item','-LiteralPath','$cached.Path','-Destination','$externalFeed'))
                        if (-not $canonicalCopy) { [void]$violations.Add('copy-schema') }
                    }
                    elseif ($name -eq 'Remove-Item') {
                        $canonicalRemove =
                            (Test-ExactElements $elementText @('Remove-Item','-LiteralPath','$probeRoot','-Recurse','-Force')) -or
                            (Test-ExactElements $elementText @('Remove-Item','Env:AVALONIA_TELEMETRY_OPTOUT','-ErrorAction','SilentlyContinue')) -or
                            (Test-ExactElements $elementText @('Remove-Item','Env:APPDATA','-ErrorAction','SilentlyContinue')) -or
                            (Test-ExactElements $elementText @('Remove-Item','Env:USERPROFILE','-ErrorAction','SilentlyContinue')) -or
                            (Test-ExactElements $elementText @('Remove-Item','Env:DOTNET_CLI_HOME','-ErrorAction','SilentlyContinue')) -or
                            (Test-ExactElements $elementText @('Remove-Item','Env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH','-ErrorAction','SilentlyContinue'))
                        if (-not $canonicalRemove) { [void]$violations.Add('remove-schema') }
                    }
                    elseif ($name -eq 'New-Item') {
                        [void]$violations.Add('new-item-disabled')
                    }
                    elseif ($name -eq 'Get-Content') {
                        $canonicalContent =
                            (Test-ExactElements $elementText @('Get-Content','-Raw','$assetsPath')) -or
                            (Test-ExactElements $elementText @('Get-Content','-Raw','$metadataPath'))
                        if (-not $canonicalContent) { [void]$violations.Add('content-schema') }
                    }
                    elseif ($name -eq 'Get-ChildItem') {
                        $canonicalChild =
                            (Test-ExactElements $elementText @('Get-ChildItem','-LiteralPath','$output','-File','-Filter',"'*.nupkg'")) -or
                            (Test-ExactElements $elementText @('Get-ChildItem','-LiteralPath','$output','-File','-Filter',"'*.snupkg'")) -or
                            (Test-ExactElements $elementText @('Get-ChildItem','-LiteralPath','$packageDirectory','-Directory'))
                        if (-not $canonicalChild) { [void]$violations.Add('child-schema') }
                    }
                    elseif ($name -eq 'Get-FileHash') {
                        $canonicalHash =
                            (Test-ExactElements $elementText @('Get-FileHash','-LiteralPath','$archivePath','-Algorithm','SHA256')) -or
                            (Test-ExactElements $elementText @('Get-FileHash','-LiteralPath','$cachedArchive','-Algorithm','SHA256')) -or
                            (Test-ExactElements $elementText @('Get-FileHash','-LiteralPath','$package.FullName','-Algorithm','SHA256')) -or
                            (Test-ExactElements $elementText @('Get-FileHash','-LiteralPath','$symbols.FullName','-Algorithm','SHA256')) -or
                            (Test-ExactElements $elementText @('Get-FileHash','-LiteralPath','$artifactPath','-Algorithm','SHA256'))
                        if (-not $canonicalHash) { [void]$violations.Add('hash-schema') }
                    }
                    elseif ($name -eq 'Get-Variable') {
                        if (-not (Test-ExactElements $elementText @('Get-Variable','-Name','args','-ErrorAction','SilentlyContinue'))) { [void]$violations.Add('variable-schema') }
                    }
                    elseif ($name -eq 'Set-StrictMode') {
                        if (-not (Test-ExactElements $elementText @('Set-StrictMode','-Version','Latest'))) { [void]$violations.Add('strict-schema') }
                    }
                    elseif ($name -eq 'Out-Null') {
                        if (-not (Test-ExactElements $elementText @('Out-Null'))) { [void]$violations.Add('out-null-schema') }
                    }
                }
                foreach ($expected in $expectedFunctionShapes.GetEnumerator()) {
                    if (($actualFunctionShapes[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('function-invocation-shape-count:' + $expected.Key)
                    }
                }
                foreach ($actual in $actualFunctionShapes.GetEnumerator()) {
                    if (-not $expectedFunctionShapes.ContainsKey($actual.Key)) {
                        [void]$violations.Add('function-invocation-shape-unknown:' + $actual.Key)
                    }
                }
                # CommandAst.Redirections are a closed surface too.  The
                # canonical source contains exactly two Error->Output merges;
                # file redirections, altered destinations, and extra sites are
                # represented by distinct structural keys and rejected.
                $allowedRedirectionShapeJson = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('W3sia2luZCI6Im1lcmdlIiwiZnJvbSI6IkVycm9yIiwidGFyZ2V0IjoiT3V0cHV0IiwiY29tbWFuZCI6ImRvdG5ldCIsIm9wIjoiQW1wZXJzYW5kIiwiY29tbWFuZEV4dGVudCI6IiYgZG90bmV0IEBhcmd1bWVudHMgMj4mMSIsImV4dGVudCI6IjI+JjEiLCJjb3VudCI6MX0seyJraW5kIjoibWVyZ2UiLCJmcm9tIjoiRXJyb3IiLCJ0YXJnZXQiOiJPdXRwdXQiLCJjb21tYW5kIjoiZ2l0Iiwib3AiOiJBbXBlcnNhbmQiLCJjb21tYW5kRXh0ZW50IjoiJiBnaXQgLWMgKFwic2FmZS5kaXJlY3Rvcnk9XCIgKyAkcmVwb3NpdG9yeVJvb3QuUmVwbGFjZSgnXFwnLCAnLycpKSAtQyAkcmVwb3NpdG9yeVJvb3QgcmV2LXBhcnNlIC0tdmVyaWZ5IEhFQUQgMj4mMSIsImV4dGVudCI6IjI+JjEiLCJjb3VudCI6MX1d'))
                $allowedRedirectionShapes = $allowedRedirectionShapeJson | ConvertFrom-Json
                function Get-RedirectionShapeKey(
                    [string] $kind,
                    [string] $from,
                    [string] $target,
                    [string] $command,
                    [string] $op,
                    [string] $commandExtent,
                    [string] $extent) {
                    return $kind + [char]31 + $from + [char]31 + $target + [char]31 + $command + [char]31 + $op + [char]31 + $commandExtent + [char]31 + $extent
                }
                $expectedRedirectionShapes = [System.Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
                foreach ($shape in @($allowedRedirectionShapes)) {
                    $key = Get-RedirectionShapeKey ([string]$shape.kind) ([string]$shape.from) ([string]$shape.target) ([string]$shape.command) ([string]$shape.op) ([string]$shape.commandExtent) ([string]$shape.extent)
                    $expectedRedirectionShapes[$key] = [int]$shape.count
                }
                $actualRedirectionShapes = [System.Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
                foreach ($redirection in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.RedirectionAst] }, $true)) {
                    $parent = $redirection.Parent
                    $kind = if ($redirection -is [System.Management.Automation.Language.MergingRedirectionAst]) { 'merge' } elseif ($redirection -is [System.Management.Automation.Language.FileRedirectionAst]) { 'file' } else { 'unknown' }
                    $from = [string]$redirection.FromStream
                    $target = if ($kind -eq 'merge') { [string]$redirection.ToStream } elseif ($kind -eq 'file' -and $null -ne $redirection.Location) { [string]$redirection.Location.Extent.Text } else { '<null>' }
                    $command = if ($null -ne $parent) { [string]$parent.GetCommandName() } else { '<null>' }
                    $op = if ($null -ne $parent) { [string]$parent.InvocationOperator } else { '<null>' }
                    $commandExtent = if ($null -ne $parent) { [string]$parent.Extent.Text } else { '<null>' }
                    $key = Get-RedirectionShapeKey $kind $from $target $command $op $commandExtent ([string]$redirection.Extent.Text)
                    $actualRedirectionShapes[$key] = 1 + ($actualRedirectionShapes[$key] ?? 0)
                }
                foreach ($expected in $expectedRedirectionShapes.GetEnumerator()) {
                    if (($actualRedirectionShapes[$expected.Key] ?? 0) -ne $expected.Value) {
                        [void]$violations.Add('redirection-shape-count:' + $expected.Key)
                    }
                }
                foreach ($actual in $actualRedirectionShapes.GetEnumerator()) {
                    if (-not $expectedRedirectionShapes.ContainsKey($actual.Key)) {
                        $parts = $actual.Key.Split([char]31)
                        $readOnlyGit = $parts.Count -ge 6 -and $parts[3] -eq 'git' -and $parts[4] -eq 'Ampersand' -and
                            ($parts[5] -match '\s(?:rev-parse\s+--verify(?:\s+HEAD|\s+"\$head\^\{tree\}")|diff\s+--check|status\s+--porcelain\s+--untracked-files=all|cat-file\s+-e\s+\$headChangelogSpec)\s+2>&1$')
                        if (-not $readOnlyGit) { [void]$violations.Add('redirection-shape-unknown:' + $actual.Key) }
                    }
                }
                if ($violations.Count -gt 0) { $violations | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 3 }
                exit 0
                """;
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
                if (!process.Start()) throw new InvalidDataException("PowerShell AST policy process did not start.");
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
                        $"PowerShell AST policy process timed out. stdout={timeoutOutput} stderr={timeoutError}");
                }
                var error = stderrTask.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                    throw new InvalidDataException($"Canonical local package script failed the PowerShell AST policy: {error}");
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                throw new InvalidDataException("PowerShell AST policy could not start; failing closed.", exception);
            }
        }

        // Link on a Compile item only names the file in the project tree; it
        // never decides where anything is packed or published. On other items
        // (None, Content, ...) Link sets the output path, so it stays checked.
        private static bool IsPublicationItemMetadata(string itemName, string metadataName) =>
            PublicationItemMetadata.Contains(metadataName)
            && !(string.Equals(itemName, "Compile", StringComparison.Ordinal)
                && string.Equals(metadataName, "Link", StringComparison.Ordinal));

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
                        IsPublicationItemMetadata(name, attribute.Name.LocalName)
                        && !string.Equals(attribute.Value, "false", StringComparison.OrdinalIgnoreCase))
                    || element.Elements().Any(child => IsPublicationItemMetadata(name, child.Name.LocalName));
                if (!hasPublicationMetadata) continue;
                foreach (var attribute in element.Attributes()) AssertMetadataText(path, attribute.Value);
                foreach (var child in element.Elements()) AssertMetadataText(path, child.Value);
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
            if (SampleIdentities.Any(identity => normalized.Contains(identity, StringComparison.OrdinalIgnoreCase))
                || normalized.Contains("copy-ready", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("supported sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("canonical sample", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("利用者コードの実例", StringComparison.Ordinal)
                || ContainsUnsafeLocalPath(normalized)
                || Regex.IsMatch(normalized,
                    @"(?i)(?:AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|npm_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9]{20,}|BEGIN\s+(?:RSA|OPENSSH|EC|PRIVATE)\s+KEY|(?:api[_-]?key|secret|password|token)\s*[:=]\s*[^\s<]{8,})",
                    RegexOptions.CultureInvariant))
                throw new InvalidDataException($"{source} contains internal-sample publication metadata.");
        }

        internal static void AssertPackageReadmeText(string source, string text)
        {
            // The package README may link to the canonical sample README;
            // every other sample identity/publication phrase remains banned.
            var sanitized = text
                .Replace("samples/Mosaica.Demo.Avalonia/README.md", "canonical-source-example", StringComparison.OrdinalIgnoreCase)
                .Replace("canonical sample", "canonical-source-example", StringComparison.OrdinalIgnoreCase)
                .Replace(@"C:\absolute\empty\directory", "canonical-empty-output-directory", StringComparison.OrdinalIgnoreCase)
                .Replace("C:/absolute/empty/directory", "canonical-empty-output-directory", StringComparison.OrdinalIgnoreCase);
            AssertMetadataText(source, sanitized);
            var normalized = Normalize(text);
            if (normalized.Contains("japan-20260806", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:/Users/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("C:\\Users\\", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(normalized, @"(?i)(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"{source} contains a fixture, absolute path, or digest.");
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

        internal static void AssertExternalDependencyMap(
            IReadOnlyDictionary<string, string> expected,
            IReadOnlyDictionary<string, string> actual,
            IReadOnlySet<string> privateBuildReferences)
        {
            if (privateBuildReferences.Any(actual.ContainsKey))
                throw new InvalidDataException("A private/build-only dependency leaked into the consumer map.");
            var expectedKeys = expected.Keys.Order(StringComparer.Ordinal).ToArray();
            var actualKeys = actual.Keys.Order(StringComparer.Ordinal).ToArray();
            if (!expectedKeys.SequenceEqual(actualKeys, StringComparer.Ordinal))
                throw new InvalidDataException($"External dependency IDs differ: expected {string.Join(",", expectedKeys)}, actual {string.Join(",", actualKeys)}");
            foreach (var key in expectedKeys)
            {
                if (!string.Equals(expected[key], actual[key], StringComparison.Ordinal))
                    throw new InvalidDataException($"External dependency version differs for {key}: expected {expected[key]}, actual {actual[key]}");
            }
        }

        internal static void AssertExactManifestIds(
            IEnumerable<string> packageIds,
            IEnumerable<string> manifestIds)
        {
            var expected = packageIds.Order(StringComparer.Ordinal).ToArray();
            var actual = manifestIds.Order(StringComparer.Ordinal).ToArray();
            if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                throw new InvalidDataException(
                    $"External dependency manifest IDs differ: expected {string.Join(",", expected)}, actual {string.Join(",", actual)}");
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

            if (source.Contains("<ProjectReference", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(source, @"(?m)\binternal\s", RegexOptions.CultureInvariant)
                || new[]
                {
                    "IMvtTileSource", "IStyleAssetResolver", "MapSourceBinding", "AttributionDeclarationInput",
                    "RequireResolved", "FileRandomAccessReader", "HttpRangeReader", "CreatePresentationAdapter",
                    "new MapModel(", "new MapViewport(", "model.StartAsync(", "model.DisposeAsync(",
                }.Any(token => source.Contains(token, StringComparison.Ordinal)))
                throw new InvalidDataException("Package-only consumer references an internal/repository contract.");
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
                    var rawName = entry.FullName;
                    if (!IsSafeArchiveEntryName(rawName))
                        throw new InvalidDataException($"Unsafe ZIP entry name: {rawName}");
                    var name = rawName;
                    if (!names.Add(name)) throw new InvalidDataException($"Duplicate ZIP entry: {name}");
                    if (name.Contains("Mosaica.Sample.Avalonia", StringComparison.OrdinalIgnoreCase)
                        || SampleIdentities.Any(identity => name.Contains(identity, StringComparison.OrdinalIgnoreCase))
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

        internal static void AssertSymbolArchiveClean(string archivePath)
        {
            try
            {
                using var archive = ZipFile.OpenRead(archivePath);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    var rawName = entry.FullName;
                    if (!IsSafeArchiveEntryName(rawName))
                        throw new InvalidDataException($"Unsafe ZIP entry name: {rawName}");
                    var name = rawName;
                    if (!names.Add(name)) throw new InvalidDataException($"Duplicate ZIP entry: {name}");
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
            Normalize(path).Contains("samples/Mosaica.Demo.Avalonia", StringComparison.OrdinalIgnoreCase)
            || Normalize(path).EndsWith("Mosaica.Demo.Avalonia.csproj", StringComparison.OrdinalIgnoreCase);

        internal static bool IsWithin(string parent, string candidate)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var parentPath = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidatePath = Path.GetFullPath(candidate);
            return candidatePath.StartsWith(parentPath, comparison);
        }

        internal static void DeleteExactProbeRoot(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), tempRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !Path.GetFileName(fullPath).StartsWith("mosaica-package-probe-", StringComparison.Ordinal))
                throw new InvalidDataException($"Probe ownership is not an exact temp-root child: {fullPath}");
            if (Directory.Exists(fullPath)) Directory.Delete(fullPath, recursive: true);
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
