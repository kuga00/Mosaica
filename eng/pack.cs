#:property PublishAot=false

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static System.IO.Path;

internal static class PackageTool
{
    const string Release = "0.1.0-preview.2";
    const string Repository = "https://github.com/kuga00/Mosaica";
    const string Project = "PackageOnlyConsumer.csproj";
    const string HashFile = "package-assembly-hashes.tsv";
    static readonly string Root = Directory.GetCurrentDirectory();
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    record Spec(string Id, string[] Assemblies, string[] Internal)
    {
        public string Path => $"packaging/{Id}/{Id}.Package.csproj";
        public string Archive(string output, bool symbols = false) =>
            Combine(output, $"{Id}.{Release}.{(symbols ? "snupkg" : "nupkg")}");
    }

    static readonly Spec[] Packages =
    [
        new("Mosaica", ["Mosaica.Core", "Mosaica.Core.Http", "Mosaica.Style", "Mosaica.Style.Http",
            "Mosaica.Rendering", "Mosaica.Rendering.Skia", "Mosaica.Hosting.Skia", "Mosaica.Control",
            "Mosaica.Control.Http", "Mosaica.Control.PmTiles", "Mosaica.PmTiles", "Mosaica.PmTiles.Io",
            "Mosaica.PmTiles.Http"], []),
        new("Mosaica.Avalonia", ["Mosaica.UI.Avalonia"], ["Mosaica"])
    ];

#if !PACKAGING_TESTS
    static int Main(string[] args)
    {
        try
        {
            if (args is ["--help"])
            {
                Console.WriteLine("""
                    Run from the repository root with .NET 10:
                      dotnet run eng/pack.cs -- <absolute-empty-directory>
                      dotnet run eng/pack.cs -- prepare <absolute-empty-directory>
                    Build and check local packages and symbols. Nothing is uploaded.
                    For Source Link verification, clone https://github.com/kuga00/Mosaica
                    and keep that repository as origin.
                    Dependencies may be downloaded before the isolated offline check.
                    Use prepare for desktop checks: create packages, consumer and hashes only.
                    """);
                return 0;
            }
            Require(File.Exists("Mosaica.slnx"), "Run from the repository root.");
            switch (args)
            {
                case ["prepare", var destination]:
                    Build(Output(destination), null, true);
                    break;
                case [var output]:
                    Build(Output(output), null, false);
                    break;
                case [var target, "--evidence", var evidence]:
                    var dir = Output(target);
                    var proof = Output(evidence);
                    Require(!Inside(dir, proof) && !Inside(proof, dir) && !Inside(Root, proof),
                        "Test evidence must be separate from the repository and packages.");
                    Build(dir, proof, false);
                    break;
                default: throw new ArgumentException("Invalid arguments. Use --help.");
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Pack failed: " + e.Message);
            return 1;
        }
    }
#endif

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    static bool Inside(string parent, string path)
    {
        var relative = GetRelativePath(parent, path);
        return !IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + DirectorySeparatorChar, StringComparison.Ordinal);
    }

    static string Output(string path)
    {
        Require(IsPathFullyQualified(path), "Use an absolute output directory.");
        var dir = TrimEndingDirectorySeparator(GetFullPath(path));
        Require(!Inside(Root, dir) || Inside(Combine(Root, "artifacts"), dir),
            "Only artifacts/ may contain output inside the repository.");
        Directory.CreateDirectory(dir);
        Require(!Directory.EnumerateFileSystemEntries(dir).Any(), "Output directory must be empty.");
        return dir;
    }

    static string Run(string command, string[] args, string? home = null)
    {
        var info = new ProcessStartInfo(command)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
        if (home != null)
        {
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                info.Environment[key] = Directory.CreateDirectory(Combine(home, key)).FullName;
            info.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0";
            info.Environment["NUGET_PACKAGES"] = Combine(home, "global-packages");
        }
        using var process = Process.Start(info) ?? throw new IOException($"Cannot start {command}.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var error = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new IOException($"{command} {args[0]} exited {process.ExitCode}.\n{stdout}\n{error}".Trim());
        return stdout.Trim();
    }

    static string Git(params string[] args) => Run("git", ["-c", $"safe.directory={Root.Replace('\\', '/')}", .. args]);
    static string Hash(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));
    static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Hash(file);
    }

    static void Build(string output, string? evidence, bool prepare)
    {
        var head = Git("rev-parse", "--verify", "HEAD");
        Require(Regex.IsMatch(head, "^[0-9a-f]{40}$"), "Invalid Git commit.");
        var notes = $"{Repository}/blob/{head}/CHANGELOG.md#{Release.Replace(".", string.Empty, StringComparison.Ordinal)}";
        var tree = Git("rev-parse", "--verify", "HEAD^{tree}");
        Git("diff", "--check");
        var clean = Git("status", "--porcelain", "--untracked-files=all").Length == 0;
        var tracked = Git("ls-tree", "--name-only", head, "--", "CHANGELOG.md") == "CHANGELOG.md";
        if (!prepare)
        {
            var changes = File.ReadAllText("CHANGELOG.md");
            Require(Regex.IsMatch(changes, @"(?m)^##\s+" + Regex.Escape(Release) + @"\s*$") &&
                !Regex.IsMatch(changes, @"(?i)japan-20260806|C:[\\/]Users[\\/]|(?:api[_-]?key|secret|password|token)\s*[:=]"),
                "Missing release heading or unsafe changelog.");
            CheckInputs();
        }
        foreach (var spec in Packages)
        {
            var path = GetFullPath(spec.Path);
            Run("dotnet", ["restore", path, "-p:Configuration=Release", $"-p:PackageVersion={Release}", "--nologo"]);
            Run("dotnet", ["pack", path, "--configuration", "Release", "--no-restore", "--output", output, "--nologo",
                $"-p:PackageVersion={Release}", $"-p:RepositoryCommit={head}", "-p:IncludeSymbols=true",
                "-p:SymbolPackageFormat=snupkg", $"-p:PackageReleaseNotes={notes}",
                "-p:PublishRepositoryUrl=true", "-p:EmbedUntrackedSources=true"]);
        }
        Require(Directory.GetFiles(output).Length == 4 &&
            Packages.All(p => File.Exists(p.Archive(output)) && File.Exists(p.Archive(output, true))),
            "Expected two packages and two symbol archives.");

        if (prepare)
        {
            var consumer = CreateConsumer(output, output);
            WriteJson(Combine(output, "prepared.json"), new
            {
                head, version = Release, consumer, hashes = Combine(consumer, HashFile),
                packages = Packages.Select(p => new { id = p.Id, file = p.Archive(output) })
            });
            Console.WriteLine("Desktop packages prepared.");
            return;
        }
        foreach (var spec in Packages)
        {
            Audit(spec, output, false, head, notes);
            Audit(spec, output, true, head, notes);
        }
        VerifyConsumer(output, evidence);
        var state = Provenance(clean, tracked, clean);
        WriteManifest(output, head, tree, notes, state);
        Console.WriteLine($"local release {(state.Eligible ? "candidate" : "audit-only")} verified: packages=2 symbols=2 consumerRoots=1 mosaicaClosure=2 provenance={state.Status} decision=hold");
    }

    internal record Source(bool Clean, bool Tracked, bool Matches)
    {
        public bool Eligible => Clean && Tracked && Matches;
        public string Status => Eligible ? "passed" : "audit-only";
    }

    internal static Source Provenance(bool clean, bool tracked, bool matches) => new(clean, tracked, matches);

    static void WriteJson(string file, object data) =>
        File.WriteAllText(file, JsonSerializer.Serialize(data, Json).ReplaceLineEndings("\n") + "\n", Utf8);

    static void WriteManifest(string output, string head, string tree, string notes, Source state)
    {
        static object Artifact(string path) => new { file = GetFileName(path), sha256 = Hash(path) };
        var packages = Packages.Select(p => new
        {
            id = p.Id, version = Release, nupkg = Artifact(p.Archive(output)), snupkg = Artifact(p.Archive(output, true))
        }).ToArray();
        var path = Combine(output, "release-manifest.json");
        WriteJson(path, Manifest(head, tree, notes, state, packages));
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var package in doc.RootElement.GetProperty("packages").EnumerateArray())
        foreach (var kind in new[] { "nupkg", "snupkg" })
        {
            var artifact = package.GetProperty(kind);
            var name = $"{package.GetProperty("id").GetString()}.{Release}.{kind}";
            Require(artifact.GetProperty("file").GetString() == name &&
                Hash(Combine(output, name)) == artifact.GetProperty("sha256").GetString(), $"Invalid manifest: {name}");
        }
    }

    internal static object Manifest(string head, string tree, string notes, Source state, object packages) => new
    {
        schemaVersion = 1, version = Release, repository = Repository, head, tree,
        generatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
        sourceState = new { head, tree, worktreeClean = state.Clean, changelogTrackedInHead = state.Tracked, sourceTreeMatchesHead = state.Matches },
        signature = new { status = "unsigned-preview", certificate = "not-used" },
        sourceLink = new { status = state.Status, repository = Repository, commit = head, symbolPdbCount = Packages.Sum(p => p.Assemblies.Length) },
        releaseNotes = new { status = state.Status, url = notes },
        nativeRuntime = new { status = "not-tested", limitation = "Desktop runtime evidence is pending." },
        trimming = new { status = "not-tested", limitation = "Trimmed publish compatibility is not claimed." },
        nativeAot = new { status = "not-tested", limitation = "NativeAOT compatibility is not claimed." },
        packages,
        decision = new { outcome = "hold", reason = state.Eligible ? "Desktop evidence is pending." : "Unverified source state; audit-only noncandidate. Desktop evidence is pending." }
    };

    // This policy is independent of both evaluated projects and generated nuspecs.
    static readonly string[] Avalonia = ["Avalonia/12.1.1", "Avalonia.Desktop/12.1.1", "Avalonia.Skia/12.1.1"];
    const string Skia = "SkiaSharp/3.119.4";
    const string Protobuf = "Google.Protobuf/3.35.1";

    static string[] Expected(string id) => id switch
    {
        "Mosaica.Core" => [Protobuf, "Grpc.Tools/2.86.0;All;"],
        "Mosaica.Rendering.Skia" => [Skia],
        "Mosaica.UI.Avalonia" => [.. Avalonia, Skia],
        "Mosaica" => [Protobuf, Skia],
        "Mosaica.Avalonia" => Avalonia,
        "Mosaica.Core.Http" or "Mosaica.Style" or "Mosaica.Style.Http" or "Mosaica.Rendering"
            or "Mosaica.Hosting.Skia" or "Mosaica.Control" or "Mosaica.Control.Http"
            or "Mosaica.Control.PmTiles" or "Mosaica.PmTiles" or "Mosaica.PmTiles.Io"
            or "Mosaica.PmTiles.Http" => [],
        _ => throw new InvalidDataException($"Unknown project: {id}")
    };

    internal static void CheckDependencies(string id, IEnumerable<string> actual)
    {
        var values = actual.ToArray();
        Require(Expected(id).Order(Ids).SequenceEqual(values.Order(Ids), Ids),
            $"Dependency mismatch for {id}: {string.Join(", ", values)}");
    }

    static void CheckInputs()
    {
        foreach (var spec in Packages)
        {
            var properties = XDocument.Load(spec.Path).Descendants();
            Require(properties.Any(x => x.Name.LocalName == "IsPackable" && x.Value.Trim() == "true") &&
                !properties.Any(x => x.Name.LocalName == "IsPublishable" && x.Value.Trim() == "false"),
                $"Invalid package project: {spec.Path}");
            CheckProject(spec.Id, spec.Path);
            foreach (var name in spec.Assemblies)
                CheckProject(name, $"src/{name}/{name}.csproj");
        }
    }

    static void CheckProject(string id, string path)
    {
        var text = Run("dotnet", ["msbuild", path, "-nologo", "-getItem:PackageReference"]);
        using var doc = JsonDocument.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)]);
        var references = doc.RootElement.GetProperty("Items").GetProperty("PackageReference");
        CheckDependencies(id, references.EnumerateArray().Select(item =>
        {
            string Read(string key) => item.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
            var policy = $"{Read("PrivateAssets")};{Read("IncludeAssets")}";
            return $"{Read("Identity")}/{Read("Version")}" + (policy == ";" ? "" : ";" + policy);
        }));
    }

    static XElement Metadata(ZipArchive zip)
    {
        using var stream = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open();
        return XDocument.Load(stream).Root!.Elements().Single(x => x.Name.LocalName == "metadata");
    }

    // Follow the nearest generic framework group, not a platform-specific group.
    static IEnumerable<(string Id, string Version)> Dependencies(XElement metadata)
    {
        var node = metadata.Element(metadata.Name.Namespace + "dependencies");
        if (node == null) yield break;
        static (int, Version) Rank(XElement group)
        {
            var tfm = (string?)group.Attribute("targetFramework");
            if (tfm == null) return (1, new Version());
            var match = Regex.Match(tfm, @"(?i)^(net|\.NETStandard)(\d+)(\.\d+)?$");
            if (!match.Success) return default;
            var v = Version.Parse(match.Groups[2].Value + (match.Groups[3].Success ? match.Groups[3].Value : ".0"));
            if (tfm.StartsWith('.')) return (2, v);
            return v.Major <= 10 ? (3, v) : default;
        }
        var groups = node.Elements(node.Name.Namespace + "group").Where(g => Rank(g).Item1 > 0)
            .OrderByDescending(Rank).ToArray();
        var selected = groups.Length == 0 ? [node] : groups.TakeWhile(g => Rank(g) == Rank(groups[0]));
        foreach (var item in selected.SelectMany(g => g.Elements(g.Name.Namespace + "dependency")))
        {
            var id = (string?)item.Attribute("id") ?? "";
            var version = (string?)item.Attribute("version") ?? "";
            Require(Regex.IsMatch(id, @"^[\w.-]+$") && id != "." && id != ".." && version.Length > 0,
                $"Invalid dependency: {item}");
            yield return (id, version);
        }
    }

    static bool Internal(string id) => Ids.Equals(id, "Mosaica") || id.StartsWith("Mosaica.", StringComparison.OrdinalIgnoreCase);
    static string Exact(string version) => version.Trim('[', ']', '>', '<', '=');

    static void Audit(Spec spec, string output, bool symbols, string head, string notes)
    {
        using var zip = ZipFile.OpenRead(spec.Archive(output, symbols));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            Require(IsSafeArchiveEntryName(name) && names.Add(name) &&
                !Regex.IsMatch(name, @"(?i)(^|/)(samples|tests|docs/plans)(/|$)|RuntimeHarness|japan-|\.pmtiles$|screenshot|progress"),
                $"Unsafe or duplicate entry: {name}");
            if (Regex.IsMatch(name, @"(?i)\.(nuspec|md|txt|html?|xml|json|props|targets|config)$"))
            {
                var text = SanitizeMetadataPlaceholders(ReadText(entry));
                Require(!ContainsUnsafeLocalPath(text) && !Regex.IsMatch(text,
                    @"(?i)(?:AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|npm_[A-Za-z0-9]{20,}|sk-[A-Za-z0-9]{20,}|BEGIN\s+(?:RSA|OPENSSH|EC|PRIVATE)\s+KEY|(?:api[_-]?key|secret|password|token)\s*[:=]\s*[^\s<]{8,})"), $"Unsafe metadata: {name}");
            }
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) CheckSymbols(entry, head);
        }
        var meta = Metadata(zip);
        XElement? Field(string key) => meta.Element(meta.Name.Namespace + key);
        string Value(string key) => Field(key)?.Value ?? "";
        Require(Ids.Equals(Value("id"), spec.Id) && Value("version") == Release, $"Unexpected identity for {spec.Id}");
        var suffix = symbols ? ".pdb" : ".dll";
        Require(zip.Entries.Select(e => e.FullName).Where(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).SequenceEqual(spec.Assemblies.Select(a => $"lib/net10.0/{a}{suffix}").Order(StringComparer.Ordinal)),
            $"Incorrect {suffix} inventory for {spec.Id}");
        if (symbols) return;
        var topic = spec.Id == "Mosaica" ? "vector map rendering" : "Avalonia map control";
        Require(Value("authors") == "kuga00" && Value("description").Contains(topic, StringComparison.OrdinalIgnoreCase)
            && !Regex.IsMatch(Value("description"), "(?i)local preview|not an external release")
            && !string.IsNullOrWhiteSpace(Value("tags")) && Value("license") == "MIT"
            && (string?)Field("license")?.Attribute("type") == "expression" && Value("readme") == "README.md"
            && Value("releaseNotes") == notes && (string?)Field("repository")?.Attribute("url") == Repository
            && (string?)Field("repository")?.Attribute("commit") == head, $"Incorrect metadata for {spec.Id}");
        foreach (var file in new[] { "LICENSE", "THIRD-PARTY-NOTICES.md", "README.md" })
            Require(zip.GetEntry(file) != null, $"Missing {file}");
        var readme = ReadText(zip.GetEntry("README.md")!);
        foreach (var phrase in new[] { "Mosaica.Avalonia", "Mosaica.UI.Avalonia", Repository + "/blob/main/GETTING_STARTED.md", "Style JSON", "PMTiles", "attribution" })
            Require(readme.Contains(phrase, StringComparison.OrdinalIgnoreCase), $"README missing: {phrase}");
        Require(!Regex.IsMatch(readme, @"(?i)japan-20260806|C:[\\/]Users[\\/]|(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])"), "Unsafe README.");
        var deps = Dependencies(meta).ToArray();
        Require(deps.Where(d => Internal(d.Id)).Select(d => d.Id).SequenceEqual(spec.Internal, Ids)
            && deps.Where(d => Internal(d.Id)).All(d => d.Version == Release), "Internal dependency mismatch.");
        CheckDependencies(spec.Id, deps.Where(d => !Internal(d.Id)).Select(d => $"{d.Id}/{Exact(d.Version)}"));
    }

    static string ReadText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Utf8, false);
        return reader.ReadToEnd();
    }

    static void CheckSymbols(ZipArchiveEntry entry, string head)
    {
        using var compressed = entry.Open();
        using var stream = new MemoryStream();
        compressed.CopyTo(stream);
        stream.Position = 0;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();
        var kind = new Guid("cc110556-a091-4d38-9fec-25ab9a351a6a");
        var records = reader.CustomDebugInformation.Select(h => reader.GetCustomDebugInformation(h))
            .Where(r => reader.GetGuid(r.Kind) == kind).Select(r => reader.GetBlobBytes(r.Value)).ToArray();
        CheckSourceLink(entry.FullName, records, head,
            reader.Documents.Select(h => reader.GetString(reader.GetDocument(h).Name)));
    }

    internal static void CheckSourceLink(string pdb, byte[][] records, string head, IEnumerable<string> documents)
    {
        Require(records.Length != 0, $"{pdb}: missing Source Link record: expected 1, found 0.");
        Require(records.Length == 1, $"{pdb}: multiple Source Link records: expected 1, found {records.Length}.");
        using var json = JsonDocument.Parse(records[0]);
        var map = json.RootElement.GetProperty("documents").EnumerateObject().ToArray();
        Require(map.Length == 1 && map[0].Name == "/_/*",
            $"{pdb}: expected one Source Link mapping for /_/*, found [{string.Join(", ", map.Select(m => m.Name))}].");
        const string prefix = "https://raw.githubusercontent.com/kuga00/Mosaica/";
        var expected = $"{prefix}{head}/*";
        var actual = map[0].Value.GetString() ?? "<null>";
        if (actual != expected)
        {
            if (actual.StartsWith(prefix, StringComparison.Ordinal) && actual.EndsWith("/*", StringComparison.Ordinal)
                && actual.Length > prefix.Length + 2 && !actual[prefix.Length..^2].Contains('/'))
                throw new InvalidDataException($"{pdb}: Source Link commit mismatch: expected HEAD {head}, found {actual[prefix.Length..^2]}.");
            throw new InvalidDataException($"{pdb}: Source Link URL mismatch: expected {expected}, found {actual}.");
        }
        foreach (var path in documents)
            Require(path.StartsWith("/_/", StringComparison.Ordinal) && IsSafePortablePdbDocumentPath(path),
                $"Unmapped PDB document: {path}");
    }

    static string Normalize(string value) => value.Replace('\\', '/');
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


    static string CreateConsumer(string output, string parent)
    {
        var consumer = Directory.CreateDirectory(Combine(parent, "consumer")).FullName;
        foreach (var name in new[] { Project, "Program.cs", "ProbeWindow.axaml" })
            File.Copy(Combine("eng/fixtures/s7b-consumer", name), Combine(consumer, name));
        File.Copy("tests/Mosaica.UI.Avalonia.Tests/ShippingPublicApiTests.cs", Combine(consumer, "ShippingPublicApiTests.cs"));
        var hashes = new List<string>();
        foreach (var spec in Packages)
        {
            using var zip = ZipFile.OpenRead(spec.Archive(output));
            foreach (var name in spec.Assemblies)
            {
                using var source = zip.GetEntry($"lib/net10.0/{name}.dll")!.Open();
                hashes.Add($"{name}\t{Hash(source).ToUpperInvariant()}");
            }
        }
        File.WriteAllLines(Combine(consumer, HashFile), hashes, Utf8);
        return consumer;
    }

    // Only this preliminary restore may download consumer dependencies.
    // Let NuGet select the actual net10 graph, including framework pruning.
    static void Seed(string output, string local, string external, string staging)
    {
        foreach (var spec in Packages)
            File.Copy(spec.Archive(output), spec.Archive(local));

        var project = Combine(staging, Project);
        File.Copy(Combine("eng/fixtures/s7b-consumer", Project), project);
        var cache = Combine(staging, "packages");
        var config = Combine(staging, "NuGet.Config");
        WriteSources(config, local, "https://api.nuget.org/v3/index.json");
        Run("dotnet", ["restore", project, "--configfile", config, "--packages", cache,
            "-p:NuGetAudit=false", "--nologo"]);

        using var assets = JsonDocument.Parse(File.ReadAllBytes(Combine(staging, "obj/project.assets.json")));
        foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
        {
            var id = library.Name.Split('/')[0];
            if (Internal(id)) continue;
            var path = library.Value.GetProperty("path").GetString()!;
            var directory = GetFullPath(path, cache);
            Require(Inside(cache, directory), $"Unexpected dependency path: {path}");
            var archive = Directory.EnumerateFiles(directory, "*.nupkg").Single();
            File.Copy(archive, Combine(external, GetFileName(archive)));
        }
    }

    static void WriteSources(string config, string local, string external)
    {
        var xml = XElement.Parse("""
            <configuration>
              <packageSources><clear /></packageSources>
              <packageSourceMapping>
                <packageSource key="mosaica-local"><package pattern="Mosaica" /><package pattern="Mosaica.*" /></packageSource>
                <packageSource key="external-seed"><package pattern="*" /></packageSource>
              </packageSourceMapping>
              <auditSources><clear /></auditSources>
            </configuration>
            """);
        var sources = xml.Element("packageSources")!;
        sources.Add(new XElement("add", new XAttribute("key", "mosaica-local"), new XAttribute("value", local)));
        sources.Add(new XElement("add", new XAttribute("key", "external-seed"), new XAttribute("value", external)));
        xml.Save(config);
        Require(XNode.DeepEquals(xml, XElement.Load(config)), "Unexpected NuGet source configuration.");
    }

    static void VerifyConsumer(string output, string? evidence)
    {
        var parent = evidence ?? GetTempPath();
        var temp = Directory.CreateDirectory(Combine(parent, "mosaica-package-probe-" + Guid.NewGuid().ToString("N")));
        try
        {
            var home = temp.FullName;
            var local = temp.CreateSubdirectory("mosaica-local").FullName;
            var external = temp.CreateSubdirectory("external-seed").FullName;
            var global = temp.CreateSubdirectory("global-packages").FullName;
            Seed(output, local, external, temp.CreateSubdirectory("preparation").FullName);
            var consumer = CreateConsumer(output, home);
            var project = Combine(consumer, Project);
            Require(!XDocument.Load(project).Descendants().Any(e => e.Name.LocalName is "ProjectReference" or "InternalsVisibleTo"),
                "Consumer must use public packages only.");
            var config = Combine(consumer, "NuGet.Config");
            WriteSources(config, local, external);
            var source = Combine(consumer, "PublicPackageComposition.cs");
            File.WriteAllText(source, Composition, Utf8);
            Run("dotnet", ["restore", project, "--configfile", config, "--packages", global,
                "--no-cache", "-p:NuGetAudit=false", "--nologo"], home);
            Run("dotnet", ["build", project, "--no-restore", "--nologo"], home);
            var result = Run("dotnet", ["exec", Combine(consumer, "bin/Debug/net10.0/PackageOnlyConsumer.dll"),
                "--api-only", Combine(consumer, HashFile)], home);
            Require(result.ReplaceLineEndings("\n").Split('\n').Contains("PACKAGE_PUBLIC_API_OK assemblies=14 exportedTypes=34"),
                "Public API check did not finish.");
            var assets = Combine(consumer, "obj/project.assets.json");
            CheckRestore(assets, local, external, global);
            if (evidence != null)
            {
                foreach (var file in new[] { config, assets, source })
                    File.Copy(file, Combine(evidence, GetFileName(file)));
                File.WriteAllText(Combine(evidence, "probe.txt"), home, Utf8);
            }
        }
        finally { temp.Delete(true); }
    }

    static bool SamePath(string expected, string actual)
    {
        if (Uri.TryCreate(actual, UriKind.Absolute, out var uri) && uri.IsFile) actual = uri.LocalPath;
        return IsPathFullyQualified(actual) && GetRelativePath(expected, actual) == ".";
    }

    static void CheckRestore(string assets, string local, string external, string global)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(assets));
        var project = document.RootElement.GetProperty("project");
        var direct = project.GetProperty("frameworks").GetProperty("net10.0").GetProperty("dependencies");
        Require(Ids.Equals(direct.EnumerateObject().Single().Name, "Mosaica.Avalonia"), "Unexpected direct dependency.");
        var sources = project.GetProperty("restore").GetProperty("sources").EnumerateObject().Select(p => p.Name).ToArray();
        Require(sources.Length == 2 && sources.Any(s => SamePath(local, s)) && sources.Any(s => SamePath(external, s)),
            "Restore must use only the two generated feeds.");
        var packages = document.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name)
            .Where(name => Internal(name.Split('/')[0])).ToArray();
        Require(packages.Order(Ids).SequenceEqual(Packages.Select(p => $"{p.Id}/{Release}").Order(Ids), Ids),
            "Unexpected package closure.");
        foreach (var spec in Packages)
        {
            var id = spec.Id.ToLowerInvariant();
            var dir = Combine(global, id, Release);
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Combine(dir, ".nupkg.metadata")));
            Require(SamePath(local, metadata.RootElement.GetProperty("source").GetString()!) &&
                Hash(spec.Archive(local)) == Hash(Combine(dir, $"{id}.{Release}.nupkg")), $"Wrong restore origin for {id}");
        }
    }

    const string Composition = """
        using System.Net.Http;
        using Mosaica.Control;
        using Mosaica.Core;
        using Mosaica.Hosting.Skia;
        using Mosaica.UI.Avalonia;

        public static class PublicPackageComposition
        {
            // Compile-only public API witness alongside the XAML and assembly probes.
            public static async Task UseMapAsync(MapControl control, Uri styleUri,
                IMapResourceResolver resolver, CancellationToken cancellationToken)
            {
                var options = new MapStyleLoadOptions
                {
                    ResourceResolver = resolver,
                    CustomAttribution = new MapCustomAttribution { Text = "Example credit" },
                };
                var model = control.Map;
                model.LoadStateChanged += OnLoadStateChanged;
                model.CameraChanged += OnCameraChanged;
                model.Clicked += OnClicked;
                try
                {
                    control.StyleLoadOptions = options;
                    control.StyleUri = styleUri;
                    MapStyle style = await MapStyle.LoadAsync(styleUri, options, cancellationToken);
                    control.SetMapStyle(style);

                    var center = new LngLat(0, 0);
                    model.SetCamera(new MapCamera(center, 2));
                    model.ReplaceOverlays(
                    [
                        new MapMarker("marker", center, new MapOverlayColor(220, 50, 50, 255)),
                        new MapPolyline("route", [new LngLat(-1, 0), new LngLat(1, 0)],
                            new MapOverlayColor(40, 90, 220, 255), 4),
                        new MapPolygon("area", [new LngLat(-1, -1), new LngLat(1, -1), new LngLat(0, 1)],
                            [], new MapOverlayColor(40, 180, 100, 180)),
                    ]);
                    _ = model.HitTest(400, 300);
                    _ = model.Camera;
                    _ = model.LoadState;
                    _ = model.LoadFailures;
                    _ = control.CurrentAttribution?.Entries;
                }
                finally
                {
                    model.LoadStateChanged -= OnLoadStateChanged;
                    model.CameraChanged -= OnCameraChanged;
                    model.Clicked -= OnClicked;
                    await control.DisposeAsync();
                }
            }

            private static void OnLoadStateChanged(object? sender, MapLoadStateChangedEventArgs args) => _ = args.State;
            private static void OnCameraChanged(object? sender, MapCameraChangedEventArgs args) => _ = args.Current;
            private static void OnClicked(object? sender, MapClickedEventArgs args) => _ = args.Overlays;
        }

        public sealed class ExampleResolver(Uri archiveUri, ReadOnlyMemory<byte> archive) : IMapResourceResolver
        {
            public ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind, HttpRequestMessage request,
                CancellationToken cancellationToken) => ValueTask.FromResult<HttpResponseMessage?>(null);

            public ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind, Uri uri, CancellationToken cancellationToken)
            {
                if (kind != MapResourceKind.PmTilesArchive || uri != archiveUri)
                    return ValueTask.FromResult<MapRangeSource?>(null);
                return ValueTask.FromResult<MapRangeSource?>(new MapRangeSource(archive.Length, (offset, target, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    archive.Slice((int)offset, target.Length).CopyTo(target);
                    return ValueTask.FromResult(target.Length);
                }));
            }
        }
        """;
}
