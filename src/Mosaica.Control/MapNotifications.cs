namespace Mosaica.Control;

public enum MapLoadState { Loading = 0, Loaded = 1, PartiallyLoaded = 2, Failed = 3 }

public enum MapLoadFailureKind
{
    Style = 0, Source = 1, PmTilesResolution = 2,
    Tile = 3, Glyph = 4, Sprite = 5, Rendering = 6,
}

public sealed class MapLoadFailure
{
    internal MapLoadFailure(MapLoadFailureKind kind, string? sourceId = null)
    {
        Kind = kind;
        SourceId = sourceId is { Length: > 0 and <= 128 }
            && sourceId.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.') ? sourceId : null;
    }

    public MapLoadFailureKind Kind { get; }
    public string? SourceId { get; }
    public string Reason => Kind switch
    {
        MapLoadFailureKind.Style => "The map style could not be read or compiled.",
        MapLoadFailureKind.Source => "A map source could not be opened.",
        MapLoadFailureKind.PmTilesResolution => "A PMTiles archive reference could not be resolved.",
        MapLoadFailureKind.Tile => "Some map tiles could not be loaded.",
        MapLoadFailureKind.Glyph => "Some map text could not be loaded.",
        MapLoadFailureKind.Sprite => "Some map icons could not be loaded.",
        _ => "The map could not be drawn.",
    };
}

public sealed class MapLoadStateChangedEventArgs : EventArgs
{
    internal MapLoadStateChangedEventArgs(MapLoadState state, IReadOnlyList<MapLoadFailure> failures)
        => (State, Failures) = (state, failures);

    public MapLoadState State { get; }
    public IReadOnlyList<MapLoadFailure> Failures { get; }
}

public sealed class MapCameraChangedEventArgs : EventArgs
{
    internal MapCameraChangedEventArgs(MapCamera previous, MapCamera current)
        => (Previous, Current) = (previous, current);

    public MapCamera Previous { get; }
    public MapCamera Current { get; }
}
