using System.Text;
using System.Text.Json;
using Mosaica.Demo.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class LabelTraceWriterTests
{
    [Fact]
    public async Task WriterSerializesFlushesAndAtomicallyReplacesJsonl()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "labels.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "serialize/flush/replace");
            await session.DisposeAsync();
            await session.DisposeAsync();

            Assert.Null(session.FirstFault);
            Assert.True(File.Exists(path));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.NotEmpty(bytes);
            var lines = Encoding.UTF8.GetString(bytes)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.NotEmpty(lines);
            using var document = JsonDocument.Parse(lines[0]);
            Assert.Equal("CommandBuilt", document.RootElement.GetProperty("reason").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCloseRaceIsBoundedAndIoFaultStaysOnConsumerSide()
    {
        var directory = CreateDirectory();
        var targetDirectory = Path.Combine(directory, "target.jsonl");
        Directory.CreateDirectory(targetDirectory);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(targetDirectory);
            session.Publish(1, "force-replace-fault");
            await Task.Delay(100);
            var producer = Task.Run(() =>
            {
                for (var index = 0; index < 64; index++)
                {
                    session.Publish(index + 1, "close-race");
                }
            });
            var close = session.DisposeAsync().AsTask();
            await Task.WhenAll(producer, close).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(session.FirstFault);
            session.RetireCollector();
            Assert.True(session.CompletedSnapshotCount <= 8);
            Assert.True(session.PendingWriterSnapshotCount <= 2);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterReplaceFaultDoesNotConsumeComparisonPair()
    {
        var directory = CreateDirectory();
        var targetDirectory = Path.Combine(directory, "target.jsonl");
        Directory.CreateDirectory(targetDirectory);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(targetDirectory);
            session.Publish(1, "pair-baseline");
            session.PublishDivergent(2, "pair-comparison");
            await session.DisposeAsync();

            Assert.NotNull(session.FirstFault);
            Assert.Null(session.LastCommittedPairForTesting);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterPublishesBoundedLatestWindowWithoutRenderFaultPropagation()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "latest.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            for (var index = 0; index < 32; index++)
            {
                session.Publish(index + 1, "latest-window");
            }

            Assert.True(session.PendingWriterSnapshotCount <= 2);
            Assert.True(session.CompletedSnapshotCount <= 8);
            await session.DisposeAsync();
            Assert.Null(session.FirstFault);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterExportsUiLifecycleButNotPreparationOnlyRecords()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "ui.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishUi();
            await session.DisposeAsync();

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("D10Ui", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterExportsPresentationControlRecords()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "control.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishPresentationControl();
            await session.DisposeAsync();

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("presentationControl", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterWakesForControlRevisionBeforeCollectorRetire()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "control-wake.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishPresentationControl();

            var observed = false;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (File.Exists(path)
                    && (await File.ReadAllTextAsync(path)).Contains(
                        "presentationControl",
                        StringComparison.Ordinal))
                {
                    observed = true;
                    break;
                }

                await Task.Delay(10);
            }

            Assert.True(observed, "ExportRevision control wake was not consumed before collector retirement.");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterComparisonPairUsesOnlyPresentationBundles()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "pair.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "baseline");
            session.PublishUi(9);
            session.PublishPresentationControl();
            session.PublishDivergent(2, "comparison");
            await session.DisposeAsync();

            Assert.Equal((1L, 3L), session.LastObservedPairForTesting);
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("\"recordType\":\"firstDivergence\"", text, StringComparison.Ordinal);
            Assert.Contains("\"earliestDivergentStage\":\"D8Command\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterReportEmitsCollisionFreeMachineIdentityKeys()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "identity-keys.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "baseline");
            session.PublishDivergent(2, "comparison");
            await session.DisposeAsync();

            var reportLine = (await File.ReadAllLinesAsync(path))
                .Single(line => line.Contains("\"recordType\":\"firstDivergence\"", StringComparison.Ordinal));
            using var report = JsonDocument.Parse(reportLine);
            Assert.True(report.RootElement.TryGetProperty("scopeIdentityKey", out _));
            Assert.True(report.RootElement.TryGetProperty("baselineHostingFrameKey", out var baselineKey));
            Assert.True(report.RootElement.TryGetProperty("comparisonHostingFrameKey", out var comparisonKey));
            Assert.NotEqual(baselineKey.GetString(), comparisonKey.GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterUsesUtf8ByteBudgetAndLeavesExactlyOneTruncationMarker()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "bounded.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishLarge(1);
            session.PublishLarge(2);
            session.PublishLarge(3);
            session.PublishLarge(4);
            session.PublishLarge(5);
            session.PublishLarge(6);
            session.PublishLarge(7);
            session.PublishLarge(8);
            await session.DisposeAsync();

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(bytes.Length <= LabelTraceWriter.MaxFileBytes);
            Assert.DoesNotContain((byte)'\r', bytes);
            var lines = Encoding.UTF8.GetString(bytes)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var markers = lines
                .Where(line => line.Contains("\"recordType\":\"traceTruncation\"", StringComparison.Ordinal))
                .ToArray();
            Assert.Single(markers);
            Assert.Equal(markers[0], lines[^1]);
            var eventIndex = Array.FindIndex(lines, line => line.Contains("\"recordType\":\"event\"", StringComparison.Ordinal));
            var presentationStateIndex = Array.FindIndex(lines, line => line.Contains("\"recordType\":\"presentationControlState\"", StringComparison.Ordinal));
            var uiStateIndex = Array.FindIndex(lines, line => line.Contains("\"recordType\":\"uiControlState\"", StringComparison.Ordinal));
            var divergenceIndex = Array.FindIndex(lines, line => line.Contains("\"recordType\":\"firstDivergence\"", StringComparison.Ordinal));
            Assert.True(eventIndex >= 0);
            Assert.True(presentationStateIndex > eventIndex);
            Assert.True(uiStateIndex > presentationStateIndex);
            Assert.True(divergenceIndex > uiStateIndex);
            using var marker = JsonDocument.Parse(markers[0]);
            Assert.True(marker.RootElement.GetProperty("inconclusiveTruncated").GetBoolean());
            Assert.True(marker.RootElement.GetProperty("omittedEventRecords").GetInt64() > 0);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterDeadlineCancelsInFlightFlushWithoutFirstFault()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "deadline.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishLarge(1, 2048);
            session.SetIoHooksForTesting(
                static async token =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                },
                null);

            var first = session.DisposeAsync().AsTask();
            var second = session.DisposeAsync().AsTask();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal("Completed", session.StateForTesting);
            Assert.True(session.DetachedObservedForTesting);
            Assert.Null(session.FirstFault);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterDoubleDisposeSharesTheSameCompletionTask()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "shared-dispose.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "shared dispose");
            var first = session.DisposeWriterForTesting().AsTask();
            var second = session.DisposeWriterForTesting().AsTask();
            Assert.Same(first, second);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCancellationCallbackFaultIsCapturedWithoutBreakingClose()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "cancel-fault.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.PublishLarge(1, 2048);
            session.SetIoHooksForTesting(
                static async token => await Task.Delay(Timeout.InfiniteTimeSpan, token),
                null);
            using var registration = session.RegisterCancellationCallbackForTesting(
                static () => throw new InvalidOperationException("cancel callback"));

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.NotNull(session.FirstFault);
            Assert.Equal("Completed", session.StateForTesting);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterDeadlineLinearizesDetachedBeforeBlockingCancelCallbackAndPumpCompletion()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "deadline-state-race.jsonl");
        var flushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pumpRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetIoHooksForTesting(
                async _ =>
                {
                    flushEntered.TrySetResult();
                    await pumpRelease.Task.ConfigureAwait(false);
                },
                null);
            session.Publish(1, "deadline state race");
            await flushEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using var blockingRegistration = session.RegisterCancellationCallbackForTesting(
                () =>
                {
                    Interlocked.Increment(ref callbackCount);
                    pumpRelease.TrySetResult();
                    callbackEntered.TrySetResult();
                    releaseCallback.Task.GetAwaiter().GetResult();
                });

            var close = session.DisposeWriterForTesting().AsTask();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var completion = session.Completion;
            var completed = await Task.WhenAny(completion, Task.Delay(TimeSpan.FromSeconds(3)));
            var stateBeforeRelease = session.StateForTesting;
            var detachedBeforeRelease = session.DetachedObservedForTesting;
            Assert.Equal(1, Volatile.Read(ref callbackCount));

            releaseCallback.TrySetResult();
            await close.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Same(completion, completed);
            Assert.Equal("Completed", stateBeforeRelease);
            Assert.True(detachedBeforeRelease);
            Assert.Equal("Completed", session.StateForTesting);
            Assert.Equal(1, session.ResourcesDisposedCountForTesting);
        }
        finally
        {
            releaseCallback.TrySetResult();
            pumpRelease.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCloseCancellationOceIsNotAWriterFault()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "close-oce.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            await session.DisposeWriterForTesting().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Null(session.FirstFault);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterDoesNotLateReplaceAfterDeadlineCancellation()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "late-replace.jsonl");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var oldSession = LabelTraceWriterTestSession.Create(path);
            oldSession.SetIoHooksForTesting(
                null,
                _ =>
                {
                    entered.TrySetResult();
                    return new ValueTask(release.Task);
                });
            oldSession.Publish(1, "old owner");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await oldSession.DisposeWriterForTesting().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

            await File.WriteAllTextAsync(path, "new owner sentinel\n", new UTF8Encoding(false));
            var newText = await File.ReadAllTextAsync(path);
            Assert.Contains("new owner", newText, StringComparison.Ordinal);
            release.TrySetResult();
            await oldSession.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            var finalText = await File.ReadAllTextAsync(path);
            Assert.Contains("new owner", finalText, StringComparison.Ordinal);
            Assert.DoesNotContain("old owner", finalText, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCancelFirstPermitSkipsLateReplace()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "cancel-first.jsonl");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetIoHooksForTesting(
                null,
                _ =>
                {
                    entered.TrySetResult();
                    return new ValueTask(release.Task);
                });
            session.Publish(1, "cancel-first old owner");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.RequestCancellationForTesting();
            await File.WriteAllTextAsync(path, "cancel-first new owner\n", new UTF8Encoding(false));
            release.TrySetResult();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(2));

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("cancel-first new owner", text, StringComparison.Ordinal);
            Assert.DoesNotContain("cancel-first old owner", text, StringComparison.Ordinal);
            Assert.Null(session.LastCommittedPairForTesting);
        }
        finally
        {
            release.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterPermitFirstMoveWinsAfterLaterCancellation()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "permit-first.jsonl");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetReplaceHooksForTesting(
                _ =>
                {
                    entered.TrySetResult();
                    return new ValueTask(release.Task);
                },
                null);
            session.Publish(1, "permit-first old owner");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await File.WriteAllTextAsync(path, "permit-first new owner\n", new UTF8Encoding(false));
            session.RequestCancellationForTesting();
            release.TrySetResult();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(2));

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("permit-first old owner", text, StringComparison.Ordinal);
            Assert.DoesNotContain("permit-first new owner", text, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterExportCapturesPresentationControlsWithTheSameImmutableRevision()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "export-controls.jsonl");
        var captured = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetReplaceHooksForTesting(
                null,
                async () =>
                {
                    if (Interlocked.Exchange(ref once, 1) != 0)
                    {
                        return;
                    }

                    captured.TrySetResult();
                    session.PublishPresentationControl();
                    await release.Task.ConfigureAwait(false);
                });
            session.Publish(1, "export baseline");
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, session.LastExportPresentationControlCountForTesting);
            release.TrySetResult();
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, session.FirstBuiltExportPresentationControlCountForTesting);

            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("presentationControl", text, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterBoundedPreviewUsesExactUtf8BoundaryAndMarkerAccounting()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "preview-boundary.jsonl");
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.Publish(1, "界界界");
            session.PublishDivergent(2, "差分界");
            await Task.Delay(100);

            var full = session.BuildTraceLinesForTesting(int.MaxValue);
            var fullBytes = full.Sum(line => Encoding.UTF8.GetByteCount(line) + 1);
            Assert.Contains(full, line => line.Contains("界", StringComparison.Ordinal));
            Assert.True(full.Sum(line => line.Length + 1) < fullBytes);

            var exact = session.BuildTraceLinesForTesting(fullBytes);
            Assert.DoesNotContain(exact, static line => line.Contains("traceTruncation", StringComparison.Ordinal));
            var plusOne = session.BuildTraceLinesForTesting(fullBytes + 1);
            Assert.DoesNotContain(plusOne, static line => line.Contains("traceTruncation", StringComparison.Ordinal));

            var below = session.BuildTraceLinesForTesting(fullBytes - 1);
            var belowMarkers = below
                .Where(static line => line.Contains("\"recordType\":\"traceTruncation\"", StringComparison.Ordinal))
                .ToArray();
            Assert.Single(belowMarkers);
            Assert.Equal(belowMarkers[0], below[^1]);

            var marker = JsonDocument.Parse(belowMarkers[0]);
            Assert.True(marker.RootElement.GetProperty("inconclusiveTruncated").GetBoolean());
            Assert.True(marker.RootElement.GetProperty("omittedEventRecords").GetInt64() > 0);
            Assert.True(marker.RootElement.GetProperty("omittedUtf8Bytes").GetInt64() > 0);
            Assert.True(session.BuildTraceReportIncludedForTesting(1024) == false);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterTruncationMarkerReportsExactRecordClassesAndMinimalFallback()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "exact-marker.jsonl");
        var exportEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exportHookOnce = 0;
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetMaxFileBytesForTesting(1024);
            session.SetReplaceHooksForTesting(
                null,
                async () =>
                {
                    if (Interlocked.Exchange(ref exportHookOnce, 1) == 0)
                    {
                        exportEntered.TrySetResult();
                        await releaseExport.Task.ConfigureAwait(false);
                    }
                });
            session.Publish(1, "baseline");
            await exportEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.PublishDivergent(2, "comparison");
            session.PublishPresentationControl();
            session.PublishUi(9);
            releaseExport.TrySetResult();

            var full = session.BuildTraceLinesForTesting(int.MaxValue);
            var fullBytes = full.Sum(line => Encoding.UTF8.GetByteCount(line) + 1);
            var bounded = session.BuildTraceLinesForTesting(1024);
            Assert.True(bounded.Sum(line => Encoding.UTF8.GetByteCount(line) + 1) <= 1024);
            Assert.Equal(1, bounded.Count(line => line.Contains("\"recordType\":\"traceTruncation\"", StringComparison.Ordinal)));
            Assert.Equal(bounded[^1], bounded.Single(line => line.Contains("\"recordType\":\"traceTruncation\"", StringComparison.Ordinal)));

            using var marker = JsonDocument.Parse(bounded[^1]);
            Assert.Equal(3, marker.RootElement.GetProperty("omittedEventRecords").GetInt64());
            Assert.Equal(1, marker.RootElement.GetProperty("omittedPresentationControlRecords").GetInt64());
            Assert.Equal(2, marker.RootElement.GetProperty("omittedControlStateRecords").GetInt64());
            Assert.True(marker.RootElement.GetProperty("firstDivergenceOmitted").GetBoolean());
            Assert.Equal(fullBytes, marker.RootElement.GetProperty("omittedUtf8Bytes").GetInt64());
            Assert.False(session.BuildTraceReportIncludedForTesting(1024));

            await session.DisposeAsync();
            Assert.Null(session.LastCommittedPairForTesting);

            var minimal = session.BuildTraceLinesForTesting(192);
            Assert.True(minimal.Sum(line => Encoding.UTF8.GetByteCount(line) + 1) <= 192);
            using var minimalMarker = JsonDocument.Parse(minimal[^1]);
            Assert.True(minimalMarker.RootElement.GetProperty("minimalMarker").GetBoolean());
            Assert.False(minimalMarker.RootElement.TryGetProperty("omittedEventRecords", out _));
        }
        finally
        {
            releaseExport.TrySetResult();
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task WriterCallbackCanReenterDisposeWithoutDeadlock()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "reentrant-dispose.jsonl");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var session = LabelTraceWriterTestSession.Create(path);
            session.SetIoHooksForTesting(
                token =>
                {
                    _ = session.DisposeWriterForTesting();
                    entered.TrySetResult();
                    return ValueTask.CompletedTask;
                },
                null);
            session.Publish(1, "reentrant dispose");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal("Completed", session.StateForTesting);
            Assert.Null(session.FirstFault);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task ResourceExchangeDrainsOldOwnerWithoutCrossWiringFinalRevision()
    {
        var directory = CreateDirectory();
        var oldPath = Path.Combine(directory, "old.jsonl");
        var newPath = Path.Combine(directory, "new.jsonl");
        try
        {
            await using var oldOwner = LabelTraceResourceOwnerTestHarness.Create(oldPath);
            await using var newOwner = LabelTraceResourceOwnerTestHarness.Create(newPath);
            oldOwner.Publish(1, "old-final-export");
            newOwner.Publish(2, "new-current-export");

            // The exchange closes only the old owner. Repeating the exchange
            // and disposing both owners must not duplicate either side.
            await oldOwner.ExchangeToAsync(newOwner);
            await oldOwner.ExchangeToAsync(newOwner);
            await newOwner.DisposeAsync();
            await newOwner.DisposeAsync();

            Assert.Equal(1, oldOwner.RetireCountForTesting);
            Assert.Equal(1, oldOwner.DrainCountForTesting);
            Assert.Equal(1, newOwner.RetireCountForTesting);
            Assert.Equal(1, newOwner.DrainCountForTesting);
            Assert.Null(oldOwner.FirstFault);
            Assert.Null(newOwner.FirstFault);

            var oldText = await File.ReadAllTextAsync(oldPath);
            var newText = await File.ReadAllTextAsync(newPath);
            Assert.Contains("old-final-export", oldText, StringComparison.Ordinal);
            Assert.DoesNotContain("old-final-export", newText, StringComparison.Ordinal);
            Assert.Contains("new-current-export", newText, StringComparison.Ordinal);
            Assert.DoesNotContain("new-current-export", oldText, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "mosaica-label-writer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch { }
    }
}
