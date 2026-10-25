using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

/// <summary>Stable identity for the ordered set of source bindings used by a raster build.</summary>
internal sealed class GeometryRasterSourceBindingIdentity
{
    private readonly HashSet<CompositeSourceIdentity> _bindings;

    internal GeometryRasterSourceBindingIdentity(IReadOnlyList<CompositeSourceIdentity> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        Bindings = Array.AsReadOnly(bindings.ToArray());
        _bindings = Bindings.ToHashSet();
    }

    internal IReadOnlyList<CompositeSourceIdentity> Bindings { get; }
    internal bool Contains(CompositeSourceIdentity binding) => _bindings.Contains(binding);
}

/// <summary>
/// A copied frame slice plus its explicit source-space origin identity. In E2a the
/// origin values contribute only to conservative cache identity; drawing continues
/// to use the captured viewport and placement and does not translate by these values.
/// </summary>
internal readonly record struct GeometryRasterBuildSlice(
    SourceLayerFrameItem<SkiaPreparedTile> Item,
    double OriginX = 0,
    double OriginY = 0);

/// <summary>
/// Immutable, generation-scoped input for one geometry-only raster. The source slice
/// collection is copied once; validation, cache-key construction, and drawing all use
/// this owned snapshot.
/// </summary>
internal sealed class GeometryRasterBuildSnapshot
{
    private readonly GeometryRasterBuildSlice[] _slices;

    internal GeometryRasterBuildSnapshot(
        long generation,
        long submissionRevision,
        object styleIdentity,
        GeometryRasterSourceBindingIdentity sourceBindingIdentity,
        ViewportSnapshot viewport,
        GeometryRasterDescriptor descriptor,
        IReadOnlyList<GeometryRasterBuildSlice> slices)
    {
        if (generation < 0) throw new ArgumentOutOfRangeException(nameof(generation));
        if (submissionRevision < 0) throw new ArgumentOutOfRangeException(nameof(submissionRevision));
        ArgumentNullException.ThrowIfNull(styleIdentity);
        ArgumentNullException.ThrowIfNull(sourceBindingIdentity);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(slices);
        Generation = generation;
        SubmissionRevision = submissionRevision;
        StyleIdentity = styleIdentity;
        SourceBindingIdentity = sourceBindingIdentity;
        Viewport = viewport;
        Descriptor = descriptor;
        _slices = slices.ToArray();
        Slices = Array.AsReadOnly(_slices);
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal object StyleIdentity { get; }
    internal GeometryRasterSourceBindingIdentity SourceBindingIdentity { get; }
    internal ViewportSnapshot Viewport { get; }
    internal GeometryRasterDescriptor Descriptor { get; }
    internal IReadOnlyList<GeometryRasterBuildSlice> Slices { get; }

    internal GeometryRasterKey CreateKey()
    {
        var cacheSlices = new GeometryRasterSlice[_slices.Length];
        for (var index = 0; index < _slices.Length; index++)
        {
            var slice = _slices[index];
            var item = slice.Item;
            cacheSlices[index] = new GeometryRasterSlice(
                item.Key,
                item.DocumentLayerIndex,
                item.Placement,
                slice.OriginX,
                slice.OriginY);
        }

        return new GeometryRasterKey(
            Generation,
            SubmissionRevision,
            StyleIdentity,
            SourceBindingIdentity,
            Viewport,
            Descriptor,
            cacheSlices);
    }

    internal void Validate()
    {
        var logical = Viewport.Metrics.LogicalSize;
        var padding = Viewport.Camera.PaddingLogical;
        if (padding.Horizontal > logical.Width || padding.Vertical > logical.Height)
            throw new ArgumentException("Viewport padding must not exceed the logical viewport size.", nameof(Viewport));

        var noOp = _slices.Length == 0 || logical.IsEmpty
            || padding.Horizontal == logical.Width || padding.Vertical == logical.Height;
        var hasSupportedProfile = Descriptor.ColorType == SKColorType.Rgba8888
            && Descriptor.AlphaType == SKAlphaType.Premul
            && string.Equals(Descriptor.ColorSpaceIdentity, GeometryRasterDescriptor.SupportedColorSpaceIdentity, StringComparison.Ordinal);
        if (!hasSupportedProfile || (!noOp && !Descriptor.IsReusable))
            throw new ArgumentException("Geometry raster output must use the supported sRGB RGBA profile.", nameof(Descriptor));

        var physical = Viewport.Metrics.PhysicalSize;
        var expectedWidth = CheckedCeiling(physical.Width, allowZero: noOp);
        var expectedHeight = CheckedCeiling(physical.Height, allowZero: noOp);
        if (Descriptor.PixelWidth != expectedWidth || Descriptor.PixelHeight != expectedHeight)
            throw new ArgumentException("Raster dimensions must match the captured viewport physical dimensions.", nameof(Descriptor));

        foreach (var slice in _slices)
        {
            var item = slice.Item;
            if (item.Lease is null) throw new ArgumentException("A geometry slice requires a prepared-tile lease.", nameof(Slices));
            if (item.DocumentLayerIndex < 0) throw new ArgumentOutOfRangeException(nameof(Slices), "Document layer indexes must be nonnegative.");
            if (!double.IsFinite(slice.OriginX) || !double.IsFinite(slice.OriginY))
                throw new ArgumentException("Slice origins must be finite.", nameof(Slices));
            if (!SourceBindingIdentity.Contains(item.Key.Source))
                throw new ArgumentException("The slice source is not part of the captured source binding identity.", nameof(Slices));
            if (!string.Equals(item.Key.Source.SourceId, item.Key.Prepared.SourceId, StringComparison.Ordinal)
                || item.Key.Prepared != item.Lease.Key
                || item.Placement.Tile != item.Key.Prepared.Tile)
                throw new ArgumentException("The slice key, source identity, placement, and lease must identify the same prepared tile.", nameof(Slices));
        }
    }

    internal bool IsNoOp
    {
        get
        {
            var logical = Viewport.Metrics.LogicalSize;
            var padding = Viewport.Camera.PaddingLogical;
            if (padding.Horizontal > logical.Width || padding.Vertical > logical.Height) return false;
            return _slices.Length == 0 || logical.IsEmpty
                || padding.Horizontal == logical.Width || padding.Vertical == logical.Height;
        }
    }

    private static int CheckedCeiling(double value, bool allowZero)
    {
        if (!double.IsFinite(value) || value < 0 || (!allowZero && value == 0) || value > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Viewport), "Physical raster size must be finite, nonnegative only for no-op viewports, and representable.");
        return checked((int)Math.Ceiling(value));
    }
}

/// <summary>Creates an independently owned geometry-only image from one immutable snapshot.</summary>
internal sealed class GeometryRasterBuilder
{
    private readonly SkiaTileRenderer _renderer;
    private readonly GeometryRasterCache _cache;
    private readonly Func<SkiaRenderSurface, ViewportSnapshot, SkiaRenderFrame> _beginFrame;
    private readonly Func<int, int, SKColorSpace, SkiaRenderSurface?> _surfaceFactory;
    private readonly Func<SkiaRenderSurface, SKImage?> _snapshotter;
    private readonly Action<SKImage>? _afterSnapshot;
    private readonly Action<SkiaRenderSurface> _surfaceDisposer;
    private readonly Action<SKImage> _imageDisposer;
    private readonly object _resultPermitGate = new();
    private readonly Dictionary<object, ResultBuildBinding> _resultPermits = new(ReferenceEqualityComparer.Instance);

    internal GeometryRasterBuilder(
        SkiaTileRenderer renderer,
        GeometryRasterCache cache,
        Func<int, int, SKColorSpace, SkiaRenderSurface?>? surfaceFactory = null,
        Func<SkiaRenderSurface, SKImage?>? snapshotter = null,
        Action<SKImage>? afterSnapshot = null,
        Action<SkiaRenderSurface>? surfaceDisposer = null,
        Action<SKImage>? imageDisposer = null,
        Func<SkiaRenderSurface, ViewportSnapshot, SkiaRenderFrame>? beginFrame = null)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _beginFrame = beginFrame ?? renderer.BeginFrame;
        _surfaceFactory = surfaceFactory ?? SkiaRenderSurface.TryCreateOwnedRaster;
        _snapshotter = snapshotter ?? (static surface => surface.OwnedSurface!.Snapshot());
        _afterSnapshot = afterSnapshot;
        _surfaceDisposer = surfaceDisposer ?? (static surface => surface.Dispose());
        _imageDisposer = imageDisposer ?? (static image => image.Dispose());
    }

    /// <summary>Returns null for a safe pre-draw miss, budget rejection, or raster-allocation rejection.</summary>
    internal GeometryRasterBuildResult? TryBuild(
        GeometryRasterBuildSnapshot snapshot,
        GeometryTimingCapture? geometryTiming = null, Func<bool>? isObsolete = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshot.Validate();
        FrameRenderObsolescence.Check(isObsolete);
        if (snapshot.IsNoOp) return null;

        var key = snapshot.CreateKey();
        if (!_cache.TryReserve(key, out var imageReservation) || imageReservation is null) return null;
        if (!_cache.TryReserve(key, out var surfaceReservation) || surfaceReservation is null)
        {
            imageReservation.Dispose();
            return null;
        }

        SkiaRenderSurface? surface = null;
        SkiaRenderFrame? frame = null;
        SKImage? image = null;
        ExceptionDispatchInfo? primaryFailure = null;
        var noOp = false;
        SKColorSpace? srgb = null;
        var allocationRejected = false;
        try
        {
            srgb = SKColorSpace.CreateSrgb();
            surface = _surfaceFactory(snapshot.Descriptor.PixelWidth, snapshot.Descriptor.PixelHeight, srgb);
        }
        catch (Exception)
        {
            allocationRejected = true;
        }
        finally { srgb?.Dispose(); }

        if (allocationRejected || surface is null)
        {
            surfaceReservation.Dispose();
            imageReservation.Dispose();
            return null;
        }

        try
        {
            FrameRenderObsolescence.Check(isObsolete);
            surface.Adapter.Clear(SKColors.Transparent);
            frame = _beginFrame(surface, snapshot.Viewport);
            if (frame.IsNoOp)
            {
                var completedFrame = frame;
                if (isObsolete is not null) frame = null;
                completedFrame.Dispose();
                frame = null;
                noOp = true;
            }
            else foreach (var slice in snapshot.Slices)
            {
                FrameRenderObsolescence.Check(isObsolete);
                using var pin = slice.Item.Lease.AcquireDrawPin();
                if (pin.Raw.Key != slice.Item.Key.Prepared || pin.Raw.Key != slice.Item.Lease.Key)
                    throw new InvalidOperationException("The pinned prepared tile no longer matches the captured raster slice key.");
                _renderer.DrawTileLayerSlice(
                    frame,
                    pin.Raw,
                    slice.Item.Placement,
                    slice.Item.DocumentLayerIndex,
                    geometryTiming);
            }

            if (!noOp)
            {
                FrameRenderObsolescence.Check(isObsolete);
                var completedFrame = frame;
                if (isObsolete is not null) frame = null;
                completedFrame!.Dispose();
                frame = null;
                image = _snapshotter(surface);
                if (image is null) throw new InvalidOperationException("Skia failed to snapshot the completed geometry raster.");
                _afterSnapshot?.Invoke(image);
                if (!snapshot.Descriptor.MatchesImage(image, snapshot.Descriptor.PixelWidth, snapshot.Descriptor.PixelHeight))
                    throw new InvalidOperationException("The geometry raster snapshot did not retain the requested sRGB RGBA profile.");
                FrameRenderObsolescence.Check(isObsolete);
            }
        }
        catch (Exception exception)
        {
            primaryFailure = ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            if (surface is not null)
            {
                var surfaceToRelease = surface;
                var frameToRelease = frame;
                var surfaceCleanupPending = true;
                Action cleanupSurface = () =>
                {
                    if (isObsolete is not null)
                    {
                        ExceptionDispatchInfo? cleanupFailure = null;
                        var frameToDispose = frameToRelease;
                        frameToRelease = null;
                        FrameRenderObsolescence.Cleanup(ref cleanupFailure, () => frameToDispose?.Dispose());
                        try
                        {
                            if (surfaceCleanupPending)
                            {
                                _surfaceDisposer(surfaceToRelease);
                                surfaceCleanupPending = false;
                                surfaceReservation.Dispose();
                            }
                        }
                        catch (Exception error)
                        {
                            FrameRenderObsolescence.Capture(ref cleanupFailure, error, true);
                        }
                        cleanupFailure?.Throw();
                        return;
                    }
                    if (frameToRelease is not null)
                    {
                        frameToRelease.Dispose();
                        frameToRelease = null;
                    }
                    _surfaceDisposer(surfaceToRelease);
                    surfaceReservation.Dispose();
                };
                try
                {
                    cleanupSurface();
                    surface = null;
                    frame = null;
                }
                catch (Exception cleanupException)
                {
                    FrameRenderObsolescence.Capture(ref primaryFailure, cleanupException, isObsolete is not null);
                    if (isObsolete is null || surfaceCleanupPending)
                        _cache.RetainPendingCleanup(cleanupSurface, surfaceReservation);
                    surface = null;
                    frame = null;
                }
            }
        }

        if (primaryFailure is not null)
        {
            if (image is not null)
            {
                Action cleanupImage = () =>
                {
                    _imageDisposer(image);
                    imageReservation.Dispose();
                };
                try { cleanupImage(); }
                catch (Exception error)
                {
                    FrameRenderObsolescence.Capture(ref primaryFailure, error, isObsolete is not null);
                    _cache.RetainPendingCleanup(cleanupImage, imageReservation);
                }
            }
            else imageReservation.Dispose();
            primaryFailure!.Throw();
        }

        if (noOp)
        {
            imageReservation.Dispose();
            return null;
        }

        if (image is null)
        {
            imageReservation.Dispose();
            throw new InvalidOperationException("Geometry raster generation ended without an image or a fault.");
        }

        return CreateBuildResult(key, imageReservation, image);
    }

    private GeometryRasterBuildResult CreateBuildResult(
        GeometryRasterKey key,
        GeometryRasterCache.GeometryRasterReservation reservation,
        SKImage image)
    {
        var permit = new object();
        lock (_resultPermitGate) _resultPermits.Add(permit, new ResultBuildBinding(_cache, key, reservation, image, _imageDisposer));
        try { return GeometryRasterBuildResult.CreateFromBuilder(this, permit); }
        finally { lock (_resultPermitGate) _resultPermits.Remove(permit); }
    }

    private ResultBuildBinding ConsumeResultPermit(object permit)
    {
        lock (_resultPermitGate)
        {
            if (!_resultPermits.Remove(permit, out var binding))
                throw new InvalidOperationException("Build result creation is restricted to an active builder result transfer.");
            if (!ReferenceEquals(binding.Cache, _cache)
                || !ReferenceEquals(binding.Reservation.Owner, _cache)
                || !binding.Key.Equals(binding.Reservation.Key)
                || !binding.Key.Descriptor.MatchesImage(binding.Image, binding.Reservation.Width, binding.Reservation.Height))
                throw new InvalidOperationException("The builder result binding does not match its cache reservation.");
            return binding;
        }
    }

    private sealed record ResultBuildBinding(
        GeometryRasterCache Cache,
        GeometryRasterKey Key,
        GeometryRasterCache.GeometryRasterReservation Reservation,
        SKImage Image,
        Action<SKImage> ImageDisposer);
    /// <summary>One-shot owner that can only be created by its builder instance.</summary>
    internal sealed class GeometryRasterBuildResult : IDisposable
    {
    private readonly object _gate = new();
    private readonly GeometryRasterCache _cache;
    private SKImage? _image;
    private GeometryRasterCache.GeometryRasterReservation? _reservation;
    private readonly Action<SKImage> _imageDisposer;
    private bool _cleanupRetained;
    private int _state;

    private GeometryRasterBuildResult(
        GeometryRasterCache cache,
        GeometryRasterKey key,
        GeometryRasterCache.GeometryRasterReservation reservation,
        SKImage image,
        Action<SKImage> imageDisposer)
    {
        _cache = cache;
        Key = key;
        _reservation = reservation;
        _image = image;
        _imageDisposer = imageDisposer;
    }

    internal static GeometryRasterBuildResult CreateFromBuilder(GeometryRasterBuilder builder, object permit)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(permit);
        var binding = builder.ConsumeResultPermit(permit);
        return new GeometryRasterBuildResult(binding.Cache, binding.Key, binding.Reservation, binding.Image, binding.ImageDisposer);
    }

    internal GeometryRasterKey Key { get; }

    /// <summary>Provides pre-registration use while this result still owns the image.</summary>
    internal SKImage Image
    {
        get
        {
            lock (_gate)
                return _state == 0 && _image is not null
                    ? _image
                    : throw new ObjectDisposedException(nameof(GeometryRasterBuildResult));
        }
    }

    /// <summary>Moves this result's image to its original cache using only its captured key and reservation.</summary>
    internal bool TryTransferToCache()
    {
        SKImage image;
        GeometryRasterCache.GeometryRasterReservation reservation;
        lock (_gate)
        {
            if (_state != 0 || _image is null || _reservation is null)
                throw new InvalidOperationException("The generated image has already been consumed.");
            _state = 1;
            image = _image;
            reservation = _reservation;
        }

        try
        {
            var published = _cache.TryPublish(reservation, image);
            Consume();
            return published;
        }
        catch
        {
            if (reservation.IsConsumed)
            {
                Consume();
            }
            else
            {
                lock (_gate) _state = 0;
            }
            throw;
        }
    }

    /// <summary>Moves a still-owned image and its reservation into the cache's bounded cleanup retry path.</summary>
    internal void RetainFailedCleanupForRetry()
    {
        GeometryRasterCache.GeometryRasterReservation reservation;
        lock (_gate)
        {
            if (_state != 0 || _image is null || _reservation is null)
                throw new InvalidOperationException("Only an undisposed build result can be retained for cleanup retry.");
            if (_cleanupRetained) return;
            _cleanupRetained = true;
            reservation = _reservation;
        }

        try
        {
            _cache.RetainPendingCleanup(Dispose, reservation);
        }
        catch
        {
            lock (_gate) _cleanupRetained = false;
            throw;
        }
    }

    private void Consume()
    {
        lock (_gate)
        {
            _image = null;
            _reservation = null;
            _state = 2;
        }
    }

    public void Dispose()
    {
        SKImage? image;
        GeometryRasterCache.GeometryRasterReservation? reservation;
        lock (_gate)
        {
            if (_state != 0) return;
            _state = 1;
            image = _image;
            reservation = _reservation;
        }

        try
        {
            if (image is not null) _imageDisposer(image);
        }
        catch
        {
            lock (_gate) _state = 0;
            throw;
        }

        try { reservation?.Dispose(); }
        finally
        {
            lock (_gate)
            {
                _image = null;
                _reservation = null;
                _state = 2;
            }
        }
    }
}
}
