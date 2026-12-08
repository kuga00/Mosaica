namespace Mosaica.PmTiles;

/// <summary>
/// Indicates that a PMTiles archive is malformed or exceeds a parser limit.
/// </summary>
internal sealed class PmTilesArchiveException : Exception
{
    public PmTilesArchiveException(string message)
        : base(message)
    {
    }

    public PmTilesArchiveException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
