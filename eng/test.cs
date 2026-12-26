#:property PublishAot=false

using System.Diagnostics;
using System.Text.Json;

const string usage = "Usage: dotnet run eng/test.cs [-- --results <directory>]";
if (args is ["--help"])
{
    Console.WriteLine(usage);
    Console.WriteLine("Run all CI test projects in Release from the repository root. Optionally save one TRX per project.");
    return 0;
}
if (args is not ([] or ["--results", _]))
{
    Console.Error.WriteLine(usage);
    return 1;
}

string[] projects =
[
    "Core", "Core.Http", "Style", "Style.Http", "Rendering", "Rendering.Skia",
    "Control", "Control.Http", "Control.PmTiles", "Hosting.Skia",
    "PmTiles", "PmTiles.Http", "PmTiles.Io", "UI.Avalonia", "Packaging"
];

try
{
    var expected = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText("global.json"))
        .GetProperty("sdk").GetProperty("version").GetString();
    using var sdk = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
    var actual = sdk.StandardOutput.ReadToEnd().Trim();
    sdk.WaitForExit();
    if (sdk.ExitCode != 0 || actual != expected)
        throw new InvalidOperationException($"Expected SDK {expected}, found {actual}.");

    var failures = new List<string>();
    foreach (var name in projects)
    {
        var project = $"Mosaica.{name}.Tests";
        var info = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "test", $"tests/{project}/{project}.csproj", "-c", "Release", "--verbosity", "quiet",
                "--logger", "console;verbosity=minimal" }
        };
        if (args is ["--results", var directory])
        {
            info.ArgumentList.Add("--results-directory");
            info.ArgumentList.Add(Path.GetFullPath(directory));
            info.ArgumentList.Add("--logger");
            info.ArgumentList.Add($"trx;LogFileName={name}.trx");
        }
        Console.WriteLine($"Testing {project}...");
        using var process = Process.Start(info)!;
        process.WaitForExit();
        if (process.ExitCode != 0) failures.Add(project);
    }
    if (failures.Count != 0)
        throw new InvalidOperationException($"Failed projects: {string.Join(", ", failures)}");
    Console.WriteLine($"All {projects.Length} test projects passed.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"CI tests failed: {ex.Message}");
    return 1;
}
