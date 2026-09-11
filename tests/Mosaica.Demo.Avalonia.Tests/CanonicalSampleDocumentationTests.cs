using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace Mosaica.Demo.Avalonia.Tests;

[Trait("Category", "P8Acceptance")]
public sealed class CanonicalSampleDocumentationTests
{
    [Fact]
    public async Task A9_PublicCompositionSnippetBuildsWithoutSampleReferenceOrFriendAssembly()
    {
        var root = RepoDirectory();
        var readmePath = Path.Combine(root, "samples", "Mosaica.Demo.Avalonia", "README.md");
        var readme = File.ReadAllText(readmePath);
        var blocks = ExtractBlocks(readme);
        var composition = Assert.Single(blocks, static block =>
            string.Equals(block.Info.Trim(), "csharp public-composition", StringComparison.Ordinal));

        AssertPublicOnly(composition.Body);
        var shellBlocks = blocks.Where(static block =>
            block.Info.Trim() is "powershell" or "bash").ToArray();
        Assert.Equal(2, shellBlocks.Length);

        var probeName = "Mosaica.Avalonia.CopyReadyProbe";
        var publicAssemblies = new[]
        {
            "src/Mosaica.UI.Avalonia/bin/Debug/net10.0/Mosaica.UI.Avalonia.dll",
            "src/Mosaica.Control/bin/Debug/net10.0/Mosaica.Control.dll",
            "src/Mosaica.Rendering/bin/Debug/net10.0/Mosaica.Rendering.dll",
            "src/Mosaica.Style/bin/Debug/net10.0/Mosaica.Style.dll",
            "src/Mosaica.Core/bin/Debug/net10.0/Mosaica.Core.dll",
        };
        foreach (var relative in publicAssemblies)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"Expected built public assembly: {path}");
            var assembly = Assembly.LoadFrom(path);
            var friends = assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
                .Select(static attribute => attribute.AssemblyName.Split(',')[0].Trim())
                .ToArray();
            Assert.DoesNotContain(probeName, friends, StringComparer.Ordinal);
        }

        var temp = Path.Combine(Path.GetTempPath(), "mosaica-c2-probe-" + Guid.NewGuid().ToString("N"));
        Assert.False(IsWithin(root, temp));
        Assert.False(Directory.Exists(temp));
        Directory.CreateDirectory(temp);
        var sourcePath = Path.Combine(temp, "CanonicalAvaloniaExample.cs");
        var projectPath = Path.Combine(temp, "CanonicalAvaloniaExample.csproj");
        var nugetConfigPath = Path.Combine(temp, "NuGet.Config");
        try
        {
            File.WriteAllText(sourcePath, composition.Body, new UTF8Encoding(false));
            var uiProject = Path.GetFullPath(Path.Combine(root, "src", "Mosaica.UI.Avalonia", "Mosaica.UI.Avalonia.csproj"));
            var escapedProject = SecurityElement.Escape(uiProject);
            var escapedOutput = SecurityElement.Escape(Path.Combine(temp, "build"));
            var project = $$"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>{{probeName}}</AssemblyName>
    <IsPackable>false</IsPackable>
    <IsPublishable>false</IsPublishable>
    <BaseOutputPath>{{escapedOutput}}</BaseOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="{{escapedProject}}" />
  </ItemGroup>
</Project>
""";
            File.WriteAllText(projectPath, project, new UTF8Encoding(false));
            File.WriteAllText(nugetConfigPath, """
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
  </packageSources>
  <auditSources>
    <clear />
  </auditSources>
</configuration>
""", new UTF8Encoding(false));

            var referencePaths = Regex.Matches(project, "<ProjectReference\\s+Include=\\\"([^\\\"]+)\\\"", RegexOptions.CultureInvariant)
                .Select(static match => match.Groups[1].Value)
                .ToArray();
            Assert.NotEmpty(referencePaths);
            Assert.All(referencePaths, reference =>
            {
                Assert.True(Path.IsPathFullyQualified(reference), reference);
                Assert.StartsWith(Path.Combine(root, "src") + Path.DirectorySeparatorChar,
                    reference, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                Assert.DoesNotContain("samples", reference, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("tests", reference, StringComparison.OrdinalIgnoreCase);
            });
            Assert.DoesNotContain("Mosaica.Demo.Avalonia.Tests", project, StringComparison.Ordinal);

            var result = await RunDotNetAsync(
                temp,
                120_000,
                "build",
                projectPath,
                "--nologo",
                "-p:RestoreIgnoreFailedSources=true",
                "-p:NuGetAudit=false",
                "-p:BuildProjectReferences=false");
            Assert.True(result.Started, result.Output);
            Assert.False(result.TimedOut, result.Output);
            Assert.True(result.ExitCode == 0, result.Output);
        }
        finally
        {
            DeleteDirectoryWithRetry(temp);
        }

        Assert.False(Directory.Exists(temp));
        Assert.False(File.Exists(sourcePath));
        Assert.False(File.Exists(projectPath));
        Assert.False(File.Exists(nugetConfigPath));
    }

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
            "SetContent", "MapMarker", "MapPolyline", "MapPolygon", "StartAsync", "HitTest", "DisposeAsync",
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

    private static async Task<CommandResult> RunDotNetAsync(
        string workingDirectory,
        int timeoutMilliseconds,
        params string[] arguments)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(dotnet) || !File.Exists(dotnet))
        {
            var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            dotnet = !string.IsNullOrWhiteSpace(dotnetRoot)
                ? Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")
                : "dotnet";
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = dotnet,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        Process? process;
        try { process = Process.Start(startInfo); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new CommandResult(false, -1, false, exception.ToString()); }
        if (process is null) return new CommandResult(false, -1, false, "dotnet process did not start.");

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(timeoutMilliseconds);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(5_000); } catch { }
                var outputTask = Task.WhenAll(stdout, stderr);
                var completed = await Task.WhenAny(outputTask, Task.Delay(5_000)).ConfigureAwait(false);
                var output = completed == outputTask
                    ? await outputTask.ConfigureAwait(false)
                    : ["dotnet child output was still draining after timeout.", string.Empty];
                return new CommandResult(true, -1, true, string.Concat(output));
            }

            return new CommandResult(true, process.ExitCode, false, (await stdout) + (await stderr));
        }
    }

    private static string Repo(string relativePath) => Path.Combine(RepoDirectory(), relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static string RepoDirectory() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static bool IsWithin(string parent, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parentPath = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidate).StartsWith(parentPath, comparison);
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        Exception? last = null;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        do
        {
            if (!Directory.Exists(path)) return;
            try
            {
                Directory.Delete(path, recursive: true);
                if (!Directory.Exists(path)) return;
            }
            catch (IOException exception)
            {
                last = exception;
            }
            catch (UnauthorizedAccessException exception)
            {
                last = exception;
            }

            Thread.Sleep(50);
        }
        while (Stopwatch.GetTimestamp() < deadline);

        if (Directory.Exists(path))
            throw new IOException($"Temporary consumer directory could not be deleted: {path}", last);
    }

    private sealed record FencedBlock(string Info, string Body);

    private sealed record CommandResult(bool Started, int ExitCode, bool TimedOut, string Output);
}
