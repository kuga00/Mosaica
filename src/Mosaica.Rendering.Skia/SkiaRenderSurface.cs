using System.Threading;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// A Skia surface that either owns an offscreen <see cref="SKSurface"/> or borrows
/// an existing canvas. Borrowed canvases are never disposed by this type.
/// </summary>
public sealed class SkiaRenderSurface : IRenderSurface
{
    private readonly SKSurface? _ownedSurface;
    private readonly ICanvasAdapter _canvas;
    private readonly bool _ownsCanvas;
    private readonly object _faultGate = new();
    private int _activeThreadId;
    private int _disposed;
    private Exception? _faultCause;

    private SkiaRenderSurface(
        ICanvasAdapter canvas,
        SKSurface? ownedSurface,
        bool ownsCanvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical)
    {
        _canvas = canvas;
        _ownedSurface = ownedSurface;
        _ownsCanvas = ownsCanvas;
        BackingSize = backingSize;
        ViewportOriginPhysical = viewportOriginPhysical;
        BackingRect = new PhysicalRect(0, 0, backingSize.Width, backingSize.Height);
    }

    public SizeD BackingSize { get; }
    public PhysicalRect BackingRect { get; }
    public PhysicalPoint ViewportOriginPhysical { get; }
    public SKCanvas Canvas => (_canvas as SkiaCanvasAdapter)?.Canvas ?? throw new InvalidOperationException("Canvas is not publicly available for this surface.");
    public SKSurface? OwnedSurface => _ownedSurface;
    public bool IsOwned => _ownsCanvas;
    public bool IsFaulted
    {
        get
        {
            lock (_faultGate)
            {
                return _faultCause is not null;
            }
        }
    }

    /// <summary>Gets the first exception that made this surface unusable.</summary>
    public Exception? FaultCause
    {
        get
        {
            lock (_faultGate)
            {
                return _faultCause;
            }
        }
    }

    public static SkiaRenderSurface CreateOwned(ViewportMetrics viewport)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        return CreateOwned(viewport.LogicalSize, viewport.DeviceScale);
    }

    public static SkiaRenderSurface CreateOwned(SizeD logicalSize) => CreateOwned(logicalSize, 1.0);

    public static SkiaRenderSurface CreateOwned(SizeD logicalSize, double deviceScale)
    {
        if (!double.IsFinite(deviceScale) || deviceScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deviceScale), deviceScale, "Device scale must be finite and greater than zero.");
        }

        var physicalWidth = CheckedCeiling(logicalSize.Width * deviceScale, nameof(deviceScale));
        var physicalHeight = CheckedCeiling(logicalSize.Height * deviceScale, nameof(deviceScale));
        // Skia cannot allocate a zero-sized bitmap. A zero viewport is still a valid
        // no-op frame, so retain a one-pixel backing resource for that case.
        var width = Math.Max(1, physicalWidth);
        var height = Math.Max(1, physicalHeight);
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("Skia could not create an offscreen surface.");
        return new SkiaRenderSurface(
            new SkiaCanvasAdapter(surface.Canvas),
            surface,
            true,
            new SizeD(width, height),
            new PhysicalPoint(0, 0));
    }

    public static SkiaRenderSurface CreateOwned(int width, int height)
    {
        if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 0) throw new ArgumentOutOfRangeException(nameof(height));
        return CreateOwned(new SizeD(width, height), 1.0);
    }

    public static SkiaRenderSurface Borrow(SKCanvas canvas, SizeD backingSize, PhysicalPoint viewportOriginPhysical)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (!double.IsFinite(viewportOriginPhysical.X) || !double.IsFinite(viewportOriginPhysical.Y))
        {
            throw new ArgumentException("Viewport origin must be finite.", nameof(viewportOriginPhysical));
        }

        return new SkiaRenderSurface(
            new SkiaCanvasAdapter(canvas),
            null,
            false,
            backingSize,
            viewportOriginPhysical);
    }

    internal static SkiaRenderSurface ForTesting(
        ICanvasAdapter canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical) =>
        new(canvas, null, false, backingSize, viewportOriginPhysical);

    internal ICanvasAdapter Adapter => _canvas;

    internal bool TryClaimFrame(int threadId)
    {
        if (Volatile.Read(ref _disposed) != 0 || IsFaulted)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _activeThreadId, threadId, 0) == 0;
    }

    internal void ReleaseFrameClaim() => Interlocked.Exchange(ref _activeThreadId, 0);

    internal void MarkFaulted(Exception cause)
    {
        ArgumentNullException.ThrowIfNull(cause);
        lock (_faultGate)
        {
            _faultCause ??= cause;
        }
    }

    internal void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SkiaRenderSurface));
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _activeThreadId) != 0)
        {
            throw new InvalidOperationException("The surface cannot be disposed while a frame is active.");
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ownedSurface?.Dispose();
    }

    private static int CheckedCeiling(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0 || value > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The physical size is not representable.");
        }

        return checked((int)Math.Ceiling(value));
    }
}
