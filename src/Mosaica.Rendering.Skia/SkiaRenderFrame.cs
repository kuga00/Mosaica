using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia;

/// <summary>A frame-scoped Skia save/transform/clip boundary.</summary>
internal sealed class SkiaRenderFrame : IRenderFrame
{
    private readonly int _creationThreadId;
    private readonly int? _checkpoint;
    private int _disposed;
    private int _faulted;

    private SkiaRenderFrame(
        SkiaRenderSurface surface,
        ViewportSnapshot viewport,
        int creationThreadId,
        int? checkpoint)
    {
        Surface = surface;
        Viewport = viewport;
        _creationThreadId = creationThreadId;
        _checkpoint = checkpoint;
    }

    public ViewportSnapshot Viewport { get; }
    public bool IsNoOp => _checkpoint is null;
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    internal SkiaRenderSurface Surface { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal static SkiaRenderFrame CreateNoOp(
        SkiaRenderSurface surface,
        ViewportSnapshot viewport,
        int creationThreadId) =>
        new(surface, viewport, creationThreadId, null);

    internal static SkiaRenderFrame CreateNormal(
        SkiaRenderSurface surface,
        ViewportSnapshot viewport,
        int creationThreadId,
        int checkpoint) =>
        new(surface, viewport, creationThreadId, checkpoint);

    internal void MarkFaulted() => Interlocked.Exchange(ref _faulted, 1);

    internal void VerifyCallerThreadAndNotDisposed()
    {
        if (Environment.CurrentManagedThreadId != _creationThreadId)
        {
            throw new InvalidOperationException("A render frame is bound to its creation thread.");
        }

        if (IsDisposed)
        {
            throw new ObjectDisposedException(nameof(SkiaRenderFrame));
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId != _creationThreadId)
        {
            throw new InvalidOperationException("A render frame is bound to its creation thread.");
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var wasAlreadyFaulted = IsFaulted;
        if (_checkpoint is not int checkpoint)
        {
            Surface.ReleaseFrameClaim();
            return;
        }

        try
        {
            Surface.Adapter.RestoreToCount(checkpoint);
        }
        catch (Exception exception)
        {
            Surface.MarkFaulted(exception);
            if (!wasAlreadyFaulted)
            {
                throw;
            }
        }
        finally
        {
            Surface.ReleaseFrameClaim();
        }
    }
}
