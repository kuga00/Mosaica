using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Control.PmTiles.Tests;

public sealed class PmTilesMapSourceBindingTests
{
    [Fact]
    public async Task CreateUsesSourceIdentityAndPreservesOuterTrustOrder()
    {
        await using var source = await Open(
            "{\"attribution\":\"Container raw\",\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}");
        var style = Compile("Style raw");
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
                AttributionInputKind.StyleMetadata,
                AttributionInputKind.ContainerMetadata,
                AttributionInputKind.Caller,
            },
            binding.Inputs.Select(input => input.InputKind));
        Assert.Equal(
            new[] { "Style raw", "Container raw", "© OpenStreetMap contributors" },
            binding.Inputs.SelectMany(input => input.Declaration.Entries).Select(entry => entry.DisplayText));
        Assert.Equal(2, binding.Inputs[1].Declaration.Entries.Count);
        Assert.All(binding.Inputs, input => Assert.Equal(binding.ResourceKey, input.Key));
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
        var create = Assert.Single(type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Equal("Create", create.Name);
        Assert.Equal(typeof(MapSourceBinding), create.ReturnType);
        Assert.Equal(
            new[] { typeof(PmTilesTileSource), typeof(CompiledStyle), typeof(string), typeof(IReadOnlyList<AttributionDeclarationInput>) },
            create.GetParameters().Select(parameter => parameter.ParameterType));

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(create.ReturnParameter).ReadState);
        Assert.All(create.GetParameters(), parameter =>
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
            new[]
            {
                "Mosaica.Control.Http", "Mosaica.Control.PmTiles", "Mosaica.Control.Tests", "Mosaica.Hosting.Skia",
            },
            typeof(MapSourceBinding).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(value => value.AssemblyName).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Mosaica.Control.PmTiles", "Mosaica.PmTiles.Tests" },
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
