using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// CPU image ownership only. Borrowed Image is valid while a reference is held.
internal sealed class SharedTileImage(SKImage image) : IDisposable
{
    private readonly object _gate = new();
    private SKImage? _image = image;
    private int _references = 1;
    private int _cacheReleased;

    internal SKImage Image { get { lock (_gate) return _image ?? throw new ObjectDisposedException(nameof(SharedTileImage)); } }

    internal Reference Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_image is null, this);
            var reference = new Reference(this, _image);
            checked { _references++; }
            return reference;
        }
    }

    private void Release()
    {
        SKImage? retired = null;
        lock (_gate)
        {
            if (--_references == 0) { retired = _image; _image = null; }
        }
        retired?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _cacheReleased, 1) == 0) Release();
    }

    internal sealed class Reference(SharedTileImage owner, SKImage image) : IDisposable
    {
        private SharedTileImage? _owner = owner;
        internal SKImage Image => Volatile.Read(ref _owner) is not null
            ? image : throw new ObjectDisposedException(nameof(Reference));
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
