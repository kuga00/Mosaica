namespace Mosaica.Control;

internal static class AttributionAggregator
{
    public static AttributionResolution Resolve(
        IReadOnlyList<AttributionRequirement> requirements,
        IReadOnlyList<AttributionContribution> contributions,
        AttributionPolicy policy)
    {
        var requirementSnapshot = AttributionValidation.Snapshot(requirements, nameof(requirements));
        var contributionSnapshot = AttributionValidation.Snapshot(contributions, nameof(contributions));
        AttributionValidation.Enum(policy, nameof(policy));
        ValidateRequirements(requirementSnapshot);
        ValidateSequences(contributionSnapshot);
        foreach (var contribution in contributionSnapshot)
            ValidateProvenance(contribution.Key.Kind, new[] { contribution });

        var issues = new List<AttributionIssue>();
        var entries = new List<AttributionEntry>();
        var covered = new List<AttributionResourceKey>();
        var state = AttributionComplianceState.Resolved;

        foreach (var requirement in requirementSnapshot)
        {
            var exact = contributionSnapshot
                .Where(contribution => contribution.Key.Equals(requirement.Key))
                .OrderBy(contribution => Priority(requirement.Key.Kind, contribution.InputKind))
                .ThenBy(contribution => contribution.InputSequence)
                .ToArray();
            var hasMismatch = contributionSnapshot.Any(contribution =>
                !contribution.Key.Equals(requirement.Key)
                && contribution.Key.Kind == requirement.Key.Kind
                && string.Equals(contribution.Key.ResourceId, requirement.Key.ResourceId, StringComparison.Ordinal));
            ResolveRequirement(requirement, exact, hasMismatch, entries, issues, covered, ref state);
        }

        foreach (var contribution in contributionSnapshot.Where(contribution =>
                     !requirementSnapshot.Any(requirement => requirement.Key.Equals(contribution.Key))))
        {
            var mismatch = requirementSnapshot.FirstOrDefault(requirement =>
                requirement.Key.Kind == contribution.Key.Kind
                && string.Equals(requirement.Key.ResourceId, contribution.Key.ResourceId, StringComparison.Ordinal));
            if (mismatch is not null)
            {
                issues.Add(new AttributionIssue(
                    AttributionIssueKind.BindingMismatch,
                    contribution.Key,
                    "Contribution identity does not match the required resource binding.",
                    new[] { contribution.InputKind }));
            }
            else
            {
                issues.Add(new AttributionIssue(
                    AttributionIssueKind.Extra,
                    contribution.Key,
                    "Contribution has no corresponding resource requirement.",
                    new[] { contribution.InputKind }));
            }
            state = Merge(state, policy == AttributionPolicy.RequireResolved
                ? AttributionComplianceState.Invalid
                : AttributionComplianceState.HasUnknown);
        }

        return new AttributionResolution(state, entries, issues, covered);
    }

    private static void ResolveRequirement(
        AttributionRequirement requirement,
        IReadOnlyList<AttributionContribution> exact,
        bool hasMismatch,
        List<AttributionEntry> entries,
        List<AttributionIssue> issues,
        List<AttributionResourceKey> covered,
        ref AttributionComplianceState state)
    {
        var invalid = exact.Where(static contribution => contribution.InvalidReason is not null).ToArray();
        if (invalid.Length > 0)
        {
            issues.Add(new AttributionIssue(
                AttributionIssueKind.Invalid,
                requirement.Key,
                invalid[0].InvalidReason!,
                InputKinds(invalid)));
            state = AttributionComplianceState.Invalid;
            return;
        }

        var declared = exact.Where(static contribution =>
            contribution.Declaration.Kind == AttributionDeclarationKind.Declared).ToArray();
        var notRequired = exact.Where(static contribution =>
            contribution.Declaration.Kind == AttributionDeclarationKind.NotRequired).ToArray();
        var unknown = exact.Where(static contribution =>
            contribution.Declaration.Kind == AttributionDeclarationKind.Unknown).ToArray();

        if (declared.Length > 0 && notRequired.Length > 0)
        {
            AddConflict(requirement.Key, exact, issues, "Declared and NotRequired declarations conflict.");
            state = AttributionComplianceState.Invalid;
            return;
        }

        if (notRequired.Select(static contribution => contribution.Declaration.Reason)
            .Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            AddConflict(requirement.Key, notRequired, issues, "NotRequired declarations have different reasons.");
            state = AttributionComplianceState.Invalid;
            return;
        }

        if (declared.Length > 0)
        {
            var resourceEntries = declared.SelectMany(static contribution => contribution.Declaration.Entries).ToArray();
            if (HasLogicalConflict(resourceEntries))
            {
                AddConflict(requirement.Key, declared, issues, "Declared attribution entries conflict logically.");
                state = AttributionComplianceState.Invalid;
                return;
            }
            foreach (var entry in resourceEntries)
                if (!entries.Contains(entry)) entries.Add(entry);
            covered.Add(requirement.Key);
            return;
        }

        if (notRequired.Length > 0)
        {
            covered.Add(requirement.Key);
            return;
        }

        if (!requirement.Required || hasMismatch) return;
        if (unknown.Length > 0)
        {
            issues.Add(new AttributionIssue(
                AttributionIssueKind.Unknown,
                requirement.Key,
                unknown[0].Declaration.Reason!,
                InputKinds(unknown)));
        }
        else
        {
            issues.Add(new AttributionIssue(
                AttributionIssueKind.Missing,
                requirement.Key,
                "Required resource has no attribution declaration.",
                Array.Empty<AttributionInputKind>()));
        }
        state = Merge(state, AttributionComplianceState.HasUnknown);
    }

    private static bool HasLogicalConflict(IReadOnlyList<AttributionEntry> entries)
    {
        foreach (var providerGroup in entries.GroupBy(static entry => entry.ProviderId, StringComparer.Ordinal))
            if (providerGroup.Select(static entry => entry.DisplayText).Distinct(StringComparer.Ordinal).Skip(1).Any())
                return true;

        foreach (var group in entries.SelectMany(static entry => entry.Links)
                     .GroupBy(static link => (link.Kind, link.Label)))
            if (group.Select(static link => link.Uri.OriginalString).Distinct(StringComparer.Ordinal).Skip(1).Any())
                return true;
        return false;
    }

    private static void ValidateRequirements(IReadOnlyList<AttributionRequirement> requirements)
    {
        if (requirements.Select(static requirement => requirement.Key).Distinct().Count() != requirements.Count)
            throw new ArgumentException("Resource requirements must have unique keys.", nameof(requirements));
    }

    private static void ValidateSequences(IReadOnlyList<AttributionContribution> contributions)
    {
        foreach (var group in contributions.GroupBy(static contribution =>
                     (contribution.Key.BindingId, contribution.InputKind)))
        {
            var sequences = group.Select(static contribution => contribution.InputSequence).ToArray();
            for (var index = 1; index < sequences.Length; index++)
            {
                if (sequences[index] > sequences[index - 1]) continue;
                throw new ArgumentException(
                    "Input sequence must be strictly increasing within a binding and input kind.",
                    nameof(contributions));
            }
        }
    }

    private static void ValidateProvenance(
        AttributionResourceKind kind,
        IReadOnlyList<AttributionContribution> contributions)
    {
        foreach (var contribution in contributions)
        {
            var valid = kind switch
            {
                AttributionResourceKind.Data => contribution.InputKind is
                    AttributionInputKind.StyleMetadata or AttributionInputKind.ContainerMetadata or AttributionInputKind.Caller,
                AttributionResourceKind.Style => contribution.InputKind is
                    AttributionInputKind.StyleMetadata or AttributionInputKind.Caller,
                AttributionResourceKind.Glyphs or AttributionResourceKind.Sprite => contribution.InputKind is
                    AttributionInputKind.StyleMetadata or AttributionInputKind.AssetMetadata or AttributionInputKind.Caller,
                _ => false,
            };
            if (!valid)
                throw new ArgumentException("Input kind is not valid for this resource kind.", nameof(contributions));
        }
    }

    private static int Priority(AttributionResourceKind kind, AttributionInputKind inputKind) => (kind, inputKind) switch
    {
        (AttributionResourceKind.Data, AttributionInputKind.StyleMetadata) => 0,
        (AttributionResourceKind.Data, AttributionInputKind.ContainerMetadata) => 1,
        (AttributionResourceKind.Data, AttributionInputKind.Caller) => 2,
        (AttributionResourceKind.Style, AttributionInputKind.StyleMetadata) => 0,
        (AttributionResourceKind.Style, AttributionInputKind.Caller) => 1,
        (AttributionResourceKind.Glyphs or AttributionResourceKind.Sprite, AttributionInputKind.StyleMetadata) => 0,
        (AttributionResourceKind.Glyphs or AttributionResourceKind.Sprite, AttributionInputKind.AssetMetadata) => 1,
        (AttributionResourceKind.Glyphs or AttributionResourceKind.Sprite, AttributionInputKind.Caller) => 2,
        _ => int.MaxValue,
    };

    private static AttributionComplianceState Merge(
        AttributionComplianceState current,
        AttributionComplianceState candidate) =>
        (AttributionComplianceState)Math.Max((int)current, (int)candidate);

    private static AttributionInputKind[] InputKinds(IEnumerable<AttributionContribution> contributions) =>
        contributions.Select(static contribution => contribution.InputKind).Distinct().ToArray();

    private static void AddConflict(
        AttributionResourceKey key,
        IEnumerable<AttributionContribution> contributions,
        ICollection<AttributionIssue> issues,
        string message) => issues.Add(new AttributionIssue(
        AttributionIssueKind.Conflict,
        key,
        message,
        InputKinds(contributions)));
}
