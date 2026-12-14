using Mosaica.Core;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal enum LabelRole
{
    Text = 0,
    Icon = 1,
}

internal readonly record struct StableSourceLayerIdentity(
    string SourceId,
    string StyleLayerId) : IComparable<StableSourceLayerIdentity>
{
    public int CompareTo(StableSourceLayerIdentity other)
    {
        var result = StringComparer.Ordinal.Compare(SourceId, other.SourceId);
        return result != 0
            ? result
            : StringComparer.Ordinal.Compare(StyleLayerId, other.StyleLayerId);
    }
}

internal readonly record struct StableGroupOrderKey(
    StableSourceLayerIdentity SourceLayerIdentity,
    TilePlacement TilePlacement,
    long FeatureStableOrdinal,
    int LabelInstanceOrdinal,
    Guid BindingId = default,
    TilePlacement? LineLayoutPlacement = null) : IComparable<StableGroupOrderKey>
{
    internal StableGroupOrderKey(
        string sourceId,
        string styleLayerId,
        TilePlacement tilePlacement,
        long featureStableOrdinal,
        int labelInstanceOrdinal)
        : this(
            new StableSourceLayerIdentity(sourceId, styleLayerId),
            tilePlacement,
            featureStableOrdinal,
            labelInstanceOrdinal,
            Guid.Empty)
    {
    }

    public int CompareTo(StableGroupOrderKey other)
    {
        var result = SourceLayerIdentity.CompareTo(other.SourceLayerIdentity);
        if (result != 0)
        {
            return result;
        }

        result = TilePlacement.Tile.Z.CompareTo(other.TilePlacement.Tile.Z);
        if (result != 0)
        {
            return result;
        }

        result = TilePlacement.Tile.X.CompareTo(other.TilePlacement.Tile.X);
        if (result != 0)
        {
            return result;
        }

        result = TilePlacement.Tile.Y.CompareTo(other.TilePlacement.Tile.Y);
        if (result != 0)
        {
            return result;
        }

        result = TilePlacement.Wrap.CompareTo(other.TilePlacement.Wrap);
        if (result != 0)
        {
            return result;
        }

        // Keep the key a total order even for a data-driven layer mixing
        // split lines with an unsplit point/line-center branch.
        result = LineLayoutPlacement.HasValue.CompareTo(other.LineLayoutPlacement.HasValue);
        if (result != 0) return result;
        if (LineLayoutPlacement is { } child && other.LineLayoutPlacement is { } otherChild)
        {
            result = otherChild.Tile.Y.CompareTo(child.Tile.Y);
            if (result != 0) return result;
            result = otherChild.Tile.X.CompareTo(child.Tile.X);
            if (result != 0) return result;
        }

        result = FeatureStableOrdinal.CompareTo(other.FeatureStableOrdinal);
        if (result != 0) return result;

        result = LabelInstanceOrdinal.CompareTo(other.LabelInstanceOrdinal);
        return result != 0 ? result : BindingId.CompareTo(other.BindingId);
    }

    internal int CompareViewportYTie(StableGroupOrderKey other, bool placement)
    {
        var result = (this with { FeatureStableOrdinal = 0, LabelInstanceOrdinal = 0 })
            .CompareTo(other with { FeatureStableOrdinal = 0, LabelInstanceOrdinal = 0 });
        if (result != 0) return result;
        result = placement ? FeatureStableOrdinal.CompareTo(other.FeatureStableOrdinal)
            : other.FeatureStableOrdinal.CompareTo(FeatureStableOrdinal);
        return result != 0 ? result : placement ? other.LabelInstanceOrdinal.CompareTo(LabelInstanceOrdinal)
            : LabelInstanceOrdinal.CompareTo(other.LabelInstanceOrdinal);
    }
}

internal readonly struct CollisionBounds : IEquatable<CollisionBounds>
{
    internal CollisionBounds(double left, double top, double right, double bottom)
    {
        if (!double.IsFinite(left)
            || !double.IsFinite(top)
            || !double.IsFinite(right)
            || !double.IsFinite(bottom))
        {
            throw new ArgumentOutOfRangeException(nameof(left), "Collision bounds must be finite.");
        }

        Left = Math.Min(left, right);
        Top = Math.Min(top, bottom);
        Right = Math.Max(left, right);
        Bottom = Math.Max(top, bottom);
    }

    internal double Left { get; }
    internal double Top { get; }
    internal double Right { get; }
    internal double Bottom { get; }

    private bool IsEmpty => Left == Right || Top == Bottom;

    internal bool Intersects(CollisionBounds other) =>
        !IsEmpty
        && !other.IsEmpty
        && Left < other.Right
        && other.Left < Right
        && Top < other.Bottom
        && other.Top < Bottom;

    public bool Equals(CollisionBounds other) =>
        Left == other.Left
        && Top == other.Top
        && Right == other.Right
        && Bottom == other.Bottom;

    public override bool Equals(object? obj) => obj is CollisionBounds other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);

    public static bool operator ==(CollisionBounds left, CollisionBounds right) => left.Equals(right);

    public static bool operator !=(CollisionBounds left, CollisionBounds right) => !left.Equals(right);
}

internal readonly record struct FrameLabelCandidate(
    string GroupId,
    int VariantId,
    LabelRole Role,
    WorldXY AnchorWorld,
    ScreenPoint ScreenAnchor,
    CollisionBounds CollisionBounds,
    double? SortKey,
    int LayerIndex,
    StableGroupOrderKey StableGroupOrderKey,
    bool Optional = false,
    bool AllowOverlap = false,
    bool IgnorePlacement = false,
    LineRepeatDisplayIdentity? LineRepeatDisplayIdentity = null,
    CollisionFootprint? CollisionFootprint = null,
    CompositeLabelIdentity? CompositeIdentity = null,
    bool ViewportYPlacement = false,
    SymbolAnchor? VariableAnchor = null);

internal readonly record struct ResolvedLabelPlacement(
    FrameLabelCandidate Candidate,
    ScreenPoint ScreenPosition);

internal readonly record struct LabelCollisionObservation(
    string GroupId,
    int VariantId,
    LabelRole Role,
    bool Placeable,
    bool Optional,
    bool AllowOverlap,
    bool IgnorePlacement,
    int OccupiedCount,
    bool Selected,
    FrameLabelCandidate? BlockingCandidate = null);

internal sealed class LabelCollisionIndex
{
    private readonly List<CollisionBounds> _occupied = [];
    private readonly List<CollisionFootprint> _footprints = [];
    private readonly List<FrameLabelCandidate?>? _owners;

    internal LabelCollisionIndex(
        IEnumerable<CollisionBounds>? initial = null,
        bool trackOwners = false)
    {
        _owners = trackOwners ? [] : null;
        if (initial is not null)
        {
            foreach (var bounds in initial)
            {
                _occupied.Add(bounds);
                _footprints.Add(CollisionFootprint.Rigid(bounds));
                _owners?.Add(null);
            }
        }
    }

    internal int Count => _occupied.Count;

    internal IReadOnlyList<CollisionBounds> Occupied => _occupied.AsReadOnly();

    internal bool IsPlaceable(CollisionBounds bounds)
        => IsPlaceable(CollisionFootprint.Rigid(bounds));

    internal bool IsPlaceable(CollisionFootprint footprint)
    {
        foreach (var occupied in _footprints)
        {
            if (occupied.Intersects(footprint))
            {
                return false;
            }
        }

        return true;
    }

    internal bool TryGetFirstBlocking(
        CollisionBounds bounds,
        out FrameLabelCandidate? blockingCandidate)
        => TryGetFirstBlocking(CollisionFootprint.Rigid(bounds), out blockingCandidate);

    internal bool TryGetFirstBlocking(
        CollisionFootprint footprint,
        out FrameLabelCandidate? blockingCandidate)
    {
        blockingCandidate = null;
        for (var index = 0; index < _occupied.Count; index++)
        {
            if (!_footprints[index].Intersects(footprint)) continue;
            blockingCandidate = _owners is null || index >= _owners.Count
                ? null
                : _owners[index];
            return true;
        }

        return false;
    }

    internal void Insert(CollisionBounds bounds)
    {
        _occupied.Add(bounds);
        _footprints.Add(CollisionFootprint.Rigid(bounds));
        _owners?.Add(null);
    }

    internal void Insert(FrameLabelCandidate candidate)
    {
        _occupied.Add(candidate.CollisionBounds);
        _footprints.Add(candidate.CollisionFootprint is { } curved
            && curved.UnionBounds == candidate.CollisionBounds
                ? curved
                : CollisionFootprint.Rigid(candidate.CollisionBounds));
        _owners?.Add(candidate);
    }
}

internal static class LabelCandidateResolver
{
    internal static IReadOnlyList<ResolvedLabelPlacement> Resolve(
        IReadOnlyList<FrameLabelCandidate> candidates,
        LabelCollisionIndex collisionIndex,
        Action<LabelCollisionObservation>? observer = null,
        LabelFrameDiagnostics? diagnostics = null,
        IReadOnlyDictionary<string, SymbolAnchor>? previous = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(collisionIndex);

        diagnostics?.RecordCollisionResolvePass();
        Validate(candidates);
        var groups = Group(candidates, previous)
            .OrderBy(group => group, CandidateGroupComparer.Instance)
            .ToArray();
        var resolved = new List<ResolvedLabelPlacement>(candidates.Count);

        foreach (var group in groups)
        {
            var selected = SelectVariant(group, collisionIndex, observer, diagnostics);
            if (selected is null)
            {
                continue;
            }

            foreach (var candidate in selected.Survivors.OrderBy(candidate => candidate.Role))
            {
                resolved.Add(new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor));
                if (!candidate.IgnorePlacement)
                {
                    collisionIndex.Insert(candidate);
                }
            }
        }

        diagnostics?.RecordCollisionWinners(resolved.Count);
        return resolved.AsReadOnly();
    }

    private static void Validate(IReadOnlyList<FrameLabelCandidate> candidates)
    {
        var seenCandidates = new HashSet<(string GroupId, int VariantId, LabelRole Role)>();
        var groups = new Dictionary<string, List<FrameLabelCandidate>>(StringComparer.Ordinal);
        var stableKeys = new Dictionary<StableGroupOrderKey, string>();

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.GroupId))
            {
                throw new ArgumentException("GroupId must not be empty.", nameof(candidates));
            }

            if (candidate.VariantId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), "VariantId must not be negative.");
            }

            if (!Enum.IsDefined(candidate.Role))
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), "Role is not supported.");
            }

            if (candidate.SortKey is { } sortKey && !double.IsFinite(sortKey))
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), "SortKey must be finite.");
            }

            if (!seenCandidates.Add((candidate.GroupId, candidate.VariantId, candidate.Role)))
            {
                throw new ArgumentException(
                    "A group cannot contain duplicate (GroupId, VariantId, Role) candidates.",
                    nameof(candidates));
            }

            if (stableKeys.TryGetValue(candidate.StableGroupOrderKey, out var existingGroup)
                && !string.Equals(existingGroup, candidate.GroupId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "StableGroupOrderKey must be unique across groups.",
                    nameof(candidates));
            }

            stableKeys[candidate.StableGroupOrderKey] = candidate.GroupId;
            if (!groups.TryGetValue(candidate.GroupId, out var group))
            {
                group = [];
                groups.Add(candidate.GroupId, group);
            }

            group.Add(candidate);
        }

        foreach (var group in groups.Values)
        {
            ValidateGroup(group, candidates);
        }
    }

    private static void ValidateGroup(
        IReadOnlyList<FrameLabelCandidate> group,
        IReadOnlyList<FrameLabelCandidate> allCandidates)
    {
        var first = group[0];
        foreach (var candidate in group)
        {
            if (candidate.LayerIndex != first.LayerIndex
                || candidate.StableGroupOrderKey != first.StableGroupOrderKey
                || candidate.SortKey != first.SortKey)
            {
                throw new ArgumentException(
                    "LayerIndex, SortKey, and StableGroupOrderKey must be group-level values.",
                    nameof(allCandidates));
            }
        }

        var roleSets = group
            .GroupBy(candidate => candidate.VariantId)
            .Select(variant => variant.Select(candidate => candidate.Role).ToHashSet())
            .ToArray();
        var expectedRoles = roleSets[0];
        if (roleSets.Any(roles => !roles.SetEquals(expectedRoles)))
        {
            throw new ArgumentException(
                "Every variant in a group must contain the same role set.",
                nameof(allCandidates));
        }

        foreach (var role in expectedRoles)
        {
            var firstRole = group.First(candidate => candidate.Role == role);
            if (group.Any(candidate => candidate.Role == role
                && (candidate.Optional != firstRole.Optional
                    || candidate.AllowOverlap != firstRole.AllowOverlap
                    || candidate.IgnorePlacement != firstRole.IgnorePlacement)))
            {
                throw new ArgumentException(
                    "Optional, AllowOverlap, and IgnorePlacement must be consistent for a role across variants.",
                    nameof(allCandidates));
            }
        }
    }

    private static IEnumerable<CandidateGroup> Group(IReadOnlyList<FrameLabelCandidate> candidates, IReadOnlyDictionary<string, SymbolAnchor>? previous) =>
        candidates
            .GroupBy(candidate => candidate.GroupId, StringComparer.Ordinal)
            .Select(group => new CandidateGroup(
                group.Key,
                group
                    .GroupBy(candidate => candidate.VariantId)
                    .OrderByDescending(variant => previous is { Count: > 0 }
                        && previous.TryGetValue(group.Key, out var anchor)
                        && variant.Any(candidate => candidate.VariableAnchor == anchor))
                    .ThenBy(variant => variant.Key)
                    .Select(variant => new CandidateVariant(
                        variant.Key,
                        variant.OrderBy(candidate => candidate.Role).ToArray()))
                    .ToArray(),
                group.First()));

    private static CandidateVariantSelection? SelectVariant(
        CandidateGroup group,
        LabelCollisionIndex collisionIndex,
        Action<LabelCollisionObservation>? observer,
        LabelFrameDiagnostics? diagnostics)
    {
        var evaluations = group.Variants
            .Select(variant => EvaluateVariant(variant, collisionIndex, observer, diagnostics))
            .ToArray();

        var complete = evaluations.FirstOrDefault(evaluation => evaluation.IsComplete);
        if (complete is not null)
        {
            NotifySelection(observer, complete);
            return complete;
        }

        var partial = evaluations.FirstOrDefault(evaluation => evaluation.IsValidPartial);
        if (partial is not null)
        {
            NotifySelection(observer, partial);
        }
        else
        {
            foreach (var evaluation in evaluations)
            {
                NotifySelection(observer, evaluation, rejected: true);
            }
        }

        return partial;
    }

    private static CandidateVariantSelection EvaluateVariant(
        CandidateVariant variant,
        LabelCollisionIndex collisionIndex,
        Action<LabelCollisionObservation>? observer,
        LabelFrameDiagnostics? diagnostics)
    {
        var survivors = new List<FrameLabelCandidate>(variant.Candidates.Count);
        var requiredFailure = false;
        foreach (var candidate in variant.Candidates)
        {
            diagnostics?.RecordCollisionCandidateEvaluation();
            var footprint = candidate.CollisionFootprint is { } curved
                && curved.UnionBounds == candidate.CollisionBounds
                    ? curved
                    : CollisionFootprint.Rigid(candidate.CollisionBounds);
            var placeable = candidate.AllowOverlap
                || collisionIndex.IsPlaceable(footprint);
            FrameLabelCandidate? blockingCandidate = null;
            if (!placeable)
            {
                collisionIndex.TryGetFirstBlocking(footprint, out blockingCandidate);
            }
            Notify(observer, new LabelCollisionObservation(
                candidate.GroupId,
                variant.VariantId,
                candidate.Role,
                placeable,
                candidate.Optional,
                candidate.AllowOverlap,
                candidate.IgnorePlacement,
                collisionIndex.Count,
                false,
                blockingCandidate));
            if (placeable)
            {
                survivors.Add(candidate);
            }
            else if (!candidate.Optional)
            {
                requiredFailure = true;
            }
        }

        return new CandidateVariantSelection(
            variant.VariantId,
            survivors,
            survivors.Count == variant.Candidates.Count,
            !requiredFailure && survivors.Count > 0);
    }

    private static void NotifySelection(
        Action<LabelCollisionObservation>? observer,
        CandidateVariantSelection selection,
        bool rejected = false)
    {
        foreach (var candidate in selection.Survivors)
        {
            Notify(observer, new LabelCollisionObservation(
                candidate.GroupId,
                selection.VariantId,
                candidate.Role,
                Placeable: true,
                Optional: candidate.Optional,
                AllowOverlap: candidate.AllowOverlap,
                IgnorePlacement: candidate.IgnorePlacement,
                OccupiedCount: 0,
                Selected: !rejected));
        }
    }

    private static void Notify(
        Action<LabelCollisionObservation>? observer,
        LabelCollisionObservation observation)
    {
        if (observer is null) return;
        try
        {
            observer(observation);
        }
        catch
        {
            // The observer is diagnostics only and cannot affect collision
            // selection or the rendering result.
        }
    }

    private sealed record CandidateGroup(
        string GroupId,
        IReadOnlyList<CandidateVariant> Variants,
        FrameLabelCandidate Representative);

    private sealed record CandidateVariant(
        int VariantId,
        IReadOnlyList<FrameLabelCandidate> Candidates);

    private sealed record CandidateVariantSelection(
        int VariantId,
        IReadOnlyList<FrameLabelCandidate> Survivors,
        bool IsComplete,
        bool IsValidPartial);

    private sealed class CandidateGroupComparer : IComparer<CandidateGroup>
    {
        internal static CandidateGroupComparer Instance { get; } = new();

        public int Compare(CandidateGroup? x, CandidateGroup? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var result = y.Representative.LayerIndex.CompareTo(x.Representative.LayerIndex);
            if (result != 0)
            {
                return result;
            }

            result = CompareSortKey(x.Representative.SortKey, y.Representative.SortKey);
            if (result != 0)
            {
                return result;
            }

            result = x.Representative.ViewportYPlacement && y.Representative.ViewportYPlacement
                ? x.Representative.StableGroupOrderKey.CompareViewportYTie(y.Representative.StableGroupOrderKey, placement: true)
                : x.Representative.StableGroupOrderKey.CompareTo(y.Representative.StableGroupOrderKey);
            return result != 0
                ? result
                : StringComparer.Ordinal.Compare(x.GroupId, y.GroupId);
        }

        private static int CompareSortKey(double? x, double? y)
        {
            if (x.HasValue != y.HasValue)
            {
                return x.HasValue ? -1 : 1;
            }

            return x.HasValue ? x.Value.CompareTo(y!.Value) : 0;
        }
    }
}
