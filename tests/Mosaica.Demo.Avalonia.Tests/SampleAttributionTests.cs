using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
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
    public void A7_ReadmeAndProjectStopCanonicalPublication()
    {
        var readme = File.ReadAllText(Repo("README.md"));
        Assert.DoesNotContain("正式 Avalonia サンプル", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet run --project samples/Mosaica.Demo.Avalonia", readme, StringComparison.Ordinal);
        Assert.Contains("canonical sampleではありません", readme, StringComparison.Ordinal);
        Assert.Contains("再配布や利用例へのコピーをしない", readme, StringComparison.Ordinal);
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
            .Any(static attribute => attribute is FixtureFactAttribute));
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
        var setter = constructor.GetParameters()[1];
        Assert.False(setter.HasDefaultValue);
        Assert.Equal(
            System.Reflection.NullabilityState.NotNull,
            new System.Reflection.NullabilityInfoContext().Create(setter).ReadState);
    }

    [Fact]
    public void A6_CommitIsAttributionFirstAndAttributionFaultPreventsSource()
    {
        var snapshot = SampleAttributionManifest.Parse(Encoding.UTF8.GetBytes(ValidManifest())).Snapshot;
        var options = new SampleOptions("style", "map", "source", 1, 2, 3,
            AttributionManifestPath: "manifest");
        var target = new CommitTarget();
        SampleMapResources.CommitCore(target, options, snapshot, null, null);
        Assert.Equal(new[] { "attribution", "center", "zoom", "source", "runtime", "diagnostics" }, target.Events);

        var throwing = new CommitTarget { ThrowAttribution = true };
        Assert.Throws<InvalidOperationException>(() =>
            SampleMapResources.CommitCore(throwing, options, snapshot, null, null));
        Assert.Equal(new[] { "attribution" }, throwing.Events);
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
        output += process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000));
        return (process.ExitCode, output);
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
}
