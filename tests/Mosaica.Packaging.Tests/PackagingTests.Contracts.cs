using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Mosaica.Packaging.Tests;

public sealed partial class PackagingTests
{
    private const string SampleRoot = "samples/Mosaica.Sample.Avalonia/";
    private const string SampleProject = SampleRoot + "Mosaica.Sample.Avalonia.csproj";
        // Approved S7a distribution graph, independent of the pack implementation.
        private static readonly (string Assembly, string Friends)[] Shipping =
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

    private static string[] Inventory(string id, bool symbols)
    {
        if (id is not ("Mosaica" or "Mosaica.Avalonia")) throw new InvalidDataException(id);
        var entries = new List<string> { "_rels/.rels", "[Content_Types].xml",
            "package/services/metadata/core-properties/nuget.psmdcp", id + ".nuspec" };
        if (!symbols) entries.AddRange(["README.md", "LICENSE", "THIRD-PARTY-NOTICES.md"]);
        foreach (var row in Shipping.Where(row => (row.Assembly == "UI.Avalonia") == (id == "Mosaica.Avalonia")))
        {
            var stem = "lib/net10.0/Mosaica." + row.Assembly;
            if (symbols) entries.Add(stem + ".pdb");
            else entries.AddRange([stem + ".dll", stem + ".xml"]);
        }
        return entries.ToArray();
    }

    private static void CheckEntries(ZipArchive archive, string id, bool symbols)
    {
        var missing = Inventory(id, symbols).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (!PublicationBoundary.IsSafeArchiveEntryName(name)) throw new InvalidDataException($"Unsafe ZIP entry name: {name}");
            if (!seen.Add(name)) throw new InvalidDataException($"Duplicate ZIP entry: {name}");
            if (!missing.Remove(name)) throw new InvalidDataException($"Unexpected ZIP entry: {name}");
        }
        if (missing.Count > 0) throw new InvalidDataException($"Missing ZIP entry: {missing.First()}");
    }

    private static void CheckArchiveMutations()
    {
        foreach (var id in new[] { "Mosaica", "Mosaica.Avalonia" })
        foreach (var symbols in new[] { false, true })
        {
            void Check(IEnumerable<string> names)
            {
                using var bytes = new MemoryStream();
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var name in names) zip.CreateEntry(name);
                bytes.Position = 0;
                using var input = new ZipArchive(bytes, ZipArchiveMode.Read);
                CheckEntries(input, id, symbols);
            }
            var valid = Inventory(id, symbols);
            Assert.Equal(id == "Mosaica" ? (symbols ? 17 : 33) : (symbols ? 5 : 9), valid.Length);
            Check(valid.Reverse());
            Assert.Equal("Unexpected ZIP entry: other", Assert.Throws<InvalidDataException>(() => Check(valid.Append("other"))).Message);
            Assert.Equal("Duplicate ZIP entry: _rels/.rels", Assert.Throws<InvalidDataException>(() => Check(valid.Append(valid[0]))).Message);
            Assert.Equal("Missing ZIP entry: _rels/.rels", Assert.Throws<InvalidDataException>(() => Check(valid.Skip(1))).Message);
        }
    }

    internal static void AssertPublicReferences(string root, string project)
    {
        var result = CommandRunner.RunDotNetAsync(root, 120_000, "msbuild", project, "-nologo", "-nodeReuse:false",
            "-getProperty:IsPackable,IsPublishable", "-getItem:PackageReference,ProjectReference,InternalsVisibleTo")
            .GetAwaiter().GetResult();
        PublicationBoundary.AssertCommandResults([result], 1);
        var data = JsonNode.Parse(result.Output[result.Output.IndexOf('{')..(result.Output.LastIndexOf('}') + 1)])!;
        foreach (var property in new[] { "IsPackable", "IsPublishable" })
            Assert.Equal("false", data["Properties"]![property]!.GetValue<string>());
        var items = data["Items"]!;
        Assert.Empty(items["ProjectReference"]!.AsArray());
        Assert.Empty(items["InternalsVisibleTo"]!.AsArray());
        var package = Assert.Single(items["PackageReference"]!.AsArray())!;
        Assert.Equal("Mosaica.Avalonia", package["Identity"]!.GetValue<string>());
        Assert.Equal("[0.1.0-preview.1]", package["Version"]!.GetValue<string>());
    }

    private static void AssertReferences(string root, string project, string[] paths)
    {
        static string Source(string id) => $"src/Mosaica.{id}/Mosaica.{id}.csproj";
        var dependencies = project switch
        {
            "packaging/Mosaica.Avalonia/Mosaica.Avalonia.Package.csproj" => "Package UI.Avalonia",
            "packaging/Mosaica/Mosaica.Package.csproj" => string.Join(' ', Shipping.Select(s => s.Assembly).Except(["UI.Avalonia"])),
            _ when project == Source("Core") => "",
            _ when project == Source("Core.Http") || project == Source("PmTiles") || project == Source("Style") => "Core",
            _ when project == Source("Control") => "Core Style Rendering",
            _ when project == Source("Control.Http") => "Control Style.Http Core.Http",
            _ when project == Source("Control.PmTiles") => "Control PmTiles",
            _ when project == Source("Hosting.Skia") => "Control Control.Http Control.PmTiles PmTiles.Io PmTiles.Http Core Style Rendering Rendering.Skia",
            _ when project == Source("PmTiles.Io") || project == Source("PmTiles.Http") => "PmTiles",
            _ when project == Source("Rendering") || project == Source("Style.Http") => "Core Style",
            _ when project == Source("Rendering.Skia") => "Rendering",
            _ when project == Source("UI.Avalonia") => "Core Rendering Rendering.Skia Hosting.Skia Style Control",
            _ => throw new InvalidDataException($"Unapproved project: {project}"),
        };
        var expected = dependencies.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => id == "Package" ? "packaging/Mosaica/Mosaica.Package.csproj" : Source(id));
        var actual = paths.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'));
        if (!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
            throw new InvalidDataException($"Unexpected project references: {project}: {string.Join(", ", actual)}");
    }

    private static void AssertAllowedRoot(string root, string kind, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        bool product = relative.StartsWith("src/", StringComparison.Ordinal) || relative.StartsWith("packaging/", StringComparison.Ordinal);
        var sdk = Path.GetDirectoryName(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")) ?? Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        bool allowed = kind switch
        {
            "None" or "Content" or "ContentWithTargetPath" when relative is "LICENSE" or "THIRD-PARTY-NOTICES.md" or "PACKAGE_README.md" => true,
            "Analyzer" => (sdk != null && PublicationBoundary.IsWithin(Path.Combine(sdk, "packs"), path)) ||
                (sdk != null && PublicationBoundary.IsWithin(Path.Combine(sdk, "sdk"), path)) || PublicationBoundary.IsWithin(cache, path),
            "ProjectReference" or "Compile" or "Content" or "None" or "EmbeddedResource" or "AdditionalFiles"
                or "ContentWithTargetPath" or "TfmSpecificPackageFile" or "BuildOutputInPackage" or "ResolvedFileToPublish" => product,
            _ => false,
        };
        if (!allowed) throw new InvalidDataException($"Unapproved {kind} path: {relative}");
    }

    private static string ProbePath(string evidence)
    {
        var probe = Path.GetFullPath(File.ReadAllText(Path.Combine(evidence, "probe.txt")).Trim());
        Assert.Equal(Path.TrimEndingDirectorySeparator(evidence), Path.GetDirectoryName(probe));
        Assert.Matches("^mosaica-package-probe-[0-9a-f]{32}$", Path.GetFileName(probe));
        return probe;
    }

    private static JsonNode Assets(string evidence) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(evidence, "project.assets.json")))!;

    private static void AssertConsumerAssets(string evidence)
    {
        var assets = Assets(evidence);
        var framework = Assert.Single(assets["project"]!["frameworks"]!.AsObject());
        var dependency = Assert.Single(framework.Value!["dependencies"]!.AsObject());
        Assert.Equal("Mosaica.Avalonia", dependency.Key);
        Assert.Equal("Package", dependency.Value!["target"]!.GetValue<string>());
        Assert.Equal("[0.1.0-preview.1, 0.1.0-preview.1]", dependency.Value["version"]!.GetValue<string>());
        var libraries = assets["libraries"]!.AsObject();
        Assert.All(libraries, pair => Assert.Equal("package", pair.Value!["type"]!.GetValue<string>()));
        Assert.Equal(new[] { "Mosaica.Avalonia/0.1.0-preview.1", "Mosaica/0.1.0-preview.1" },
            libraries.Select(p => p.Key).Where(k => k.StartsWith("Mosaica", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal));
    }

    private static void AssertOfflineRestore(string evidence)
    {
        var probe = ProbePath(evidence);
        var config = XDocument.Load(Path.Combine(evidence, "NuGet.Config")).Root!;
        var restore = Assets(evidence)["project"]!["restore"]!;
        var sources = restore["sources"]!.AsObject().Select(pair => pair.Key).ToArray();
        Assert.Equal(Path.Combine(probe, "consumer", "NuGet.Config"), Assert.Single(restore["configFilePaths"]!.AsArray())!.GetValue<string>());
        void Check(IEnumerable<string> paths, XElement xml)
        {
            string[] keys = ["external-seed", "mosaica-local"];
            var expected = keys.Select(key => Path.Combine(probe, key));
            if (!expected.SequenceEqual(paths.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Order(StringComparer.Ordinal)))
                throw new InvalidDataException("Unexpected effective restore sources");
            var feeds = xml.Element("packageSources")!;
            if (feeds.Elements().First().Name != "clear" || feeds.Elements().Count() != 3 ||
                !keys.Select(key => key + "=" + Path.Combine(probe, key)).SequenceEqual(
                    feeds.Elements("add").Select(e => $"{(string?)e.Attribute("key")}={(string?)e.Attribute("value")}").Order(StringComparer.Ordinal)))
                throw new InvalidDataException("Unexpected configured feeds");
            var mapping = xml.Element("packageSourceMapping")!;
            var actual = mapping.Elements().Select(e => $"{e.Name}:{(string?)e.Attribute("key")}:" +
                string.Join(",", e.Elements().Select(p => $"{p.Name}={(string?)p.Attribute("pattern")}").Order(StringComparer.Ordinal)));
            if (!actual.Order(StringComparer.Ordinal).SequenceEqual(new[] {
                "packageSource:external-seed:package=*", "packageSource:mosaica-local:package=Mosaica,package=Mosaica.*" }))
                throw new InvalidDataException("Unexpected source mapping");
        }
        Check(sources, config);
        Assert.Equal("Unexpected effective restore sources", Assert.Throws<InvalidDataException>(() =>
            Check(sources.Append(Path.Combine(probe, "other")), config)).Message);
        var changed = new XElement(config);
        changed.Element("packageSourceMapping")!.Elements().First().Elements().First().Remove();
        Assert.Equal("Unexpected source mapping", Assert.Throws<InvalidDataException>(() => Check(sources, changed)).Message);
    }

    internal static void CheckEligibility(string expression)
    {
        // Only execute the exact three-variable conjunction checked by the caller.
        PublicationBoundary.RunParser("""
            $rule = [scriptblock]::Create([Console]::In.ReadToEnd())
            foreach ($missing in 0..3) {
                $worktreeClean = $missing -ne 1
                $changelogTrackedInHead = $missing -ne 2
                $sourceTreeMatchesHead = $missing -ne 3
                if ((& $rule) -ne ($missing -eq 0)) { exit 1 }
            }
            """, expression);
    }
}
