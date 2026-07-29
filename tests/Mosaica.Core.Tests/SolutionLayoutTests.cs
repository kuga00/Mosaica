using System.Reflection;
using System.Runtime.Versioning;

namespace Mosaica.Core.Tests;

/// <summary>
/// Checks that the solution layout is correct.
/// </summary>
/// <remarks>
/// Not a logic test (this commit has no logic).
/// Checks the output placement from ProjectReference and the TargetFramework
/// per assembly, without a dummy public API.
/// </remarks>
public class SolutionLayoutTests
{
    private static Assembly LoadCoreAssembly() => Assembly.Load("Mosaica.Core");

    [Fact]
    public void CoreAssembly_IsResolvableFromTestProject()
    {
        Assert.Equal("Mosaica.Core", LoadCoreAssembly().GetName().Name);
    }

    [Fact]
    public void CoreAssembly_TargetsNet10()
    {
        var framework = LoadCoreAssembly()
            .GetCustomAttribute<TargetFrameworkAttribute>()!
            .FrameworkName;

        Assert.Equal(".NETCoreApp,Version=v10.0", framework);
    }
}
