#:property PublishAot=false

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static System.IO.Path;

internal static class DesktopCheck
{
    const string Version = "0.1.0-preview.1";
    const string Project = "PackageOnlyConsumer.csproj";
    const string Preseed = "https://api.nuget.org/v3/index.json";
    const string Usage = """
        Run from the repository root with the .NET 10 SDK:
          dotnet run eng/check-desktop.cs -- startup <rid> <absolute-output-directory> [--xvfb]
          dotnet run eng/check-desktop.cs -- render <rid> <absolute-output-directory> [--xvfb]
        Use win-x64, linux-x64 or osx-arm64. Both checks open and close a window.
        Use a new directory for each check. Use --xvfb to run under xvfb-run without a display.
        Startup downloads dependencies and checks an isolated package consumer.
        Render checks a synthetic map built from source.
        Workflow commands: capture <platform> and summary read job outcomes from the environment.
        """;

#if !PACKAGING_TESTS
    static int Main(string[] args)
    {
        try
        {
            if (args is ["--help"]) { Console.WriteLine(Usage); return 0; }
            if (args is ["capture", var platform]) { Capture(platform); return 0; }
            if (args is ["summary"]) { Summary(); return 0; }
            if (args is not (["startup" or "render", "win-x64" or "linux-x64" or "osx-arm64", _, ..]
                and ([_, _, _] or [_, _, _, "--xvfb"])))
                throw new ArgumentException(Usage);

            var rid = args[1];
            Require(IsPathFullyQualified(args[2]), "Output directory must be absolute.");
            var output = GetFullPath(args[2]);
            bool startup = args[0] == "startup";
            Require(startup || !Directory.Exists(output), "Render output directory must be new.");
            Directory.CreateDirectory(output);
            Require(!Directory.EnumerateFileSystemEntries(output).Any(), "Output directory must be empty.");
            if (startup) Startup(rid, output, args.Length == 4);
            else Render(rid, output, args.Length == 4);
            Console.WriteLine($"Desktop {args[0]} passed: {rid}. Records: {output}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Desktop check failed: {ex.Message}");
            return 1;
        }
    }

#endif
    static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";

    static void Capture(string platform)
    {
        Require(platform is "windows" or "macos" or "ubuntu", "Invalid desktop output name.");
        var status = Env("JOB_STATUS");
        if (status is not ("success" or "failure" or "cancelled" or "skipped")) status = "skipped";
        bool missing = status == "success" && (Env("PACKAGE_OUTCOME") != "success" || Env("RENDER_OUTCOME") != "success");
        if (missing) status = "failure";
        File.AppendAllText(Env("GITHUB_OUTPUT"), $"{platform}={status}\n");
        Require(!missing, "Both desktop checks must succeed.");
    }

    static void Summary()
    {
        var target = Env("DESKTOP_TARGET");
        var aggregate = Env("DESKTOP_RESULT");
        bool failed = aggregate is not ("success" or "cancelled");
        foreach (var name in new[] { "windows", "macos", "ubuntu" })
        {
            bool required = target switch
            {
                "windows" => name == "windows",
                "linux" => name == "ubuntu",
                "windows-linux" => name != "macos",
                "" or "all" => true,
                _ => throw new ArgumentException("Invalid desktop target.")
            };
            var raw = required ? Env($"RESULT_{name.ToUpperInvariant()}") : "skipped";
            // A missing child must not inherit a successful aggregate.
            if (string.IsNullOrWhiteSpace(raw)) raw = aggregate == "cancelled" ? "cancelled" : "failure";
            var result = raw is "success" or "failure" or "cancelled" ? raw : "not-run";
            if (result == "failure" || (required && result == "not-run" && aggregate != "cancelled")) failed = true;
            File.AppendAllText(Env("GITHUB_STEP_SUMMARY"), $"desktop-os={name}-latest raw={raw} conclusion={result}\n");
        }
        Require(!failed, "A required desktop result is missing or failed.");
    }

    static string Run(string command, string[] args, string? profile = null, bool xvfb = false,
        string? record = null, string? log = null)
    {
        var info = new ProcessStartInfo(xvfb ? "xvfb-run" : command)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        if (xvfb)
            foreach (var arg in new[] { "--auto-servernum", "--server-args", "-screen 0 1280x1024x24", command })
                info.ArgumentList.Add(arg);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
        if (record != null) info.Environment["MOSAICA_DESKTOP_PROBE_RECORD"] = record;
        if (profile != null)
        {
            foreach (var key in new[] { "HOME", "USERPROFILE", "DOTNET_CLI_HOME", "APPDATA", "LOCALAPPDATA" })
                info.Environment[key] = Directory.CreateDirectory(Combine(profile, key)).FullName;
            info.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0";
            info.Environment["NUGET_PACKAGES"] = Combine(profile, "packages");
        }
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var stderr = error.GetAwaiter().GetResult();
        var text = (stdout + "\n" + stderr).Trim();
        if (log != null) File.WriteAllText(log, text + "\n");
        if (process.ExitCode != 0)
            throw new IOException($"{command} {args[0]} exited {process.ExitCode}.\n{text}");
        return stdout.Trim();
    }

    static JsonElement Read(string path) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path));
    static string Value(JsonElement item, string key) =>
        item.GetProperty(key).GetString() ?? throw new InvalidDataException($"Missing {key}.");

    static void CheckRid(string rid, string observed)
    {
        var parts = observed.Split('-');
        Require(parts.Length >= 2 && $"{Regex.Replace(parts[0], @"\d+$", "")}-{parts[^1]}".Equals(rid,
            StringComparison.OrdinalIgnoreCase), $"Expected runtime {rid}, observed {observed}.");
    }

    static void Render(string rid, string output, bool xvfb)
    {
        const string project = "tests/PlatformProbes/Mosaica.UI.Avalonia.RuntimeHarness/Mosaica.UI.Avalonia.RuntimeHarness.csproj";
        var path = Combine(output, "semantic-record.json");
        Run("dotnet", ["restore", project, "--runtime", rid, "--nologo"]);
        Run("dotnet", ["build", project, "-c", "Release", "--runtime", rid, "--no-restore", "--nologo"]);
        Run("dotnet", ["run", "--project", project, "-c", "Release", "--runtime", rid, "--no-build", "--no-restore"],
            xvfb: xvfb, record: path);

        var record = Read(path);
        foreach (var key in new[] { "SchemaVersion", "PackageVersion", "Errors" })
            Require(record.TryGetProperty(key, out _), $"Missing observation: {key}.");
        Require(record.GetProperty("ExitCode").GetInt32() == 0, "Runtime harness reported a failure.");
        CheckRid(rid, Value(record, "RuntimeIdentifier"));
        foreach (var key in new[] { "WindowAttached", "PublicControlComposition", "MarkerObserved",
            "PolylineObserved", "PolygonObserved", "AttributionVisualObserved", "PanApplied",
            "FractionalZoomApplied", "CleanupCompleted" })
            Require(record.GetProperty(key).GetBoolean(), $"Not observed: {key}.");
        foreach (var key in new[] { "PresentationCallbacks", "NonBackgroundPixels", "MapFillPixels", "MarkerPixels",
            "PolylinePixels", "PolygonPixels", "AttributionRegionChangedPixels", "CameraFrameChangedPixels" })
            Require(record.GetProperty(key).GetInt32() > 0, $"No measurements for {key}.");
        static void Advanced(JsonElement item, string key) =>
            Require(item.GetProperty("After" + key).GetUInt64() > item.GetProperty("Before" + key).GetUInt64(),
                $"{key} did not advance.");
        Advanced(record, "Revision");
        Advanced(record, "PresentationCallbacks");
        Advanced(record, "PresentationSequence");
        var samples = record.GetProperty("OverlayPresentations");
        Require(samples.GetArrayLength() == 3, "Expected three overlay samples.");
        foreach (var sample in samples.EnumerateArray())
        {
            Advanced(sample, "Callbacks");
            Advanced(sample, "Sequence");
        }
    }

    static void Configure(string folder, string local, string external, bool online)
    {
        var key = online ? "nuget.org-preseed" : "external-seed";
        static XElement Source(string id, string path) =>
            new("add", new XAttribute("key", id), new XAttribute("value", path));
        static XElement Mapping(string id, params string[] patterns) =>
            new("packageSource", new XAttribute("key", id),
                patterns.Select(p => new XElement("package", new XAttribute("pattern", p))));
        var feed = Source(key, external);
        if (online) feed.SetAttributeValue("protocolVersion", "3");
        new XElement("configuration",
            new XElement("packageSources", new XElement("clear"), Source("mosaica-local", local), feed),
            new XElement("packageSourceMapping", Mapping("mosaica-local", "Mosaica", "Mosaica.*"), Mapping(key, "*")),
            new XElement("auditSources", new XElement("clear"))).Save(Combine(folder, "NuGet.Config"));
    }

    static void Restore(string folder, string profile, string rid, bool online) =>
        Run("dotnet", ["restore", Combine(folder, Project), "--configfile", Combine(folder, "NuGet.Config"),
            "--packages", Combine(profile, "packages"), "--runtime", rid, "--no-cache", "-p:NuGetAudit=false",
            online ? "--force" : "-p:DisableImplicitLibraryPacksFolder=true", "--nologo"], profile);

    static bool IsProduct(string identity) => Regex.IsMatch(identity, @"(?i)^Mosaica[./]");

    static (int Count, string[] Packs) Seed(string root, string consumer, string local, string external, string rid)
    {
        var seed = Directory.CreateDirectory(Combine(root, "seed")).FullName;
        var profile = Combine(root, "seed-profile");
        File.Copy(Combine(consumer, Project), Combine(seed, Project));
        Configure(seed, local, Preseed, true);
        Restore(seed, profile, rid, true);
        var assets = Read(Combine(seed, "obj", "project.assets.json"));
        var libraries = assets.GetProperty("libraries").EnumerateObject().Select(p => p.Name)
            .Where(id => !IsProduct(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Runtime packs are selected by the SDK, but appear only in the restore cache.
        var cache = Read(Combine(seed, "obj", "project.nuget.cache"));
        foreach (var file in cache.GetProperty("expectedPackageFiles").EnumerateArray())
        {
            var match = Regex.Match(file.GetString()!.Replace('\\', '/'), @"(?i)/([^/]+/[^/]+)/[^/]+\.nupkg\.sha512$");
            if (match.Success && !IsProduct(match.Groups[1].Value)) libraries.Add(match.Groups[1].Value);
        }
        var packs = libraries.Where(id => Regex.IsMatch(id,
            @"(?i)^Microsoft\.(NETCore|AspNetCore|WindowsDesktop)\.App\.Runtime\.[^/]+/\d")).ToArray();
        Require(packs.Length > 0 && packs.All(id => id.Split('/')[0].EndsWith(".Runtime." + rid,
            StringComparison.OrdinalIgnoreCase)), $"Missing or incompatible runtime packs for {rid}.");
        foreach (var library in libraries)
        {
            var parts = library.ToLowerInvariant().Split('/');
            Require(parts.Length == 2 && parts.All(p => Regex.IsMatch(p, @"^[a-z0-9_][a-z0-9_.+-]*$")),
                "Invalid external package identity.");
            var name = $"{parts[0]}.{parts[1]}.nupkg";
            File.Copy(Combine(profile, "packages", parts[0], parts[1], name), Combine(external, name));
        }
        return (libraries.Count, packs);
    }

    // Never include a potentially credential-bearing source in the error message.
    internal static string LocalSource(string source)
    {
        var path = source.Trim();
        Require(!Regex.IsMatch(path, @"(?i)nuget\.org|(?:^|[\\/])\.\.(?:[\\/]|$)"), "Unsafe restore source.");
        // A drive prefix is not a URI scheme. Local directory names can contain '@'.
        if (!IsPathFullyQualified(path))
            Require(!Regex.IsMatch(path, @"(?i)^[a-z][a-z0-9+.-]*:(?://)?[^/?#]*@"), "Unsafe restore source.");
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            Require(uri.IsFile && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0,
                "Network sources and credentials are not allowed during isolated restore.");
            if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) path = uri.LocalPath;
        }
        Require(IsPathFullyQualified(path) && !Regex.IsMatch(path, @"(?:^|[\\/])\.\.(?:[\\/]|$)"),
            "Invalid local source.");
        return TrimEndingDirectorySeparator(GetFullPath(path));
    }

    internal static bool SamePath(string expected, string actual) =>
        IsPathFullyQualified(actual) && GetRelativePath(expected, actual) == ".";

    static string[] CheckRestore(string consumer, string local, string external, string profile)
    {
        var assets = Read(Combine(consumer, "obj", "project.assets.json"));
        var sources = assets.GetProperty("project").GetProperty("restore").GetProperty("sources");
        IEnumerable<string> values = sources.ValueKind == JsonValueKind.Array
            ? sources.EnumerateArray().Select(v => v.GetString()!)
            : sources.EnumerateObject().Select(p => int.TryParse(p.Name, out _) ? p.Value.GetString()! : p.Name);
        var observed = values.Select(LocalSource).ToArray();
        Require(observed.Length == 2 && observed.Any(s => SamePath(local, s)) && observed.Any(s => SamePath(external, s)),
            "Expected exactly the two generated local feeds.");
        var products = assets.GetProperty("libraries").EnumerateObject().Select(p => p.Name).Where(IsProduct).ToArray();
        Require(products.Length == 2, "Expected two restored Mosaica packages.");
        foreach (var product in products)
        {
            var parts = product.Split('/');
            Require(parts.Length == 2 && parts[1] == Version, "Unexpected Mosaica package version.");
            var id = parts[0].ToLowerInvariant();
            var folder = Combine(profile, "packages", id, Version);
            Require(SamePath(local, LocalSource(Value(Read(Combine(folder, ".nupkg.metadata")), "source"))),
                "Unexpected package source.");
            using var generated = File.OpenRead(Combine(local, $"{parts[0]}.{Version}.nupkg"));
            using var restored = File.OpenRead(Combine(folder, $"{id}.{Version}.nupkg"));
            Require(SHA256.HashData(generated).SequenceEqual(SHA256.HashData(restored)), "Package hash mismatch.");
        }
        return observed;
    }

    static int CheckNative(string publish, string rid)
    {
        var deps = Read(Combine(publish, "PackageOnlyConsumer.deps.json"));
        var target = Value(deps.GetProperty("runtimeTarget"), "name");
        Require(target.EndsWith("/" + rid, StringComparison.Ordinal), "Unexpected publish runtime.");
        var libraries = deps.GetProperty("targets").GetProperty(target).EnumerateObject().ToArray();
        Require(libraries.Any(p => Regex.IsMatch(p.Name, @"(?i)^Avalonia[./]")) &&
            libraries.Any(p => p.Name.Contains("SkiaSharp", StringComparison.OrdinalIgnoreCase)),
            "Avalonia or SkiaSharp is missing.");
        var count = 0;
        bool skia = false;
        foreach (var library in libraries)
        {
            if (!library.Value.TryGetProperty("native", out var native)) continue;
            foreach (var entry in native.EnumerateObject())
            {
                var path = entry.Name.Replace('\\', '/');
                var match = Regex.Match(path, @"(?:^|/)runtimes/([^/]+)/native/");
                var assetRid = match.Groups[1].Value;
                Require(!IsPathRooted(path) && !path.Split('/').Contains("..") &&
                    (assetRid == rid || (rid == "osx-arm64" && assetRid == "osx")), $"Invalid native asset: {path}");
                var name = GetFileName(path);
                Require(name.Length > 0 && Directory.EnumerateFiles(publish, "*", SearchOption.AllDirectories)
                    .Any(file => GetFileName(file) == name), $"Missing native asset: {path}");
                skia |= library.Name.Contains("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("skia", StringComparison.OrdinalIgnoreCase);
                count++;
            }
        }
        Require(skia, "No native SkiaSharp asset found.");
        return count;
    }

    static void Startup(string rid, string output, bool xvfb)
    {
        var head = Run("git", ["rev-parse", "--verify", "HEAD"]);
        Require(Regex.IsMatch(head, "^[0-9a-f]{40}$"), "Invalid repository revision.");
        var temp = Directory.CreateTempSubdirectory("mosaica-desktop-probe-");
        try
        {
            var root = temp.FullName;
            var local = temp.CreateSubdirectory("mosaica-local").FullName;
            var external = temp.CreateSubdirectory("external-seed").FullName;
            var scratch = temp.CreateSubdirectory("pack-scratch").FullName;
            Run("dotnet", ["run", "eng/pack.cs", "--", "prepare", scratch]);
            var prepared = Read(Combine(scratch, "prepared.json"));
            var packages = prepared.GetProperty("packages");
            Require(Value(prepared, "head") == head && Value(prepared, "version") == Version &&
                packages.GetArrayLength() == 2, "Prepared packages do not match this revision.");
            foreach (var package in packages.EnumerateArray())
            {
                var file = Value(package, "file");
                Require(GetFileName(file) == $"{Value(package, "id")}.{Version}.nupkg", "Unexpected package name.");
                File.Copy(file, Combine(local, GetFileName(file)));
            }

            var consumer = Value(prepared, "consumer");
            var project = Combine(consumer, Project);
            var text = File.ReadAllText(project);
            Require(!Regex.IsMatch(text, @"(?i)<\s*(ProjectReference|InternalsVisibleTo)\b") &&
                Regex.IsMatch(text, @"<IsPackable>\s*false\s*</IsPackable>") &&
                Regex.IsMatch(text, @"<IsPublishable>\s*false\s*</IsPublishable>") &&
                Regex.IsMatch(text, "Include=\"Mosaica\\.Avalonia\"\\s+Version=\"\\[" + Regex.Escape(Version) + "\\]\""),
                "Invalid package-only consumer project.");
            var (externalCount, packs) = Seed(root, consumer, local, external, rid);

            // Restore again from the two local feeds with an independent empty profile.
            var profile = Combine(root, "isolated");
            Configure(consumer, local, external, false);
            Restore(consumer, profile, rid, false);
            Run("dotnet", ["build", project, "-c", "Release", "--no-restore",
                "-p:DisableImplicitLibraryPacksFolder=true", "--nologo"], profile);
            var sources = CheckRestore(consumer, local, external, profile);
            var publish = Combine(consumer, "publish");
            Run("dotnet", ["publish", project, "-c", "Release", "--runtime", rid, "--self-contained", "false",
                "--no-restore", "-p:IsPublishable=true", "--output", publish, "--nologo"], profile);
            var files = CheckNative(publish, rid);
            CheckRid(rid, RuntimeInformation.RuntimeIdentifier);
            const string log = "package-consumer.log";
            var lines = Run("dotnet", [Combine(publish, "PackageOnlyConsumer.dll"), "--launch", Value(prepared, "hashes")],
                profile, xvfb, log: Combine(output, log)).ReplaceLineEndings("\n").Split('\n');
            foreach (var marker in new[] { "PACKAGE_PUBLIC_API_OK assemblies=14 exportedTypes=34",
                "PACKAGE_SKIA_NATIVE_PIXEL_OK", "PACKAGE_XAML_WINDOW_OK" })
                Require(lines.Contains(marker), $"Missing consumer marker: {marker}.");

            var summary = new
            {
                schemaVersion = 1, packageVersion = Version, repositoryHead = head, runtimeIdentifier = rid,
                runtimeIdentifierObserved = RuntimeInformation.RuntimeIdentifier,
                localPackageCount = packages.GetArrayLength(), restoredMosaicaPackageCount = 2,
                externalPackageCount = externalCount, preseedSource = Preseed,
                preseedSourceCache = "fresh-job-owned-source-cache", preseedRuntimePackCount = packs.Length,
                preseedRuntimePacks = packs, offlineRestore = "exact-two-feeds-no-cache",
                restoreSourcesObserved = sources, nativeAssetsResolved = true, nativeAssetFiles = files,
                trimming = "not-tested", nativeAot = "not-tested", consumerRecord = log, consumerExitCode = 0
            };
            File.WriteAllText(Combine(output, "desktop-probe-summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
        }
        finally { temp.Delete(true); }
    }
}
