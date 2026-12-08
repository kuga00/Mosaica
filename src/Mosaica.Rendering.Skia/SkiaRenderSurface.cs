using System.Threading;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>
/// A Skia surface that either owns an offscreen <see cref="SKSurface"/> or borrows
/// an existing canvas. Borrowed canvases are never disposed by this type.
/// </summary>
internal sealed class SkiaRenderSurface : IRenderSurface
{
    private readonly SKSurface? _ownedSurface;
    private readonly ICanvasAdapter _canvas;
    private readonly bool _ownsCanvas;
    private readonly bool _canvasHasDeviceScale;
    private readonly SkiaRenderSurfaceDiagnostics? _diagnostics;
    private readonly object _faultGate = new();
    private int _activeThreadId;
    private int _disposed;
    private Exception? _faultCause;

    private SkiaRenderSurface(
        ICanvasAdapter canvas,
        SKSurface? ownedSurface,
        bool ownsCanvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        bool canvasHasDeviceScale,
        SkiaRenderSurfaceDiagnostics? diagnostics = null)
    {
        _canvas = canvas;
        _ownedSurface = ownedSurface;
        _ownsCanvas = ownsCanvas;
        _canvasHasDeviceScale = canvasHasDeviceScale;
        _diagnostics = diagnostics;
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
        => CreateOwnedCore(logicalSize, deviceScale, diagnostics: null);

    private static SkiaRenderSurface CreateOwnedCore(
        SizeD logicalSize,
        double deviceScale,
        SkiaRenderSurfaceDiagnostics? diagnostics)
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
        diagnostics?.RecordOwnedSurfaceCreate();
        return new SkiaRenderSurface(
            new SkiaCanvasAdapter(surface.Canvas),
            surface,
            true,
            new SizeD(width, height),
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: false,
            diagnostics);
    }

    public static SkiaRenderSurface CreateOwned(int width, int height)
    {
        if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 0) throw new ArgumentOutOfRangeException(nameof(height));
        return CreateOwned(new SizeD(width, height), 1.0);
    }

    internal static SkiaRenderSurface CreateOwned(
        int width,
        int height,
        SkiaRenderSurfaceDiagnostics? diagnostics)
    {
        if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 0) throw new ArgumentOutOfRangeException(nameof(height));
        return CreateOwnedCore(new SizeD(width, height), 1.0, diagnostics);
    }

    /// <summary>Creates a standalone RGBA raster surface for internal image generation.</summary>
    internal static SkiaRenderSurface? TryCreateOwnedRaster(int width, int height, SKColorSpace colorSpace)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(colorSpace);
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace);
        var surface = SKSurface.Create(info);
        if (surface is null) return null;
        return new SkiaRenderSurface(
            new SkiaCanvasAdapter(surface.Canvas),
            surface,
            true,
            new SizeD(width, height),
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: false);
    }

    /// <summary>
    /// Borrows an existing canvas without taking ownership. The canvas is treated
    /// as identity-scaled, so <see cref="SkiaTileRenderer.BeginFrame"/> applies
    /// the viewport device scale as part of the frame transform.
    /// </summary>
    public static SkiaRenderSurface Borrow(
        SKCanvas canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical) =>
        Borrow(canvas, backingSize, viewportOriginPhysical, canvasHasDeviceScale: false);

    /// <summary>Borrow an existing canvas with an explicit device-scale contract.</summary>
    /// <param name="canvas">The caller-owned canvas.</param>
    /// <param name="backingSize">The physical backing size available to the viewport.</param>
    /// <param name="viewportOriginPhysical">The physical origin of the viewport in the backing.</param>
    /// <param name="canvasHasDeviceScale">
    /// <see langword="true"/> when the caller has already applied the logical-to-physical
    /// device scale to <paramref name="canvas"/>. The frame then does not apply the
    /// viewport device scale a second time.
    /// </param>
    public static SkiaRenderSurface Borrow(
        SKCanvas canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        bool canvasHasDeviceScale)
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
            viewportOriginPhysical,
            canvasHasDeviceScale);
    }

    internal static SkiaRenderSurface ForTesting(
        SKCanvas canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        bool canvasHasDeviceScale,
        Action<SKImage> beforeDrawImageForTesting) =>
        new(new SkiaCanvasAdapter(canvas, beforeDrawImageForTesting), null, false,
            backingSize, viewportOriginPhysical, canvasHasDeviceScale);

    internal static SkiaRenderSurface ForTesting(
        ICanvasAdapter canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical) =>
        ForTesting(canvas, backingSize, viewportOriginPhysical, canvasHasDeviceScale: false);

    internal static SkiaRenderSurface ForTesting(
        ICanvasAdapter canvas,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        bool canvasHasDeviceScale) =>
        new(canvas, null, false, backingSize, viewportOriginPhysical, canvasHasDeviceScale);

    internal ICanvasAdapter Adapter => _canvas;
    // Test-only owned target. Ownership transfers on entry; failures also dispose the native target.
    // Construct the adapter from THIS target's canvas so fault fixtures preserve real raster metadata.
    internal static SkiaRenderSurface CreateOwnedForTesting(SKSurface owned,
        Func<SKCanvas, ICanvasAdapter> adapterFactory)
    {
        ArgumentNullException.ThrowIfNull(owned);
        try
        {
            using var pixels = owned.PeekPixels()
                ?? throw new ArgumentException("A CPU raster is required.", nameof(owned));
            return new SkiaRenderSurface(adapterFactory(owned.Canvas), owned, true,
                new SizeD(pixels.Width, pixels.Height), new PhysicalPoint(0, 0), false);
        }
        catch { owned.Dispose(); throw; }
    }
    internal bool CanvasHasDeviceScale => _canvasHasDeviceScale;
    internal bool IsFrameActive => Volatile.Read(ref _activeThreadId) != 0;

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

        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _ownedSurface?.Dispose();
            if (_ownedSurface is not null)
            {
                _diagnostics?.RecordNativeSurfaceDispose();
            }
        }
        catch
        {
            // Keep the owner retryable when native cleanup or its observer fails.
            Volatile.Write(ref _disposed, 0);
            throw;
        }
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
