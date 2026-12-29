using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Immutable MapLibre-compatible SDF constants for one renderer pass.</summary>
internal readonly record struct SkiaSdfTextProfile
{
    internal SkiaSdfTextProfile(
        double baseGlyphSize,
        double distanceRadius,
        double edgeCutoff,
        double edgeGamma)
    {
        RequirePositiveFinite(baseGlyphSize, nameof(baseGlyphSize));
        RequirePositiveFinite(distanceRadius, nameof(distanceRadius));
        if (!double.IsFinite(edgeCutoff) || edgeCutoff is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(edgeCutoff));
        }

        RequirePositiveFinite(edgeGamma, nameof(edgeGamma));
        BaseGlyphSize = baseGlyphSize;
        DistanceRadius = distanceRadius;
        EdgeCutoff = edgeCutoff;
        EdgeGamma = edgeGamma;
    }

    internal double BaseGlyphSize { get; }
    internal double DistanceRadius { get; }
    internal double EdgeCutoff { get; }
    internal double EdgeGamma { get; }

    internal static SkiaSdfTextProfile Default => new(24.0, 8.0, 0.75, 0.105);

    private static void RequirePositiveFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(name, value, "The SDF profile value must be finite and positive.");
        }
    }
}

internal sealed record SkiaSdfLookupSnapshot(
    double FontScale,
    double PhysicalScale,
    double FillCenter,
    double FillGamma,
    double? HaloCenter,
    double? HaloGamma,
    double FillCombinedAlpha,
    double HaloCombinedAlpha,
    IReadOnlyList<byte> FillLookup,
    IReadOnlyList<byte>? HaloLookup);

internal sealed record SkiaGlyphAtlasSnapshot(
    int PageCount,
    long AllocatedPixels,
    IReadOnlyList<(int Width, int Height)> Pages);

internal sealed record SkiaSpriteCopySnapshot(
    string Name,
    int Width,
    int Height,
    IntPtr SourceAddress,
    IntPtr NativeAddress,
    IReadOnlyList<byte> NativeBytes);

/// <summary>Internal-only fault points for native wrapper disposal tests.</summary>
internal enum SkiaLabelResourceKind
{
    AtlasImageCreate,
    AtlasImagePublish,
    AtlasImageRollback,
    AtlasImage,
    AtlasBitmapRollback,
    AtlasBitmap,
    Paint,
    PaintCreate,
    ColorFilter,
    SpriteImageCreate,
    SpriteBitmap,
    SpriteImage,
    SpriteCopy,
    SpritePaintCreate,
    SpriteImageDraw,
}

internal sealed class SkiaGlyphAtlasLease : IDisposable
{
    internal const int MaxPageSide = 2048;
    internal const int MaxPageCount = 64;
    internal const long MaxPixels = 16L * 1024L * 1024L;
    private readonly List<SkiaGlyphAtlasPage> _pages;
    private readonly Dictionary<SkiaBitmapIdentity, SkiaGlyphAtlasEntry> _entries;
    private int _disposed;

    private SkiaGlyphAtlasLease(
        List<SkiaGlyphAtlasPage> pages,
        Dictionary<SkiaBitmapIdentity, SkiaGlyphAtlasEntry> entries)
    {
        _pages = pages;
        _entries = entries;
    }

    internal IReadOnlyList<SkiaGlyphAtlasPage> Pages => _pages;
    internal IReadOnlyList<SkiaGlyphAtlasPage> PagesForTesting => _pages;
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal long AllocatedPixels => _pages.Sum(static page => (long)page.Width * page.Height);

    internal static bool IsPageCountAllowedForTesting(int pageCount) =>
        pageCount is >= 0 and <= MaxPageCount;

    internal static SkiaGlyphAtlasLease Build(IReadOnlyList<SkiaLabelGlyphWork> glyphs)
    {
        ArgumentNullException.ThrowIfNull(glyphs);
        var identities = new List<SkiaBitmapIdentity>();
        var identityMap = new Dictionary<SkiaBitmapIdentity, SkiaBitmapIdentity>();
        foreach (var glyph in glyphs)
        {
            if (identityMap.TryGetValue(glyph.Identity, out var canonical))
            {
                glyph.Identity = canonical;
                continue;
            }

            identityMap.Add(glyph.Identity, glyph.Identity);
            identities.Add(glyph.Identity);
        }

        var pagePlans = new List<SkiaAtlasPagePlan>();
        var entries = new Dictionary<SkiaBitmapIdentity, SkiaGlyphAtlasEntry>();
        var pages = new List<SkiaGlyphAtlasPage>();
        try
        {
            foreach (var identity in identities)
            {
                var width = identity.Width;
                var height = identity.Height;
                if (width <= 0 || height <= 0
                    || width > MaxPageSide - 2
                    || height > MaxPageSide - 2)
                {
                    throw new InvalidOperationException("A glyph bitmap cannot fit inside a SDF atlas page with gutters.");
                }

                if (pagePlans.Count == 0)
                {
                    pagePlans.Add(new SkiaAtlasPagePlan());
                }

                var page = pagePlans[^1];
                if (!page.TryPlace(identity, out var placement))
                {
                    page = new SkiaAtlasPagePlan();
                    pagePlans.Add(page);
                    if (!page.TryPlace(identity, out placement))
                    {
                        throw new InvalidOperationException("A glyph bitmap cannot fit inside a SDF atlas page.");
                    }
                }

                entries.Add(identity, new SkiaGlyphAtlasEntry(identity, pagePlans.Count - 1, placement));
            }

            if (!IsPageCountAllowedForTesting(pagePlans.Count))
            {
                throw new InvalidOperationException("The SDF atlas exceeds the maximum page count.");
            }

            var totalPixels = pagePlans.Sum(static page => page.Width * (long)page.Height);
            if (totalPixels > MaxPixels)
            {
                throw new InvalidOperationException("The SDF atlas exceeds the packed native pixel limit.");
            }

            pages = new List<SkiaGlyphAtlasPage>(pagePlans.Count);
            foreach (var pagePlan in pagePlans)
            {
                pages.Add(SkiaGlyphAtlasPage.Create(pagePlan));
            }

            var snapshot = new SkiaGlyphAtlasSnapshot(
                pages.Count,
                totalPixels,
                pages.Select(static page => (page.Width, page.Height)).ToArray());
            SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.GlyphAtlasSnapshotForTesting, snapshot);
            return new SkiaGlyphAtlasLease(pages, entries);
        }
        catch (Exception exception)
        {
            entries.Clear();
            var primary = ExceptionDispatchInfo.Capture(exception);
            ExceptionDispatchInfo? cleanupFailure = null;
            ExceptionDispatchInfo? fatalCleanup = null;
            DisposePages(pages, ref cleanupFailure, ref fatalCleanup);
            if (fatalCleanup is not null)
            {
                fatalCleanup.Throw();
            }

            if (cleanupFailure is not null)
            {
                SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanupFailure.SourceException);
            }

            primary.Throw();
            throw new InvalidOperationException("Unreachable.");
        }
    }

    internal bool TryGetEntry(SkiaBitmapIdentity identity, out SkiaGlyphAtlasEntry entry) =>
        _entries.TryGetValue(identity, out entry!);

    internal SKImage GetImage(int pageIndex)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(SkiaGlyphAtlasLease));
        return _pages[pageIndex].Image;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ExceptionDispatchInfo? firstFailure = null;
        ExceptionDispatchInfo? fatalFailure = null;
        for (var index = _pages.Count - 1; index >= 0; index--)
        {
            try
            {
                _pages[index].Dispose();
            }
            catch (Exception exception)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
            }
        }

        SkiaTileRenderer.ThrowCapturedLabelFailures(firstFailure, fatalFailure);
    }

    private static void DisposePages(
        IEnumerable<SkiaGlyphAtlasPage> pages,
        ref ExceptionDispatchInfo? firstFailure,
        ref ExceptionDispatchInfo? fatalFailure)
    {
        foreach (var page in pages.Reverse())
        {
            try
            {
                page.Dispose();
            }
            catch (Exception exception)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
            }
        }
    }
}

internal sealed class SkiaGlyphAtlasPage : IDisposable
{
    private int _disposed;

    private SkiaGlyphAtlasPage(SKBitmap bitmap, SKImage image, int width, int height)
    {
        Bitmap = bitmap;
        Image = image;
        Width = width;
        Height = height;
    }

    internal SKBitmap Bitmap { get; }
    internal SKImage Image { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal static SkiaGlyphAtlasPage Create(SkiaAtlasPagePlan plan)
    {
        var info = new SKImageInfo(plan.Width, plan.Height, SKColorType.Alpha8, SKAlphaType.Unpremul);
        var bitmap = new SKBitmap(info);
        SKImage? image = null;
        try
        {
            // Alpha8 pages must not depend on allocator zero-initialization.
            bitmap.Erase(SKColors.Transparent);
            foreach (var item in plan.Entries)
            {
                CopyBitmap(item.Identity, bitmap, item.X, item.Y);
            }

            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasImageCreate);
            image = SKImage.FromBitmap(bitmap)
                ?? throw new InvalidOperationException("Skia could not create an atlas image.");
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasImagePublish);
            return new SkiaGlyphAtlasPage(bitmap, image, plan.Width, plan.Height);
        }
        catch (Exception primaryException)
        {
            var primary = ExceptionDispatchInfo.Capture(primaryException);
            ExceptionDispatchInfo? cleanupFailure = null;
            ExceptionDispatchInfo? fatalCleanup = null;
            if (image is not null)
            {
                try
                {
                    SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.GlyphAtlasImageDisposedForTesting, image);
                    SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasImageRollback);
                }
                catch (Exception cleanupException)
                {
                    SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanupException);
                }

                try
                {
                    image.Dispose();
                }
                catch (Exception cleanupException)
                {
                    SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanupException);
                }
            }

            try
            {
                SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting, bitmap);
                SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasBitmapRollback);
            }
            catch (Exception cleanupException)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanupException);
            }

            try
            {
                bitmap.Dispose();
            }
            catch (Exception cleanupException)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, cleanupException);
            }

            if (fatalCleanup is not null)
            {
                fatalCleanup.Throw();
            }

            if (cleanupFailure is not null)
            {
                SkiaTileRenderer.ReportLabelCleanupFailureNoThrow(cleanupFailure.SourceException);
            }

            primary.Throw();
            throw new InvalidOperationException("Unreachable.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        ExceptionDispatchInfo? firstFailure = null;
        ExceptionDispatchInfo? fatalFailure = null;
        try
        {
            // Observers run while the handle is still valid; their failures are
            // guarded and never become part of the renderer's draw contract.
            SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.GlyphAtlasImageDisposedForTesting, Image);
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasImage);
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        try
        {
            Image.Dispose();
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        try
        {
            SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.GlyphAtlasBitmapDisposedForTesting, Bitmap);
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.AtlasBitmap);
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        try
        {
            Bitmap.Dispose();
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        SkiaTileRenderer.ThrowCapturedLabelFailures(firstFailure, fatalFailure);
    }

    private static void CopyBitmap(
        SkiaBitmapIdentity identity,
        SKBitmap bitmap,
        int destinationX,
        int destinationY)
    {
        var pixels = bitmap.GetPixels();
        if (pixels == IntPtr.Zero)
        {
            throw new InvalidOperationException("Skia returned a null atlas pixel buffer.");
        }

        var bytes = identity.Bytes.Span;
        for (var row = 0; row < identity.Height; row++)
        {
            var source = bytes.Slice(row * identity.Width, identity.Width).ToArray();
            var destination = IntPtr.Add(
                pixels,
                checked((destinationY + row) * bitmap.RowBytes + destinationX));
            Marshal.Copy(source, 0, destination, source.Length);
        }
    }
}

internal sealed class SkiaAtlasPagePlan
{
    private readonly List<SkiaAtlasEntryPlacement> _entries = [];
    private int _nextX = 1;
    private int _nextY = 1;
    private int _rowHeight;
    private int _width = 1;
    private int _height = 1;

    internal IReadOnlyList<SkiaAtlasEntryPlacement> Entries => _entries;
    internal int Width => _width;
    internal int Height => _height;

    internal bool TryPlace(SkiaBitmapIdentity identity, out SkiaAtlasEntryPlacement placement)
    {
        var x = _nextX;
        var y = _nextY;
        if (x + identity.Width + 1 > SkiaGlyphAtlasLease.MaxPageSide)
        {
            x = 1;
            y += _rowHeight + 1;
            _rowHeight = 0;
        }

        if (y + identity.Height + 1 > SkiaGlyphAtlasLease.MaxPageSide)
        {
            placement = default;
            return false;
        }

        placement = new SkiaAtlasEntryPlacement(identity, x, y);
        _entries.Add(placement);
        _nextX = x + identity.Width + 1;
        _nextY = y;
        _rowHeight = Math.Max(_rowHeight, identity.Height);
        _width = Math.Max(_width, x + identity.Width + 1);
        _height = Math.Max(_height, y + identity.Height + 1);
        return true;
    }
}

internal readonly record struct SkiaAtlasEntryPlacement(
    SkiaBitmapIdentity Identity,
    int X,
    int Y);

internal sealed class SkiaGlyphAtlasEntry
{
    internal SkiaGlyphAtlasEntry(SkiaBitmapIdentity identity, int pageIndex, SkiaAtlasEntryPlacement placement)
    {
        Identity = identity;
        PageIndex = pageIndex;
        Source = new SKRect(
            placement.X,
            placement.Y,
            placement.X + identity.Width,
            placement.Y + identity.Height);
    }

    internal SkiaBitmapIdentity Identity { get; }
    internal int PageIndex { get; }
    internal SKRect Source { get; }
}

internal sealed class SkiaBitmapIdentity : IEquatable<SkiaBitmapIdentity>
{
    internal SkiaBitmapIdentity(int width, int height, ReadOnlyMemory<byte> bytes)
    {
        Width = width;
        Height = height;
        Bytes = bytes.ToArray();
    }

    internal int Width { get; }
    internal int Height { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }

    public bool Equals(SkiaBitmapIdentity? other) =>
        other is not null
        && Width == other.Width
        && Height == other.Height
        && Bytes.Span.SequenceEqual(other.Bytes.Span);

    public override bool Equals(object? obj) => Equals(obj as SkiaBitmapIdentity);

    public override int GetHashCode()
    {
        var overrideHash = SkiaTileRenderer.GlyphBitmapHashForTesting;
        if (overrideHash is not null)
        {
            return HashCode.Combine(Width, Height, overrideHash(Bytes));
        }

        var hash = new HashCode();
        hash.Add(Width);
        hash.Add(Height);
        foreach (var value in Bytes.Span) hash.Add(value);
        return hash.ToHashCode();
    }
}

internal sealed class SkiaLabelGlyphWork
{
    internal SkiaLabelGlyphWork(
        LabelGlyphDrawCommand command,
        SkiaBitmapIdentity identity,
        SKRect destination,
        double rotationDegreesScreen = 0.0)
    {
        Command = command;
        Identity = identity;
        Destination = destination;
        RotationDegreesScreen = rotationDegreesScreen;
    }

    internal LabelGlyphDrawCommand Command { get; }
    internal SkiaBitmapIdentity Identity { get; set; }
    internal SKRect Destination { get; }
    internal double RotationDegreesScreen { get; }
}

internal sealed class SkiaValidatedPlacement
{
    internal SkiaValidatedPlacement(
        LabelPlacementResult placement,
        IReadOnlyList<SkiaLabelGlyphWork> glyphs,
        IReadOnlyList<SkiaLabelIconWork> icons,
        SkiaSdfLookupSnapshot lookup,
        IReadOnlyList<LabelTraceId> diagnosticLabels)
    {
        Placement = placement;
        Glyphs = glyphs;
        Icons = icons;
        Lookup = lookup;
        DiagnosticLabels = diagnosticLabels;
    }

    internal LabelPlacementResult Placement { get; }
    internal IReadOnlyList<SkiaLabelGlyphWork> Glyphs { get; }
    internal IReadOnlyList<SkiaLabelIconWork> Icons { get; }
    internal SkiaSdfLookupSnapshot Lookup { get; }
    internal IReadOnlyList<LabelTraceId> DiagnosticLabels { get; }
}

internal sealed class SkiaLabelIconWork
{
    internal SkiaLabelIconWork(LabelIconDrawCommand command, SKRect destination)
    {
        Command = command;
        Destination = destination;
    }

    internal LabelIconDrawCommand Command { get; }
    internal SKRect Destination { get; }
}

internal sealed partial class SkiaTileRenderer
{
    private static readonly byte[] IdentityLookup = Enumerable.Range(0, 256).Select(static value => (byte)value).ToArray();
    private static readonly AsyncLocal<SkiaSdfTextProfile?> SdfProfileObserver = new();
    private static readonly AsyncLocal<Action<SkiaSdfLookupSnapshot>?> SdfLookupObserver = new();
    private static readonly AsyncLocal<Action<SkiaGlyphAtlasSnapshot>?> GlyphAtlasSnapshotObserver = new();
    private static readonly AsyncLocal<Func<ReadOnlyMemory<byte>, int>?> GlyphBitmapHashObserver = new();
    private static readonly AsyncLocal<Action<SKBitmap>?> GlyphAtlasBitmapDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKImage>?> GlyphAtlasImageDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKPaint>?> LabelPaintDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKColorFilter>?> LabelFilterDisposedObserver = new();
    private static readonly AsyncLocal<Func<SkiaLabelResourceKind, Exception?>?> LabelResourceFaultObserver = new();
    private static readonly AsyncLocal<Action<SkiaSpriteCopySnapshot>?> SpriteCopyObserver = new();
    private static readonly AsyncLocal<Action<SKImage>?> SpriteImageDisposedObserver = new();
    private static readonly AsyncLocal<Action<SKBitmap>?> SpriteBitmapDisposedObserver = new();
    private static readonly AsyncLocal<Action<SkiaLabelDrawResourceDiagnosticsSnapshot>?>
        LabelDrawResourceDiagnosticsObserver = new();
    private static readonly AsyncLocal<Action<Exception>?> LabelCleanupFailureObserver = new();

    internal static SkiaSdfTextProfile? SdfProfileForTesting
    {
        get => SdfProfileObserver.Value;
        set => SdfProfileObserver.Value = value;
    }

    internal static Action<SkiaSdfLookupSnapshot>? SdfLookupForTesting
    {
        get => SdfLookupObserver.Value;
        set => SdfLookupObserver.Value = value;
    }

    internal static Action<SkiaGlyphAtlasSnapshot>? GlyphAtlasSnapshotForTesting
    {
        get => GlyphAtlasSnapshotObserver.Value;
        set => GlyphAtlasSnapshotObserver.Value = value;
    }

    internal static Func<ReadOnlyMemory<byte>, int>? GlyphBitmapHashForTesting
    {
        get => GlyphBitmapHashObserver.Value;
        set => GlyphBitmapHashObserver.Value = value;
    }

    internal static Action<SKBitmap>? GlyphAtlasBitmapDisposedForTesting
    {
        get => GlyphAtlasBitmapDisposedObserver.Value;
        set => GlyphAtlasBitmapDisposedObserver.Value = value;
    }

    internal static Action<SKImage>? GlyphAtlasImageDisposedForTesting
    {
        get => GlyphAtlasImageDisposedObserver.Value;
        set => GlyphAtlasImageDisposedObserver.Value = value;
    }

    internal static Action<SKPaint>? LabelPaintDisposedForTesting
    {
        get => LabelPaintDisposedObserver.Value;
        set => LabelPaintDisposedObserver.Value = value;
    }

    internal static Action<SKColorFilter>? LabelFilterDisposedForTesting
    {
        get => LabelFilterDisposedObserver.Value;
        set => LabelFilterDisposedObserver.Value = value;
    }

    internal static Func<SkiaLabelResourceKind, Exception?>? LabelResourceFaultForTesting
    {
        get => LabelResourceFaultObserver.Value;
        set => LabelResourceFaultObserver.Value = value;
    }

    internal static Action<SkiaSpriteCopySnapshot>? SpriteCopyForTesting
    {
        get => SpriteCopyObserver.Value;
        set => SpriteCopyObserver.Value = value;
    }

    internal static Action<SKImage>? SpriteImageDisposedForTesting
    {
        get => SpriteImageDisposedObserver.Value;
        set => SpriteImageDisposedObserver.Value = value;
    }

    internal static Action<SKBitmap>? SpriteBitmapDisposedForTesting
    {
        get => SpriteBitmapDisposedObserver.Value;
        set => SpriteBitmapDisposedObserver.Value = value;
    }

    internal static Action<SkiaLabelDrawResourceDiagnosticsSnapshot>? LabelDrawResourceDiagnosticsForTesting
    {
        get => LabelDrawResourceDiagnosticsObserver.Value;
        set => LabelDrawResourceDiagnosticsObserver.Value = value;
    }

    internal static Action<Exception>? LabelCleanupFailureForTesting
    {
        get => LabelCleanupFailureObserver.Value;
        set => LabelCleanupFailureObserver.Value = value;
    }

    public void DrawLabels(
        SkiaRenderFrame frame,
        ResolvedLabelFramePlan<SkiaPreparedTile> plan)
        => DrawLabelsCore(frame, plan, diagnostics: null, presentationLease: null, shareLookupsWithinCall: true);

    // Explicit reference/experiment modes; production uses call-local sharing.
    internal void DrawLabelsWithLookupSharingForTesting(SkiaRenderFrame frame,
        ResolvedLabelFramePlan<SkiaPreparedTile> plan, bool shareLookupsWithinCall)
        => DrawLabelsCore(frame, plan, null, null, shareLookupsWithinCall);

    /// <summary>
    /// Hosting-only diagnostic seam.  The public ILabelRenderer contract stays
    /// unchanged; The hosting frame supplies the captured frame identity so D9 is
    /// emitted at the native draw sites rather than around the whole render.
    /// </summary>
    internal void DrawLabels(
        SkiaRenderFrame frame,
        ResolvedLabelFramePlan<SkiaPreparedTile> plan,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease)
        => DrawLabelsCore(frame, plan, diagnostics, presentationLease, shareLookupsWithinCall: true);

    private void DrawLabelsCore(
        SkiaRenderFrame frame,
        ResolvedLabelFramePlan<SkiaPreparedTile> plan,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        bool shareLookupsWithinCall)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(plan);
        frame.VerifyCallerThreadAndNotDisposed();
        if (frame.IsFaulted)
        {
            throw new InvalidOperationException("The frame is faulted and cannot draw labels.");
        }

        var resourceDiagnostics = new SkiaLabelDrawResourceDiagnosticsAccumulator();
        try
        {
            if (plan.Placements.Count == 0)
            {
                return;
            }

            if (frame.IsNoOp)
            {
                if (diagnostics is not null && presentationLease is not null)
                {
                    foreach (var placement in plan.Placements)
                    {
                        RecordSkiaForLabels(
                            diagnostics,
                            presentationLease,
                            placement.DiagnosticLabels,
                            LabelRole.Text,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.EmptyPayload,
                            detail: "Skia render frame is no-op");
                        RecordSkiaForLabels(
                            diagnostics,
                            presentationLease,
                            placement.DiagnosticLabels,
                            LabelRole.Icon,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.EmptyPayload,
                            detail: "Skia render frame is no-op");
                    }
                }

                return;
            }

            var profile = SdfProfileForTesting ?? SkiaSdfTextProfile.Default;
            var diagnosticLabelsEnabled = diagnostics is not null && presentationLease is not null;
            List<SkiaValidatedPlacement> validated;
            try
            {
                validated = shareLookupsWithinCall
                    ? ValidatePlacementsCore(plan, frame, profile, diagnosticLabelsEnabled, true)
                    : ValidatePlacements(plan, frame, profile, diagnosticLabelsEnabled);
            }
            catch
            {
                if (diagnosticLabelsEnabled)
                {
                    foreach (var placement in plan.Placements)
                    {
                        RecordSkiaForLabels(
                            diagnostics,
                            presentationLease,
                            placement.DiagnosticLabels,
                            LabelRole.Text,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.DrawException,
                            detail: "placement validation failed");
                        RecordSkiaForLabels(
                            diagnostics,
                            presentationLease,
                            placement.DiagnosticLabels,
                            LabelRole.Icon,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.DrawException,
                            detail: "placement validation failed");
                    }
                }

                throw;
            }
            if (validated.Count == 0)
            {
                return;
            }

            if (validated.All(static item => item.Glyphs.Count == 0 && item.Icons.Count == 0))
            {
                foreach (var item in validated)
                {
                    RecordSkiaForLabels(
                        diagnostics,
                        presentationLease,
                        item.DiagnosticLabels,
                        LabelRole.Text,
                        LabelDiagnosticOutcome.Terminal,
                        LabelDiagnosticReason.EmptyPayload,
                        detail: "placement has no glyph or icon payload");
                    RecordSkiaForLabels(
                        diagnostics,
                        presentationLease,
                        item.DiagnosticLabels,
                        LabelRole.Icon,
                        LabelDiagnosticOutcome.Terminal,
                        LabelDiagnosticReason.EmptyPayload,
                        detail: "placement has no glyph or icon payload");
                }

                return;
            }

            var resources = new SkiaLabelDrawResourceScope(resourceDiagnostics);
            SkiaGlyphAtlasLease? atlas = null;
            SkiaSpriteImageLease? spriteLease = null;
            ExceptionDispatchInfo? primary = null;
            ExceptionDispatchInfo? cleanupFailure = null;
            ExceptionDispatchInfo? fatalCleanup = null;
            try
            {
                var glyphs = validated.SelectMany(static item => item.Glyphs)
                    .Where(static glyph => glyph.Command.LocalFace is null).ToArray();
                if (glyphs.Length > 0)
                {
                    atlas = SkiaGlyphAtlasLease.Build(glyphs);
                }

                var icons = validated.SelectMany(static item => item.Icons)
                    .Select(static item => item.Command)
                    .ToArray();
                if (icons.Length > 0)
                {
                    spriteLease = SkiaSpriteImageLease.Build(icons);
                }

                foreach (var placement in validated)
                {
                    DrawPlacement(frame, placement, atlas, spriteLease, resources, diagnostics, presentationLease);
                }
            }
            catch (Exception exception)
            {
                primary = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                try
                {
                    resources.Dispose();
                }
                catch (Exception exception)
                {
                    CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, exception);
                }

                if (atlas is not null)
                {
                    try
                    {
                        atlas.Dispose();
                    }
                    catch (Exception exception)
                    {
                        CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, exception);
                    }
                }

                if (spriteLease is not null)
                {
                    try
                    {
                        spriteLease.Dispose();
                    }
                    catch (Exception exception)
                    {
                        CaptureLabelFailure(ref cleanupFailure, ref fatalCleanup, exception);
                    }
                }
            }

            if (fatalCleanup is not null)
            {
                fatalCleanup.Throw();
            }

            if (primary is not null)
            {
                if (cleanupFailure is not null)
                {
                    ReportLabelCleanupFailureNoThrow(cleanupFailure.SourceException);
                }

                primary.Throw();
            }

            cleanupFailure?.Throw();
        }
        finally
        {
            PublishLabelDrawResourceDiagnosticsNoThrow(resourceDiagnostics.Snapshot());
        }
    }

    internal static double Coverage(double alpha, double center, double gamma)
    {
        if (!double.IsFinite(alpha) || !double.IsFinite(center) || !double.IsFinite(gamma)
            || gamma <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(gamma));
        }

        var t = Math.Clamp((alpha - (center - gamma)) / (2.0 * gamma), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    internal static byte FinalAlpha(double coverage, double combinedAlpha)
    {
        if (!double.IsFinite(coverage) || !double.IsFinite(combinedAlpha))
        {
            throw new ArgumentOutOfRangeException(nameof(combinedAlpha));
        }

        var value = Math.Clamp(coverage, 0.0, 1.0) * Math.Clamp(combinedAlpha, 0.0, 1.0) * 255.0;
        value = Math.Clamp(value, 0.0, 255.0);
        return checked((byte)Math.Round(value, MidpointRounding.ToEven));
    }

    internal static SkiaSdfLookupSnapshot BuildLookup(
        double textSizeLogical,
        double deviceScale,
        StyleColor fillColor,
        StyleColor haloColor,
        double opacity,
        double haloWidth,
        double haloBlur,
        SkiaSdfTextProfile profile)
    {
        RequirePositiveFinite(textSizeLogical, nameof(textSizeLogical));
        RequirePositiveFinite(deviceScale, nameof(deviceScale));
        RequireUnit(opacity, nameof(opacity));
        RequireNonNegativeFinite(haloWidth, nameof(haloWidth));
        RequireNonNegativeFinite(haloBlur, nameof(haloBlur));
        var fontScale = textSizeLogical / profile.BaseGlyphSize;
        var physicalScale = fontScale * deviceScale;
        RequirePositiveFinite(physicalScale, nameof(deviceScale));
        var fillGamma = profile.EdgeGamma / physicalScale;
        var haloCenter = profile.EdgeCutoff - haloWidth / (profile.DistanceRadius * fontScale);
        var haloGamma = fillGamma + haloBlur * 1.19 / (profile.DistanceRadius * fontScale);
        RequireFinite(haloCenter, nameof(haloWidth));
        RequirePositiveFinite(haloGamma, nameof(haloBlur));
        var fillAlpha = Math.Clamp(fillColor.A / 255.0 * opacity, 0.0, 1.0);
        var haloAlpha = Math.Clamp(haloColor.A / 255.0 * opacity, 0.0, 1.0);
        var fillLookup = BuildLookupTable(profile.EdgeCutoff, fillGamma, fillAlpha);
        var haloEnabled = (haloWidth > 0.0 || haloBlur > 0.0) && haloAlpha > 0.0;
        var haloLookup = haloEnabled
            ? BuildLookupTable(haloCenter, haloGamma, haloAlpha)
            : null;
        var snapshot = new SkiaSdfLookupSnapshot(
            fontScale,
            physicalScale,
            profile.EdgeCutoff,
            fillGamma,
            haloEnabled ? haloCenter : null,
            haloEnabled ? haloGamma : null,
            fillAlpha,
            haloAlpha,
            Array.AsReadOnly(fillLookup),
            haloLookup is null ? null : Array.AsReadOnly(haloLookup));
        InvokeLabelObserver(SdfLookupForTesting, snapshot);
        return snapshot;
    }

    internal static SKRect ComputeGlyphDestination(
        LabelGlyphDrawCommand glyph,
        double fontScale,
        int paddingX,
        int paddingY)
    {
        var x = glyph.BaselineX + (glyph.Left - paddingX) * fontScale;
        var y = glyph.BaselineY - (glyph.Top + paddingY) * fontScale;
        var width = (glyph.LocalFace is null ? glyph.BitmapWidth : (double)glyph.Width) * fontScale;
        var height = (glyph.LocalFace is null ? glyph.BitmapHeight : (double)glyph.Height) * fontScale;
        RequireFiniteFloat(x, nameof(glyph.BaselineX));
        RequireFiniteFloat(y, nameof(glyph.BaselineY));
        RequireFiniteFloat(width, nameof(glyph.BitmapWidth));
        RequireFiniteFloat(height, nameof(glyph.BitmapHeight));
        return new SKRect(
            ToFiniteFloat(x, nameof(glyph.BaselineX)),
            ToFiniteFloat(y, nameof(glyph.BaselineY)),
            ToFiniteFloat(x + width, nameof(glyph.BitmapWidth)),
            ToFiniteFloat(y + height, nameof(glyph.BitmapHeight)));
    }

    internal static bool IsProcessFatalForLabels(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    internal static void InvokeLabelObserver<T>(Action<T>? callback, T value)
    {
        if (callback is null) return;
        try { callback(value); }
        catch { }
    }

    internal static void ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind kind)
    {
        var exception = LabelResourceFaultForTesting?.Invoke(kind);
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }

    internal static void CaptureLabelFailure(
        ref ExceptionDispatchInfo? firstNonFatal,
        ref ExceptionDispatchInfo? firstFatal,
        Exception exception)
    {
        if (IsProcessFatalForLabels(exception))
        {
            firstFatal ??= ExceptionDispatchInfo.Capture(exception);
        }
        else
        {
            firstNonFatal ??= ExceptionDispatchInfo.Capture(exception);
        }
    }

    internal static void ThrowCapturedLabelFailures(
        ExceptionDispatchInfo? firstNonFatal,
        ExceptionDispatchInfo? firstFatal)
    {
        firstFatal?.Throw();
        firstNonFatal?.Throw();
    }

    private readonly record struct LookupKey(double TextSize, double DeviceScale, StyleColor Fill,
        StyleColor Halo, double Opacity, double HaloWidth, double HaloBlur, SkiaSdfTextProfile Profile);

    private static List<SkiaValidatedPlacement> ValidatePlacements(
        ResolvedLabelFramePlan<SkiaPreparedTile> plan,
        SkiaRenderFrame frame,
        SkiaSdfTextProfile profile,
        bool diagnosticLabelsEnabled)
        => ValidatePlacementsCore(plan, frame, profile, diagnosticLabelsEnabled, false);

    private static List<SkiaValidatedPlacement> ValidatePlacementsCore(
        ResolvedLabelFramePlan<SkiaPreparedTile> plan,
        SkiaRenderFrame frame,
        SkiaSdfTextProfile profile,
        bool diagnosticLabelsEnabled,
        bool shareLookupsWithinCall)
    {
        var deviceScale = frame.Viewport.Metrics.DeviceScale;
        var validated = new List<SkiaValidatedPlacement>(plan.Placements.Count);
        var lookups = shareLookupsWithinCall ? new Dictionary<LookupKey, SkiaSdfLookupSnapshot>() : null;
        foreach (var placement in plan.Placements)
        {
            if (!double.IsFinite(placement.ScreenPosition.X)
                || !double.IsFinite(placement.ScreenPosition.Y))
            {
                throw new InvalidOperationException("Label screen position must be finite.");
            }

            RequirePositiveFinite(placement.TextSizeLogical, nameof(placement.TextSizeLogical));
            RequireFinite(placement.RotationDegreesScreen, nameof(placement.RotationDegreesScreen));
            RequireUnit(placement.Opacity, nameof(placement.Opacity));
            RequireNonNegativeFinite(placement.HaloWidth, nameof(placement.HaloWidth));
            RequireNonNegativeFinite(placement.HaloBlur, nameof(placement.HaloBlur));
            RequireFiniteFloat(placement.ScreenPosition.X, nameof(placement.ScreenPosition));
            RequireFiniteFloat(placement.ScreenPosition.Y, nameof(placement.ScreenPosition));
            RequireFiniteFloat(placement.RotationDegreesScreen, nameof(placement.RotationDegreesScreen));

            var key = new LookupKey(placement.TextSizeLogical, deviceScale, placement.Color,
                placement.HaloColor, placement.Opacity, placement.HaloWidth, placement.HaloBlur, profile);
            SkiaSdfLookupSnapshot lookup;
            if (lookups is null || !lookups.TryGetValue(key, out lookup!))
            {
                lookup = BuildLookup(
                placement.TextSizeLogical,
                deviceScale,
                placement.Color,
                placement.HaloColor,
                placement.Opacity,
                placement.HaloWidth,
                placement.HaloBlur,
                profile);
                lookups?.Add(key, lookup);
            }
            var glyphs = new List<SkiaLabelGlyphWork>(placement.Glyphs.Count);
            for (var glyphIndex = 0; glyphIndex < placement.Glyphs.Count; glyphIndex++)
            {
                var glyph = placement.Glyphs[glyphIndex];
                ArgumentNullException.ThrowIfNull(glyph);
                if (glyph.LocalFace is SkiaLocalFace)
                {
                    var angle = placement.GlyphRotations.Count == 0 ? 0 : placement.GlyphRotations[glyphIndex];
                    RequireFinite(angle, nameof(placement.GlyphRotations));
                    glyphs.Add(new SkiaLabelGlyphWork(glyph, EmptyIdentity,
                        ComputeGlyphDestination(glyph, lookup.FontScale, 0, 0), angle));
                    continue;
                }
                if (glyph.Bitmap.Length == 0)
                {
                    continue;
                }

                if (glyph.BitmapWidth <= 0 || glyph.BitmapHeight <= 0)
                {
                    throw new InvalidOperationException("A bitmap glyph must have positive dimensions.");
                }

                int expectedLength;
                int inkWidth;
                int inkHeight;
                try
                {
                    expectedLength = checked(glyph.BitmapWidth * glyph.BitmapHeight);
                    inkWidth = checked((int)glyph.Width);
                    inkHeight = checked((int)glyph.Height);
                }
                catch (OverflowException exception)
                {
                    throw new InvalidOperationException("Glyph bitmap dimensions are not representable.", exception);
                }

                if (glyph.Bitmap.Length != expectedLength)
                {
                    throw new InvalidOperationException("Glyph bitmap length does not match its dimensions.");
                }

                var paddingWidth = glyph.BitmapWidth - inkWidth;
                var paddingHeight = glyph.BitmapHeight - inkHeight;
                if (paddingWidth < 0 || paddingHeight < 0
                    || (paddingWidth & 1) != 0 || (paddingHeight & 1) != 0)
                {
                    throw new InvalidOperationException("Glyph bitmap padding must be non-negative even values.");
                }

                var paddingX = paddingWidth / 2;
                var paddingY = paddingHeight / 2;
                var identity = new SkiaBitmapIdentity(glyph.BitmapWidth, glyph.BitmapHeight, glyph.Bitmap);
                var destination = ComputeGlyphDestination(glyph, lookup.FontScale, paddingX, paddingY);
                var glyphRotation = placement.GlyphRotations.Count == 0
                    ? 0.0
                    : placement.GlyphRotations[glyphIndex];
                RequireFinite(glyphRotation, nameof(placement.GlyphRotations));
                glyphs.Add(new SkiaLabelGlyphWork(glyph, identity, destination, glyphRotation));
            }

            var icons = new List<SkiaLabelIconWork>();
            if (placement.Icon is { } icon)
            {
                RequirePositiveFinite(icon.WidthLogical, nameof(icon.WidthLogical));
                RequirePositiveFinite(icon.HeightLogical, nameof(icon.HeightLogical));
                RequireUnit(icon.Opacity, nameof(icon.Opacity));
                RequireFinite(icon.RotationDegreesScreen, nameof(icon.RotationDegreesScreen));
                var left = ToFiniteFloat(icon.DrawLeft, nameof(icon.DrawLeft));
                var top = ToFiniteFloat(icon.DrawTop, nameof(icon.DrawTop));
                var right = ToFiniteFloat(icon.DrawLeft + icon.WidthLogical, nameof(icon.WidthLogical));
                var bottom = ToFiniteFloat(icon.DrawTop + icon.HeightLogical, nameof(icon.HeightLogical));
                icons.Add(new SkiaLabelIconWork(icon, new SKRect(left, top, right, bottom)));
            }

            validated.Add(new SkiaValidatedPlacement(
                placement,
                glyphs.AsReadOnly(),
                icons.AsReadOnly(),
                lookup,
                diagnosticLabelsEnabled
                    ? placement.DiagnosticLabels
                    : Array.Empty<LabelTraceId>()));
        }

        return validated;
    }

    private static void DrawPlacement(
        SkiaRenderFrame frame,
        SkiaValidatedPlacement placement,
        SkiaGlyphAtlasLease? atlas,
        SkiaSpriteImageLease? spriteLease,
        SkiaLabelDrawResourceScope resources,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease)
        => DrawPlacementCore(frame, placement, atlas, spriteLease, resources,
            diagnostics, presentationLease, acquirePaintPerPass: true);

    // Private reference mode retains the former acquisition position; no global switch.
    private static void DrawPlacementCore(
        SkiaRenderFrame frame,
        SkiaValidatedPlacement placement,
        SkiaGlyphAtlasLease? atlas,
        SkiaSpriteImageLease? spriteLease,
        SkiaLabelDrawResourceScope resources,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        bool acquirePaintPerPass)
    {
        var canvas = frame.Surface.Adapter;
        var checkpoint = canvas.Save();
        ExceptionDispatchInfo? drawFailure = null;
        try
        {
            canvas.Translate(
                ToFiniteFloat(placement.Placement.ScreenPosition.X, nameof(placement.Placement.ScreenPosition)),
                ToFiniteFloat(placement.Placement.ScreenPosition.Y, nameof(placement.Placement.ScreenPosition)));
            DrawIconPass(frame, placement, spriteLease, resources, diagnostics, presentationLease);
            if (!placement.Placement.IsCurved)
            {
                canvas.RotateDegrees(
                    ToFiniteFloat(placement.Placement.RotationDegreesScreen, nameof(placement.Placement.RotationDegreesScreen)));
            }
            DrawGlyphPass(frame, placement, atlas, resources, halo: true, diagnostics, presentationLease, acquirePaintPerPass);
            DrawGlyphPass(frame, placement, atlas, resources, halo: false, diagnostics, presentationLease, acquirePaintPerPass);
        }
        catch (Exception exception)
        {
            drawFailure = ExceptionDispatchInfo.Capture(exception);
            RecordSkiaForLabels(
                diagnostics,
                presentationLease,
                placement.DiagnosticLabels,
                LabelRole.Text,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.DrawException,
                detail: "label placement draw failed");
            RecordSkiaForLabels(
                diagnostics,
                presentationLease,
                placement.DiagnosticLabels,
                LabelRole.Icon,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.DrawException,
                detail: "label placement draw failed");
        }

        ExceptionDispatchInfo? restoreFailure = null;
        try
        {
            canvas.RestoreToCount(checkpoint);
        }
        catch (Exception exception)
        {
            restoreFailure = ExceptionDispatchInfo.Capture(exception);
            frame.Surface.MarkFaulted(exception);
            frame.MarkFaulted();
        }

        if (drawFailure is not null)
        {
            drawFailure.Throw();
        }

        restoreFailure?.Throw();
    }

    private static void DrawGlyphPass(
        SkiaRenderFrame frame,
        SkiaValidatedPlacement placement,
        SkiaGlyphAtlasLease? atlas,
        SkiaLabelDrawResourceScope resources,
        bool halo,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        bool acquirePaintPerPass)
    {
        if (atlas is null && placement.Glyphs.Any(static glyph => glyph.Command.LocalFace is null))
        {
            throw new InvalidOperationException("The glyph atlas is missing for a glyph placement.");
        }

        if (placement.Glyphs.Count == 0)
        {
            RecordSkiaForLabels(
                diagnostics,
                presentationLease,
                placement.DiagnosticLabels,
                LabelRole.Text,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.EmptyPayload,
                detail: "text has no glyph payload");
        }

        var lookup = halo ? placement.Lookup.HaloLookup : placement.Lookup.FillLookup;
        if (lookup is null || (halo && placement.Lookup.HaloCombinedAlpha <= 0.0)
            || (!halo && placement.Lookup.FillCombinedAlpha <= 0.0))
        {
            RecordSkiaForLabels(
                diagnostics,
                presentationLease,
                placement.DiagnosticLabels,
                LabelRole.Text,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.EmptyPayload,
                detail: halo ? "halo alpha work is empty" : "fill alpha work is empty");
            return;
        }

        var color = halo ? placement.Placement.HaloColor : placement.Placement.Color;
        // BuildLookup owns read-only snapshots fixed for this validated product pass.
        // This does not strengthen the mutable-input contract of direct scope calls.
        SKPaint? passPaint = null;
        foreach (var glyph in placement.Glyphs)
        {
            if (glyph.Command.LocalFace is SkiaLocalFace face)
            {
                DrawLocal(frame.Surface.Canvas, glyph, placement, face, halo);
                resources.GlyphDrawSubmit();
                continue;
            }
            if (!atlas!.TryGetEntry(glyph.Identity, out var entry))
            {
                throw new InvalidOperationException("The glyph bitmap was not present in the frame-local atlas.");
            }

            ExceptionDispatchInfo? bodyFailure = null;
            try
            {
                var paint = acquirePaintPerPass
                    ? passPaint ??= resources.GetGlyphPaint(color, lookup)
                    : resources.GetGlyphPaint(color, lookup);
                var canvas = frame.Surface.Adapter;
                if (glyph.RotationDegreesScreen == 0.0)
                {
                    canvas.DrawImage(
                        atlas.GetImage(entry.PageIndex),
                        entry.Source,
                        glyph.Destination,
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                        paint);
                }
                else
                {
                    var glyphCheckpoint = canvas.Save();
                    ExceptionDispatchInfo? glyphDrawFailure = null;
                    ExceptionDispatchInfo? glyphRestoreFailure = null;
                    try
                    {
                        canvas.Translate(
                            ToFiniteFloat(glyph.Command.BaselineX, nameof(glyph.Command.BaselineX)),
                            ToFiniteFloat(glyph.Command.BaselineY, nameof(glyph.Command.BaselineY)));
                        canvas.RotateDegrees(ToFiniteFloat(
                            glyph.RotationDegreesScreen,
                            nameof(glyph.RotationDegreesScreen)));
                        canvas.Translate(
                            ToFiniteFloat(-glyph.Command.BaselineX, nameof(glyph.Command.BaselineX)),
                            ToFiniteFloat(-glyph.Command.BaselineY, nameof(glyph.Command.BaselineY)));
                        canvas.DrawImage(
                            atlas.GetImage(entry.PageIndex),
                            entry.Source,
                            glyph.Destination,
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                            paint);
                    }
                    catch (Exception exception)
                    {
                        glyphDrawFailure = ExceptionDispatchInfo.Capture(exception);
                    }

                    try
                    {
                        canvas.RestoreToCount(glyphCheckpoint);
                    }
                    catch (Exception exception)
                    {
                        glyphRestoreFailure = ExceptionDispatchInfo.Capture(exception);
                    }

                    glyphDrawFailure?.Throw();
                    glyphRestoreFailure?.Throw();
                }
                resources.GlyphDrawSubmit();
                RecordSkiaForLabels(
                    diagnostics,
                    presentationLease,
                    placement.DiagnosticLabels,
                    LabelRole.Text,
                    LabelDiagnosticOutcome.Reached,
                    IntersectsLogicalClip(glyph.Destination, placement.Placement.ScreenPosition, frame.Viewport)
                        ? LabelDiagnosticReason.Drawn
                        : LabelDiagnosticReason.ClipOutside,
                    drawMetrics: CreateDrawMetrics(
                        glyph.Destination,
                        placement.Placement.ScreenPosition,
                        halo ? placement.Lookup.HaloCombinedAlpha : placement.Lookup.FillCombinedAlpha),
                    detail: "glyph draw call");
            }
            catch (Exception exception)
            {
                bodyFailure = ExceptionDispatchInfo.Capture(exception);
                RecordSkiaForLabels(
                    diagnostics,
                    presentationLease,
                    placement.DiagnosticLabels,
                    LabelRole.Text,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.DrawException,
                    detail: "glyph draw call failed");
            }
            if (bodyFailure is not null)
            {
                bodyFailure.Throw();
            }
        }
    }

    private static void DrawIconPass(
        SkiaRenderFrame frame,
        SkiaValidatedPlacement placement,
        SkiaSpriteImageLease? spriteLease,
        SkiaLabelDrawResourceScope resources,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease)
    {
        if (placement.Icons.Count == 0)
        {
            RecordSkiaForLabels(
                diagnostics,
                presentationLease,
                placement.DiagnosticLabels,
                LabelRole.Icon,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.EmptyPayload,
                detail: "icon has no payload");
            return;
        }
        if (spriteLease is null)
        {
            throw new InvalidOperationException("The sprite image lease is missing for an icon placement.");
        }

        var canvas = frame.Surface.Adapter;
        foreach (var icon in placement.Icons)
        {
            if (!spriteLease.TryGetEntry(icon.Command.Slice, out var entry))
            {
                throw new InvalidOperationException("The sprite slice was not present in the frame-local lease.");
            }

            var checkpoint = canvas.Save();
            ExceptionDispatchInfo? drawFailure = null;
            try
            {
                canvas.RotateDegrees(ToFiniteFloat(
                    icon.Command.RotationDegreesScreen,
                    nameof(icon.Command.RotationDegreesScreen)));
                var paint = resources.GetIconPaint(icon.Command.Opacity);
                ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.SpriteImageDraw);
                canvas.DrawImage(
                    entry.Image,
                    entry.Source,
                    icon.Destination,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                    paint);
                resources.IconDrawSubmit();
                RecordSkiaForLabels(
                    diagnostics,
                    presentationLease,
                    placement.DiagnosticLabels,
                    LabelRole.Icon,
                    LabelDiagnosticOutcome.Reached,
                    IntersectsLogicalClip(icon.Destination, placement.Placement.ScreenPosition, frame.Viewport)
                        ? LabelDiagnosticReason.Drawn
                        : LabelDiagnosticReason.ClipOutside,
                    drawMetrics: CreateDrawMetrics(
                        icon.Destination,
                        placement.Placement.ScreenPosition,
                        icon.Command.Opacity),
                    detail: "icon draw call");
            }
            catch (Exception exception)
            {
                drawFailure = ExceptionDispatchInfo.Capture(exception);
                RecordSkiaForLabels(
                    diagnostics,
                    presentationLease,
                    placement.DiagnosticLabels,
                    LabelRole.Icon,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.DrawException,
                    detail: "icon draw call failed");
            }
            finally
            {
                try
                {
                    canvas.RestoreToCount(checkpoint);
                }
                catch (Exception restore)
                {
                    frame.Surface.MarkFaulted(restore);
                    frame.MarkFaulted();
                    if (drawFailure is null) drawFailure = ExceptionDispatchInfo.Capture(restore);
                }
            }

            drawFailure?.Throw();
        }
    }

    private static void RecordSkiaForLabels(
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        IReadOnlyList<LabelTraceId> labels,
        LabelRole role,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        string detail,
        LabelDrawMetrics? drawMetrics = null)
    {
        // This guard intentionally precedes the identity loop and event
        // construction.  The disabled path must not allocate diagnostic
        // identities, strings, or event objects.
        if (diagnostics is null || presentationLease is null)
        {
            return;
        }

        foreach (var label in labels)
        {
            if (label.Role != role)
            {
                continue;
            }

            diagnostics.RecordFrame(
                presentationLease,
                reason == LabelDiagnosticReason.ClipOutside
                    ? LabelDiagnosticOutcome.Terminal
                    : outcome,
                reason,
                label: label,
                drawMetrics: drawMetrics,
                detail: detail);
        }
    }

    private static LabelDrawMetrics CreateDrawMetrics(
        SKRect destination,
        ScreenPoint origin,
        double alphaWork) =>
        new(
            destination.Left + origin.X,
            destination.Top + origin.Y,
            destination.Right + origin.X,
            destination.Bottom + origin.Y,
            alphaWork);

    private static bool IntersectsLogicalClip(
        SKRect destination,
        ScreenPoint origin,
        ViewportSnapshot viewport)
    {
        var width = viewport.Metrics.LogicalSize.Width;
        var height = viewport.Metrics.LogicalSize.Height;
        var left = destination.Left + (float)origin.X;
        var top = destination.Top + (float)origin.Y;
        var right = destination.Right + (float)origin.X;
        var bottom = destination.Bottom + (float)origin.Y;
        return right > 0
            && bottom > 0
            && left < width
            && top < height;
    }

    private static readonly SkiaBitmapIdentity EmptyIdentity = new(0, 0, default);

    internal static Action<SkiaLocalFace, int, long>? LocalDrawForTesting { get; set; }

    internal static void DrawLocal(SKCanvas canvas, SkiaLabelGlyphWork work, SkiaValidatedPlacement placement,
        SkiaLocalFace face, bool halo)
    {
        var command = work.Command;
        var x = (float)command.BaselineX;
        var y = (float)command.BaselineY;
        var scale = (float)placement.Lookup.FontScale;
        var color = halo ? placement.Placement.HaloColor : placement.Placement.Color;
        var alpha = halo ? placement.Lookup.HaloCombinedAlpha : placement.Lookup.FillCombinedAlpha;
        using var font = new SKFont(face.Typeface, 24 * scale);
        using var blur = halo && placement.Placement.HaloBlur > 0
            ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)placement.Placement.HaloBlur) : null;
        using var paint = new SKPaint
        {
            Color = new SKColor(color.R, color.G, color.B, ToAlpha(alpha)),
            IsAntialias = true,
            Style = halo && placement.Placement.HaloWidth > 0 ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeWidth = (float)(2 * placement.Placement.HaloWidth),
            MaskFilter = blur
        };
        using var restore = new SKAutoCanvasRestore(canvas, true);
        if (work.RotationDegreesScreen != 0) canvas.RotateDegrees((float)work.RotationDegreesScreen, x, y);
        var observer = LocalDrawForTesting;
        var start = observer is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        canvas.DrawText(char.ConvertFromUtf32(command.CodePoint), x, y + face.Offset * scale,
            SKTextAlign.Left, font, paint);
        observer?.Invoke(face, command.CodePoint, System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }

    internal static byte ToAlpha(double opacity) =>
        checked((byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255.0, MidpointRounding.ToEven));

    private static byte[] BuildLookupTable(double center, double gamma, double combinedAlpha)
    {
        var lookup = new byte[256];
        for (var value = 0; value < lookup.Length; value++)
        {
            lookup[value] = FinalAlpha(Coverage(value / 255.0, center, gamma), combinedAlpha);
        }

        return lookup;
    }

    internal static void ReportLabelCleanupFailureNoThrow(Exception exception)
    {
        try
        {
            InvokeLabelObserver(LabelCleanupFailureForTesting, exception);
            Debug.WriteLine("SDF label atlas cleanup failed: " + exception);
        }
        catch
        {
            // Diagnostics cannot replace the draw primary.
        }
    }

    internal static void PublishLabelDrawResourceDiagnosticsNoThrow(
        SkiaLabelDrawResourceDiagnosticsSnapshot snapshot)
    {
        InvokeLabelObserver(LabelDrawResourceDiagnosticsForTesting, snapshot);
    }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value)) throw new InvalidOperationException($"{name} must be finite.");
    }

    private static void RequirePositiveFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new InvalidOperationException($"{name} must be finite and positive.");
        }
    }

    private static void RequireNonNegativeFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0.0)
        {
            throw new InvalidOperationException($"{name} must be finite and non-negative.");
        }
    }

    private static void RequireUnit(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
        {
            throw new InvalidOperationException($"{name} must be finite and within [0,1].");
        }
    }

}

internal sealed class LabelPaintLease : IDisposable
{
    private int _disposed;
    private readonly LabelColorFilterLease? _filter;

    internal LabelPaintLease(SKPaint paint, LabelColorFilterLease? filter = null)
    {
        Paint = paint;
        _filter = filter;
    }

    internal SKPaint Paint { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ExceptionDispatchInfo? firstFailure = null;
        ExceptionDispatchInfo? fatalFailure = null;
        try
        {
            SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.LabelPaintDisposedForTesting, Paint);
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.Paint);
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        try
        {
            Paint.Dispose();
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        if (_filter is not null)
        {
            try
            {
                _filter.Dispose();
            }
            catch (Exception exception)
            {
                SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
            }
        }

        SkiaTileRenderer.ThrowCapturedLabelFailures(firstFailure, fatalFailure);
    }
}

internal sealed class LabelColorFilterLease : IDisposable
{
    private int _disposed;

    internal LabelColorFilterLease(IReadOnlyList<byte> alphaLookup, StyleColor color)
    {
        using var table = SKColorFilter.CreateTable(alphaLookup.ToArray(), IdentityLookup(), IdentityLookup(), IdentityLookup())
            ?? throw new InvalidOperationException("Skia could not create an SDF color filter.");
        // The lookup already includes color alpha and opacity. Recolor afterwards
        // with opaque RGB, including pixels whose source SDF alpha was zero.
        using var tint = SKColorFilter.CreateBlendMode(new SKColor(color.R, color.G, color.B, 255), SKBlendMode.SrcIn)
            ?? throw new InvalidOperationException("Skia could not create an SDF tint filter.");
        Filter = SKColorFilter.CreateCompose(tint, table)
            ?? throw new InvalidOperationException("Skia could not compose the SDF color filter.");
    }

    internal SKColorFilter Filter { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ExceptionDispatchInfo? firstFailure = null;
        ExceptionDispatchInfo? fatalFailure = null;
        try
        {
            SkiaTileRenderer.InvokeLabelObserver(SkiaTileRenderer.LabelFilterDisposedForTesting, Filter);
            SkiaTileRenderer.ThrowLabelResourceFaultForTesting(SkiaLabelResourceKind.ColorFilter);
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        try
        {
            Filter.Dispose();
        }
        catch (Exception exception)
        {
            SkiaTileRenderer.CaptureLabelFailure(ref firstFailure, ref fatalFailure, exception);
        }

        SkiaTileRenderer.ThrowCapturedLabelFailures(firstFailure, fatalFailure);
    }

    private static byte[] IdentityLookup() => Enumerable.Range(0, 256).Select(static value => (byte)value).ToArray();
}
