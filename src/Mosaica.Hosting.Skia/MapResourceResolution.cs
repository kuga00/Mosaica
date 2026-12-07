using System.Net.Http;

namespace Mosaica.Hosting.Skia;

public enum MapResourceKind { Style, TileJson, Tile, PmTilesArchive, Glyph, Sprite }

public sealed class MapStyleLoadOptions
{
    /// <summary>Optional display-only credit, captured when the style is read.</summary>
    public MapCustomAttribution? CustomAttribution { get; init; }

    public IMapResourceResolver? ResourceResolver { get; init; }

    /// <summary>A borrowed client. It must not follow redirects automatically for TileJSON,
    /// decompress PMTiles ranges, or attach credentials to unrelated origins.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Replaces an absolute logical resource key with a physical HTTP(S) or file URI once.</summary>
    public Func<string, Uri?>? MapResourceUri { get; init; }
}

public sealed class MapCustomAttribution
{
    public string Text { get; set; } = "";
    public Uri? Link { get; set; }
}

public interface IMapResourceResolver
{
    /// <summary>Returns an owned response, or null to delegate (including for unknown kinds).
    /// TileJSON responses must identify the actual request URI and must not follow redirects.</summary>
    ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind, HttpRequestMessage request,
        CancellationToken cancellationToken);

    /// <summary>Returns a fresh owned range handle, or null to delegate.</summary>
    ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind, Uri uri, CancellationToken cancellationToken);
}

public sealed class MapRangeSource : IAsyncDisposable
{
    private readonly Func<long, Memory<byte>, CancellationToken, ValueTask<int>> _read;
    private IAsyncDisposable? _owner;
    private int _disposed;

    public MapRangeSource(long length, Func<long, Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
        IAsyncDisposable? owner = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        _read = readAsync ?? throw new ArgumentNullException(nameof(readAsync));
        _owner = owner;
    }

    public long Length { get; }

    public async ValueTask<int> ReadAsync(long offset, Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        if (offset >= Length || destination.IsEmpty) return 0;
        int expected = (int)Math.Min(Length - offset, destination.Length);
        int read = await _read(offset, destination[..expected], cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return read == expected ? read : throw new IOException("The range reader returned an invalid byte count.");
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return Interlocked.Exchange(ref _owner, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
