using System.Runtime.CompilerServices;

namespace Mosaica.Core.Sources;

internal enum ResourceLoadIssue
{
    Unspecified,
    MultipleTileUrls,
}

internal static class ResourceLoadExceptionInfo
{
    private sealed record Entry(ResourceLoadIssue Issue);

    private static readonly ConditionalWeakTable<Exception, Entry> Issues = new();

    internal static T Mark<T>(T exception, ResourceLoadIssue issue) where T : Exception
    {
        Issues.Add(exception, new(issue));
        return exception;
    }

    internal static ResourceLoadIssue? GetIssue(Exception exception) =>
        Issues.TryGetValue(exception, out var entry) ? entry.Issue : null;
}
