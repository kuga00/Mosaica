using System.Globalization;
using Mosaica.Style;
using Mosaica.Rendering;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// Session-owned, finite resident snapshot of raw assets, not an HTTP freshness cache.
/// A content reload starts a new instance; viewport changes do not.
/// </summary>
internal sealed class StyleAssetSnapshotResolver : IStyleAssetResolver, IRetrySource
{
    public MapRetry? Retry => (_inner as IRetrySource)?.Retry;
    private readonly record struct Key(int Kind, string Original, string Base, string Fonts, string Range, int Artifact, int Ratio);
    private sealed record Entry(Key Key, byte[] Bytes);
    private readonly object _gate = new();
    private readonly IStyleAssetResolver _inner;
    private readonly int _entryLimit;
    private readonly long _byteLimit;
    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;
    private bool _retired;

    internal StyleAssetSnapshotResolver(IStyleAssetResolver inner, int entryLimit = 256, long byteLimit = 64L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (entryLimit <= 0) throw new ArgumentOutOfRangeException(nameof(entryLimit));
        if (byteLimit < 0) throw new ArgumentOutOfRangeException(nameof(byteLimit));
        _inner = inner; _entryLimit = entryLimit; _byteLimit = byteLimit;
    }

    internal (int Count, long Bytes) RetainedForTesting { get { lock (_gate) return (_entries.Count, _bytes); } }

    internal void Retire()
    {
        lock (_gate) { _retired = true; _entries.Clear(); _lru.Clear(); _bytes = 0; }
    }

    public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fonts = string.Concat(request.FontStack.Select(font => font.Length.ToString(CultureInfo.InvariantCulture) + ":" + font));
        return Resolve(new Key(0, request.OriginalReference, request.Base.Value, fonts, request.Range, 0, 0),
            token => _inner.ResolveAsync(request, token), cancellationToken);
    }

    public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Resolve(new Key(1, request.OriginalReference, request.Base.Value, "", "", (int)request.ArtifactKind, (int)request.PixelRatio),
            token => _inner.ResolveAsync(request, token), cancellationToken);
    }

    private byte[]? FindLocked(Key key)
    {
        if (_retired || !_entries.TryGetValue(key, out var node)) return null;
        _lru.Remove(node); _lru.AddLast(node);
        return node.Value.Bytes;
    }

    private async ValueTask<StyleAssetResult> Resolve(Key key,
        Func<CancellationToken, ValueTask<StyleAssetResult>> fetch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[]? selected;
        lock (_gate) selected = FindLocked(key);
        if (selected is not null) return CopyResult(selected, token);

        var result = await fetch(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is not StyleAssetResult.Found found) return result;
        // Copy outside the gate and never expose this private array to a caller.
        byte[]? owned = found.Bytes.Length <= _byteLimit ? found.Bytes.ToArray() : null;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            selected = FindLocked(key);
            if (!_retired && selected is null && owned is not null)
            {
                while (_entries.Count >= _entryLimit || _bytes > _byteLimit - owned.Length)
                {
                    var oldest = _lru.First!;
                    _lru.RemoveFirst(); _entries.Remove(oldest.Value.Key);
                    _bytes -= oldest.Value.Bytes.Length;
                }
                _entries.Add(key, _lru.AddLast(new Entry(key, owned)));
                _bytes += owned.Length;
                selected = owned;
            }
        }
        // A concurrent successful insert wins over this fetch's bytes while resident.
        return selected is not null ? CopyResult(selected, token) : result;
    }

    private static StyleAssetResult CopyResult(byte[] bytes, CancellationToken token)
    {
        var copy = bytes.ToArray();
        token.ThrowIfCancellationRequested();
        return StyleAssetResult.FromFound(copy);
    }
}
