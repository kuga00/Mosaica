namespace Mosaica.Packaging.Tests;

internal sealed class WindowsPowerShellFactAttribute : FactAttribute
{
    public WindowsPowerShellFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Requires pwsh or powershell.exe on Windows.";
    }
}
