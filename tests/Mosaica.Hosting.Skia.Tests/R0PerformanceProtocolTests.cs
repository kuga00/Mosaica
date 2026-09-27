using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class R0PerformanceProtocolTests
{
    private static string Digest(string value) => R0Protocol.Sha256(value);

    private static R0RunManifest CreateManifest()
    {
        return new R0RunManifest(
            R0ProtocolSchema.CurrentVersion,
            "run-1",
            [
                new R0AssetIdentity("style", 123, Digest("style")),
                new R0AssetIdentity("sprite", 456, Digest("sprite")),
            ],
            [new R0SourceIdentity("source-1", 14), new R0SourceIdentity("source-2", 16)],
            ["background", "roads", "labels"],
            ["roads", "labels"],
            new R0ViewportSpec(1280, 720, 1),
            [new R0CameraSpec(139.7, 35.6, 8, 0, 0)],
            42,
            new R0OverlayWorkload([new R0OverlayItem("marker-1", R0OverlayKind.Marker, Digest("overlay"))]),
            new R0ToolIdentity("mosaica-1", "commit-1", Digest("mosaica-ref")),
            new R0ToolIdentity("maplibre-1", null, Digest("maplibre-ref")),
            new R0BrowserIdentity("browser", "1", "webgl"),
            new R0RuntimeIdentity("runtime", "10.0.302", "x64"),
            new R0MachineIdentity("windows", "cpu", "16GiB", "gpu", "driver", "60Hz", "balanced"),
            new DateTimeOffset(2026, 9, 26, 0, 0, 0, TimeSpan.Zero));
    }

    private static R0CorrelationBatch CreateCorrelationBatch()
    {
        return new R0CorrelationBatch(
            R0ProtocolSchema.CurrentVersion,
            "run-1",
            [
                new R0RequestRecord(R0ProtocolSchema.CurrentVersion, "run-1", "r1", 1, R0InternalDisposition.CoalescedInto("r2"), R0VisibilityDisposition.NotVisible(), Digest("r1-camera"), null, null, null),
                new R0RequestRecord(R0ProtocolSchema.CurrentVersion, "run-1", "r2", 2, R0InternalDisposition.CoalescedInto("r3"), R0VisibilityDisposition.NotVisible(), Digest("r2-camera"), null, null, null),
                new R0RequestRecord(R0ProtocolSchema.CurrentVersion, "run-1", "r3", 3, R0InternalDisposition.Accepted(), R0VisibilityDisposition.Visible(), Digest("r3-camera"), 7, 11, 13),
                new R0RequestRecord(R0ProtocolSchema.CurrentVersion, "run-1", "r4", 4, R0InternalDisposition.Dropped("superseded"), R0VisibilityDisposition.NotVisible(), Digest("r4-camera"), null, null, null),
            ],
            [
                new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, "run-1", "a1", R0AttemptValidity.Valid()),
                new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, "run-1", "a2", R0AttemptValidity.Invalid("aborted")),
            ],
            CreateVisibleEventChain("run-1", "r3", Digest("r3-camera"), 7, 11, 13));
    }

    private static R0StableContentIdentity CreateStableIdentity() => new(
        Digest("camera"),
        new R0ViewportSpec(1280, 720, 1),
        Digest("source-style-runtime"),
        [new R0TileRevision("tile-1", 1), new R0TileRevision("tile-2", 2)],
        Digest("labels"),
        Digest("overlay"));

    private static R0ClockPoint ClockPoint(
        string runId,
        long ticks,
        R0ClockAcquisitionPoint point,
        long frequency = 1_000,
        string? domainId = null,
        string processId = "test-process") =>
        new(domainId ?? $"stopwatch:{processId}", ticks, frequency,
            R0ClockUnit.StopwatchTicks,
            new R0ClockOrigin("System.Diagnostics.Stopwatch", processId, runId), point);

    private static R0ClockEvent CreateClockEvent(R0EventKind kind)
    {
        var point = kind switch
        {
            R0EventKind.InputIssued => R0ClockAcquisitionPoint.InputIssued,
            R0EventKind.CameraCommitted => R0ClockAcquisitionPoint.CameraCommitted,
            R0EventKind.SessionSubmitted => R0ClockAcquisitionPoint.SessionSubmitted,
            R0EventKind.FrameAcquired => R0ClockAcquisitionPoint.FrameAcquired,
            R0EventKind.SkiaDrawStarted => R0ClockAcquisitionPoint.SkiaDrawStarted,
            R0EventKind.SkiaDrawCompleted => R0ClockAcquisitionPoint.SkiaDrawCompleted,
            R0EventKind.AdapterAccepted => R0ClockAcquisitionPoint.AdapterAccepted,
            R0EventKind.ExternalVisible => R0ClockAcquisitionPoint.CaptureFrameAcquired,
            R0EventKind.InternalDisposition => R0ClockAcquisitionPoint.InternalDisposition,
            R0EventKind.VisibilityDisposition => R0ClockAcquisitionPoint.VisibilityDisposition,
            R0EventKind.AttemptValidity => R0ClockAcquisitionPoint.AttemptValidity,
            R0EventKind.CaptureAnalysisCompleted => R0ClockAcquisitionPoint.CaptureAnalysisCompleted,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var camera = kind is R0EventKind.InputIssued or R0EventKind.CameraCommitted
            or R0EventKind.SessionSubmitted or R0EventKind.FrameAcquired
            or R0EventKind.SkiaDrawStarted or R0EventKind.SkiaDrawCompleted
            or R0EventKind.AdapterAccepted or R0EventKind.ExternalVisible
            or R0EventKind.CaptureAnalysisCompleted ? Digest("camera") : null;
        var hasGeneration = kind is R0EventKind.SessionSubmitted or R0EventKind.FrameAcquired
            or R0EventKind.SkiaDrawStarted or R0EventKind.SkiaDrawCompleted
            or R0EventKind.AdapterAccepted or R0EventKind.ExternalVisible
            or R0EventKind.CaptureAnalysisCompleted;
        var hasPresentation = kind is R0EventKind.SkiaDrawStarted or R0EventKind.SkiaDrawCompleted
            or R0EventKind.AdapterAccepted or R0EventKind.ExternalVisible
            or R0EventKind.CaptureAnalysisCompleted;
        return new R0ClockEvent(R0ProtocolSchema.CurrentVersion, "run-1", $"request-{kind}", kind,
            ClockPoint("run-1", 10_000, point), camera,
            hasGeneration ? 7 : null, hasGeneration ? 11 : null, hasPresentation ? 13 : null);
    }

    private static R0ClockEvent[] CreateVisibleEventChain(
        string runId,
        string requestId,
        string cameraChecksum,
        long generation,
        long submissionRevision,
        long presentationRevision)
    {
        var kinds = new[]
        {
            R0EventKind.InputIssued,
            R0EventKind.CameraCommitted,
            R0EventKind.SessionSubmitted,
            R0EventKind.FrameAcquired,
            R0EventKind.SkiaDrawStarted,
            R0EventKind.SkiaDrawCompleted,
            R0EventKind.AdapterAccepted,
            R0EventKind.ExternalVisible,
        };
        return kinds.Select((kind, index) =>
        {
            var hasGeneration = kind is not (R0EventKind.InputIssued or R0EventKind.CameraCommitted);
            var hasPresentation = kind is R0EventKind.SkiaDrawStarted or R0EventKind.SkiaDrawCompleted
                or R0EventKind.AdapterAccepted or R0EventKind.ExternalVisible;
            var point = CreateClockEvent(kind).Clock.AcquisitionPoint;
            return new R0ClockEvent(R0ProtocolSchema.CurrentVersion, runId, requestId, kind,
                ClockPoint(runId, 10_000 + index, point), cameraChecksum,
                hasGeneration ? generation : null,
                hasGeneration ? submissionRevision : null,
                hasPresentation ? presentationRevision : null);
        }).ToArray();
    }

    [Fact]
    public void A1_SchemaRoundTripsAndRejectsUnknownVersionNonFiniteUnitAndAbsolutePath()
    {
        var manifest = CreateManifest();
        var json = R0ProtocolJson.Serialize(manifest);
        var roundTrip = R0ProtocolJson.Deserialize<R0RunManifest>(json);
        Assert.Equal(json, R0ProtocolJson.Serialize(roundTrip));

        var clockEvents = Enum.GetValues<R0EventKind>().Where(static kind => kind != R0EventKind.Unknown)
            .Select(kind => CreateClockEvent(kind)).ToArray();
        foreach (var clock in clockEvents)
        {
            var clockJson = R0ProtocolJson.Serialize(clock);
            Assert.Equal(clockJson,
                R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0ClockEvent>(clockJson)));
        }

        var correlation = CreateCorrelationBatch();
        Assert.Equal(R0ProtocolJson.Serialize(correlation), R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0CorrelationBatch>(R0ProtocolJson.Serialize(correlation))));

        var raw = CreatePair(R0WorkloadCase.Cold, 1);
        Assert.Equal(R0ProtocolJson.Serialize(raw), R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0RawMeasurement>(R0ProtocolJson.Serialize(raw))));
        var summary = CalculateSummary([raw], new R0SummaryLimits(16.67));
        Assert.Equal(R0ProtocolJson.Serialize(summary), R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0PerformanceSummary>(R0ProtocolJson.Serialize(summary))));
        var steady = CreateSteady(ZeroResources(), ZeroResources());
        Assert.Equal(R0ProtocolJson.Serialize(steady), R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0SteadyRun>(R0ProtocolJson.Serialize(steady))));
        var draw = new R0DrawObservation("run-1", 1, CreateStableIdentity());
        Assert.Equal(R0ProtocolJson.Serialize(draw), R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0DrawObservation>(R0ProtocolJson.Serialize(draw))));

        var overheadPairs = CreateOverheadPairs();
        var overheadPairJson = R0ProtocolJson.Serialize(overheadPairs[0]);
        Assert.Equal(overheadPairJson, R0ProtocolJson.Serialize(
            R0ProtocolJson.Deserialize<R0InstrumentationOverheadPair>(overheadPairJson)));
        var overhead = R0InstrumentationOverheadCalculator.Calculate(overheadPairs, ExpectedWorkloadDigest());
        Assert.Equal(new[] { 100d, 200d, 300d, 400d, 500d },
            overhead.PairResults.Select(static pair => pair.Mosaica.C0MedianMilliseconds));
        Assert.Equal(300, overhead.Mosaica.C0MedianMilliseconds);
        Assert.Equal(306, overhead.Mosaica.C1MedianMilliseconds);
        Assert.Equal(309, overhead.Mosaica.C2MedianMilliseconds);
        Assert.Equal(312, overhead.Mosaica.C3MedianMilliseconds);
        var overheadJson = R0ProtocolJson.Serialize(overhead);
        Assert.Equal(overheadJson, R0ProtocolJson.Serialize(
            R0ProtocolJson.Deserialize<R0InstrumentationOverheadSummary>(overheadJson)));

        AssertUnknownVersion(manifest);
        AssertUnknownVersion(clockEvents[0]);
        AssertUnknownVersion(correlation);
        AssertUnknownVersion(raw);
        AssertUnknownVersion(summary);
        AssertUnknownVersion(steady);
        AssertUnknownVersion(draw);
        AssertUnknownVersion(overheadPairs[0]);
        AssertUnknownVersion(overhead);
        Assert.Throws<R0ProtocolValidationException>(() => (manifest with { SchemaVersion = 1 }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (correlation with { SchemaVersion = 1 }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (CreateClockEvent(R0EventKind.InputIssued) with
        {
            SchemaVersion = 1,
        }).Validate());
        var unknownProperty = json[..^1] + ",\"Unexpected\":1}";
        Assert.Throws<R0ProtocolValidationException>(() => R0ProtocolJson.Deserialize<R0RunManifest>(unknownProperty));
        var unknownEnum = R0ProtocolJson.Serialize(clockEvents.Single(static item => item.Kind == R0EventKind.FrameAcquired))
            .Replace("FrameAcquired", "not-known", StringComparison.Ordinal);
        Assert.Throws<R0ProtocolValidationException>(() => R0ProtocolJson.Deserialize<R0ClockEvent>(unknownEnum));
        var unknownOverlayEnum = R0ProtocolJson.Serialize(manifest).Replace("Marker", "not-known", StringComparison.Ordinal);
        Assert.Throws<R0ProtocolValidationException>(() => R0ProtocolJson.Deserialize<R0RunManifest>(unknownOverlayEnum));
        var nonFiniteJson = json.Replace("139.7", "NaN", StringComparison.Ordinal);
        Assert.Throws<R0ProtocolValidationException>(() => R0ProtocolJson.Deserialize<R0RunManifest>(nonFiniteJson));
        Assert.Throws<R0ProtocolValidationException>(() => new R0CameraSpec(double.NaN, 0, 0, 0, 0).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (ClockPoint(
            "run-1", 1, R0ClockAcquisitionPoint.FrameAcquired) with { Unit = R0ClockUnit.Unknown }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (ClockPoint(
            "run-1", 1, R0ClockAcquisitionPoint.FrameAcquired) with { ClockDomainId = "stopwatch:other-process" }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (manifest with
        {
            CreatedAtUtc = new DateTimeOffset(2026, 9, 26, 0, 0, 0, TimeSpan.FromHours(9)),
        }).Validate());
        var start = ClockPoint("run-1", 10_000, R0ClockAcquisitionPoint.InputIssued);
        var end = ClockPoint("run-1", 11_000, R0ClockAcquisitionPoint.EngineSettledAck);
        Assert.Equal(1_000, R0ClockPoint.ElapsedMilliseconds(start, end));
        Assert.Equal(ExpectedWorkloadDigest(), R0Workload.FromManifest(manifest with
        {
            CreatedAtUtc = manifest.CreatedAtUtc.AddDays(1),
        }).WorkloadDigest);
        Assert.Throws<R0ProtocolValidationException>(() => R0ClockPoint.ElapsedMilliseconds(
            start, ClockPoint("run-2", 11_000, R0ClockAcquisitionPoint.EngineSettledAck)));
        Assert.Throws<R0ProtocolValidationException>(() => R0ClockPoint.ElapsedMilliseconds(
            start, ClockPoint("run-1", 11_000, R0ClockAcquisitionPoint.EngineSettledAck, frequency: 2_000)));
        Assert.Throws<R0ProtocolValidationException>(() => R0ClockPoint.ElapsedMilliseconds(
            start, ClockPoint("run-1", 11_000, R0ClockAcquisitionPoint.EngineSettledAck, processId: "other-process")));
        Assert.Throws<R0ProtocolValidationException>(() => new R0ClockEvent(
            R0ProtocolSchema.CurrentVersion, "run-1", "request-1", R0EventKind.ExternalVisible,
            ClockPoint("run-1", 10_000, R0ClockAcquisitionPoint.CaptureAnalysisCompleted)).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => new R0ClockEvent(
            R0ProtocolSchema.CurrentVersion, "run-2", "request-1", R0EventKind.FrameAcquired,
            ClockPoint("run-1", 10_000, R0ClockAcquisitionPoint.FrameAcquired)).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (CreateClockEvent(R0EventKind.InputIssued) with
        {
            ObservedGeneration = 1,
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (CreateClockEvent(R0EventKind.SessionSubmitted) with
        {
            ObservedPresentationRevision = 1,
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => new R0AssetIdentity(@"C:\secret\style.json", 1, Digest("asset")).Validate());
    }

    [Fact]
    public void A2_CorrelationRequiresValidMultiHopChainsAndExactlyOneDisposition()
    {
        var valid = CreateCorrelationBatch();
        valid.Validate();

        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0] with { InternalDisposition = R0InternalDisposition.CoalescedInto("missing") }, .. valid.Requests.Skip(1)]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0] with { RunId = "other" }, .. valid.Requests.Skip(1)]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0] with { InternalDisposition = R0InternalDisposition.CoalescedInto("r1") }, .. valid.Requests.Skip(1)]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0], valid.Requests[1] with { InternalDisposition = R0InternalDisposition.CoalescedInto("r1") }, valid.Requests[2], valid.Requests[3]]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0], valid.Requests[1], valid.Requests[2] with { InternalDisposition = R0InternalDisposition.Dropped("failed") }, valid.Requests[3]]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0], valid.Requests[1], valid.Requests[2] with { VisibilityDisposition = R0VisibilityDisposition.NotVisible() }, valid.Requests[3]]
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0], valid.Requests[1], valid.Requests[2], valid.Requests[3] with { VisibilityDisposition = R0VisibilityDisposition.Visible() }]
        });
        AssertInvalid(valid with
        {
            Attempts = [valid.Attempts[0] with { Validity = R0AttemptValidity.Invalid(null!) }, valid.Attempts[1]]
        });
        AssertInvalid(valid with
        {
            ClockEvents = valid.ClockEvents.Select(clockEvent => clockEvent.Kind == R0EventKind.ExternalVisible
                ? clockEvent with { ObservedCameraChecksum = Digest("wrong-final-camera") }
                : clockEvent).ToArray(),
        });
        AssertInvalid(valid with
        {
            ClockEvents = valid.ClockEvents.Select(clockEvent => clockEvent.Kind == R0EventKind.SessionSubmitted
                ? clockEvent with { ObservedGeneration = 8 }
                : clockEvent).ToArray(),
        });
        AssertInvalid(valid with
        {
            ClockEvents = valid.ClockEvents.Select(clockEvent => clockEvent.Kind == R0EventKind.ExternalVisible
                ? clockEvent with { ObservedSubmissionRevision = 12 }
                : clockEvent).ToArray(),
        });
        AssertInvalid(valid with
        {
            ClockEvents = valid.ClockEvents.Select(clockEvent => clockEvent.Kind == R0EventKind.ExternalVisible
                ? clockEvent with { ObservedPresentationRevision = 14 }
                : clockEvent).ToArray(),
        });
        AssertInvalid(valid with
        {
            Requests = [valid.Requests[0] with { InternalDisposition = new R0InternalDisposition(R0InternalDispositionKind.Accepted, "r3", null) }, .. valid.Requests.Skip(1)]
        });
        AssertInvalid(valid with { Attempts = [] });
    }

    [Fact]
    public void A2_DeadlineAbortAcceptedTimeoutAndCoalescedFailureAreLegalRawTerminals()
    {
        R0RequestRecord Request(
            int sequence,
            string requestId,
            R0InternalDisposition internalDisposition,
            R0VisibilityDisposition visibility) =>
            new(R0ProtocolSchema.CurrentVersion, "run-1", requestId, sequence, internalDisposition, visibility,
                Digest($"{requestId}-camera"), null, null, null);

        var batch = new R0CorrelationBatch(
            R0ProtocolSchema.CurrentVersion,
            "run-1",
            [
                Request(1, "r1", R0InternalDisposition.CoalescedInto("r2"), R0VisibilityDisposition.NotVisible()),
                Request(2, "r2", R0InternalDisposition.CoalescedInto("r3"), R0VisibilityDisposition.NotVisible()),
                Request(3, "r3", R0InternalDisposition.MeasurementDeadlineBeforeAccept(), R0VisibilityDisposition.TimedOut()),
                Request(4, "r4", R0InternalDisposition.Accepted(), R0VisibilityDisposition.TimedOut("accepted but not visible by deadline")),
                Request(5, "r5", R0InternalDisposition.CoalescedInto("r6"), R0VisibilityDisposition.NotVisible()),
                Request(6, "r6", R0InternalDisposition.Dropped("superseded"), R0VisibilityDisposition.NotVisible()),
                Request(7, "r7", R0InternalDisposition.RunAbortedBeforeAccept(), R0VisibilityDisposition.Aborted()),
                Request(8, "r8", R0InternalDisposition.EngineFailure(), R0VisibilityDisposition.NotVisible("engine failed")),
                Request(9, "r9", R0InternalDisposition.Accepted(), R0VisibilityDisposition.Aborted()),
            ],
            [
                new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, "run-1", "attempt-valid-with-performance-failure", R0AttemptValidity.Valid()),
                new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, "run-1", "attempt-measurement-invalid", R0AttemptValidity.Invalid("capture was occluded")),
            ],
            []);

        batch.Validate();
        var rawJson = R0ProtocolJson.Serialize(batch);
        var roundTrip = R0ProtocolJson.Deserialize<R0CorrelationBatch>(rawJson);
        Assert.Equal(rawJson, R0ProtocolJson.Serialize(roundTrip));
        Assert.Equal(R0AttemptValidityKind.Valid, roundTrip.Attempts[0].Validity.Kind);
        Assert.Equal(R0InternalDispositionKind.Failed, roundTrip.Requests[2].InternalDisposition.Kind);
        Assert.Equal(R0VisibilityDispositionKind.TimedOut, roundTrip.Requests[2].VisibilityDisposition.Kind);
        Assert.Equal(R0VisibilityDispositionKind.TimedOut, roundTrip.Requests[3].VisibilityDisposition.Kind);
        Assert.Equal(R0VisibilityDispositionKind.Aborted, roundTrip.Requests[6].VisibilityDisposition.Kind);
        Assert.Equal(R0InternalDispositionKind.Dropped,
            roundTrip.Requests.Single(static request => request.RequestId == "r6").InternalDisposition.Kind);

        AssertInvalid(roundTrip with
        {
            Requests = roundTrip.Requests.Select(request => request.RequestId == "r3"
                ? request with { VisibilityDisposition = R0VisibilityDisposition.NotVisible() }
                : request).ToArray(),
        });
        AssertInvalid(roundTrip with
        {
            Requests = roundTrip.Requests.Select(request => request.RequestId == "r7"
                ? request with { VisibilityDisposition = R0VisibilityDisposition.TimedOut() }
                : request).ToArray(),
        });
        AssertInvalid(roundTrip with
        {
            Requests = roundTrip.Requests.Select(request => request.RequestId == "r8"
                ? request with { VisibilityDisposition = R0VisibilityDisposition.TimedOut() }
                : request).ToArray(),
        });
        AssertInvalid(roundTrip with
        {
            Attempts = [roundTrip.Attempts[0] with
            {
                Validity = new R0AttemptValidity((R0AttemptValidityKind)999, null),
            }, roundTrip.Attempts[1]],
        });

        var baseline = RequiredWorkloadPairs();
        var performanceFailure = CreatePair(R0WorkloadCase.Cold, 1, mosaicaInputs: [6_000]);
        var summary = CalculateSummary(ReplacePair(baseline, performanceFailure), new R0SummaryLimits(16.67))
            .For(R0WorkloadCase.Cold);
        Assert.Equal(3, summary.ValidPairCount);
        Assert.False(summary.PairResults[0].AbsoluteGatePassed,
            "A timed-out but measurement-valid request is a performance failure, not an invalid attempt.");
        Assert.False(summary.Passed);
    }

    [Fact]
    public void A7_ValidTimeoutRawPreservesPartialSamplesAndProducesPerformanceFailureSummary()
    {
        var baseline = RequiredWorkloadPairs();
        var latencyPair = baseline.Single(static pair => pair.Workload == R0WorkloadCase.Latency && pair.PairOrdinal == 1);
        var partialLatency = latencyPair.Mosaica with
        {
            InputToVisibleMilliseconds = Enumerable.Repeat(80d, 59).ToArray(),
            Correlation = CreateTerminalCorrelation(
                latencyPair.Mosaica.RunId,
                latencyPair.Mosaica.AttemptId,
                successfulVisibleRequests: 59,
                terminalDisposition: R0InternalDisposition.MeasurementDeadlineBeforeAccept(),
                terminalVisibility: R0VisibilityDisposition.TimedOut("step 60 deadline")),
        };
        var partialPair = latencyPair with { Mosaica = partialLatency };
        partialPair.Validate();
        var partialJson = R0ProtocolJson.Serialize(partialPair);
        var partialRoundTrip = R0ProtocolJson.Deserialize<R0RawMeasurement>(partialJson);
        Assert.Equal(partialJson, R0ProtocolJson.Serialize(partialRoundTrip));
        Assert.Equal(59, partialRoundTrip.Mosaica.InputToVisibleMilliseconds.Count);
        Assert.Equal(R0AttemptValidityKind.Valid, partialRoundTrip.Mosaica.Validity.Kind);

        var partialSummary = CalculateSummary(ReplacePair(baseline, partialRoundTrip), new R0SummaryLimits(16.67));
        var latencySummary = partialSummary.For(R0WorkloadCase.Latency);
        var latencyPairResult = latencySummary.PairResults.Single(static result => result.PairOrdinal == 1);
        Assert.True(latencyPairResult.Valid);
        Assert.False(latencyPairResult.Passed);
        Assert.Contains(latencyPairResult.PerformanceFailures,
            static failure => failure.Reason == "MeasurementDeadlineBeforeAccept");
        Assert.False(latencySummary.Passed);
        var summaryJson = R0ProtocolJson.Serialize(partialSummary);
        var summaryRoundTrip = R0ProtocolJson.Deserialize<R0PerformanceSummary>(summaryJson);
        Assert.Equal(summaryJson, R0ProtocolJson.Serialize(summaryRoundTrip));
        Assert.Contains(summaryRoundTrip.For(R0WorkloadCase.Latency).PairResults.Single(static result => result.PairOrdinal == 1)
                .PerformanceFailures,
            static failure => failure.VisibilityDisposition == R0VisibilityDispositionKind.TimedOut);

        var freshPairs = baseline.Where(static pair => pair.Workload != R0WorkloadCase.FreshProcess).ToList();
        foreach (var pair in baseline.Where(static pair => pair.Workload == R0WorkloadCase.FreshProcess))
        {
            var noVisibleRun = pair.Mosaica with
            {
                InputToVisibleMilliseconds = [],
                Correlation = CreateTerminalCorrelation(
                    pair.Mosaica.RunId,
                    pair.Mosaica.AttemptId,
                    successfulVisibleRequests: 0,
                    terminalDisposition: R0InternalDisposition.MeasurementDeadlineBeforeAccept(),
                    terminalVisibility: R0VisibilityDisposition.TimedOut("fresh visible deadline")),
            };
            var failedRaw = pair with { Mosaica = noVisibleRun };
            failedRaw.Validate();
            var json = R0ProtocolJson.Serialize(failedRaw);
            Assert.Equal(json, R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0RawMeasurement>(json)));
            freshPairs.Add(failedRaw);
        }

        var freshSummary = CalculateSummary(freshPairs, new R0SummaryLimits(16.67)).For(R0WorkloadCase.FreshProcess);
        Assert.Equal(3, freshSummary.ValidPairCount);
        Assert.Null(freshSummary.P50InputToVisibleMilliseconds);
        Assert.Null(freshSummary.P95InputToVisibleMilliseconds);
        Assert.False(freshSummary.Passed);
        Assert.All(freshSummary.PairResults, static result =>
        {
            Assert.True(result.Valid);
            Assert.False(result.Passed);
            Assert.Contains(result.PerformanceFailures, static failure => failure.VisibilityDisposition == R0VisibilityDispositionKind.TimedOut);
        });

        var throughputPair = baseline.Single(static pair => pair.Workload == R0WorkloadCase.ThroughputPan
            && pair.PairOrdinal == 1);
        var throughputRun = throughputPair.Mosaica;
        var timedOutRequests = Enumerable.Range(1, 3).Select(sequence =>
        {
            var requestId = $"{throughputRun.RunId}-timeout-{sequence}";
            return new R0RequestRecord(
                R0ProtocolSchema.CurrentVersion,
                throughputRun.RunId,
                requestId,
                sequence,
                R0InternalDisposition.MeasurementDeadlineBeforeAccept(),
                R0VisibilityDisposition.TimedOut($"request {sequence} deadline"),
                Digest($"{requestId}-camera"),
                null,
                null,
                null);
        }).ToArray();
        var noVisibleThroughput = throughputRun with
        {
            InputToVisibleMilliseconds = [],
            Correlation = new R0CorrelationBatch(
                R0ProtocolSchema.CurrentVersion,
                throughputRun.RunId,
                timedOutRequests,
                [new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, throughputRun.RunId,
                    throughputRun.AttemptId, R0AttemptValidity.Valid())],
                []),
        };
        Assert.Throws<R0ProtocolValidationException>(() => (throughputRun with
        {
            InputToVisibleMilliseconds = [],
        }).Validate(throughputPair.Workload));
        Assert.Throws<R0ProtocolValidationException>(() => (noVisibleThroughput with
        {
            VisibleGapMilliseconds = [],
        }).Validate(throughputPair.Workload));
        Assert.Throws<R0ProtocolValidationException>(() => (noVisibleThroughput with
        {
            CadenceFps = [],
        }).Validate(throughputPair.Workload));
        var noVisiblePair = throughputPair with { Mosaica = noVisibleThroughput };
        noVisiblePair.Validate();
        var noVisibleJson = R0ProtocolJson.Serialize(noVisiblePair);
        var noVisibleRoundTrip = R0ProtocolJson.Deserialize<R0RawMeasurement>(noVisibleJson);
        Assert.Equal(noVisibleJson, R0ProtocolJson.Serialize(noVisibleRoundTrip));
        Assert.Empty(noVisibleRoundTrip.Mosaica.InputToVisibleMilliseconds);
        Assert.All(noVisibleRoundTrip.Mosaica.Correlation!.Requests, static request =>
            Assert.Equal(R0VisibilityDispositionKind.TimedOut, request.VisibilityDisposition.Kind));
        Assert.Equal(0, noVisibleRoundTrip.Mosaica.Correlation.Requests.Count(static request =>
            request.VisibilityDisposition.Kind == R0VisibilityDispositionKind.Visible));
        Assert.Equal(3, noVisibleRoundTrip.Mosaica.PerformanceFailures.Count);

        var throughputSummary = CalculateSummary(ReplacePair(baseline, noVisibleRoundTrip), new R0SummaryLimits(16.67));
        var noVisibleResult = throughputSummary.For(R0WorkloadCase.ThroughputPan).PairResults
            .Single(static result => result.PairOrdinal == 1);
        Assert.True(noVisibleResult.Valid);
        Assert.False(noVisibleResult.Passed);
        Assert.Equal(3, noVisibleResult.PerformanceFailures.Count);
        var throughputSummaryJson = R0ProtocolJson.Serialize(throughputSummary);
        var throughputSummaryRoundTrip = R0ProtocolJson.Deserialize<R0PerformanceSummary>(throughputSummaryJson);
        Assert.Equal(throughputSummaryJson, R0ProtocolJson.Serialize(throughputSummaryRoundTrip));
        Assert.False(throughputSummaryRoundTrip.For(R0WorkloadCase.ThroughputPan).PairResults
            .Single(static result => result.PairOrdinal == 1).Passed);
    }

    [Fact]
    public void A4_PresentationRevisionIsIgnoredButEveryStableContentDifferenceIsDistinct()
    {
        var content = CreateStableIdentity();
        var first = new R0DrawObservation("run-1", 1, content);
        var second = new R0DrawObservation("run-1", 2, content);
        Assert.Equal(R0DrawClassification.Duplicate, R0DuplicateClassifier.Classify(first, second));

        AssertDistinct(content with { CameraChecksum = Digest("camera-2") });
        AssertDistinct(content with { Viewport = new R0ViewportSpec(1920, 1080, 1) });
        AssertDistinct(content with { SourceStyleRuntimeDigest = Digest("source-style-runtime-2") });
        AssertDistinct(content with { OrderedTileRevisions = [new R0TileRevision("tile-x", 2), new R0TileRevision("tile-2", 2)] });
        AssertDistinct(content with { OrderedTileRevisions = [new R0TileRevision("tile-1", 9), new R0TileRevision("tile-2", 2)] });
        AssertDistinct(content with { OrderedTileRevisions = [new R0TileRevision("tile-2", 2), new R0TileRevision("tile-1", 1)] });
        AssertDistinct(content with { LabelPlanDigest = Digest("labels-2") });
        AssertDistinct(content with { OverlayDigest = Digest("overlay-2") });

        void AssertDistinct(R0StableContentIdentity changed) =>
            Assert.Equal(R0DrawClassification.DistinctContent,
                R0DuplicateClassifier.Classify(first, new R0DrawObservation("run-1", 2, changed)));
    }

    [Fact]
    public void A6_WorkloadEqualityCoversEveryManifestFieldAndOrderedValue()
    {
        var manifest = CreateManifest();
        var workload = R0Workload.FromManifest(manifest);
        Assert.True(R0WorkloadComparer.Compare(workload, R0Workload.FromManifest(manifest)).IsEqual);
        var otherRun = manifest with
        {
            RunId = "run-2",
            Mosaica = new R0ToolIdentity("mosaica-2", "commit-2", Digest("different-mosaica")),
            MapLibre = new R0ToolIdentity("maplibre-2", "commit-3", Digest("different-maplibre")),
            Browser = new R0BrowserIdentity("other-browser", "99", "other-webgl"),
            Runtime = new R0RuntimeIdentity("other-runtime", "99.0", "arm64"),
            Machine = new R0MachineIdentity("other-os", "other-cpu", "64GiB", "other-gpu", "other-driver", "120Hz", "performance"),
        };
        Assert.True(R0WorkloadComparer.Compare(workload, R0Workload.FromManifest(otherRun)).IsEqual);

        AssertDifferent(manifest with { Assets = [manifest.Assets[0] with { SizeBytes = 124 }, manifest.Assets[1]] });
        AssertDifferent(manifest with { OrderedSources = [new R0SourceIdentity("source-3", 14), manifest.OrderedSources[1]] });
        AssertDifferent(manifest with { OrderedSources = [manifest.OrderedSources[0] with { MaxZoom = 15 }, manifest.OrderedSources[1]] });
        AssertDifferent(manifest with { OrderedSources = manifest.OrderedSources.Reverse().ToArray() });
        AssertDifferent(manifest with { OrderedStyleLayers = ["background-2", "roads", "labels"] });
        AssertDifferent(manifest with { VisibleStyleLayers = ["background", "roads"] });
        Assert.Throws<R0ProtocolValidationException>(() => (manifest with
        {
            VisibleStyleLayers = ["roads", "unknown-layer"],
        }).Validate());
        AssertDifferent(manifest with { Viewport = new R0ViewportSpec(1920, 1080, 2) });
        AssertDifferent(manifest with { CameraTrace = [new R0CameraSpec(140, 35.6, 8, 0, 0)] });
        AssertDifferent(manifest with { TraceSeed = 43 });
        AssertDifferent(manifest with { Overlay = new R0OverlayWorkload([new R0OverlayItem("marker-2", R0OverlayKind.Marker, Digest("overlay-2"))]) });

        void AssertDifferent(R0RunManifest changed) =>
            Assert.False(R0WorkloadComparer.Compare(workload, R0Workload.FromManifest(changed)).IsEqual);
    }

    [Fact]
    public void A7_SummaryRequiresThreeValidPairsAndNeverPoolsAwayOneBadPair()
    {
        var limits = new R0SummaryLimits(16.67);
        var baseline = RequiredWorkloadPairs();
        var summary = CalculateSummary(baseline, limits);
        var cold = summary.For(R0WorkloadCase.Cold);
        Assert.Equal(3, cold.PairCount);
        Assert.Equal(3, cold.ValidPairCount);
        Assert.Equal(new[] { 1, 2, 3 }, cold.PairResults.Select(static result => result.PairOrdinal));
        Assert.True(cold.AbsoluteGatePassed);
        Assert.True(cold.RelativeGatePassed);
        Assert.Equal(3, summary.For(R0WorkloadCase.ThroughputPan).ValidPairCount);
        Assert.True(summary.For(R0WorkloadCase.ThroughputPan).CadenceGatePassed);

        var badPair = CreatePair(R0WorkloadCase.ThroughputPan, 1, mosaicaCadence: [29]);
        var badPairSummary = CalculateSummary(ReplacePair(baseline, badPair), limits).For(R0WorkloadCase.ThroughputPan);
        Assert.Equal(40, badPairSummary.MedianCadenceFps, 6);
        Assert.False(badPairSummary.PairResults.Single(static result => result.PairOrdinal == 1).CadenceGatePassed);
        Assert.False(badPairSummary.CadenceGatePassed, "Every AB/BA/AB pair has to pass independently.");

        var missingPair = CalculateSummary(baseline.Where(static pair =>
            pair.Workload != R0WorkloadCase.Cold || pair.PairOrdinal != 3).ToArray(), limits).For(R0WorkloadCase.Cold);
        Assert.Equal(2, missingPair.PairCount);
        Assert.False(missingPair.Passed);

        var secondCold = baseline.Single(static pair => pair.Workload == R0WorkloadCase.Cold && pair.PairOrdinal == 2);
        var invalidMapLibre = secondCold.MapLibre with
        {
            Validity = R0AttemptValidity.Invalid("cancelled"),
        };
        var invalidSide = CalculateSummary(ReplacePair(baseline, secondCold with { MapLibre = invalidMapLibre }), limits)
            .For(R0WorkloadCase.Cold);
        Assert.Equal(2, invalidSide.ValidPairCount);
        Assert.False(invalidSide.Passed);

        var firstCold = baseline.Single(static pair => pair.Workload == R0WorkloadCase.Cold && pair.PairOrdinal == 1);
        var invalidMosaica = firstCold.Mosaica with
        {
            Validity = R0AttemptValidity.Invalid("aborted"),
            AttemptId = secondCold.MapLibre.AttemptId,
        };
        Assert.Throws<R0ProtocolValidationException>(() => CalculateSummary(
            ReplacePair(baseline, firstCold with { Mosaica = invalidMosaica }), limits));
        Assert.Throws<R0ProtocolValidationException>(() => (secondCold with { Order = R0PairOrder.MosaicaThenMapLibre }).Validate());
    }

    [Fact]
    public void A7_RetryAttemptsPersistInvalidHistoryAndSelectTheFirstValidAttemptPerLogicalPair()
    {
        var baseline = RequiredWorkloadPairs();
        var invalidFirstAttempt = CreatePair(R0WorkloadCase.Cold, 1,
            mosaicaInputs: [9_000], mosaicaValid: false, attemptOrdinal: 1);
        var validRetry = CreatePair(R0WorkloadCase.Cold, 1,
            mosaicaInputs: [100], attemptOrdinal: 2);
        var rawAttempts = baseline
            .Where(static pair => pair.Workload != R0WorkloadCase.Cold || pair.PairOrdinal != 1)
            .Append(invalidFirstAttempt)
            .Append(validRetry)
            .ToArray();

        var rawBatchJson = R0ProtocolJson.Serialize(new R0RawMeasurementBatch(rawAttempts));
        var rawBatch = R0ProtocolJson.Deserialize<R0RawMeasurementBatch>(rawBatchJson);
        Assert.Equal(rawBatchJson, R0ProtocolJson.Serialize(rawBatch));
        var coldAttempts = rawBatch.Attempts
            .Where(static attempt => attempt.Workload == R0WorkloadCase.Cold && attempt.PairOrdinal == 1)
            .OrderBy(static attempt => attempt.AttemptOrdinal)
            .ToArray();
        Assert.Equal(new[] { 1, 2 }, coldAttempts.Select(static attempt => attempt.AttemptOrdinal));
        Assert.Equal(R0AttemptValidityKind.Invalid, coldAttempts[0].Mosaica.Validity.Kind);
        Assert.Equal(9_000, Assert.Single(coldAttempts[0].Mosaica.InputToVisibleMilliseconds));
        Assert.Equal(R0AttemptValidityKind.Valid, coldAttempts[1].Mosaica.Validity.Kind);

        var summary = CalculateSummary(rawBatch.Attempts.ToArray(), new R0SummaryLimits(16.67));
        var cold = summary.For(R0WorkloadCase.Cold);
        Assert.True(cold.PairCount == 3, "Retries remain inside their logical pair and do not inflate the denominator.");
        Assert.Equal(3, cold.ValidPairCount);
        Assert.Equal(100, cold.P50InputToVisibleMilliseconds);
        Assert.Equal(100, cold.P95InputToVisibleMilliseconds);
        Assert.Equal(new[] { 1, 2, 3 }, cold.PairResults.Select(static result => result.PairOrdinal));
        var selectedRetry = cold.PairResults.Single(static result => result.PairOrdinal == 1);
        Assert.Equal(validRetry.PairId, selectedRetry.PairId);
        Assert.Equal(2, selectedRetry.AttemptOrdinal);
        Assert.Equal(2, selectedRetry.AttemptCount);
        Assert.True(cold.Passed);

        var fourthAttempt = CreatePair(R0WorkloadCase.Cold, 1, attemptOrdinal: 4);
        Assert.Throws<R0ProtocolValidationException>(() => new R0RawMeasurementBatch(
            [invalidFirstAttempt,
                CreatePair(R0WorkloadCase.Cold, 1, attemptOrdinal: 2, mosaicaValid: false),
                CreatePair(R0WorkloadCase.Cold, 1, attemptOrdinal: 3, mosaicaValid: false),
                fourthAttempt]).Validate());

        var duplicateOrdinal = CreatePair(R0WorkloadCase.Cold, 1) with
        {
            PairId = "cold-1-duplicate-attempt",
            Mosaica = CreatePair(R0WorkloadCase.Cold, 1).Mosaica with
            {
                RunId = "cold-1-duplicate-m-run",
                AttemptId = "cold-1-duplicate-m-attempt",
            },
            MapLibre = CreatePair(R0WorkloadCase.Cold, 1).MapLibre with
            {
                RunId = "cold-1-duplicate-l-run",
                AttemptId = "cold-1-duplicate-l-attempt",
            },
        };
        Assert.Throws<R0ProtocolValidationException>(() => new R0RawMeasurementBatch(
            [CreatePair(R0WorkloadCase.Cold, 1, mosaicaValid: false), duplicateOrdinal]).Validate());

        Assert.Throws<R0ProtocolValidationException>(() => new R0RawMeasurementBatch(
            [CreatePair(R0WorkloadCase.Cold, 1), CreatePair(R0WorkloadCase.Cold, 1, attemptOrdinal: 2, mosaicaValid: false)]).Validate());
    }

    [Fact]
    public void A7_InstrumentationOverheadUsesMatchedClockWorkloadCacheAckAndTotalGate()
    {
        var pairs = CreateOverheadPairs();
        var summary = R0InstrumentationOverheadCalculator.Calculate(pairs, ExpectedWorkloadDigest());
        Assert.True(summary.IsValid);
        Assert.Equal(5, summary.PairResults.Count);
        Assert.Equal(0.04, summary.Mosaica.TotalIncrease, 8);
        Assert.Null(summary.MapLibre.CollectorIncrease);

        var mapLibreC0C1Differ = R0InstrumentationOverheadCalculator.Calculate(
            CreateOverheadPairs(mapLibreC0C1TimesDiffer: true), ExpectedWorkloadDigest());
        Assert.Null(mapLibreC0C1Differ.MapLibre.CollectorIncrease);
        Assert.NotEqual(mapLibreC0C1Differ.MapLibre.C0MedianMilliseconds,
            mapLibreC0C1Differ.MapLibre.C1MedianMilliseconds);

        var totalOverhead = R0InstrumentationOverheadCalculator.Calculate(
            CreateOverheadPairs(totalOverheadExceeded: true), ExpectedWorkloadDigest());
        Assert.False(totalOverhead.IsValid);
        Assert.Equal(new[] { "MosaicaTotalOverheadExceeded" }, totalOverhead.InvalidReasons);
        Assert.InRange(totalOverhead.Mosaica.CollectorIncrease!.Value, 0, 0.05);
        Assert.InRange(totalOverhead.Mosaica.ProbeIncrease, 0, 0.05);
        Assert.InRange(totalOverhead.Mosaica.CaptureIncrease, 0, 0.05);
        var invalidSummaryJson = R0ProtocolJson.Serialize(totalOverhead);
        Assert.Equal(invalidSummaryJson,
            R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0InstrumentationOverheadSummary>(invalidSummaryJson)));
        var alteredPairResults = totalOverhead.PairResults.Select(pair => pair with
        {
            Mosaica = pair.Mosaica with
            {
                C3MedianMilliseconds = pair.Mosaica.C3MedianMilliseconds + 1,
                CaptureIncrease = (pair.Mosaica.C3MedianMilliseconds + 1) / pair.Mosaica.C2MedianMilliseconds - 1,
                TotalIncrease = (pair.Mosaica.C3MedianMilliseconds + 1) / pair.Mosaica.C0MedianMilliseconds - 1,
            },
        }).ToArray();
        Assert.Throws<R0ProtocolValidationException>(() => (totalOverhead with
        {
            PairResults = alteredPairResults,
        }).Validate());

        var first = pairs[0];
        var c0 = first.MosaicaRuns[0];
        var c0FirstStep = c0.Steps[0];
        var otherProcess = c0FirstStep.InputIssued.Origin.ProcessId == "test-process" ? "other-process" : "test-process";
        var clockMismatch = c0FirstStep with
        {
            InputIssued = ClockPoint(c0.RunId, c0FirstStep.InputIssued.Timestamp,
                R0ClockAcquisitionPoint.InputIssued, domainId: $"stopwatch:{otherProcess}", processId: otherProcess),
            EngineSettledAck = ClockPoint(c0.RunId, c0FirstStep.EngineSettledAck.Timestamp,
                R0ClockAcquisitionPoint.EngineSettledAck, domainId: $"stopwatch:{otherProcess}", processId: otherProcess),
        };
        var clockMismatchPairs = pairs.ToArray();
        clockMismatchPairs[0] = first with
        {
            MosaicaRuns = [c0 with { Steps = [clockMismatch, .. c0.Steps.Skip(1)] }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            clockMismatchPairs, ExpectedWorkloadDigest()));

        var workloadMismatchPairs = pairs.ToArray();
        workloadMismatchPairs[0] = first with
        {
            MosaicaRuns = [c0 with { WorkloadDigest = Digest("other-workload") }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            workloadMismatchPairs, ExpectedWorkloadDigest()));

        var ackMismatchPairs = pairs.ToArray();
        ackMismatchPairs[0] = first with
        {
            MosaicaRuns = [c0 with { AckContract = R0EngineSettledAckContract.Unknown }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            ackMismatchPairs, ExpectedWorkloadDigest()));

        var cacheMismatchPairs = pairs.ToArray();
        cacheMismatchPairs[0] = first with
        {
            MosaicaRuns = [c0 with { InitialCacheDigest = Digest("other-cache") }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            cacheMismatchPairs, ExpectedWorkloadDigest()));

        var cameraMismatchPairs = pairs.ToArray();
        cameraMismatchPairs[0] = first with
        {
            MosaicaRuns = [c0 with
            {
                Steps = [c0.Steps[0] with { CameraChecksum = Digest("wrong-camera") }, .. c0.Steps.Skip(1)],
            }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            cameraMismatchPairs, ExpectedWorkloadDigest()));

        var wrongAckBoundary = pairs.ToArray();
        var wrongBoundaryStep = c0.Steps[0] with
        {
            EngineSettledAck = c0.Steps[0].EngineSettledAck with
            {
                AcquisitionPoint = R0ClockAcquisitionPoint.CaptureAnalysisCompleted,
            },
        };
        wrongAckBoundary[0] = first with
        {
            MosaicaRuns = [c0 with { Steps = [wrongBoundaryStep, .. c0.Steps.Skip(1)] }, .. first.MosaicaRuns.Skip(1)],
        };
        Assert.Throws<R0ProtocolValidationException>(() => R0InstrumentationOverheadCalculator.Calculate(
            wrongAckBoundary, ExpectedWorkloadDigest()));
    }

    [Fact]
    public void A7_EachPairEvaluatesItsOwnLatencyGapAndCadenceBoundaries()
    {
        var limits = new R0SummaryLimits(16.67);
        var baseline = RequiredWorkloadPairs();
        AssertLatency(R0WorkloadCase.FreshProcess, 5_000, 5_000, true, true);
        AssertLatency(R0WorkloadCase.FreshProcess, 5_000.001, 5_000, false, true);
        AssertLatency(R0WorkloadCase.Cold, 5_000, 5_000, true, true);
        AssertLatency(R0WorkloadCase.Cold, 5_000.001, 5_000, false, true);
        AssertLatency(R0WorkloadCase.Cold, 125, 100, true, true);
        AssertLatency(R0WorkloadCase.Cold, 125.001, 100, true, false);
        AssertLatency(R0WorkloadCase.Warm, 1_500, 2_000, true, true);
        AssertLatency(R0WorkloadCase.Warm, 1_500.001, 2_000, false, true);
        AssertLatency(R0WorkloadCase.Warm, 1_250, 1_000, true, true);
        AssertLatency(R0WorkloadCase.Warm, 1_250.001, 1_000, true, false);
        AssertLatency(R0WorkloadCase.Latency, 100, 120, true, true);
        AssertLatency(R0WorkloadCase.Latency, 100.001, 120, false, true);
        AssertLatency(R0WorkloadCase.Latency, 76.67, 60, true, true);
        AssertLatency(R0WorkloadCase.Latency, 76.671, 60, true, false);
        AssertLatency(R0WorkloadCase.Overlay, 5_000, 5_000, true, true);
        AssertLatency(R0WorkloadCase.Overlay, 5_000.001, 5_000, false, true);

        AssertThroughput(R0WorkloadCase.ThroughputPan, 250, 250, 40, 32, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 250.001, 250, 40, 32, false, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 125, 100, 40, 32, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 125.001, 100, 40, 32, true, false, true);
        AssertThroughput(R0WorkloadCase.ThroughputZoom, 125, 100, 40, 32, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputZoom, 125.001, 100, 40, 32, true, false, true);
        AssertThroughput(R0WorkloadCase.ThroughputPanZoom, 100, 100, 30, 30, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPanZoom, 100, 100, 30, 29.999, false, true, false);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 40, 32, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 40, 31.999, true, true, false);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 120, 96, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 120, 95.999, true, true, false);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 80, 64, true, true, true);
        AssertThroughput(R0WorkloadCase.ThroughputPan, 100, 100, 80, 50, true, true, false);
        var sixtyHertzPair = CreatePair(R0WorkloadCase.ThroughputPan, 1,
            mapLibreCadence: [80], mosaicaCadence: [50]);
        var sixtyHertzGate = CalculateSummary(ReplacePair(baseline, sixtyHertzPair),
                new R0SummaryLimits(1_000d / 60))
            .For(R0WorkloadCase.ThroughputPan).PairResults.Single(static result => result.PairOrdinal == 1);
        Assert.False(sixtyHertzGate.CadenceGatePassed,
            "At a 60 Hz display, 50 fps is below 80% of the 80 fps reference median (64 fps). A refresh cap must not lower that threshold.");
        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.ThroughputPan, 1, mapLibreCadence: [29.999]).Validate());

        void AssertLatency(R0WorkloadCase workload, double mosaica, double mapLibre, bool absolute, bool relative)
        {
            var pair = CreatePair(workload, 1, mosaicaInputs: [mosaica], mapLibreInputs: [mapLibre]);
            var result = CalculateSummary(ReplacePair(baseline, pair), limits)
                .For(workload).PairResults.Single(static value => value.PairOrdinal == 1);
            Assert.Equal(absolute, result.AbsoluteGatePassed);
            Assert.Equal(relative, result.RelativeGatePassed);
        }

        void AssertThroughput(
            R0WorkloadCase workload,
            double mosaicaGap,
            double mapLibreGap,
            double mapLibreCadence,
            double mosaicaCadence,
            bool absolute,
            bool relative,
            bool cadence)
        {
            var pair = CreatePair(workload, 1, mosaicaGaps: [mosaicaGap], mapLibreGaps: [mapLibreGap],
                mosaicaCadence: [mosaicaCadence], mapLibreCadence: [mapLibreCadence]);
            var result = CalculateSummary(ReplacePair(baseline, pair), limits)
                .For(workload).PairResults.Single(static value => value.PairOrdinal == 1);
            Assert.Equal(absolute, result.AbsoluteGatePassed);
            Assert.Equal(relative, result.RelativeGatePassed);
            Assert.Equal(cadence, result.CadenceGatePassed);
        }
    }

    [Fact]
    public void A7_PairWorkloadDigestsMustMatchEachOtherAndTheExpectedWorkload()
    {
        var pair = CreatePair(R0WorkloadCase.Cold, 1);
        pair.Validate();
        var changedCamera = pair.MapLibre with { WorkloadDigest = R0Workload.FromManifest(
            CreateManifest() with { CameraTrace = [new R0CameraSpec(140, 35.6, 8, 0, 0)] }).WorkloadDigest };
        Assert.NotEqual(ExpectedWorkloadDigest(), changedCamera.WorkloadDigest);
        Assert.Throws<R0ProtocolValidationException>(() => (pair with { MapLibre = changedCamera }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => pair.Validate(Digest("another-workload")));
        Assert.Throws<R0ProtocolValidationException>(() => CalculateSummary(
            [pair], new R0SummaryLimits(16.67), R0WorkloadCase.Cold, Digest("another-workload")));
        Assert.Throws<R0ProtocolValidationException>(() => CalculateSummary(
            ReplacePair(RequiredWorkloadPairs(), pair with { MapLibre = changedCamera }), new R0SummaryLimits(16.67)));

        var otherExpected = Digest("different-pair-workload");
        var secondPair = RequiredWorkloadPairs().Single(static item => item.Workload == R0WorkloadCase.Cold && item.PairOrdinal == 2);
        var bothSidesDifferent = secondPair with
        {
            Mosaica = secondPair.Mosaica with { WorkloadDigest = otherExpected },
            MapLibre = secondPair.MapLibre with { WorkloadDigest = otherExpected },
        };
        bothSidesDifferent.Validate();
        Assert.Throws<R0ProtocolValidationException>(() => CalculateSummary(
            ReplacePair(RequiredWorkloadPairs(), bothSidesDifferent), new R0SummaryLimits(16.67)));
    }

    [Fact]
    public void A7_WorkloadSampleCardinalityIsExactPerImplementation()
    {
        foreach (var workload in new[]
                 { R0WorkloadCase.FreshProcess, R0WorkloadCase.Cold, R0WorkloadCase.Warm, R0WorkloadCase.Overlay })
        {
            Assert.Throws<R0ProtocolValidationException>(() => CreatePair(workload, 1, mosaicaInputs: []).Validate());
            Assert.Throws<R0ProtocolValidationException>(() => CreatePair(workload, 1, mapLibreInputs: [10, 11]).Validate());
        }

        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.Latency, 1, mosaicaInputs: Enumerable.Repeat(80d, 59).ToArray()).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.Latency, 1, mapLibreInputs: Enumerable.Repeat(80d, 61).ToArray()).Validate());
        CreatePair(R0WorkloadCase.Latency, 1,
            mosaicaInputs: Enumerable.Repeat(80d, 60).ToArray(),
            mapLibreInputs: Enumerable.Repeat(80d, 60).ToArray()).Validate();

        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.ThroughputPan, 1, mosaicaInputs: []).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.ThroughputPan, 1, mapLibreGaps: []).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => CreatePair(
            R0WorkloadCase.ThroughputPan, 1, mosaicaCadence: []).Validate());
        Assert.Throws<R0ProtocolValidationException>(() =>
            (CreatePair(R0WorkloadCase.ThroughputPan, 1) with { DurationSeconds = 9 }).Validate());
    }

    [Fact]
    public void A7_InvalidAttemptsRetainPartialSamplesButDoNotCountTowardSummaryGates()
    {
        var baseline = RequiredWorkloadPairs();
        var pair = baseline.Single(static value => value.Workload == R0WorkloadCase.Latency && value.PairOrdinal == 3);
        var invalidPair = pair with
        {
            Mosaica = pair.Mosaica with
            {
                Validity = R0AttemptValidity.Invalid("capture dropped"),
                InputToVisibleMilliseconds = [99_999],
                VisibleGapMilliseconds = [],
                CadenceFps = [],
            },
            MapLibre = pair.MapLibre with
            {
                Validity = R0AttemptValidity.Invalid("capture occluded"),
                InputToVisibleMilliseconds = [],
                VisibleGapMilliseconds = [],
                CadenceFps = [],
            },
        };
        invalidPair.Validate();
        var json = R0ProtocolJson.Serialize(invalidPair);
        var roundTrip = R0ProtocolJson.Deserialize<R0RawMeasurement>(json);
        Assert.Equal(json, R0ProtocolJson.Serialize(roundTrip));
        Assert.Single(roundTrip.Mosaica.InputToVisibleMilliseconds);
        Assert.Empty(roundTrip.MapLibre.InputToVisibleMilliseconds);

        var latency = CalculateSummary(ReplacePair(baseline, roundTrip), new R0SummaryLimits(16.67))
            .For(R0WorkloadCase.Latency);
        Assert.Equal(3, latency.PairCount);
        Assert.Equal(2, latency.ValidPairCount);
        Assert.Equal(2, latency.PassingPairCount);
        Assert.Equal(80, latency.P50InputToVisibleMilliseconds);
        Assert.False(latency.Passed, "An invalid partial attempt is excluded from the denominator and cannot replace the required third valid pair.");

        Assert.Throws<R0ProtocolValidationException>(() => (invalidPair with
        {
            Mosaica = invalidPair.Mosaica with { InputToVisibleMilliseconds = [double.NaN] },
        }).Validate());
    }

    [Fact]
    public void A7_SteadyRunKeepsCheckpointGatesIndependentFromMissingOrDelayedRawTrend()
    {
        var resources = new R0SteadyResourceSnapshot(
            1, 0, 1, 1, 1, 10, 10, 12, 0, 0, 1, 0, 64, 64 * R0ProtocolSchema.MiB,
            24 * R0ProtocolSchema.MiB, 96 * R0ProtocolSchema.MiB, 64, 16_000_000, 6_291_456, 0,
            1, 64 * R0ProtocolSchema.MiB, 1, 96 * R0ProtocolSchema.MiB);
        var steady = CreateSteady(
            resources with { TileReadyCount = 11, TileRetiredProtectedCount = 1, GlyphManagedEntries = 4 },
            resources with { GlyphManagedEntries = 5 },
            measurementResources: resources);
        steady.Validate();
        Assert.True(steady.PerformanceGatePassed);
        Assert.False(steady.Start.StableOwnerStateEquals(steady.End), "Pre-warm-up and post-measurement snapshots are not the steady-state comparison endpoints.");
        Assert.Equal(steady.StartStopwatchTicks + (60 * steady.StopwatchFrequency), steady.MeasurementWindowStartStopwatchTicks);
        Assert.Equal(steady.MeasurementWindowStartStopwatchTicks + (240 * steady.StopwatchFrequency), steady.MeasurementWindowEndStopwatchTicks);
        Assert.Equal(steady.MeasurementWindowStartStopwatchTicks, steady.Checkpoints[0].StopwatchTicks);
        Assert.Equal(steady.MeasurementWindowEndStopwatchTicks, steady.Checkpoints[^1].StopwatchTicks);
        Assert.Equal(5, steady.QuiescenceDeadlineSeconds);
        Assert.Equal(new[] { 1, 2, 3 }, steady.ExpectedCycles.Select(static cycle => cycle.CycleOrdinal));
        Assert.True(steady.EndStopwatchTicks > steady.StartStopwatchTicks + (300 * steady.StopwatchFrequency));

        var badCoverage = resources with { TileReadyCount = 11, TileReadyCurrentCount = 11, TileCoverageDistinctCoordinateCount = 10 };
        var coverageFailure = steady with
        {
            Checkpoints = [steady.Checkpoints[0] with { Resources = badCoverage }, .. steady.Checkpoints.Skip(1)],
        };
        coverageFailure.Validate();
        Assert.False(coverageFailure.PerformanceGatePassed);
        Assert.Contains("measurement-start:CurrentReadyTilesExceedCoverage", coverageFailure.PerformanceFailureReasons);
        var coverageFailureJson = R0ProtocolJson.Serialize(coverageFailure);
        var coverageFailureRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(coverageFailureJson);
        Assert.Equal(coverageFailureJson, R0ProtocolJson.Serialize(coverageFailureRoundTrip));
        Assert.False(coverageFailureRoundTrip.PerformanceGatePassed);
        Assert.Contains("measurement-start:CurrentReadyTilesExceedCoverage", coverageFailureRoundTrip.PerformanceFailureReasons);
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[0] with
            {
                Resources = badCoverage with { TileReadyCount = 12 },
            }, .. steady.Checkpoints.Skip(1)],
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[0] with
            {
                Resources = badCoverage with { TileReadyCurrentCount = -1 },
            }, .. steady.Checkpoints.Skip(1)],
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[0] with { StopwatchTicks = 159_999 }, steady.Checkpoints[^1]],
        }).Validate());
        var missingMiddleCycle = steady with { Checkpoints = [steady.Checkpoints[0], steady.Checkpoints[^1]] };
        missingMiddleCycle.Validate();
        Assert.False(missingMiddleCycle.PerformanceGatePassed);
        Assert.Contains("Cycle2:CheckpointMissing", missingMiddleCycle.PerformanceFailureReasons);
        var missingCycleJson = R0ProtocolJson.Serialize(missingMiddleCycle);
        var missingCycleRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(missingCycleJson);
        Assert.Equal(missingCycleJson, R0ProtocolJson.Serialize(missingCycleRoundTrip));
        Assert.Contains("Cycle2:CheckpointMissing", missingCycleRoundTrip.PerformanceFailureReasons);
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            MeasurementWindowStartStopwatchTicks = steady.MeasurementWindowStartStopwatchTicks - 1,
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            MeasurementWindowEndStopwatchTicks = steady.MeasurementWindowEndStopwatchTicks + 1,
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { QuiescenceDeadlineSeconds = 5.01 }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            ExpectedCycles = [steady.ExpectedCycles[0] with { ScheduledOffsetSeconds = 1 }, .. steady.ExpectedCycles.Skip(1)],
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[0] with { Quiescent = false }, steady.Checkpoints[^1]],
        }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { EndStopwatchTicks = 399_999 }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { StartStopwatchTicks = 160_001 }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[^1], steady.Checkpoints[0]],
        }).Validate());
        var emptyTrend = steady with { RawTrend = [] };
        emptyTrend.Validate();
        var missingTrend = steady with
        {
            RawTrend = steady.RawTrend.Where(static point => point.SlotOrdinal != 120).ToArray(),
        };
        missingTrend.Validate();
        Assert.Equal(steady.Checkpoints.ToArray(), missingTrend.Checkpoints.ToArray());
        Assert.True(missingTrend.Checkpoints[0].Resources.StableOwnerStateEquals(missingTrend.Checkpoints[^1].Resources));
        var missingTrendJson = R0ProtocolJson.Serialize(missingTrend);
        Assert.Equal(missingTrendJson, R0ProtocolJson.Serialize(R0ProtocolJson.Deserialize<R0SteadyRun>(missingTrendJson)));
        var trendGap = steady.RawTrend.ToArray();
        trendGap[10] = trendGap[10] with { ScheduledOffsetSeconds = 11 };
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { RawTrend = trendGap }).Validate());
        var duplicateSlot = steady.RawTrend.ToArray();
        duplicateSlot[10] = duplicateSlot[10] with { SlotOrdinal = 11 };
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { RawTrend = duplicateSlot }).Validate());
        var delayedTrend = steady.RawTrend.Select(point => point.SlotOrdinal >= 11
            ? point with { ObservedStopwatchTicks = point.ObservedStopwatchTicks + 1_500 }
            : point).ToArray();
        var delayedRun = steady with
        {
            EndStopwatchTicks = steady.EndStopwatchTicks + 1_500,
            RawTrend = delayedTrend,
        };
        delayedRun.Validate();
        Assert.Equal(steady.RawTrend.Count, delayedRun.RawTrend.Count);
        var delayedSlotTick = steady.Checkpoints[0].StopwatchTicks
            + (steady.StopwatchFrequency * delayedRun.RawTrend[11].ScheduledOffsetSeconds);
        Assert.True(delayedRun.RawTrend[11].ObservedStopwatchTicks > delayedSlotTick + steady.StopwatchFrequency);
        Assert.Equal(steady.Checkpoints.ToArray(), delayedRun.Checkpoints.ToArray());
        Assert.True(delayedRun.Checkpoints[0].Resources.StableOwnerStateEquals(delayedRun.Checkpoints[^1].Resources));

        var afterRunEnd = steady.RawTrend.ToArray();
        afterRunEnd[^1] = afterRunEnd[^1] with { ObservedStopwatchTicks = steady.EndStopwatchTicks + 1 };
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { RawTrend = afterRunEnd }).Validate());
        var reversedObservations = steady.RawTrend.ToArray();
        reversedObservations[10] = reversedObservations[10] with { ObservedStopwatchTicks = reversedObservations[11].ObservedStopwatchTicks + 1 };
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { RawTrend = reversedObservations }).Validate());
        var negativeObservation = steady.RawTrend.ToArray();
        negativeObservation[0] = negativeObservation[0] with { ObservedStopwatchTicks = -1 };
        Assert.Throws<R0ProtocolValidationException>(() => (steady with { RawTrend = negativeObservation }).Validate());
        Assert.Throws<R0ProtocolValidationException>(() => (steady with
        {
            Checkpoints = [steady.Checkpoints[0], steady.Checkpoints[^1] with { Quiescent = false }],
        }).Validate());
        var mismatchedSteadyEnd = steady.Checkpoints[^1] with
        {
            Resources = steady.Checkpoints[^1].Resources with { GlyphManagedEntries = 3 },
        };
        var mismatchedSteadyEndpoints = steady with
        {
            Checkpoints = [steady.Checkpoints[0], steady.Checkpoints[1], mismatchedSteadyEnd],
        };
        mismatchedSteadyEndpoints.Validate();
        Assert.False(mismatchedSteadyEndpoints.PerformanceGatePassed);
        Assert.Contains("SteadyWindowEndpointStateMismatch", mismatchedSteadyEndpoints.PerformanceFailureReasons);

        var overLimitResources = resources with { GlyphNativeAtlasPixels = (16 * R0ProtocolSchema.MiB) + 1 };
        var nonblockingOverLimit = steady with
        {
            NonblockingObservations = [new R0SteadyResourceObservation(
                2,
                steady.MeasurementWindowStartStopwatchTicks + (120 * steady.StopwatchFrequency) + 1_000,
                overLimitResources with
                {
                    AdapterActiveTransactions = 2,
                    AdapterAcceptedOwners = 5,
                    TileReadyCount = 11,
                    TileReadyCurrentCount = 11,
                    TileCoverageDistinctCoordinateCount = 10,
                })],
        };
        nonblockingOverLimit.Validate();
        Assert.True(nonblockingOverLimit.PerformanceGatePassed,
            "Transient nonquiescent resource observations are retained but do not participate in blocking limits.");
        var nonblockingJson = R0ProtocolJson.Serialize(nonblockingOverLimit);
        var nonblockingRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(nonblockingJson);
        Assert.Equal(nonblockingJson, R0ProtocolJson.Serialize(nonblockingRoundTrip));
        Assert.Single(nonblockingRoundTrip.NonblockingObservations);
        Assert.True(nonblockingRoundTrip.NonblockingObservations[0].Resources.TileReadyCurrentCount
            > nonblockingRoundTrip.NonblockingObservations[0].Resources.TileCoverageDistinctCoordinateCount);
        Assert.True(nonblockingRoundTrip.PerformanceGatePassed);

        var overLimitSteady = steady with
        {
            Checkpoints = [
                steady.Checkpoints[0] with { Resources = overLimitResources },
                steady.Checkpoints[1],
                steady.Checkpoints[^1] with { Resources = overLimitResources },
            ],
        };
        overLimitSteady.Validate();
        Assert.False(overLimitSteady.PerformanceGatePassed);
        var overLimitJson = R0ProtocolJson.Serialize(overLimitSteady);
        var overLimitRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(overLimitJson);
        Assert.Equal(overLimitJson, R0ProtocolJson.Serialize(overLimitRoundTrip));
        Assert.Contains(overLimitRoundTrip.PerformanceFailureReasons,
            static reason => reason.Contains("GlyphNativeLimitExceeded", StringComparison.Ordinal));

        var middleCycle = steady.Checkpoints[1];
        var middleCycleSchedule = steady.ExpectedCycles.Single(cycle => cycle.CycleOrdinal == middleCycle.CycleOrdinal);
        var cycleDeadlineTicks = steady.MeasurementWindowStartStopwatchTicks
            + (middleCycleSchedule.ScheduledOffsetSeconds * steady.StopwatchFrequency)
            + (long)(steady.QuiescenceDeadlineSeconds * steady.StopwatchFrequency);
        var timedOutCycle = steady with
        {
            Checkpoints = [
                steady.Checkpoints[0],
                middleCycle with
                {
                    Quiescent = false,
                    StopwatchTicks = cycleDeadlineTicks,
                    Resources = overLimitResources with { AdapterActiveTransactions = 2, AdapterAcceptedOwners = 5 },
                    EndReason = R0SteadyCheckpointEndReasons.DeadlineExceeded,
                },
                steady.Checkpoints[^1],
            ],
        };
        timedOutCycle.Validate();
        Assert.False(timedOutCycle.PerformanceGatePassed);
        Assert.Contains("Cycle2:QuiescenceDeadlineExceeded", timedOutCycle.PerformanceFailureReasons);
        Assert.DoesNotContain(timedOutCycle.PerformanceFailureReasons,
            static reason => reason.Contains("AdapterAcceptedOwnersExceeded", StringComparison.Ordinal));
        var timedOutJson = R0ProtocolJson.Serialize(timedOutCycle);
        var timedOutRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(timedOutJson);
        Assert.Equal(timedOutJson, R0ProtocolJson.Serialize(timedOutRoundTrip));
        Assert.Contains("Cycle2:QuiescenceDeadlineExceeded", timedOutRoundTrip.PerformanceFailureReasons);

        var disposeFailureSteady = steady with
        {
            DisposeAfter10Seconds = new R0DisposeObservation(10.01, resources with { GlyphOwnerCount = 1 }),
        };
        disposeFailureSteady.Validate();
        Assert.False(disposeFailureSteady.DisposeAfter10Seconds.PerformanceGatePassed);
        var disposeFailureJson = R0ProtocolJson.Serialize(disposeFailureSteady);
        var disposeFailureRoundTrip = R0ProtocolJson.Deserialize<R0SteadyRun>(disposeFailureJson);
        Assert.Equal(disposeFailureJson, R0ProtocolJson.Serialize(disposeFailureRoundTrip));
        Assert.Contains("DisposeExceeded10Seconds", disposeFailureRoundTrip.PerformanceFailureReasons);
        Assert.Contains("DisposeOwnersNotReleased", disposeFailureRoundTrip.PerformanceFailureReasons);
    }

    private static R0RawMeasurement[] ReplacePair(IEnumerable<R0RawMeasurement> pairs, R0RawMeasurement replacement) =>
        pairs.Select(pair => pair.Workload == replacement.Workload && pair.PairOrdinal == replacement.PairOrdinal ? replacement : pair).ToArray();

    private static R0CorrelationBatch CreateTerminalCorrelation(
        string runId,
        string attemptId,
        int successfulVisibleRequests,
        R0InternalDisposition terminalDisposition,
        R0VisibilityDisposition terminalVisibility)
    {
        var requests = Enumerable.Range(1, successfulVisibleRequests)
            .Select(sequence =>
            {
                var requestId = $"{runId}-request-{sequence}";
                return new R0RequestRecord(
                    R0ProtocolSchema.CurrentVersion,
                    runId,
                    requestId,
                    sequence,
                    R0InternalDisposition.Accepted(),
                    R0VisibilityDisposition.Visible(),
                    Digest($"{requestId}-camera"),
                    sequence,
                    sequence + 10,
                    sequence + 20);
            })
            .Append(new R0RequestRecord(
                R0ProtocolSchema.CurrentVersion,
                runId,
                $"{runId}-request-{successfulVisibleRequests + 1}",
                successfulVisibleRequests + 1,
                terminalDisposition,
                terminalVisibility,
                Digest($"{runId}-request-{successfulVisibleRequests + 1}-camera"),
                null,
                null,
                null))
            .ToArray();
        var clockEvents = Enumerable.Range(1, successfulVisibleRequests)
            .SelectMany(sequence =>
            {
                var requestId = $"{runId}-request-{sequence}";
                return CreateVisibleEventChain(runId, requestId, Digest($"{requestId}-camera"),
                    sequence, sequence + 10, sequence + 20);
            })
            .ToArray();
        return new R0CorrelationBatch(
            R0ProtocolSchema.CurrentVersion,
            runId,
            requests,
            [new R0AttemptRecord(R0ProtocolSchema.CurrentVersion, runId, attemptId, R0AttemptValidity.Valid())],
            clockEvents);
    }

    private static R0RawMeasurement[] RequiredWorkloadPairs() =>
        Enum.GetValues<R0WorkloadCase>().SelectMany(workload => Enumerable.Range(1, 3)
            .Select(ordinal => CreatePair(workload, ordinal))).ToArray();

    private static R0RawMeasurement CreatePair(
        R0WorkloadCase workload,
        int ordinal,
        IReadOnlyList<double>? mosaicaInputs = null,
        IReadOnlyList<double>? mapLibreInputs = null,
        IReadOnlyList<double>? mosaicaGaps = null,
        IReadOnlyList<double>? mapLibreGaps = null,
        IReadOnlyList<double>? mosaicaCadence = null,
        IReadOnlyList<double>? mapLibreCadence = null,
        bool mosaicaValid = true,
        bool mapLibreValid = true,
        int attemptOrdinal = 1)
    {
        var pairId = attemptOrdinal == 1 ? $"{workload}-{ordinal}" : $"{workload}-{ordinal}-attempt-{attemptOrdinal}";
        var isThroughput = workload is R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom;
        var defaultInput = workload switch
        {
            R0WorkloadCase.FreshProcess or R0WorkloadCase.Overlay => 4_000d,
            R0WorkloadCase.Cold => 100d,
            R0WorkloadCase.Warm => 1_000d,
            R0WorkloadCase.Latency => 80d,
            _ => 50d,
        };
        var defaultGap = isThroughput ? 100d : 0d;
        var defaultCadence = isThroughput ? 40d : 0d;
        var workloadDigest = ExpectedWorkloadDigest();
        IReadOnlyList<double> defaultInputs = workload == R0WorkloadCase.Latency
            ? Enumerable.Repeat(defaultInput, 60).ToArray()
            : [defaultInput];
        var mosaica = new R0ImplementationRun(
            $"{pairId}-m-run", $"{pairId}-m-attempt",
            workloadDigest,
            mosaicaValid ? R0AttemptValidity.Valid() : R0AttemptValidity.Invalid("invalid Mosaica attempt"),
            InputSamples(workload, mosaicaInputs, defaultInputs), mosaicaGaps ?? (isThroughput ? [defaultGap] : []),
            mosaicaCadence ?? (isThroughput ? [defaultCadence] : []));
        var mapLibre = new R0ImplementationRun(
            $"{pairId}-l-run", $"{pairId}-l-attempt",
            workloadDigest,
            mapLibreValid ? R0AttemptValidity.Valid() : R0AttemptValidity.Invalid("invalid MapLibre attempt"),
            InputSamples(workload, mapLibreInputs, defaultInputs), mapLibreGaps ?? (isThroughput ? [defaultGap] : []),
            mapLibreCadence ?? (isThroughput ? [defaultCadence] : []));
        return new R0RawMeasurement(pairId, ordinal, workload,
            ordinal == 2 ? R0PairOrder.MapLibreThenMosaica : R0PairOrder.MosaicaThenMapLibre,
            mosaica, mapLibre, isThroughput ? 10 : 0, attemptOrdinal);
    }

    private static IReadOnlyList<double> InputSamples(
        R0WorkloadCase workload,
        IReadOnlyList<double>? requested,
        IReadOnlyList<double> defaults)
    {
        if (requested is null) return defaults;
        if (workload == R0WorkloadCase.Latency && requested.Count == 1)
            return Enumerable.Repeat(requested[0], 60).ToArray();
        return requested;
    }

    private static string ExpectedWorkloadDigest() => R0Workload.FromManifest(CreateManifest()).WorkloadDigest;

    private static R0InstrumentationOverheadPair[] CreateOverheadPairs(
        bool totalOverheadExceeded = false,
        bool mapLibreC0C1TimesDiffer = false)
    {
        var workloadDigest = ExpectedWorkloadDigest();
        var initialCacheDigest = Digest("same-initial-cache");
        var result = new R0InstrumentationOverheadPair[5];
        for (var pairOrdinal = 1; pairOrdinal <= result.Length; pairOrdinal++)
        {
            var pairId = $"overhead-{pairOrdinal}";
            var order = pairOrdinal % 2 == 0
                ? R0InstrumentationConditionOrder.Reverse
                : R0InstrumentationConditionOrder.Forward;
            result[pairOrdinal - 1] = new R0InstrumentationOverheadPair(
                R0ProtocolSchema.CurrentVersion,
                pairId,
                pairOrdinal,
                order,
                CreateRuns(R0OverheadEngine.Mosaica),
                CreateRuns(R0OverheadEngine.MapLibre));

            R0OverheadConditionRun[] CreateRuns(R0OverheadEngine engine) =>
                R0InstrumentationOverheadPair.ConditionsFor(order).Select(condition =>
                {
                    var runId = $"{pairId}-{engine}-{condition}";
                    var durationMilliseconds = engine == R0OverheadEngine.Mosaica
                        ? condition switch
                        {
                            R0InstrumentationCondition.C0 => 100 * pairOrdinal,
                            R0InstrumentationCondition.C1 => (totalOverheadExceeded ? 104 : 102) * pairOrdinal,
                            R0InstrumentationCondition.C2 => (totalOverheadExceeded ? 106 : 103) * pairOrdinal,
                            R0InstrumentationCondition.C3 => (totalOverheadExceeded ? 108 : 104) * pairOrdinal,
                            _ => throw new ArgumentOutOfRangeException(nameof(condition)),
                        }
                        : condition switch
                        {
                            R0InstrumentationCondition.C0 => 120 * pairOrdinal,
                            R0InstrumentationCondition.C1 => (mapLibreC0C1TimesDiffer ? 123 : 120) * pairOrdinal,
                            R0InstrumentationCondition.C2 => 122 * pairOrdinal,
                            R0InstrumentationCondition.C3 => 124 * pairOrdinal,
                            _ => throw new ArgumentOutOfRangeException(nameof(condition)),
                        };
                    var steps = Enumerable.Range(0, 30).Select(index =>
                    {
                        var startTick = 100_000L + (index * 200_000L);
                        return new R0OverheadStep(
                            $"step-{index:00}",
                            Digest($"camera-{index:00}"),
                            ClockPoint(runId, startTick, R0ClockAcquisitionPoint.InputIssued),
                            ClockPoint(runId, startTick + durationMilliseconds,
                                R0ClockAcquisitionPoint.EngineSettledAck));
                    }).ToArray();
                    return new R0OverheadConditionRun(
                        R0ProtocolSchema.CurrentVersion,
                        runId,
                        engine,
                        condition,
                        workloadDigest,
                        initialCacheDigest,
                        R0EngineSettledAckContract.RequestedCameraCoverageReadyRenderIdle,
                        steps);
                }).ToArray();
        }

        return result;
    }

    private static IReadOnlyDictionary<R0WorkloadCase, string> ExpectedWorkloadDigests(
        R0WorkloadCase? overrideWorkload = null,
        string? overrideDigest = null)
    {
        var expected = ExpectedWorkloadDigest();
        return Enum.GetValues<R0WorkloadCase>().ToDictionary(
            static workload => workload,
            workload => workload == overrideWorkload && overrideDigest is not null ? overrideDigest : expected);
    }

    private static R0PerformanceSummary CalculateSummary(
        IReadOnlyList<R0RawMeasurement> samples,
        R0SummaryLimits limits,
        R0WorkloadCase? overrideWorkload = null,
        string? overrideDigest = null) =>
        R0SummaryCalculator.Calculate(samples, limits, ExpectedWorkloadDigests(overrideWorkload, overrideDigest));

    private static R0SteadyRun CreateSteady(
        R0SteadyResourceSnapshot start,
        R0SteadyResourceSnapshot end,
        R0SteadyResourceSnapshot? measurementResources = null)
    {
        const long frequency = 1_000;
        const long startTicks = 100_000;
        const long measurementStartTicks = startTicks + (60 * frequency);
        const long measurementEndTicks = measurementStartTicks + (240 * frequency);
        const long endTicks = measurementEndTicks + (5 * frequency) + 250;
        var windowResources = measurementResources ?? start;
        return new R0SteadyRun(
            frequency, startTicks, endTicks, measurementStartTicks, measurementEndTicks, 5,
            [
                new R0SteadyCycleExpectation(1, 0),
                new R0SteadyCycleExpectation(2, 120),
                new R0SteadyCycleExpectation(3, 240),
            ],
            start,
            [
                new R0SteadyCheckpoint("measurement-start", true, measurementStartTicks, windowResources, 1),
                new R0SteadyCheckpoint("middle", true, measurementStartTicks + (120 * frequency) + 2_000,
                    windowResources, 2),
                new R0SteadyCheckpoint("measurement-end", true, measurementEndTicks, windowResources, 3),
            ],
            [new R0SteadyResourceObservation(2, measurementStartTicks + (120 * frequency) + 1_000,
                windowResources with { AdapterActiveTransactions = 1, AdapterAcceptedOwners = 2 })],
            end,
            new R0DisposeObservation(10, ZeroResources()),
            Enumerable.Range(0, 241).Select(second => new R0RawTrendPoint(
                second, second, measurementStartTicks + (second * frequency) + (second % 4),
                1_000_000 + second, second, 1)).ToArray());
    }

    private static R0SteadyResourceSnapshot ZeroResources() => new(
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static void AssertUnknownVersion<T>(T value)
    {
        var root = JsonNode.Parse(R0ProtocolJson.Serialize(value))!.AsObject();
        root["SchemaVersion"] = 999;
        Assert.Throws<R0ProtocolValidationException>(() => R0ProtocolJson.Deserialize<T>(root.ToJsonString()));
    }

    private static void AssertInvalid(R0CorrelationBatch batch) =>
        Assert.Throws<R0ProtocolValidationException>(() => batch.Validate());
}
