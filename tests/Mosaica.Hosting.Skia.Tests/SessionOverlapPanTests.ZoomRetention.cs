using System.Threading.Channels;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class SessionOverlapPanTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT1_FractionalZoomReusesRuntimeCoordinatorAndTiles()
    {
        await using var fixture = await Fixture.Create(retained: true, visibleText: true, pointPayload: true);
        var session = fixture.Session;
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var coordinator = branch.Coordinator;
        var before = fixture.Fetches.ToArray();
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var next = ZoomAt(14.25);

        session.SetViewport(next);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.Same(coordinator, branch.Coordinator);
        Assert.Equal(generation + 1, session.Generation);
        Assert.Equal(revision + 1, session.SubmissionRevision);
        using var frame = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == next);
        Assert.NotEmpty(frame.Items);
        Assert.Equal(before.OrderBy(item => item.Key.X), fixture.Fetches.OrderBy(item => item.Key.X));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT2_CrossingDataZoomAndReturningReusesOffscreenReadyTiles()
    {
        await using var fixture = await Fixture.Create(retained: true, zoomTiles: true,
            visibleText: true, pointPayload: true);
        var session = fixture.Session;
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var initial = ZoomAt(14.25);
        session.SetViewport(initial);
        using var first = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == initial);
        var before = fixture.Fetches.ToArray();
        Assert.InRange(before.Length, 1, 64);
        Assert.All(before, item => Assert.Equal(14, item.Key.Z));

        var detail = ZoomAt(15.1);
        session.SetViewport(detail);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        using (var frame = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == detail))
        {
            Assert.NotEmpty(frame.Items);
            Assert.All(frame.Items, item => Assert.Equal(15, item.Placement.Tile.Z));
            Assert.Contains(fixture.Fetches, item => item.Key.Z == 15);
        }

        session.SetViewport(initial);
        using var returned = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == initial);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.NotEmpty(returned.Items);
        Assert.All(returned.Items, item => Assert.Equal(14, item.Placement.Tile.Z));
        Assert.Equal(before.OrderBy(item => item.Key.X),
            fixture.Fetches.Where(item => item.Key.Z == 14).OrderBy(item => item.Key.X));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("multiple")]
    [InlineData("binding")]
    [InlineData("metrics")]
    [InlineData("bearing")]
    [InlineData("padding")]
    [InlineData("off")]
    [InlineData("pan")]
    public async Task ZoomT3_IneligibleTransitionsStillRecreate(string condition)
    {
        await using var fixture = await Fixture.Create(multiple: condition == "multiple", retained: condition != "off",
            symbol: condition == "off", zoomChangesBinding: condition == "binding");
        var session = fixture.Session;
        var runtime = session.RuntimeForTesting;
        var branches = session.BranchesForTesting.ToArray();
        var next = condition switch
        {
            "metrics" => new ViewportSnapshot(ZoomAt(14.25).Camera, new ViewportMetrics(new SizeD(768, 256), 1.5)),
            "bearing" => ZoomAt(14.25, bearing: 15),
            "padding" => ZoomAt(14.25, padding: new Insets(4, 0, 0, 0)),
            "pan" => At(1280),
            _ => ZoomAt(14.25)
        };
        if (condition == "multiple")
        {
            Assert.Equal(2, branches.Length);
            Assert.All(branches, branch => Assert.Equal(branch.CurrentSubmission.Targets.ToArray(),
                TileCoverage.ComputeNorthUp(next.Camera.CenterWorld, next.Camera.Zoom,
                    next.Metrics, fixture.Descriptor.Pyramid).ToArray()));
        }
        session.SetViewport(next);
        Assert.NotSame(runtime, session.RuntimeForTesting);
        Assert.All(session.BranchesForTesting, branch => Assert.DoesNotContain(branch, branches));
        if (condition == "binding") Assert.Empty(session.BranchesForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT4_ReevaluatesLabelSizeAndNotifiesWhenNewGlyphArrives()
    {
        await using var fixture = await Fixture.Create(retained: true, visibleText: true, pointPayload: true,
            zoomLabels: true);
        var session = fixture.Session;
        var runtime = session.RuntimeForTesting;
        static bool IsBase(LabelPlacementResult item) => item.Glyphs.Any(glyph => glyph.CodePoint == 65);
        static bool IsLate(LabelPlacementResult item) => item.Glyphs.Any(glyph => glyph.CodePoint == 256);
        using var initial = await ZoomFrame(session, candidate => candidate.IsComplete
            && candidate.LabelPlanForTesting.Placements.Any(IsBase));
        var next = ZoomAt(14.25);
        var notifications = ZoomNotifications(session);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        session.SetViewport(next);
        Assert.Same(runtime, session.RuntimeForTesting);
        var transition = await ReadZoomNotification(session, notifications, timeout.Token);
        using (var pending = await ZoomFrame(session, candidate => candidate.Viewport == next
            && candidate.LabelPlanForTesting.Placements.Any(IsBase)))
        {
            await fixture.LateGlyphRequested.Task.WaitAsync(timeout.Token);
            Assert.DoesNotContain(pending.LabelPlanForTesting.Placements, IsLate);
            var oldLabel = initial.LabelPlanForTesting.Placements.First(item => IsBase(item)
                && pending.LabelPlanForTesting.Placements.Any(other => other.GroupId == item.GroupId));
            var newLabel = Assert.Single(pending.LabelPlanForTesting.Placements, item => IsBase(item)
                && item.GroupId == oldLabel.GroupId);
            Assert.Equal(16, oldLabel.TextSizeLogical);
            Assert.Equal(24, newLabel.TextSizeLogical);
            Assert.NotEqual(oldLabel.ScreenPosition, newLabel.ScreenPosition);
        }
        fixture.ReleaseLateGlyph.TrySetResult();
        var glyphReady = await ReadZoomNotification(session, notifications, timeout.Token);
        Assert.True(glyphReady.Sequence > transition.Sequence);
        using var complete = await ZoomFrame(session, candidate => candidate.Viewport == next && candidate.IsComplete
            && candidate.LabelPlanForTesting.Placements.Any(IsLate));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT5_LoadCompletionInvalidatesCurrentGenerationAfterTransition()
    {
        await using var fixture = await Fixture.Create(retained: true, zoomTiles: true, holdDetail: true);
        var session = fixture.Session;
        var notifications = ZoomNotifications(session);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var detail = ZoomAt(15.1);
        session.SetViewport(detail);
        var transition = await ReadZoomNotification(session, notifications, timeout.Token);
        await fixture.DetailRequested.Task.WaitAsync(timeout.Token);
        fixture.ReleaseDetail.TrySetResult();
        var progress = await ReadZoomNotification(session, notifications, timeout.Token);
        Assert.True(progress.Sequence > transition.Sequence);
        using var frame = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == detail);
        Assert.NotEmpty(frame.Items);
        Assert.All(frame.Items, item => Assert.Equal(15, item.Placement.Tile.Z));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT6_RetainedSubmissionFailureLeavesRequestUnchanged()
    {
        await using var fixture = await Fixture.Create(retained: true, zoomTiles: true);
        var session = fixture.Session;
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var viewport = session.ViewportForTesting;
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var submission = branch.CurrentSubmission;
        var failure = new InvalidOperationException("zoom preflight");
        session.SubmissionFailureForTesting = () => failure;
        var next = ZoomAt(15.1);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.SetViewport(next)));
        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
        Assert.Equal(viewport, session.ViewportForTesting);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        Assert.Same(submission, branch.CurrentSubmission);
        session.SubmissionFailureForTesting = null;
        session.SetViewport(next);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        using var frame = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == next);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomT7_OffscreenOtherZoomTilesOnlyDrawAsAllowedParentFallback()
    {
        await using var fixture = await Fixture.Create(retained: true, zoomTiles: true, holdDetail: true,
            allowFirstDetail: true);
        var session = fixture.Session;
        var detail = new ViewportSnapshot(new CameraState(At(640).Camera.CenterWorld, 15.1, 0, Insets.Zero),
            At(128).Metrics);
        session.SetViewport(detail);
        var targets = Assert.Single(session.BranchesForTesting).CurrentSubmission.Targets.ToArray();
        Assert.NotEmpty(targets);
        Assert.All(targets, item => Assert.Equal(15, item.Tile.Z));
        Assert.True(fixture.Fetches.ContainsKey(A));
        Assert.DoesNotContain(targets, target => target.Tile.X / 2 == A.X && target.Tile.Y / 2 == A.Y);
        await fixture.DetailRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (var pending = await ZoomFrame(session, candidate => candidate.Viewport == detail))
        {
            Assert.False(pending.IsComplete);
            Assert.Contains(pending.Items, item => item.Origin == MapPresentationOrigin.Target);
            Assert.All(pending.Items, item =>
            {
                if (item.Origin == MapPresentationOrigin.Target) Assert.Contains(item.Placement, targets);
                else Assert.Contains(targets, target => item.Placement.Tile.Z == 14
                    && target.Tile.X / 2 == item.Placement.Tile.X && target.Tile.Y / 2 == item.Placement.Tile.Y
                    && target.Wrap == item.Placement.Wrap);
            });
        }
        fixture.ReleaseDetail.TrySetResult();
        using var complete = await ZoomFrame(session, candidate => candidate.IsComplete && candidate.Viewport == detail);
        Assert.NotEmpty(complete.Items);
        Assert.All(complete.Items, item =>
        {
            Assert.Equal(MapPresentationOrigin.Target, item.Origin);
            Assert.Contains(item.Placement, targets);
        });
    }

    private static ViewportSnapshot ZoomAt(double zoom, double bearing = 0, Insets padding = default)
        => new(new CameraState(At(128).Camera.CenterWorld, zoom, bearing, padding), At(128).Metrics);

    private static ChannelReader<MultiSourceFrameInvalidatedEventArgs> ZoomNotifications(MultiSourceMapSession session)
    {
        var events = Channel.CreateUnbounded<MultiSourceFrameInvalidatedEventArgs>();
        session.FrameInvalidated += (_, args) => events.Writer.TryWrite(args);
        return events.Reader;
    }

    private static async Task<MultiSourceFrameInvalidatedEventArgs> ReadZoomNotification(
        MultiSourceMapSession session, ChannelReader<MultiSourceFrameInvalidatedEventArgs> events, CancellationToken token)
    {
        while (true)
        {
            var item = await events.ReadAsync(token);
            if (item.Generation == session.Generation && item.SubmissionRevision == session.SubmissionRevision) return item;
        }
    }

    private static async Task<MultiSourceMapFrame> ZoomFrame(MultiSourceMapSession session,
        Func<MultiSourceMapFrame, bool> accept)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var frame = session.TryAcquireFrame();
            if (frame is not null && accept(frame)) return frame;
            frame?.Dispose();
            await Task.Delay(10, timeout.Token);
        }
    }
}
