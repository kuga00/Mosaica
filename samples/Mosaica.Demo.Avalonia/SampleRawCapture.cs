using System.Diagnostics;
using System.Text.Json;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

internal sealed record SampleRawCaptureLimits(
    int MaxEvents = 4_096,
    int MaxEventBytes = 1_024,
    int MaxEventBytesTotal = 4_194_304,
    int MaxHeaderBytes = 4_096,
    int MaxFooterBytes = 4_096)
{
    internal int MaxFileBytes => checked(MaxEventBytesTotal + MaxHeaderBytes + MaxFooterBytes);

    internal void Validate()
    {
        if (MaxEvents < 0) throw new ArgumentOutOfRangeException(nameof(MaxEvents));
        if (MaxEventBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxEventBytes));
        if (MaxEventBytesTotal < 0) throw new ArgumentOutOfRangeException(nameof(MaxEventBytesTotal));
        if (MaxHeaderBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxHeaderBytes));
        if (MaxFooterBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxFooterBytes));
        _ = MaxFileBytes;
    }
}

internal readonly record struct SampleRawCaptureResult(
    bool FileCompleted,
    bool IsValid,
    string? InvalidReason,
    int EventCount,
    long RejectedEventCount,
    long FileBytes);

/// <summary>
/// Owns one CreateNew staging file and a bounded in-memory event buffer. The collector callback
/// only calls Record; the one finalization task is the sole writer of file bytes and closer.
/// </summary>
internal sealed class SampleRawCapture
{
    private const int SchemaVersion = 3;
    private const int PublicationAvailable = 0;
    private const int WaitExpired = 1;
    private const int PublishStarted = 2;
    private readonly object _gate = new();
    private readonly Stream _file;
    private readonly string _outputPath;
    private readonly SampleRawCaptureLimits _limits;
    private readonly Action? _publishStartedForTesting;
    private readonly List<byte[]> _events = new();
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private long _eventBytes;
    private long _rejectedEventCount;
    private long _collectionStartTick;
    private long _stopTick;
    private long _writtenBytes;
    private int _finalizationStarted;
    private int _publicationState;

    internal SampleRawCapture(
        string outputPath,
        long runStartTick,
        SampleRawCaptureLimits? limits = null)
        : this(outputPath, runStartTick, limits, OpenNewFile)
    {
    }

    internal SampleRawCapture(
        string outputPath,
        long runStartTick,
        SampleRawCaptureLimits? limits,
        Func<string, Stream> openOutput,
        Action? publishStartedForTesting = null)
    {
        ArgumentNullException.ThrowIfNull(openOutput);
        if (!SampleOptions.TryLocalAbsoluteOutputPath(outputPath, out var normalized, out var error))
            throw new ArgumentException(error, nameof(outputPath));
        if (File.Exists(normalized) || Directory.Exists(normalized))
            throw new IOException("Raw capture output already exists.");
        if (runStartTick < 0) throw new ArgumentOutOfRangeException(nameof(runStartTick));
        _limits = limits ?? new SampleRawCaptureLimits();
        _limits.Validate();
        _outputPath = normalized;
        StagingPath = BuildStagingPath(normalized, _runId);
        _publishStartedForTesting = publishStartedForTesting;
        RunStartTick = runStartTick;
        _file = openOutput(StagingPath)
            ?? throw new InvalidOperationException("Raw capture output factory returned null.");
    }

    internal long RunStartTick { get; }

    internal string StagingPath { get; }

    /// <summary>
    /// Expires the UI's bounded wait unless publication already won the same atomic transition.
    /// A true result permanently prevents a later publish.
    /// </summary>
    internal bool TryExpireFinalizationWait()
    {
        var previous = Interlocked.CompareExchange(
            ref _publicationState,
            WaitExpired,
            PublicationAvailable);
        return previous is PublicationAvailable or WaitExpired;
    }

    internal int EventCount
    {
        get { lock (_gate) return _events.Count; }
    }

    internal long RejectedEventCount
    {
        get { lock (_gate) return _rejectedEventCount; }
    }

    internal void SetCollectionStartTick(long tick)
    {
        if (tick < RunStartTick) throw new ArgumentOutOfRangeException(nameof(tick));
        lock (_gate)
        {
            if (_collectionStartTick != 0)
                throw new InvalidOperationException("Raw collection start was already captured.");
            _collectionStartTick = tick;
        }
    }

    internal void MarkStopped(long tick)
    {
        if (tick < RunStartTick) throw new ArgumentOutOfRangeException(nameof(tick));
        lock (_gate)
        {
            if (_stopTick == 0) _stopTick = tick;
        }
    }

    internal void Record(SampleRawEvent value)
    {
        if (Volatile.Read(ref _finalizationStarted) != 0)
        {
            lock (_gate) _rejectedEventCount++;
            return;
        }

        byte[] line;
        try
        {
            line = SerializeEvent(value);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            lock (_gate) _rejectedEventCount++;
            return;
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _finalizationStarted) != 0
                || _events.Count >= _limits.MaxEvents
                || line.Length > _limits.MaxEventBytes
                || line.Length > _limits.MaxEventBytesTotal - _eventBytes)
            {
                _rejectedEventCount++;
                return;
            }

            _events.Add(line);
            _eventBytes += line.Length;
        }
    }

    internal Task<SampleRawCaptureResult> FinalizeAsync(
        SampleRawCaptureHandle? handle,
        string? invalidReason = null)
    {
        return StartFinalization(
            handle?.ReaderCompletion,
            handle is null ? null : () => handle.Ledger,
            invalidReason);
    }

    internal Task<SampleRawCaptureResult> FinalizeForTestingAsync(
        Task readerCompletion,
        Func<SampleRawLedgerSnapshot> readLedger,
        string? invalidReason = null,
        Action? afterReaderCompletionObservationForTesting = null)
    {
        ArgumentNullException.ThrowIfNull(readerCompletion);
        ArgumentNullException.ThrowIfNull(readLedger);
        return StartFinalization(
            readerCompletion,
            readLedger,
            invalidReason,
            afterReaderCompletionObservationForTesting);
    }

    private Task<SampleRawCaptureResult> StartFinalization(
        Task? readerCompletion,
        Func<SampleRawLedgerSnapshot>? readLedger,
        string? invalidReason,
        Action? afterReaderCompletionObservationForTesting = null)
    {
        if (Interlocked.Exchange(ref _finalizationStarted, 1) != 0)
            throw new InvalidOperationException("Raw capture finalization has one owner.");
        var readerCompletionWasCompletedBeforeTaskStart = readerCompletion?.IsCompleted == true;
        var readerCompletionObservedTick = readerCompletionWasCompletedBeforeTaskStart
            ? Stopwatch.GetTimestamp()
            : 0;
        afterReaderCompletionObservationForTesting?.Invoke();
        return Task.Run(() => FinalizeCoreAsync(
            readerCompletion,
            readerCompletionWasCompletedBeforeTaskStart,
            readerCompletionObservedTick,
            readLedger,
            invalidReason));
    }

    private async Task<SampleRawCaptureResult> FinalizeCoreAsync(
        Task? readerCompletion,
        bool readerCompletionWasCompletedBeforeTaskStart,
        long readerCompletionObservedTick,
        Func<SampleRawLedgerSnapshot>? readLedger,
        string? invalidReason)
    {
        long startTick;
        long stopTick;
        lock (_gate)
        {
            startTick = _collectionStartTick;
            stopTick = _stopTick;
        }
        if (stopTick == 0) stopTick = Stopwatch.GetTimestamp();
        byte[][] events = Array.Empty<byte[]>();
        long rejected = 0;
        try
        {
            if (readerCompletion is not null && !readerCompletionWasCompletedBeforeTaskStart)
            {
                var timeoutHeader = SerializeHeader(startTick);
                var timeoutMarker = SerializeInvalidMarker("drain-timeout");
                long timeoutWritten = 0;
                if (timeoutHeader.Length <= _limits.MaxHeaderBytes
                    && timeoutHeader.Length <= _limits.MaxFileBytes - timeoutMarker.Length)
                {
                    await WriteBoundedAsync(timeoutHeader).ConfigureAwait(false);
                    timeoutWritten += timeoutHeader.Length;
                }
                if (timeoutWritten <= _limits.MaxFileBytes - timeoutMarker.Length)
                {
                    await WriteBoundedAsync(timeoutMarker).ConfigureAwait(false);
                    timeoutWritten += timeoutMarker.Length;
                }
                await _file.DisposeAsync().ConfigureAwait(false);
                return new SampleRawCaptureResult(false, false, "drain-timeout", 0, 0, timeoutWritten);
            }

            var ledger = readLedger?.Invoke() ?? EmptyLedger;
            lock (_gate)
            {
                events = _events.ToArray();
                rejected = _rejectedEventCount;
            }

            var header = SerializeHeader(startTick);
            if (header.Length > _limits.MaxHeaderBytes)
            {
                var marker = SerializeInvalidMarker("header-limit");
                if (marker.Length <= _limits.MaxFileBytes)
                    await WriteBoundedAsync(marker).ConfigureAwait(false);
                await _file.DisposeAsync().ConfigureAwait(false);
                return new SampleRawCaptureResult(false, false, "header-limit", events.Length, rejected, _writtenBytes);
            }

            await WriteBoundedAsync(header).ConfigureAwait(false);
            long written = header.Length;
            foreach (var line in events)
            {
                await WriteBoundedAsync(line).ConfigureAwait(false);
                written += line.Length;
            }

            var reason = invalidReason;
            if (readerCompletion is null) reason ??= "reader-unavailable";
            else if (!readerCompletion.IsCompletedSuccessfully) reason ??= "reader-failed";
            if (reason is null && !ledger.IsValid) reason = "collector-invalid";
            if (reason is null && rejected != 0) reason = "event-limit";
            var valid = reason is null;
            var footer = SerializeFooter(
                stopTick,
                readerCompletionObservedTick,
                ledger,
                events.Length,
                rejected,
                valid,
                reason);
            if (footer.Length > _limits.MaxFooterBytes
                || written > _limits.MaxFileBytes - footer.Length)
            {
                var marker = SerializeInvalidMarker("footer-limit");
                if (written <= _limits.MaxFileBytes - marker.Length)
                {
                    await WriteBoundedAsync(marker).ConfigureAwait(false);
                    written += marker.Length;
                }
                await _file.DisposeAsync().ConfigureAwait(false);
                return new SampleRawCaptureResult(false, false, "footer-limit", events.Length, rejected, written);
            }

            await WriteBoundedAsync(footer).ConfigureAwait(false);
            written += footer.Length;
            await _file.FlushAsync().ConfigureAwait(false);
            await _file.DisposeAsync().ConfigureAwait(false);

            if (!valid)
                return new SampleRawCaptureResult(false, false, reason, events.Length, rejected, written);

            if (Interlocked.CompareExchange(
                    ref _publicationState,
                    PublishStarted,
                    PublicationAvailable) != PublicationAvailable)
            {
                return new SampleRawCaptureResult(false, false, "finalization-timeout", events.Length, rejected, written);
            }

            _publishStartedForTesting?.Invoke();
            try
            {
                File.Move(StagingPath, _outputPath);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                return new SampleRawCaptureResult(false, false, "publish-failure", events.Length, rejected, written);
            }

            return new SampleRawCaptureResult(true, true, null, events.Length, rejected, written);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            try { await _file.DisposeAsync().ConfigureAwait(false); }
            catch (Exception disposeException) when (!IsProcessFatal(disposeException)) { }
            return new SampleRawCaptureResult(false, false, "write-failure", events.Length, rejected, _writtenBytes);
        }
    }

    private async Task WriteBoundedAsync(byte[] line)
    {
        if (line.Length > _limits.MaxFileBytes - _writtenBytes)
            throw new IOException("Raw capture file size limit exceeded.");
        await _file.WriteAsync(line).ConfigureAwait(false);
        _writtenBytes += line.Length;
    }

    private byte[] SerializeHeader(long collectionStartTick) => Serialize(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "header");
        writer.WriteNumber("version", SchemaVersion);
        writer.WriteString("runId", _runId);
        writer.WriteNumber("stopwatchFrequency", Stopwatch.Frequency);
        writer.WriteNumber("runStartTick", RunStartTick);
        writer.WriteNumber("collectionStartTick", collectionStartTick);
        writer.WriteEndObject();
    });

    internal static byte[] SerializeEvent(SampleRawEvent value) => Serialize(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "event");
        writer.WriteNumber("version", SchemaVersion);
        writer.WriteString("kind", value.Kind);
        writer.WriteNumber("tick", value.Tick);
        writer.WriteNumber("requestSequence", value.RequestSequence);
        writer.WriteNumber("longitude", value.Longitude);
        writer.WriteNumber("latitude", value.Latitude);
        writer.WriteNumber("zoom", value.Zoom);
        writer.WriteNumber("viewportWidth", value.ViewportWidth);
        writer.WriteNumber("viewportHeight", value.ViewportHeight);
        writer.WriteNumber("deviceScale", value.DeviceScale);
        WriteNullableNumber(writer, "generation", value.Generation);
        WriteNullableNumber(writer, "submissionRevision", value.SubmissionRevision);
        WriteNullableNumber(writer, "presentationRevision", value.PresentationRevision);
        WriteNullableString(writer, "frameCameraDigest", value.FrameCameraDigest);
        WriteNullableString(writer, "frameViewportDigest", value.FrameViewportDigest);
        writer.WritePropertyName("renderTiming");
        if (value.RenderTiming is { } timing)
        {
            if (value.Kind is not ("SkiaDrawCompleted" or "DrawFault" or "SkiaDrawAborted")
                || timing.Fault != (value.Kind == "DrawFault"))
                throw new ArgumentException("Invalid terminal render timing.");
            writer.WriteStartObject();
            WriteNullableNumber(writer, "beginFrameTicks", timing.BeginFrameTicks);
            WriteNullableNumber(writer, "geometryTicks", timing.GeometryTicks);
            WriteNullableNumber(writer, "labelsTicks", timing.LabelsTicks);
            WriteNullableNumber(writer, "terminalTicks", timing.TerminalTicks);
            writer.WriteNumber("totalTicks", timing.TotalTicks);
            writer.WriteNumber("geometrySliceCount", timing.GeometrySliceCount);
            writer.WriteNumber("labelPlacementCount", timing.LabelPlacementCount);
            writer.WriteBoolean("isComplete", timing.IsComplete);
            if (timing.NoOp is { } noOp) writer.WriteBoolean("noOp", noOp);
            else writer.WriteNull("noOp");
            writer.WriteBoolean("fault", timing.Fault);
            writer.WriteBoolean("geometryTimingValid", timing.GeometryTimingValid);
            WriteNullableNumber(writer, "geometryPrepareTicks", timing.GeometryPrepareTicks);
            WriteNullableNumber(writer, "geometryDrawTicks", timing.GeometryDrawTicks);
            WriteNullableNumber(writer, "geometryCleanupTicks", timing.GeometryCleanupTicks);
            writer.WriteNumber("geometryPrepareCount", timing.GeometryPrepareCount);
            writer.WriteNumber("geometryDrawCount", timing.GeometryDrawCount);
            writer.WriteNumber("geometryCleanupCount", timing.GeometryCleanupCount);
            writer.WriteEndObject();
        }
        else writer.WriteNullValue();
        writer.WriteEndObject();
    });

    private static byte[] SerializeFooter(
        long stopTick,
        long readerCompletionObservedTick,
        SampleRawLedgerSnapshot ledger,
        int savedEventCount,
        long rejectedEventCount,
        bool valid,
        string? invalidReason) => Serialize(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "footer");
        writer.WriteNumber("version", SchemaVersion);
        writer.WriteNumber("stopTick", stopTick);
        writer.WriteNumber("readerCompletionObservedTick", readerCompletionObservedTick);
        writer.WriteNumber("droppedEventCount", ledger.DroppedEventCount);
        WriteNullableString(writer, "firstDropReason", ledger.FirstDropReason);
        writer.WriteNumber("sinkFailureCount", ledger.SinkFailureCount);
        WriteNullableString(writer, "firstSinkExceptionType", ledger.FirstSinkExceptionType);
        writer.WriteNumber("producerFailureCount", ledger.ProducerFailureCount);
        WriteNullableString(writer, "firstProducerExceptionType", ledger.FirstProducerExceptionType);
        WriteNullableString(writer, "readerExceptionType", ledger.ReaderExceptionType);
        writer.WriteBoolean("drainTimedOut", ledger.DrainTimedOut);
        writer.WriteNumber("requestCorrelationLossCount", ledger.RequestCorrelationLossCount);
        writer.WriteNumber("savedEventCount", savedEventCount);
        writer.WriteNumber("rejectedEventCount", rejectedEventCount);
        writer.WriteBoolean("valid", valid);
        WriteNullableString(writer, "invalidReason", invalidReason);
        writer.WriteEndObject();
    });

    private static byte[] SerializeInvalidMarker(string reason) => Serialize(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "invalid");
        writer.WriteNumber("version", SchemaVersion);
        writer.WriteString("reason", reason);
        writer.WriteEndObject();
    });

    private static byte[] Serialize(Action<Utf8JsonWriter> write)
    {
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory)) write(writer);
        memory.WriteByte((byte)'\n');
        return memory.ToArray();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number) writer.WriteNumber(name, number);
        else writer.WriteNull(name);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException
            or AppDomainUnloadedException or BadImageFormatException;

    private static SampleRawLedgerSnapshot EmptyLedger => new(
        0, null, 0, null, 0, null, null, false, 0);

    private static string BuildStagingPath(string outputPath, string runId)
    {
        var directory = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException("Raw capture output must have a parent directory.", nameof(outputPath));
        return Path.Combine(directory, $"{Path.GetFileName(outputPath)}.{runId}.incomplete");
    }

    private static Stream OpenNewFile(string path) => new FileStream(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan);
}
