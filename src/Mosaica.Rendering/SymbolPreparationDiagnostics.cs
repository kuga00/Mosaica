namespace Mosaica.Rendering;

/// <summary>
/// Optional scalar diagnostics for the viewport-independent symbol
/// preparation owner.  The runtime only performs the null check when this
/// object is not supplied, so the normal preparation path does not allocate or
/// retain an event history.
/// </summary>
internal sealed class SymbolPreparationDiagnostics
{
    private long _prepareTileBuildStartCount;
    private long _pointPreparationInvocationCount;
    private long _linePreparationInvocationCount;
    private long _preparedDataPublishCount;
    private long _preparedDataRetirementCount;

    internal void RecordPrepareTileBuildStart() => Add(ref _prepareTileBuildStartCount, 1);

    internal void RecordPointPreparationInvocation() => Add(ref _pointPreparationInvocationCount, 1);

    internal void RecordLinePreparationInvocation() => Add(ref _linePreparationInvocationCount, 1);

    internal void RecordPreparedDataPublish() => Add(ref _preparedDataPublishCount, 1);

    internal void RecordPreparedDataRetirement() => Add(ref _preparedDataRetirementCount, 1);

    internal void RecordPreparedDataRetirement(int count) => Add(ref _preparedDataRetirementCount, count);

    internal SymbolPreparationDiagnosticsSnapshot GetSnapshot() => new(
        PrepareTileBuildStartCount: Read(ref _prepareTileBuildStartCount),
        PointPreparationInvocationCount: Read(ref _pointPreparationInvocationCount),
        LinePreparationInvocationCount: Read(ref _linePreparationInvocationCount),
        PreparedDataPublishCount: Read(ref _preparedDataPublishCount),
        PreparedDataRetirementCount: Read(ref _preparedDataRetirementCount));

    private static long Read(ref long location) => Interlocked.Read(ref location);

    private static void Add(ref long location, long amount)
    {
        if (amount <= 0) return;
        while (true)
        {
            var current = Volatile.Read(ref location);
            if (current == long.MaxValue) return;
            var next = amount > long.MaxValue - current ? long.MaxValue : current + amount;
            if (Interlocked.CompareExchange(ref location, next, current) == current) return;
        }
    }
}

internal sealed record SymbolPreparationDiagnosticsSnapshot(
    long PrepareTileBuildStartCount,
    long PointPreparationInvocationCount,
    long LinePreparationInvocationCount,
    long PreparedDataPublishCount,
    long PreparedDataRetirementCount)
{
    // Short aliases keep focused tests readable while preserving one immutable
    // snapshot shape for all consumers.
    internal long BuildStarts => PrepareTileBuildStartCount;
    internal long PointPrepares => PointPreparationInvocationCount;
    internal long LinePrepares => LinePreparationInvocationCount;
    internal long Publishes => PreparedDataPublishCount;
    internal long Retirements => PreparedDataRetirementCount;
}
