using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Control.Tests;

[CollectionDefinition("SharedHookSerial", DisableParallelization = true)]
public sealed class SharedHookSerialCollection;

[Collection("SharedHookSerial")]
public sealed class OverlayModelTests
{
    private static readonly MapOverlayColor Red = new(255, 0, 0, 255);

    [Fact]
    public void A1_ConstructorsValidateAndSnapshotMutableInputs()
    {
        var points = new[] { new LngLat(0, 0), new LngLat(1, 1) };
        var line = new MapPolyline(" Line ", points, Red, 2);
        points[0] = new LngLat(4, 4);
        Assert.Equal(new LngLat(0, 0), line.Points[0]);
        Assert.Equal(" Line ", line.Id);
        Assert.ThrowsAny<ArgumentException>(() => new MapMarker(" ", default, Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("x", new LngLat(double.MaxValue, 0), Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("x", default, Red, 0));
        Assert.Throws<ArgumentException>(() => new MapMarker("x", default, Red, strokeWidth: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolyline("x", points, Red, 1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolyline("x", points, Red, 1, lineCap: (MapOverlayLineCap)99));

        var exterior = new[] { new LngLat(-1, -1), new LngLat(1, -1), new LngLat(0, 1) };
        var hole = new[] { new LngLat(-.2, -.2), new LngLat(.2, -.2), new LngLat(0, .2) };
        IReadOnlyList<LngLat>[] holes = [hole];
        var polygon = new MapPolygon("p", exterior, holes, Red);
        exterior[0] = default; hole[0] = default; holes[0] = exterior;
        Assert.Equal(new LngLat(-1, -1), polygon.Exterior[0]);
        Assert.Equal(new LngLat(-.2, -.2), polygon.Holes[0][0]);
        Assert.Throws<NotSupportedException>(() => ((IList<LngLat>)polygon.Exterior)[0] = default);
    }

    [Fact]
    public async Task A2_AtomicOperationsPreserveOrderIdentityAndUnrelatedListReference()
    {
        await using var model = Model();
        Assert.Empty(model.Snapshot.Overlays);
        var marker = new MapMarker("a", default, Red);
        var line = new MapPolyline("A", [new LngLat(0, 0), new LngLat(1, 0)], Red, 2);
        Assert.Equal(1UL, model.AddOverlay(marker));
        Assert.Equal(2UL, model.AddOverlay(line));
        Assert.Equal(new[] { "a", "A" }, model.Snapshot.Overlays.Select(x => x.Id));
        Assert.Throws<ArgumentException>(() => model.AddOverlay(marker));
        var replacement = new MapMarker("a", new LngLat(2, 0), Red);
        model.UpdateOverlay(replacement);
        Assert.Same(replacement, model.Snapshot.Overlays[0]);
        Assert.Throws<ArgumentException>(() => model.UpdateOverlay(new MapMarker("missing", default, Red)));
        var revision = model.Snapshot.Revision;
        Assert.Equal(revision, model.RemoveOverlay("missing"));
        var overlays = model.Snapshot.Overlays;
        model.SetViewport(new MapViewport(201, 100, 1));
        Assert.Same(overlays, model.Snapshot.Overlays);
        model.RemoveOverlay("A");
        Assert.Single(model.Snapshot.Overlays);
        model.ReplaceOverlays([line, marker]);
        Assert.Equal(new[] { "A", "a" }, model.Snapshot.Overlays.Select(x => x.Id));
        Assert.Throws<ArgumentException>(() => model.ReplaceOverlays([marker, marker]));
    }

    [Fact]
    public void A3_HitTestUsesReverseZOrderAnchorsLinesPolygonsHolesAndVisibility()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var polygon = new MapPolygon("polygon",
            [new(-2, -2), new(2, -2), new(2, 2), new(-2, 2)],
            [[new(-.5, -.5), new(.5, -.5), new(.5, .5), new(-.5, .5)]], Red);
        var line = new MapPolyline("line", [new(-2, 0), new(2, 0)], Red, 4, zIndex: 1);
        var marker = new MapMarker("marker", default, Red, 20, MapMarkerAnchor.Top, zIndex: 2);
        model.ReplaceOverlays([polygon, line, marker]);
        var center = new ScreenPoint(100, 50);
        Assert.Same(marker, model.Snapshot.HitTest(new ScreenPoint(100, 60)));
        Assert.Same(marker, model.Snapshot.HitTest(center));
        model.ReplaceOverlays([polygon]);
        Assert.Same(polygon, model.Snapshot.HitTest(new ScreenPoint(102, 50), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.Snapshot.HitTest(new ScreenPoint(double.NaN, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.Snapshot.HitTest(center, 513));
    }

    [Fact]
    public void A4_EqualZUsesLaterSnapshotIndexAndExtremeOverlayIsOmittedIndependently()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var first = new MapMarker("z", default, Red);
        var extreme = new MapMarker("extreme", new LngLat(1e100, 0), Red);
        var last = new MapMarker("a", default, Red);
        model.ReplaceOverlays([first, extreme, last]);
        Assert.Same(last, model.Snapshot.HitTest(new ScreenPoint(100, 50)));
    }

    [Fact]
    public void A5_MapCameraRejectsFiniteUnprojectableLongitude()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapCamera(new LngLat(double.MaxValue, 0), 0));
        _ = new MapCamera(new LngLat(540, 0), 0);

        using var normalScale = new SyncModel(Model());
        using var doubleScale = new SyncModel(new MapModel(new Adapter(), new MapCamera(default, 0), new MapViewport(200, 100, 2)));
        var marker = new MapMarker("m", default, Red);
        normalScale.Value.ReplaceOverlays([marker]);
        doubleScale.Value.ReplaceOverlays([marker]);
        Assert.Same(marker, normalScale.Value.Snapshot.HitTest(new ScreenPoint(100, 50)));
        Assert.Same(marker, doubleScale.Value.Snapshot.HitTest(new ScreenPoint(100, 50)));

        var wrapped = new MapMarker("wrapped", new LngLat(360, 0), Red);
        normalScale.Value.ReplaceOverlays([marker, wrapped]);
        Assert.Same(marker, normalScale.Value.Snapshot.HitTest(new ScreenPoint(100, 50)));
        Assert.Same(wrapped, normalScale.Value.Snapshot.HitTest(new ScreenPoint(612, 50)));
    }

    [Fact]
    public void A2_SnapshotBudgetsAcceptBoundaryAndRejectOneBeyondAtomically()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var points = Enumerable.Repeat(default(LngLat), 16).ToArray();
        var exact = Enumerable.Range(0, 4096)
            .Select(i => (MapOverlay)new MapPolyline(i.ToString(), points, Red, 1)).ToArray();
        model.ReplaceOverlays(exact);
        var accepted = model.Snapshot;
        Assert.Equal(4096, accepted.Overlays.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => model.AddOverlay(new MapMarker("extra", default, Red)));
        Assert.Same(accepted, model.Snapshot);

        var tooManyPoints = new MapPolyline("0", Enumerable.Repeat(default(LngLat), 17).ToArray(), Red, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => model.UpdateOverlay(tooManyPoints));
        Assert.Same(accepted, model.Snapshot);
    }

    [Fact]
    public void A4_AllMarkerAnchorsPlaceTheGeographicPointOnOuterBounds()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        foreach (var anchor in Enum.GetValues<MapMarkerAnchor>())
        {
            var marker = new MapMarker(anchor.ToString(), default, Red, 18, anchor,
                strokeColor: new MapOverlayColor(0, 0, 0, 255), strokeWidth: 2);
            model.ReplaceOverlays([marker]);
            var center = anchor switch
            {
                MapMarkerAnchor.Center => new ScreenPoint(100, 50),
                MapMarkerAnchor.Top => new ScreenPoint(100, 60),
                MapMarkerAnchor.TopRight => new ScreenPoint(90, 60),
                MapMarkerAnchor.Right => new ScreenPoint(90, 50),
                MapMarkerAnchor.BottomRight => new ScreenPoint(90, 40),
                MapMarkerAnchor.Bottom => new ScreenPoint(100, 40),
                MapMarkerAnchor.BottomLeft => new ScreenPoint(110, 40),
                MapMarkerAnchor.Left => new ScreenPoint(110, 50),
                MapMarkerAnchor.TopLeft => new ScreenPoint(110, 60),
                _ => throw new InvalidOperationException(),
            };
            Assert.Same(marker, model.Snapshot.HitTest(center));
        }
    }

    [Fact]
    public void A4_PolylineAndPolygonBoundariesToleranceHolesAndVisibilityAreExact()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var line = new MapPolyline("line", [new(-1, 0), new(1, 0)], Red, 2);
        model.ReplaceOverlays([line]);
        Assert.Same(line, model.Snapshot.HitTest(new ScreenPoint(100, 51)));
        Assert.Null(model.Snapshot.HitTest(new ScreenPoint(100, 52.01)));
        Assert.Same(line, model.Snapshot.HitTest(new ScreenPoint(100, 52.01), 1.1));

        var polygon = new MapPolygon("polygon",
            [new(-4, -4), new(4, -4), new(4, 4), new(-4, 4)],
            [[new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)]],
            new MapOverlayColor(0, 0, 0, 0), fillOpacity: 0);
        model.ReplaceOverlays([polygon]);
        Assert.Same(polygon, model.Snapshot.HitTest(new ScreenPoint(104, 50)));
        Assert.Null(model.Snapshot.HitTest(new ScreenPoint(100, 50)));

        var hidden = new MapMarker("hidden", default, Red, isVisible: false, zIndex: 99);
        model.ReplaceOverlays([polygon, hidden]);
        Assert.Null(model.Snapshot.HitTest(new ScreenPoint(100, 50)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_RunningMutationPublishesOnceAndCallbacksRunOutsideGate()
    {
        var adapter = new RecordingAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(200, 100, 1));
        await model.StartAsync();
        await Eventually(() => adapter.Applied.Count >= 1);
        await Task.Delay(25);
        var events = 0;
        model.SnapshotChanged += (_, _) => { events++; _ = model.Snapshot; };
        var overlay = new MapMarker("marker", default, Red);
        model.AddOverlay(overlay);
        await Eventually(() => adapter.Applied.Any(snapshot => snapshot.Overlays.Count == 1 && ReferenceEquals(snapshot.Overlays[0], overlay)));
        Assert.Equal(1, events);
    }

    [Fact]
    public void A2_AllScalarBoundariesUndefinedEnumsNullShapesAndParameterNamesAreClosed()
    {
        static T Throws<T>(string parameter, Action action) where T : ArgumentException
        { var error = Assert.Throws<T>(action); Assert.Equal(parameter, error.ParamName); return error; }

        Throws<ArgumentNullException>("id", () => new MapMarker(null!, default, Red));
        Throws<ArgumentException>("id", () => new MapMarker(string.Empty, default, Red));
        Throws<ArgumentException>("id", () => new MapMarker(new string('x', 257), default, Red));
        Throws<ArgumentOutOfRangeException>("position", () => new MapMarker("m", new LngLat(0, WebMercator.MaxLatitudeDegrees + 1), Red));
        foreach (var diameter in new[] { double.NaN, double.NegativeInfinity, 0, 4096.0001 })
            Throws<ArgumentOutOfRangeException>("diameter", () => new MapMarker("m", default, Red, diameter));
        _ = new MapMarker("m", default, Red, 4096);
        Throws<ArgumentOutOfRangeException>("anchor", () => new MapMarker("m", default, Red, anchor: (MapMarkerAnchor)(-1)));
        Throws<ArgumentException>("strokeColor", () => new MapMarker("m", default, Red, strokeWidth: 1));
        Throws<ArgumentOutOfRangeException>("strokeWidth", () => new MapMarker("m", default, Red, strokeColor: Red));
        Throws<ArgumentOutOfRangeException>("strokeWidth", () => new MapMarker("m", default, Red, strokeColor: Red, strokeWidth: 512.1));

        Throws<ArgumentNullException>("points", () => new MapPolyline("l", null!, Red, 1));
        Throws<ArgumentOutOfRangeException>("points", () => new MapPolyline("l", [default(LngLat)], Red, 1));
        foreach (var width in new[] { double.NaN, 0, 512.1 })
            Throws<ArgumentOutOfRangeException>("width", () => new MapPolyline("l", [default, default], Red, width));
        foreach (var opacity in new[] { double.NaN, -0.01, 1.01 })
            Throws<ArgumentOutOfRangeException>("opacity", () => new MapPolyline("l", [default, default], Red, 1, opacity));
        Throws<ArgumentOutOfRangeException>("lineJoin", () => new MapPolyline("l", [default, default], Red, 1, lineJoin: (MapOverlayLineJoin)99));
        Throws<ArgumentOutOfRangeException>("lineCap", () => new MapPolyline("l", [default, default], Red, 1, lineCap: (MapOverlayLineCap)99));
        _ = new MapPolyline("l", [default, default], Red, 512, 0, MapOverlayLineJoin.Miter, MapOverlayLineCap.Butt);
        var maximumLine = Enumerable.Repeat(default(LngLat), 65536).ToArray();
        _ = new MapPolyline("maximum", maximumLine, Red, 1, 1);
        Throws<ArgumentOutOfRangeException>("points", () => new MapPolyline("too-many", new LngLat[65537], Red, 1));

        var triangle = new[] { default(LngLat), new LngLat(1, 0), new LngLat(0, 1) };
        Throws<ArgumentNullException>("exterior", () => new MapPolygon("p", null!, [], Red));
        Throws<ArgumentOutOfRangeException>("exterior", () => new MapPolygon("p", [default, default], [], Red));
        Throws<ArgumentNullException>("holes", () => new MapPolygon("p", triangle, null!, Red));
        Throws<ArgumentException>("holes", () => new MapPolygon("p", triangle, [null!], Red));
        Throws<ArgumentOutOfRangeException>("holes", () => new MapPolygon("p", triangle, [[default, default]], Red));
        foreach (var opacity in new[] { double.NaN, -0.01, 1.01 })
            Throws<ArgumentOutOfRangeException>("fillOpacity", () => new MapPolygon("p", triangle, [], Red, opacity));
        Throws<ArgumentException>("outlineColor", () => new MapPolygon("p", triangle, [], Red, outlineWidth: 1));
        Throws<ArgumentOutOfRangeException>("outlineWidth", () => new MapPolygon("p", triangle, [], Red, outlineColor: Red));
        Throws<ArgumentOutOfRangeException>("outlineOpacity", () => new MapPolygon("p", triangle, [], Red, outlineColor: Red, outlineWidth: 1, outlineOpacity: 1.1));
        Throws<ArgumentOutOfRangeException>("outlineJoin", () => new MapPolygon("p", triangle, [], Red, outlineJoin: (MapOverlayLineJoin)99));
        _ = new MapPolygon("maximum-exterior", maximumLine, [], Red, 0, Red, 512, 0, MapOverlayLineJoin.Bevel);
        Throws<ArgumentOutOfRangeException>("exterior", () => new MapPolygon("too-many", new LngLat[65537], [], Red));
        var maximumHoles = Enumerable.Range(0, 1024).Select(_ => (IReadOnlyList<LngLat>)triangle).ToArray();
        _ = new MapPolygon("maximum-holes", triangle, maximumHoles, Red);
        Throws<ArgumentOutOfRangeException>("holes", () => new MapPolygon("too-many-holes", triangle,
            maximumHoles.Append((IReadOnlyList<LngLat>)triangle).ToArray(), Red));

        using var holder = new SyncModel(Model());
        Throws<ArgumentNullException>("overlays", () => holder.Value.ReplaceOverlays(null!));
        Throws<ArgumentException>("overlays", () => holder.Value.ReplaceOverlays([null!]));
        Throws<ArgumentNullException>("overlay", () => holder.Value.AddOverlay(null!));
        Throws<ArgumentNullException>("overlay", () => holder.Value.UpdateOverlay(null!));
        Throws<ArgumentNullException>("id", () => holder.Value.RemoveOverlay(null!));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_AggregatePointLimitsAreAtomicForAddUpdateAndReplace()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var changes = 0; model.SnapshotChanged += (_, _) => changes++;

        var large = new MapPolyline("large", Enumerable.Repeat(default(LngLat), 65534).ToArray(), Red, 1);
        model.ReplaceOverlays([large]);
        model.AddOverlay(new MapMarker("m1", default, Red));
        model.AddOverlay(new MapMarker("m2", default, Red));
        await Eventually(() => changes == 3);
        var exactAdd = model.Snapshot; var addChanges = changes;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.AddOverlay(new MapMarker("m3", default, Red)));
        await Task.Delay(25);
        Assert.Same(exactAdd, model.Snapshot); Assert.Equal(addChanges, changes);

        var first = new MapPolyline("first", Enumerable.Repeat(default(LngLat), 65533).ToArray(), Red, 1);
        var second = new MapPolyline("second", Enumerable.Repeat(default(LngLat), 3).ToArray(), Red, 1);
        model.ReplaceOverlays([first, second]);
        await Eventually(() => changes == 4);
        var exactUpdate = model.Snapshot; var updateChanges = changes;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.UpdateOverlay(
            new MapPolyline("second", Enumerable.Repeat(default(LngLat), 4).ToArray(), Red, 1)));
        Assert.Same(exactUpdate, model.Snapshot); Assert.Equal(updateChanges, changes);

        model.ReplaceOverlays([large, new MapPolyline("tail", [default, default], Red, 1)]);
        await Eventually(() => changes == 5);
        var exactReplace = model.Snapshot; var replaceChanges = changes;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.ReplaceOverlays(
            [large, new MapPolyline("tail", [default, default, default], Red, 1)]));
        Assert.Same(exactReplace, model.Snapshot); Assert.Equal(replaceChanges, changes);
    }

    [Fact]
    public void A2_AggregateRingLimitsAreAtomicForAddUpdateAndReplace()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var triangle = new[] { default(LngLat), new LngLat(1, 0), new LngLat(0, 1) };
        MapPolygon Polygon(string id, int holes) => new(id, triangle,
            Enumerable.Range(0, holes).Select(_ => (IReadOnlyList<LngLat>)triangle).ToArray(), Red);

        var rings4095 = Enumerable.Range(0, 2047).Select(i => (MapOverlay)Polygon($"p{i}", 1))
            .Append(Polygon("last", 0)).ToArray();
        model.ReplaceOverlays(rings4095);
        model.AddOverlay(Polygon("added", 0));
        var exactAdd = model.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.AddOverlay(Polygon("overflow", 0)));
        Assert.Same(exactAdd, model.Snapshot);

        var rings4096 = Enumerable.Range(0, 2048).Select(i => (MapOverlay)Polygon($"r{i}", 1)).ToArray();
        model.ReplaceOverlays(rings4096);
        var exactUpdate = model.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.UpdateOverlay(Polygon("r0", 2)));
        Assert.Same(exactUpdate, model.Snapshot);

        var exactReplace = model.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.ReplaceOverlays(
            rings4096.Append(Polygon("extra", 0)).ToArray()));
        Assert.Same(exactReplace, model.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_AllOperationsPublishOncePreserveOldSnapshotsAndLifecycleIdentity()
    {
        var adapter = new RecordingAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(200, 100, 1));
        var events = new List<MapSnapshotChangedEventArgs>(); model.SnapshotChanged += (_, e) => events.Add(e);
        var a = new MapMarker("a", default, Red); var b = new MapMarker("b", new LngLat(1, 0), Red);
        model.AddOverlay(a); model.AddOverlay(b);
        var old = model.Snapshot;
        var replacement = new MapMarker("a", new LngLat(2, 0), Red);
        model.UpdateOverlay(replacement);
        Assert.Same(a, old.Overlays[0]); Assert.Same(replacement, model.Snapshot.Overlays[0]);
        Assert.Equal(new[] { "a", "b" }, model.Snapshot.Overlays.Select(x => x.Id));
        model.RemoveOverlay("b"); model.ReplaceOverlays([b, replacement]);
        Assert.Equal(new[] { "b", "a" }, model.Snapshot.Overlays.Select(x => x.Id));
        await Eventually(() => events.Count >= 5);
        await Task.Delay(25);
        Assert.Equal(5, events.Count);

        var overlays = model.Snapshot.Overlays;
        model.SetCamera(new MapCamera(new LngLat(3, 0), 1)); Assert.Same(overlays, model.Snapshot.Overlays);
        model.SetViewport(new MapViewport(300, 150, 1)); Assert.Same(overlays, model.Snapshot.Overlays);
        await model.StartAsync(); Assert.Same(overlays, model.Snapshot.Overlays);
        await model.StopAsync(); Assert.Same(overlays, model.Snapshot.Overlays);
        await model.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => model.AddOverlay(null!));
        Assert.Throws<ObjectDisposedException>(() => model.ReplaceOverlays(null!));
    }

    [Fact]
    public void A3_ReplaceSnapshotsCallerListAndOldSnapshotRemainsImmutable()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        var a = new MapMarker("a", default, Red); var b = new MapMarker("b", default, Red);
        var caller = new MapOverlay[] { a };
        model.ReplaceOverlays(caller);
        var old = model.Snapshot;
        caller[0] = b;
        Assert.Same(a, old.Overlays[0]);
        model.ReplaceOverlays([b]);
        Assert.Same(a, old.Overlays[0]);
        Assert.Same(b, model.Snapshot.Overlays[0]);
        Assert.Throws<NotSupportedException>(() => ((IList<MapOverlay>)old.Overlays)[0] = b);
    }

    [Fact]
    public void A3_RevisionOverflowFailsBeforeOverlayPublication()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        var current = model.Snapshot;
        var max = MapSnapshot.Create(ulong.MaxValue, false, current.Camera, current.Viewport, current.Content,
            current.VisibleSourceIds, current.Attribution, current.Overlays);
        typeof(MapModel).GetField("_snapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(model, max);
        Assert.Throws<OverflowException>(() => model.AddOverlay(new MapMarker("x", default, Red)));
        Assert.Same(max, model.Snapshot);
    }

    [Fact]
    public void A4_GeometryBoundariesDetectAnchorSignsSegmentsHolesAndTolerance()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        foreach (var anchor in Enum.GetValues<MapMarkerAnchor>())
        {
            var marker = new MapMarker(anchor.ToString(), default, Red, 18, anchor, strokeColor: Red, strokeWidth: 2);
            model.ReplaceOverlays([marker]);
            var projected = Assert.IsType<ProjectedMarker>(Assert.Single(ProjectedOverlayPlan.Create(model.Snapshot).Items));
            Assert.Same(marker, model.Snapshot.HitTest(projected.Center));
            Assert.Same(marker, model.Snapshot.HitTest(new ScreenPoint(projected.Center.X + projected.Radius, projected.Center.Y)));
            Assert.Null(model.Snapshot.HitTest(new ScreenPoint(projected.Center.X + projected.Radius + .01, projected.Center.Y)));
            Assert.Same(marker, model.Snapshot.HitTest(new ScreenPoint(projected.Center.X + projected.Radius + .5, projected.Center.Y), .5));
            if (anchor != MapMarkerAnchor.Center)
            {
                var opposite = new ScreenPoint(200 - projected.Center.X, 100 - projected.Center.Y);
                Assert.Null(model.Snapshot.HitTest(opposite));
            }
        }

        foreach (var pair in new[]
        {
            (new LngLat(-1,0), new LngLat(1,0)), (new LngLat(0,-1), new LngLat(0,1)),
            (new LngLat(-1,-1), new LngLat(1,1)), (default(LngLat), default(LngLat)),
        })
        {
            var line = new MapPolyline("line", [pair.Item1, pair.Item2], Red, 2);
            model.ReplaceOverlays([line]);
            var projected = Assert.IsType<ProjectedLine>(Assert.Single(ProjectedOverlayPlan.Create(model.Snapshot).Items));
            Assert.Same(line, model.Snapshot.HitTest(projected.Points[0]));
            var middle = new ScreenPoint((projected.Points[0].X + projected.Points[1].X) / 2, (projected.Points[0].Y + projected.Points[1].Y) / 2);
            Assert.Same(line, model.Snapshot.HitTest(middle));
            var dx = projected.Points[1].X - projected.Points[0].X;
            var dy = projected.Points[1].Y - projected.Points[0].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length > 0)
            {
                var nx = -dy / length; var ny = dx / length;
                Assert.Same(line, model.Snapshot.HitTest(new ScreenPoint(middle.X + nx * .99, middle.Y + ny * .99)));
                Assert.Null(model.Snapshot.HitTest(new ScreenPoint(middle.X + nx * 1.01, middle.Y + ny * 1.01)));
            }
            else
            {
                Assert.Null(model.Snapshot.HitTest(new ScreenPoint(middle.X + 1.01, middle.Y)));
            }
        }

        var polygon = new MapPolygon("polygon", [new(-4,-4),new(4,-4),new(4,4),new(-4,4)],
            [[new(-1,-1),new(1,-1),new(1,1),new(-1,1)]], Red);
        model.ReplaceOverlays([polygon]);
        var shape = Assert.IsType<ProjectedPolygon>(Assert.Single(ProjectedOverlayPlan.Create(model.Snapshot).Items));
        var exteriorBoundary = new ScreenPoint(shape.Exterior[0].X, (shape.Exterior[0].Y + shape.Exterior[1].Y) / 2);
        var holeBoundary = new ScreenPoint(shape.Holes[0][0].X, (shape.Holes[0][0].Y + shape.Holes[0][1].Y) / 2);
        Assert.Same(polygon, model.Snapshot.HitTest(exteriorBoundary));
        Assert.Same(polygon, model.Snapshot.HitTest(holeBoundary));
        Assert.Null(model.Snapshot.HitTest(new ScreenPoint(100, 50)));
        Assert.Same(polygon, model.Snapshot.HitTest(new ScreenPoint(holeBoundary.X + .25, holeBoundary.Y), .25));

        var outlined = new MapPolygon("outlined", polygon.Exterior, polygon.Holes, Red,
            outlineColor: Red, outlineWidth: 2);
        model.ReplaceOverlays([outlined]);
        var outlinedShape = Assert.IsType<ProjectedPolygon>(Assert.Single(ProjectedOverlayPlan.Create(model.Snapshot).Items));
        Assert.Same(outlined, model.Snapshot.HitTest(new ScreenPoint(outlinedShape.Exterior[0].X - .99, 50)));
    }

    [Fact]
    public void A5_ProjectionMatrixAndCorruptedCameraDefenseAreDeterministic()
    {
        foreach (var zoom in new[] { 0d, 30d })
        foreach (var viewport in new[] { new MapViewport(200, 100, 1), new MapViewport(400, 300, 2) })
        {
            using var holder = new SyncModel(new MapModel(new Adapter(), new MapCamera(default, zoom), viewport));
            var position = zoom == 0 ? new LngLat(1, 1) : new LngLat(1e-8, 1e-8);
            var normal = new MapMarker("normal", position, Red);
            var extreme = new MapMarker("extreme", new LngLat(1e100, 0), Red);
            holder.Value.ReplaceOverlays([extreme, normal]);
            var plan = ProjectedOverlayPlan.Create(holder.Value.Snapshot);
            Assert.Single(plan.Items);
            Assert.Same(normal, plan.Items[0].Source);
            var projected = Assert.IsType<ProjectedMarker>(plan.Items[0]);
            Assert.Same(normal, holder.Value.Snapshot.HitTest(projected.Center));
        }

        using var validHolder = new SyncModel(Model());
        var valid = validHolder.Value.Snapshot;
        var corrupt = (MapCamera)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapCamera));
        typeof(MapCamera).GetField("<Center>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValueDirect(__makeref(corrupt), new LngLat(double.MaxValue, 0));
        var snapshot = MapSnapshot.Create(0, false, corrupt, valid.Viewport, null, valid.VisibleSourceIds, valid.Attribution,
            [new MapMarker("normal", default, Red)]);
        Assert.Empty(ProjectedOverlayPlan.Create(snapshot).Items);
        Assert.Null(snapshot.HitTest(new ScreenPoint(100, 50)));
        foreach (var tolerance in new[] { double.NaN, double.NegativeInfinity, -1, 512.01 })
            Assert.Throws<ArgumentOutOfRangeException>(() => valid.HitTest(default, tolerance));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.HitTest(new ScreenPoint(0, double.PositiveInfinity)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_OverlayCallbacksAreOutsideGateAndRunningApplyCoalescesLatestSnapshot()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new RecordingAdapter { BlockApply = release };
        await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(200, 100, 1));
        var stopped = new MapMarker("stopped", default, Red);
        model.AddOverlay(stopped);
        Assert.Empty(adapter.Applied);
        await model.StartAsync();
        await Eventually(() => adapter.Applied.Count == 1);

        var callbackCompleted = new ManualResetEventSlim(); var callbackOnce = 0; var gateTimeouts = 0;
        Exception? callbackError = null;
        model.SnapshotChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref callbackOnce, 1) != 0) return;
            var thread = new Thread(() =>
            {
                try { model.SetViewport(new MapViewport(201, 100, 1)); }
                catch (Exception ex) { callbackError = ex; }
                finally { callbackCompleted.Set(); }
            });
            thread.Start();
            if (!callbackCompleted.Wait(TimeSpan.FromSeconds(2))) Interlocked.Increment(ref gateTimeouts);
        };
        model.UpdateOverlay(new MapMarker("stopped", new LngLat(1, 0), Red));
        await Eventually(() => callbackCompleted.IsSet);
        Assert.Equal(0, Volatile.Read(ref gateTimeouts));
        Assert.Null(callbackError);
        model.ReplaceOverlays([new MapMarker("latest", default, Red)]);
        release.TrySetResult();
        await Eventually(() => adapter.Applied.Any(snapshot => snapshot.Overlays.Count == 1 && snapshot.Overlays[0].Id == "latest"));
        Assert.Equal("latest", adapter.Applied.Last().Overlays[0].Id);
    }

    [Fact]
    public void A4_ThreeKindOrderingOldSnapshotAndRingClosureVariantsAreStable()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        var polygon = new MapPolygon("polygon", [new(-4,-4),new(4,-4),new(4,4),new(-4,4)], [], Red, zIndex: 0);
        var line = new MapPolyline("line", [new(-2,0),new(2,0)], Red, 4, zIndex: 1);
        var marker = new MapMarker("marker", default, Red, zIndex: 2);
        model.ReplaceOverlays([marker, polygon, line]);
        var old = model.Snapshot;
        Assert.Same(marker, old.HitTest(new ScreenPoint(100, 50)));
        model.ReplaceOverlays([polygon]);
        Assert.Same(marker, old.HitTest(new ScreenPoint(100, 50)));
        Assert.Same(polygon, model.Snapshot.HitTest(new ScreenPoint(100, 50)));

        var repeated = new MapPolygon("repeated", [new(-2,-2),new(2,-2),new(2,2),new(-2,2),new(-2,-2)], [], Red);
        model.ReplaceOverlays([repeated]);
        Assert.Same(repeated, model.Snapshot.HitTest(new ScreenPoint(100, 50)));
        var degenerate = new MapPolygon("degenerate", [default, default, default], [], Red);
        model.ReplaceOverlays([degenerate]);
        Assert.Same(degenerate, model.Snapshot.HitTest(new ScreenPoint(100, 50)));
    }

    [Fact]
    public void A5_RejectedSetCameraPreservesSnapshotAndRevision()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        var before = model.Snapshot;
        var invalid = (MapCamera)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapCamera));
        typeof(MapCamera).GetField("<Center>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValueDirect(__makeref(invalid), new LngLat(double.MaxValue, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.SetCamera(invalid));
        Assert.Same(before, model.Snapshot);
    }

    [Fact]
    public void P9_6a_A1_SameSnapshotSharesOnePlanAndTerminalDiagnostic()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var marker = new MapMarker("marker", default, Red, zIndex: 2);
        var line = new MapPolyline("line", [new(-1, 0), new(1, 0)], Red, 2, zIndex: 0);
        var polygon = new MapPolygon("polygon", [new(-2, -2), new(2, -2), new(2, 2)], [], Red, zIndex: 1);
        model.ReplaceOverlays([marker, line, polygon]);
        var snapshot = model.Snapshot;
        var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
        var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
        try
        {
            var first = ProjectedOverlayPlan.Create(snapshot);
            var hit = snapshot.HitTest(new ScreenPoint(100, 50));
            var second = ProjectedOverlayPlan.Create(snapshot);

            Assert.Same(first, second);
            Assert.Same(marker, hit);
            Assert.Equal(3, first.Items.Count);
        }
        finally
        {
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
        }

        var diagnostic = Assert.Single(terminal);
        Assert.True(diagnostic.Succeeded);
        Assert.Equal(3, diagnostic.ProjectedItemCount);
        Assert.Equal(1, diagnostic.MarkerProjectionCount);
        Assert.Equal(1, diagnostic.LineProjectionCount);
        Assert.Equal(1, diagnostic.PolygonProjectionCount);
        Assert.Equal(0, diagnostic.ReusedItemCount);
    }

    [Fact]
    public void P9_6a_A2_OnlyReplacedOverlayIsProjectedAndUnchangedItemsReuseByReference()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var marker = new MapMarker("marker", default, Red, zIndex: 2);
        var line = new MapPolyline("line", [new(-1, 0), new(1, 0)], Red, 2, zIndex: 0);
        var polygon = new MapPolygon("polygon", [new(-2, -2), new(2, -2), new(2, 2)], [], Red, zIndex: 0);
        model.ReplaceOverlays([marker, line, polygon]);
        var oldSnapshot = model.Snapshot;
        var oldPlan = ProjectedOverlayPlan.Create(oldSnapshot);
        var replacement = new MapMarker("marker", new LngLat(1, 0), Red, zIndex: 2);
        model.UpdateOverlay(replacement);
        var currentSnapshot = model.Snapshot;
        var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
        var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
        try
        {
            var currentPlan = ProjectedOverlayPlan.Create(currentSnapshot);
            Assert.NotSame(oldPlan, currentPlan);
            var currentMarker = Assert.Single(currentPlan.Items, item => ReferenceEquals(item.Source, replacement));
            Assert.Same(oldPlan.Items.Single(item => ReferenceEquals(item.Source, line)), currentPlan.Items.Single(item => ReferenceEquals(item.Source, line)));
            Assert.Same(oldPlan.Items.Single(item => ReferenceEquals(item.Source, polygon)), currentPlan.Items.Single(item => ReferenceEquals(item.Source, polygon)));
            Assert.Equal(2, currentPlan.Diagnostics.ReusedItemCount);
            Assert.Same(replacement, currentSnapshot.HitTest(Assert.IsType<ProjectedMarker>(currentMarker).Center));
            Assert.Same(marker, oldSnapshot.HitTest(Assert.IsType<ProjectedMarker>(oldPlan.Items.Single(item => ReferenceEquals(item.Source, marker))).Center));
        }
        finally
        {
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
        }

        var diagnostic = Assert.Single(terminal);
        Assert.Equal(1, diagnostic.MarkerProjectionCount);
        Assert.Equal(2, diagnostic.ReusedItemCount);
        Assert.Equal(0, diagnostic.LineProjectionCount + diagnostic.PolygonProjectionCount);
        Assert.Null(typeof(MapSnapshot).GetField(
            "_reuseCandidate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(currentSnapshot));
    }

    [Fact]
    public void OverlayProjectionReusesUnchangedGeometryAfterFirstAndMiddleRemoval()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        model.ReplaceOverlays(new[] { "first", "a", "middle", "b" }.Select(id => (MapOverlay)new MapMarker(id, default, Red)).ToArray());
        var first = ProjectedOverlayPlan.Create(model.Snapshot);
        model.RemoveOverlay("first");
        var afterFirst = ProjectedOverlayPlan.Create(model.Snapshot);
        Assert.Equal(new[] { "a", "middle", "b" }, afterFirst.Items.Select(i => i.Source.Id));
        Assert.Equal(0, afterFirst.Diagnostics.MarkerProjectionCount);
        Assert.Equal(3, afterFirst.Diagnostics.ReusedItemCount);
        model.RemoveOverlay("middle");
        var final = ProjectedOverlayPlan.Create(model.Snapshot);
        Assert.Equal(new[] { "a", "b" }, final.Items.Select(i => i.Source.Id));
        Assert.Equal(0, final.Diagnostics.MarkerProjectionCount);
        Assert.Equal(2, final.Diagnostics.ReusedItemCount);
        Assert.Same(first.Items[^1], final.Items[^1]);
    }

    [Fact]
    public void P9_6a_A3_CameraAndViewportChangesInvalidateEveryProjectedItem()
    {
        var mutations = new Action<MapModel>[]
        {
            model => model.SetCamera(new MapCamera(new LngLat(.25, .5), 8.5)),
            model => model.SetCamera(new MapCamera(default, .5)),
            model => model.SetViewport(new MapViewport(201, 100, 1)),
            model => model.SetViewport(new MapViewport(200, 101, 1)),
            model => model.SetViewport(new MapViewport(200, 100, 2)),
        };

        foreach (var mutate in mutations)
        {
            using var holder = new SyncModel(Model());
            var model = holder.Value;
            model.ReplaceOverlays([
                new MapMarker("marker", default, Red),
                new MapPolyline("line", [new(-1, 0), new(1, 0)], Red, 2),
                new MapPolygon("polygon", [new(-2, -2), new(2, -2), new(2, 2)], [], Red),
            ]);
            var oldPlan = ProjectedOverlayPlan.Create(model.Snapshot);
            mutate(model);
            var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
            var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
            try
            {
                var currentPlan = ProjectedOverlayPlan.Create(model.Snapshot);
                Assert.Equal(0, currentPlan.Diagnostics.ReusedItemCount);
                Assert.Equal(oldPlan.Items.Count, currentPlan.Items.Count);
                Assert.All(Enumerable.Range(0, oldPlan.Items.Count), index =>
                    Assert.NotSame(oldPlan.Items[index], currentPlan.Items[index]));
            }
            finally
            {
                ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
            }

            Assert.Single(terminal);
        }
    }

    [Fact]
    public void P9_6a_A4_IndexShiftReusesGeometryAndCurrentOrderControlsPainterAndHitOrder()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var first = new MapMarker("first", default, Red, 12, zIndex: 0);
        var second = new MapMarker("second", default, new MapOverlayColor(0, 0, 255, 255), 12, zIndex: 0);
        model.ReplaceOverlays([first, second]);
        var oldPlan = ProjectedOverlayPlan.Create(model.Snapshot);
        model.ReplaceOverlays([new MapMarker("new", default, Red), first, second]);
        var current = model.Snapshot;
        var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
        var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
        try
        {
            var plan = ProjectedOverlayPlan.Create(current);
            Assert.Equal(["new", "first", "second"], plan.Items.Select(item => item.Source.Id));
            Assert.Equal(2, plan.Diagnostics.ReusedItemCount);
            Assert.Equal(1, plan.Diagnostics.MarkerProjectionCount);
            Assert.Same(second, current.HitTest(new ScreenPoint(100, 50)));
        }
        finally
        {
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
        }

        Assert.Single(terminal);
        Assert.Equal(["first", "second"], oldPlan.Items.Select(item => item.Source.Id));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_6a_A5_UnmaterializedHistoryDoesNotChainAndConcurrentBuildIsSingleFlight()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var first = new MapMarker("first", default, Red);
        model.ReplaceOverlays([first]);
        var unmaterialized = model.Snapshot;
        model.UpdateOverlay(new MapMarker("first", new LngLat(1, 0), Red));
        var middle = model.Snapshot;
        model.UpdateOverlay(new MapMarker("first", new LngLat(2, 0), Red));
        var newest = model.Snapshot;
        Assert.Null(typeof(MapSnapshot).GetField(
            "_reuseCandidate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(middle));
        Assert.Null(unmaterialized.TryGetMaterializedOverlayPlan());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousBuild = ProjectedOverlayPlan.BuildStartedForTesting;
        var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
        var previousObserver = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.BuildStartedForTesting = () =>
        {
            if (entered.TrySetResult()) release.Task.GetAwaiter().GetResult();
        };
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
        try
        {
            var tasks = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() => ProjectedOverlayPlan.Create(newest)))
                .ToArray();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            release.SetResult();
            var plans = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(plans, plan => Assert.Same(plans[0], plan));
            Assert.Single(terminal);
            Assert.Null(typeof(MapSnapshot).GetField(
                "_reuseCandidate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(newest));
        }
        finally
        {
            release.TrySetResult();
            ProjectedOverlayPlan.BuildStartedForTesting = previousBuild;
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previousObserver;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_6a_A5_FailedBuildIsStickyAndSharesOriginalExceptionWithoutRetry()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        model.ReplaceOverlays([new MapMarker("marker", default, Red)]);
        var previousSnapshot = model.Snapshot;
        var previousPlan = ProjectedOverlayPlan.Create(previousSnapshot);
        var failure = new InvalidOperationException("sticky overlay projection");
        model.UpdateOverlay(new MapMarker("marker", new LngLat(1, 0), Red));
        var snapshot = model.Snapshot;
        Assert.Same(previousPlan, typeof(MapSnapshot).GetField(
            "_reuseCandidate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(snapshot));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callersStarted = new CountdownEvent(4);
        var attempts = 0;
        var observerCalls = 0;
        var observerDiagnosticFailure = default(Exception);
        var observerReentryError = default(Exception);
        var observerReentryCompleted = false;
        var previousBuild = ProjectedOverlayPlan.BuildStartedForTesting;
        var previousObserver = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.BuildStartedForTesting = () =>
        {
            Interlocked.Increment(ref attempts);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            throw failure;
        };
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = diagnostic =>
        {
            Interlocked.Increment(ref observerCalls);
            observerDiagnosticFailure = diagnostic.Failure;
            var reentry = Task.Run(() => Record.Exception(() => ProjectedOverlayPlan.Create(snapshot)));
            observerReentryCompleted = reentry.Wait(TimeSpan.FromSeconds(2));
            if (observerReentryCompleted) observerReentryError = reentry.Result;
            throw new InvalidOperationException("failure observer fault");
        };
        try
        {
            var tasks = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() =>
                {
                    callersStarted.Signal();
                    return Record.Exception(() => ProjectedOverlayPlan.Create(snapshot));
                }))
                .ToArray();
            Assert.True(callersStarted.Wait(TimeSpan.FromSeconds(5)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(tasks, task => Assert.False(task.IsCompleted));
            release.SetResult();
            var errors = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(errors, error => Assert.Same(failure, error));
            var second = Record.Exception(() => ProjectedOverlayPlan.Create(snapshot));
            Assert.Same(failure, second);
            Assert.Equal(1, attempts);
            Assert.Null(typeof(MapSnapshot).GetField(
                "_reuseCandidate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(snapshot));
            Assert.Equal(1, observerCalls);
            Assert.Same(failure, observerDiagnosticFailure);
            Assert.True(observerReentryCompleted);
            Assert.Same(failure, observerReentryError);
        }
        finally
        {
            release.TrySetResult();
            ProjectedOverlayPlan.BuildStartedForTesting = previousBuild;
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previousObserver;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void P9_6a_A6_ObserverReentryAndThrowCannotChangeReadyResult()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        model.ReplaceOverlays([new MapMarker("marker", default, Red)]);
        var snapshot = model.Snapshot;
        var calls = 0;
        ProjectedOverlayPlan? reentered = null;
        var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = _ =>
        {
            calls++;
            var waiter = Task.Run(() => ProjectedOverlayPlan.Create(snapshot));
            Assert.True(waiter.Wait(TimeSpan.FromSeconds(2)));
            reentered = waiter.Result;
            Assert.Same(snapshot.Overlays[0], snapshot.HitTest(new ScreenPoint(100, 50)));
            throw new InvalidOperationException("observer fault");
        };
        try
        {
            var plan = ProjectedOverlayPlan.Create(snapshot);
            Assert.Same(plan, reentered);
            Assert.Equal(1, calls);
            Assert.Same(plan, ProjectedOverlayPlan.Create(snapshot));
        }
        finally
        {
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
        }
    }

    [Fact]
    public void P9_6a_A6_ExtremeOverlayIsOmittedAndReportedWithoutSuppressingNormalItem()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        model.ReplaceOverlays([
            new MapMarker("extreme", new LngLat(1e100, 0), Red),
            new MapMarker("normal", default, Red),
        ]);
        var terminal = new List<ProjectedOverlayPlanDiagnosticsSnapshot>();
        var previous = ProjectedOverlayPlan.DiagnosticsObserverForTesting;
        ProjectedOverlayPlan.DiagnosticsObserverForTesting = terminal.Add;
        try
        {
            var plan = ProjectedOverlayPlan.Create(model.Snapshot);
            Assert.Single(plan.Items);
            Assert.Equal("normal", plan.Items[0].Source.Id);
            Assert.Same(model.Snapshot.Overlays[1], model.Snapshot.HitTest(new ScreenPoint(100, 50)));
        }
        finally
        {
            ProjectedOverlayPlan.DiagnosticsObserverForTesting = previous;
        }

        var diagnostic = Assert.Single(terminal);
        Assert.Equal(1, diagnostic.ProjectedItemCount);
        Assert.Equal(1, diagnostic.OmittedItemCount);
        Assert.Equal(2, diagnostic.MarkerProjectionCount);
    }

    [Fact]
    public void P9_6a_A8_PreviousAndCurrentSnapshotsRetainIndependentPlansWithoutStaticPlanCache()
    {
        using var holder = new SyncModel(Model());
        var model = holder.Value;
        var oldMarker = new MapMarker("old", default, Red);
        model.ReplaceOverlays([oldMarker]);
        var previousSnapshot = model.Snapshot;
        var previousPlan = ProjectedOverlayPlan.Create(previousSnapshot);
        model.UpdateOverlay(new MapMarker("old", new LngLat(1, 0), Red));
        var currentSnapshot = model.Snapshot;
        var currentPlan = ProjectedOverlayPlan.Create(currentSnapshot);

        Assert.NotSame(previousPlan, currentPlan);
        Assert.Same(oldMarker, previousSnapshot.HitTest(new ScreenPoint(100, 50)));
        Assert.Same(currentSnapshot.Overlays[0], currentSnapshot.HitTest(new ScreenPoint(100, 50)));
        var staticFields = typeof(ProjectedOverlayPlan).GetFields(
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.DoesNotContain(staticFields, field =>
            typeof(ProjectedOverlayPlan).IsAssignableFrom(field.FieldType)
            || typeof(IReadOnlyDictionary<int, ProjectedOverlay>).IsAssignableFrom(field.FieldType));
    }

    [Fact]
    public void P2_ProjectedPlanViewsAreDeeplyImmutableAndKindMismatchFailsFast()
    {
        using var holder = new SyncModel(Model()); var model = holder.Value;
        var line = new MapPolyline("line", [new(-1, 0), new(1, 0)], Red, 2);
        var polygon = new MapPolygon("polygon", [new(-3,-3),new(3,-3),new(3,3),new(-3,3)],
            [[new(-1,-1),new(1,-1),new(1,1),new(-1,1)]], Red);
        model.ReplaceOverlays([line, polygon]);
        var plan = ProjectedOverlayPlan.Create(model.Snapshot);
        var projectedLine = Assert.IsType<ProjectedLine>(plan.Items[0]);
        var projectedPolygon = Assert.IsType<ProjectedPolygon>(plan.Items[1]);
        var originalLine = projectedLine.Points[0]; var originalExterior = projectedPolygon.Exterior[0];
        var originalHole = projectedPolygon.Holes[0][0];
        Assert.Throws<NotSupportedException>(() => ((IList<ScreenPoint>)projectedLine.Points)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<ScreenPoint>)projectedPolygon.Exterior)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<IReadOnlyList<ScreenPoint>>)projectedPolygon.Holes)[0] = []);
        Assert.Throws<NotSupportedException>(() => ((IList<ScreenPoint>)projectedPolygon.Holes[0])[0] = default);
        Assert.Equal(originalLine, projectedLine.Points[0]);
        Assert.Equal(originalExterior, projectedPolygon.Exterior[0]);
        Assert.Equal(originalHole, projectedPolygon.Holes[0][0]);

        var corrupted = new MapMarker("corrupt", default, Red);
        typeof(MapOverlay).GetField("<Kind>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(corrupted, MapOverlayKind.Polygon);
        model.ReplaceOverlays([corrupted]);
        Assert.Throws<InvalidOperationException>(() => ProjectedOverlayPlan.Create(model.Snapshot));

        var badAnchor = new MapMarker("bad-anchor", default, Red);
        typeof(MapMarker).GetField("<Anchor>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(badAnchor, (MapMarkerAnchor)99);
        model.ReplaceOverlays([badAnchor]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectedOverlayPlan.Create(model.Snapshot));
    }

    [Fact]
    public void P2_ExactIdLatitudeAndNumericBoundaryMatrixIsAcceptedOrRejectedPrecisely()
    {
        _ = new MapMarker(new string('x', 256), new LngLat(0, WebMercator.MaxLatitudeDegrees), Red,
            diameter: 4096, strokeColor: Red, strokeWidth: 512);
        _ = new MapMarker("south", new LngLat(0, -WebMercator.MaxLatitudeDegrees), Red);
        Assert.Throws<ArgumentException>(() => new MapMarker(new string('x', 257), default, Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("north", new LngLat(0, Math.BitIncrement(WebMercator.MaxLatitudeDegrees)), Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("south", new LngLat(0, Math.BitDecrement(-WebMercator.MaxLatitudeDegrees)), Red));

        foreach (var value in new[] { double.NegativeInfinity, -1, 0, double.NaN, double.PositiveInfinity, Math.BitIncrement(4096d) })
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("m", default, Red, value));
        foreach (var value in new[] { double.NegativeInfinity, -1, 0, double.NaN, double.PositiveInfinity, Math.BitIncrement(512d) })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapMarker("m", default, Red, strokeColor: Red, strokeWidth: value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolyline("l", [default, default], Red, value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolygon("p", [default, default, default], [], Red, outlineColor: Red, outlineWidth: value));
        }
        foreach (var value in new[] { double.NegativeInfinity, Math.BitDecrement(0d), double.NaN, Math.BitIncrement(1d), double.PositiveInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolyline("l", [default, default], Red, 1, value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolygon("p", [default, default, default], [], Red, value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolygon("p", [default, default, default], [], Red,
                outlineColor: Red, outlineWidth: 1, outlineOpacity: value));
        }
        _ = new MapPolyline("zero", [default, default], Red, 512, 0);
        _ = new MapPolygon("zero", [default, default, default], [], Red, 0, Red, 512, 0);
    }

    [Fact]
    public void P2_PolygonTotalPointBoundaryAndNestedEvenOddAreExact()
    {
        var exterior = new[] { default(LngLat), new LngLat(1, 0), new LngLat(0, 1) };
        _ = new MapPolygon("exact", exterior, [new LngLat[65533]], Red);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MapPolygon("overflow", exterior, [new LngLat[65534]], Red));

        using var holder = new SyncModel(Model()); var model = holder.Value;
        var nested = new MapPolygon("nested", [new(-5,-5),new(5,-5),new(5,5),new(-5,5)],
            [[new(-3,-3),new(3,-3),new(3,3),new(-3,3)], [new(-1,-1),new(1,-1),new(1,1),new(-1,1)]], Red);
        model.ReplaceOverlays([nested]);
        Assert.Same(nested, model.Snapshot.HitTest(new ScreenPoint(100, 50)));
        var plan = Assert.IsType<ProjectedPolygon>(Assert.Single(ProjectedOverlayPlan.Create(model.Snapshot).Items));
        var oddHolePoint = new ScreenPoint((plan.Holes[0][0].X + plan.Holes[1][0].X) / 2, 50);
        Assert.Null(model.Snapshot.HitTest(oddHolePoint));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P2_SetContentPreservesOverlayListAndRunningAggregateRejectionDoesNotApply()
    {
        var adapter = new RecordingAdapter();
        await using var model = new MapModel(adapter, new MapCamera(default, 0), new MapViewport(200, 100, 1));
        var large = new MapPolyline("large", Enumerable.Repeat(default(LngLat), 65536).ToArray(), Red, 1);
        model.ReplaceOverlays([large]);
        var overlays = model.Snapshot.Overlays;
        model.SetContent(Content());
        Assert.Same(overlays, model.Snapshot.Overlays);
        await model.StartAsync();
        await Eventually(() => adapter.Applied.Count >= 1);
        var calls = adapter.Applied.Count; var before = model.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => model.AddOverlay(new MapMarker("overflow", default, Red)));
        await Task.Delay(50);
        Assert.Equal(calls, adapter.Applied.Count);
        Assert.Same(before, model.Snapshot);
    }

    private static MapModel Model() => new(new Adapter(), new MapCamera(default, 0), new MapViewport(200, 100, 1));

    private static MapContent Content()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"r\"}]}"u8,
            new StyleBaseLocation("base"));
        var inputs = new[] { new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("n/a")) };
        var source = new TestSource();
        return new MapContent(
            [MapSourceBinding.CreateCaller(source, context.Style, "s", "source", AttributionResourceOriginKind.Caller, inputs)],
            MapStyleBinding.Create(context.Style, inputs), new StyleRuntimeBinding(context, new TestResolver()),
            Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private sealed class SyncModel(MapModel value) : IDisposable
    {
        internal MapModel Value { get; } = value;
        public void Dispose() => Value.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class Adapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(0, 30, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class TestResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class RecordingAdapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        internal System.Collections.Concurrent.ConcurrentQueue<MapSnapshot> Applied { get; } = new();
        internal TaskCompletionSource? BlockApply { get; init; }
        public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
        { Applied.Enqueue(snapshot); if (BlockApply is not null) await BlockApply.Task.WaitAsync(cancellationToken); }
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { timeout.Token.ThrowIfCancellationRequested(); await Task.Delay(10, timeout.Token); }
    }
}
