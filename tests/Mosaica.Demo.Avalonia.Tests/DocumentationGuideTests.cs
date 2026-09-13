using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Mosaica.Demo.Avalonia.Tests;

[Trait("Category", "P8Acceptance")]
public sealed class DocumentationGuideTests
{
    private static readonly string[] GuideFiles =
    [
        "README.md",
        "GETTING_STARTED.md",
        "AI_GUIDE.md",
        "PACKAGE_README.md",
        "PLATFORM_SUPPORT.md",
        "samples/Mosaica.Demo.Avalonia/README.md",
    ];

    private static readonly string[] RecipeIds = ["avalonia-local", "avalonia-remote", "headless", "overlay"];

    [Fact]
    public void A1_GuideNavigationAndCanonicalCompositionAreUnique()
    {
        var documents = ReadGuides();
        AssertNavigation(documents);

        var duplicate = documents.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);
        duplicate["GETTING_STARTED.md"] += "\n```csharp public-composition\nvar duplicate = true;\n```\n";
        Assert.Throws<InvalidDataException>(() => AssertNavigation(duplicate)); // M2

        var missingLink = documents.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);
        missingLink["README.md"] = missingLink["README.md"].Replace("(AI_GUIDE.md)", "(MISSING_AI_GUIDE.md)", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertNavigation(missingLink)); // M1/M12
    }

    [Fact]
    public void A2_PublicTypeAndMemberRegistriesResolveByReflection()
    {
        var gettingStarted = Read("GETTING_STARTED.md");
        AssertRegistries(gettingStarted);
        var aiGuide = Read("AI_GUIDE.md");
        var sample = Read("samples/Mosaica.Demo.Avalonia/README.md");
        AssertStyleIdentity(gettingStarted, aiGuide, sample);
        AssertCallerInputClosures(gettingStarted, aiGuide, sample);

        var differentStyleInstance = Read("samples/Mosaica.Demo.Avalonia/README.md").Replace(
            "var sourceBinding = PmTilesMapSourceBinding.Create(\n            source,\n            context.Style,",
            "var sourceBinding = PmTilesMapSourceBinding.Create(\n            source,\n            StyleCompiler.Compile(styleJson),",
            StringComparison.Ordinal);
        Assert.NotEqual(Read("samples/Mosaica.Demo.Avalonia/README.md"), differentStyleInstance);
        Assert.Throws<InvalidDataException>(() => AssertStyleIdentity(gettingStarted, Read("AI_GUIDE.md"), differentStyleInstance)); // single-style identity mutation

        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("Mosaica.UI.Avalonia.MapControl", "Mosaica.UI.Avalonia.MissingControl", StringComparison.Ordinal))); // M5a
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            InsertBeforeFence(gettingStarted, "mosaica-public-types", "avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MissingType"))); // M5b
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("CreatePresentationAdapter|Mosaica.Control.IMapPresentationAdapter", "MissingAdapter|Mosaica.Control.IMapPresentationAdapter", StringComparison.Ordinal))); // M5c
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("[[api:local-control-ctor]]", "[[api:unknown-member]]", StringComparison.Ordinal))); // M5d
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("CreatePresentationAdapter|Mosaica.Control.IMapPresentationAdapter", "CreatePresentationAdapter|System.String", StringComparison.Ordinal))); // M5e
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("local-reader-open|avalonia-local|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io.FileRandomAccessReader|static", "local-reader-open|avalonia-local|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io.FileRandomAccessReader|instance", StringComparison.Ordinal))); // M5f
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot\n", "", StringComparison.Ordinal))); // M13 signature dependency row deletion
        Assert.Throws<InvalidDataException>(() => AssertRegistries(
            gettingStarted.Replace("local-style-context-style|avalonia-local|Mosaica.Style|Mosaica.Style|", "local-style-context-style|avalonia-local|Mosaica.Rendering|Mosaica.Style|", StringComparison.Ordinal))); // M14 member package substitution
        foreach (var id in new[] { "headless-options-ctor", "overlay-marker-ctor", "overlay-polyline-ctor", "overlay-polygon-ctor" })
            Assert.Throws<InvalidDataException>(() => AssertRegistries(
                Regex.Replace(gettingStarted, $"(?m)^{Regex.Escape(id)}\\|[^\\r\\n]*\\r?\\n", string.Empty, RegexOptions.CultureInvariant))); // v5 constructor registry deletion
    }

    [Fact]
    public void A3_AiPromptsAreCompleteAndReferenceTheirOwnRecipes()
    {
        var guide = Read("AI_GUIDE.md");
        var gettingStarted = Read("GETTING_STARTED.md");
        AssertAiPrompts(guide, gettingStarted);
        AssertRecipeClosures(guide);
        AssertCallerInputClosures(gettingStarted, guide, Read("samples/Mosaica.Demo.Avalonia/README.md"));

        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("prepared IReadOnlyList<MapAssetBinding>", "MapAssetBinding.CreateCaller", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P1-1 caller binding closure mutation
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("HTTPS TileJSON URI", "TileJSON document", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2-1 URI/document boundary mutation
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("StyleBaseLocation value", "", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 source base-location deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("styleSourceId", "", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 source id deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("HeadlessAttributionOutput", "", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 headless options deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("MapMarker id/position coordinates/fillColor/diameter/anchor/isVisible/zIndex/optional strokeColor/strokeWidth", "", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 prepared overlay deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("resolver -> StyleRuntimeBinding", "resolver -> PmTilesMapSourceBinding.Create", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 resolver source-factory misrouting
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("caller styleSourceId, and prepared attributionInputs", "caller styleSourceId, and prepared assetBindings", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 local asset source-factory misrouting
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("sourceOptions, and prepared attributionInputs", "sourceOptions, and prepared assetBindings", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 remote asset source-factory misrouting
        var combinedOverlayAttribution = Read("samples/Mosaica.Demo.Avalonia/README.md").Replace(
            "prepared `MapOverlay` collectionとhit-test `ScreenPoint`/toleranceは、attributionとは無関係な独立caller inputです。",
            "prepared `MapOverlay` collectionとhit-test `ScreenPoint`/toleranceが欠けた場合も `AttributionPolicy.RequireResolved` が fail closed になります。",
            StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(gettingStarted, guide, combinedOverlayAttribution)); // P2 overlay/attribution misbinding
        var structuralAttributionMix = Read("samples/Mosaica.Demo.Avalonia/README.md").Replace(
            "layer に必要な asset bindingの欠落またはresource identity不一致は、`MapContent` constructorの構造検証で\n`ArgumentException`として先に拒否されます。",
            "layer に必要な asset bindingの欠落またはresource identity不一致は、`AttributionPolicy.RequireResolved`でfail closedになります。",
            StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(gettingStarted, guide, structuralAttributionMix)); // P2 structural/attribution boundary mix
        var policyStructuralMix = Read("samples/Mosaica.Demo.Avalonia/README.md").Replace(
            "source/style/asset bindingが構造的に揃っていても、attribution\ndeclaration/contributionがmissing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`\nにより`model.SetContent(content)`でfail closed（`InvalidOperationException`）になります。",
            "source/style/asset bindingが構造的に揃っていても、`MapContent` constructorで`ArgumentException`になります。",
            StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(gettingStarted, guide, policyStructuralMix)); // P2 policy/structural cause mix
        var obsoleteLaterAttribution = Read("samples/Mosaica.Demo.Avalonia/README.md").Replace(
            "必要な bindingの構造とresource identityは`MapContent` constructorで先に検証され、欠落または不一致なら\n`ArgumentException`になります。構造的bindingが存在するactive resourceでも、attribution declaration/contributionが\nmissing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`が\n`MapModel.SetContent`を拒否します。",
            "`AttributionPolicy.RequireResolved` により、active resource の宣言または binding が欠けた場合は fail\nclosed になります。",
            StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(gettingStarted, guide, obsoleteLaterAttribution)); // P2 obsolete later attribution mutation
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("running MapSnapshot with non-null Content and admitted attribution", "running MapSnapshot", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 running snapshot condition deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("HeadlessAttributionOutput (not None)", "HeadlessAttributionOutput", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 None prohibition deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("required when output includes BurnIntoImage; null allowed for AdjacentManifest-only", "optional", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 conditional text-options deletion
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("> 0 and <= 24 hours", "> 0 and <= 48 hours", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 timeout upper-bound widening
        Assert.Throws<InvalidDataException>(() => AssertCallerInputClosures(
            gettingStarted,
            guide.Replace("HeadlessAttributionOutput.None is forbidden", "HeadlessAttributionOutput is accepted", StringComparison.Ordinal),
            Read("samples/Mosaica.Demo.Avalonia/README.md"))); // P2 attribution condition deletion

        Assert.Throws<InvalidDataException>(() => AssertAiPrompts(
            guide.Replace("attribution: required", "attribution: optional", StringComparison.Ordinal), gettingStarted)); // M3
        Assert.Throws<InvalidDataException>(() => AssertAiPrompts(
            guide.Replace("do not add a repository ProjectReference", "add a repository ProjectReference", StringComparison.Ordinal), gettingStarted)); // M4
        Assert.Throws<InvalidDataException>(() => AssertAiPrompts(
            guide.Replace("[[api:local-control-ctor]]", "[[api:remote-control-ctor]]", StringComparison.Ordinal), gettingStarted)); // M5d recipe mismatch
        Assert.Throws<InvalidDataException>(() => AssertRecipeClosures(
            guide.Replace("[[api:local-style-binding-create]]", "", StringComparison.Ordinal))); // conversion seam deletion
        foreach (var id in new[] { "headless-options-ctor", "overlay-marker-ctor", "overlay-polyline-ctor", "overlay-polygon-ctor" })
            Assert.Throws<InvalidDataException>(() => AssertRecipeClosures(
                guide.Replace($"[[api:{id}]]", string.Empty, StringComparison.Ordinal))); // v5 constructor API-path deletion
    }

    [Fact]
    public void A4_OwnershipAndDisposalOrderAreExplicit()
    {
        var gettingStarted = Read("GETTING_STARTED.md");
        var aiGuide = Read("AI_GUIDE.md");
        AssertOwnership(gettingStarted, aiGuide);

        Assert.Throws<InvalidDataException>(() => AssertOwnership(
            gettingStarted.Replace("caller-owned sourceをDisposeAsyncし\n[[api:local-source-dispose]]、最後にreaderをDispose", "readerをDisposeし、最後にcaller-owned sourceをDisposeAsync", StringComparison.Ordinal), aiGuide)); // M6a/M6c
        Assert.Throws<InvalidDataException>(() => AssertOwnership(
            gettingStarted.Replace("rendererをDisposeし", "rendererはDispose不要で", StringComparison.Ordinal), aiGuide)); // M6b
        Assert.Throws<InvalidDataException>(() => AssertOwnership(
            gettingStarted.Replace("caller-owned `HttpClient`はownerが別途Disposeします", "libraryがHttpClientをDisposeします", StringComparison.Ordinal), aiGuide)); // remote HttpClient owner mutation
        Assert.Throws<InvalidDataException>(() => AssertOwnership(
            gettingStarted.Replace("Dispose対象ではありません", "Dispose対象です", StringComparison.Ordinal), aiGuide)); // remote source disposal mutation
        Assert.Throws<InvalidDataException>(() => AssertOwnership(
            gettingStarted.Replace("[[api:remote-tilejson-dispose]]", "", StringComparison.Ordinal), aiGuide)); // remote loader cleanup mutation
    }

    [Fact]
    public void A5_PlatformMatrixSeparatesEvidenceAndUnsupportedSurfaces()
    {
        var support = Read("PLATFORM_SUPPORT.md");
        AssertSupportMatrix(support);

        Assert.Throws<InvalidDataException>(() => AssertSupportMatrix(
            support.Replace("architecture proof only; public WPF API/package/sample is P10-1", "supported public WPF renderer", StringComparison.Ordinal))); // M7
        Assert.Throws<InvalidDataException>(() => AssertSupportMatrix(support + "\nNuGet.org published general release.\n")); // M8
        Assert.Throws<InvalidDataException>(() => AssertSupportMatrix(
            Regex.Replace(support, @"(?m)^\| blazor-hybrid \|.*\r?\n", string.Empty, RegexOptions.CultureInvariant))); // M11
    }

    [Fact]
    public void A6_EpoxySampleMapCoversSixResponsibilitiesWithoutCompatibilityClaim()
    {
        var guide = Read("AI_GUIDE.md");
        AssertEpoxyMap(guide);

        var removed = Regex.Replace(guide, @"(?ms)^## EpoxySample migration map\s+.*\z", string.Empty, RegexOptions.CultureInvariant);
        Assert.Throws<InvalidDataException>(() => AssertEpoxyMap(removed)); // M9
    }

    [Fact]
    public void A7_GuidesKeepInputsGenericAndAttributionCallerOwned()
    {
        var documents = ReadGuides();
        AssertGenericInputs(documents);

        var leaked = documents.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);
        leaked["GETTING_STARTED.md"] += "\njapan-private.pmtiles\n";
        Assert.Throws<InvalidDataException>(() => AssertGenericInputs(leaked)); // M10
    }

    [Fact]
    public void A8_MarkdownIsUtf8LfClosedAndInternallyLinked()
    {
        var documents = ReadGuides();
        AssertMarkdown(documents);

        var broken = documents.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);
        broken["README.md"] = broken["README.md"].Replace("(GETTING_STARTED.md)", "(missing-guide.md)", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AssertMarkdown(broken)); // M12
    }

    private static void AssertNavigation(IReadOnlyDictionary<string, string> documents)
    {
        foreach (var target in new[] { "GETTING_STARTED.md", "AI_GUIDE.md", "samples/Mosaica.Demo.Avalonia/README.md", "PLATFORM_SUPPORT.md" })
            Require(documents["README.md"].Contains($"({target})", StringComparison.Ordinal), $"README link missing: {target}");
        foreach (var target in new[] { "GETTING_STARTED.md", "AI_GUIDE.md", "samples/Mosaica.Demo.Avalonia/README.md", "PLATFORM_SUPPORT.md" })
            Require(documents["PACKAGE_README.md"].Contains("/" + target + ")", StringComparison.Ordinal), $"Package README link missing: {target}");
        foreach (var target in new[] { "../../GETTING_STARTED.md", "../../AI_GUIDE.md", "../../PLATFORM_SUPPORT.md" })
            Require(documents["samples/Mosaica.Demo.Avalonia/README.md"].Contains($"({target})", StringComparison.Ordinal), $"Sample README link missing: {target}");

        var compositions = documents.Sum(static item => ExtractBlocks(item.Value).Count(static block => block.Info.Trim() == "csharp public-composition"));
        Require(compositions == 1, $"Expected one public composition block, found {compositions}.");
        Require(ExtractBlocks(documents["samples/Mosaica.Demo.Avalonia/README.md"]).Count(static block => block.Info.Trim() == "csharp public-composition") == 1,
            "The canonical composition must live in the sample README.");
    }

    private static void AssertRegistries(string text)
    {
        var typesBlock = AssertOneBlock(text, "text mosaica-public-types");
        var membersBlock = AssertOneBlock(text, "text mosaica-public-members");
        var types = ParseRows(typesBlock, 4).Select(static fields => new TypeRow(fields[0], fields[1], fields[2], fields[3])).ToArray();
        var members = ParseRows(membersBlock, 10).Select(static fields => new MemberRow(fields)).ToArray();
        Require(types.Length > 0 && members.Length > 0, "Registries must not be empty.");
        Require(types.Select(static row => (row.Recipe, row.Type)).Distinct().Count() == types.Length, "Duplicate public type row.");
        Require(members.Select(static row => row.Id).Distinct(StringComparer.Ordinal).Count() == members.Length, "Duplicate member id.");

        var assemblies = types.Select(static row => row.Assembly).Concat(members.Select(static row => row.Assembly))
            .Distinct(StringComparer.Ordinal).ToDictionary(static name => name, LoadAssembly, StringComparer.Ordinal);
        var allowedPackages = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["avalonia-local"] = ["Mosaica.UI.Avalonia", "Mosaica.Control", "Mosaica.Control.PmTiles", "Mosaica.PmTiles", "Mosaica.PmTiles.Io", "Mosaica.Style", "Mosaica.Rendering", "Mosaica.Core"],
            ["avalonia-remote"] = ["Mosaica.UI.Avalonia", "Mosaica.Control", "Mosaica.Control.Http", "Mosaica.Style", "Mosaica.Style.Http", "Mosaica.Rendering", "Mosaica.Core.Http"],
            ["headless"] = ["Mosaica.Hosting.Skia", "Mosaica.Control", "Mosaica.Style", "Mosaica.Rendering", "Mosaica.Core"],
            ["overlay"] = ["Mosaica.Control", "Mosaica.Style", "Mosaica.Rendering", "Mosaica.Core"],
        };
        foreach (var row in types)
        {
            Require(RecipeIds.Contains(row.Recipe, StringComparer.Ordinal), $"Unknown recipe {row.Recipe}.");
            Require(row.Package == row.Assembly, $"Package/assembly mismatch for {row.Type}.");
            Require(allowedPackages[row.Recipe].Contains(row.Package, StringComparer.Ordinal), $"Package {row.Package} is not allowed for {row.Recipe}.");
            var type = assemblies[row.Assembly].GetType(row.Type, throwOnError: false, ignoreCase: false);
            Require(type is { IsPublic: true } || type is { IsNestedPublic: true }, $"Public type not found: {row.Type}.");
        }
        foreach (var required in new[]
        {
            "Mosaica.UI.Avalonia.MapControl", "Mosaica.Control.MapModel", "Mosaica.Control.MapContent",
            "Mosaica.Control.MapCamera", "Mosaica.Control.MapViewport", "Mosaica.Control.PmTiles.PmTilesMapSourceBinding",
            "Mosaica.PmTiles.PmTilesTileSource", "Mosaica.PmTiles.Io.FileRandomAccessReader",
        })
            Require(types.Any(row => row.Recipe == "avalonia-local" && row.Type == required), $"Required local public type missing: {required}.");

        foreach (var recipe in RecipeIds)
        {
            var section = Section(text, $"## Recipe: {recipe}");
            Require(section.Contains("Root package", StringComparison.Ordinal), $"{recipe} root package is missing.");
            Require(section.Contains("caller-owned", StringComparison.Ordinal), $"{recipe} ownership is missing.");
            Require(section.Contains("attribution", StringComparison.Ordinal), $"{recipe} attribution is missing.");
            Require(section.Contains("build/test/run", StringComparison.Ordinal), $"{recipe} verification is missing.");
        }

        foreach (var row in members)
        {
            Require(Regex.IsMatch(row.Id, @"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant), $"Unstable member id: {row.Id}.");
            Require(types.Any(type => type.Recipe == row.Recipe && type.Type == row.DeclaringType), $"Declaring type is not registered for {row.Id}.");
            var declaringRow = types.Single(type => type.Recipe == row.Recipe && type.Type == row.DeclaringType);
            Require(row.Package == declaringRow.Package && row.Assembly == declaringRow.Assembly,
                $"Member package/assembly must match declaring type for {row.Id}.");
            Require(allowedPackages[row.Recipe].Contains(row.Package, StringComparer.Ordinal), $"Member package {row.Package} is not allowed for {row.Recipe}.");
            var type = assemblies[row.Assembly].GetType(row.DeclaringType, throwOnError: false, ignoreCase: false)
                ?? throw new InvalidDataException($"Declaring type not found for {row.Id}.");
            var parameters = row.Parameters == "-" ? [] : SplitTypeList(row.Parameters);
            var candidates = row.Kind switch
            {
                "constructor" => type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Cast<MethodBase>(),
                "method" => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Where(method => method.Name == row.Name),
                "property-get" => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                    .Where(property => property.Name == row.Name && property.GetMethod is not null).Select(static property => property.GetMethod!),
                _ => throw new InvalidDataException($"Unknown member kind {row.Kind} for {row.Id}."),
            };
            var match = candidates.SingleOrDefault(candidate =>
                (candidate.IsStatic ? "static" : "instance") == row.Invocation &&
                candidate.GetParameters().Select(static parameter => FormatType(parameter.ParameterType)).SequenceEqual(parameters, StringComparer.Ordinal) &&
                (candidate is ConstructorInfo ? "-" : FormatType(((MethodInfo)candidate).ReturnType)) == row.ReturnType);
            var resolved = match ?? throw new InvalidDataException($"Public member signature not found: {row.Id}.");
            var signatureTypes = new List<Type>();
            if (resolved is MethodInfo methodInfo)
                signatureTypes.Add(methodInfo.ReturnType);
            signatureTypes.AddRange(resolved.GetParameters().Select(static parameter => parameter.ParameterType));
            foreach (var dependency in signatureTypes.SelectMany(EnumerateMosaicaTypes))
                Require(types.Any(typeRow => typeRow.Recipe == row.Recipe && typeRow.Type == FormatType(dependency)),
                    $"Signature dependency {FormatType(dependency)} is not registered for {row.Id}.");
        }

        var byId = members.ToDictionary(static row => row.Id, StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(text, @"\[\[api:(?<id>[a-z0-9-]+)\]\]", RegexOptions.CultureInvariant))
        {
            var id = match.Groups["id"].Value;
            Require(byId.ContainsKey(id), $"Unknown API reference {id}.");
            var recipe = RecipeIds.SingleOrDefault(candidate => Section(text, $"## Recipe: {candidate}").Contains(match.Value, StringComparison.Ordinal));
            Require(recipe is not null && byId[id].Recipe == recipe, $"API reference {id} is outside its recipe.");
        }
    }

    private static void AssertAiPrompts(string guide, string gettingStarted)
    {
        var prompts = ExtractBlocks(guide).Where(static block => block.Info.Trim() == "text ai-prompt").Select(static block => block.Body).ToArray();
        Require(prompts.Length == 4, $"Expected four AI prompts, found {prompts.Length}.");
        var members = ParseRows(AssertOneBlock(gettingStarted, "text mosaica-public-members"), 10)
            .ToDictionary(static fields => fields[0], static fields => fields[1], StringComparer.Ordinal);
        foreach (var recipe in RecipeIds)
        {
            var prompt = prompts.SingleOrDefault(value => value.Contains($"recipe-id: {recipe}\n", StringComparison.Ordinal))
                ?? throw new InvalidDataException($"Missing prompt {recipe}.");
            foreach (var field in new[] { "target:", "root-package:", "public-api-only:", "caller-owned-inputs:", "attribution:", "lifecycle:", "verification:", "unsupported:" })
                Require(Regex.IsMatch(prompt, $@"(?m)^{Regex.Escape(field)} .+$", RegexOptions.CultureInvariant), $"{recipe} missing {field}");
            Require(prompt.Contains("attribution: required", StringComparison.Ordinal), $"{recipe} attribution must be required.");
            Require(prompt.Contains("do not add a repository ProjectReference", StringComparison.Ordinal), $"{recipe} must reject ProjectReference.");
            Require(!Regex.IsMatch(prompt, @"https?://|[A-Za-z]:\\Users\\|/home/|japan-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), $"{recipe} contains a hard-coded input.");
            foreach (Match reference in Regex.Matches(prompt, @"\[\[api:(?<id>[a-z0-9-]+)\]\]", RegexOptions.CultureInvariant))
                Require(members.TryGetValue(reference.Groups["id"].Value, out var owner) && owner == recipe, $"Prompt {recipe} uses foreign API id.");
        }
    }

    private static void AssertRecipeClosures(string guide)
    {
        var prompts = ExtractBlocks(guide).Where(static block => block.Info.Trim() == "text ai-prompt")
            .ToDictionary(block => Regex.Match(block.Body, @"(?m)^recipe-id: (?<id>[^\r\n]+)$").Groups["id"].Value,
                block => block.Body, StringComparer.Ordinal);
        var required = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["avalonia-local"] = ["local-base-location-ctor", "local-style-context-load", "local-style-context-style", "local-style-binding-create", "local-runtime-binding-ctor", "local-reader-open", "local-source-open", "local-binding-create", "local-control-ctor", "local-control-adapter", "local-content-ctor", "local-model-ctor", "local-model-content", "local-model-start", "local-model-dispose", "local-control-dispose", "local-source-dispose", "local-reader-dispose"],
            ["avalonia-remote"] = ["remote-base-location-ctor", "remote-style-context-load", "remote-style-context-style", "remote-style-binding-create", "remote-runtime-binding-ctor", "remote-tilejson-loader-ctor", "remote-tilejson-load", "remote-binding-create", "remote-bound-binding", "remote-content-ctor", "remote-control-ctor", "remote-control-adapter", "remote-model-ctor", "remote-model-content", "remote-model-start", "remote-model-dispose", "remote-control-dispose", "remote-tilejson-dispose"],
            ["headless"] = ["headless-options-ctor", "headless-renderer-ctor", "headless-render", "headless-image-bytes", "headless-is-complete", "headless-renderer-dispose"],
            ["overlay"] = ["overlay-marker-ctor", "overlay-polyline-ctor", "overlay-polygon-ctor", "overlay-replace", "overlay-snapshot", "overlay-hit-test"],
        };
        foreach (var (recipe, ids) in required)
        {
            if (!prompts.TryGetValue(recipe, out var prompt))
                throw new InvalidDataException($"No prompt body for closure recipe {recipe}.");
            foreach (var id in ids)
                Require(prompt.Contains($"[[api:{id}]]", StringComparison.Ordinal), $"Closure {recipe} is missing API {id}.");

            var actual = Regex.Matches(prompt, @"\[\[api:(?<id>[a-z0-9-]+)\]\]", RegexOptions.CultureInvariant)
                .Select(match => match.Groups["id"].Value)
                .ToArray();
            Require(actual.SequenceEqual(ids, StringComparer.Ordinal),
                $"Closure {recipe} must contain exactly the ordered API path; found {string.Join(",", actual)}.");
        }
    }

    private static void AssertCallerInputClosures(string gettingStarted, string aiGuide, string sample)
    {
        var requiredInputs = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["avalonia-local"] = ["raw Style JSON", "StyleBaseLocation value", "PMTiles path", "archive id", "styleSourceId", "CancellationToken", "initial MapCamera/MapViewport", "IStyleAssetResolver", "prepared IReadOnlyList<MapAssetBinding>", "prepared IReadOnlyList<AttributionDeclarationInput>"],
            ["avalonia-remote"] = ["HTTPS TileJSON URI", "HttpClient", "raw Style JSON", "StyleBaseLocation value", "styleSourceId", "HttpMvtTileSourceOptions sourceOptions", "LoadAsync CancellationToken", "initial MapCamera/MapViewport", "IStyleAssetResolver", "prepared IReadOnlyList<MapAssetBinding>", "prepared IReadOnlyList<AttributionDeclarationInput>"],
            ["headless"] = ["HeadlessAttributionOutput (not None)", "HeadlessFrameReadiness", "positive timeout > 0 and <= 24 hours", "optional HeadlessAttributionTextOptions (required when output includes BurnIntoImage; null allowed for AdjacentManifest-only)", "running MapSnapshot with non-null Content and admitted attribution", "RenderAsync CancellationToken"],
            ["overlay"] = ["existing running MapModel", "MapMarker id/position coordinates/fillColor/diameter/anchor/isVisible/zIndex/optional strokeColor/strokeWidth", "MapPolyline id/point coordinates/color/width/opacity/lineJoin/lineCap/isVisible/zIndex", "MapPolygon id/exterior coordinates/holes/fillColor/fillOpacity/optional outlineColor/outlineWidth/outlineOpacity/outlineJoin/isVisible/zIndex", "hit-test ScreenPoint/tolerance"],
        };
        var requiredMappings = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["avalonia-local"] = ["StyleBaseLocation value -> StyleBaseLocation", "PMTiles path -> FileRandomAccessReader.Open", "archive id and CancellationToken -> PmTilesTileSource.OpenAsync", "styleSourceId and attributionInputs -> PmTilesMapSourceBinding.Create/MapStyleBinding.Create", "resolver -> StyleRuntimeBinding", "assetBindings -> MapContent", "camera/viewport -> MapModel", "CancellationToken -> MapModel.StartAsync"],
            ["avalonia-remote"] = ["StyleBaseLocation value -> StyleBaseLocation", "LoadAsync CancellationToken -> TileJsonLoader.LoadAsync", "styleSourceId, sourceOptions, HttpClient, and document -> TileJsonMapSourceBinding.Create", "resolver -> StyleRuntimeBinding", "assetBindings -> MapContent", "attributionInputs -> MapStyleBinding.Create/TileJsonMapSourceBinding.Create", "camera/viewport -> MapModel", "LoadAsync CancellationToken -> MapModel.StartAsync"],
            ["headless"] = ["HeadlessAttributionOutput, HeadlessFrameReadiness, timeout, and optional HeadlessAttributionTextOptions -> HeadlessRenderOptions constructor", "MapSnapshot and HeadlessRenderOptions -> HeadlessMapRenderer.RenderAsync", "CancellationToken -> RenderAsync"],
            ["overlay"] = ["MapMarker constructor -> MapOverlay", "MapPolyline constructor -> MapOverlay", "MapPolygon constructor -> MapOverlay", "constructed overlays -> IReadOnlyList<MapOverlay> -> MapModel.ReplaceOverlays", "running MapModel -> ReplaceOverlays/Snapshot/HitTest", "ScreenPoint and tolerance -> MapSnapshot.HitTest"],
        };
        var forbiddenInputs = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["avalonia-local"] = ["MapAssetBinding.CreateCaller", "raw attribution manifest"],
            ["avalonia-remote"] = ["MapAssetBinding.CreateCaller", "TileJSON document", "raw attribution manifest"],
            ["headless"] = ["AttributionDeclarationInput", "caller-owned attribution declarations"],
            ["overlay"] = [],
        };

        foreach (var recipe in RecipeIds)
        {
            var section = Section(gettingStarted, $"## Recipe: {recipe}");
            var prompt = PromptBody(aiGuide, recipe);
            var sectionInputs = CallerInputField(section, recipe);
            var promptInputs = CallerInputField(prompt, recipe);
            Require(string.Equals(sectionInputs, promptInputs, StringComparison.Ordinal),
                $"{recipe} caller-owned-inputs must match between Getting Started and AI guide.");
            foreach (var required in requiredInputs[recipe])
            {
                Require(sectionInputs.Contains(required, StringComparison.Ordinal), $"{recipe} input is missing {required}.");
                Require(promptInputs.Contains(required, StringComparison.Ordinal), $"{recipe} prompt input is missing {required}.");
            }

            var sectionMapping = ConsumerMappingField(section, recipe);
            var promptMapping = ConsumerMappingField(prompt, recipe);
            Require(string.Equals(sectionMapping, promptMapping, StringComparison.Ordinal),
                $"{recipe} consumer mapping must match between Getting Started and AI guide.");
            foreach (var required in requiredMappings[recipe])
            {
                Require(sectionMapping.Contains(required, StringComparison.Ordinal), $"{recipe} mapping is missing {required}.");
                Require(promptMapping.Contains(required, StringComparison.Ordinal), $"{recipe} prompt mapping is missing {required}.");
            }
            foreach (var forbidden in forbiddenInputs[recipe])
            {
                Require(!sectionInputs.Contains(forbidden, StringComparison.Ordinal), $"{recipe} input must not contain {forbidden}.");
                Require(!promptInputs.Contains(forbidden, StringComparison.Ordinal), $"{recipe} prompt input must not contain {forbidden}.");
            }
            if (recipe == "headless")
            {
                foreach (var condition in new[]
                {
                    "HeadlessAttributionOutput.None is forbidden",
                    "timeout must be > 0 and <= 24 hours",
                    "BurnIntoImage requires non-null HeadlessAttributionTextOptions",
                    "AdjacentManifest-only allows null",
                    "running MapSnapshot must retain admitted attribution",
                })
                {
                    Require(section.Contains(condition, StringComparison.Ordinal), $"headless attribution condition is missing {condition}.");
                    Require(prompt.Contains(condition, StringComparison.Ordinal), $"headless prompt attribution condition is missing {condition}.");
                }
                var promptComposition = FieldLine(prompt, "composition:", recipe);
                foreach (var condition in new[]
                {
                    "reject None",
                    "positive timeout > 0 and <= 24 hours",
                    "required for BurnIntoImage and nullable for AdjacentManifest-only",
                    "running caller MapSnapshot with non-null Content and admitted attribution",
                })
                    Require(promptComposition.Contains(condition, StringComparison.Ordinal), $"headless composition condition is missing {condition}.");
            }
        }

        var localPromptComposition = FieldLine(PromptBody(aiGuide, "avalonia-local"), "composition:", "avalonia-local");
        var localBindingStart = localPromptComposition.IndexOf("create the sole PMTiles source binding", StringComparison.Ordinal);
        var localBindingEnd = localPromptComposition.IndexOf("; create MapControl", StringComparison.Ordinal);
        Require(localBindingStart >= 0 && localBindingEnd > localBindingStart,
            "Local source binding composition segment is missing.");
        var localBinding = localPromptComposition[localBindingStart..localBindingEnd];
        Require(localBinding.Contains("caller styleSourceId, and prepared attributionInputs", StringComparison.Ordinal),
            "Local source binding must receive only its real source/style/attribution arguments.");
        Require(!localBinding.Contains("resolver", StringComparison.Ordinal)
            && !localBinding.Contains("assetBindings", StringComparison.Ordinal),
            "Local resolver must not be routed into the PMTiles source factory.");
        var remotePromptComposition = FieldLine(PromptBody(aiGuide, "avalonia-remote"), "composition:", "avalonia-remote");
        var remoteBindingStart = remotePromptComposition.IndexOf("create the sole TileJSON source binding", StringComparison.Ordinal);
        var remoteBindingEnd = remotePromptComposition.IndexOf("; read its public Binding", StringComparison.Ordinal);
        Require(remoteBindingStart >= 0 && remoteBindingEnd > remoteBindingStart,
            "Remote source binding composition segment is missing.");
        var remoteBinding = remotePromptComposition[remoteBindingStart..remoteBindingEnd];
        Require(remoteBinding.Contains("sourceOptions, and prepared attributionInputs", StringComparison.Ordinal),
            "Remote source binding must receive only its real source/style/options/attribution arguments.");
        Require(!remoteBinding.Contains("assetBindings", StringComparison.Ordinal)
            && !remoteBinding.Contains("resolver", StringComparison.Ordinal),
            "Remote asset bindings must not be routed into the TileJSON source factory.");

        var composition = ExtractBlocks(sample).Single(block => block.Info.Trim() == "csharp public-composition").Body;
        Require(composition.Contains("IStyleAssetResolver assetResolver", StringComparison.Ordinal),
            "Canonical sample must accept the caller asset resolver.");
        Require(composition.Contains("IReadOnlyList<MapAssetBinding> assetBindings", StringComparison.Ordinal),
            "Canonical sample must accept prepared asset bindings.");
        Require(composition.Contains("IReadOnlyList<AttributionDeclarationInput> attributionInputs", StringComparison.Ordinal),
            "Canonical sample must accept prepared attribution declarations.");
        Require(composition.Contains("IReadOnlyList<MapOverlay> overlays", StringComparison.Ordinal),
            "Canonical sample must accept prepared overlays.");
        Require(composition.Contains("ScreenPoint hitTestPoint", StringComparison.Ordinal),
            "Canonical sample must accept a caller hit-test point.");
        Require(sample.Contains("layer に必要な asset bindingの欠落またはresource identity不一致は、`MapContent` constructorの構造検証で\n`ArgumentException`として先に拒否されます。", StringComparison.Ordinal),
            "Canonical sample must separate structural asset validation and its ArgumentException.");
        Require(sample.Contains("source/style/asset bindingが構造的に揃っていても、attribution\ndeclaration/contributionがmissing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`\nにより`model.SetContent(content)`でfail closed（`InvalidOperationException`）になります。", StringComparison.Ordinal),
            "Canonical sample must separate unresolved attribution and SetContent fail-closed behavior.");
        Require(sample.Contains("必要な bindingの構造とresource identityは`MapContent` constructorで先に検証され、欠落または不一致なら\n`ArgumentException`になります。", StringComparison.Ordinal),
            "Canonical sample attribution section must preserve structural validation boundary.");
        Require(sample.Contains("構造的bindingが存在するactive resourceでも、attribution declaration/contributionが\nmissing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`が\n`MapModel.SetContent`を拒否します。", StringComparison.Ordinal),
            "Canonical sample attribution section must preserve RequireResolved boundary.");
        Require(!sample.Contains("`AttributionPolicy.RequireResolved` により、active resource の宣言または binding が欠けた場合は fail\nclosed になります。", StringComparison.Ordinal),
            "Canonical sample must not retain the obsolete declaration-or-binding attribution explanation.");
        Require(sample.Contains("prepared `MapOverlay` collectionとhit-test `ScreenPoint`/toleranceは、attributionとは無関係な独立caller inputです。", StringComparison.Ordinal),
            "Canonical sample must separate overlays and hit testing from attribution.");
        var contentConstructor = composition.IndexOf("new MapContent(", StringComparison.Ordinal);
        var setContent = composition.IndexOf("model.SetContent(content)", StringComparison.Ordinal);
        Require(contentConstructor >= 0 && setContent > contentConstructor,
            "Canonical sample must construct MapContent before calling MapModel.SetContent.");
        Require(!composition.Contains("MapAssetBinding.CreateCaller", StringComparison.Ordinal),
            "Canonical sample must not require MapAssetBinding.CreateCaller.");
        Require(!composition.Contains("Uri attributionUri", StringComparison.Ordinal),
            "Canonical sample must not compose attribution from a raw URI.");
        Require(!composition.Contains("new AttributionDeclarationInput(", StringComparison.Ordinal),
            "Canonical sample must not compose raw attribution declarations.");
    }

    private static string PromptBody(string aiGuide, string recipe) => ExtractBlocks(aiGuide)
        .Single(block => block.Info.Trim() == "text ai-prompt" && block.Body.Contains($"recipe-id: {recipe}\n", StringComparison.Ordinal))
        .Body;

    private static string CallerInputField(string prompt, string recipe)
    {
        var match = Regex.Match(prompt, @"(?m)^caller-owned-inputs: (?<value>[^\r\n]+)$", RegexOptions.CultureInvariant);
        Require(match.Success, $"{recipe} caller-owned-inputs field is missing.");
        return match.Groups["value"].Value;
    }

    private static string ConsumerMappingField(string text, string recipe)
    {
        var match = Regex.Match(text, @"(?m)^consumer-mapping: (?<value>[^\r\n]+)$", RegexOptions.CultureInvariant);
        Require(match.Success, $"{recipe} consumer-mapping field is missing.");
        return match.Groups["value"].Value;
    }

    private static string FieldLine(string text, string field, string recipe)
    {
        var match = Regex.Match(text, $@"(?m)^{Regex.Escape(field)} (?<value>[^\r\n]+)$", RegexOptions.CultureInvariant);
        Require(match.Success, $"{recipe} {field} field is missing.");
        return match.Groups["value"].Value;
    }

    private static void AssertStyleIdentity(string gettingStarted, string aiGuide, string sample)
    {
        foreach (var (recipe, styleId, binding) in new[]
        {
            ("avalonia-local", "local-style-context-style", "PmTilesMapSourceBinding"),
            ("avalonia-remote", "remote-style-context-style", "TileJsonMapSourceBinding"),
        })
        {
            var section = Section(gettingStarted, $"## Recipe: {recipe}");
            Require(CountOrdinal(section, "StyleDocumentContext.Load") == 1, $"{recipe} must load StyleDocumentContext exactly once.");
            Require(section.Contains("context.Style", StringComparison.Ordinal), $"{recipe} must retain context.Style.");
            Require(section.Contains($"[[api:{styleId}]]", StringComparison.Ordinal), $"{recipe} must register the Style getter.");
            Require(section.Contains("MapStyleBinding.Create", StringComparison.Ordinal), $"{recipe} must bind the context style.");
            Require(section.Contains(binding, StringComparison.Ordinal), $"{recipe} must use its single source binding.");
            Require(!section.Contains("StyleCompiler.Compile", StringComparison.Ordinal), $"{recipe} must not compile a second style instance.");
        }

        foreach (var recipe in new[] { "avalonia-local", "avalonia-remote" })
        {
            var prompt = ExtractBlocks(aiGuide)
                .Single(block => block.Info.Trim() == "text ai-prompt" && block.Body.Contains($"recipe-id: {recipe}\n", StringComparison.Ordinal))
                .Body;
            Require(CountOrdinal(prompt, "StyleDocumentContext") == 1, $"{recipe} prompt must have one context load path.");
            Require(prompt.Contains("context.Style", StringComparison.Ordinal), $"{recipe} prompt must pass context.Style.");
            Require(!prompt.Contains("StyleCompiler", StringComparison.Ordinal), $"{recipe} prompt must not call StyleCompiler.");
        }

        var composition = ExtractBlocks(sample).Single(block => block.Info.Trim() == "csharp public-composition").Body;
        Require(CountOrdinal(composition, "StyleDocumentContext.Load") == 1, "Canonical sample must have one style load path.");
        Require(CountOrdinal(composition, "context.Style") >= 2, "Canonical sample must pass one context.Style to every style-bearing binding.");
        Require(composition.Contains("PmTilesMapSourceBinding.Create", StringComparison.Ordinal), "Canonical sample must use the PMTiles binding path.");
        Require(composition.Contains("MapStyleBinding.Create(\n            context.Style", StringComparison.Ordinal), "Canonical sample must use context.Style for style binding.");
        Require(composition.Contains("PmTilesMapSourceBinding.Create(\n            source,\n            context.Style", StringComparison.Ordinal), "Canonical sample must use context.Style for source binding.");
        Require(!composition.Contains("StyleCompiler.Compile", StringComparison.Ordinal), "Canonical sample must not compile a second style instance.");
    }

    private static void AssertOwnership(string gettingStarted, string aiGuide)
    {
        var entrances = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["README.md"] = Read("README.md"),
            ["GETTING_STARTED.md"] = gettingStarted,
            ["AI_GUIDE.md"] = aiGuide,
            ["PACKAGE_README.md"] = Read("PACKAGE_README.md"),
            ["samples/Mosaica.Demo.Avalonia/README.md"] = Read("samples/Mosaica.Demo.Avalonia/README.md"),
        };
        foreach (var entrance in entrances)
            Require(entrance.Value.Contains("attribution", StringComparison.OrdinalIgnoreCase) || entrance.Value.Contains("帰属", StringComparison.Ordinal),
                $"Attribution responsibility missing from {entrance.Key}.");
        var local = Section(gettingStarted, "## Recipe: avalonia-local");
        Require(InOrder(local, "[[api:local-model-dispose]]", "[[api:local-control-dispose]]", "[[api:local-source-dispose]]", "[[api:local-reader-dispose]]"),
            "Local disposal order must be model, control, source, reader.");
        Require(local.Contains("sourceがreaderを\n所有またはDisposeすると仮定してはいけません", StringComparison.Ordinal), "Reader ownership must be explicit.");
        var headless = Section(gettingStarted, "## Recipe: headless");
        Require(headless.Contains("rendererをDisposeし", StringComparison.Ordinal), "Headless renderer disposal is missing.");
        Require(headless.Contains("managed resultでありDispose不要", StringComparison.Ordinal), "Managed headless results must not be disposed.");
        Require(aiGuide.Contains("never assume source owns reader", StringComparison.Ordinal), "AI guide must preserve reader ownership.");
        Require(aiGuide.Contains("HeadlessRenderResult and its defensive-copy ImageBytes are managed results and must not be disposed", StringComparison.Ordinal),
            "AI guide must preserve managed result ownership.");

        var remote = Section(gettingStarted, "## Recipe: avalonia-remote");
        Require(InOrder(remote, "[[api:remote-model-dispose]]", "[[api:remote-control-dispose]]", "[[api:remote-tilejson-dispose]]"),
            "Remote disposal must end model, control, then TileJsonLoader.");
        Require(remote.Contains("caller-owned `HttpClient`はownerが別途Dispose", StringComparison.Ordinal),
            "Remote HttpClient ownership must remain with the caller.");
        Require(remote.Contains("TileJsonBoundSource.Source` (`HttpMvtTileSource`)はHttpClientを所有せず、Dispose対象ではありません", StringComparison.Ordinal),
            "Remote TileJson source must not be treated as disposable.");
        Require(aiGuide.Contains("caller HttpClient as caller-owned and do not dispose TileJsonBoundSource.Source/HttpMvtTileSource", StringComparison.Ordinal),
            "AI guide must separate loader and HttpClient/source lifetimes.");
    }

    private static void AssertSupportMatrix(string support)
    {
        foreach (var id in new[] { "avalonia-windows", "headless-windows", "wpf-windows", "avalonia-macos", "avalonia-linux", "avalonia-ios", "avalonia-android", "blazor-wasm-control", "blazor-hybrid", "unity-managed", "kitty-terminal", "cli-static-image" })
            Require(Regex.Matches(support, $@"(?m)^\| {Regex.Escape(id)} \|").Count == 1, $"Support row missing or duplicated: {id}.");
        var wpf = Regex.Match(support, @"(?m)^\| wpf-windows \|.*$").Value;
        Require(wpf.Contains("architecture proof", StringComparison.OrdinalIgnoreCase) && !wpf.Contains("supported public", StringComparison.OrdinalIgnoreCase), "WPF must remain proof-only.");
        var wasm = Regex.Match(support, @"(?m)^\| blazor-wasm-control \|.*$").Value;
        Require(wasm.Contains("does not include Skia rendering", StringComparison.Ordinal), "WASM must not imply renderer support.");
        Require(support.Contains("local release candidate only", StringComparison.Ordinal), "Local RC boundary is missing.");
        Require(!support.Contains("NuGet.org published", StringComparison.OrdinalIgnoreCase), "Publication is not approved.");
        var readme = Read("README.md");
        Require(readme.Contains("Avalonia Windows", StringComparison.Ordinal) && readme.Contains("Windows上のin-process headless image", StringComparison.Ordinal),
            "README positive support claims must remain on evidenced Windows surfaces.");
        Require(readme.Contains("macOS/Linux/mobile/WASM/Hybrid/Unity/Kitty/CLIへ読み替えません", StringComparison.Ordinal),
            "README unsupported boundary is broader than the support matrix.");
    }

    private static void AssertEpoxyMap(string guide)
    {
        var section = Section(guide, "## EpoxySample migration map");
        foreach (var token in new[] { "MainWindow.xaml", "MainWindowViewModel.cs", "MapRenderBehavior.cs", "MapDataService.cs", "MapRenderData.cs", "MapViewportMath" })
            Require(section.Contains(token, StringComparison.Ordinal), $"Epoxy responsibility missing: {token}.");
        Require(section.Contains("responsibility map, not source/API compatibility", StringComparison.Ordinal), "Compatibility disclaimer missing.");
        Require(section.Split('\n').Count(static line => line.StartsWith("| `", StringComparison.Ordinal)) == 6, "Expected six Epoxy responsibility rows.");
    }

    private static void AssertGenericInputs(IReadOnlyDictionary<string, string> documents)
    {
        var all = string.Join('\n', documents.Values);
        Require(!Regex.IsMatch(all, @"japan-|[A-Za-z]:\\Users\\|/home/|\b[0-9a-f]{64}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "Guides contain fixture, machine-path, or digest data.");
        Require(all.Contains("TileJSON", StringComparison.Ordinal), "Remote input remains generic TileJSON.");
        Require(Section(documents["GETTING_STARTED.md"], "## Recipe: avalonia-remote").Contains("TileJSON", StringComparison.Ordinal),
            "PMTiles must not be presented as the only source format.");
        Require(all.Contains("license", StringComparison.OrdinalIgnoreCase) && all.Contains("attribution", StringComparison.OrdinalIgnoreCase),
            "Caller-owned licensing and attribution are missing.");
        Require(all.Contains("Mosaicaは第三者", StringComparison.Ordinal), "Mosaica must not guarantee third-party licenses.");
    }

    private static void AssertMarkdown(IReadOnlyDictionary<string, string> documents)
    {
        foreach (var (relative, text) in documents)
        {
            var bytes = File.ReadAllBytes(Repo(relative));
            Require(!(bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf), $"BOM found: {relative}.");
            Require(!text.Contains('\r'), $"CR found: {relative}.");
            Require(text.EndsWith('\n'), $"Terminal LF missing: {relative}.");
            Require(Regex.Matches(text, @"(?m)^```", RegexOptions.CultureInvariant).Count % 2 == 0, $"Unclosed fence: {relative}.");
            foreach (Match link in Regex.Matches(text, @"\[[^\]]+\]\((?<target>[^)]+)\)", RegexOptions.CultureInvariant))
            {
                var target = link.Groups["target"].Value.Split('#')[0];
                if (target.Length == 0 || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
                var absolute = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Repo(relative))!, target.Replace('/', Path.DirectorySeparatorChar)));
                Require(File.Exists(absolute), $"Broken relative link in {relative}: {target}.");
                Require(!IsWithin(Path.Combine(RepoDirectory(), "docs"), absolute), $"Guide must not depend on ignored docs: {relative} -> {target}.");
            }
        }
        Require(documents["GETTING_STARTED.md"].IndexOf("## Recipe: avalonia-local", StringComparison.Ordinal) < documents["GETTING_STARTED.md"].IndexOf("## Public type registry", StringComparison.Ordinal), "Getting-started heading order is wrong.");
        Require(documents["AI_GUIDE.md"].IndexOf("## Prompt: avalonia-local", StringComparison.Ordinal) < documents["AI_GUIDE.md"].IndexOf("## Review checklist", StringComparison.Ordinal), "AI guide heading order is wrong.");
    }

    private static Assembly LoadAssembly(string name)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == name);
        if (loaded is not null) return loaded;
        var local = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        if (File.Exists(local)) return Assembly.LoadFrom(local);
        var project = Directory.GetDirectories(Path.Combine(RepoDirectory(), "src"), name, SearchOption.TopDirectoryOnly).SingleOrDefault();
        var path = project is null ? null : Path.Combine(project, "bin", "Debug", "net10.0", name + ".dll");
        if (path is null || !File.Exists(path)) throw new InvalidDataException($"Built assembly not found: {name}.");
        return Assembly.LoadFrom(path);
    }

    private static string FormatType(Type type)
    {
        if (type.IsArray) return FormatType(type.GetElementType()!) + "[]";
        if (!type.IsGenericType) return type.FullName ?? type.Name;
        var definition = type.GetGenericTypeDefinition();
        var name = (definition.FullName ?? definition.Name).Split('`')[0];
        return name + "<" + string.Join(',', type.GetGenericArguments().Select(FormatType)) + ">";
    }

    private static IEnumerable<Type> EnumerateMosaicaTypes(Type type)
    {
        if (type.IsByRef || type.IsPointer || type.IsArray)
        {
            foreach (var nested in EnumerateMosaicaTypes(type.GetElementType()!))
                yield return nested;
            yield break;
        }

        if ((type.Namespace?.StartsWith("Mosaica.", StringComparison.Ordinal) ?? false))
            yield return type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
                foreach (var nested in EnumerateMosaicaTypes(argument))
                    yield return nested;
        }
    }

    private static string[] SplitTypeList(string value)
    {
        var result = new List<string>();
        var start = 0;
        var depth = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '<') depth++;
            else if (value[index] == '>') depth--;
            else if (value[index] == ',' && depth == 0)
            {
                result.Add(value[start..index]);
                start = index + 1;
            }
        }
        result.Add(value[start..]);
        return result.ToArray();
    }

    private static IReadOnlyList<string[]> ParseRows(string block, int fields) => block.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split('|'))
        .Select(parts => parts.Length == fields ? parts : throw new InvalidDataException($"Registry row has {parts.Length}, expected {fields}: {string.Join('|', parts)}"))
        .ToArray();

    private static string AssertOneBlock(string text, string info)
    {
        var blocks = ExtractBlocks(text).Where(block => block.Info.Trim() == info).ToArray();
        Require(blocks.Length == 1, $"Expected exactly one {info} block.");
        return blocks[0].Body;
    }

    private static IReadOnlyList<FencedBlock> ExtractBlocks(string text) => Regex.Matches(text,
            @"(?ms)^```(?<info>[^\r\n]*)\r?\n(?<body>.*?)^```[ \t]*$", RegexOptions.CultureInvariant)
        .Select(match => new FencedBlock(match.Groups["info"].Value, match.Groups["body"].Value)).ToArray();

    private static string InsertBeforeFence(string text, string info, string row)
    {
        var marker = $"```text {info.Replace("text ", string.Empty, StringComparison.Ordinal)}";
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        var end = text.IndexOf("\n```", start + marker.Length, StringComparison.Ordinal);
        return text.Insert(end, "\n" + row);
    }

    private static string Section(string text, string heading)
    {
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        var end = text.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    private static bool InOrder(string text, params string[] tokens)
    {
        var cursor = -1;
        foreach (var token in tokens)
        {
            cursor = text.IndexOf(token, cursor + 1, StringComparison.Ordinal);
            if (cursor < 0) return false;
        }
        return true;
    }

    private static int CountOrdinal(string text, string token)
    {
        if (token.Length == 0) return 0;
        var count = 0;
        var offset = 0;
        while (true)
        {
            var index = text.IndexOf(token, offset, StringComparison.Ordinal);
            if (index < 0) return count;
            count++;
            offset = index + token.Length;
        }
    }

    private static IReadOnlyDictionary<string, string> ReadGuides() => GuideFiles.ToDictionary(static path => path, Read, StringComparer.Ordinal);
    private static string Read(string relative) => File.ReadAllText(Repo(relative), new UTF8Encoding(false, true));
    private static string Repo(string relative) => Path.Combine(RepoDirectory(), relative.Replace('/', Path.DirectorySeparatorChar));
    private static string RepoDirectory() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static bool IsWithin(string parent, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidate).StartsWith(prefix, comparison);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed record FencedBlock(string Info, string Body);
    private sealed record TypeRow(string Recipe, string Package, string Assembly, string Type);

    private sealed record MemberRow
    {
        public MemberRow(string[] fields)
        {
            Id = fields[0]; Recipe = fields[1]; Package = fields[2]; Assembly = fields[3]; DeclaringType = fields[4];
            Invocation = fields[5]; Kind = fields[6]; Name = fields[7]; ReturnType = fields[8]; Parameters = fields[9];
        }

        public string Id { get; }
        public string Recipe { get; }
        public string Package { get; }
        public string Assembly { get; }
        public string DeclaringType { get; }
        public string Invocation { get; }
        public string Kind { get; }
        public string Name { get; }
        public string ReturnType { get; }
        public string Parameters { get; }
    }
}
