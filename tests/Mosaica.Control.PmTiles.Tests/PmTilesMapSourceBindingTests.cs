using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Control.PmTiles.Tests;

public sealed class PmTilesMapSourceBindingTests
{
    [Theory]
    [InlineData("Legacy &copy value")]
    [InlineData("Legacy &copy; value")]
    [InlineData("&lt;a&gt;encoded&lt;/a&gt;")]
    [InlineData("ordinary plain text")]
    public async Task VerifiedReplacementUsesExactAttestationWithoutParsingRawStyle(string raw)
    {
        await using var source = await Open(null);
        var style = Compile(raw);
        var caller = new List<AttributionDeclarationInput>
        {
            Declared(3, "replacement", "Structured replacement"),
        };

        var binding = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", caller, raw);
        caller.Clear();

        Assert.Same(source, binding.Source);
        Assert.Same(style, GetBoundStyle(binding));
        Assert.Equal(source.Metadata.ContentIdentity, binding.ResourceKey.ContentIdentity);
        Assert.Equal(AttributionResourceOriginKind.Archive, binding.ResourceKey.OriginKind);
        var replacement = Assert.Single(binding.Inputs);
        Assert.Equal(AttributionInputKind.Caller, replacement.InputKind);
        Assert.Equal(3, replacement.InputSequence);
        Assert.Equal("Structured replacement", Assert.Single(replacement.Declaration.Entries).DisplayText);
        Assert.DoesNotContain(binding.Inputs, static input => input.InputKind == AttributionInputKind.StyleMetadata);
    }

    [Fact]
    public async Task VerifiedReplacementRejectsMismatchNullBlankAndInvalidReplacementShapesSynchronously()
    {
        await using var source = await Open(null);
        var style = Compile("raw");
        var valid = new[] { Declared(0, "replacement", "Structured") };
        var original = valid[0];

        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            null!, style, "s", valid, "raw"));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, null!, "s", valid, "raw"));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, null!, valid, "raw"));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", null!, "raw"));

        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", valid, " raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", valid, "RAW"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, Compile(null), "s", valid, "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", valid, " "));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", valid, null!));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [], "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("n/a"))], "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.Unknown("unknown"))], "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [new AttributionDeclarationInput(AttributionInputKind.ContainerMetadata, 0, valid[0].Declaration)], "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [Declared(1, "a", "A"), Declared(1, "b", "B")], "raw"));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [null!], "raw"));
        var emptyDeclared = (AttributionDeclaration)typeof(AttributionDeclaration)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single()
            .Invoke([AttributionDeclarationKind.Declared, Array.Empty<AttributionEntry>(), null]);
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, emptyDeclared)], "raw"));
        Assert.Single(valid);
        Assert.Same(original, valid[0]);
        Assert.Equal("s", source.Descriptor.Id);
    }

    [Theory]
    [InlineData("&lt;a&gt;encoded&lt;/a&gt;", "<a>encoded</a>")]
    [InlineData("&copy;", "©")]
    public async Task VerifiedReplacementRequiresRawOrdinalAttestationBeforeAnyDecoding(
        string raw,
        string decodedEquivalent)
    {
        await using var source = await Open(null);

        Assert.Throws<ArgumentException>(() =>
            PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
                source,
                Compile(raw),
                "s",
                [Declared(0, "replacement", "Structured")],
                decodedEquivalent));
    }

    [Fact]
    public async Task VerifiedReplacementRejectsMissingStyleSourceSynchronously()
    {
        await using var source = await Open(null);

        Assert.Throws<ArgumentException>(() =>
            PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
                source,
                Compile("raw"),
                "missing",
                [Declared(0, "replacement", "Structured")],
                "raw"));
    }

    [Fact]
    public async Task VerifiedReplacementRejectsDescendingCallerInputSequenceSynchronously()
    {
        await using var source = await Open(null);

        Assert.Throws<ArgumentException>(() =>
            PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
                source,
                Compile("raw"),
                "s",
                [Declared(2, "later", "Later"), Declared(1, "earlier", "Earlier")],
                "raw"));
    }

    [Fact]
    public async Task CreateDecodesSemicolonlessCopyrightInStyleAttribution()
    {
        await using var source = await Open(null);
        var binding = PmTilesMapSourceBinding.Create(
            source,
            Compile("Legacy &copy value"),
            "s",
            []);
        var resolution = AttributionAggregator.Resolve(
            [new AttributionRequirement(binding.ResourceKey, true)],
            binding.Inputs,
            AttributionPolicy.RequireResolved);

        Assert.Equal(AttributionComplianceState.Resolved, resolution.ComplianceState);
        Assert.Empty(resolution.Issues);
        var entry = Assert.Single(resolution.Entries);
        Assert.Equal("Legacy © value", entry.DisplayText);
        Assert.Empty(entry.Links);
    }

    [Theory]
    [InlineData("{\"attribution\":\"Container raw\"}", AttributionDeclarationKind.Declared)]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}", AttributionDeclarationKind.Declared)]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":true}}", AttributionDeclarationKind.NotRequired)]
    public async Task VerifiedReplacementPreservesContainerMetadataAndArchiveIdentity(
        string metadata,
        object containerKindValue)
    {
        var containerKind = (AttributionDeclarationKind)containerKindValue;
        await using var source = await Open(metadata);
        var binding = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source,
            Compile("raw"),
            "s",
            [Declared(0, "replacement", "Structured")],
            "raw");

        Assert.Equal(source.Metadata.ContentIdentity, binding.ResourceKey.ContentIdentity);
        Assert.Equal(AttributionResourceOriginKind.Archive, binding.ResourceKey.OriginKind);
        Assert.NotEqual(Guid.Empty, binding.ResourceKey.BindingId);
        Assert.Equal("s", binding.StyleSourceId);
        var container = Assert.Single(binding.Inputs, static input => input.InputKind == AttributionInputKind.ContainerMetadata);
        Assert.Equal(containerKind, container.Declaration.Kind);
        Assert.Single(binding.Inputs, static input => input.InputKind == AttributionInputKind.Caller);
        Assert.DoesNotContain(binding.Inputs, static input => input.InputKind == AttributionInputKind.StyleMetadata);
    }

    [Theory]
    [InlineData("{\"attribution\":\"Container raw\"}", false)]
    [InlineData("{\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}", false)]
    [InlineData("{\"attribution\":\"Container raw\",\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}", true)]
    [InlineData("{\"mosaica\":{\"isAttributionNotRequired\":true}}", false)]
    public async Task CreatePrefersStyleButVerifiedReplacementKeepsContainerAcrossMetadataShapes(
        string metadata,
        bool rawAndProfile)
    {
        await using var source = await Open(metadata);
        var style = Compile("Style raw");
        var callers = new[]
        {
            Declared(4, "caller-a", "Caller A"),
            Declared(9, "caller-b", "Caller B"),
        };

        var existing = PmTilesMapSourceBinding.Create(source, style, "s", callers);
        var replacement = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, style, "s", callers, "Style raw");
        Assert.Equal(
            [AttributionInputKind.StyleMetadata, AttributionInputKind.Caller, AttributionInputKind.Caller],
            existing.Inputs.Select(input => input.InputKind));
        Assert.Equal("Style raw", Assert.Single(existing.Inputs[0].Declaration.Entries).DisplayText);
        Assert.Equal([0L, 4L, 9L], existing.Inputs.Select(input => input.InputSequence));
        var expected = PmTilesMapSourceBinding.Create(source, Compile(null), "s", callers).Inputs;

        Assert.Equal(expected.Count, replacement.Inputs.Count);
        for (var index = 0; index < expected.Count; index++)
            AssertInputExact(expected[index], replacement.Inputs[index]);
        Assert.Equal(
            expected.Select(static input => input.InputKind),
            replacement.Inputs.Select(static input => input.InputKind));
        Assert.Equal(
            expected.Select(static input => input.InputSequence),
            replacement.Inputs.Select(static input => input.InputSequence));
        Assert.Equal(
            new[] { AttributionInputKind.ContainerMetadata, AttributionInputKind.Caller, AttributionInputKind.Caller },
            replacement.Inputs.Select(static input => input.InputKind));

        if (rawAndProfile)
        {
            var container = Assert.Single(
                replacement.Inputs,
                static input => input.InputKind == AttributionInputKind.ContainerMetadata);
            Assert.Equal(
                new[] { "Container raw", "© OpenStreetMap contributors" },
                container.Declaration.Entries.Select(static entry => entry.DisplayText));
        }
    }

    [Fact]
    public async Task VerifiedReplacementKeepsContainerConflictVisibleToRequireResolved()
    {
        await using var source = await Open("{\"attribution\":\"Container raw\"}");
        var conflict = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, Compile("raw"), "s", [Declared(0, "s", "Different")], "raw");
        var invalid = AttributionAggregator.Resolve(
            [new AttributionRequirement(conflict.ResourceKey, true)],
            conflict.Inputs,
            AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Invalid, invalid.ComplianceState);

        var aligned = PmTilesMapSourceBinding.CreateWithVerifiedStyleAttributionReplacement(
            source, Compile("raw"), "s", [Declared(0, "other", "Structured")], "raw");
        var resolved = AttributionAggregator.Resolve(
            [new AttributionRequirement(aligned.ResourceKey, true)],
            aligned.Inputs,
            AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Resolved, resolved.ComplianceState);
    }

    [Fact]
    public async Task CreateUsesSourceIdentityAndPreservesOuterTrustOrder()
    {
        await using var source = await Open(
            "{\"attribution\":\"Container raw\",\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}");
        var style = Compile(null);
        var caller = new[]
        {
            new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                7,
                AttributionDeclaration.NotRequired("caller")),
        };

        var binding = PmTilesMapSourceBinding.Create(source, style, "s", caller);

        Assert.Same(source, binding.Source);
        Assert.Same(style, GetBoundStyle(binding));
        Assert.Equal(source.Metadata.ContentIdentity, binding.ResourceKey.ContentIdentity);
        Assert.Equal(AttributionResourceOriginKind.Archive, binding.ResourceKey.OriginKind);
        Assert.Equal(
            new[]
            {
                AttributionInputKind.ContainerMetadata,
                AttributionInputKind.Caller,
            },
            binding.Inputs.Select(input => input.InputKind));
        Assert.Equal(
            new[] { "Container raw", "© OpenStreetMap contributors" },
            binding.Inputs.SelectMany(input => input.Declaration.Entries).Select(entry => entry.DisplayText));
        Assert.Equal(2, binding.Inputs[0].Declaration.Entries.Count);
        Assert.All(binding.Inputs, input => Assert.Equal(binding.ResourceKey, input.Key));
    }

    [Theory]
    [InlineData("Style raw", "Container raw", "Style raw")]
    [InlineData("Style raw", "<script>bad</script>", "Style raw")]
    [InlineData(null, "Container raw", "Container raw")]
    [InlineData("<span></span>", "Container raw", "Container raw")]
    public async Task CreateResolvesReadableStyleOrFallsBackToContainer(
        string? styleCredit, string containerCredit, string expected)
    {
        await using var source = await Open("{\"attribution\":\"" + containerCredit + "\"}");
        var binding = PmTilesMapSourceBinding.Create(source, Compile(styleCredit), "s", []);
        var result = AttributionAggregator.Resolve(
            [new AttributionRequirement(binding.ResourceKey, true)], binding.Inputs, AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Resolved, result.ComplianceState);
        Assert.Empty(result.Issues);
        Assert.Equal(expected, Assert.Single(result.Entries).DisplayText);
    }

    [Fact]
    public async Task CreateKeepsInvalidStyleAndContainerInputs()
    {
        await using var source = await Open("{\"attribution\":\"Container raw\"}");
        var binding = PmTilesMapSourceBinding.Create(source, Compile("<script>bad</script>"), "s", []);
        Assert.Equal([AttributionInputKind.StyleMetadata, AttributionInputKind.ContainerMetadata],
            binding.Inputs.Select(input => input.InputKind));
        var result = AttributionAggregator.Resolve(
            [new AttributionRequirement(binding.ResourceKey, true)], binding.Inputs, AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Invalid, result.ComplianceState);
        Assert.Equal(AttributionIssueKind.Invalid, Assert.Single(result.Issues).Kind);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task CreateKeepsStyleCallerConflict()
    {
        await using var source = await Open("{\"attribution\":\"Container raw\"}");
        var binding = PmTilesMapSourceBinding.Create(source, Compile("Style raw"), "s", [Declared(0, "s", "Different")]);
        var result = AttributionAggregator.Resolve(
            [new AttributionRequirement(binding.ResourceKey, true)], binding.Inputs, AttributionPolicy.RequireResolved);
        Assert.Equal(AttributionComplianceState.Invalid, result.ComplianceState);
        Assert.Equal(AttributionIssueKind.Conflict, Assert.Single(result.Issues).Kind);
    }

    [Fact]
    public async Task AbsentMetadataDoesNotBecomeNotRequiredAndCallerCannotReplaceIdentity()
    {
        await using var first = await Open(null);
        await using var second = await Open(null);
        var binding = PmTilesMapSourceBinding.Create(
            first,
            Compile(null),
            "s",
            Array.Empty<AttributionDeclarationInput>());

        Assert.Empty(binding.Inputs);
        Assert.Equal(first.Metadata.ContentIdentity, binding.ResourceKey.ContentIdentity);
        Assert.NotEqual(second.Metadata.ContentIdentity, binding.ResourceKey.ContentIdentity);
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.Create(first, Compile(null), "missing", []));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.Create(null!, Compile(null), "s", []));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.Create(first, null!, "s", []));
        Assert.Throws<ArgumentNullException>(() => PmTilesMapSourceBinding.Create(first, Compile(null), "s", null!));
        Assert.Throws<ArgumentException>(() => PmTilesMapSourceBinding.Create(first, Compile(null), "s",
        [
            new AttributionDeclarationInput(
                AttributionInputKind.ContainerMetadata,
                0,
                AttributionDeclaration.NotRequired("invalid public provenance")),
        ]));
    }

    [Fact]
    public async Task ExplicitNotRequiredIsContainerMetadataOnly()
    {
        await using var source = await Open("{\"mosaica\":{\"isAttributionNotRequired\":true}}");

        var binding = PmTilesMapSourceBinding.Create(source, Compile(null), "s", []);

        var input = Assert.Single(binding.Inputs);
        Assert.Equal(AttributionInputKind.ContainerMetadata, input.InputKind);
        Assert.Equal(AttributionDeclarationKind.NotRequired, input.Declaration.Kind);
    }

    [Fact]
    public void PublicSurfaceProjectGraphAndFriendSetsAreExact()
    {
        var type = typeof(PmTilesMapSourceBinding);
        Assert.True(type.IsAbstract && type.IsSealed);
        var creates = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .OrderBy(static method => method.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, creates.Length);
        var create = Assert.Single(creates, static method => method.Name == "Create");
        var replacement = Assert.Single(creates, static method => method.Name == "CreateWithVerifiedStyleAttributionReplacement");
        Assert.All(creates, method => Assert.Equal(typeof(MapSourceBinding), method.ReturnType));
        Assert.Equal(
            new[] { typeof(PmTilesTileSource), typeof(CompiledStyle), typeof(string), typeof(IReadOnlyList<AttributionDeclarationInput>) },
            create.GetParameters().Select(parameter => parameter.ParameterType));

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(create.ReturnParameter).ReadState);
        Assert.All(create.GetParameters(), parameter =>
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));
        Assert.Equal(
            new[] { typeof(PmTilesTileSource), typeof(CompiledStyle), typeof(string), typeof(IReadOnlyList<AttributionDeclarationInput>), typeof(string) },
            replacement.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(new[] { "source", "style", "styleSourceId", "callerInputs", "expectedStyleAttribution" },
            replacement.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(NullabilityState.NotNull, nullability.Create(replacement.ReturnParameter).ReadState);
        Assert.All(replacement.GetParameters(), parameter =>
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));

        var project = File.ReadAllText(Repo("src/Mosaica.Control.PmTiles/Mosaica.Control.PmTiles.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageReference", project, StringComparison.Ordinal);
        Assert.Equal(2, Count(project, "<ProjectReference"));
        Assert.Contains("Mosaica.Control", project, StringComparison.Ordinal);
        Assert.Contains("Mosaica.PmTiles", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Style\\Mosaica.Style.csproj", project, StringComparison.Ordinal);

        var pmTilesProject = File.ReadAllText(Repo("src/Mosaica.PmTiles/Mosaica.PmTiles.csproj"));
        Assert.Equal(1, Count(pmTilesProject, "<ProjectReference"));
        Assert.DoesNotContain("<ProjectReference Include=\"..\\Mosaica.Control", pmTilesProject, StringComparison.Ordinal);
        Assert.DoesNotContain("<ProjectReference Include=\"..\\Mosaica.Rendering", pmTilesProject, StringComparison.Ordinal);
        var controlProject = File.ReadAllText(Repo("src/Mosaica.Control/Mosaica.Control.csproj"));
        Assert.DoesNotContain("<ProjectReference Include=\"..\\Mosaica.PmTiles", controlProject, StringComparison.Ordinal);

        Assert.Equal(
            new[] { "Mosaica.Control.Http", "Mosaica.Control.Http.Tests", "Mosaica.Control.PmTiles", "Mosaica.Control.PmTiles.Tests", "Mosaica.Control.Tests", "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.Tests", "Mosaica.Hosting.Skia", "Mosaica.Hosting.Skia.Tests", "Mosaica.UI.Avalonia", "Mosaica.UI.Avalonia.RuntimeHarness", "Mosaica.UI.Avalonia.Tests", "Mosaica.UI.Wpf", "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.Tests" },
            typeof(MapSourceBinding).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(value => value.AssemblyName).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Mosaica.Control.PmTiles", "Mosaica.Control.PmTiles.Tests", "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.Tests", "Mosaica.Hosting.Skia", "Mosaica.PmTiles.Http", "Mosaica.PmTiles.Http.Tests", "Mosaica.PmTiles.Io", "Mosaica.PmTiles.Io.Tests", "Mosaica.PmTiles.Tests" },
            typeof(PmTilesTileSource).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(value => value.AssemblyName).Order(StringComparer.Ordinal));
    }

    private static CompiledStyle Compile(string? attribution)
    {
        var metadata = attribution is null ? string.Empty : ",\"attribution\":\"" + attribution + "\"";
        return StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]" + metadata
            + "}},\"layers\":[{\"id\":\"l\",\"type\":\"fill\",\"source\":\"s\",\"source-layer\":\"r\"}]}" );
    }

    private static AttributionDeclarationInput Declared(long sequence, string provider, string display) =>
        new(
            AttributionInputKind.Caller,
            sequence,
            AttributionDeclaration.Declared([
                new AttributionEntry(provider, display, [
                    new AttributionLink(AttributionLinkKind.Origin, provider, new Uri("https://example.test/" + provider)),
                ]),
            ]));

    private static void AssertInputExact(
        AttributionContribution expected,
        AttributionContribution actual)
    {
        Assert.Equal(expected.InputKind, actual.InputKind);
        Assert.Equal(expected.InputSequence, actual.InputSequence);
        Assert.Equal(expected.Declaration.Kind, actual.Declaration.Kind);
        Assert.Equal(expected.Declaration.Reason, actual.Declaration.Reason, StringComparer.Ordinal);
        Assert.Equal(expected.Declaration.Entries.Count, actual.Declaration.Entries.Count);
        for (var entryIndex = 0; entryIndex < expected.Declaration.Entries.Count; entryIndex++)
        {
            var expectedEntry = expected.Declaration.Entries[entryIndex];
            var actualEntry = actual.Declaration.Entries[entryIndex];
            Assert.Equal(expectedEntry.ProviderId, actualEntry.ProviderId, StringComparer.Ordinal);
            Assert.Equal(expectedEntry.DisplayText, actualEntry.DisplayText, StringComparer.Ordinal);
            Assert.Equal(expectedEntry.Links.Count, actualEntry.Links.Count);
            for (var linkIndex = 0; linkIndex < expectedEntry.Links.Count; linkIndex++)
            {
                var expectedLink = expectedEntry.Links[linkIndex];
                var actualLink = actualEntry.Links[linkIndex];
                Assert.Equal(expectedLink.Kind, actualLink.Kind);
                Assert.Equal(expectedLink.Label, actualLink.Label, StringComparer.Ordinal);
                Assert.Equal(expectedLink.Uri is null, actualLink.Uri is null);
                Assert.Equal(expectedLink.Uri?.OriginalString, actualLink.Uri?.OriginalString, StringComparer.Ordinal);
            }
        }
    }

    private static async ValueTask<PmTilesTileSource> Open(string? metadata)
    {
        var bytes = Archive(metadata);
        return await PmTilesTileSource.OpenAsync(new MemoryReader(bytes), "s", CancellationToken.None);
    }

    private static byte[] Archive(string? metadata)
    {
        var root = new byte[] { 1, 0, 1, 1, 1 };
        var json = metadata is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(metadata);
        var rootOffset = PmTilesHeader.SerializedLength;
        var metadataOffset = rootOffset + root.Length;
        var tileOffset = metadataOffset + json.Length;
        var bytes = new byte[tileOffset + 1];
        "PMTiles"u8.CopyTo(bytes);
        bytes[7] = 3;
        Write(bytes, 8, rootOffset); Write(bytes, 16, root.Length);
        Write(bytes, 24, metadataOffset); Write(bytes, 32, json.Length);
        Write(bytes, 40, tileOffset); Write(bytes, 48, 0);
        Write(bytes, 56, tileOffset); Write(bytes, 64, 1);
        Write(bytes, 72, 1); Write(bytes, 80, 1); Write(bytes, 88, 1);
        bytes[96] = 1; bytes[97] = 1; bytes[98] = 1; bytes[99] = 1;
        bytes[100] = 0; bytes[101] = 0; bytes[118] = 0;
        root.CopyTo(bytes, rootOffset); json.CopyTo(bytes, metadataOffset); bytes[tileOffset] = 1;
        return bytes;
    }

    private static void Write(byte[] destination, int offset, long value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), checked((ulong)value));

    private static object GetBoundStyle(MapSourceBinding binding) =>
        typeof(MapSourceBinding).GetProperty("BoundStyle", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(binding)!;

    private static int Count(string value, string needle) =>
        (value.Length - value.Replace(needle, string.Empty, StringComparison.Ordinal).Length) / needle.Length;

    private static string Repo(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
            directory = directory.Parent;
        return Path.Combine(directory?.FullName ?? throw new DirectoryNotFoundException(), relative);
    }

    private sealed class MemoryReader(byte[] bytes) : IRandomAccessReader
    {
        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset < 0 || offset >= bytes.LongLength) return ValueTask.FromResult(0);
            var count = Math.Min(destination.Length, bytes.Length - checked((int)offset));
            bytes.AsMemory(checked((int)offset), count).CopyTo(destination);
            return ValueTask.FromResult(count);
        }

        public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>(bytes.LongLength);
    }
}
