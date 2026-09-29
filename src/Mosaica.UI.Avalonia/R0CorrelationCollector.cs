using System.Threading.Channels;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

internal enum R0CorrelationDropReason
{
    None = 0,
    QueueFull = 1,
    WriterClosed = 2,
    DrainTimedOut = 3,
}

internal readonly record struct R0CorrelationLedgerSnapshot(
    long DroppedEventCount,
    R0CorrelationDropReason? FirstDropReason,
    long SinkFailureCount,
    Exception? FirstSinkException,
    long ProducerFailureCount,
    Exception? FirstProducerException,
    Exception? ReaderException,
    bool DrainTimedOut,
    long RequestCorrelationLossCount)
{
    internal bool IsValid => DroppedEventCount == 0
        && SinkFailureCount == 0
        && ProducerFailureCount == 0
        && ReaderException is null
        && !DrainTimedOut
        && RequestCorrelationLossCount == 0;
}

/// <summary>
/// Opt-in, bounded handoff from internal measurement producers to a single reader.
/// Passing a null queue to <see cref="TryWriteIfEnabled"/> is the allocation- and clock-free off path.
/// </summary>
internal sealed class R0CorrelationCollector : IR0InternalEventQueue, IAsyncDisposable
{
    internal const int DefaultCapacity = 4096;
    internal static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumDrainTimeout = TimeSpan.FromSeconds(1);

    private readonly Channel<R0InternalEvent> _channel;
    private readonly Action<R0InternalEvent> _sink;
    private readonly TimeSpan _drainTimeout;
    private readonly Task _readerTask;
    private readonly object _dispatchGate = new();
    private long _droppedEventCount;
    private int _firstDropReason;
    private long _sinkFailureCount;
    private Exception? _firstSinkException;
    private long _producerFailureCount;
    private Exception? _firstProducerException;
    private Exception? _readerException;
    private int _disposeStarted;
    private int _drainTimedOut;
    private long _requestCorrelationLossCount;

    internal R0CorrelationCollector(
        Action<R0InternalEvent> sink,
        int capacity = DefaultCapacity,
        TimeSpan? drainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));

        _drainTimeout = drainTimeout ?? DefaultDrainTimeout;
        if (_drainTimeout <= TimeSpan.Zero || _drainTimeout > MaximumDrainTimeout)
            throw new ArgumentOutOfRangeException(nameof(drainTimeout));

        _sink = sink;
        _channel = Channel.CreateBounded<R0InternalEvent>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        _readerTask = Task.Run(ReadLoopAsync);
    }

    internal R0CorrelationLedgerSnapshot Ledger
    {
        get
        {
            var reason = Volatile.Read(ref _firstDropReason);
            return new R0CorrelationLedgerSnapshot(
                Interlocked.Read(ref _droppedEventCount),
                reason == (int)R0CorrelationDropReason.None ? null : (R0CorrelationDropReason)reason,
                Interlocked.Read(ref _sinkFailureCount),
                Volatile.Read(ref _firstSinkException),
                Interlocked.Read(ref _producerFailureCount),
                Volatile.Read(ref _firstProducerException),
                Volatile.Read(ref _readerException),
                Volatile.Read(ref _drainTimedOut) != 0,
                Interlocked.Read(ref _requestCorrelationLossCount));
        }
    }

    internal Task ReaderCompletion => _readerTask;

    internal void RecordRequestCorrelationLoss(long count = 1)
    {
        if (count <= 0) return;
        Interlocked.Add(ref _requestCorrelationLossCount, count);
    }

    bool IR0InternalEventQueue.TryWrite(in R0InternalEvent value)
    {
        if (Volatile.Read(ref _disposeStarted) != 0)
        {
            RecordDrop(R0CorrelationDropReason.WriterClosed);
            return false;
        }
        if (_channel.Writer.TryWrite(value)) return true;

        var reason = Volatile.Read(ref _disposeStarted) == 0
            ? R0CorrelationDropReason.QueueFull
            : R0CorrelationDropReason.WriterClosed;
        RecordDrop(reason);
        return false;
    }

    void IR0InternalEventQueue.RecordProducerFailure(Exception exception) => RecordProducerFailure(exception);

    void IR0InternalEventQueue.RecordRequestCorrelationLoss(long count) =>
        RecordRequestCorrelationLoss(count);

    internal void RecordProducerFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Interlocked.Increment(ref _producerFailureCount);
        Interlocked.CompareExchange(ref _firstProducerException, exception, null);
    }

    ValueTask IAsyncDisposable.DisposeAsync() => DisposeAsync();

    internal async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposeStarted, 1);
        _channel.Writer.TryComplete();

        var completed = await Task.WhenAny(_readerTask, Task.Delay(_drainTimeout)).ConfigureAwait(false);
        if (!ReferenceEquals(completed, _readerTask))
        {
            // Retire future dispatches; a callback already reserved by the reader is allowed to finish.
            lock (_dispatchGate)
                Interlocked.Exchange(ref _drainTimedOut, 1);
            return;
        }

        await _readerTask.ConfigureAwait(false);
    }

    private void RecordDrop(R0CorrelationDropReason reason)
    {
        Interlocked.Increment(ref _droppedEventCount);
        Interlocked.CompareExchange(ref _firstDropReason, (int)reason, (int)R0CorrelationDropReason.None);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var value in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (!TryBeginSinkDelivery())
                {
                    RecordDrop(R0CorrelationDropReason.DrainTimedOut);
                    continue;
                }

                try
                {
                    _sink(value);
                }
                catch (Exception exception)
                {
                    Interlocked.Increment(ref _sinkFailureCount);
                    Interlocked.CompareExchange(ref _firstSinkException, exception, null);
                }
            }
        }
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref _readerException, exception, null);
        }
    }

    private bool TryBeginSinkDelivery()
    {
        // The short gate linearizes callback reservation against timeout retirement; the sink runs outside it.
        lock (_dispatchGate)
            return Volatile.Read(ref _drainTimedOut) == 0;
    }
}
