namespace Mosaica.Core;

/// <summary>A monotonically assigned revision of a canonical tile payload.</summary>
internal readonly record struct TileContentRevision(long Value);
