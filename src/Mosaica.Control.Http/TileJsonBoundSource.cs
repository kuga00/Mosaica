using Mosaica.Core.Http;

namespace Mosaica.Control.Http;

internal sealed class TileJsonBoundSource
{
    internal TileJsonBoundSource(HttpMvtTileSource source, MapSourceBinding binding)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
    }

    public HttpMvtTileSource Source { get; }
    public MapSourceBinding Binding { get; }
}
