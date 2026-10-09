using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Mosaica.Hosting.Skia;

/// <summary>Describes physical-surface conditions that must match before an image can be reused.</summary>
internal readonly record struct GeometryRasterDescriptor(
    int PixelWidth,
    int PixelHeight,
    double OriginX,
    double OriginY,
    bool CanvasHasDeviceScale,
    SKColorType ColorType,
    SKAlphaType AlphaType,
    string? ColorSpaceIdentity)
{
    internal const string SupportedColorSpaceIdentity = "sRGB";

    internal bool IsReusable => PixelWidth > 0 && PixelHeight > 0
        && double.IsFinite(OriginX) && double.IsFinite(OriginY)
        && ColorType == SKColorType.Rgba8888
        && AlphaType == SKAlphaType.Premul
        && string.Equals(ColorSpaceIdentity, SupportedColorSpaceIdentity, StringComparison.Ordinal);

    internal bool MatchesImage(SKImage image, int expectedWidth, int expectedHeight)
    {
        if (!IsReusable) return false;
        var info = image.Info;
        return info.Width == expectedWidth && info.Height == expectedHeight
            && info.ColorType == ColorType && info.AlphaType == AlphaType
            && info.BytesPerPixel == 4 && info.ColorSpace?.IsSrgb == true;
    }
}

internal readonly record struct GeometryRasterSlice(
    CompositePreparedTileKey PreparedKey,
    int DocumentLayerIndex,
    TilePlacement Placement,
    double OriginX,
    double OriginY);

/// <summary>A structural snapshot of all geometry inputs. Caller collections are copied.</summary>
internal sealed class GeometryRasterKey : IEquatable<GeometryRasterKey>
{
    private readonly GeometryRasterSlice[] _slices;
    private readonly int _hashCode;

    internal GeometryRasterKey(
        long sessionGeneration,
        long submissionRevision,
        object styleIdentity,
        object sourceBindingIdentity,
        ViewportSnapshot viewport,
        GeometryRasterDescriptor descriptor,
        IReadOnlyList<GeometryRasterSlice> slices)
    {
        if (sessionGeneration < 0) throw new ArgumentOutOfRangeException(nameof(sessionGeneration));
        if (submissionRevision < 0) throw new ArgumentOutOfRangeException(nameof(submissionRevision));
        ArgumentNullException.ThrowIfNull(styleIdentity);
        ArgumentNullException.ThrowIfNull(sourceBindingIdentity);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(slices);
        SessionGeneration = sessionGeneration;
        SubmissionRevision = submissionRevision;
        StyleIdentity = styleIdentity;
        SourceBindingIdentity = sourceBindingIdentity;
        Camera = viewport.Camera;
        LogicalViewport = viewport.Metrics.LogicalSize;
        DeviceScale = viewport.Metrics.DeviceScale;
        Descriptor = descriptor;
        _slices = slices.ToArray();

        var hash = new HashCode();
        hash.Add(SessionGeneration); hash.Add(SubmissionRevision);
        hash.Add(RuntimeHelpers.GetHashCode(StyleIdentity));
        hash.Add(RuntimeHelpers.GetHashCode(SourceBindingIdentity));
        hash.Add(Camera); hash.Add(LogicalViewport); hash.Add(DeviceScale); hash.Add(Descriptor);
        foreach (var slice in _slices) hash.Add(slice);
        _hashCode = hash.ToHashCode();
    }

    internal long SessionGeneration { get; }
    internal long SubmissionRevision { get; }
    internal object StyleIdentity { get; }
    internal object SourceBindingIdentity { get; }
    internal CameraState Camera { get; }
    internal SizeD LogicalViewport { get; }
    internal double DeviceScale { get; }
    internal GeometryRasterDescriptor Descriptor { get; }
    internal int SliceCount => _slices.Length;
    internal GeometryRasterSlice GetSlice(int index) => _slices[index];

    internal bool CanReuseWith(GeometryRasterKey? other) =>
        other is not null && IsStructurallyReusable && other.IsStructurallyReusable && Equals(other);

    private bool IsStructurallyReusable => Descriptor.IsReusable && _slices.Length > 0
        && _slices.All(static slice => double.IsFinite(slice.OriginX) && double.IsFinite(slice.OriginY)
            && !string.IsNullOrWhiteSpace(slice.PreparedKey.Source.SourceId)
            && !string.IsNullOrWhiteSpace(slice.PreparedKey.Prepared.SourceId)
            && string.Equals(slice.PreparedKey.Source.SourceId, slice.PreparedKey.Prepared.SourceId, StringComparison.Ordinal)
            && slice.PreparedKey.Prepared.Tile == slice.Placement.Tile);

    public bool Equals(GeometryRasterKey? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || SessionGeneration != other.SessionGeneration
            || SubmissionRevision != other.SubmissionRevision
            || !ReferenceEquals(StyleIdentity, other.StyleIdentity)
            || !ReferenceEquals(SourceBindingIdentity, other.SourceBindingIdentity)
            || Camera != other.Camera || LogicalViewport != other.LogicalViewport || DeviceScale != other.DeviceScale
            || Descriptor != other.Descriptor || _slices.Length != other._slices.Length) return false;
        return _slices.AsSpan().SequenceEqual(other._slices);
    }

    public override bool Equals(object? obj) => obj is GeometryRasterKey other && Equals(other);
    public override int GetHashCode() => _hashCode;
}

/// <summary>
/// Session-local single-candidate image owner. Reserved and retired-but-borrowed bytes
/// remain charged until the native image is actually disposed.
/// </summary>
internal sealed class GeometryRasterCache : IDisposable
{
    internal const long DefaultMaximumBytes = 64L * 1024 * 1024;
    internal const int DefaultMaximumSide = 4096;
    private readonly object _gate = new();
    private readonly long _maximumBytes;
    private readonly int _maximumSide;
    private readonly Action<SKImage>? _disposedObserver;
    private readonly Action<SKImage>? _beforeUnpublishedImageDispose;
    private readonly Action<SKImage> _unpublishedImageDisposer;
    private readonly HashSet<Entry> _entries = [];
    private readonly HashSet<GeometryRasterReservation> _reservations = [];
    private readonly HashSet<SKImage> _imagesBeingReturned = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<GeometryRasterReservation> _reservationsBeingReturned = [];
    private readonly HashSet<PendingCleanupOwner> _pendingCleanups = [];
    private Entry? _candidate;
    private long _generation;
    private long _accountedBytes;
    private bool _disposed;

    internal GeometryRasterCache(long generation, long maximumBytes = DefaultMaximumBytes,
        int maximumSide = DefaultMaximumSide, Action<SKImage>? disposedObserver = null,
        Action<SKImage>? beforeUnpublishedImageDispose = null,
        Action<SKImage>? unpublishedImageDisposer = null)
    {
        if (generation < 0) throw new ArgumentOutOfRangeException(nameof(generation));
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (maximumSide <= 0 || maximumSide > DefaultMaximumSide) throw new ArgumentOutOfRangeException(nameof(maximumSide));
        _generation = generation; _maximumBytes = maximumBytes; _maximumSide = maximumSide;
        _disposedObserver = disposedObserver;
        _beforeUnpublishedImageDispose = beforeUnpublishedImageDispose;
        _unpublishedImageDisposer = unpublishedImageDisposer ?? (static image => image.Dispose());
    }

    internal (int CandidateCount, int RetiredBorrowedCount, int ReservationCount, long AccountedBytes) Snapshot
    {
        get
        {
            lock (_gate) return (_candidate is null ? 0 : 1,
                _entries.Count(static entry => !entry.CacheOwned && entry.LeaseCount > 0),
                _reservations.Count, _accountedBytes);
        }
    }

    internal int PendingCleanupCount
    {
        get { lock (_gate) return _pendingCleanups.Count; }
    }

    /// <summary>Retains a failed native cleanup together with the reservation that keeps it budgeted.</summary>
    internal void RetainPendingCleanup(Action cleanup, GeometryRasterReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(reservation);
        if (!ReferenceEquals(reservation.Owner, this)) throw new ArgumentException("The reservation belongs to another cache.", nameof(reservation));
        lock (_gate) _pendingCleanups.Add(new PendingCleanupOwner(cleanup, reservation));
    }

    /// <summary>Retries retained cleanup owners without holding the cache gate.</summary>
    internal void RetryPendingCleanups()
    {
        PendingCleanupOwner[] pending;
        lock (_gate) pending = _pendingCleanups.ToArray();
        foreach (var owner in pending)
        {
            if (!owner.TryBegin()) continue;
            var completed = false;
            try
            {
                owner.Cleanup();
                completed = true;
            }
            catch (Exception)
            {
                // Keep the owner and its charge until native disposal succeeds.
            }
            finally
            {
                owner.End(completed);
                if (completed) lock (_gate) _pendingCleanups.Remove(owner);
            }
        }
    }

    internal void AdvanceGeneration(long generation)
    {
        AdvanceGenerationDeferred(generation)?.Invoke();
    }

    /// <summary>
    /// Invalidates old admissions immediately, but defers native image cleanup so a
    /// caller can linearize the cache generation with its owning session state.
    /// </summary>
    internal Action? AdvanceGenerationDeferred(long generation)
    {
        List<Entry> release = [];
        lock (_gate)
        {
            ThrowIfDisposed();
            if (generation < _generation) throw new ArgumentOutOfRangeException(nameof(generation));
            if (generation == _generation) return null;
            _generation = generation;
            foreach (var reservation in _reservations) reservation.RevokeUnderLock();
            if (_candidate is { } old) { _candidate = null; DropCacheReferenceUnderLock(old, release); }
        }
        return release.Count == 0 ? null : () => DisposeEntries(release);
    }

    internal bool TryReserve(GeometryRasterKey key, out GeometryRasterReservation? reservation)
    {
        ArgumentNullException.ThrowIfNull(key);
        RetryPendingCleanups();
        reservation = null;
        var descriptor = key.Descriptor;
        if (!key.CanReuseWith(key)
            || descriptor.PixelWidth > _maximumSide || descriptor.PixelHeight > _maximumSide) return false;
        long bytes;
        try { bytes = checked(checked((long)descriptor.PixelWidth * descriptor.PixelHeight) * 4L); }
        catch (OverflowException) { return false; }
        lock (_gate)
        {
            if (_disposed || key.SessionGeneration != _generation || bytes > _maximumBytes - _accountedBytes) return false;
            var created = new GeometryRasterReservation(this, key.SessionGeneration, descriptor.PixelWidth, descriptor.PixelHeight, bytes) { Key = key };
            _accountedBytes = checked(_accountedBytes + bytes);
            _reservations.Add(created);
            reservation = created;
            return true;
        }
    }

    internal GeometryRasterLease? Borrow(GeometryRasterKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_disposed || key.SessionGeneration != _generation || _candidate is not { } entry
                || !entry.Key.CanReuseWith(key)) return null;
            entry.ReferenceCount = checked(entry.ReferenceCount + 1);
            entry.LeaseCount = checked(entry.LeaseCount + 1);
            return new GeometryRasterLease(this, entry);
        }
    }

    internal bool TryPublish(GeometryRasterReservation reservation, SKImage image)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(image);
        List<Entry> release = [];
        var accepted = false;
        var disposeRejectedImage = false;
        var keepReservationForImageReturn = false;
        var ownedReservation = ReferenceEquals(reservation.Owner, this);
        lock (_gate)
        {
            var imageIsOwned = _entries.Any(entry => ReferenceEquals(entry.Image, image));
            var imageIsBeingReturned = _imagesBeingReturned.Contains(image);
            var eligible = ownedReservation && _reservations.Contains(reservation)
                && !_disposed && reservation.Generation == _generation
                && !imageIsOwned && !imageIsBeingReturned
                && reservation.Key.Descriptor.MatchesImage(image, reservation.Width, reservation.Height);
            if (eligible && reservation.TryConsumeUnderLock())
            {
                _reservations.Remove(reservation);
                var entry = new Entry(reservation.Key, image, reservation.Bytes);
                _entries.Add(entry);
                entry.ReferenceCount = 1;
                entry.CacheOwned = true;
                var previous = _candidate;
                _candidate = entry;
                if (previous is not null) DropCacheReferenceUnderLock(previous, release);
                accepted = true;
            }
            else
            {
                var returnsNewImage = !imageIsOwned && !imageIsBeingReturned;
                if (ownedReservation && returnsNewImage)
                {
                    // Keep the reservation charged until disposing the rejected image
                    // actually completes. Concurrent Dispose cannot release it early.
                    keepReservationForImageReturn = _reservations.Remove(reservation);
                    if (keepReservationForImageReturn) _reservationsBeingReturned.Add(reservation);
                }
                else if (ownedReservation && _reservations.Remove(reservation))
                    _accountedBytes -= reservation.ReleaseUnderLock();
                else if (ownedReservation) reservation.RevokeUnderLock();
                if (returnsNewImage)
                {
                    _imagesBeingReturned.Add(image);
                    disposeRejectedImage = true;
                }
            }
        }
        if (disposeRejectedImage)
        {
            ExceptionDispatchInfo? callbackFailure = null;
            Exception? imageDisposeFailure = null;
            try { _beforeUnpublishedImageDispose?.Invoke(image); }
            catch (Exception exception) { callbackFailure = ExceptionDispatchInfo.Capture(exception); }
            try { _unpublishedImageDisposer(image); }
            catch (Exception exception) { imageDisposeFailure = exception; }
            if (imageDisposeFailure is null) ObserveDispose(image);

            try
            {
                lock (_gate)
                {
                    _imagesBeingReturned.Remove(image);
                    if (keepReservationForImageReturn)
                    {
                        _reservationsBeingReturned.Remove(reservation);
                        if (imageDisposeFailure is null)
                        {
                            _accountedBytes -= reservation.ReleaseUnderLock();
                        }
                        else _reservations.Add(reservation);
                    }
                    if (imageDisposeFailure is null) reservation.MarkImageResolvedByPublish();
                }
            }
            finally
            {
                // The image remains caller-owned if native Dispose failed; its result
                // object can retry while this active reservation preserves the charge.
            }

            DisposeEntries(release);
            if (imageDisposeFailure is not null) ExceptionDispatchInfo.Capture(imageDisposeFailure).Throw();
            callbackFailure?.Throw();
        }
        DisposeEntries(release);
        return accepted;
    }

    public void Dispose()
    {
        List<Entry> release = [];
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                foreach (var reservation in _reservations) reservation.RevokeUnderLock();
                if (_candidate is { } entry) { _candidate = null; DropCacheReferenceUnderLock(entry, release); }
            }
        }
        try { DisposeEntries(release); }
        finally { RetryPendingCleanups(); }
    }

    private void Return(Entry entry)
    {
        List<Entry> release = [];
        lock (_gate)
        {
            if (!_entries.Contains(entry) || entry.LeaseCount <= 0) return;
            entry.LeaseCount--;
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0) QueueDisposeUnderLock(entry, release);
        }
        DisposeEntries(release);
    }

    private void ReturnReservation(GeometryRasterReservation reservation)
    {
        lock (_gate)
        {
            if (_reservationsBeingReturned.Contains(reservation)) return;
            if (_reservations.Remove(reservation)) _accountedBytes -= reservation.ReleaseUnderLock();
            else reservation.RevokeUnderLock();
        }
    }

    private void DropCacheReferenceUnderLock(Entry entry, List<Entry> release)
    {
        entry.CacheOwned = false;
        entry.ReferenceCount--;
        if (entry.ReferenceCount == 0) QueueDisposeUnderLock(entry, release);
    }

    private void QueueDisposeUnderLock(Entry entry, List<Entry> release)
    {
        if (entry.DisposeQueued) return;
        entry.DisposeQueued = true;
        release.Add(entry);
    }

    private void DisposeEntries(List<Entry> entries)
    {
        foreach (var entry in entries)
        {
            try { entry.Image.Dispose(); }
            finally
            {
                ObserveDispose(entry.Image);
                lock (_gate)
                {
                    if (_entries.Remove(entry)) _accountedBytes -= entry.Bytes;
                }
            }
        }
    }

    private void ObserveDispose(SKImage image)
    {
        try { _disposedObserver?.Invoke(image); } catch (Exception) { }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal sealed class Entry(GeometryRasterKey key, SKImage image, long bytes)
    {
        internal GeometryRasterKey Key { get; } = key;
        internal SKImage Image { get; } = image;
        internal long Bytes { get; } = bytes;
        internal int ReferenceCount;
        internal int LeaseCount;
        internal bool CacheOwned;
        internal bool DisposeQueued;
    }

    internal sealed class GeometryRasterReservation : IDisposable
    {
        private readonly GeometryRasterCache _owner;
        private int _state;
        private int _imageResolvedByPublish;
        internal GeometryRasterReservation(GeometryRasterCache owner, long generation, int width, int height, long bytes)
        { _owner = owner; Generation = generation; Width = width; Height = height; Bytes = bytes; }
        internal long Generation { get; }
        internal GeometryRasterCache Owner => _owner;
        internal int Width { get; }
        internal int Height { get; }
        internal long Bytes { get; }
        internal GeometryRasterKey Key { get; init; } = null!;
        internal bool IsConsumed => Volatile.Read(ref _state) == 1 || Volatile.Read(ref _imageResolvedByPublish) != 0;
        internal void RevokeUnderLock() => Interlocked.CompareExchange(ref _state, 2, 0);
        internal void MarkImageResolvedByPublish() => Volatile.Write(ref _imageResolvedByPublish, 1);
        internal bool TryConsumeUnderLock() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        internal long ReleaseUnderLock()
        {
            var previous = Interlocked.Exchange(ref _state, 3);
            return previous is 0 or 2 ? Bytes : 0;
        }
        public void Dispose() => _owner.ReturnReservation(this);
    }

    private sealed class PendingCleanupOwner(Action cleanup, GeometryRasterReservation reservation)
    {
        private int _state;
        internal Action Cleanup { get; } = cleanup;
        internal GeometryRasterReservation Reservation { get; } = reservation;
        internal bool TryBegin() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        internal void End(bool completed) => Volatile.Write(ref _state, completed ? 2 : 0);
    }

    internal sealed class GeometryRasterLease : IDisposable
    {
        private GeometryRasterCache? _owner;
        private readonly Entry _entry;
        internal GeometryRasterLease(GeometryRasterCache owner, Entry entry) { _owner = owner; _entry = entry; }
        internal SKImage Image => Volatile.Read(ref _owner) is null
            ? throw new ObjectDisposedException(nameof(GeometryRasterLease)) : _entry.Image;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Return(_entry);
    }
}
