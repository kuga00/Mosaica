using System.Net.Http;

namespace Mosaica.Hosting.Skia;

/// <summary>Resource requested by a map style or its data sources.</summary>
public enum MapResourceKind
{
    /// <summary>Style JSON document.</summary>
    Style,
    /// <summary>TileJSON source metadata.</summary>
    TileJson,
    /// <summary>An individual map tile.</summary>
    Tile,
    /// <summary>A PMTiles archive accessed by byte range.</summary>
    PmTilesArchive,
    /// <summary>Font glyph data for labels.</summary>
    Glyph,
    /// <summary>Sprite artwork or its index.</summary>
    Sprite,
}

/// <summary>Configures resource resolution and supplemental credits for a style.</summary>
public sealed class MapStyleLoadOptions
{
    /// <summary>Optional display-only credit, captured when the style is read.</summary>
    public MapCustomAttribution? CustomAttribution { get; init; }

    /// <summary>Optional resolver for custom responses and byte ranges. Return null from its methods to use the default path.</summary>
    public IMapResourceResolver? ResourceResolver { get; init; }

    /// <summary>A borrowed client. It must not follow redirects automatically for TileJSON,
    /// decompress PMTiles ranges, or attach credentials to unrelated origins.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Replaces an absolute logical resource key with a physical HTTP(S) or file URI once.</summary>
    public Func<string, Uri?>? MapResourceUri { get; init; }
}

/// <summary>An additional credit displayed alongside, not in place of, source attribution.</summary>
public sealed class MapCustomAttribution
{
    /// <summary>Credit text. Supply 1 to 4096 characters without leading or trailing whitespace.</summary>
    public string Text { get; set; } = "";
    /// <summary>Optional absolute HTTPS link with a host for the credit.</summary>
    public Uri? Link { get; set; }
}

/// <summary>Provides custom access to map resources, for example from an application cache.</summary>
public interface IMapResourceResolver
{
    /// <summary>Returns an owned response, or null to delegate (including for unknown kinds).
    /// TileJSON responses must identify the actual request URI and must not follow redirects.</summary>
    /// <param name="kind">The kind of resource requested.</param>
    /// <param name="request">The HTTP request Mosaica would send.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A response that Mosaica disposes, or null to use the default loader.</returns>
    ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind, HttpRequestMessage request,
        CancellationToken cancellationToken);

    /// <summary>Returns a fresh owned range handle, or null to delegate.</summary>
    /// <param name="kind">The kind of resource requested, such as <see cref="MapResourceKind.PmTilesArchive"/>.</param>
    /// <param name="uri">The absolute URI of the resource.</param>
    /// <param name="cancellationToken">Cancels opening the resource.</param>
    /// <returns>A new <see cref="MapRangeSource"/> that Mosaica disposes, or null to use the default loader.</returns>
    ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind, Uri uri, CancellationToken cancellationToken);
}

/// <summary>Random access to a resource of known length, such as a PMTiles archive.</summary>
public sealed class MapRangeSource : IAsyncDisposable
{
    private readonly Func<long, Memory<byte>, CancellationToken, ValueTask<int>> _read;
    private IAsyncDisposable? _owner;
    private int _disposed;

    /// <summary>Creates a byte range reader with an optional owner to release on disposal.</summary>
    /// <param name="length">Nonnegative resource size in bytes.</param>
    /// <param name="readAsync">Reads at the supplied byte offset and must fill the supplied memory, returning its length.</param>
    /// <param name="owner">Resource to dispose with this reader, or null.</param>
    public MapRangeSource(long length, Func<long, Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
        IAsyncDisposable? owner = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        _read = readAsync ?? throw new ArgumentNullException(nameof(readAsync));
        _owner = owner;
    }

    /// <summary>Total resource length in bytes.</summary>
    public long Length { get; }

    /// <summary>Reads at a zero-based byte offset, limiting the request to the remaining bytes.</summary>
    /// <param name="offset">The zero-based byte offset to read from.</param>
    /// <param name="destination">The buffer to fill.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The number of bytes copied, or zero for an empty buffer or an offset at or beyond the end.</returns>
    /// <exception cref="IOException">The callback returned a different count than requested.</exception>
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The offset is negative.</exception>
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

    /// <summary>Prevents further reads and disposes the optional owner at most once.</summary>
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return Interlocked.Exchange(ref _owner, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
