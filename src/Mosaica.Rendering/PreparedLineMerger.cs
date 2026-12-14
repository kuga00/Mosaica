using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>Directed, tile-local label merging in MapLibre merge_lines order.</summary>
internal static class PreparedLineMerger
{
    private readonly record struct Endpoint(string Text, string Fonts, TileLocalPoint Point);

    internal static void Merge(List<PreparedLabelData> labels, int start, int zoom)
    {
        var left = new Dictionary<Endpoint, int>();
        var right = new Dictionary<Endpoint, int>();
        var chains = new Dictionary<int, Chain>();
        var removed = new HashSet<int>();
        for (var k = start; k < labels.Count; k++)
        {
            var label = labels[k];
            if (label.Geometry.Kind != PreparedLabelGeometry.GeometryKind.Line
                || label.Text is not { ResolvedText.Length: > 0 } text
                || label.Layer.Symbol?.Placement.Evaluate(new StyleEvaluationContext(zoom, label.Feature))
                    is not { IsSuccess: true, Value: SymbolPlacement.Line }) continue;

            var current = new Chain(label.Geometry.LineParts[0]);
            var fonts = text.MergeFontKey;
            var first = new Endpoint(text.ResolvedText, fonts, current.First);
            var last = new Endpoint(text.ResolvedText, fonts, current.Last);
            var hasBefore = right.TryGetValue(first, out var before);
            var hasAfter = left.TryGetValue(last, out var after);
            if (hasBefore || hasAfter) removed.Add(k);
            if (hasBefore && hasAfter && before != after)
            {
                // Prepend to the right-hand feature, then absorb it into the left.
                current.Append(chains[after]);
                left.Remove(last);
                left[first] = after;
                chains[before].Append(current);
                right.Remove(first);
                right[last] = before;
                left.Remove(first);
                right.Remove(last);
                right[new Endpoint(text.ResolvedText, fonts, chains[before].Last)] = before;
                removed.Add(after);
            }
            else if (hasBefore)
            {
                chains[before].Append(current);
                right.Remove(first);
                right[last] = before;
            }
            else if (hasAfter)
            {
                current.Append(chains[after]);
                chains[after] = current;
                left.Remove(last);
                left[first] = after;
            }
            else
            {
                chains[k] = current;
                left[first] = k;
                right[last] = k;
            }
        }

        var write = start;
        for (var read = start; read < labels.Count; read++)
        {
            if (removed.Contains(read)) continue;
            var label = labels[read];
            if (chains.TryGetValue(read, out var chain) && chain.Joined)
            {
                var parts = label.Geometry.LineParts.ToArray();
                parts[0] = chain.Materialize();
                label = new PreparedLabelData(label.Identity, label.Layer, label.Feature,
                    PreparedLabelGeometry.MergedLine(Array.AsReadOnly(parts), label.Extent),
                    label.Text, label.Icon, label.IconRequested, label.FeatureValues);
            }
            labels[write++] = label;
        }
        labels.RemoveRange(write, labels.Count - write);
    }

    // Splice source slices in O(1); copy points once, only for the final survivor.
    private sealed class Slice(IReadOnlyList<TileLocalPoint> points)
    {
        internal readonly IReadOnlyList<TileLocalPoint> Points = points;
        internal int Start;
        internal Slice? Next;
    }

    private sealed class Chain(IReadOnlyList<TileLocalPoint> points)
    {
        private Slice _first = new(points);
        private Slice? _last;
        internal bool Joined { get; private set; }
        internal TileLocalPoint First => _first.Points[_first.Start];
        internal TileLocalPoint Last => (_last ?? _first).Points[^1];

        internal void Append(Chain other)
        {
            other._first.Start++;
            if (other._first.Start == other._first.Points.Count)
                other._first = other._first.Next!;
            (_last ?? _first).Next = other._first;
            _last = other._last ?? other._first;
            Joined = true;
        }

        internal IReadOnlyList<TileLocalPoint> Materialize()
        {
            var result = new List<TileLocalPoint>();
            for (var slice = _first; slice is not null; slice = slice.Next)
                for (var index = slice.Start; index < slice.Points.Count; index++)
                    result.Add(slice.Points[index]);
            return Array.AsReadOnly(result.ToArray());
        }
    }
}
