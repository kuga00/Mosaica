using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>
/// Bounded frame-local limits for straight line repeat planning.  The limits
/// are intentionally internal: they are part of the renderer's resource
/// contract, not a public style API.
/// </summary>
internal sealed class LineRepeatPlannerOptions
{
    internal const int DefaultMaxLineRepeatInstancesPerLabel = 64;
    internal const int DefaultMaxLineRepeatLatticeScansPerLabel = 512;
    internal const int DefaultMaxLineRepeatInstancesPerFrame = 4096;

    internal LineRepeatPlannerOptions(
        int maxLineRepeatInstancesPerLabel = DefaultMaxLineRepeatInstancesPerLabel,
        int maxLineRepeatLatticeScansPerLabel = DefaultMaxLineRepeatLatticeScansPerLabel,
        int maxLineRepeatInstancesPerFrame = DefaultMaxLineRepeatInstancesPerFrame)
    {
        if (maxLineRepeatInstancesPerLabel <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLineRepeatInstancesPerLabel),
                maxLineRepeatInstancesPerLabel,
                "The per-label repeat limit must be positive.");
        }

        if (maxLineRepeatLatticeScansPerLabel <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLineRepeatLatticeScansPerLabel),
                maxLineRepeatLatticeScansPerLabel,
                "The lattice scan limit must be positive.");
        }

        if (maxLineRepeatInstancesPerFrame <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLineRepeatInstancesPerFrame),
                maxLineRepeatInstancesPerFrame,
                "The frame repeat limit must be positive.");
        }

        MaxLineRepeatInstancesPerLabel = maxLineRepeatInstancesPerLabel;
        MaxLineRepeatLatticeScansPerLabel = maxLineRepeatLatticeScansPerLabel;
        MaxLineRepeatInstancesPerFrame = maxLineRepeatInstancesPerFrame;
    }

    internal int MaxLineRepeatInstancesPerLabel { get; }
    internal int MaxLineRepeatLatticeScansPerLabel { get; }
    internal int MaxLineRepeatInstancesPerFrame { get; }

    internal static LineRepeatPlannerOptions Default { get; } = new();
}

/// <summary>One raw, frame-local repeat lattice instance.</summary>
internal sealed class LineRepeatInstance
{
    internal LineRepeatInstance(
        int repeatOrdinal,
        int sourcePartOrdinal,
        int centerOutOrdinal,
        double distanceLogical,
        ScreenPoint screenAnchor,
        double tangentDegreesScreen)
    {
        if (repeatOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(repeatOrdinal));
        if (sourcePartOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(sourcePartOrdinal));
        if (centerOutOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(centerOutOrdinal));
        if (!double.IsFinite(distanceLogical) || distanceLogical < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(distanceLogical));
        }

        if (!double.IsFinite(screenAnchor.X) || !double.IsFinite(screenAnchor.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(screenAnchor));
        }

        if (!double.IsFinite(tangentDegreesScreen))
        {
            throw new ArgumentOutOfRangeException(nameof(tangentDegreesScreen));
        }

        RepeatOrdinal = repeatOrdinal;
        SourcePartOrdinal = sourcePartOrdinal;
        CenterOutOrdinal = centerOutOrdinal;
        DistanceLogical = distanceLogical;
        ScreenAnchor = screenAnchor;
        TangentDegreesScreen = tangentDegreesScreen;
    }

    internal int RepeatOrdinal { get; }
    internal int SourcePartOrdinal { get; }
    internal int CenterOutOrdinal { get; }
    internal double DistanceLogical { get; }
    internal ScreenPoint ScreenAnchor { get; }
    internal double TangentDegreesScreen { get; }
}

/// <summary>All raw instances belonging to one projected source part.</summary>
internal sealed class LineRepeatPartPlan
{
    internal LineRepeatPartPlan(
        int sourcePartOrdinal,
        double totalLengthLogical,
        IReadOnlyList<LineRepeatInstance> instances)
    {
        if (sourcePartOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(sourcePartOrdinal));
        if (!double.IsFinite(totalLengthLogical) || totalLengthLogical <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLengthLogical));
        }

        ArgumentNullException.ThrowIfNull(instances);
        var snapshot = instances.ToArray();
        if (snapshot.Any(static instance => instance is null))
        {
            throw new ArgumentException("Repeat instances must not contain null entries.", nameof(instances));
        }

        SourcePartOrdinal = sourcePartOrdinal;
        TotalLengthLogical = totalLengthLogical;
        Instances = Array.AsReadOnly(snapshot);
    }

    internal int SourcePartOrdinal { get; }
    internal double TotalLengthLogical { get; }
    internal IReadOnlyList<LineRepeatInstance> Instances { get; }
}

/// <summary>
/// Immutable raw repeat lattice for one prepared label/placement/frame.
/// Instances are capped at the scan budget; HasRemainingRawInstances keeps a
/// bounded probe observable without retaining an unbounded geometry copy.
/// </summary>
internal sealed class LineRepeatFramePlan
{
    internal LineRepeatFramePlan(
        IReadOnlyList<LineRepeatPartPlan> parts,
        IReadOnlyList<LineRepeatInstance> instances,
        bool hasRemainingRawInstances,
        bool invalidSpacing = false)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(instances);
        var partSnapshot = parts.ToArray();
        var instanceSnapshot = instances.ToArray();
        if (partSnapshot.Any(static part => part is null)
            || instanceSnapshot.Any(static instance => instance is null))
        {
            throw new ArgumentException("Repeat plan collections must not contain null entries.");
        }

        Parts = Array.AsReadOnly(partSnapshot);
        Instances = Array.AsReadOnly(instanceSnapshot);
        HasRemainingRawInstances = hasRemainingRawInstances;
        InvalidSpacing = invalidSpacing;
    }

    internal IReadOnlyList<LineRepeatPartPlan> Parts { get; }
    internal IReadOnlyList<LineRepeatInstance> Instances { get; }
    internal bool HasRemainingRawInstances { get; }
    internal bool InvalidSpacing { get; }
    internal bool IsEmpty => Instances.Count == 0;
}

/// <summary>Builds the deterministic center-out lattice without touching S8a.</summary>
internal static class LineRepeatPlanner
{
    internal static LineRepeatFramePlan Build(
        LineLabelScreenPath path,
        double spacing,
        LineRepeatPlannerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        options ??= LineRepeatPlannerOptions.Default;
        if (!double.IsFinite(spacing) || spacing < 1.0)
        {
            return new LineRepeatFramePlan(
                Array.Empty<LineRepeatPartPlan>(),
                Array.Empty<LineRepeatInstance>(),
                hasRemainingRawInstances: false,
                invalidSpacing: true);
        }

        var orderedParts = path.Parts
            .Where(static part => part is not null
                && double.IsFinite(part.TotalLengthLogical)
                && part.TotalLengthLogical > 0.0)
            .OrderByDescending(static part => part.TotalLengthLogical)
            .ThenBy(static part => part.SourcePartOrdinal)
            .ToArray();

        if (orderedParts.Length == 0)
        {
            return new LineRepeatFramePlan(
                Array.Empty<LineRepeatPartPlan>(),
                Array.Empty<LineRepeatInstance>(),
                hasRemainingRawInstances: false);
        }

        var instances = new List<LineRepeatInstance>(
            Math.Min(options.MaxLineRepeatLatticeScansPerLabel, 512));
        var repeatOrdinal = 0;
        var level = 0;
        var hasRemaining = false;

        while (instances.Count <= options.MaxLineRepeatLatticeScansPerLabel)
        {
            var anyAtLevel = false;
            foreach (var part in orderedParts)
            {
                var center = part.TotalLengthLogical / 2.0;
                if (!double.IsFinite(center))
                {
                    continue;
                }

                if (level == 0)
                {
                    AddInstance(part, center, level, ref repeatOrdinal);
                    anyAtLevel = true;
                }
                else
                {
                    var offset = spacing * level;
                    if (!double.IsFinite(offset))
                    {
                        continue;
                    }

                    var left = center - offset;
                    if (double.IsFinite(left) && left >= 0.0 && left <= part.TotalLengthLogical)
                    {
                        AddInstance(part, left, 2 * level - 1, ref repeatOrdinal);
                        anyAtLevel = true;
                    }

                    var right = center + offset;
                    if (double.IsFinite(right) && right >= 0.0 && right <= part.TotalLengthLogical)
                    {
                        AddInstance(part, right, 2 * level, ref repeatOrdinal);
                        anyAtLevel = true;
                    }
                }

                if (instances.Count > options.MaxLineRepeatLatticeScansPerLabel)
                {
                    hasRemaining = true;
                    break;
                }
            }

            if (hasRemaining || !anyAtLevel)
            {
                break;
            }

            level++;
            if (level > options.MaxLineRepeatLatticeScansPerLabel + 1)
            {
                // Defensive overflow guard for sub-pixel spacing seams.
                hasRemaining = true;
                break;
            }
        }

        if (instances.Count > options.MaxLineRepeatLatticeScansPerLabel)
        {
            instances.RemoveRange(
                options.MaxLineRepeatLatticeScansPerLabel,
                instances.Count - options.MaxLineRepeatLatticeScansPerLabel);
        }

        // Build the per-part immutable view from the retained global lattice.
        // Keep every non-degenerate source part in the plan even when the
        // scan cap leaves no retained instance for a later part.  This keeps
        // multipart coverage observable without retaining an unbounded raw
        // geometry copy; only the bounded instance list is snapshotted.
        var retainedByPart = instances
            .GroupBy(static instance => instance.SourcePartOrdinal)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<LineRepeatInstance>)group
                    .OrderBy(static instance => instance.RepeatOrdinal)
                    .ToArray());
        var partPlans = orderedParts
            .Select(part => new LineRepeatPartPlan(
                part.SourcePartOrdinal,
                part.TotalLengthLogical,
                retainedByPart.TryGetValue(part.SourcePartOrdinal, out var partInstances)
                    ? partInstances
                    : Array.Empty<LineRepeatInstance>()))
            .ToArray();

        return new LineRepeatFramePlan(
            partPlans,
            instances.OrderBy(static instance => instance.RepeatOrdinal).ToArray(),
            hasRemaining);

        void AddInstance(
            LineLabelScreenPart part,
            double distance,
            int centerOutOrdinal,
            ref int ordinal)
        {
            var sample = part.Sample(distance);
            var instance = new LineRepeatInstance(
                ordinal++,
                part.SourcePartOrdinal,
                centerOutOrdinal,
                distance,
                sample.Position,
                sample.TangentDegreesScreen);
            instances.Add(instance);
        }
    }
}
