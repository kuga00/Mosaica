using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class P9PerformanceClosureTests
{
    private readonly ITestOutputHelper _output;

    public P9PerformanceClosureTests(ITestOutputHelper output) => _output = output;

    private const string StyleJson =
        "{\"version\":8,\"glyphs\":\"glyph-root\",\"sprite\":\"sprite-root\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"labels\",\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12,\"text-allow-overlap\":true,\"text-optional\":true,\"text-padding\":0,\"icon-image\":\"marker\",\"icon-size\":1,\"icon-allow-overlap\":true,\"icon-optional\":true,\"icon-padding\":0},\"paint\":{\"text-color\":\"#000000\",\"text-opacity\":1,\"icon-opacity\":1}}]}";

    [Fact]
    public async Task A1_ClosureEvidenceSeparatesBaseOverlayAndSurfaceOwners()
    {
        var baseEvidence = await RunBaseSequenceAsync();
        var overlayEvidence = RunOverlaySequence();
        var surfaceEvidence = RunSurfaceEvidence();

        Assert.Equal("persistent MapSession", baseEvidence.Owner);
        Assert.Equal("public MapModel snapshot + SkiaOverlayRenderer", overlayEvidence.Owner);
        Assert.Equal("HeadlessOwnedSurfaceCache", surfaceEvidence.Owner);
        Assert.NotEqual(baseEvidence.Owner, overlayEvidence.Owner);
        Assert.NotEqual(baseEvidence.Owner, surfaceEvidence.Owner);
        Assert.True(baseEvidence.Cold.SourceFetches > 0);
        Assert.True(overlayEvidence.Updated.Projection.ReusedItemCount >= 1);
        Assert.Equal(1, surfaceEvidence.Diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, surfaceEvidence.Diagnostics.IdleReuseHitCount);
        _output.WriteLine(
            $"BaseSequence cold targetCount={baseEvidence.Cold.Target.Count};sourceFetches={baseEvidence.Cold.SourceFetches};fetchStarts={baseEvidence.Cold.FetchStarts};decodeStarts={baseEvidence.Cold.DecodeStarts};prepareStarts={baseEvidence.Cold.PrepareStarts};buildStarts={baseEvidence.Cold.PreparationBuilds};pointPrepares={baseEvidence.Cold.PointPrepares};linePrepares={baseEvidence.Cold.LinePrepares};publishes={baseEvidence.Cold.Publishes};candidatePasses={baseEvidence.Cold.CandidatePasses};collisionPasses={baseEvidence.Cold.CollisionPasses};submissionRevision={baseEvidence.Cold.SubmissionRevision};generation={baseEvidence.Cold.Generation};target={string.Join(',', baseEvidence.Cold.Target)}");
        _output.WriteLine(
            $"BaseSequence warmDelta sourceFetches={baseEvidence.WarmDelta.SourceFetches};fetchStarts={baseEvidence.WarmDelta.FetchStarts};decodeStarts={baseEvidence.WarmDelta.DecodeStarts};prepareStarts={baseEvidence.WarmDelta.PrepareStarts};buildStarts={baseEvidence.WarmDelta.PreparationBuilds};pointPrepares={baseEvidence.WarmDelta.PointPrepares};linePrepares={baseEvidence.WarmDelta.LinePrepares};publishes={baseEvidence.WarmDelta.Publishes};candidatePasses={baseEvidence.WarmDelta.CandidatePasses};collisionPasses={baseEvidence.WarmDelta.CollisionPasses};submissionRevision={baseEvidence.WarmDelta.SubmissionRevision};generation={baseEvidence.WarmDelta.Generation}");
        _output.WriteLine(
            $"BaseSequence cameraOnly targetCount={baseEvidence.CameraOnly.Target.Count};sourceFetches={baseEvidence.CameraDelta.SourceFetches};fetchStarts={baseEvidence.CameraDelta.FetchStarts};decodeStarts={baseEvidence.CameraDelta.DecodeStarts};prepareStarts={baseEvidence.CameraDelta.PrepareStarts};buildStarts={baseEvidence.CameraDelta.PreparationBuilds};pointPrepares={baseEvidence.CameraDelta.PointPrepares};linePrepares={baseEvidence.CameraDelta.LinePrepares};publishes={baseEvidence.CameraDelta.Publishes};candidatePasses={baseEvidence.CameraDelta.CandidatePasses};collisionPasses={baseEvidence.CameraDelta.CollisionPasses};submissionRevision={baseEvidence.CameraDelta.SubmissionRevision};generation={baseEvidence.CameraDelta.Generation};frameCamera={baseEvidence.CameraOnly.FrameViewport?.Camera}");
        _output.WriteLine(
            $"OverlaySequence initial succeeded={overlayEvidence.Initial.Projection.Succeeded};projected={overlayEvidence.Initial.Projection.ProjectedItemCount};reused={overlayEvidence.Initial.Projection.ReusedItemCount};markerProjection={overlayEvidence.Initial.Projection.MarkerProjectionCount};lineProjection={overlayEvidence.Initial.Projection.LineProjectionCount};polygonProjection={overlayEvidence.Initial.Projection.PolygonProjectionCount};omitted={overlayEvidence.Initial.Projection.OmittedItemCount};surface={overlayEvidence.Initial.SurfaceIdentity};pixels={overlayEvidence.Initial.Pixels.Digest};updated succeeded={overlayEvidence.Updated.Projection.Succeeded};projected={overlayEvidence.Updated.Projection.ProjectedItemCount};reused={overlayEvidence.Updated.Projection.ReusedItemCount};markerProjection={overlayEvidence.Updated.Projection.MarkerProjectionCount};lineProjection={overlayEvidence.Updated.Projection.LineProjectionCount};polygonProjection={overlayEvidence.Updated.Projection.PolygonProjectionCount};omitted={overlayEvidence.Updated.Projection.OmittedItemCount};surface={overlayEvidence.Updated.SurfaceIdentity};pixels={overlayEvidence.Updated.Pixels.Digest};hit={overlayEvidence.Updated.HitId}");
        _output.WriteLine(
            $"OverlaySequence initial resources paintRequests={overlayEvidence.Initial.Resources.PaintRequests};paintCreates={overlayEvidence.Initial.Resources.PaintCreates};paintReuseHits={overlayEvidence.Initial.Resources.PaintReuseHits};scratchRequests={overlayEvidence.Initial.Resources.ScratchPathRequests};scratchCreates={overlayEvidence.Initial.Resources.ScratchPathCreates};scratchReset={overlayEvidence.Initial.Resources.ScratchPathResetUses};scratchDisposes={overlayEvidence.Initial.Resources.ScratchPathDisposes};drawSubmits={overlayEvidence.Initial.Resources.DrawSubmits};cleanupAttempts={overlayEvidence.Initial.Resources.CleanupAttempts};cleanupFailures={overlayEvidence.Initial.Resources.CleanupFailures};updated resources paintRequests={overlayEvidence.Updated.Resources.PaintRequests};paintCreates={overlayEvidence.Updated.Resources.PaintCreates};paintReuseHits={overlayEvidence.Updated.Resources.PaintReuseHits};scratchRequests={overlayEvidence.Updated.Resources.ScratchPathRequests};scratchCreates={overlayEvidence.Updated.Resources.ScratchPathCreates};scratchReset={overlayEvidence.Updated.Resources.ScratchPathResetUses};scratchDisposes={overlayEvidence.Updated.Resources.ScratchPathDisposes};drawSubmits={overlayEvidence.Updated.Resources.DrawSubmits};cleanupAttempts={overlayEvidence.Updated.Resources.CleanupAttempts};cleanupFailures={overlayEvidence.Updated.Resources.CleanupFailures}");
    }

    [Fact]
    public async Task A2_BaseSequenceColdWarmKeepsPreparedWorkAndSemantics()
    {
        var evidence = await RunBaseSequenceAsync();

        Assert.True(evidence.Cold.SourceFetches > 0);
        Assert.True(evidence.Cold.PreparationBuilds > 0);
        Assert.Equal(0, evidence.WarmDelta.SourceFetches);
        Assert.Equal(0, evidence.WarmDelta.FetchStarts);
        Assert.Equal(0, evidence.WarmDelta.DecodeStarts);
        Assert.Equal(0, evidence.WarmDelta.PrepareStarts);
        Assert.Equal(0, evidence.WarmDelta.PreparationBuilds);
        Assert.Equal(0, evidence.WarmDelta.PointPrepares);
        Assert.Equal(0, evidence.WarmDelta.LinePrepares);
        Assert.Equal(0, evidence.WarmDelta.Publishes);
        Assert.Equal(evidence.Cold.Semantic, evidence.Warm.Semantic);
        Assert.Equal(evidence.Cold.Pixels, evidence.Warm.Pixels);
        Assert.True(evidence.Cold.Pixels.NonTransparentPixels > 0);
        Assert.Equal(evidence.Cold.Target, evidence.Warm.Target);
        var targetCount = evidence.Cold.Target.Count;
        Assert.True(targetCount > 0);
        Assert.Equal(targetCount, evidence.Cold.SourceFetches);
        Assert.Equal(targetCount, evidence.Cold.FetchStarts);
        Assert.Equal(targetCount, evidence.Cold.DecodeStarts);
        Assert.Equal(targetCount, evidence.Cold.PrepareStarts);
        Assert.Equal(targetCount, evidence.Cold.PreparationBuilds);
        Assert.Equal(targetCount, evidence.Cold.Target.Distinct().Count());
    }

    [Fact]
    public async Task A3_CameraOnlyPublishesNewCameraWithoutCoverageWork()
    {
        var evidence = await RunBaseSequenceAsync();

        Assert.NotEqual(evidence.Cold.Camera, evidence.CameraOnly.Camera);
        var expectedCamera = new CameraState(
            evidence.Cold.Camera.CenterWorld,
            evidence.Cold.Camera.Zoom + 0.25,
            evidence.Cold.Camera.BearingDegrees + 7.5,
            evidence.Cold.Camera.PaddingLogical);
        Assert.Equal(expectedCamera, evidence.CameraOnly.Camera);
        Assert.NotNull(evidence.CameraOnly.FrameViewport);
        Assert.Equal(expectedCamera, evidence.CameraOnly.FrameViewport!.Camera);
        Assert.NotNull(evidence.Cold.FrameViewport);
        Assert.Equal(evidence.Cold.FrameViewport!.Metrics, evidence.CameraOnly.FrameViewport.Metrics);
        Assert.Equal(evidence.Cold.Target, evidence.CameraOnly.Target);
        Assert.Equal(0, evidence.CameraDelta.SourceFetches);
        Assert.Equal(0, evidence.CameraDelta.FetchStarts);
        Assert.Equal(0, evidence.CameraDelta.DecodeStarts);
        Assert.Equal(0, evidence.CameraDelta.PrepareStarts);
        Assert.Equal(0, evidence.CameraDelta.PreparationBuilds);
        Assert.Equal(0, evidence.CameraDelta.PointPrepares);
        Assert.Equal(0, evidence.CameraDelta.LinePrepares);
        Assert.True(evidence.CameraOnly.SubmissionRevision > evidence.Cold.SubmissionRevision);
        Assert.True(evidence.CameraOnly.Pixels.NonTransparentPixels > 0);
    }

    [Fact]
    public void A4_OverlayOnlyReusesUnchangedProjectionAndUpdatesPixelAndHit()
    {
        var evidence = RunOverlaySequence();

        Assert.Equal(2, evidence.Initial.Projection.ProjectedItemCount);
        Assert.Equal(0, evidence.Initial.Projection.ReusedItemCount);
        Assert.Equal(2, evidence.Updated.Projection.ProjectedItemCount);
        Assert.Equal(1, evidence.Updated.Projection.ReusedItemCount);
        Assert.Equal(1, evidence.Updated.Projection.MarkerProjectionCount);
        Assert.Equal(evidence.Initial.SurfaceIdentity, evidence.Updated.SurfaceIdentity);
        Assert.NotEqual(0, evidence.Initial.SurfaceIdentity);
        Assert.NotEqual(evidence.Initial.Pixels.Digest, evidence.Updated.Pixels.Digest);
        Assert.Equal("updated", evidence.Updated.HitId);
        Assert.True(evidence.Initial.Resources.DrawSubmits > 0);
        Assert.True(evidence.Updated.Resources.DrawSubmits > 0);
        Assert.Equal(
            evidence.Initial.Resources.PaintCreates + evidence.Initial.Resources.ScratchPathCreates,
            evidence.Initial.Resources.CleanupAttempts);
        Assert.Equal(
            evidence.Updated.Resources.PaintCreates + evidence.Updated.Resources.ScratchPathCreates,
            evidence.Updated.Resources.CleanupAttempts);
        Assert.Equal(0, evidence.Initial.Resources.CleanupFailures);
        Assert.Equal(0, evidence.Updated.Resources.CleanupFailures);
    }

    [Fact]
    public void A5_DiagnosticsOffPreservesOverlayPixelsAndDoesNotInvokeCallbacks()
    {
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var viewport = new MapViewport(80, 80, 1);
        var marker = new MapMarker("marker", AtScreen(30, 30, camera, viewport),
            new MapOverlayColor(220, 40, 70, 255), 12);
        var snapshot = Snapshot([marker], camera, viewport);
        var callbackCount = 0;
        var noDiagnostics = RenderOverlay(snapshot, camera, viewport, null, null);
        var withDiagnostics = RenderOverlay(
            snapshot,
            camera,
            viewport,
            new SkiaOverlayRendererTestHooks { ResourceDiagnosticsObserved = _ => callbackCount++ },
            _ => { });

        Assert.Equal(noDiagnostics.Pixels.Digest, withDiagnostics.Pixels.Digest);
        Assert.Equal(0, noDiagnostics.CallbackCount);
        Assert.Equal(1, callbackCount);
        Assert.Equal(1, withDiagnostics.CallbackCount);
    }

    [Fact]
    public void A6_ClosureFormatterRetainsRawScopesEnvironmentAndBlockingDelta()
    {
        var samples = new[]
        {
            new RawSample("cold", 1.25, 64, "process-global"),
            new RawSample("warm", 0.75, 32, "current-thread"),
            new RawSample("camera-only", 0.50, 16, "process-global"),
            new RawSample("overlay-only", 0.80, 24, "current-thread"),
        };
        var report = FormatClosureReport(samples, new EnvironmentEvidence(
            "synthetic-os", "synthetic-arch", 8, false, 1234, "normal", "affinity", "ac", "runtime", "net10.0", "10.0.302"),
            "blockingDelta=cold(fetch=3,prepare=2);warm(fetch=0,prepare=0);camera(fetch=0,prepare=0)");

        foreach (var value in new[]
                 {
                     "operation=cold", "operation=warm", "operation=camera-only", "operation=overlay-only",
                     "sampleCount=4", "scope=current-thread", "scope=process-global", "rawElapsedMs=",
                     "rawAllocatedBytes=", "os=synthetic-os", "architecture=synthetic-arch", "processors=8",
                     "serverGC=False", "stopwatchFrequency=1234", "processPriority=normal", "affinity=affinity",
                     "power=ac", "runtime=runtime", "targetFramework=net10.0", "configuredSdk=10.0.302",
                     "blockingDelta=cold(fetch=3,prepare=2);warm(fetch=0,prepare=0);camera(fetch=0,prepare=0)",
                     "informational=true",
                 })
        {
            Assert.Contains(value, report, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("allocationRatio", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A6_ExplicitShortMeasurementIsOptInAndCapped()
    {
        var samples = new List<RawSample>();
        if (Environment.GetEnvironmentVariable("MOSAICA_P9_8_MEASURE") != "1")
        {
            Assert.Empty(samples);
            return;
        }

        var source = new CountingSymbolSource();
        var preparation = new SymbolPreparationDiagnostics();
        var frameDiagnostics = new LabelFrameDiagnostics();
        await using var session = CreateSession(source, preparation, frameDiagnostics);
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);

        var coldBefore = AllocatedBytes("process-global");
        var coldTimer = Stopwatch.StartNew();
        session.Start();
        await WaitForReadyAsync(session);
        var coldPixels = RenderFrame(session, surface);
        coldTimer.Stop();
        samples.Add(new RawSample("cold", coldTimer.Elapsed.TotalMilliseconds,
            AllocatedBytes("process-global") - coldBefore, "process-global"));

        var coldSemantic = ReadSemantic(session);
        var coldRevision = session.SubmissionRevision;
        Assert.True(source.FetchCount > 0);
        Assert.True(preparation.GetSnapshot().BuildStarts > 0);
        Assert.True(coldPixels.NonTransparentPixels > 0);
        Assert.Equal("benchmark", coldSemantic.Text);
        Assert.Equal("marker", coldSemantic.Icon);

        var warmBefore = AllocatedBytes("current-thread");
        var warmTimer = Stopwatch.StartNew();
        var warmPixels = RenderFrame(session, surface);
        warmTimer.Stop();
        samples.Add(new RawSample("warm", warmTimer.Elapsed.TotalMilliseconds,
            AllocatedBytes("current-thread") - warmBefore, "current-thread"));
        var warmSemantic = ReadSemantic(session);
        Assert.Equal(coldSemantic, warmSemantic);
        Assert.Equal(coldPixels, warmPixels);

        var priorCamera = session.Viewport.Camera;
        var nextCamera = new CameraState(
            priorCamera.CenterWorld,
            priorCamera.Zoom + 0.25,
            priorCamera.BearingDegrees + 7.5,
            priorCamera.PaddingLogical);
        var cameraBefore = AllocatedBytes("process-global");
        var cameraTimer = Stopwatch.StartNew();
        session.SetCamera(nextCamera);
        await WaitForReadyAsync(session);
        var cameraPixels = RenderFrame(session, surface);
        cameraTimer.Stop();
        samples.Add(new RawSample("camera-only", cameraTimer.Elapsed.TotalMilliseconds,
            AllocatedBytes("process-global") - cameraBefore, "process-global"));
        Assert.NotEqual(priorCamera, session.Viewport.Camera);
        Assert.True(session.SubmissionRevision > coldRevision);
        Assert.True(cameraPixels.NonTransparentPixels > 0);

        var overlayCamera = new MapCamera(new LngLat(0, 0), 8);
        var overlayViewport = new MapViewport(100, 80, 1);
        var first = new MapMarker("stable", AtScreen(20, 20, overlayCamera, overlayViewport),
            new MapOverlayColor(30, 120, 230, 255), 12);
        var second = new MapMarker("updated", AtScreen(50, 20, overlayCamera, overlayViewport),
            new MapOverlayColor(230, 80, 30, 255), 12);
        var model = new MapModel(new SnapshotAdapter(), overlayCamera, overlayViewport);
        try
        {
            model.ReplaceOverlays([first, second]);
            var initialSnapshot = model.Snapshot;
            using var overlaySurface = SkiaRenderSurface.CreateOwned(
                new SizeD(overlayViewport.Width, overlayViewport.Height), overlayViewport.DeviceScale);
            _ = RenderOverlayOnSurface(initialSnapshot, overlayCamera, overlayViewport, overlaySurface, null, null);

            var replacement = new MapMarker("updated", AtScreen(65, 55, overlayCamera, overlayViewport),
                new MapOverlayColor(40, 220, 90, 255), 12);
            var overlayBefore = AllocatedBytes("current-thread");
            var overlayTimer = Stopwatch.StartNew();
            model.UpdateOverlay(replacement);
            var updatedSnapshot = model.Snapshot;
            _ = RenderOverlayOnSurface(updatedSnapshot, overlayCamera, overlayViewport, overlaySurface, null, null);
            var hitId = updatedSnapshot.HitTest(new ScreenPoint(65, 55))?.Id;
            overlayTimer.Stop();
            samples.Add(new RawSample("overlay-only", overlayTimer.Elapsed.TotalMilliseconds,
                AllocatedBytes("current-thread") - overlayBefore, "current-thread"));
            Assert.Equal("updated", hitId);
            Assert.True(CapturePixels(overlaySurface).NonTransparentPixels > 0);
        }
        finally
        {
            await model.DisposeAsync();
        }

        Assert.Equal(4, samples.Count);
        Assert.Equal(
            new[] { "cold", "warm", "camera-only", "overlay-only" },
            samples.Select(static sample => sample.Operation).ToArray());
        Assert.Equal("process-global", samples[0].Scope);
        Assert.Equal("current-thread", samples[1].Scope);
        Assert.Equal("process-global", samples[2].Scope);
        Assert.Equal("current-thread", samples[3].Scope);
        Assert.All(samples, sample =>
        {
            Assert.True(sample.ElapsedMs >= 0);
            Assert.True(sample.AllocatedBytes >= 0);
        });
        var report = FormatClosureReport(samples, EnvironmentEvidence.Capture(), "informational=true");
        _output.WriteLine(report);
        Assert.Contains("sampleCount=4", report, StringComparison.Ordinal);
        Assert.Contains("scope=process-global", report, StringComparison.Ordinal);
    }

    [Fact]
    public void A7_Phase9EvidenceDocumentHasFixedScopeAndNoPrematureReleaseClaim()
    {
        var path = Path.Combine(Root(), "docs", "performance-phase9-closure.md");
        Assert.True(File.Exists(path));
        var text = File.ReadAllText(path);
        Assert.Contains("P9-8", text, StringComparison.Ordinal);
        Assert.Contains("BaseSequence", text, StringComparison.Ordinal);
        Assert.Contains("OverlaySequence", text, StringComparison.Ordinal);
        Assert.Contains("SurfaceEvidence", text, StringComparison.Ordinal);
        Assert.DoesNotContain("公開可能", text, StringComparison.Ordinal);

        var cold = ParseArtifactRow(text, "cold counters");
        Assert.Equal("4", cold["targetCount"]);
        foreach (var key in new[] { "sourceFetches", "fetchStarts", "decodeStarts", "prepareStarts", "buildStarts", "pointPrepares", "linePrepares", "publishes" })
        {
            Assert.True(long.TryParse(cold[key], out var value), $"cold counter {key} was not numeric");
            Assert.True(value >= 0, $"cold counter {key} was negative");
        }
        foreach (var key in new[] { "candidatePasses", "collisionPasses", "submissionRevision", "generation" })
        {
            Assert.True(long.TryParse(cold[key], out var value), $"cold counter {key} was not numeric");
            Assert.True(value >= 0, $"cold counter {key} was negative");
        }
        Assert.Equal(cold["targetCount"], cold["sourceFetches"]);
        Assert.Equal(cold["targetCount"], cold["fetchStarts"]);
        Assert.Equal(cold["targetCount"], cold["decodeStarts"]);
        Assert.Equal(cold["targetCount"], cold["prepareStarts"]);
        Assert.Equal(cold["targetCount"], cold["buildStarts"]);

        var warm = ParseArtifactRow(text, "warm delta");
        Assert.Equal("0", warm["sourceFetches"]);
        Assert.Equal("0", warm["fetchStarts"]);
        Assert.Equal("0", warm["decodeStarts"]);
        Assert.Equal("0", warm["prepareStarts"]);
        Assert.Equal("0", warm["buildStarts"]);
        Assert.Equal("1", warm["candidatePasses"]);
        Assert.Equal("1", warm["collisionPasses"]);
        Assert.Equal("0", warm["submissionRevision"]);
        Assert.Equal("0", warm["generation"]);

        var camera = ParseArtifactRow(text, "camera-only delta");
        Assert.Equal("4", camera["targetCount"]);
        Assert.Equal("0", camera["sourceFetches"]);
        Assert.Equal("0", camera["fetchStarts"]);
        Assert.Equal("0", camera["decodeStarts"]);
        Assert.Equal("0", camera["prepareStarts"]);
        Assert.Equal("0", camera["buildStarts"]);
        Assert.Equal("0", camera["pointPrepares"]);
        Assert.Equal("0", camera["linePrepares"]);
        Assert.Equal("0", camera["publishes"]);
        Assert.Equal("2", camera["candidatePasses"]);
        Assert.Equal("2", camera["collisionPasses"]);
        Assert.Equal("1", camera["submissionRevision"]);
        Assert.Equal("0", camera["generation"]);

        var overlayInitial = ParseArtifactRow(text, "initial");
        var overlayUpdated = ParseArtifactRow(text, "updated delta");
        Assert.Equal("true", overlayInitial["succeeded"]);
        Assert.Equal("2", overlayInitial["projected"]);
        Assert.Equal("0", overlayInitial["reused"]);
        Assert.Equal("2", overlayInitial["markerProjection"]);
        Assert.Equal("0", overlayInitial["lineProjection"]);
        Assert.Equal("0", overlayInitial["polygonProjection"]);
        Assert.Equal("0", overlayInitial["omitted"]);
        Assert.Equal("true", overlayInitial["surfaceSame"]);
        Assert.Equal("true", overlayUpdated["succeeded"]);
        Assert.Equal("2", overlayUpdated["projected"]);
        Assert.Equal("1", overlayUpdated["reused"]);
        Assert.Equal("1", overlayUpdated["markerProjection"]);
        Assert.Equal("0", overlayUpdated["lineProjection"]);
        Assert.Equal("0", overlayUpdated["polygonProjection"]);
        Assert.Equal("0", overlayUpdated["omitted"]);
        Assert.Equal("true", overlayUpdated["surfaceSame"]);
        Assert.Equal("updated", overlayUpdated["hitId"]);
        foreach (var row in new[] { overlayInitial, overlayUpdated })
        {
            Assert.True(ulong.TryParse(row["pixelDigest"], out _), "overlay pixelDigest was not numeric");
            foreach (var key in new[] { "paintRequests", "paintCreates", "scratchRequests", "scratchCreates", "scratchReset", "scratchDisposes", "drawSubmits", "cleanupAttempts", "cleanupFailures" })
            {
                Assert.True(long.TryParse(row[key], out var value), $"overlay value {key} was not numeric");
                Assert.True(value >= 0, $"overlay value {key} was negative");
            }
        }

        var rawRows = Regex.Matches(
            text,
            @"\|\s*(cold|warm|camera-only|overlay-only)\s*\|\s*([0-9]+(?:\.[0-9]+)?)\s*\|\s*([0-9]+)\s*\|\s*(current-thread|process-global)\s*\|",
            RegexOptions.CultureInvariant);
        Assert.Equal(4, rawRows.Count);
        var expectedOperations = new[] { "cold", "warm", "camera-only", "overlay-only" };
        var expectedScopes = new[] { "process-global", "current-thread", "process-global", "current-thread" };
        for (var index = 0; index < rawRows.Count; index++)
        {
            var match = rawRows[index];
            Assert.Equal(expectedOperations[index], match.Groups[1].Value);
            Assert.True(double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var elapsed));
            Assert.True(elapsed >= 0);
            Assert.True(long.TryParse(match.Groups[3].Value, out var allocated));
            Assert.True(allocated >= 0);
            Assert.Equal(expectedScopes[index], match.Groups[4].Value);
        }

        foreach (var key in new[] { "os", "architecture", "processors", "serverGC", "stopwatchFrequency", "processPriority", "affinity", "power", "runtime", "targetFramework", "configuredSdk" })
        {
            Assert.Matches($"{Regex.Escape(key)}=[^;\\r\\n]+", text);
        }
    }

    [Fact]
    public void A8_ClosureTestHasParallelBoundaryAndNoInternalOverlayPlanReference()
    {
        var source = File.ReadAllText(Path.Combine(
            Root(), "tests", "Mosaica.Hosting.Skia.Tests", "P9PerformanceClosureTests.cs"));
        Assert.Contains("[Collection(\"MultiSourceMapSessionSerial\")]", source, StringComparison.Ordinal);
        Assert.Contains("SkiaOverlayRenderer.Render(surface", source, StringComparison.Ordinal);
        var forbidden = string.Concat("using ", "Mosaica.", "Control.", "Projected");
        Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
    }

    [Fact]
    public void A9_PlanAndProjectBoundaryRemainFixed()
    {
        var plan = File.ReadAllBytes(Path.Combine(Root(), "docs", "plans", "p9-8-performance-closure.md"));
        Assert.False(plan.Length >= 3 && plan[0] == 0xef && plan[1] == 0xbb && plan[2] == 0xbf);
        Assert.DoesNotContain((byte)13, plan);
        Assert.Equal(357, plan.Count(static value => value == 10));
        Assert.Equal("307f723b2d20caed380be347e12df4fc1b623e3ba109686f0146d39dfa10f14f", Sha256(plan));

        var project = File.ReadAllText(Path.Combine(Root(), "tests", "Mosaica.Hosting.Skia.Tests", "Mosaica.Hosting.Skia.Tests.csproj"));
        Assert.Contains("Mosaica.Hosting.Skia.csproj", project, StringComparison.Ordinal);
        Assert.DoesNotContain("PackageReference Include=\"SkiaSharp\"", project, StringComparison.Ordinal);
    }

    private static async Task<BaseSequenceEvidence> RunBaseSequenceAsync()
    {
        var source = new CountingSymbolSource();
        var preparation = new SymbolPreparationDiagnostics();
        var frameDiagnostics = new LabelFrameDiagnostics();
        await using var session = CreateSession(source, preparation, frameDiagnostics);
        session.Start();
        await WaitForReadyAsync(session);

        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        var coldFrame = RenderFrameEvidence(session, surface);
        var coldSemantic = ReadSemantic(session);
        var coldAfter = Capture(session, source, preparation, frameDiagnostics);
        var cold = coldAfter with
        {
            Pixels = coldFrame.Pixels,
            Semantic = coldSemantic,
            Camera = coldFrame.Viewport.Camera,
            FrameViewport = coldFrame.Viewport,
        };

        var warmBefore = Capture(session, source, preparation, frameDiagnostics);
        var warmFrame = RenderFrameEvidence(session, surface);
        var warmAfter = Capture(session, source, preparation, frameDiagnostics);
        var warm = warmAfter with
        {
            Pixels = warmFrame.Pixels,
            Semantic = ReadSemantic(session),
            Camera = warmFrame.Viewport.Camera,
            FrameViewport = warmFrame.Viewport,
        };
        var warmDelta = warmAfter.DeltaFrom(warmBefore);

        var cameraBefore = Capture(session, source, preparation, frameDiagnostics);
        var prior = session.Viewport.Camera;
        var next = new CameraState(prior.CenterWorld, prior.Zoom + 0.25, prior.BearingDegrees + 7.5, prior.PaddingLogical);
        session.SetCamera(next);
        await WaitForReadyAsync(session);
        var cameraFrame = RenderFrameEvidence(session, surface);
        var cameraAfter = Capture(session, source, preparation, frameDiagnostics);
        var cameraOnly = cameraAfter with
        {
            Pixels = cameraFrame.Pixels,
            Semantic = ReadSemantic(session),
            Camera = cameraFrame.Viewport.Camera,
            FrameViewport = cameraFrame.Viewport,
        };

        return new BaseSequenceEvidence(
            "persistent MapSession",
            cold,
            warm,
            cameraOnly,
            warmDelta,
            cameraAfter.DeltaFrom(cameraBefore));
    }

    private static OverlaySequenceEvidence RunOverlaySequence()
    {
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var viewport = new MapViewport(100, 80, 1);
        var first = new MapMarker("stable", AtScreen(20, 20, camera, viewport), new MapOverlayColor(30, 120, 230, 255), 12);
        var second = new MapMarker("updated", AtScreen(50, 20, camera, viewport), new MapOverlayColor(230, 80, 30, 255), 12);
        var model = new MapModel(new SnapshotAdapter(), camera, viewport);
        try
        {
            model.ReplaceOverlays([first, second]);
            var initialSnapshot = model.Snapshot;
            using var surface = SkiaRenderSurface.CreateOwned(
                new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
            var initial = RenderOverlayOnSurface(
                initialSnapshot, camera, viewport, surface, new SkiaOverlayRendererTestHooks(), _ => { });

            var replacement = new MapMarker("updated", AtScreen(65, 55, camera, viewport), new MapOverlayColor(40, 220, 90, 255), 12);
            model.UpdateOverlay(replacement);
            var updatedSnapshot = model.Snapshot;
            var updated = RenderOverlayOnSurface(
                updatedSnapshot, camera, viewport, surface, new SkiaOverlayRendererTestHooks(), _ => { });
            var hit = updatedSnapshot.HitTest(new ScreenPoint(65, 55))?.Id;

            return new OverlaySequenceEvidence(
                "public MapModel snapshot + SkiaOverlayRenderer",
                initial,
                updated with { HitId = hit });
        }
        finally
        {
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static SurfaceSequenceEvidence RunSurfaceEvidence()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var cache = new HeadlessOwnedSurfaceCache(diagnostics);
        var first = cache.Rent(24, 16);
        first.Surface.Canvas.Clear(SKColors.Transparent);
        first.CommitReturn();
        var second = cache.Rent(24, 16);
        Assert.Same(first.Surface, second.Surface);
        second.CommitReturn();
        return new SurfaceSequenceEvidence("HeadlessOwnedSurfaceCache", diagnostics.Snapshot());
    }

    private static MapSession CreateSession(
        CountingSymbolSource source,
        SymbolPreparationDiagnostics preparation,
        LabelFrameDiagnostics frameDiagnostics)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(StyleJson), new StyleBaseLocation("p9-8"));
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var session = new MapSession(HeadlessRenderTests.Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
            new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                invalidate,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    PreparationDiagnostics = preparation,
                    FrameDiagnostics = frameDiagnostics,
                    EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
                    TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                        (uint)codePoint, OpaqueAlphaBytes(64), 8, 8, 8, 8, 0, 8, 8),
                    EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(
                        runtimeBinding.AssetResolver, runtimeBinding.Context.Base, runtimeBinding.Context.Style.Sprite!, ratio)),
                    TryGetSprite = static (ratio, name) => name == "marker"
                        ? new SpriteImageSlice(name, ratio, ratio == SpritePixelRatio.OneX ? 1 : 2,
                            ratio == SpritePixelRatio.OneX ? 4 : 8, ratio == SpritePixelRatio.OneX ? 4 : 8,
                            OpaqueRgbaBytes(ratio == SpritePixelRatio.OneX ? 16 : 64), false)
                        : null,
                }));
        session.SetRuntimeBinding(binding);
        session.SetSource(source);
        return session;
    }

    private static async Task WaitForReadyAsync(MapSession session)
    {
        await WaitForTargetCoverageAsync(session);
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            var outcome = await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        }
        MapFrame? probe = null;
        await WaitUntilAsync(
            () => (probe ??= session.TryAcquireFrame()) is not null,
            "ready frame");
        var readyProbe = Assert.IsType<MapFrame>(probe);
        readyProbe.Dispose();
        Assert.Equal(1, readyProbe.DisposeCountForTesting);
    }

    private static Task WaitForTargetCoverageAsync(MapSession session) =>
        WaitUntilAsync(
            () => session.CurrentHandleForTesting is not null && session.TargetPlacementsForTesting.Count > 0,
            "target coverage");

    private static MapFrame AcquireFrame(MapSession session)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (session.TryAcquireFrame() is { } frame) return frame;
            Thread.Sleep(2);
        }
        throw new TimeoutException("No frame became available.");
    }

    private static SurfacePixels RenderFrame(MapSession session, SkiaRenderSurface surface)
    {
        return RenderFrameEvidence(session, surface).Pixels;
    }

    private static FrameRenderEvidence RenderFrameEvidence(MapSession session, SkiaRenderSurface surface)
    {
        surface.Canvas.Clear(SKColors.Transparent);
        using var frame = AcquireFrame(session);
        var viewport = frame.Viewport;
        frame.Render(surface);
        return new FrameRenderEvidence(CapturePixels(surface), viewport);
    }

    private static CounterSnapshot Capture(
        MapSession session,
        CountingSymbolSource source,
        SymbolPreparationDiagnostics preparation,
        LabelFrameDiagnostics frameDiagnostics)
    {
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var coordinator = Assert.IsType<TileLoadCoordinator<SkiaPreparedTile>>(bridge.CoordinatorObject);
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        var work = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(work);
        var prep = preparation.GetSnapshot();
        var frame = frameDiagnostics.GetSnapshot();
        return new CounterSnapshot(
            source.FetchCount,
            work!.FetchStartCount,
            work.DecodeStartCount,
            work.PrepareStartCount,
            prep.BuildStarts,
            prep.PointPrepares,
            prep.LinePrepares,
            prep.Publishes,
            frame.CandidatePasses,
            frame.CollisionPasses,
            session.SubmissionRevision,
            session.Generation,
            session.TargetPlacementsForTesting.Select(static value => value.Tile).Distinct().ToArray());
    }

    private static PreparedSemanticSnapshot ReadSemantic(MapSession session)
    {
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        var placements = session.PlacementsForTesting;
        Assert.NotEmpty(placements);
        var placement = placements[0];
        var acquired = handle.TryAcquire(placement.Tile);
        Assert.True(acquired.IsReady);
        Assert.NotNull(acquired.Lease);
        using (acquired.Lease)
        using (var pin = acquired.Lease!.AcquireDrawPin())
        {
            var prepared = Assert.IsType<PreparedSymbolTileData>(pin.Raw.PreparedSymbols);
            var label = Assert.Single(prepared.Labels);
            return new PreparedSemanticSnapshot(
                label.Text?.ResolvedText ?? "",
                label.Icon.Image ?? "",
                prepared.Labels.Count);
        }
    }

    private static OverlayRenderEvidence RenderOverlay(
        MapSnapshot snapshot,
        MapCamera camera,
        MapViewport viewport,
        SkiaOverlayRendererTestHooks? hooks,
        Action<SkiaOverlayProjectionDiagnosticsSnapshot>? projectionObserver)
    {
        using var surface = SkiaRenderSurface.CreateOwned(
            new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        return RenderOverlayOnSurface(snapshot, camera, viewport, surface, hooks, projectionObserver);
    }

    private static OverlayRenderEvidence RenderOverlayOnSurface(
        MapSnapshot snapshot,
        MapCamera camera,
        MapViewport viewport,
        SkiaRenderSurface surface,
        SkiaOverlayRendererTestHooks? hooks,
        Action<SkiaOverlayProjectionDiagnosticsSnapshot>? projectionObserver)
    {
        var diagnostics = (SkiaOverlayProjectionDiagnosticsSnapshot?)null;
        var resources = (SkiaOverlayResourceDiagnosticsSnapshot?)null;
        var callbackCount = 0;
        var previousHooks = SkiaOverlayRenderer.HooksForTesting;
        var previousProjection = SkiaOverlayRenderer.ProjectionDiagnosticsForTesting;
        try
        {
            if (hooks is not null)
            {
                var resourceCallback = hooks.ResourceDiagnosticsObserved;
                hooks.ResourceDiagnosticsObserved = value =>
                {
                    resources = value;
                    resourceCallback?.Invoke(value);
                    callbackCount++;
                };
            }

            SkiaOverlayRenderer.HooksForTesting = hooks;
            SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = value =>
            {
                diagnostics = value;
                projectionObserver?.Invoke(value);
            };
            surface.Canvas.Clear(SKColors.Transparent);
            SkiaOverlayRenderer.Render(surface, ToViewport(camera, viewport), snapshot);
            return new OverlayRenderEvidence(
                CapturePixels(surface),
                diagnostics ?? default,
                resources ?? default,
                callbackCount,
                null,
                RuntimeHelpers.GetHashCode(surface));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = previousHooks;
            SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = previousProjection;
        }
    }

    private static MapSnapshot Snapshot(IReadOnlyList<MapOverlay> overlays, MapCamera camera, MapViewport viewport)
    {
        var model = new MapModel(new SnapshotAdapter(), camera, viewport);
        try
        {
            model.ReplaceOverlays(overlays);
            return model.Snapshot;
        }
        finally
        {
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static ViewportSnapshot ToViewport(MapCamera camera, MapViewport viewport) =>
        new(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));

    private static LngLat AtScreen(double x, double y, MapCamera camera, MapViewport viewport)
    {
        var projector = new ScreenProjector(ToViewport(camera, viewport));
        return WebMercator.Unproject(projector.Unproject(new ScreenPoint(x, y)));
    }

    private static SurfacePixels CapturePixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        ulong digest = 14_695_981_039_346_656_037UL;
        var nonTransparent = 0;
        const ulong prime = 1_099_511_628_211UL;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var color = pixels!.GetPixelColor(x, y);
                digest = unchecked((digest ^ (uint)color) * prime);
                if (color.Alpha != 0) nonTransparent++;
            }
        }
        return new SurfacePixels(digest, nonTransparent, image.Width, image.Height);
    }

    private static string FormatClosureReport(
        IReadOnlyList<RawSample> samples,
        EnvironmentEvidence environment,
        string blockingDelta)
    {
        var builder = new StringBuilder();
        builder.AppendLine("P9-8 closure informational=true");
        builder.AppendLine($"sampleCount={samples.Count}");
        foreach (var group in samples.GroupBy(static value => value.Operation, StringComparer.Ordinal))
        {
            foreach (var sample in group)
            {
                builder.AppendLine($"operation={sample.Operation};scope={sample.Scope};rawElapsedMs={sample.ElapsedMs.ToString("F4", CultureInfo.InvariantCulture)};rawAllocatedBytes={sample.AllocatedBytes}");
            }
        }
        builder.AppendLine($"blockingDelta={blockingDelta}");
        builder.AppendLine($"environment: os={environment.Os};architecture={environment.Architecture};processors={environment.Processors};serverGC={environment.ServerGC};stopwatchFrequency={environment.StopwatchFrequency};processPriority={environment.ProcessPriority};affinity={environment.Affinity};power={environment.Power};runtime={environment.Runtime};targetFramework={environment.TargetFramework};configuredSdk={environment.ConfiguredSdk}");
        return builder.ToString();
    }

    private static long AllocatedBytes(string scope) => scope switch
    {
        "current-thread" => GC.GetAllocatedBytesForCurrentThread(),
        "process-global" => GC.GetTotalAllocatedBytes(false),
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown allocation scope."),
    };

    private static IReadOnlyDictionary<string, string> ParseArtifactRow(string text, string label)
    {
        var prefix = $"- {label}:";
        var line = text.Split('\n')
            .Select(static value => value.TrimEnd('\r'))
            .Single(value => value.StartsWith(prefix, StringComparison.Ordinal));
        return line[prefix.Length..]
            .Trim()
            .Trim('`')
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(static value => value.Split('=', 2, StringSplitOptions.TrimEntries))
            .ToDictionary(static value => value[0], static value => value[1].Trim('`'), StringComparer.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static byte[] OpaqueAlphaBytes(int count)
    {
        var bytes = new byte[count];
        Array.Fill(bytes, byte.MaxValue);
        return bytes;
    }

    private static byte[] OpaqueRgbaBytes(int pixelCount)
    {
        var bytes = new byte[checked(pixelCount * 4)];
        for (var index = 0; index < pixelCount; index++)
        {
            var offset = index * 4;
            bytes[offset] = 0x20;
            bytes[offset + 1] = 0xA0;
            bytes[offset + 2] = 0xE0;
            bytes[offset + 3] = byte.MaxValue;
        }
        return bytes;
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Mosaica solution root was not found.");
    }

    private static string Sha256(byte[] bytes)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private readonly record struct CounterSnapshot(
        long SourceFetches,
        long FetchStarts,
        long DecodeStarts,
        long PrepareStarts,
        long PreparationBuilds,
        long PointPrepares,
        long LinePrepares,
        long Publishes,
        long CandidatePasses,
        long CollisionPasses,
        long SubmissionRevision,
        long Generation,
        IReadOnlyList<TileId> Target,
        SurfacePixels Pixels = default,
        PreparedSemanticSnapshot Semantic = default,
        CameraState Camera = default,
        ViewportSnapshot? FrameViewport = null)
    {
        internal CounterSnapshot DeltaFrom(CounterSnapshot before) => this with
        {
            SourceFetches = SourceFetches - before.SourceFetches,
            FetchStarts = FetchStarts - before.FetchStarts,
            DecodeStarts = DecodeStarts - before.DecodeStarts,
            PrepareStarts = PrepareStarts - before.PrepareStarts,
            PreparationBuilds = PreparationBuilds - before.PreparationBuilds,
            PointPrepares = PointPrepares - before.PointPrepares,
            LinePrepares = LinePrepares - before.LinePrepares,
            Publishes = Publishes - before.Publishes,
            CandidatePasses = CandidatePasses - before.CandidatePasses,
            CollisionPasses = CollisionPasses - before.CollisionPasses,
            SubmissionRevision = SubmissionRevision - before.SubmissionRevision,
            Generation = Generation - before.Generation,
        };
    }

    private readonly record struct BaseSequenceEvidence(
        string Owner,
        CounterSnapshot Cold,
        CounterSnapshot Warm,
        CounterSnapshot CameraOnly,
        CounterSnapshot WarmDelta,
        CounterSnapshot CameraDelta);

    private readonly record struct PreparedSemanticSnapshot(string Text, string Icon, int LabelCount);
    private readonly record struct SurfacePixels(ulong Digest, int NonTransparentPixels, int Width, int Height);
    private readonly record struct FrameRenderEvidence(SurfacePixels Pixels, ViewportSnapshot Viewport);
    private readonly record struct RawSample(string Operation, double ElapsedMs, long AllocatedBytes, string Scope);
    private readonly record struct EnvironmentEvidence(
        string Os, string Architecture, int Processors, bool ServerGC, long StopwatchFrequency,
        string ProcessPriority, string Affinity, string Power, string Runtime, string TargetFramework, string ConfiguredSdk)
    {
        internal static EnvironmentEvidence Capture() => new(
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC,
            Stopwatch.Frequency,
            Process.GetCurrentProcess().PriorityClass.ToString(),
            "unmeasured",
            OperatingSystem.IsWindows() ? "unknown" : "not-windows",
            RuntimeInformation.FrameworkDescription,
            typeof(P9PerformanceClosureTests).Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName ?? "unknown",
            "10.0.302");
    }

    private readonly record struct OverlayRenderEvidence(
        SurfacePixels Pixels,
        SkiaOverlayProjectionDiagnosticsSnapshot Projection,
        SkiaOverlayResourceDiagnosticsSnapshot Resources,
        int CallbackCount,
        string? HitId,
        int SurfaceIdentity);

    private readonly record struct OverlaySequenceEvidence(string Owner, OverlayRenderEvidence Initial, OverlayRenderEvidence Updated);
    private readonly record struct SurfaceSequenceEvidence(string Owner, SkiaRenderSurfaceDiagnosticsSnapshot Diagnostics);

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<Mosaica.Control.MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<Mosaica.Control.MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingSymbolSource : IMvtTileSource
    {
        private int _fetchCount;
        public int FetchCount => Volatile.Read(ref _fetchCount);
        public MvtTileSourceDescriptor Descriptor { get; } = new("source", new TilePyramidSpec(0, 4, true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            return new ValueTask<MvtFetchResult>(MvtFetchResult.FromData(tile, TileBytes()));
        }

        private static byte[] TileBytes()
        {
            var feature = new List<byte>();
            Tag(feature, 2, 2); Bytes(feature, [0, 0]);
            Tag(feature, 3, 0); Varint(feature, 1);
            Tag(feature, 4, 2);
            var geometry = new List<byte>();
            Varint(geometry, 9); Varint(geometry, 512); Varint(geometry, 512);
            Bytes(feature, geometry.ToArray());

            var layer = new List<byte>();
            Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes("labels"));
            Tag(layer, 2, 2); Bytes(layer, feature.ToArray());
            Tag(layer, 3, 2); Bytes(layer, Encoding.UTF8.GetBytes("name"));
            Tag(layer, 4, 2);
            var value = new List<byte>(); Tag(value, 1, 2); Bytes(value, Encoding.UTF8.GetBytes("benchmark")); Bytes(layer, value.ToArray());
            Tag(layer, 5, 0); Varint(layer, 1024); Tag(layer, 15, 0); Varint(layer, 2);
            var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray());
            return tile.ToArray();
        }

        private static void Tag(List<byte> output, int field, int wireType) => Varint(output, (uint)((field << 3) | wireType));
        private static void Bytes(List<byte> output, byte[] value) { Varint(output, (uint)value.Length); output.AddRange(value); }
        private static void Varint(List<byte> output, uint value) { while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; } output.Add((byte)value); }
    }
}
