using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// UI-independent composition of the existing point-label planner and Skia
/// label renderer.  The pass is owned by one runtime binding generation and
/// is used only while a frame-build permit is held.
/// </summary>
internal sealed class SkiaLabelFramePass
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ResolvedLabelFramePlan<SkiaPreparedTile>, CompositePointFrameBuildAttempt> _attemptCounts = new();
    private readonly AsyncLocal<CompositePointFrameBuildAttempt?> _activeAttempt = new();
    internal SkiaLabelFramePass(
        SymbolPreparationRuntime runtime,
        SkiaTileRenderer renderer,
        PointLabelCandidatePlannerTestHooks? candidateHooks = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(renderer);
        Planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime, candidateHooks),
            static tile => tile.PreparedSymbols,
            new LabelFramePlannerTestHooks
            {
                BeforeResolver = ObserveCollisionResolver,
            });
        Renderer = renderer;
        Runtime = runtime;
    }

    internal PointTextLabelFramePlanner<SkiaPreparedTile> Planner { get; }
    internal SkiaTileRenderer Renderer { get; }
    internal SymbolPreparationRuntime Runtime { get; }
    internal (int PlannerCalls, int CollisionResolverCalls) GetAttemptCountsForTesting(
        ResolvedLabelFramePlan<SkiaPreparedTile> attempt) =>
        _attemptCounts.TryGetValue(attempt, out var counts)
            ? (Volatile.Read(ref counts.PlannerCalls), Volatile.Read(ref counts.CollisionResolverCalls))
            : (0, 0);

    internal ResolvedLabelFramePlan<SkiaPreparedTile> PrepareCompositePointFrame(
        CompositePointFrameBuildAttempt attempt,
        IReadOnlyList<LabelFrameItem<SkiaPreparedTile>> items,
        ViewportSnapshot viewport,
        LabelPathPresentationLease? presentationLease,
        HostingFrameId hostingFrame,
        FrameBuildPermit permit,
        CancellationToken cancellationToken,
        Func<FrameAssetDemandReadiness, IDisposable?>? afterAssetsPrepared = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        Interlocked.Increment(ref attempt.PlannerCalls);
        var prior = _activeAttempt.Value;
        _activeAttempt.Value = attempt;
        try
        {
            var plan = afterAssetsPrepared is not null
                ? Planner.PrepareFrameWithAssetReadiness(items, viewport, hostingFrame, presentationLease,
                    permit, cancellationToken, afterAssetsPrepared)
                : presentationLease is not null
                ? Planner.PrepareFrame(items, viewport, presentationLease, permit, cancellationToken)
                : Planner.PrepareFrame(items, viewport, hostingFrame, permit, cancellationToken);
            _attemptCounts.Add(plan, attempt);
            return plan;
        }
        finally
        {
            _activeAttempt.Value = prior;
        }
    }

    private void ObserveCollisionResolver()
    {
        if (_activeAttempt.Value is { } counts)
        {
            Interlocked.Increment(ref counts.CollisionResolverCalls);
        }
    }

}

internal sealed class CompositePointFrameBuildAttempt
{
    internal int PermitAcquires;
    internal int PermitReleases;
    internal int PlannerCalls;
    internal int CollisionResolverCalls;
    internal (int PlannerCalls, int CollisionResolverCalls) Snapshot =>
        (Volatile.Read(ref PlannerCalls), Volatile.Read(ref CollisionResolverCalls));
    internal (int Acquires, int Releases) PermitSnapshot =>
        (Volatile.Read(ref PermitAcquires), Volatile.Read(ref PermitReleases));
}
