namespace Mosaica.Rendering;

/// <summary>
/// Optional scalar diagnostics for one label-frame build.  The object retains
/// only saturating counters; it never stores candidate identities, payloads,
/// callbacks, or frame history.  Callers use a null check at each observation
/// point so the diagnostics-off path does not allocate or synchronize.
/// </summary>
internal sealed class LabelFrameDiagnostics
{
    private long _candidateFramePassCount;
    private long _pointCandidateMaterializationCount;
    private long _lineCandidateMaterializationCount;
    private long _linePhaseResolveAttemptCount;
    private long _linePhaseReplayCount;
    private long _collisionResolvePassCount;
    private long _collisionCandidateEvaluationCount;
    private long _collisionWinnerCount;

    internal void RecordCandidateFramePass() => Add(ref _candidateFramePassCount, 1);

    internal void RecordPointCandidateMaterialization(int count = 1) =>
        Add(ref _pointCandidateMaterializationCount, count);

    internal void RecordLineCandidateMaterialization(int count = 1) =>
        Add(ref _lineCandidateMaterializationCount, count);

    internal void RecordLinePhaseResolveAttempt() =>
        Add(ref _linePhaseResolveAttemptCount, 1);

    internal void RecordLinePhaseReplay() => Add(ref _linePhaseReplayCount, 1);

    internal void RecordCollisionResolvePass() => Add(ref _collisionResolvePassCount, 1);

    internal void RecordCollisionCandidateEvaluation(int count = 1) =>
        Add(ref _collisionCandidateEvaluationCount, count);

    internal void RecordCollisionWinners(int count) => Add(ref _collisionWinnerCount, count);

    internal LabelFrameDiagnosticsSnapshot GetSnapshot() => new(
        CandidateFramePassCount: Read(ref _candidateFramePassCount),
        PointCandidateMaterializationCount: Read(ref _pointCandidateMaterializationCount),
        LineCandidateMaterializationCount: Read(ref _lineCandidateMaterializationCount),
        LinePhaseResolveAttemptCount: Read(ref _linePhaseResolveAttemptCount),
        LinePhaseReplayCount: Read(ref _linePhaseReplayCount),
        CollisionResolvePassCount: Read(ref _collisionResolvePassCount),
        CollisionCandidateEvaluationCount: Read(ref _collisionCandidateEvaluationCount),
        CollisionWinnerCount: Read(ref _collisionWinnerCount));

    private static long Read(ref long location) => Interlocked.Read(ref location);

    private static void Add(ref long location, long amount)
    {
        if (amount <= 0) return;
        while (true)
        {
            var current = Volatile.Read(ref location);
            if (current == long.MaxValue) return;
            var next = amount > long.MaxValue - current
                ? long.MaxValue
                : current + amount;
            if (Interlocked.CompareExchange(ref location, next, current) == current) return;
        }
    }
}

internal sealed record LabelFrameDiagnosticsSnapshot(
    long CandidateFramePassCount,
    long PointCandidateMaterializationCount,
    long LineCandidateMaterializationCount,
    long LinePhaseResolveAttemptCount,
    long LinePhaseReplayCount,
    long CollisionResolvePassCount,
    long CollisionCandidateEvaluationCount,
    long CollisionWinnerCount)
{
    internal long CandidatePasses => CandidateFramePassCount;
    internal long PointCandidates => PointCandidateMaterializationCount;
    internal long LineCandidates => LineCandidateMaterializationCount;
    internal long LinePhaseAttempts => LinePhaseResolveAttemptCount;
    internal long LinePhaseReplays => LinePhaseReplayCount;
    internal long CollisionPasses => CollisionResolvePassCount;
    internal long CollisionEvaluations => CollisionCandidateEvaluationCount;
    internal long CollisionWinners => CollisionWinnerCount;
}
