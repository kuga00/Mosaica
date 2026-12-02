namespace Mosaica.UI.Avalonia;

// Closing removes the owner reference, never an in-progress render's lease.
// Cleanup (including callbacks) always runs outside the gate.
internal sealed class PresentationLifetime<T>(T value) where T : class, IDisposable
{
    private readonly object _gate = new();
    private T? _value = value ?? throw new ArgumentNullException(nameof(value));
    private int _leases;
    private bool _closed;

    // Deterministic race seam; never assigned by product code. Production cleanup
    // and notifications remain outside _gate. Tests pause at the exact check/count boundary.
    internal Action? AcquireCheckedForTesting { get; set; }

    internal bool IsClosed { get { lock (_gate) return _closed; } }

    internal Lease? TryAcquire()
    {
        lock (_gate)
        {
            if (_closed) return null;
            AcquireCheckedForTesting?.Invoke();
            var lease = new Lease(this, _value!);
            _leases = checked(_leases + 1);
            return lease;
        }
    }

    internal void Close()
    {
        T? release = null;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            if (_leases == 0) { release = _value; _value = null; }
        }
        release?.Dispose();
    }

    private void Return()
    {
        T? release = null;
        lock (_gate)
        {
            _leases--;
            if (_closed && _leases == 0) { release = _value; _value = null; }
        }
        release?.Dispose();
    }

    internal sealed class Lease(PresentationLifetime<T> owner, T value) : IDisposable
    {
        private PresentationLifetime<T>? _owner = owner;
        internal T Value { get; } = value;
        // A draw may hand off its already-admitted reference after selection closed.
        internal Lease Duplicate()
        {
            var lifetime = Volatile.Read(ref _owner) ?? throw new ObjectDisposedException(nameof(Lease));
            lock (lifetime._gate)
            {
                ObjectDisposedException.ThrowIf(_owner is null, this);
                lifetime._leases = checked(lifetime._leases + 1);
                return new(lifetime, Value);
            }
        }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Return();
    }
}
