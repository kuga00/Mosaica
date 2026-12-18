using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Mosaica.Demo.Avalonia;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleRawCaptureTests
{
    private static readonly SampleRawLedgerSnapshot EmptyLedger = new(
        0, null, 0, null, 0, null, null, false, 0);

    [Fact]
    public void DefaultBudgetsMatchTheApprovedJsonlLimits()
    {
        var limits = new SampleRawCaptureLimits();

        Assert.Equal(4_096, limits.MaxEvents);
        Assert.Equal(1_024, limits.MaxEventBytes);
        Assert.Equal(4_194_304, limits.MaxEventBytesTotal);
        Assert.Equal(4_096, limits.MaxHeaderBytes);
        Assert.Equal(4_096, limits.MaxFooterBytes);
        Assert.Equal(4_202_496, limits.MaxFileBytes);
    }

    [Fact]
    public void CreateNewRejectsAnExistingFileWithoutChangingItsContents()
    {
        using var files = CaptureFiles.Create();
        var original = Encoding.UTF8.GetBytes("existing bytes\n");
        File.WriteAllBytes(files.PathFor("existing.jsonl"), original);

        Assert.Throws<IOException>(() => new SampleRawCapture(files.PathFor("existing.jsonl"), 100));

        Assert.Equal(original, File.ReadAllBytes(files.PathFor("existing.jsonl")));
    }

    [Fact]
    public async Task CompletedReaderWritesVersionedJsonlWithOneValidFooter()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("complete.jsonl");
        var capture = files.OpenCapture(output, 100);
        capture.SetCollectionStartTick(110);
        capture.Record(Event("CameraCommitted", 115));
        capture.MarkStopped(120);

        var result = await capture.FinalizeForTestingAsync(
            Task.CompletedTask,
            () => EmptyLedger).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(File.Exists(capture.StagingPath));
        var text = File.ReadAllText(output, Encoding.UTF8);
        var lines = File.ReadAllLines(output, Encoding.UTF8);
        Assert.True(result.FileCompleted);
        Assert.True(result.IsValid);
        Assert.Null(result.InvalidReason);
        Assert.Equal(1, result.EventCount);
        Assert.Equal(0, result.RejectedEventCount);
        Assert.Equal(new[] { "header", "event", "footer" }, lines.Select(ReadType));
        Assert.DoesNotContain('\r', text);
        Assert.Equal(File.ReadAllBytes(output).LongLength, result.FileBytes);
        Assert.Equal(
            lines.Sum(line => Encoding.UTF8.GetByteCount(line) + 1L),
            result.FileBytes);

        using var header = JsonDocument.Parse(lines[0]);
        Assert.Equal(3, header.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(32, header.RootElement.GetProperty("runId").GetString()!.Length);
        Assert.True(header.RootElement.GetProperty("stopwatchFrequency").GetInt64() > 0);
        Assert.Equal(100, header.RootElement.GetProperty("runStartTick").GetInt64());
        Assert.Equal(110, header.RootElement.GetProperty("collectionStartTick").GetInt64());

        using var eventRecord = JsonDocument.Parse(lines[1]);
        Assert.Equal(3, eventRecord.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, eventRecord.RootElement.GetProperty("renderTiming").ValueKind);
        Assert.Equal("CameraCommitted", eventRecord.RootElement.GetProperty("kind").GetString());
        Assert.Equal(115, eventRecord.RootElement.GetProperty("tick").GetInt64());
        Assert.Equal(17, eventRecord.RootElement.GetProperty("requestSequence").GetInt64());
        Assert.Equal(135.5, eventRecord.RootElement.GetProperty("longitude").GetDouble());
        Assert.Equal(34.7, eventRecord.RootElement.GetProperty("latitude").GetDouble());
        Assert.Equal(7.25, eventRecord.RootElement.GetProperty("zoom").GetDouble());
        Assert.Equal(1280, eventRecord.RootElement.GetProperty("viewportWidth").GetDouble());
        Assert.Equal(720, eventRecord.RootElement.GetProperty("viewportHeight").GetDouble());
        Assert.Equal(1.5, eventRecord.RootElement.GetProperty("deviceScale").GetDouble());
        Assert.Equal(2, eventRecord.RootElement.GetProperty("generation").GetInt64());
        Assert.Equal(3, eventRecord.RootElement.GetProperty("submissionRevision").GetInt64());
        Assert.Equal(4, eventRecord.RootElement.GetProperty("presentationRevision").GetInt64());
        Assert.Equal("camera-digest", eventRecord.RootElement.GetProperty("frameCameraDigest").GetString());
        Assert.Equal("viewport-digest", eventRecord.RootElement.GetProperty("frameViewportDigest").GetString());

        using var footer = JsonDocument.Parse(lines[2]);
        Assert.Equal(3, footer.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(120, footer.RootElement.GetProperty("stopTick").GetInt64());
        Assert.Equal(1, footer.RootElement.GetProperty("savedEventCount").GetInt32());
        Assert.Equal(0, footer.RootElement.GetProperty("rejectedEventCount").GetInt64());
        Assert.True(footer.RootElement.GetProperty("valid").GetBoolean());
        Assert.True(result.FileBytes <= new SampleRawCaptureLimits().MaxFileBytes);
        Assert.DoesNotContain(files.DirectoryPath, text, StringComparison.Ordinal);
        using var footerObserved = JsonDocument.Parse(lines[2]);
        Assert.True(footerObserved.RootElement.GetProperty("readerCompletionObservedTick").GetInt64() > 0);
        Assert.False(footerObserved.RootElement.TryGetProperty("collectionEndTick", out _));
    }

    [Fact]
    public async Task FooterContainsEveryLedgerFieldButOnlySanitizedExceptionTypes()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("ledger.jsonl");
        var capture = files.OpenCapture(output, 100);
        capture.SetCollectionStartTick(110);
        capture.MarkStopped(120);
        var ledger = new SampleRawLedgerSnapshot(
            4,
            "Capacity",
            2,
            "System.InvalidOperationException",
            3,
            "System.IO.IOException",
            "System.Exception",
            true,
            5);

        var result = await capture.FinalizeForTestingAsync(Task.CompletedTask, () => ledger)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(File.Exists(output));
        var lines = File.ReadAllLines(capture.StagingPath, Encoding.UTF8);
        Assert.Equal(new[] { "header", "footer" }, lines.Select(ReadType));
        Assert.False(result.FileCompleted);
        Assert.False(result.IsValid);
        Assert.Equal("collector-invalid", result.InvalidReason);
        using var footer = JsonDocument.Parse(lines[^1]);
        var payload = footer.RootElement;
        Assert.Equal(4, payload.GetProperty("droppedEventCount").GetInt64());
        Assert.Equal("Capacity", payload.GetProperty("firstDropReason").GetString());
        Assert.Equal(2, payload.GetProperty("sinkFailureCount").GetInt64());
        Assert.Equal("System.InvalidOperationException", payload.GetProperty("firstSinkExceptionType").GetString());
        Assert.Equal(3, payload.GetProperty("producerFailureCount").GetInt64());
        Assert.Equal("System.IO.IOException", payload.GetProperty("firstProducerExceptionType").GetString());
        Assert.Equal("System.Exception", payload.GetProperty("readerExceptionType").GetString());
        Assert.True(payload.GetProperty("drainTimedOut").GetBoolean());
        Assert.Equal(5, payload.GetProperty("requestCorrelationLossCount").GetInt64());
        Assert.DoesNotContain("message", File.ReadAllText(capture.StagingPath, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EventCountAndTotalByteBudgetsAcceptTheBoundaryAndRejectPlusOne()
    {
        using var files = CaptureFiles.Create();
        var value = Event("CameraCommitted", 115);
        var lineBytes = SampleRawCapture.SerializeEvent(value).Length;

        var countOutput = files.PathFor("count-boundary.jsonl");
        var countCapture = files.OpenCapture(
            countOutput,
            100,
            new SampleRawCaptureLimits(MaxEvents: 2));
        countCapture.Record(value);
        countCapture.Record(value);
        countCapture.Record(value);
        var countAccepted = countCapture.EventCount;
        var countRejected = countCapture.RejectedEventCount;
        var countResult = await CompleteAsync(countCapture);
        Assert.Equal(2, countAccepted);
        Assert.Equal(1, countRejected);
        Assert.False(countResult.IsValid);
        Assert.Equal("event-limit", countResult.InvalidReason);
        Assert.Equal(2, countResult.EventCount);
        Assert.Equal(1, countResult.RejectedEventCount);

        var totalOutput = files.PathFor("total-boundary.jsonl");
        var totalCapture = files.OpenCapture(
            totalOutput,
            100,
            new SampleRawCaptureLimits(MaxEvents: 3, MaxEventBytesTotal: 2 * lineBytes));
        totalCapture.Record(value);
        totalCapture.Record(value);
        totalCapture.Record(value);
        var totalAccepted = totalCapture.EventCount;
        var totalRejected = totalCapture.RejectedEventCount;
        var totalResult = await CompleteAsync(totalCapture);
        Assert.Equal(2, totalAccepted);
        Assert.Equal(1, totalRejected);
        Assert.False(totalResult.IsValid);
        Assert.Equal("event-limit", totalResult.InvalidReason);
        Assert.Equal(2, totalResult.EventCount);
        Assert.Equal(1, totalResult.RejectedEventCount);
        Assert.False(File.Exists(totalOutput));
        Assert.Equal(File.ReadAllBytes(totalCapture.StagingPath).LongLength, totalResult.FileBytes);
        Assert.True(totalResult.FileBytes <= new SampleRawCaptureLimits(MaxEvents: 3, MaxEventBytesTotal: 2 * lineBytes).MaxFileBytes);
        Assert.Equal(
            File.ReadAllLines(totalCapture.StagingPath, Encoding.UTF8).Sum(line => Encoding.UTF8.GetByteCount(line) + 1L),
            totalResult.FileBytes);
    }

    [Fact]
    public async Task EventLineLimitIncludesJsonlNewlineAndRejectsOneByteOver()
    {
        using var files = CaptureFiles.Create();
        const int eventByteLimit = 1_024;
        var baselineBytes = SampleRawCapture.SerializeEvent(Event(string.Empty, 115)).Length;
        var exact = Event(new string('x', eventByteLimit - baselineBytes), 115);
        var plusOne = Event(new string('x', eventByteLimit + 1 - baselineBytes), 115);
        Assert.Equal(eventByteLimit, SampleRawCapture.SerializeEvent(exact).Length);
        Assert.Equal(eventByteLimit + 1, SampleRawCapture.SerializeEvent(plusOne).Length);

        var acceptedOutput = files.PathFor("event-exact.jsonl");
        var accepted = files.OpenCapture(
            acceptedOutput,
            100,
            new SampleRawCaptureLimits(MaxEvents: 1, MaxEventBytes: eventByteLimit, MaxEventBytesTotal: eventByteLimit));
        accepted.Record(exact);
        var acceptedResult = await CompleteAsync(accepted);
        Assert.True(acceptedResult.IsValid);
        Assert.Equal(1, acceptedResult.EventCount);
        Assert.Equal(0, acceptedResult.RejectedEventCount);

        var rejectedOutput = files.PathFor("event-plus-one.jsonl");
        var rejected = files.OpenCapture(
            rejectedOutput,
            100,
            new SampleRawCaptureLimits(MaxEvents: 1, MaxEventBytes: eventByteLimit, MaxEventBytesTotal: eventByteLimit + 1));
        rejected.Record(plusOne);
        var rejectedResult = await CompleteAsync(rejected);
        Assert.False(rejectedResult.IsValid);
        Assert.Equal("event-limit", rejectedResult.InvalidReason);
        Assert.Equal(0, rejectedResult.EventCount);
        Assert.Equal(1, rejectedResult.RejectedEventCount);
    }

    [Fact]
    public async Task HeaderFooterAndWholeFileBudgetsAcceptExactLineBytesAndRejectOneByteOver()
    {
        using var files = CaptureFiles.Create();
        var value = Event("CameraCommitted", 115);
        var eventBytes = SampleRawCapture.SerializeEvent(value).Length;
        var baselinePath = files.PathFor("budget-baseline.jsonl");
        var baseline = files.OpenCapture(baselinePath, 100);
        baseline.Record(value);
        await CompleteAsync(baseline);
        var baselineLines = File.ReadAllLines(baselinePath, Encoding.UTF8);
        var headerBytes = Encoding.UTF8.GetByteCount(baselineLines[0]) + 1;
        var footerBytes = Encoding.UTF8.GetByteCount(baselineLines[^1]) + 1;
        var exactLimits = new SampleRawCaptureLimits(
            MaxEvents: 1,
            MaxEventBytes: eventBytes,
            MaxEventBytesTotal: eventBytes,
            MaxHeaderBytes: headerBytes,
            MaxFooterBytes: footerBytes);

        var exactPath = files.PathFor("exact-all-budgets.jsonl");
        var exact = files.OpenCapture(exactPath, 100, exactLimits);
        exact.Record(value);
        var exactResult = await CompleteAsync(exact);
        Assert.True(exactResult.IsValid);
        Assert.Equal(exactLimits.MaxFileBytes, exactResult.FileBytes);
        Assert.Equal(File.ReadAllBytes(exactPath).LongLength, exactResult.FileBytes);

        var headerPlusOnePath = files.PathFor("header-plus-one.jsonl");
        var headerPlusOne = files.OpenCapture(
            headerPlusOnePath,
            100,
            exactLimits with { MaxHeaderBytes = headerBytes - 1 });
        headerPlusOne.Record(value);
        var headerResult = await CompleteAsync(headerPlusOne);
        Assert.False(headerResult.FileCompleted);
        Assert.Equal("header-limit", headerResult.InvalidReason);
        Assert.DoesNotContain("footer", File.ReadAllLines(headerPlusOne.StagingPath, Encoding.UTF8));

        var footerPlusOnePath = files.PathFor("footer-plus-one.jsonl");
        var footerPlusOne = files.OpenCapture(
            footerPlusOnePath,
            100,
            exactLimits with { MaxFooterBytes = footerBytes - 1 });
        footerPlusOne.Record(value);
        var footerResult = await CompleteAsync(footerPlusOne);
        Assert.False(footerResult.FileCompleted);
        Assert.Equal("footer-limit", footerResult.InvalidReason);
        Assert.DoesNotContain("footer", File.ReadAllLines(footerPlusOne.StagingPath, Encoding.UTF8));
    }

    [Fact]
    public async Task DrainTimeoutWritesOnlyAnInvalidMarkerAndLateCallbackCannotChangeTheFile()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("timeout.jsonl");
        var capture = files.OpenCapture(output, 100);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedCallback = Task.Run(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            capture.Record(Event("late-event", 130));
        });
        byte[] bytesBeforeLateCallback;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var reader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ledgerWasRead = false;

            var result = await capture.FinalizeForTestingAsync(
                reader.Task,
                () =>
                {
                    ledgerWasRead = true;
                    return EmptyLedger;
                }).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(File.Exists(output));
            bytesBeforeLateCallback = File.ReadAllBytes(capture.StagingPath);
            var lines = File.ReadAllLines(capture.StagingPath, Encoding.UTF8);
            Assert.False(result.FileCompleted);
            Assert.False(result.IsValid);
            Assert.Equal("drain-timeout", result.InvalidReason);
            Assert.False(ledgerWasRead);
            Assert.Equal(new[] { "header", "invalid" }, lines.Select(ReadType));
            Assert.DoesNotContain("footer", lines);
        }
        finally
        {
            release.SetResult();
            await delayedCallback.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(bytesBeforeLateCallback, File.ReadAllBytes(capture.StagingPath));
    }

    [Fact]
    public async Task ReaderCompletingAfterFinalizationObservationRemainsDrainTimeout()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("reader-completes-after-observation.jsonl");
        var capture = files.OpenCapture(output, 100);
        var reader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledgerWasRead = false;

        // The hook runs after finalization observes the pending reader, before
        // it schedules the finalizer. No separate thread has to reach a latch.
        var finalization = capture.FinalizeForTestingAsync(
            reader.Task,
            () =>
            {
                ledgerWasRead = true;
                return EmptyLedger;
            },
            afterReaderCompletionObservationForTesting: () => reader.SetResult());
        SampleRawCaptureResult result;
        try { result = await finalization.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException ex) { throw new TimeoutException("Test fixture timed out waiting for the finalizer.", ex); }

        Assert.False(File.Exists(output));
        Assert.False(result.FileCompleted);
        Assert.False(result.IsValid);
        Assert.Equal("drain-timeout", result.InvalidReason);
        Assert.False(ledgerWasRead);
        var lines = File.ReadAllLines(capture.StagingPath, Encoding.UTF8);
        Assert.Equal(new[] { "header", "invalid" }, lines.Select(ReadType));
        Assert.DoesNotContain("footer", lines);
    }

    [Theory]
    [InlineData("flush")]
    [InlineData("dispose")]
    public async Task FlushOrDisposeFailureAfterFooterNeverPublishesTheStagingFile(string failurePoint)
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor($"{failurePoint}-failure.jsonl");
        FaultingCloseFileStream? stream = null;
        var capture = new SampleRawCapture(
            output,
            100,
            limits: null,
            openOutput: stagePath => stream = files.Track(new FaultingCloseFileStream(stagePath, failurePoint)));
        var result = await CompleteAsync(capture);

        Assert.NotNull(stream);
        Assert.False(result.FileCompleted);
        Assert.False(result.IsValid);
        Assert.Equal("write-failure", result.InvalidReason);
        Assert.False(File.Exists(output));
        Assert.True(File.Exists(capture.StagingPath));
        Assert.EndsWith(".incomplete", capture.StagingPath, StringComparison.Ordinal);
        Assert.Equal("footer", ReadType(File.ReadAllLines(capture.StagingPath, Encoding.UTF8)[^1]));
    }

    [Trait("Category", "SlowRunnerSuspect")]
    [Fact]
    public async Task PublishPermitWinsTheWaitExpiryRaceAndRemainsPendingUntilMoveCompletes()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("publish-first.jsonl");
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublish = new ManualResetEventSlim();
        var capture = new SampleRawCapture(
            output,
            100,
            limits: null,
            openOutput: files.TrackOutput,
            publishStartedForTesting: () =>
            {
                publishStarted.TrySetResult();
                releasePublish.Wait();
            });

        var finalization = CompleteAsync(capture);
        try
        {
            await publishStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(capture.TryExpireFinalizationWait());
            Assert.False(File.Exists(output));
        }
        finally
        {
            releasePublish.Set();
        }

        var result = await finalization.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.FileCompleted);
        Assert.True(result.IsValid);
        Assert.True(File.Exists(output));
        Assert.False(File.Exists(capture.StagingPath));
    }

    [Fact]
    public Task WindowCloseTreatsAnAlreadyStartedPublishAsPending() =>
        SampleLifecycleTests.RunOnUiThread(async () =>
        {
            using var files = CaptureFiles.Create();
            var output = files.PathFor("window-publish-pending.jsonl");
            var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releasePublish = new ManualResetEventSlim();
            SampleRawCapture? capture = null;
            var window = new MainWindow(
                new SampleOptions("style.json", "tiles.pmtiles", "source", 0, 0, 0, RawCapturePath: output),
                usageError: null,
                compositionBackend: new SuccessfulRawCaptureBackend(),
                rawCaptureFactory: (path, tick) => capture = new SampleRawCapture(
                    path,
                    tick,
                    limits: null,
                    openOutput: files.TrackOutput,
                    publishStartedForTesting: () =>
                    {
                        publishStarted.TrySetResult();
                        releasePublish.Wait();
                    }));

            window.Show();
            try
            {
                await window.StartupTaskForTesting!.WaitAsync(SampleLifecycleTests.WindowFixtureTimeout);
                window.Close();
                var closeTask = window.CloseTaskForTesting
                    ?? throw new InvalidOperationException("Window close did not start.");
                await publishStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

                var closeTimer = Stopwatch.StartNew();
                await closeTask.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(closeTimer.Elapsed < TimeSpan.FromSeconds(2.5));
                Assert.Equal("RawCapturePending: publish", window.StatusTextForTesting);
                Assert.False(File.Exists(output));
            }
            finally
            {
                releasePublish.Set();
                if (window.CloseTaskForTesting is { } closeTask)
                    await closeTask.WaitAsync(TimeSpan.FromSeconds(3));
            }

            var result = await window.RawCaptureFinalizationForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(result.FileCompleted);
            Assert.True(result.IsValid);
            Assert.True(File.Exists(output));
            Assert.NotNull(capture);
            Assert.False(File.Exists(capture!.StagingPath));
        });

    [Fact]
    public async Task FinalPathCollisionAfterStartupDoesNotOverwriteAndKeepsStagingRecoverable()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("late-collision.jsonl");
        var capture = files.OpenCapture(output, 100);
        var original = Encoding.UTF8.GetBytes("created-after-capture-start\n");
        File.WriteAllBytes(output, original);

        var result = await CompleteAsync(capture);

        Assert.False(result.FileCompleted);
        Assert.False(result.IsValid);
        Assert.Equal("publish-failure", result.InvalidReason);
        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.True(File.Exists(capture.StagingPath));
        Assert.Equal("footer", ReadType(File.ReadAllLines(capture.StagingPath, Encoding.UTF8)[^1]));
    }

    [Fact]
    public async Task ReaderCompletionObservationTickPrecedesAWriterDelayedAfterFinalizationStarts()
    {
        using var files = CaptureFiles.Create();
        var output = files.PathFor("reader-observation.jsonl");
        BlockingWriteFileStream? writer = null;
        var capture = new SampleRawCapture(
            output,
            100,
            limits: null,
            openOutput: stagePath => writer = files.Track(new BlockingWriteFileStream(stagePath)));

        // CompleteAsync starts its timeout immediately. Give finalization its
        // own deadline only after the test releases the blocked writer.
        capture.SetCollectionStartTick(110);
        capture.MarkStopped(120);
        var finalization = capture.FinalizeForTestingAsync(Task.CompletedTask, () => EmptyLedger);
        try
        {
            await writer!.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            writer?.Release();
        }

        var result = await finalization.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.IsValid);
        Assert.True(File.Exists(output));
        var footerLine = File.ReadAllLines(output, Encoding.UTF8)[^1];
        using var footer = JsonDocument.Parse(footerLine);
        var observedTick = footer.RootElement.GetProperty("readerCompletionObservedTick").GetInt64();
        Assert.True(observedTick > 0);
        Assert.True(observedTick < writer.FirstWriteTick);
        Assert.False(footer.RootElement.TryGetProperty("collectionEndTick", out _));
    }

    [Fact]
    public Task WindowCloseTimeoutPreventsLatePublishFromARecoveredWriter() =>
        SampleLifecycleTests.RunOnUiThread(async () =>
        {
            using var files = CaptureFiles.Create();
            BlockingFlushFileStream? writer = null;
            var output = files.PathFor("window-close.jsonl");
            SampleRawCapture? capture = null;
            var window = new MainWindow(
                new SampleOptions("style.json", "tiles.pmtiles", "source", 0, 0, 0, RawCapturePath: output),
                usageError: null,
                compositionBackend: new SuccessfulRawCaptureBackend(),
                rawCaptureFactory: (path, tick) => capture = new SampleRawCapture(
                    path,
                    tick,
                    limits: null,
                    openOutput: stagePath => writer = files.Track(new BlockingFlushFileStream(stagePath))));

            window.Show();
            try
            {
                await window.StartupTaskForTesting!.WaitAsync(SampleLifecycleTests.WindowFixtureTimeout);
                var blockingWriter = writer ?? throw new InvalidOperationException("Test writer was not created.");
                window.Close();
                var closeTask = window.CloseTaskForTesting
                    ?? throw new InvalidOperationException("Window close did not start.");
                // Closing disposes the map before finalization starts. Bound that
                // setup separately from the blocked-writer deadline below.
                await blockingWriter.FlushStarted.Task.WaitAsync(SampleLifecycleTests.WindowFixtureTimeout);

                var closeTimer = Stopwatch.StartNew();
                await closeTask.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(closeTimer.Elapsed < TimeSpan.FromSeconds(2.5));
                Assert.False(blockingWriter.IsDisposed);
                Assert.False(blockingWriter.FlushCompleted);
                Assert.False(File.Exists(output));
                Assert.Equal("RawCaptureInvalid: finalization-timeout", window.StatusTextForTesting);
            }
            finally
            {
                writer?.Release();
                if (window.CloseTaskForTesting is { } closeTask)
                    await closeTask.WaitAsync(TimeSpan.FromSeconds(3));
            }

            var completedWriter = writer ?? throw new InvalidOperationException("Test writer was not created.");
            await completedWriter.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, completedWriter.DisposeCount);
            Assert.True(completedWriter.FlushCompleted);
            Assert.False(File.Exists(output));
            Assert.NotNull(capture);
            Assert.True(File.Exists(capture!.StagingPath));
            var result = await window.RawCaptureFinalizationForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(result.FileCompleted);
            Assert.False(result.IsValid);
            Assert.Equal("finalization-timeout", result.InvalidReason);
        });

    [Fact]
    public Task ExistingRawOutputFailsBeforeMapStartupAndRemainsUnchanged() =>
        SampleLifecycleTests.RunOnUiThread(async () =>
        {
            using var files = CaptureFiles.Create();
            var output = files.PathFor("existing-output.jsonl");
            var original = Encoding.UTF8.GetBytes("do-not-overwrite\n");
            File.WriteAllBytes(output, original);
            var backend = new StartupFailureBackend();
            var window = new MainWindow(
                new SampleOptions("style.json", "tiles.pmtiles", "source", 0, 0, 0, RawCapturePath: output),
                usageError: null,
                compositionBackend: backend);

            window.Show();
            try
            {
                await window.StartupTaskForTesting!.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.StartsWith("RawCaptureFailed:", window.StatusTextForTesting, StringComparison.Ordinal);
                Assert.Equal(0, backend.RunWorkerCallCount);
                Assert.Equal(original, File.ReadAllBytes(output));
            }
            finally
            {
                window.Close();
                if (window.CloseTaskForTesting is { } closeTask)
                    await closeTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
        });

    [Fact]
    public async Task StartupFailureOrMissingReaderNeverCreatesAValidFooter()
    {
        using var files = CaptureFiles.Create();
        var startupOutput = files.PathFor("startup-failure.jsonl");
        var startupCapture = files.OpenCapture(startupOutput, 100);
        var startup = await CompleteAsync(startupCapture, "startup-failure");
        Assert.False(File.Exists(startupOutput));
        Assert.False(startup.FileCompleted);
        Assert.False(startup.IsValid);
        Assert.Equal("startup-failure", startup.InvalidReason);
        using (var footer = JsonDocument.Parse(File.ReadAllLines(startupCapture.StagingPath, Encoding.UTF8)[^1]))
        {
            Assert.Equal("footer", footer.RootElement.GetProperty("type").GetString());
            Assert.False(footer.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("startup-failure", footer.RootElement.GetProperty("invalidReason").GetString());
        }

        var missingReaderOutput = files.PathFor("missing-reader.jsonl");
        var missingReaderCapture = files.OpenCapture(missingReaderOutput, 100);
        var missingReader = await missingReaderCapture.FinalizeAsync(null)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(File.Exists(missingReaderOutput));
        Assert.False(missingReader.FileCompleted);
        Assert.False(missingReader.IsValid);
        Assert.Equal("reader-unavailable", missingReader.InvalidReason);
        using var missingFooter = JsonDocument.Parse(File.ReadAllLines(missingReaderCapture.StagingPath, Encoding.UTF8)[^1]);
        Assert.False(missingFooter.RootElement.GetProperty("valid").GetBoolean());
        Assert.Equal("reader-unavailable", missingFooter.RootElement.GetProperty("invalidReason").GetString());
    }

    [Fact]
    public async Task HeaderFooterAndWriteFailuresDoNotClaimSuccessfulCompletion()
    {
        using var files = CaptureFiles.Create();
        var headerOutput = files.PathFor("header-limit.jsonl");
        var headerCapture = files.OpenCapture(
            headerOutput,
            100,
            new SampleRawCaptureLimits(MaxHeaderBytes: 1));
        var headerResult = await CompleteAsync(headerCapture);
        Assert.False(headerResult.FileCompleted);
        Assert.False(headerResult.IsValid);
        Assert.Equal("header-limit", headerResult.InvalidReason);
        Assert.DoesNotContain("footer", File.ReadAllLines(headerCapture.StagingPath));

        var footerOutput = files.PathFor("footer-limit.jsonl");
        var footerCapture = files.OpenCapture(
            footerOutput,
            100,
            new SampleRawCaptureLimits(MaxFooterBytes: 1));
        var footerResult = await CompleteAsync(footerCapture);
        Assert.False(footerResult.FileCompleted);
        Assert.False(footerResult.IsValid);
        Assert.Equal("footer-limit", footerResult.InvalidReason);
        Assert.DoesNotContain("footer", File.ReadAllLines(footerCapture.StagingPath));
        Assert.True(footerResult.FileBytes <= new SampleRawCaptureLimits(MaxFooterBytes: 1).MaxFileBytes);

        using var failingStream = new FailingStream();
        var failingCapture = new SampleRawCapture(
            files.PathFor("write-failure.jsonl"),
            100,
            limits: null,
            openOutput: _ => failingStream);
        var writeFailure = await CompleteAsync(failingCapture);
        Assert.False(writeFailure.FileCompleted);
        Assert.False(writeFailure.IsValid);
        Assert.Equal("write-failure", writeFailure.InvalidReason);
        Assert.Equal(0, writeFailure.FileBytes);
    }

    private static async Task<SampleRawCaptureResult> CompleteAsync(
        SampleRawCapture capture,
        string? invalidReason = null)
    {
        capture.SetCollectionStartTick(110);
        capture.MarkStopped(120);
        return await capture.FinalizeForTestingAsync(Task.CompletedTask, () => EmptyLedger, invalidReason)
            .WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static Stream CreateStagingFile(string path) => new FileStream(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static SampleRawEvent Event(string kind, long tick) => new(
        kind,
        tick,
        17,
        135.5,
        34.7,
        7.25,
        1280,
        720,
        1.5,
        2,
        3,
        4,
        "camera-digest",
        "viewport-digest");

    private static string ReadType(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("type").GetString()!;
    }

    private sealed class CaptureFiles : IDisposable
    {
        private readonly List<Stream> _streams = new();

        internal SampleRawCapture OpenCapture(string path, long tick, SampleRawCaptureLimits? limits = null) =>
            new(path, tick, limits, TrackOutput);

        internal Stream TrackOutput(string path) => Track(CreateStagingFile(path));

        internal T Track<T>(T stream) where T : Stream
        {
            _streams.Add(stream);
            return stream;
        }

        private CaptureFiles(string directoryPath) => DirectoryPath = directoryPath;

        internal string DirectoryPath { get; }

        internal string PathFor(string name) => Path.Combine(DirectoryPath, name);

        internal static CaptureFiles Create()
        {
            var directory = Path.Combine(Path.GetTempPath(), "mosaica-raw-capture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return new CaptureFiles(directory);
        }

        public void Dispose()
        {
            // Finalization normally closes these. A failed test may never reach it.
            foreach (var stream in _streams)
                stream.Dispose();
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(DirectoryPath, recursive: true); return; }
                catch (DirectoryNotFoundException) { return; }
                catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("private failure detail"));
    }

    private sealed class FaultingCloseFileStream(string path, string failurePoint) : FileStream(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan)
    {
        private int _failureThrown;

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await base.FlushAsync(cancellationToken);
            if (failurePoint == "flush" && Interlocked.Exchange(ref _failureThrown, 1) == 0)
                throw new IOException("flush failed after writing the footer");
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (failurePoint == "dispose" && Interlocked.Exchange(ref _failureThrown, 1) == 0)
                throw new IOException("dispose failed after writing the footer");
        }
    }

    private sealed class BlockingFlushFileStream(string path) : FileStream(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;
        private int _flushCompleted;

        internal TaskCompletionSource FlushStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool IsDisposed => Volatile.Read(ref _disposeCount) != 0;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal bool FlushCompleted => Volatile.Read(ref _flushCompleted) != 0;

        internal void Release() => _release.TrySetResult();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            await base.FlushAsync(cancellationToken);
            Volatile.Write(ref _flushCompleted, 1);
        }

        public override async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            Disposed.TrySetResult();
            await base.DisposeAsync();
        }
    }

    private sealed class BlockingWriteFileStream(string path) : FileStream(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeStarted;

        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long FirstWriteTick { get; private set; }

        internal void Release() => _release.TrySetResult();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _writeStarted, 1) == 0)
            {
                FirstWriteTick = Stopwatch.GetTimestamp();
                WriteStarted.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class StartupFailureBackend : ISampleCompositionBackend
    {
        private int _runWorkerCallCount;

        internal int RunWorkerCallCount => Volatile.Read(ref _runWorkerCallCount);

        public Task<T> RunWorkerAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runWorkerCallCount);
            return Task.FromException<T>(new InvalidOperationException("startup intentionally failed"));
        }

        public Task<ISampleComposedResources> ComposeAsync(
            SampleOptions options,
            CancellationToken cancellationToken) =>
            Task.FromException<ISampleComposedResources>(new InvalidOperationException("unreachable"));
    }

    private sealed class SuccessfulRawCaptureBackend : ISampleCompositionBackend
    {
        public Task<T> RunWorkerAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken) =>
            Task.Run(operation, cancellationToken);

        public Task<ISampleComposedResources> ComposeAsync(
            SampleOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<ISampleComposedResources>(new SuccessfulRawCaptureResources());
    }

    private sealed class SuccessfulRawCaptureResources : ISampleComposedResources
    {
        public SampleDiagnosticSink DiagnosticSink { get; } = new();
        public SampleAttributionSnapshot Attribution { get; } = new([], []);

        public Task CommitAsync(ISampleMapCommitTarget target, SampleOptions options) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
