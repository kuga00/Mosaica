namespace Mosaica.Control;

/// <summary>Progress of the current map load.</summary>
public enum MapLoadState
{
    /// <summary>The map is still loading.</summary>
    Loading = 0,
    /// <summary>The map loaded without reported failures.</summary>
    Loaded = 1,
    /// <summary>Some content loaded; inspect the failures for missing content.</summary>
    PartiallyLoaded = 2,
    /// <summary>
    /// The map could not be loaded or drawn. Drawing the current view can recover
    /// from a tile or rendering failure. A style load failure requires a new style request.
    /// </summary>
    Failed = 3,
}

/// <summary>Identifies the part of the map that failed to load or render.</summary>
public enum MapLoadFailureKind
{
    /// <summary>The style could not be read or compiled.</summary>
    Style = 0,
    /// <summary>A data source could not be opened.</summary>
    Source = 1,
    /// <summary>A PMTiles reference could not be resolved.</summary>
    PmTilesResolution = 2,
    /// <summary>A map tile could not be loaded.</summary>
    Tile = 3,
    /// <summary>Text glyphs could not be loaded.</summary>
    Glyph = 4,
    /// <summary>Sprite resources could not be loaded.</summary>
    Sprite = 5,
    /// <summary>The map could not be drawn.</summary>
    Rendering = 6,
}

/// <summary>Identifies the reason a map resource could not be loaded.</summary>
public enum MapLoadProblem
{
    /// <summary>No specific reason is available.</summary>
    Unspecified = 0,
    /// <summary>The resource could not be found.</summary>
    NotFound,
    /// <summary>Access to a resource was denied.</summary>
    AccessDenied,
    /// <summary>The resource may be temporarily unavailable.</summary>
    Unavailable,
    /// <summary>The resource contents are invalid.</summary>
    InvalidContent,
    /// <summary>A style property is missing or invalid.</summary>
    InvalidStyle,
    /// <summary>The style version is unsupported.</summary>
    UnsupportedStyleVersion,
    /// <summary>The source type is unsupported.</summary>
    UnsupportedSourceType,
    /// <summary>The source specifies more than one tile URL.</summary>
    MultipleTileUrls,
    /// <summary>The TileJSON URL uses HTTP.</summary>
    InsecureTileJsonUrl,
    /// <summary>A layer refers to an undefined source.</summary>
    UndefinedSource,
}

internal static class MapLoadProblemMessages
{
    internal static string? Get(MapLoadProblem problem) => problem switch
    {
        MapLoadProblem.NotFound => "The resource could not be found. Check its location.",
        MapLoadProblem.AccessDenied => "Access was denied. Check the API key or permissions.",
        MapLoadProblem.Unavailable => "The resource is temporarily unavailable. Check the connection or try again later.",
        MapLoadProblem.InvalidContent => "The resource contains invalid data. Check its format and contents.",
        MapLoadProblem.InvalidStyle => "The map style has a missing or invalid property. Check the style JSON.",
        MapLoadProblem.UnsupportedStyleVersion => "The map style must use version 8.",
        MapLoadProblem.UnsupportedSourceType => "The map style must use a supported vector source type.",
        MapLoadProblem.MultipleTileUrls => "The source must have exactly one tile URL.",
        MapLoadProblem.InsecureTileJsonUrl => "The TileJSON URL must use https.",
        MapLoadProblem.UndefinedSource => "A layer refers to a source that is not defined in the style.",
        _ => null,
    };
}

/// <summary>Describes one failure reported while loading the map.</summary>
public sealed class MapLoadFailure
{
    internal MapLoadFailure(MapLoadFailureKind kind, string? sourceId = null,
        MapLoadProblem problem = MapLoadProblem.Unspecified)
    {
        Kind = kind;
        Problem = problem;
        SourceId = sourceId is { Length: > 0 and <= 128 }
            && sourceId.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.') ? sourceId : null;
    }

    /// <summary>Category of the failure.</summary>
    public MapLoadFailureKind Kind { get; }
    /// <summary>Source identifier, or null if unavailable or unsuitable for display.</summary>
    public string? SourceId { get; }
    /// <summary>The reason for the failure, if known.</summary>
    public MapLoadProblem Problem { get; }
    /// <summary>A short explanation of the failure.</summary>
    public string Reason => MapLoadProblemMessages.Get(Problem) ?? (Kind switch
    {
        MapLoadFailureKind.Style => "The map style could not be read or compiled.",
        MapLoadFailureKind.Source => "A map source could not be opened.",
        MapLoadFailureKind.PmTilesResolution => "A PMTiles archive reference could not be resolved.",
        MapLoadFailureKind.Tile => "Some map tiles could not be loaded.",
        MapLoadFailureKind.Glyph => "Some map text could not be loaded.",
        MapLoadFailureKind.Sprite => "Some map icons could not be loaded.",
        _ => "The map could not be drawn.",
    });
}

/// <summary>The new load state and its associated failures.</summary>
public sealed class MapLoadStateChangedEventArgs : EventArgs
{
    internal MapLoadStateChangedEventArgs(MapLoadState state, IReadOnlyList<MapLoadFailure> failures)
        => (State, Failures) = (state, failures);

    /// <summary>Load state after the change.</summary>
    public MapLoadState State { get; }
    /// <summary>Failures reported with this state.</summary>
    public IReadOnlyList<MapLoadFailure> Failures { get; }
}

/// <summary>Camera positions before and after a map change.</summary>
public sealed class MapCameraChangedEventArgs : EventArgs
{
    internal MapCameraChangedEventArgs(MapCamera previous, MapCamera current)
        => (Previous, Current) = (previous, current);

    /// <summary>Camera before the change.</summary>
    public MapCamera Previous { get; }
    /// <summary>Camera after the change.</summary>
    public MapCamera Current { get; }
}
