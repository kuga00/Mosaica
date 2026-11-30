namespace Mosaica.Control;

internal enum FrameAdmissionReason
{
    Admitted,
    OverlayOnly,
    Disposed,
    NotAdapter,
    Stale,
    IncompleteEmpty,
    CompleteRetained,
    OlderRevision,
    SessionMismatch,
    InvalidationNotNewer,
    NotRicher,
}

internal readonly record struct FrameAdmissionIdentity(
    ulong SnapshotRevision,
    long SessionGeneration,
    long InvalidationSequence,
    bool IsComplete,
    int ItemCount,
    int LabelPlacementCount,
    IReadOnlyList<Guid> BindingIds)
{
    internal int Richness => checked(ItemCount + LabelPlacementCount);
}

internal static class FrameAdmissionPolicy
{
    // Null means the caller must perform the live adapter check. A rejected
    // entry must not acquire the adapter gate just to populate input values.
    internal static FrameAdmissionReason? RejectEntry(bool overlayOnly, bool disposed, bool adapterLive)
    {
        if (overlayOnly) return FrameAdmissionReason.OverlayOnly;
        if (disposed) return FrameAdmissionReason.Disposed;
        if (!adapterLive) return FrameAdmissionReason.NotAdapter;
        return null;
    }

    internal static FrameAdmissionReason? RejectCandidate(bool isCurrent, FrameAdmissionIdentity candidate)
    {
        if (!isCurrent) return FrameAdmissionReason.Stale;
        if (!candidate.IsComplete && candidate.Richness == 0) return FrameAdmissionReason.IncompleteEmpty;
        return null;
    }

    // The caller reads the previously accepted identity only after the two
    // guards pass. Nothing here publishes a frame or owns its resources.
    internal static FrameAdmissionReason Compare(
        FrameAdmissionIdentity candidate, FrameAdmissionIdentity? accepted, bool allowNewerIncomplete)
    {
        if (accepted is not { } current) return FrameAdmissionReason.Admitted;
        if (current.IsComplete && !candidate.IsComplete
            && !(allowNewerIncomplete && candidate.SnapshotRevision > current.SnapshotRevision))
            return FrameAdmissionReason.CompleteRetained;
        if (candidate.SnapshotRevision < current.SnapshotRevision)
            return FrameAdmissionReason.OlderRevision;
        if (candidate.SnapshotRevision == current.SnapshotRevision)
        {
            if (candidate.SessionGeneration != current.SessionGeneration
                || !BindingIdsEqual(candidate.BindingIds, current.BindingIds))
                return FrameAdmissionReason.SessionMismatch;
            if (candidate.InvalidationSequence <= current.InvalidationSequence)
                return FrameAdmissionReason.InvalidationNotNewer;
            if (!current.IsComplete && !candidate.IsComplete && candidate.Richness <= current.Richness)
                return FrameAdmissionReason.NotRicher;
        }
        return FrameAdmissionReason.Admitted;
    }

    internal static bool BindingIdsEqual(IReadOnlyList<Guid> left, IReadOnlyList<Guid> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index]) return false;
        }
        return true;
    }
}
