using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>Identifies the native drawing backend represented by a prepared tile.</summary>
internal enum RenderBackendKind
{
    Skia = 0,
}

/// <summary>The stable cache identity of a prepared tile.</summary>
internal readonly record struct PreparedTileKey(
    string SourceId,
    TileId Tile,
    TileContentRevision ContentRevision,
    long StyleRevision,
    RenderBackendKind BackendKind);

/// <summary>A point in physical pixels. It is intentionally backend-neutral.</summary>
internal readonly record struct PhysicalPoint(double X, double Y);

/// <summary>A physical rectangle used for surface bounds checks.</summary>
internal readonly record struct PhysicalRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public bool Contains(PhysicalRect other) =>
        other.X >= X && other.Y >= Y &&
        other.Right <= Right && other.Bottom <= Bottom;
}

/// <summary>A point in the logical screen coordinate system.</summary>
internal readonly record struct ScreenPoint(double X, double Y);

/// <summary>
/// The backend-neutral portion of a render surface. Native resources are owned by
/// the concrete backend and never appear in this public interface.
/// </summary>
internal interface IRenderSurface : IDisposable
{
    SizeD BackingSize { get; }
    PhysicalRect BackingRect { get; }
    PhysicalPoint ViewportOriginPhysical { get; }
}

/// <summary>An immutable frame-scoped viewport.</summary>
internal interface IRenderFrame : IDisposable
{
    ViewportSnapshot Viewport { get; }
}

/// <summary>A prepared style-layer drawable.</summary>
internal interface IPreparedDrawable
{
    CompiledLayer Layer { get; }
}

/// <summary>An immutable, disposable prepared tile.</summary>
internal interface IPreparedTile : IDisposable
{
    PreparedTileKey Key { get; }
    IReadOnlyList<IPreparedDrawable> Drawables { get; }
}

/// <summary>
/// Backend-closed renderer contract. The generic parameters prevent a prepared
/// tile from one backend being passed to another backend at compile time.
/// </summary>
internal interface ITileRenderer<TPrepared, TSurface, TFrame>
    : ITilePreparer<TPrepared>
    where TPrepared : IPreparedTile
    where TSurface : IRenderSurface
    where TFrame : IRenderFrame
{
    TFrame BeginFrame(TSurface surface, ViewportSnapshot viewport);

    void DrawTile(TFrame frame, TPrepared prepared, TilePlacement placement);

    void DrawTile(TFrame frame, PreparedTileLease<TPrepared> lease, TilePlacement placement);
}

/// <summary>A closed union of the coordinate spaces accepted by a screen projector.</summary>
internal abstract class RenderInputPoint
{
    private protected RenderInputPoint()
    {
    }

    internal sealed class TileLocal : RenderInputPoint
    {
        public TileLocal(TileLocalPoint point, TileGeometryContext context)
        {
            Point = point;
            Context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public TileLocalPoint Point { get; }
        public TileGeometryContext Context { get; }
    }

    internal sealed class World : RenderInputPoint
    {
        public World(WorldXY position)
        {
            Position = position;
        }

        public WorldXY Position { get; }
    }
}

/// <summary>Projects either tile-local or unwrapped world coordinates for one viewport.</summary>
internal interface IScreenProjector
{
    ViewportSnapshot Viewport { get; }
    ScreenPoint Project(RenderInputPoint input);
    WorldXY Unproject(ScreenPoint screen);
}
