namespace Mosaica.Demo.Avalonia;

/// <summary>Queues the complete composition operation away from Avalonia.</summary>
internal static class SampleCompositionWorker
{
    internal static Task<T> RunAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Task.Run(operation, cancellationToken);
    }
}
