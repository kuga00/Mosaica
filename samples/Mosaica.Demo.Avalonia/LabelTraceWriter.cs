using System.Text;
using System.Text.Json;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Demo.Avalonia;

/// <summary>
/// Sample-owned single-consumer JSONL writer for the opt-in label trace.  The
/// rendering path only publishes immutable snapshots to the bounded collector;
/// it never opens a file or invokes this type.
/// </summary>
internal sealed class LabelTraceWriter : IAsyncDisposable
{
    internal const int MaxFileBytes = 16 * 1024 * 1024;
    private readonly LabelPathDiagnosticCollector _collector;
    private readonly string _path;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _closeSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _pump;
    private readonly object _gate = new();
    private Exception? _firstFault;
    private (long Baseline, long Comparison)? _lastReportPair;
    private (long Baseline, long Comparison)? _lastObservedPair;
    private int _closing;
    private int _disposed;
    private int _retirementExported;

    internal LabelTraceWriter(LabelPathDiagnosticCollector collector, string path)
    {
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("Trace path must be an absolute path.", nameof(path));
        }

        _path = Path.GetFullPath(path);
        _pump = Task.Run(PumpAsync);
    }

    internal Exception? FirstFault
    {
        get { lock (_gate) return _firstFault; }
    }

    internal Task Completion => _pump;

    internal (long Baseline, long Comparison)? LastObservedPairForTesting
    {
        get { lock (_gate) return _lastObservedPair; }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                if (_collector.TryDequeueExportWake(out _))
                {
                    await WriteSnapshotAsync().ConfigureAwait(false);
                    continue;
                }

                if (_collector.IsRetired)
                {
                    if (Interlocked.Exchange(ref _retirementExported, 1) == 0)
                    {
                        await WriteSnapshotAsync().ConfigureAwait(false);
                    }

                    break;
                }

                if (Volatile.Read(ref _closing) != 0)
                {
                    break;
                }

                var completed = _collector.WaitForCompletedAsync(CancellationToken.None).AsTask();
                await Task.WhenAny(completed, _closeSignal.Task).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            lock (_gate) _firstFault ??= exception;
            _closeSignal.TrySetResult();
        }
    }

    private async Task WriteSnapshotAsync()
    {
        try
        {
            var export = _collector.GetExport();
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Trace path has no directory.");
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(
                directory,
                $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024))
                {
                    writer.NewLine = "\n";
                    var limitReached = false;
                    long writtenBytes = 0;
                    var pair = export.PresentationFrameBundles
                        .TakeLast(2)
                        .Select(static bundle => bundle.PresentationSnapshot)
                        .TakeLast(2)
                        .ToArray();
                    lock (_gate)
                    {
                        _lastObservedPair = pair.Length == 2
                            ? (pair[0].Sequence, pair[1].Sequence)
                            : null;
                    }
                    string? reportLine = null;
                    long reportBytes = 0;
                    if (pair.Length == 2
                        && (_lastReportPair is not { } previousPair
                            || previousPair.Baseline != pair[0].Sequence
                            || previousPair.Comparison != pair[1].Sequence))
                    {
                        var report = LabelPathDivergenceComparer.Compare(pair[0], pair[1]);
                        reportLine = JsonSerializer.Serialize(new
                        {
                            recordType = "firstDivergence",
                            baselineHostingFrame = report.BaselineHostingFrame?.ToString(),
                            comparisonHostingFrame = report.ComparisonHostingFrame?.ToString(),
                            comparisonCameraDigest = report.ComparisonCameraDigest,
                            earliestDivergentStage = report.EarliestDivergentStage?.ToString(),
                            scopeIdentity = report.ScopeIdentity,
                            labelIdentity = report.LabelIdentity?.ToString(),
                            baselineOutcome = report.BaselineOutcome?.ToString(),
                            comparisonOutcome = report.ComparisonOutcome?.ToString(),
                            expectedTerminalReason = report.ExpectedTerminalReason?.ToString(),
                            upstreamStagesEqual = report.UpstreamStagesEqual,
                            inconclusiveTruncated = report.InconclusiveTruncated,
                            baselineDroppedIdentities = report.BaselineDroppedIdentities,
                            comparisonDroppedIdentities = report.ComparisonDroppedIdentities,
                            baselineDroppedStringBytes = report.BaselineDroppedStringBytes,
                            comparisonDroppedStringBytes = report.ComparisonDroppedStringBytes,
                        });
                        reportBytes = Encoding.UTF8.GetByteCount(reportLine) + 1;
                        if (reportBytes > MaxFileBytes)
                        {
                            reportLine = null;
                            reportBytes = 0;
                        }
                    }

                    var eventBudget = MaxFileBytes - reportBytes;
                    var presentationSnapshots = export.PresentationFrameBundles
                        .TakeLast(LabelPathDiagnosticCollector.MaxCompletedFrameSnapshots)
                        .Select(static bundle => bundle.PresentationSnapshot);
                    var uiSnapshots = export.CompletedUiLifecycleRecords
                        .TakeLast(LabelPathDiagnosticCollector.MaxCompletedUiLifecycleRecords);
                    var retiredUiSnapshots = export.RetiredUiLifecycleRecords
                        .TakeLast(LabelPathDiagnosticCollector.MaxCompletedUiLifecycleRecords);
                    foreach (var snapshot in presentationSnapshots
                        .Concat(uiSnapshots)
                        .Concat(retiredUiSnapshots)
                        .OrderBy(static snapshot => snapshot.Sequence))
                    {
                        foreach (var @event in snapshot.Events)
                        {
                            var line = JsonSerializer.Serialize(new
                            {
                                snapshot = snapshot.Sequence,
                                sequence = @event.Sequence,
                                stage = @event.Stage.ToString(),
                                outcome = @event.Outcome.ToString(),
                                reason = @event.Reason.ToString(),
                                preparation = @event.Preparation?.ToString(),
                                layer = @event.Layer?.ToString(),
                                decodedLayer = @event.DecodedLayer?.ToString(),
                                feature = @event.Feature?.ToString(),
                                prepared = @event.Prepared?.ToString(),
                                label = @event.Label?.ToString(),
                                blockingLabel = @event.BlockingLabel?.ToString(),
                                hostingFrame = @event.HostingFrame?.ToString(),
                                invalidation = @event.Invalidation?.ToString(),
                                renderAttempt = @event.RenderAttempt?.ToString(),
                                frameEnvelope = @event.FrameEnvelope?.ToString(),
                                invalidateSequence = @event.InvalidateSequence,
                                assetRequest = @event.AssetRequest,
                                resolvedText = @event.ResolvedText,
                                groupId = @event.GroupId,
                                missingCodePoint = @event.MissingCodePoint,
                                count = @event.Count,
                                drawMetrics = @event.DrawMetrics,
                                detail = @event.Detail,
                                truncated = snapshot.TruncatedEventCount,
                                droppedIdentities = snapshot.DroppedIdentityCount,
                                droppedStringBytes = snapshot.DroppedStringBytes,
                                presentationTerminal = snapshot.TerminalReason.ToString(),
                            });
                            var bytes = Encoding.UTF8.GetByteCount(line) + 1;
                            if (writtenBytes + bytes > eventBudget)
                            {
                                limitReached = true;
                                break;
                            }

                            await writer.WriteLineAsync(line).ConfigureAwait(false);
                            writtenBytes += bytes;
                        }

                        if (limitReached) break;
                    }

                    foreach (var control in _collector.PresentationControls)
                    {
                        var line = JsonSerializer.Serialize(new
                        {
                            recordType = "presentationControl",
                            reason = control.Reason.ToString(),
                            hostingFrame = control.HostingFrame?.ToString(),
                            count = control.Count,
                        });
                        var bytes = Encoding.UTF8.GetByteCount(line) + 1;
                        if (writtenBytes + bytes > eventBudget)
                        {
                            limitReached = true;
                            break;
                        }

                        await writer.WriteLineAsync(line).ConfigureAwait(false);
                        writtenBytes += bytes;
                    }

                    var presentationControlStateLine = JsonSerializer.Serialize(new
                    {
                        recordType = "presentationControlState",
                        exportRevision = export.ExportRevision,
                        control = export.PresentationControlState,
                    });
                    var presentationControlStateBytes =
                        Encoding.UTF8.GetByteCount(presentationControlStateLine) + 1;
                    if (!limitReached
                        && writtenBytes + presentationControlStateBytes <= eventBudget)
                    {
                        await writer.WriteLineAsync(presentationControlStateLine).ConfigureAwait(false);
                        writtenBytes += presentationControlStateBytes;
                    }

                    var uiControlLine = JsonSerializer.Serialize(new
                    {
                        recordType = "uiControlState",
                        exportRevision = export.ExportRevision,
                        export.InconclusiveTruncated,
                        control = export.UiControlState,
                    });
                    var uiControlBytes = Encoding.UTF8.GetByteCount(uiControlLine) + 1;
                    if (!limitReached && writtenBytes + uiControlBytes <= eventBudget)
                    {
                        await writer.WriteLineAsync(uiControlLine).ConfigureAwait(false);
                        writtenBytes += uiControlBytes;
                    }

                    if (reportLine is not null && writtenBytes + reportBytes <= MaxFileBytes)
                    {
                        await writer.WriteLineAsync(reportLine).ConfigureAwait(false);
                        writtenBytes += reportBytes;
                        _lastReportPair = (pair[0].Sequence, pair[1].Sequence);
                    }

                    await writer.FlushAsync().ConfigureAwait(false);
                }

                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch
                {
                    // Best effort cleanup; the first writer fault remains the
                    // only sample-visible failure.
                }
            }
        }
        catch (Exception exception)
        {
            lock (_gate) _firstFault ??= exception;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Volatile.Write(ref _closing, 1);
            _closeSignal.TrySetResult();
            await _pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
            // The sample window must not be held hostage by an external
            // filesystem. The task is intentionally observed as detached.
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}

/// <summary>
/// Sample-assembly test seam.  It deliberately exposes only primitive
/// publish/close operations so Demo.Tests can exercise the consumer without
/// widening Rendering's exact friend set or depending on collector internals.
/// </summary>
internal sealed class LabelTraceWriterTestSession : IAsyncDisposable
{
    private readonly LabelPathDiagnosticCollector _collector;
    private readonly LabelTraceWriter _writer;

    private LabelTraceWriterTestSession(
        LabelPathDiagnosticCollector collector,
        LabelTraceWriter writer)
    {
        _collector = collector;
        _writer = writer;
    }

    internal static LabelTraceWriterTestSession Create(string absolutePath)
    {
        var collector = new LabelPathDiagnosticCollector();
        return new LabelTraceWriterTestSession(
            collector,
            new LabelTraceWriter(collector, absolutePath));
    }

    internal Task Completion => _writer.Completion;
    internal Exception? FirstFault => _writer.FirstFault;
    internal int PendingWriterSnapshotCount => _collector.PendingWriterSnapshotCount;
    internal long DroppedFrameCount => _collector.DroppedFrameCount;
    internal int CompletedSnapshotCount => _collector.CompletedSnapshotCount;
    internal (long Baseline, long Comparison)? LastObservedPairForTesting =>
        _writer.LastObservedPairForTesting;

    internal void Publish(long sequence, string detail = "test snapshot")
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        var frame = HostingFrameId.Create(sequence, sequence, sequence, viewport);
        using var scope = _collector.BeginPresentation(frame);
        _collector.RecordFrame(
            frame,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.CommandBuilt,
            detail: detail);
    }

    internal void PublishDivergent(long sequence, string detail = "test divergent snapshot")
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        var frame = HostingFrameId.Create(sequence, sequence, sequence, viewport);
        using var scope = _collector.BeginPresentation(frame);
        _collector.RecordFrame(
            frame,
            LabelDiagnosticOutcome.Rejected,
            LabelDiagnosticReason.DrawException,
            detail: detail);
    }

    internal void PublishUi(long sequence = 1)
    {
        var attempt = new UiRenderAttemptId(sequence, sequence, null, null, 0);
        using var scope = _collector.BeginUi(attempt);
        _collector.RecordUiRender(
            attempt,
            LabelDiagnosticOutcome.ExecutionCompleted,
            LabelDiagnosticReason.Drawn,
            detail: "ui lifecycle");
    }

    internal void PublishPresentationControl()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        using (var scope = _collector.BeginPresentation(HostingFrameId.Create(99, 99, 99, viewport)))
        {
            scope.AbortPresentation(LabelPresentationTerminalReason.FrameUnavailable);
        }
    }

    internal void RetireCollector() => _collector.Retire();

    public async ValueTask DisposeAsync()
    {
        _collector.Retire();
        // The production owner retires the collector before closing the
        // writer; mirror that order in the test seam so the consumer drains
        // the final queued revision rather than observing a producer that is
        // still live.
        await _writer.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Internal owner harness for the D1a resource-exchange contract. Each
/// instance owns one collector and one writer; exchanging owners retires and
/// drains only the old pair. It intentionally has no public surface.
/// </summary>
internal sealed class LabelTraceResourceOwnerTestHarness : IAsyncDisposable
{
    private readonly LabelPathDiagnosticCollector _collector;
    private readonly LabelTraceWriter _writer;
    private int _retireCount;
    private int _drainCount;
    private int _retired;
    private int _drained;

    private LabelTraceResourceOwnerTestHarness(
        LabelPathDiagnosticCollector collector,
        LabelTraceWriter writer)
    {
        _collector = collector;
        _writer = writer;
    }

    internal static LabelTraceResourceOwnerTestHarness Create(
        string absolutePath,
        LabelPathDiagnosticCollector? collector = null)
    {
        collector ??= new LabelPathDiagnosticCollector();
        return new LabelTraceResourceOwnerTestHarness(
            collector,
            new LabelTraceWriter(collector, absolutePath));
    }

    internal LabelPathDiagnosticCollector CollectorForTesting => _collector;
    internal int RetireCountForTesting => Volatile.Read(ref _retireCount);
    internal int DrainCountForTesting => Volatile.Read(ref _drainCount);
    internal Exception? FirstFault => _writer.FirstFault;

    internal void Publish(long sequence, string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        var frame = HostingFrameId.Create(sequence, sequence, sequence, viewport);
        using var scope = _collector.BeginPresentation(frame);
        _collector.RecordFrame(
            frame,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.CommandBuilt,
            detail: detail);
    }

    /// <summary>Retires this owner before the caller installs the new owner.</summary>
    internal ValueTask ExchangeToAsync(LabelTraceResourceOwnerTestHarness newOwner)
    {
        ArgumentNullException.ThrowIfNull(newOwner);
        return RetireAndDrainAsync();
    }

    public ValueTask DisposeAsync() => RetireAndDrainAsync();

    private async ValueTask RetireAndDrainAsync()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0)
        {
            _collector.Retire();
            Interlocked.Increment(ref _retireCount);
        }

        if (Interlocked.Exchange(ref _drained, 1) == 0)
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
            Interlocked.Increment(ref _drainCount);
        }
    }
}
