namespace Mosaica.Control.Tests;

public sealed class FrameAdmissionPolicyTests
{
    private static readonly Guid[] Bindings = [new(1, 0, 0, new byte[8]), new(2, 0, 0, new byte[8])];
    private static FrameAdmissionIdentity Identity(bool complete = false) =>
        new(10, 20, 30, complete, 2, 1, Bindings);

    [Theory]
    [InlineData("overlay-first", "OverlayOnly", "OverlayOnly")]
    [InlineData("disposed-first", "Disposed", "Disposed")]
    [InlineData("non-adapter", "NotAdapter", "NotAdapter")]
    [InlineData("stale-before-empty", "Stale", "Stale")]
    [InlineData("empty-before-first", "IncompleteEmpty", "IncompleteEmpty")]
    [InlineData("empty-before-newer-exception", "IncompleteEmpty", "IncompleteEmpty")]
    [InlineData("first-empty-complete", "Admitted", "Admitted")]
    [InlineData("first-nonempty-partial", "Admitted", "Admitted")]
    [InlineData("after-complete-newer", "CompleteRetained", "Admitted")]
    [InlineData("after-complete-same", "CompleteRetained", "CompleteRetained")]
    [InlineData("after-complete-older", "CompleteRetained", "CompleteRetained")]
    [InlineData("older", "OlderRevision", "OlderRevision")]
    [InlineData("wrong-generation-before-sequence", "SessionMismatch", "SessionMismatch")]
    [InlineData("wrong-binding-order", "SessionMismatch", "SessionMismatch")]
    [InlineData("missing-binding", "SessionMismatch", "SessionMismatch")]
    [InlineData("same-sequence-before-richness", "InvalidationNotNewer", "InvalidationNotNewer")]
    [InlineData("old-sequence", "InvalidationNotNewer", "InvalidationNotNewer")]
    [InlineData("equal-richness-despite-more-items", "NotRicher", "NotRicher")]
    [InlineData("less-richness", "NotRicher", "NotRicher")]
    [InlineData("richer", "Admitted", "Admitted")]
    [InlineData("complete-not-richer", "Admitted", "Admitted")]
    [InlineData("new-revision-ignores-relative-session-and-sequence", "Admitted", "Admitted")]
    public void EarliestReasonWinsForBothBranches(string row, string normal, string exceptional)
    {
        var candidate = Identity() with { InvalidationSequence = 31 };
        FrameAdmissionIdentity? accepted = Identity();
        var isCurrent = row is not ("stale-before-empty" or "overlay-first");
        var disposed = row is "overlay-first" or "disposed-first";
        var adapterLive = row is not ("overlay-first" or "disposed-first" or "non-adapter");
        switch (row)
        {
            case "stale-before-empty":
            case "empty-before-first":
                candidate = candidate with { ItemCount = 0, LabelPlacementCount = 0 };
                accepted = null;
                break;
            case "empty-before-newer-exception":
                candidate = candidate with { ItemCount = 0, LabelPlacementCount = 0, SnapshotRevision = 11 };
                accepted = Identity(complete: true);
                break;
            case "first-empty-complete":
                candidate = candidate with { ItemCount = 0, LabelPlacementCount = 0, IsComplete = true };
                accepted = null;
                break;
            case "first-nonempty-partial":
                accepted = null;
                break;
            case "after-complete-newer":
                candidate = candidate with { SnapshotRevision = 11 };
                accepted = Identity(complete: true);
                break;
            case "after-complete-older":
                candidate = candidate with { SnapshotRevision = 9 };
                accepted = Identity(complete: true);
                break;
            case "after-complete-same":
                accepted = Identity(complete: true);
                break;
            case "older":
                candidate = candidate with { SnapshotRevision = 9, IsComplete = true };
                break;
            case "wrong-generation-before-sequence":
                candidate = candidate with { SessionGeneration = 21, InvalidationSequence = 30 };
                break;
            case "wrong-binding-order":
                candidate = candidate with { BindingIds = [Bindings[1], Bindings[0]] };
                break;
            case "missing-binding":
                candidate = candidate with { BindingIds = [Bindings[0]] };
                break;
            case "same-sequence-before-richness":
                candidate = candidate with { InvalidationSequence = 30 };
                break;
            case "old-sequence":
                candidate = candidate with { InvalidationSequence = 29, IsComplete = true };
                break;
            case "equal-richness-despite-more-items":
                candidate = candidate with { ItemCount = 3, LabelPlacementCount = 0 };
                break;
            case "less-richness":
                candidate = candidate with { ItemCount = 1, LabelPlacementCount = 0 };
                break;
            case "richer":
                candidate = candidate with { LabelPlacementCount = 2 };
                break;
            case "complete-not-richer":
                candidate = candidate with { IsComplete = true, ItemCount = 0, LabelPlacementCount = 0 };
                break;
            case "new-revision-ignores-relative-session-and-sequence":
                candidate = candidate with { SnapshotRevision = 11, SessionGeneration = 19, InvalidationSequence = 29, BindingIds = [] };
                break;
        }

        foreach (var (allow, expected) in new[] { (false, normal), (true, exceptional) })
        {
            var reason = FrameAdmissionPolicy.RejectEntry(row == "overlay-first", disposed, adapterLive)
                ?? FrameAdmissionPolicy.RejectCandidate(isCurrent, candidate)
                ?? FrameAdmissionPolicy.Compare(candidate, accepted, allow);
            Assert.Equal(expected, reason.ToString());
            Assert.Equal(expected == "Admitted", reason == FrameAdmissionReason.Admitted);
        }
    }
}
