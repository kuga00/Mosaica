using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Frame-local native ownership for raster sprite slices.</summary>
internal sealed class SkiaSpriteImageLease : IDisposable
{
    internal const long MaxPixels = 6_291_456;

    private readonly Dictionary<SpriteImageSlice, Entry> _entries =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<Entry> _creationOrder = new();
    private int _disposed;

    private SkiaSpriteImageLease()
    {
    }

    internal int EntryCount => _entries.Count;

    internal static SkiaSpriteImageLease Build(IReadOnlyList<LabelIconDrawCommand> icons)
    {
        return BuildCore(icons, MaxPixels);
    }

    internal static SkiaSpriteImageLease BuildForTesting(
        IReadOnlyList<LabelIconDrawCommand> icons,
        long maxPixels)
    {
        if (maxPixels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPixels));
        }

        return BuildCore(icons, maxPixels);
    }

    private static SkiaSpriteImageLease BuildCore(
        IReadOnlyList<LabelIconDrawCommand> icons,
        long maxPixels)
    {
        ArgumentNullException.ThrowIfNull(icons);

        var slices = new List<SpriteImageSlice>();
        var distinct = new HashSet<SpriteImageSlice>(ReferenceEqualityComparer.Instance);
        foreach (var icon in icons)
        {
            ArgumentNullException.ThrowIfNull(icon);
            if (!distinct.Add(icon.Slice)) continue;
            slices.Add(icon.Slice);
        }

        long totalPixels = 0;
        foreach (var slice in slices)
        {
            totalPixels = checked(totalPixels + checked((long)slice.PixelWidth * slice.PixelHeight));
        }

        if (totalPixels > maxPixels)
        {
            throw new InvalidOperationException("The sprite native pixel limit was exceeded.");
        }

        var lease = new SkiaSpriteImageLease();
        try
        {
            foreach (var slice in slices)
            {
                var entry = Entry.Create(slice);
                lease._creationOrder.Add(entry);
                lease._entries.Add(slice, entry);
            }

            return lease;
        }
        catch (Exception primary) when (!SkiaTileRenderer.IsProcessFatalForLabels(primary))
        {
            try
            {
                lease.Dispose();
            }
            catch (Exception cleanup) when (!SkiaTileRenderer.IsProcessFatalForLabels(cleanup))
            {
                SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanup);
            }

            ExceptionDispatchInfo.Capture(primary).Throw();
            throw;
        }
    }

    internal bool TryGetEntry(SpriteImageSlice slice, out Entry entry) =>
        _entries.TryGetValue(slice, out entry!);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ExceptionDispatchInfo? first = null;
        for (var index = _creationOrder.Count - 1; index >= 0; index--)
        {
            var entry = _creationOrder[index];
            try
            {
                entry.Dispose();
            }
            catch (Exception exception) when (!SkiaTileRenderer.IsProcessFatalForLabels(exception))
            {
                first ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        _entries.Clear();
        _creationOrder.Clear();
        first?.Throw();
    }

    internal sealed class Entry : IDisposable
    {
        private int _disposed;

        private Entry(SpriteImageSlice slice, SKBitmap bitmap, SKImage image)
        {
            Slice = slice;
            Bitmap = bitmap;
            Image = image;
            Source = new SKRect(0, 0, slice.PixelWidth, slice.PixelHeight);
        }

        internal SpriteImageSlice Slice { get; }
        internal SKBitmap Bitmap { get; }
        internal SKImage Image { get; }
        internal SKRect Source { get; }

        internal static Entry Create(SpriteImageSlice slice)
        {
            var expected = checked(slice.PixelWidth * slice.PixelHeight * 4);
            if (slice.PremultipliedRgba.Length != expected)
            {
                throw new InvalidOperationException("Sprite RGBA length does not match its dimensions.");
            }

            var info = new SKImageInfo(
                slice.PixelWidth,
                slice.PixelHeight,
                SKColorType.Rgba8888,
                SKAlphaType.Premul);
            SKBitmap? bitmap = null;
            SKImage? image = null;
            GCHandle? sourcePin = null;
            try
            {
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteBitmap);
                bitmap = new SKBitmap(info);
                if (bitmap.RowBytes != checked(slice.PixelWidth * 4))
                {
                    throw new InvalidOperationException("Sprite row stride is not tightly packed RGBA8.");
                }

                var destination = bitmap.GetPixels();
                if (destination == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Skia returned a null sprite pixel buffer.");
                }

                var sourceMemory = slice.PremultipliedRgba;
                byte[] source;
                var sourceOffset = 0;
                if (MemoryMarshal.TryGetArray(sourceMemory, out var segment)
                    && segment.Array is { } array)
                {
                    source = array;
                    sourceOffset = segment.Offset;
                }
                else
                {
                    source = sourceMemory.ToArray();
                }

                sourcePin = GCHandle.Alloc(source, GCHandleType.Pinned);
                var sourceAddress = IntPtr.Add(sourcePin.Value.AddrOfPinnedObject(), sourceOffset);
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteCopy);
                Marshal.Copy(source, sourceOffset, destination, expected);
                if (SkiaTileRenderer.SpriteCopyForTesting is { } copyObserver)
                {
                    SkiaTileRenderer.InvokeLabelObserver(
                        copyObserver,
                        new SkiaSpriteCopySnapshot(
                            slice.Name,
                            slice.PixelWidth,
                            slice.PixelHeight,
                            destination,
                            sourceAddress,
                            Enumerable.Range(0, expected)
                                .Select(index => Marshal.ReadByte(destination, index))
                                .ToArray()));
                }
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteImageCreate);
                image = SKImage.FromBitmap(bitmap)
                    ?? throw new InvalidOperationException("Skia could not create a sprite image.");
                return new Entry(slice, bitmap, image);
            }
            catch
            {
                if (image is not null)
                {
                    try
                    {
                        SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.SpriteImageDisposedForTesting, image);
                        SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteImage);
                    }
                    catch (Exception cleanup) when (!SkiaTileRenderer.IsProcessFatalForLabels(cleanup))
                    {
                        SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanup);
                    }

                    try { image.Dispose(); }
                    catch (Exception cleanup) when (!SkiaTileRenderer.IsProcessFatalForLabels(cleanup))
                    { SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanup); }
                }

                if (bitmap is not null)
                {
                    try
                    {
                        SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.SpriteBitmapDisposedForTesting, bitmap);
                        SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteBitmap);
                    }
                    catch (Exception cleanup) when (!SkiaTileRenderer.IsProcessFatalForLabels(cleanup))
                    {
                        SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanup);
                    }

                    try { bitmap.Dispose(); }
                    catch (Exception cleanup) when (!SkiaTileRenderer.IsProcessFatalForLabels(cleanup))
                    { SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanup); }
                }
                throw;
            }
            finally
            {
                if (sourcePin is { IsAllocated: true }) sourcePin.Value.Free();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            ExceptionDispatchInfo? first = null;
            try
            {
                SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.SpriteImageDisposedForTesting, Image);
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteImage);
            }
            catch (Exception exception) when (!SkiaTileRenderer.IsProcessFatalForLabels(exception))
            { first = ExceptionDispatchInfo.Capture(exception); }
            try
            {
                Image.Dispose();
            }
            catch (Exception exception) when (!SkiaTileRenderer.IsProcessFatalForLabels(exception))
            { first ??= ExceptionDispatchInfo.Capture(exception); }
            try
            {
                SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.SpriteBitmapDisposedForTesting, Bitmap);
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteBitmap);
            }
            catch (Exception exception) when (!SkiaTileRenderer.IsProcessFatalForLabels(exception))
            { first ??= ExceptionDispatchInfo.Capture(exception); }
            try
            {
                Bitmap.Dispose();
            }
            catch (Exception exception) when (!SkiaTileRenderer.IsProcessFatalForLabels(exception))
            { first ??= ExceptionDispatchInfo.Capture(exception); }
            first?.Throw();
        }
    }

    private sealed class ReferenceEqualityComparer : IEqualityComparer<SpriteImageSlice>
    {
        internal static readonly ReferenceEqualityComparer Instance = new();
        public bool Equals(SpriteImageSlice? x, SpriteImageSlice? y) => ReferenceEquals(x, y);
        public int GetHashCode(SpriteImageSlice obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
