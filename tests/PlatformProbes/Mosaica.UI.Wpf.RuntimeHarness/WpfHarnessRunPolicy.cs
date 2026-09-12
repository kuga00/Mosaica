namespace Mosaica.UI.Wpf.RuntimeHarness;

internal enum WpfHarnessRunMode
{
    Interactive,
    AutomatedSmoke,
}

/// <summary>
/// Immutable, side-effect-free launch policy for the runtime proof.
/// </summary>
internal sealed record WpfHarnessRunPolicy(
    WpfHarnessRunMode Mode,
    bool WatchdogEnabled,
    bool AutoVerification,
    bool AutoClose,
    int WatchdogOwnerCount)
{
    internal static WpfHarnessRunPolicy FromArgs(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var values = args.ToArray();
        var automated = values.Any(static value =>
            string.Equals(value, "--automated-smoke", StringComparison.Ordinal)
            || string.Equals(value, "--interactive-smoke", StringComparison.Ordinal));
        return automated
            ? new WpfHarnessRunPolicy(WpfHarnessRunMode.AutomatedSmoke, true, true, true, 1)
            : new WpfHarnessRunPolicy(WpfHarnessRunMode.Interactive, false, false, false, 0);
    }
}

/// <summary>
/// Creates the watchdog owner used by the real harness run.  The owner count
/// is enforced at the creation seam so a second owner cannot silently turn a
/// single-deadline proof into multiple competing watchdogs.
/// </summary>
internal sealed class WpfHarnessWatchdogOwnerFactory
{
    private readonly bool _enabled;
    private readonly int _expectedOwnerCount;
    private int _createdOwnerCount;

    internal WpfHarnessWatchdogOwnerFactory(WpfHarnessRunPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _enabled = policy.WatchdogEnabled;
        _expectedOwnerCount = policy.WatchdogEnabled ? policy.WatchdogOwnerCount : 0;
    }

    internal int CreatedOwnerCountForTesting => Volatile.Read(ref _createdOwnerCount);

    internal Task Create(
        Func<CancellationToken, Task> owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var created = Interlocked.Increment(ref _createdOwnerCount);
        if (!_enabled || created > _expectedOwnerCount)
            throw new InvalidOperationException(
                $"WPF harness requires exactly {_expectedOwnerCount} watchdog owner(s); attempted {created}.");
        return Task.Run(() => owner(cancellationToken));
    }
}

/// <summary>
/// Separates the Window.Closed notification from the completed owner dispose.
/// It is intentionally deterministic so the lifecycle gate can be tested
/// without sleeping or relying on a WPF dispatcher.
/// </summary>
internal sealed class WpfHarnessDisposeBarrier
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;
    private bool _ownerDisposed;
    private bool _published;

    internal Task Completion => _completion.Task;
    internal bool IsPublished { get { lock (_gate) return _published; } }

    internal void MarkClosed()
    {
        lock (_gate) _closed = true;
    }

    internal void MarkOwnerDisposed()
    {
        lock (_gate) _ownerDisposed = true;
    }

    internal bool TryPublishDisposed()
    {
        lock (_gate)
        {
            if (_published || !_closed || !_ownerDisposed) return false;
            _published = true;
        }
        _completion.TrySetResult();
        return true;
    }
}
