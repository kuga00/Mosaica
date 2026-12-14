namespace Mosaica.Rendering;

internal abstract class LocalGlyphFace { }

internal interface ILocalGlyphResolver
{
    GlyphRecord? Resolve(IReadOnlyList<string> stack, int codePoint);
}

internal static class LocalIdeographs
{
    // Unicode 17.0 Blocks, Scripts and Ideographic property, coalesced.
    internal static bool Includes(int scalar) => scalar is
        >= 0x2ea and <= 0x2eb or
        >= 0x1100 and <= 0x11ff or
        >= 0x2e80 and <= 0x2fdf or
        >= 0x3000 and <= 0x30ff or
        >= 0x3105 and <= 0x312f or
        >= 0x3131 and <= 0x318e or
        >= 0x31a0 and <= 0x4dbf or
        >= 0x4e00 and <= 0xa48c or
        >= 0xa490 and <= 0xa4c6 or
        >= 0xa960 and <= 0xa97c or
        >= 0xac00 and <= 0xd7c6 or
        >= 0xd7cb and <= 0xd7fb or
        >= 0xf900 and <= 0xfa6d or
        >= 0xfa70 and <= 0xfad9 or
        >= 0xfe10 and <= 0xfe1f or
        >= 0xfe30 and <= 0xfe4f or
        >= 0xff00 and <= 0xffef or
        >= 0x16fe0 and <= 0x18cd5 or
        >= 0x18cff and <= 0x18d1e or
        >= 0x18d80 and <= 0x18df2 or
        >= 0x1aff0 and <= 0x1b2fb or
        >= 0x1f200 and <= 0x1f2ff or
        >= 0x20000 and <= 0x2a6df or
        >= 0x2a700 and <= 0x2b81d or
        >= 0x2b820 and <= 0x2cead or
        >= 0x2ceb0 and <= 0x2ebe0 or
        >= 0x2ebf0 and <= 0x2ee5d or
        >= 0x2f800 and <= 0x2fa1d or
        >= 0x30000 and <= 0x3134a or
        >= 0x31350 and <= 0x33479;
}

// A frame holds resolved records, not live cache slots. Workers cannot change
// the glyphs between readiness, line layout and point layout in the same frame.
internal sealed class LocalGlyphFrame
{
    internal readonly record struct Key(object Generation, int Scalar);
    internal Dictionary<Key, GlyphRecord?> Records { get; } = [];
    internal HashSet<Key> Waiting { get; } = [];
    internal HashSet<PreparedGlyphRequest> Covered { get; } = [];
    internal bool Failed { get; set; }
    internal bool RangePending { get; set; }
    internal bool Pending => RangePending || Waiting.Count != 0;
}

internal sealed class LocalGlyphCache(GlyphAssetManager manager, ILocalGlyphResolver resolver,
    Action invalidate, int capacity = 4096, int batchSize = 256)
{
    private readonly object _gate = new();
    private readonly Dictionary<LocalGlyphFrame.Key, Slot> _slots = [];
    private readonly LinkedList<LocalGlyphFrame.Key> _lru = new();
    private Task _worker = Task.CompletedTask;
    private bool _busy;
    private bool _disposed;
    private static long _revision;
    private sealed class Slot(LinkedListNode<LocalGlyphFrame.Key> node)
    {
        internal readonly LinkedListNode<LocalGlyphFrame.Key> Node = node;
        internal GlyphRecord? Glyph;
        internal bool Complete;
    }

    internal bool Busy { get { lock (_gate) return _busy; } }

    internal LocalGlyphFrame Prepare(IEnumerable<PreparedLabelData> labels)
    {
        var frame = new LocalGlyphFrame();
        var needed = new Dictionary<LocalGlyphFrame.Key, IReadOnlyList<string>>();
        var seen = new HashSet<PreparedLabelData>(ReferenceEqualityComparer.Instance);
        foreach (var label in labels)
        {
            if (!seen.Add(label) || label.Text is not { } text) continue;
            for (int i = 0; i < text.CodePoints.Count; i++) Collect(i, text.CodePoints[i]);
            if (label.Geometry.IsLine && label.Layer.Symbol!.VerticalLineText &&
                VerticalPointText.HasUprightCharacter(text.CodePoints))
            {
                int index = text.FirstNonSpace;
                foreach (var character in VerticalLineText.Analyze(text.CodePoints))
                {
                    if (character.CodePoint != text.CodePoints[index]) Collect(index, character.CodePoint);
                    index++;
                }
            }

            void Collect(int index, int cp)
            {
                if (!LocalIdeographs.Includes(cp)) return;
                var request = text.RequestAt(index, cp);
                if (request is null) return;
                // A range can finish between collection and the readiness callback.
                // Never publish Loaded for a frame that did not inspect its contents.
                var generation = manager.MissingGeneration(request.FontStack, cp, out var pending);
                frame.RangePending |= pending;
                if (generation is null) return;
                frame.Covered.Add(request);
                needed.TryAdd(new(generation, cp), request.FontStack);
            }
        }
        if (needed.Count == 0) return frame;

        List<(LocalGlyphFrame.Key Key, IReadOnlyList<string> Stack)> jobs = [];
        lock (_gate)
        {
            if (_disposed) return frame;
            // Pin the deterministic prefix before evicting anything, including
            // hits that appear late in this frame's selection order.
            var keep = needed.Keys.Take(capacity).ToHashSet();
            foreach (var (key, stack) in needed)
            {
                if (!keep.Contains(key))
                {
                    frame.Records[key] = null;
                    frame.Failed = true;
                    continue;
                }
                if (_slots.TryGetValue(key, out var slot))
                {
                    _lru.Remove(slot.Node);
                    _lru.AddLast(slot.Node);
                    if (slot.Complete)
                    {
                        frame.Records[key] = slot.Glyph;
                        frame.Failed |= slot.Glyph is null;
                        continue;
                    }
                }
                else if (!_busy && jobs.Count < batchSize)
                {
                    if (_slots.Count >= capacity)
                    {
                        var victim = _lru.First;
                        while (victim is not null && keep.Contains(victim.Value)) victim = victim.Next;
                        if (victim is null) throw new InvalidOperationException("No evictable local glyph.");
                        _slots.Remove(victim.Value);
                        _lru.Remove(victim);
                    }
                    _slots.Add(key, new Slot(_lru.AddLast(key)));
                    jobs.Add((key, stack));
                }
                frame.Waiting.Add(key);
            }
            if (jobs.Count != 0)
            {
                _busy = true;
                _worker = Task.Run(() => ResolveBatch(jobs));
            }
        }
        return frame;
    }

    private void ResolveBatch(List<(LocalGlyphFrame.Key Key, IReadOnlyList<string> Stack)> jobs)
    {
        foreach (var (key, stack) in jobs)
        {
            lock (_gate) if (_disposed) return;
            GlyphRecord? result;
            try { result = resolver.Resolve(stack, key.Scalar); }
            catch (Exception e) when (e is not OutOfMemoryException) { result = null; }
            lock (_gate)
            {
                if (_disposed) return;
                var slot = _slots[key];
                if (manager.MissingGeneration(stack, key.Scalar) != key.Generation)
                {
                    _slots.Remove(key);
                    _lru.Remove(slot.Node);
                    continue;
                }
                slot.Glyph = result is null ? null : new GlyphRecord(result.Id, default, 0, 0,
                    result.Width, result.Height, result.Left, result.Top, result.Advance)
                {
                    LocalFace = result.LocalFace,
                    LocalRevision = Interlocked.Increment(ref _revision)
                };
                slot.Complete = true;
            }
        }
        lock (_gate)
        {
            _busy = false;
            if (_disposed) return;
        }
        invalidate();
    }

    internal Task Stop()
    {
        lock (_gate)
        {
            _disposed = true;
            _slots.Clear();
            _lru.Clear();
            return _worker;
        }
    }
}
