using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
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
    private const int MarkerReserveBytes = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly LabelPathDiagnosticCollector _collector;
    private readonly string _path;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _closeSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _pump;
    private readonly object _gate = new();
    private readonly AsyncLocal<bool> _pumpContext = new();
    private Exception? _firstFault;
    private long _lastWrittenRevision = -1;
    private (long Baseline, long Comparison)? _lastReportPair;
    private (long Baseline, long Comparison)? _lastObservedPair;
    private long _lastReportRevision = -1;
    private Task? _disposeTask;
    private WriterState _state = WriterState.Active;
    private bool _cancelRequested;
    private bool _cancellationDispatchInProgress;
    private bool _resourcesDisposed;
    private int _resourceDisposeCountForTesting;
    private bool _detachedObserved;
    private Func<CancellationToken, ValueTask>? _beforeFlushForTesting;
    private Func<CancellationToken, ValueTask>? _beforeReplaceForTesting;
    private Func<CancellationToken, ValueTask>? _afterReplacePermitForTesting;
    private Func<ValueTask>? _afterExportForTesting;
    private int _lastExportPresentationControlCountForTesting = -1;
    private int _firstBuiltExportPresentationControlCountForTesting = -1;
    private bool _replacePermitHeld;
    private int? _maxFileBytesForTesting;

    internal LabelTraceWriter(LabelPathDiagnosticCollector collector, string path)
    {
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("Trace path must be an absolute path.", nameof(path));
        }

        _path = Path.GetFullPath(path);
        _pump = Task.Run(PumpAsync);
        _ = _pump.ContinueWith(
            _ => DisposeResourcesAfterPump(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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

    internal (long Baseline, long Comparison)? LastCommittedPairForTesting
    {
        get { lock (_gate) return _lastReportPair; }
    }

    internal string StateForTesting
    {
        get { lock (_gate) return _state.ToString(); }
    }

    internal bool DetachedObservedForTesting
    {
        get { lock (_gate) return _detachedObserved; }
    }

    internal int ResourcesDisposedCountForTesting =>
        Volatile.Read(ref _resourceDisposeCountForTesting);

    internal int LastExportPresentationControlCountForTesting
    {
        get { lock (_gate) return _lastExportPresentationControlCountForTesting; }
    }

    internal int FirstBuiltExportPresentationControlCountForTesting
    {
        get { lock (_gate) return _firstBuiltExportPresentationControlCountForTesting; }
    }

    private async Task PumpAsync()
    {
        _pumpContext.Value = true;
        try
        {
            while (true)
            {
                if (_collector.TryDequeueExportWake(out _))
                {
                    await WriteSnapshotAsync(
                        _lifetime.Token,
                        _maxFileBytesForTesting ?? MaxFileBytes).ConfigureAwait(false);
                    continue;
                }

                if (_collector.IsRetired)
                {
                    await WriteSnapshotAsync(
                        _lifetime.Token,
                        _maxFileBytesForTesting ?? MaxFileBytes).ConfigureAwait(false);
                    break;
                }

                await _collector.WaitForCompletedAsync(_lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Close deadline cancellation is a normal detached completion.
        }
        catch (Exception exception)
        {
            CaptureFault(exception);
        }
        finally
        {
            _pumpContext.Value = false;
            _closeSignal.TrySetResult();
            lock (_gate) _state = WriterState.Completed;
            DisposeResourcesAfterPump();
        }
    }

    private async Task WriteSnapshotAsync(
        CancellationToken cancellationToken,
        int maxFileBytes = MaxFileBytes)
    {
        LabelPathDiagnosticExport export;
        TraceLine[] lines;
        (long Baseline, long Comparison)? pair;
        bool reportIncluded;
        try
        {
            export = _collector.GetExport();
            lock (_gate) _lastExportPresentationControlCountForTesting = export.PresentationControls.Count;
            if (_afterExportForTesting is { } afterExport)
            {
                await afterExport().ConfigureAwait(false);
            }
            lock (_gate)
            {
                if (export.ExportRevision <= _lastWrittenRevision) return;
            }

            (lines, pair, reportIncluded) = BuildTraceLines(export, maxFileBytes);
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Trace path has no directory.");
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(
                directory,
                string.Concat(".", Path.GetFileName(_path), ".", Guid.NewGuid().ToString("N"), ".tmp"));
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
                    foreach (var line in lines)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await writer.WriteLineAsync(line.Text.AsMemory(), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (_beforeFlushForTesting is { } beforeFlush)
                    {
                        await beforeFlush(cancellationToken).ConfigureAwait(false);
                    }

                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (_beforeReplaceForTesting is { } beforeReplace)
                {
                    await beforeReplace(cancellationToken).ConfigureAwait(false);
                }

                if (!TryAcquireReplacePermit(cancellationToken))
                {
                    return;
                }

                try
                {
                    if (_afterReplacePermitForTesting is { } afterPermit)
                    {
                        // The permit is the linearization point.  A hook
                        // after it must not cancel the already-authorized
                        // move from the outside.
                        await afterPermit(CancellationToken.None).ConfigureAwait(false);
                    }

                    File.Move(temporary, _path, overwrite: true);
                    lock (_gate)
                    {
                        _lastWrittenRevision = export.ExportRevision;
                        if (reportIncluded && pair is { } committedPair)
                        {
                            _lastReportPair = committedPair;
                            _lastReportRevision = export.ExportRevision;
                        }
                    }
                }
                finally
                {
                    ReleaseReplacePermit();
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch (Exception cleanupException)
                {
                    CaptureFault(cleanupException);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Close cancellation is a normal detached completion.
        }
        catch (Exception exception)
        {
            CaptureFault(exception);
        }
    }

    private (TraceLine[] Lines, (long Baseline, long Comparison)? Pair, bool ReportIncluded)
        BuildTraceLines(LabelPathDiagnosticExport export, int maxFileBytes = MaxFileBytes)
    {
        var events = new List<TraceLine>();
        var snapshots = export.PresentationFrameBundles
            .Select(static bundle => (Kind: 0, Snapshot: bundle.PresentationSnapshot))
            .Concat(export.CompletedUiLifecycleRecords.Select(static snapshot => (Kind: 1, Snapshot: snapshot)))
            .Concat(export.RetiredUiLifecycleRecords.Select(static snapshot => (Kind: 2, Snapshot: snapshot)))
            .OrderBy(static item => item.Snapshot.Sequence)
            .ThenBy(static item => item.Kind)
            .ToArray();
        foreach (var item in snapshots)
        {
            foreach (var @event in item.Snapshot.Events.OrderBy(static value => value.Sequence))
            {
                events.Add(new TraceLine(
                    TraceLineKind.Event,
                    Serialize(new
                    {
                        recordType = "event",
                        snapshot = item.Snapshot.Sequence,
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
                        truncated = item.Snapshot.TruncatedEventCount,
                        droppedIdentities = item.Snapshot.DroppedIdentityCount,
                        droppedStringBytes = item.Snapshot.DroppedStringBytes,
                        presentationTerminal = item.Snapshot.TerminalReason.ToString(),
                    })));
            }
        }

        var tail = new List<TraceLine>();
        var presentationControlCount = 0;
        foreach (var control in export.PresentationControls)
        {
            presentationControlCount++;
            tail.Add(new TraceLine(
                TraceLineKind.PresentationControl,
                Serialize(new
                {
                    recordType = "presentationControl",
                    reason = control.Reason.ToString(),
                    hostingFrame = control.HostingFrame?.ToString(),
                    count = control.Count,
                })));
        }
        Interlocked.CompareExchange(
            ref _firstBuiltExportPresentationControlCountForTesting,
            presentationControlCount,
            -1);

        tail.Add(new TraceLine(
            TraceLineKind.ControlState,
            Serialize(new
            {
                recordType = "presentationControlState",
                exportRevision = export.ExportRevision,
                control = export.PresentationControlState,
            })));
        tail.Add(new TraceLine(
            TraceLineKind.ControlState,
            Serialize(new
            {
                recordType = "uiControlState",
                exportRevision = export.ExportRevision,
                export.InconclusiveTruncated,
                control = export.UiControlState,
            })));

        var pairBundles = export.PresentationFrameBundles.TakeLast(2).ToArray();
        (long Baseline, long Comparison)? pair = pairBundles.Length == 2
            ? (pairBundles[0].SnapshotSequence, pairBundles[1].SnapshotSequence)
            : null;
        lock (_gate) _lastObservedPair = pair;

        if (pairBundles.Length == 2)
        {
            bool shouldReport;
            lock (_gate)
            {
                shouldReport = _lastReportPair != pair
                    || _lastReportRevision != export.ExportRevision;
            }

            if (shouldReport)
            {
                var report = LabelPathDivergenceComparer.Compare(pairBundles[0], pairBundles[1]);
                tail.Add(new TraceLine(
                    TraceLineKind.FirstDivergence,
                    Serialize(new
                    {
                        recordType = "firstDivergence",
                        baselineHostingFrame = report.BaselineHostingFrame is { } baselineFrame
                            ? LabelPathDivergenceComparer.CanonicalIdentity(baselineFrame)
                            : null,
                        comparisonHostingFrame = report.ComparisonHostingFrame is { } comparisonFrame
                            ? LabelPathDivergenceComparer.CanonicalIdentity(comparisonFrame)
                            : null,
                        baselineHostingFrameKey = report.BaselineHostingFrameKey,
                        comparisonHostingFrameKey = report.ComparisonHostingFrameKey,
                        comparisonCameraDigest = report.ComparisonCameraDigest,
                        earliestDivergentStage = report.EarliestDivergentStage?.ToString(),
                        scopeIdentity = report.ScopeIdentity,
                        scopeIdentityKey = report.ScopeIdentityKey,
                        baselineScopeIdentityKey = report.BaselineScopeIdentityKey,
                        comparisonScopeIdentityKey = report.ComparisonScopeIdentityKey,
                        selectedLocus = report.SelectedLocus,
                        labelIdentity = report.LabelIdentity is { } label
                            ? LabelPathDivergenceComparer.CanonicalIdentity(label)
                            : null,
                        labelIdentityKey = report.LabelIdentityKey,
                        baselineLabelIdentityKey = report.BaselineLabelIdentityKey,
                        comparisonLabelIdentityKey = report.ComparisonLabelIdentityKey,
                        baselineOutcome = report.BaselineOutcome?.ToString(),
                        comparisonOutcome = report.ComparisonOutcome?.ToString(),
                        baselineReason = report.BaselineReason?.ToString(),
                        comparisonReason = report.ComparisonReason?.ToString(),
                        baselineUnmatchedCount = report.BaselineUnmatchedCount,
                        comparisonUnmatchedCount = report.ComparisonUnmatchedCount,
                        expectedTerminalReason = report.ExpectedTerminalReason?.ToString(),
                        upstreamStagesEqual = report.UpstreamStagesEqual,
                        inconclusiveTruncated = report.InconclusiveTruncated,
                        baselineDroppedIdentities = report.BaselineDroppedIdentities,
                        comparisonDroppedIdentities = report.ComparisonDroppedIdentities,
                        baselineDroppedStringBytes = report.BaselineDroppedStringBytes,
                        comparisonDroppedStringBytes = report.ComparisonDroppedStringBytes,
                    })));
            }
        }

        var all = events.Concat(tail).ToArray();
        if (all.Sum(static line => (long)line.ByteCount) <= maxFileBytes)
        {
            return (all, pair, pairBundles.Length == 2
                && tail.Any(static line => line.Kind == TraceLineKind.FirstDivergence));
        }

        var selected = new List<TraceLine>();
        var tailBytes = tail.Sum(static line => (long)line.ByteCount);
        var selectedEventCount = 0;
        if (tailBytes + MarkerReserveBytes <= maxFileBytes)
        {
            var available = maxFileBytes - tailBytes - MarkerReserveBytes;
            foreach (var line in events)
            {
                if (line.ByteCount > available) break;
                selected.Add(line);
                selectedEventCount++;
                available -= line.ByteCount;
            }

            selected.AddRange(tail);
        }

        var omitted = selected.Count == 0
            ? all
            : events.Skip(selectedEventCount).ToArray();
        var marker = BuildTruncationMarker(export, omitted, maxFileBytes);
        if (selected.Sum(static line => (long)line.ByteCount) + marker.ByteCount > maxFileBytes)
        {
            marker = BuildTruncationMarker(export, all, maxFileBytes);
            selected.Clear();
        }

        selected.Add(marker);
        return (
            selected.ToArray(),
            pair,
            selected.Any(static line => line.Kind == TraceLineKind.FirstDivergence));
    }

    private static TraceLine BuildTruncationMarker(
        LabelPathDiagnosticExport export,
        IReadOnlyList<TraceLine> omitted,
        int maxFileBytes)
    {
        static long Count(IReadOnlyList<TraceLine> lines, TraceLineKind kind) =>
            lines.LongCount(line => line.Kind == kind);
        var text = Serialize(new
        {
            recordType = "traceTruncation",
            maxFileBytes,
            exportRevision = export.ExportRevision,
            inconclusiveTruncated = true,
            omittedEventRecords = Count(omitted, TraceLineKind.Event),
            omittedPresentationControlRecords = Count(omitted, TraceLineKind.PresentationControl),
            omittedControlStateRecords = Count(omitted, TraceLineKind.ControlState),
            firstDivergenceOmitted = omitted.Any(static line => line.Kind == TraceLineKind.FirstDivergence),
            omittedUtf8Bytes = omitted.Sum(static line => (long)line.ByteCount),
        });
        var marker = new TraceLine(TraceLineKind.Truncation, text);
        if (marker.ByteCount <= maxFileBytes)
        {
            return marker;
        }

        var minimal = new TraceLine(
            TraceLineKind.Truncation,
            Serialize(new
            {
                recordType = "traceTruncation",
                maxFileBytes,
                inconclusiveTruncated = true,
                minimalMarker = true,
            }));
        return minimal.ByteCount <= maxFileBytes
            ? minimal
            : new TraceLine(TraceLineKind.Truncation, "{\"recordType\":\"traceTruncation\"}");
    }

    private async Task CloseCoreAsync()
    {
        await Task.Yield();
        try
        {
            await _pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (RequestCancellationForDeadline())
            {
                _ = _pump.ContinueWith(
                    task =>
                    {
                        _ = task.Exception;
                        DisposeResourcesAfterPump();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        finally
        {
            DisposeResourcesAfterPump();
        }
    }

    private bool TryAcquireReplacePermit(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_cancelRequested || cancellationToken.IsCancellationRequested || _replacePermitHeld)
            {
                return false;
            }

            _replacePermitHeld = true;
            return true;
        }
    }

    private void ReleaseReplacePermit()
    {
        lock (_gate) _replacePermitHeld = false;
    }

    private bool RequestCancellationForDeadline()
    {
        lock (_gate)
        {
            if (_cancelRequested || _state == WriterState.Completed)
            {
                return false;
            }

            _cancelRequested = true;
            _cancellationDispatchInProgress = true;
            _detachedObserved = true;
            _state = WriterState.DetachedObserved;
        }

        try
        {
            _lifetime.Cancel(throwOnFirstException: false);
        }
        catch (Exception exception)
        {
            CaptureFault(exception);
        }
        finally
        {
            lock (_gate) _cancellationDispatchInProgress = false;
            DisposeResourcesAfterPump();
        }

        return true;
    }

    private void RequestCancellation()
    {
        lock (_gate)
        {
            if (_cancelRequested || _state == WriterState.Completed) return;
            _cancelRequested = true;
            _cancellationDispatchInProgress = true;
            _state = WriterState.CancellationRequested;
        }

        try
        {
            _lifetime.Cancel(throwOnFirstException: false);
        }
        catch (Exception exception)
        {
            CaptureFault(exception);
        }
        finally
        {
            lock (_gate) _cancellationDispatchInProgress = false;
            DisposeResourcesAfterPump();
        }
    }

    private void DisposeResourcesAfterPump()
    {
        lock (_gate)
        {
            if (_resourcesDisposed || _cancellationDispatchInProgress || !_pump.IsCompleted) return;
            _resourcesDisposed = true;
            _resourceDisposeCountForTesting++;
        }

        try
        {
            _lifetime.Dispose();
        }
        catch (Exception exception)
        {
            CaptureFault(exception);
        }
    }

    private void CaptureFault(Exception exception)
    {
        if (exception is OperationCanceledException && _lifetime.IsCancellationRequested) return;
        lock (_gate) _firstFault ??= exception;
    }

    internal void SetIoHooksForTesting(
        Func<CancellationToken, ValueTask>? beforeFlush,
        Func<CancellationToken, ValueTask>? beforeReplace)
    {
        _beforeFlushForTesting = beforeFlush;
        _beforeReplaceForTesting = beforeReplace;
    }

    internal void SetReplaceHooksForTesting(
        Func<CancellationToken, ValueTask>? afterReplacePermit,
        Func<ValueTask>? afterExport)
    {
        _afterReplacePermitForTesting = afterReplacePermit;
        _afterExportForTesting = afterExport;
    }

    internal void RequestCancellationForTesting() => RequestCancellation();

    internal void SetMaxFileBytesForTesting(int maxFileBytes)
    {
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        _maxFileBytesForTesting = maxFileBytes;
    }

    internal IReadOnlyList<string> BuildTraceLinesForTesting(int maxFileBytes)
    {
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        var (lines, _, _) = BuildTraceLines(_collector.GetExport(), maxFileBytes);
        return lines.Select(static line => line.Text).ToArray();
    }

    internal bool BuildTraceReportIncludedForTesting(int maxFileBytes)
    {
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        return BuildTraceLines(_collector.GetExport(), maxFileBytes).ReportIncluded;
    }

    internal CancellationTokenRegistration RegisterCancellationCallbackForTesting(Action callback) =>
        _lifetime.Token.Register(callback);

    public ValueTask DisposeAsync()
    {
        Task task;
        bool start;
        var reentrant = _pumpContext.Value;
        lock (_gate)
        {
            start = false;
            if (_disposeTask is null)
            {
                _state = WriterState.ClosingDrain;
                _disposeTask = CloseCoreAsync();
                start = true;
            }

            task = _disposeTask;
        }

        if (start) _closeSignal.TrySetResult();
        return reentrant ? ValueTask.CompletedTask : new ValueTask(task);
    }

    private enum WriterState
    {
        Active,
        ClosingDrain,
        CancellationRequested,
        DetachedObserved,
        Completed,
    }

    private enum TraceLineKind
    {
        Event,
        PresentationControl,
        ControlState,
        FirstDivergence,
        Truncation,
    }

    private sealed record TraceLine(TraceLineKind Kind, string Text)
    {
        internal int ByteCount { get; } = Encoding.UTF8.GetByteCount(Text) + 1;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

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
    internal int LastExportPresentationControlCountForTesting =>
        _writer.LastExportPresentationControlCountForTesting;
    internal int FirstBuiltExportPresentationControlCountForTesting =>
        _writer.FirstBuiltExportPresentationControlCountForTesting;
    internal int PendingWriterSnapshotCount => _collector.PendingWriterSnapshotCount;
    internal long DroppedFrameCount => _collector.DroppedFrameCount;
    internal int CompletedSnapshotCount => _collector.CompletedSnapshotCount;
    internal (long Baseline, long Comparison)? LastObservedPairForTesting =>
        _writer.LastObservedPairForTesting;
    internal (long Baseline, long Comparison)? LastCommittedPairForTesting =>
        _writer.LastCommittedPairForTesting;
    internal string StateForTesting => _writer.StateForTesting;
    internal bool DetachedObservedForTesting => _writer.DetachedObservedForTesting;

    internal int ResourcesDisposedCountForTesting =>
        _writer.ResourcesDisposedCountForTesting;

    internal ValueTask DisposeWriterForTesting() => _writer.DisposeAsync();

    internal void SetIoHooksForTesting(
        Func<CancellationToken, ValueTask>? beforeFlush,
        Func<CancellationToken, ValueTask>? beforeReplace) =>
        _writer.SetIoHooksForTesting(beforeFlush, beforeReplace);

    internal void SetReplaceHooksForTesting(
        Func<CancellationToken, ValueTask>? afterReplacePermit,
        Func<ValueTask>? afterExport) =>
        _writer.SetReplaceHooksForTesting(afterReplacePermit, afterExport);

    internal void RequestCancellationForTesting() => _writer.RequestCancellationForTesting();

    internal void SetMaxFileBytesForTesting(int maxFileBytes) =>
        _writer.SetMaxFileBytesForTesting(maxFileBytes);

    internal IReadOnlyList<string> BuildTraceLinesForTesting(int maxFileBytes) =>
        _writer.BuildTraceLinesForTesting(maxFileBytes);

    internal bool BuildTraceReportIncludedForTesting(int maxFileBytes) =>
        _writer.BuildTraceReportIncludedForTesting(maxFileBytes);

    internal CancellationTokenRegistration RegisterCancellationCallbackForTesting(Action callback) =>
        _writer.RegisterCancellationCallbackForTesting(callback);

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

    internal void PublishLarge(long sequence, int eventCount = 16_384)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        var frame = HostingFrameId.Create(sequence, sequence, sequence, viewport);
        using var scope = _collector.BeginPresentation(frame);
        var detail = new string('界', 256);
        for (var index = 0; index < eventCount; index++)
        {
            _collector.RecordFrame(
                frame,
                LabelDiagnosticOutcome.Accepted,
                LabelDiagnosticReason.CommandBuilt,
                count: index,
                detail: detail);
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
