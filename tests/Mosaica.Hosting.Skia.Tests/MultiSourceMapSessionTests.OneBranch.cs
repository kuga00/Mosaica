using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class MultiSourceMapSessionTests
{
    private static StyleDocumentContext TextAndIconContext()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a-group","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24,"icon-image":"marker"}}]}
            """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
    }

    // The four z3 tiles, label order and empty glyph payloads are the fixed
    // single-branch reference captured at 62f6e5b. Check the whole D6-D9 stream.
    private static IEnumerable<string> ReferenceEvents(string? point, string? line, bool icon)
    {
        string[] tiles = ["6/2", "6/3", "7/2", "7/3"];
        var candidates = new List<string>();
        var commands = new List<string>();
        if (point is not null)
        {
            foreach (var tile in new[] { "6/2", "7/2", "6/3", "7/3" })
            {
                candidates.Add($"a/{point}/1/0/3/{tile}/0/Text");
                if (icon) candidates.Add($"a/{point}/1/0/3/{tile}/0/Icon");
            }
            commands.AddRange(tiles.Select(tile => $"a/{point}/1/0/3/{tile}/0/Text"));
        }
        if (line is not null)
        {
            var labels = tiles.Select(tile => $"a/{line}/0/0/3/{tile}/0/Text").ToArray();
            candidates.AddRange(labels);
            candidates.AddRange(labels);
            foreach (var label in labels) { commands.Add(label); commands.Add(label); }
        }
        foreach (var candidate in candidates) yield return $"D6Candidate/Reached/CandidateBuilt/{candidate}/-/1";
        yield return $"D8Command/Completed/CommandBuilt/-/-/{candidates.Count}";
        yield return $"D7Collision/Completed/CompleteVariant/-/-/{candidates.Count}";
        foreach (var command in commands) yield return $"D8Command/Reached/CommandBuilt/{command}/-/1";
        yield return $"D8Command/Reached/CommandBuilt/-/-/{commands.Count}";
        foreach (var command in commands)
        {
            if (icon) yield return $"D9Skia/Terminal/ClipOutside/{command.Replace("/Text", "/Icon")}/-/0";
            yield return $"D9Skia/Terminal/EmptyPayload/{command}/-/0";
            yield return $"D9Skia/Terminal/ClipOutside/{command}/-/0";
        }
    }

    private static void AssertTransparentReference(uint[] pixels)
    {
        Assert.Equal(480 * 360, pixels.Length);
        Assert.True(pixels.AsSpan().IndexOfAnyExcept(0u) < 0);
    }

    private static void AssertFillReference(uint[] pixels)
    {
        // SHA-256 of the row-major little-endian ARGB values, including antialiased edges.
        Assert.Contains(0xFF336699u, pixels);
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan());
        Assert.Equal("CBE0C846632A4A41F091B2ECA7C9F96031918ED5B165414B2E1DEA7E0D6E45FC",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_OnePointPlanAccountsForCandidatesAndWinners(bool icon)
    {
        var context = icon ? TextAndIconContext() : GlobalPointContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            IStyleAssetResolver resolver = icon ? new FoundGlyphAndSpriteResolver() : new FoundGlyphResolver();
            session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver, diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
            session.Start();
            using var frame = await AcquireAsync(session, f => f.IsComplete);
            var plan = frame.LabelPlanForTesting;
            Assert.Equal((1, 1), session.LabelPassForTesting!.GetAttemptCountsForTesting(plan));
            Assert.Equal(4, plan.Placements.Count);
            var sequence = LastPresentationSnapshotSequence(collector);
            AssertTransparentReference(RenderMultiSourceFramePixels(frame));
            var bundle = CaptureCompletedPresentationBundle(collector, sequence, frame.HostingFrame);
            Assert.Equal(LabelPresentationTerminalReason.RenderCompleted, bundle.PresentationSnapshot.TerminalReason);
            Assert.Equal(ReferenceEvents(icon ? "a-group" : "a-label", null, icon), NormalizePointEvents(bundle));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_LinePositionsAndDiagnosticsMatchReference(bool mixed)
    {
        var context = mixed ? GlobalMixedLabelContext() : GlobalLineContext(singleSource: true);
        var snapshot = await CaptureSingleSourceLineParityAsync(context, multiSource: true, mixed);
        AssertTransparentReference(snapshot.Pixels);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, snapshot.LineOutcome);
        Assert.Equal(8, snapshot.DescriptorCount);
        Assert.Equal(LabelPresentationTerminalReason.RenderCompleted, snapshot.TerminalReason);
        Assert.True(snapshot.SequencesStrictlyIncrease);
        Assert.Equal(ReferenceEvents(mixed ? "point" : null, mixed ? "line" : "a-line", false), snapshot.Events);
        Assert.Equal(4, snapshot.PinCount);
        Assert.Equal(snapshot.PinCount, snapshot.ReleasedPinCount);
        Assert.Equal(1, snapshot.FrameDisposeCount);
        Assert.Equal(mixed ? 12 : 8, snapshot.Placements.Length);
        var index = 0;
        if (mixed)
            foreach (var x in new[] { -149.475555555556, 362.524444444445 })
                foreach (var y in new[] { -214.052037816695, 297.947962183305 })
                    Check("Point/1/a/point/1/Text", x, y);
        foreach (var x in new[] { -346.475555555556, 165.524444444445 })
            foreach (var y in new[] { -214.052037816695, 297.947962183305 })
                foreach (var offset in new[] { 0, 250 })
                    Check(mixed ? "Registered/1/a/line/0/Text" : "Registered/1/a/a-line/0/Text", x + offset, y);

        void Check(string identity, double x, double y)
        {
            var actual = snapshot.Placements[index++];
            Assert.Equal(identity, actual.Identity);
            Assert.InRange(Math.Abs(actual.Position.X - x), 0, 1e-6);
            Assert.InRange(Math.Abs(actual.Position.Y - y), 0, 1e-6);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_ReadmissionReleasesOneSlotAndClearsTicket()
    {
        var result = await CaptureLineReadmissionParityAsync(multiSource: true);
        Assert.Equal(new LineReadmissionParitySnapshot(916, 1, 1, 15, false, 0), result);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_ProvisionalLinesCommitOnceAtReferencePositions()
    {
        var result = await CaptureProgressiveMultiSourceAsync();
        Assert.True(result.ProvisionalNonEmpty);
        Assert.Equal(LinePhaseAttemptOutcome.Provisional, result.ProvisionalOutcome);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, result.FinalOutcome);
        Assert.Equal(8, result.FinalDescriptorCount);
        Assert.Equal(new[]
        {
            "Registered/-346.475556/-214.052038/1/", "Registered/-96.475556/-214.052038/1/",
            "Registered/-346.475556/297.947962/1/", "Registered/-96.475556/297.947962/1/",
            "Registered/165.524444/-214.052038/1/", "Registered/415.524444/-214.052038/1/",
            "Registered/165.524444/297.947962/1/", "Registered/415.524444/297.947962/1/",
        }, result.FinalPlacements);
        AssertTransparentReference(result.FinalPixels);
        Assert.Equal(1UL, result.CommitEpoch);
        Assert.Equal(0, result.ActiveFrameKeyCount);
        Assert.Equal(1, result.ProvisionalDisposeCount);
        Assert.Equal(1, result.FinalDisposeCount);
        Assert.Equal(result.FinalPinCount, result.FinalReleasedPinCount);
        Assert.Equal(0, result.ActiveFetchCount);
        Assert.Equal(0, result.UnfinishedReleaseCount);
        Assert.True(result.SessionClean);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task CurrentSession_RejectedCandidatesKeepTheLastPresentedPixels() =>
        ExerciseMultiPresentationOwnerAsync();

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_EmptyLinePhaseDrainsAfterOneCommit()
    {
        var result = await CaptureCompleteEmptyLineParityAsync(multiSource: true);
        AssertTransparentReference(result.Pixels);
        Assert.Equal(ReferenceEvents(null, null, false), result.Events);
        Assert.Equal(LinePhaseAttemptOutcome.NoDescriptors, result.LineOutcome);
        Assert.Equal(0, result.DescriptorCount);
        Assert.Equal(1UL, result.CommitEpoch);
        Assert.Equal(0, result.ContentKeyCount);
        Assert.Equal(0, result.ActiveFrameKeyCount);
        Assert.Equal(LabelPresentationTerminalReason.NoLabelPlacements, result.TerminalReason);
        Assert.True(result.SequencesStrictlyIncrease);
        Assert.Equal(0, result.InvalidationCount);
        Assert.Equal(0, result.ReadmissionQueueCount);
        Assert.Equal(4, result.PinCount);
        Assert.Equal(result.PinCount, result.ReleasedPinCount);
        Assert.True(result.PlanDisposed);
        Assert.Equal(1, result.FrameDisposeCount);
        Assert.True(result.TokenDrained);
        Assert.True(result.CurrentTokenCleared);
        Assert.Equal(0, result.RetainedTokenCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_PendingGlyphReleasesAllPinsWithoutClaimingCompletion()
    {
        var result = await CaptureSingleSourcePartialParityAsync(multiSource: true);
        AssertTransparentReference(result.Pixels);
        Assert.False(result.IsComplete);
        Assert.Equal(0, result.LabelPlacementCount);
        Assert.Equal(ReferenceEvents(null, null, false), result.Events);
        Assert.Equal(LabelPresentationTerminalReason.NoLabelPlacements, result.TerminalReason);
        Assert.Equal(4, result.PinCount);
        Assert.Equal(result.PinCount, result.ReleasedPinCount);
        Assert.Equal(1, result.FrameDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_DisposalCancelsEveryHeldGeometryFetch()
    {
        var source = new ControlledPointLineGeometrySource("a");
        try
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            BindOneBranch(session, source, GlobalMixedLabelContext(), new FoundGlyphResolver());
            session.Start();
            await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, source.UnfinishedReleaseCount);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, source.CancelledFetchCount);
            Assert.Equal(0, source.ActiveFetchCount);
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_FillMatchesReferenceWithNoLabelCommands(bool mixedGeometry)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var context = PixelParityContext();
            IMvtTileSource source = mixedGeometry ? new MixedGeometrySource("a") : new RenamedSource("a");
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
            session.Start();
            using var frame = await AcquireAsync(session, f => f.IsComplete);
            var plan = frame.LabelPlanForTesting;
            Assert.Empty(plan.Placements);
            Assert.Equal(LinePhaseAttemptResult.NoDescriptors, plan.LinePhaseAttempt);
            Assert.Equal(4, plan.PinCountForTesting);
            AssertFillReference(RenderMultiSourceFramePixels(frame));
            frame.Dispose();
            var bundle = collector.GetExport().PresentationFrameBundles.Last(b => b.HostingFrame == frame.HostingFrame);
            Assert.Equal(ReferenceEvents(null, null, false), NormalizePointEvents(bundle));
            Assert.Equal(LabelPresentationTerminalReason.NoLabelPlacements, bundle.PresentationSnapshot.TerminalReason);
            Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
            Assert.True(plan.IsDisposed);
            Assert.Equal(1, frame.DisposeCountForTesting);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_OnlyFullCoveragePassesFiftyHeldTileCycles()
    {
        for (var i = 0; i < 50; i++)
            await RunHeldTileCycleAsync();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_FailureDrainsAcquisitionBeforeShutdown(bool afterRejection)
    {
        var steps = new List<string>();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunHeldTileCycleAsync(afterRejection ? FailurePoint.AfterRejection : FailurePoint.BeforeRelease, steps.Add));
        Assert.Equal("held tile failure", thrown.Message);
        Assert.Equal(afterRejection
            ? new[] { "released", "frame disposed", "shutdown" }
            : new[] { "released", "shutdown" }, steps);
    }

    private enum FailurePoint { None, BeforeRelease, AfterRejection }

    private static async Task RunHeldTileCycleAsync(FailurePoint failure = FailurePoint.None,
        Action<string>? observe = null)
    {
        var view = HeadlessRenderTests.Viewport();
        var source = new ControlledParitySource("a", 4);
        var options = new TileLoadCoordinatorOptions(maxConcurrentFetches: 4, maxConcurrentDecodePrepares: 4, workerCount: 4);
        var session = new MultiSourceMapSession(view, coordinatorOptions: options);
        Task<MultiSourceMapFrame>? acquisition = null;
        var targets = TileCoverage.ComputeNorthUp(view.Camera.CenterWorld, view.Camera.Zoom,
            view.Metrics, source.Descriptor.Pyramid).OrderBy(t => t.Tile.Y).ThenBy(t => t.Tile.X).ToArray();
        try
        {
            BindOneBranch(session, source);
            session.Start();
            var branch = Assert.Single(session.BranchesForTesting);
            Assert.Equal(4, targets.Length);
            Assert.Equal(targets, branch.Targets.OrderBy(t => t.Tile.Y).ThenBy(t => t.Tile.X));
            await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (failure == FailurePoint.BeforeRelease) throw new InvalidOperationException("held tile failure");

            var held = targets[^1].Tile;
            source.ReleaseExcept(held);
            var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            acquisition = AcquireCompleteAsync();
            var first = await Task.WhenAny(rejected.Task, acquisition).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(rejected.Task, first);
            Assert.False(acquisition.IsCompleted);
            Assert.Equal(1, source.UnreleasedCount);
            if (failure == FailurePoint.AfterRejection) throw new InvalidOperationException("held tile failure");
            source.Release(held);

            async Task<MultiSourceMapFrame> AcquireCompleteAsync()
            {
                var expected = targets.Where(t => t.Tile != held).ToArray();
                foreach (var target in expected)
                    await branch.Handle!.WaitForOutcomeAsync(target.Tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                for (var i = 0; i < 2; i++)
                {
                    using var partial = await AcquireAsync(session, _ => true);
                    Assert.False(partial.IsComplete);
                    Assert.Equal(expected, partial.Items.Select(item => item.Placement));
                    partial.Dispose();
                    Assert.Equal(1, partial.DisposeCountForTesting);
                    if (i == 0) session.QueueInvalidationForTesting(session.Generation);
                }
                rejected.SetResult();
                await branch.Handle!.WaitForOutcomeAsync(held).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                return await AcquireAsync(session, f => f.IsComplete);
            }
        }
        finally
        {
            try
            {
                source.ReleaseAll();
                await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, source.UnreleasedCount);
                observe?.Invoke("released");
                if (acquisition is not null)
                {
                    using var frame = await acquisition.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(frame.IsComplete);
                    Assert.Equal(targets, frame.Items.Select(item => item.Placement));
                    AssertFillReference(RenderMultiSourceFramePixels(frame));
                    frame.Dispose();
                    Assert.Equal(1, frame.DisposeCountForTesting);
                    observe?.Invoke("frame disposed");
                }
            }
            finally
            {
                observe?.Invoke("shutdown");
                await session.DisposeAsync();
            }
        }
    }
}
