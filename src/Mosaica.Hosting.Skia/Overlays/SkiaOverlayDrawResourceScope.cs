using System.Runtime.ExceptionServices;
using Mosaica.Control;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal readonly record struct SkiaOverlayResourceDiagnosticsSnapshot(
    long PaintRequests,
    long PaintCreates,
    long PaintReuseHits,
    long ScratchPathRequests,
    long ScratchPathCreates,
    long ScratchPathResetUses,
    long ScratchPathDisposes,
    long DrawSubmits,
    long CleanupAttempts,
    long CleanupFailures);

internal readonly record struct SkiaOverlayPaintKey(
    SKColor Color,
    SKPaintStyle Style,
    float StrokeWidth,
    SKStrokeCap StrokeCap,
    SKStrokeJoin StrokeJoin);

/// <summary>
/// Owns only the native draw resources created by one overlay render call.
/// The instance must never escape that call or be shared by another surface.
/// </summary>
internal sealed class SkiaOverlayDrawResourceScope : IDisposable
{
    private readonly SkiaOverlayRendererTestHooks? _hooks;
    private readonly List<OwnedResource> _owned = new();
    private readonly Dictionary<SkiaOverlayPaintKey, SKPaint> _paintCache = new();
    private SKPath? _scratchPath;
    private bool _disposed;
    private long _paintRequests;
    private long _paintCreates;
    private long _paintReuseHits;
    private long _scratchPathRequests;
    private long _scratchPathCreates;
    private long _scratchPathResetUses;
    private long _scratchPathDisposes;
    private long _drawSubmits;
    private long _cleanupAttempts;
    private long _cleanupFailures;

    internal SkiaOverlayDrawResourceScope(SkiaOverlayRendererTestHooks? hooks)
    {
        _hooks = hooks;
    }

    internal SkiaOverlayResourceDiagnosticsSnapshot Diagnostics => new(
        _paintRequests,
        _paintCreates,
        _paintReuseHits,
        _scratchPathRequests,
        _scratchPathCreates,
        _scratchPathResetUses,
        _scratchPathDisposes,
        _drawSubmits,
        _cleanupAttempts,
        _cleanupFailures);

    internal SKPath BeginItem()
    {
        ThrowIfDisposed();
        Increment(ref _scratchPathRequests);
        var path = _scratchPath ??= CreateScratchPath();
        path.Reset();
        path.FillType = SKPathFillType.Winding;
        Increment(ref _scratchPathResetUses);
        return path;
    }

    internal SKPaint GetPaint(
        MapOverlayColor color,
        double opacity,
        SKPaintStyle style,
        double width,
        SKStrokeCap cap,
        SKStrokeJoin join,
        string stage)
    {
        ThrowIfDisposed();
        Increment(ref _paintRequests);
        var key = new SkiaOverlayPaintKey(
            new SKColor(color.Red, color.Green, color.Blue, MultipliedAlpha(color.Alpha, opacity)),
            style,
            style == SKPaintStyle.Stroke ? ToFloat(width) : 0,
            cap,
            join);
        if (_paintCache.TryGetValue(key, out var cached))
        {
            Increment(ref _paintReuseHits);
            return cached;
        }

        var paint = CreatePaint(key, stage);
        _paintCache.Add(key, paint);
        return paint;
    }

    internal void Draw(SkiaRenderFrame frame, SKPath path, SKPaint paint, string stage)
    {
        ThrowIfDisposed();
        _hooks?.BeforeDraw?.Invoke(stage, path, paint);
        Increment(ref _drawSubmits);
        frame.Surface.Adapter.DrawPath(path, paint);
        _hooks?.AfterDraw?.Invoke(stage, path, paint);
    }

    internal Exception? DisposeAndCapture()
    {
        if (_disposed) return null;
        _disposed = true;
        Exception? first = null;
        for (var index = _owned.Count - 1; index >= 0; index--)
        {
            var owned = _owned[index];
            Increment(ref _cleanupAttempts);
            try
            {
                owned.Object.Dispose();
            }
            catch (Exception exception)
            {
                Increment(ref _cleanupFailures);
                first ??= exception;
                continue;
            }

            try
            {
                if (owned.Object is SKPath) Increment(ref _scratchPathDisposes);
                _hooks?.NativeDisposed?.Invoke(owned.Stage, owned.Object);
            }
            catch (Exception exception)
            {
                Increment(ref _cleanupFailures);
                first ??= exception;
            }
        }

        _paintCache.Clear();
        _scratchPath = null;
        return first;
    }

    public void Dispose()
    {
        var failure = DisposeAndCapture();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private SKPath CreateScratchPath()
    {
        SKPath? local = new();
        try
        {
            var path = Register(local!, "ScratchPath");
            local = null;
            path.Reset();
            path.FillType = SKPathFillType.Winding;
            Increment(ref _scratchPathCreates);
            _hooks?.NativeCreated?.Invoke("ScratchPath", path);
            return path;
        }
        catch
        {
            if (local is not null)
            {
                try { local.Dispose(); }
                catch { }
            }
            throw;
        }
    }

    private SKPaint CreatePaint(SkiaOverlayPaintKey key, string stage)
    {
        SKPaint? local = new();
        try
        {
            var paint = Register(local!, stage);
            local = null;
            // Count the native instance once ownership has transferred to this
            // scope, before any initialization or NativeCreated callback can
            // fail.  This is intentionally independent from cache publication.
            Increment(ref _paintCreates);
            paint.IsAntialias = true;
            paint.Style = key.Style;
            paint.Color = key.Color;
            paint.StrokeWidth = key.StrokeWidth;
            paint.StrokeCap = key.StrokeCap;
            paint.StrokeJoin = key.StrokeJoin;
            _hooks?.NativeCreated?.Invoke(stage, paint);
            return paint;
        }
        catch
        {
            if (local is not null)
            {
                try { local.Dispose(); }
                catch { }
            }
            throw;
        }
    }

    private T Register<T>(T value, string stage) where T : SKObject
    {
        _owned.Add(new OwnedResource(value, stage));
        return value;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SkiaOverlayDrawResourceScope));
    }

    private static byte MultipliedAlpha(byte alpha, double opacity) =>
        checked((byte)Math.Round(alpha * opacity, MidpointRounding.AwayFromZero));

    private static float ToFloat(double value)
    {
        var result = (float)value;
        if (!float.IsFinite(result)) throw new InvalidOperationException("Overlay paint value is not finite.");
        return result;
    }

    private static void Increment(ref long value)
    {
        if (value != long.MaxValue) value++;
    }

    private sealed record OwnedResource(SKObject Object, string Stage);
}
