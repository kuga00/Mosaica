namespace Mosaica.Rendering.Skia.Tests;

// Runs a test only when every named environment variable is set, and reports a
// skip otherwise. Tests that read data from outside the repository use this so
// that they never pass without running.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class OptInEnvironmentFactAttribute : FactAttribute
{
    public OptInEnvironmentFactAttribute(params string[] variables)
    {
        var missing = variables
            .Where(static name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            .ToArray();
        if (missing.Length > 0)
            Skip = $"Set {string.Join(", ", missing)} to run this opt-in test.";
    }
}
