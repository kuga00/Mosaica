using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Wpf;

internal readonly record struct WpfPhysicalSize(int Width, int Height)
{
    internal bool IsEmpty => Width <= 0 || Height <= 0;
}

internal sealed class WpfBitmapResource
{
    internal WpfBitmapResource(WriteableBitmap bitmap, int width, int height, int stride)
    {
        Bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
        Width = width;
        Height = height;
        Stride = stride;
    }

    internal WriteableBitmap Bitmap { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal int Stride { get; }
}

/// <summary>Small WPF-owned bitmap operation boundary used by the proof control.</summary>
internal interface IWpfBitmapBackend
{
    WpfBitmapResource Create(WpfPhysicalSize size, double dpiScaleX, double dpiScaleY);
    /// <summary>Retires a library-owned bitmap resource. Implementations must not throw.</summary>
    void Retire(WpfBitmapResource resource);
    void Lock(WpfBitmapResource resource);
    IntPtr BackBuffer(WpfBitmapResource resource);
    int BackBufferStride(WpfBitmapResource resource);
    void Flush(SKCanvas canvas);
    void AddDirtyRect(WpfBitmapResource resource, Int32Rect rect);
    void Unlock(WpfBitmapResource resource);
    void Copy(WpfBitmapResource source, WpfBitmapResource destination);
}

/// <summary>
/// Native ownership seam used by the WPF proof tests.  The borrowed wrapper
/// must be released before its owning SKSurface; production uses the direct
/// Dispose calls and tests may inject deterministic cleanup failures.
/// </summary>
internal interface IWpfBackBufferOwnershipOperations
{
    void DisposeBorrowed(SkiaRenderSurface borrowed);
    void DisposeOwner(SKSurface owner);
}

internal sealed class ActualWpfBackBufferOwnershipOperations : IWpfBackBufferOwnershipOperations
{
    internal static readonly ActualWpfBackBufferOwnershipOperations Instance = new();
    public void DisposeBorrowed(SkiaRenderSurface borrowed) => borrowed.Dispose();
    public void DisposeOwner(SKSurface owner) => owner.Dispose();
}

internal sealed class ActualWpfBitmapBackend : IWpfBitmapBackend
{
    internal static readonly ActualWpfBitmapBackend Instance = new();

    public WpfBitmapResource Create(WpfPhysicalSize size, double dpiScaleX, double dpiScaleY)
    {
        var bitmap = new WriteableBitmap(
            size.Width,
            size.Height,
            96 * dpiScaleX,
            96 * dpiScaleY,
            PixelFormats.Pbgra32,
            null);
        return new WpfBitmapResource(bitmap, size.Width, size.Height, size.Width * 4);
    }

    public void Retire(WpfBitmapResource resource)
    {
        // WriteableBitmap has no IDisposable contract. The adapter's ownership
        // boundary is the reference held by WpfSkiaBackBuffer, so the actual
        // backend has no native retirement work to perform.
    }

    public void Lock(WpfBitmapResource resource) => resource.Bitmap.Lock();
    public IntPtr BackBuffer(WpfBitmapResource resource) => resource.Bitmap.BackBuffer;
    public int BackBufferStride(WpfBitmapResource resource) => resource.Bitmap.BackBufferStride;
    public void Flush(SKCanvas canvas) => canvas.Flush();
    public void AddDirtyRect(WpfBitmapResource resource, Int32Rect rect) => resource.Bitmap.AddDirtyRect(rect);
    public void Unlock(WpfBitmapResource resource) => resource.Bitmap.Unlock();

    public void Copy(WpfBitmapResource source, WpfBitmapResource destination)
    {
        var bytes = checked(source.Width * source.Height * 4);
        var pixels = new byte[bytes];
        source.Bitmap.CopyPixels(pixels, source.Width * 4, 0);
        destination.Bitmap.WritePixels(new Int32Rect(0, 0, destination.Width, destination.Height),
            pixels, destination.Width * 4, 0);
    }
}

/// <summary>
/// Owns WPF WriteableBitmap resources while lending a physical canvas to the
/// shared Skia renderer.  The class never keeps a BackBuffer pointer across a
/// paint call and swaps only a fully rendered candidate.
/// </summary>
internal sealed class WpfSkiaBackBuffer : IDisposable
{
    private readonly object _gate = new();
    private readonly IWpfBitmapBackend _backend;
    private readonly IWpfBackBufferOwnershipOperations _ownership;
    private WpfBitmapResource? _accepted;
    private Exception? _lastFault;
    private bool _disposed;

    internal WpfSkiaBackBuffer(
        IWpfBitmapBackend? backend = null,
        IWpfBackBufferOwnershipOperations? ownership = null)
    {
        _backend = backend ?? ActualWpfBitmapBackend.Instance;
        _ownership = ownership ?? ActualWpfBackBufferOwnershipOperations.Instance;
    }

    internal WriteableBitmap? Bitmap
    {
        get { lock (_gate) return _accepted?.Bitmap; }
    }

    internal WpfPhysicalSize PhysicalSizeForTesting
    {
        get { lock (_gate) return _accepted is null ? default : new(_accepted.Width, _accepted.Height); }
    }

    internal int AcceptedBitmapIdentityForTesting
    {
        get { lock (_gate) return _accepted is null ? 0 : RuntimeHelpers.GetHashCode(_accepted.Bitmap); }
    }

    internal Exception? LastFaultForTesting { get { lock (_gate) return _lastFault; } }

    internal bool Render(
        SizeD logicalSize,
        double deviceScale,
        Action<SkiaRenderSurface> render,
        out WriteableBitmap? accepted)
    {
        ArgumentNullException.ThrowIfNull(render);
        if (!double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(deviceScale));
        var size = PhysicalSize(logicalSize, deviceScale);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            accepted = _accepted?.Bitmap;
        }
        if (size.IsEmpty) return false;

        WpfBitmapResource? candidate = null;
        var locked = false;
        SKSurface? nativeSurface = null;
        SkiaRenderSurface? borrowed = null;
        Exception? primary = null;
        var success = false;
        try
        {
            candidate = _backend.Create(size, deviceScale, deviceScale);
            _backend.Lock(candidate);
            locked = true;
            var pointer = _backend.BackBuffer(candidate);
            var stride = _backend.BackBufferStride(candidate);
            if (pointer == IntPtr.Zero || stride < checked(size.Width * 4))
                throw new InvalidOperationException("WPF returned an invalid Pbgra32 back buffer.");
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            nativeSurface = SKSurface.Create(info, pointer, stride)
                ?? throw new InvalidOperationException("Skia could not borrow the WPF back buffer.");
            borrowed = SkiaRenderSurface.Borrow(
                nativeSurface.Canvas,
                new SizeD(size.Width, size.Height),
                new PhysicalPoint(0, 0),
                canvasHasDeviceScale: true);
            render(borrowed);
            _backend.Flush(nativeSurface.Canvas);
            success = true;
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            primary = exception;
        }
        finally
        {
            // Borrowed wrapper must end before the owner SKSurface, and unlock
            // is attempted for every path after Lock succeeded.
            try { if (borrowed is not null) _ownership.DisposeBorrowed(borrowed); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            try { if (nativeSurface is not null) _ownership.DisposeOwner(nativeSurface); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            if (success && primary is null)
            {
                try
                {
                    if (candidate is null) throw new InvalidOperationException("No WPF bitmap candidate was created.");
                    _backend.AddDirtyRect(candidate, new Int32Rect(0, 0, size.Width, size.Height));
                }
                catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            }
            if (locked)
            {
                try { _backend.Unlock(candidate!); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            }
        }

        if (primary is not null || !success)
        {
            lock (_gate) _lastFault = primary;
            accepted = Bitmap;
            if (candidate is not null)
                _backend.Retire(candidate);
            return false;
        }

        if (candidate is null)
        {
            accepted = Bitmap;
            return false;
        }

        WpfBitmapResource? retired;
        var rejectedByDispose = false;
        lock (_gate)
        {
            if (_disposed)
            {
                accepted = _accepted?.Bitmap;
                rejectedByDispose = true;
                retired = null;
            }
            else
            {
                retired = _accepted;
                _accepted = candidate;
                _lastFault = null;
                accepted = candidate.Bitmap;
            }
        }
        if (rejectedByDispose)
        {
            _backend.Retire(candidate);
            return false;
        }
        // Retire outside _gate: backend seams may synchronously re-enter the
        // buffer and the internal backend contract is no-throw.
        if (retired is not null)
            _backend.Retire(retired);
        return true;
    }

    internal bool CopyAcceptedTo(WpfSkiaBackBuffer destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        WpfBitmapResource? source;
        lock (_gate)
        {
            if (_disposed || _accepted is null) return false;
            source = _accepted;
        }
        return destination.CopyFrom(source);
    }

    internal bool RenderAccepted(
        SizeD logicalSize,
        double deviceScale,
        Action<SkiaRenderSurface> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        WpfBitmapResource? resource;
        lock (_gate)
        {
            if (_disposed || _accepted is null) return false;
            resource = _accepted;
        }

        var locked = false;
        SKSurface? nativeSurface = null;
        SkiaRenderSurface? borrowed = null;
        Exception? primary = null;
        var success = false;
        try
        {
            _backend.Lock(resource);
            locked = true;
            var pointer = _backend.BackBuffer(resource);
            var stride = _backend.BackBufferStride(resource);
            if (pointer == IntPtr.Zero || stride < checked(resource.Width * 4))
                throw new InvalidOperationException("WPF returned an invalid Pbgra32 back buffer.");
            nativeSurface = SKSurface.Create(
                new SKImageInfo(resource.Width, resource.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                pointer,
                stride) ?? throw new InvalidOperationException("Skia could not borrow the WPF back buffer.");
            borrowed = SkiaRenderSurface.Borrow(
                nativeSurface.Canvas,
                new SizeD(resource.Width, resource.Height),
                new PhysicalPoint(0, 0),
                canvasHasDeviceScale: true);
            render(borrowed);
            _backend.Flush(nativeSurface.Canvas);
            success = true;
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            primary = exception;
        }
        finally
        {
            try { if (borrowed is not null) _ownership.DisposeBorrowed(borrowed); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            try { if (nativeSurface is not null) _ownership.DisposeOwner(nativeSurface); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            if (success && primary is null)
            {
                try { _backend.AddDirtyRect(resource, new Int32Rect(0, 0, resource.Width, resource.Height)); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            }
            if (locked)
            {
                try { _backend.Unlock(resource); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { primary ??= exception; }
            }
        }
        lock (_gate) _lastFault = primary;
        return success && primary is null;
    }

    private bool CopyFrom(WpfBitmapResource source)
    {
        lock (_gate)
        {
            if (_disposed) return false;
        }

        WpfBitmapResource? candidate = null;
        Exception? primary = null;
        try
        {
            var size = new WpfPhysicalSize(source.Width, source.Height);
            // A presentation copy must retain the source bitmap's DPI metadata;
            // changing only the pixel dimensions would make a same-identity
            // resize/DPI path relabel the accepted image.
            var dpiScaleX = source.Bitmap.DpiX / 96.0;
            var dpiScaleY = source.Bitmap.DpiY / 96.0;
            if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0) dpiScaleX = 1;
            if (!double.IsFinite(dpiScaleY) || dpiScaleY <= 0) dpiScaleY = 1;
            candidate = _backend.Create(size, dpiScaleX, dpiScaleY);
            _backend.Copy(source, candidate);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            primary = exception;
        }

        if (primary is not null || candidate is null)
        {
            lock (_gate) _lastFault = primary;
            if (candidate is not null)
                _backend.Retire(candidate);
            return false;
        }

        WpfBitmapResource? retired;
        var rejectedByDispose = false;
        lock (_gate)
        {
            if (_disposed)
            {
                rejectedByDispose = true;
                retired = null;
            }
            else
            {
                retired = _accepted;
                _accepted = candidate;
                _lastFault = null;
            }
        }

        if (rejectedByDispose)
        {
            _backend.Retire(candidate);
            return false;
        }

        if (retired is not null)
            _backend.Retire(retired);
        return true;
    }

    internal static WpfPhysicalSize PhysicalSize(SizeD logicalSize, double deviceScale)
    {
        if (!double.IsFinite(deviceScale) || deviceScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(deviceScale));
        if (!double.IsFinite(logicalSize.Width) || !double.IsFinite(logicalSize.Height)
            || logicalSize.Width < 0 || logicalSize.Height < 0)
            throw new ArgumentOutOfRangeException(nameof(logicalSize));
        var scaledWidth = logicalSize.Width * deviceScale;
        var scaledHeight = logicalSize.Height * deviceScale;
        if (!double.IsFinite(scaledWidth) || !double.IsFinite(scaledHeight)
            || scaledWidth > int.MaxValue || scaledHeight > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(logicalSize), "Physical dimensions are not representable.");
        var width = (int)Math.Ceiling(scaledWidth);
        var height = (int)Math.Ceiling(scaledHeight);
        return new WpfPhysicalSize(width, height);
    }

    public void Dispose()
    {
        WpfBitmapResource? retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            retired = _accepted;
            _accepted = null;
        }

        if (retired is not null)
            _backend.Retire(retired);
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;
}
