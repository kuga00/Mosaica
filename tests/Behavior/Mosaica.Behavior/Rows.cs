using System.Diagnostics;

namespace Mosaica.Behavior;

/// <param name="Number">The number of the behavior.</param>
/// <param name="Name">What the map does.</param>
/// <param name="Run">The test. It starts with the finished map of <see cref="Session.Start"/> on the screen.</param>
/// <param name="OpensItself">The test opens the map, because the start is part of what it checks.</param>
internal sealed record Row(string Number, string Name, Action<Session> Run, bool OpensItself = false);

/// <param name="Steps">How the message of the failure can begin. A failure with another message is a new one.</param>
/// <param name="Reason">What goes wrong.</param>
/// <param name="Varies">The result differs from run to run, so neither result fails the run.</param>
internal sealed record KnownFailure(string[] Steps, string Reason, bool Varies = false);

/// <summary>
/// The behaviors, one test each. The numbers group them: A moves the map, B zooms, C markers,
/// D clicks, E changes of the window or style, F loading and credits.
/// </summary>
internal static class Rows
{
    private const int NotchesPerLevel = 4, FlickStep = 18;

    internal static readonly Row[] All =
    [
        new("A1", "drag_follows_pointer", DragFollowsPointer),
        new("A2", "new_area_fills_tile_by_tile", NewAreaFillsTileByTile),
        new("A2b", "new_area_fills_while_button_is_held", NewAreaFillsWhileButtonIsHeld),
        new("A3", "undrawn_area_shows_background", UndrawnAreaShowsBackground),
        new("A4", "flick_slides_and_stops", FlickSlidesAndStops),
        new("A5", "flick_slides_while_loading", FlickSlidesWhileLoading),
        new("A6", "press_stops_slide", PressStopsSlide),
        new("B1", "wheel_zooms_picture_at_pointer", WheelZoomsPictureAtPointer),
        new("B2", "double_click_zooms_one_level", DoubleClickZoomsOneLevel),
        new("B4", "wheel_while_dragging", WheelWhileDragging),
        new("B5", "app_change_shows_at_once", AppChangeShowsAtOnce),
        new("B6", "app_zoom_during_slide_keeps_view", AppZoomDuringSlideKeepsView),
        new("B7", "press_during_zoom_keeps_picture", PressDuringZoomKeepsPicture),
        new("B8", "wheel_during_slide_keeps_picture", WheelDuringSlideKeepsPicture),
        new("C1", "marker_changes_at_once", MarkerChangesAtOnce),
        new("C3", "marker_changes_during_drag", MarkerChangesDuringDrag),
        new("C4", "marker_changes_during_slide", MarkerChangesDuringSlide),
        new("C5", "marker_changes_during_start_and_zoom", MarkerChangesDuringStartAndZoom, OpensItself: true),
        new("C6", "overlay_sizes_stay_during_zoom", OverlaySizesStayDuringZoom),
        new("D1", "click_reported_once", ClickReportedOnce),
        new("D2", "click_marker_during_zoom", ClickMarkerDuringZoom),
        new("D3", "click_then_zoom_reports_click", ClickThenZoomReportsClick),
        new("D4", "double_click_reports_one_click", DoubleClickReportsOneClick),
        new("D6", "shaky_click_is_a_click", ShakyClickIsAClick),
        new("D7", "click_right_after_movement", ClickRightAfterMovement),
        new("D8", "click_right_after_resize", ClickRightAfterResize),
        new("E1", "larger_window_keeps_map", LargerWindowKeepsMap),
        new("E3", "new_style_keeps_old_map", NewStyleKeepsOldMap),
        new("E4", "tab_return_continues", TabReturnContinues),
        new("F1", "load_states_reported", LoadStatesReported),
        new("F2", "last_style_wins", LastStyleWins),
        new("F3", "credits_visible_and_linked", CreditsVisibleAndLinked),
    ];

    /// <summary>Behaviors that need touch input or a second screen. They are listed but not run.</summary>
    internal static readonly (string Number, string Name)[] NotCovered =
    [
        ("B3", "pinch_zooms"),
        ("C2", "marker_change_during_touch_drag"),
        ("D5", "tap_click_tap_is_not_a_double_tap"),
        ("E2", "move_to_a_screen_with_another_scale"),
    ];

    /// <summary>Rows that are known to fail for a host, and why. Remove the entry when the behavior is fixed.</summary>
    internal static readonly Dictionary<(string Row, string Host), KnownFailure> KnownFailures = new()
    {
        [("A2b", "avalonia")] = new(["Expected new squares one tile after another"], "the area mostly stays empty until the last tile", Varies: true),
        [("A2b", "wpf")] = new(["Expected new squares one tile after another"], "the area stays empty until the last tile"),
        [("A6", "wpf")] = new(["Expected the map to stop at the press", "Expected that it keeps showing the place where the press stopped it", "The press that stopped the map was reported as a click"],
            "during a slide the press reaches the window 0.3 to 0.7 s late; seen on LibreWPF, not checked on Windows", Varies: true),
        [("B4", "avalonia")] = new(["Expected zoom 11 around the pointer"], "the reported zoom changes but the picture does not"),
        [("B4", "wpf")] = new(["Expected zoom 11 around the pointer"], "the wheel is ignored while a button is held"),
        [("B5", "wpf")] = new(["Expected only the old picture, then the picture replaced; saw no readable map"], "a far move shows only the background until the new tiles are there"),
        [("B6", "avalonia")] = new(["Expected the place that was in view"], "the map goes back to the place before the drag"),
        [("B8", "avalonia")] = new(["Expected only"], "the map jumps back at the wheel, and the picture disappears or returns to the old zoom for a moment", Varies: true),
        [("C6", "avalonia")] = new(["Expected the sizes"], "marker, label and line are stretched with the old picture"),
        [("C6", "wpf")] = new(["Expected the sizes"], "marker, label and line are stretched for a moment, which a screen image can miss", Varies: true),
        [("D6", "avalonia")] = new(["Expected that it keeps showing the unmoved map"], "the smallest movement drags the map"),
        [("D6", "wpf")] = new(["Expected that it keeps showing the unmoved map"], "the smallest movement drags the map"),
        [("D7", "avalonia")] = new(["Expected a click report for (380, 435)"], "the click is not reported right after a drag"),
        [("D8", "avalonia")] = new(["Expected a click report for (380, 435)"], "the click is not reported while new tiles are missing"),
        [("D8", "wpf")] = new(["Expected a click report for (330, 380)"], "the click is not reported"),
        [("E3", "wpf")] = new(["Expected only the map of the old style, then the same place with the new style, then the finished map of the new style; saw no readable map"], "the old map disappears before the new tiles are there"),
    };

    // The map stays under the pointer while it is dragged, and where it is after a slow release.
    private static void DragFollowsPointer(Session map)
    {
        var (x, y) = Press(map);
        foreach (var (dx, dy) in ((int, int)[])[(60, 20), (170, 90), (-120, -80)])
        {
            map.Mouse("mousemove", x + dx / 2, y + dy / 2, "sleep", .03, "mousemove", x + dx, y + dy);
            map.WaitForPicture($"the grabbed place under the pointer, moved by ({dx}, {dy})", picture => IsGrabbed(map, picture, dx, dy), seconds: 2);
        }
        map.KeepsShowing("the grabbed place under the resting pointer", picture => IsGrabbed(map, picture, -120, -80), seconds: .3);
        map.Mouse("mouseup", 1);
        map.KeepsShowing("the same place after the release", picture => IsGrabbed(map, picture, -120, -80), seconds: .5);
    }

    // The area that a drag uncovered fills while other tiles are still missing.
    private static void NewAreaFillsTileByTile(Session map)
    {
        var uncovered = UncoverArea(map);
        // The rest before the release keeps the map from sliding.
        map.Mouse("sleep", .25, "mouseup", 1);
        ExpectFillingTileByTile(map, uncovered);
    }

    private static void NewAreaFillsWhileButtonIsHeld(Session map) => ExpectFillingTileByTile(map, UncoverArea(map));

    private static void ExpectFillingTileByTile(Session map, Picture uncovered)
    {
        var drawn = uncovered.Coverage;
        var steps = 0;
        while (map.Tiles.Waiting > 0)
        {
            map.Tiles.ReleaseOne();
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 1; Thread.Sleep(10))
            {
                if (map.Look() is not { } picture || picture.Coverage < drawn + .02) continue;
                drawn = picture.Coverage;
                if (drawn < 1) steps++;
                break;
            }
        }
        map.Tiles.Release();
        map.WaitForPicture("the whole area filled at the end", picture => picture.Coverage == 1);
        if (steps < 2) throw new WrongBehaviorException($"Expected new squares one tile after another; saw {steps} steps before the area was full.");
    }

    private static void UndrawnAreaShowsBackground(Session map)
    {
        UncoverArea(map);
        map.KeepsShowing("the background color wherever no square is drawn", picture => picture.Coverage + picture.Background > .99, seconds: .5);
    }

    // The map goes on in the direction of the flick and comes to rest. The distance is printed to compare the hosts.
    private static void FlickSlidesAndStops(Session map)
    {
        var released = Flick(map);
        var rest = WaitForRest(map);
        var distance = rest.MovedRightSince(released);
        map.Note = FormattableString.Invariant($"slid {distance:F0} px");
        if (distance < 20) throw new WrongBehaviorException($"Expected a slide after the release; the map {map.Note}.");
    }

    private static void FlickSlidesWhileLoading(Session map)
    {
        map.Tiles.Hold();
        var place = new Cell(Session.Start.X + 3, Session.Start.Y);
        map.SetCenter(place);
        Session.Prepare("the moved old picture", () => map.Look() is { } picture && map.Shows(picture, place, Session.StartZoom));
        Session.Prepare("tiles that are still loading", () => map.Tiles.Waiting > 0);
        FlickSlidesAndStops(map);
    }

    private static void PressStopsSlide(Session map)
    {
        Flick(map);
        PrepareSliding(map);
        var before = ReadMap(map);
        map.Mouse("mousedown", 1);
        // The screen may show a last step that was under way.
        Thread.Sleep(100);
        var stopped = CenterOf(map, ReadMap(map));
        var ahead = Ahead(CenterOf(map, before), stopped);
        if (ahead is < -4 or > 100) throw new WrongBehaviorException(FormattableString.Invariant($"Expected the map to stop at the press; it went {ahead:F0} px on."));
        map.KeepsShowing("the place where the press stopped it", picture => map.Shows(picture, stopped, Session.StartZoom), seconds: .5);
        map.Mouse("mouseup", 1);
        Thread.Sleep(700);
        if (map.Clicks.Count != 0) throw new WrongBehaviorException("The press that stopped the map was reported as a click.");
    }

    // The old picture is enlarged around the pointer at once, and the new tiles replace it.
    private static void WheelZoomsPictureAtPointer(Session map)
    {
        var (x, y) = ((int)map.Middle.X - 150, (int)map.Middle.Y + 60);
        var place = ReadMap(map).CellAt(x, y);
        map.Tiles.Hold();
        map.Mouse("mousemove", x, y);
        var zoom = WheelOneLevel(map);
        map.WaitForPicture($"the old picture at zoom {zoom}, fixed under the pointer",
            picture => picture.Shows(place, x, y, zoom) && picture.Levels is [10] && picture.Coverage == 1, seconds: 1);
        map.Tiles.Release();
        map.WaitForPicture("new tiles at the same place",
            picture => picture.Shows(place, x, y, zoom) && picture.Levels is [11] && picture.Coverage == 1);
    }

    private static void DoubleClickZoomsOneLevel(Session map)
    {
        var (x, y) = ((int)map.Middle.X + 120, (int)map.Middle.Y - 70);
        var place = ReadMap(map).CellAt(x, y);
        map.Mouse("mousemove", x, y, "click", "--repeat", 2, "--delay", 90, 1);
        WaitForStep(11);
        // Long enough that the next click does not belong to the first double click.
        Thread.Sleep(700);
        map.Mouse("keydown", "shift", "click", "--repeat", 2, "--delay", 90, 1, "keyup", "shift");
        WaitForStep(10);

        void WaitForStep(double zoom) => map.WaitForPicture($"the clicked place unmoved at zoom {zoom}", picture =>
        {
            if (Math.Abs(picture.Zoom - Math.Round(picture.Zoom)) > .02)
                throw new WrongBehaviorException($"Expected one step between the zoom levels; saw {picture}.");
            return picture.Shows(place, x, y, zoom);
        }, seconds: 2);
    }

    private static void WheelWhileDragging(Session map)
    {
        var (x, y) = Press(map);
        map.Mouse("mousemove", x + 30, y, "sleep", .03, "mousemove", x + 60, y);
        map.WaitForPicture("the dragged map", picture => IsGrabbed(map, picture, 60, 0), seconds: 2);
        map.Mouse("click", "--repeat", NotchesPerLevel, "--delay", 20, 4);
        map.WaitForPicture("zoom 11 around the pointer", picture => IsGrabbed(map, picture, 60, 0, zoom: 11), seconds: 2);
        map.Mouse("mousemove", x + 100, y + 20, "sleep", .03, "mousemove", x + 140, y + 40);
        map.WaitForPicture("the drag going on at zoom 11", picture => IsGrabbed(map, picture, 140, 40, zoom: 11), seconds: 2);
        map.Mouse("mouseup", 1);
    }

    // While the new tiles are held back, the old picture takes the new zoom or place. A place far away keeps the old picture.
    private static void AppChangeShowsAtOnce(Session map)
    {
        var near = new Cell(Session.Start.X + 1, Session.Start.Y + .5);
        var far = new Cell(near.X + 40, near.Y);
        Change(() => map.Send("zoom", 11), Session.Start, 11, "enlarged", Session.Start, 10);
        Change(() => map.SetCenter(near), near, 11, "moved", Session.Start, 11);
        Change(() => map.SetCenter(far), far, 11, "replaced", near, 11, isFar: true);

        void Change(Action action, Cell center, double zoom, string how, Cell oldCenter, double oldZoom, bool isFar = false)
        {
            var before = ReadMap(map);
            map.Tiles.Hold();
            using var watch = new Watch(map);
            action();
            PrepareHeldTiles(map);
            if (!isFar) map.WaitForPicture($"the old picture {how} at once", picture => map.Shows(picture, center, zoom), seconds: 1);
            Thread.Sleep(300);
            map.Tiles.Release();
            map.WaitForMap(center, zoom);
            watch.Expect(
                ("the old picture", picture => map.Shows(picture, oldCenter, oldZoom) && picture.Coverage == 1),
                ($"the picture {how}", picture => map.Shows(picture, center, zoom) && picture.Keeps(before)));
        }
    }

    private static void AppZoomDuringSlideKeepsView(Session map)
    {
        Flick(map);
        PrepareSliding(map);
        map.Tiles.Hold();
        using var watch = new Watch(map);
        var before = ReadMap(map);
        // The screen can be later than the map's own place, so the map may have gone on as far as it reported.
        var reported = PlaceOf(map.State());
        map.Send("zoom", 11);
        var place = PlaceOf(map.State());
        var seen = CenterOf(map, before);
        var (ahead, down) = (Ahead(seen, place), Math.IEEERemainder(place.Y - seen.Y, Pattern.Repeat) * Pattern.Scale(Session.StartZoom));
        if (ahead < -4 || ahead > Math.Max(0, Ahead(seen, reported)) + 100 || Math.Abs(down) > 2)
            throw new WrongBehaviorException(FormattableString.Invariant($"Expected the place that was in view; the map went {ahead:F0} px on and {down:F0} px down."));
        map.WaitForPicture("that place at zoom 11", picture => map.Shows(picture, place, 11, tolerance: 4), seconds: 1);
        Thread.Sleep(500);
        map.Tiles.Release();
        map.WaitForPicture("the finished map of that place at zoom 11", IsFinished);
        watch.Expect(
            ("the sliding picture", picture => IsSliding(map, picture)),
            ("that place at zoom 11", picture => map.Shows(picture, place, 11, tolerance: 4) && picture.Keeps(before)),
            ("the finished map of that place", IsFinished));

        bool IsFinished(Picture picture) => map.Shows(picture, place, 11, tolerance: 4) && picture.Coverage == 1 && picture.Levels is [11];
    }

    private static void PressDuringZoomKeepsPicture(Session map)
    {
        map.Tiles.Hold();
        using var watch = new Watch(map);
        map.Mouse("mousemove", (int)map.Middle.X, (int)map.Middle.Y);
        WheelOneLevel(map);
        PrepareHeldTiles(map);
        Session.Prepare("the picture enlarged to zoom 11", () => map.Look() is { } picture && map.Shows(picture, Session.Start, 11), seconds: 2);
        map.Mouse("mousedown", 1, "sleep", .5, "mouseup", 1);
        map.Tiles.Release();
        map.WaitForMap(Session.Start, 11);
        watch.Expect(
            ("the picture growing", picture => picture.Coverage == 1 && picture.Zoom < 11.02 && map.Shows(picture, Session.Start, picture.Zoom)),
            ("the enlarged picture", picture => picture.Coverage == 1 && map.Shows(picture, Session.Start, 11)));
    }

    private static void WheelDuringSlideKeepsPicture(Session map)
    {
        Flick(map);
        PrepareSliding(map);
        map.Tiles.Hold();
        using var watch = new Watch(map);
        var before = ReadMap(map);
        map.Mouse("click", "--repeat", NotchesPerLevel, "--delay", 20, 4);
        map.WaitForPicture("the old picture at zoom 11", picture => Math.Abs(picture.Zoom - 11) < .02, seconds: 1);
        Thread.Sleep(700);
        map.Tiles.Release();
        var end = map.WaitForPicture("the new tiles at zoom 11", IsFinished);
        // The slide goes on until the map gets the wheel. So the place under the pointer may lie between the one before
        // the wheel and a little beyond the last image before the map grew: 30 px are one screen refresh of this slide.
        var last = watch.Images.Select(image => Pattern.Read(image.Frame, map.Area, image.Pointer))
            .TakeWhile(picture => picture is not null && IsSliding(map, picture)).LastOrDefault() ?? before;
        var (x, y) = map.Pointer;
        var (from, latest, to) = (before.CellAt(x, y), last.CellAt(x, y), end.CellAt(x, y));
        watch.Expect(
            ("the sliding picture", picture => IsSliding(map, picture)),
            ("the picture growing around the pointer", picture => picture.Zoom is > 10.02 and < 11.02 && IsNearPointer(picture) && picture.Keeps(before)),
            ("the enlarged picture", picture => IsEnlarged(picture) && picture.Keeps(before)),
            ("the finished map", picture => IsEnlarged(picture) && IsFinished(picture)));

        bool IsFinished(Picture picture) => Math.Abs(picture.Zoom - 11) < .02 && picture.Coverage == 1 && picture.Levels is [11];
        bool IsEnlarged(Picture picture) => Math.Abs(picture.Zoom - 11) < .02 && IsNearPointer(picture) && picture.Distance(to, x, y) <= 4;
        bool IsNearPointer(Picture picture)
        {
            var cell = picture.CellAt(x, y);
            return Ahead(from, cell) > -4 && Ahead(latest, cell) < 30 && Math.Abs(Math.IEEERemainder(cell.Y - from.Y, Pattern.Repeat)) * picture.Scale <= 2;
        }
    }

    // The marker appears, moves and disappears while the finished map stays on the screen.
    private static void MarkerChangesAtOnce(Session map)
    {
        var (first, second) = (new Cell(3201, 1601), new Cell(3199, 1600));
        PutMarker(map, "add-marker", first);
        ExpectMarkerAt(first);
        PutMarker(map, "move-marker", second);
        ExpectMarkerAt(second);
        map.Send("remove-marker", "pin");
        Session.Expect("no marker after its removal", () => map.Find(Pattern.MarkerInk) is null, seconds: .5);

        void ExpectMarkerAt(Cell place) => Session.Expect($"the marker at {place} on the unchanged map", () =>
            map.Look() is { Coverage: 1 } picture && map.Shows(picture, Session.Start, Session.StartZoom)
            && map.Find(Pattern.MarkerInk) is { } marker && picture.Distance(place, marker.X, marker.Y) <= 2, seconds: .5);
    }

    private static void MarkerChangesDuringDrag(Session map)
    {
        using var changes = new MarkerChanges(map);
        DragFollowsPointer(map);
        changes.ExpectRunning();
    }

    private static void MarkerChangesDuringSlide(Session map)
    {
        using var changes = new MarkerChanges(map);
        FlickSlidesAndStops(map);
        changes.ExpectRunning();
    }

    private static void MarkerChangesDuringStartAndZoom(Session map)
    {
        map.WaitForHost();
        using var changes = new MarkerChanges(map);
        map.Open();
        WheelZoomsPictureAtPointer(map);
        changes.ExpectRunning();
    }

    // Marker, label and line keep their size in every picture of a zoom.
    private static void OverlaySizesStayDuringZoom(Session map)
    {
        var place = new Cell(3201, 1601);
        const double lineX = 3199;
        PutMarker(map, "add-marker", place, "HHH");
        var (start, end) = (Pattern.ToLocation(new(lineX, 1590)), Pattern.ToLocation(new(lineX, 1610)));
        map.Send("add-line", "line", start.Longitude, start.Latitude, end.Longitude, end.Latitude);
        Session.Prepare("marker, label and line on the screen", () => !Sizes(FindAll(map.Capture())).Contains(0));
        Thread.Sleep(300);
        var before = FindAll(map.Capture());
        map.Tiles.Hold();
        using var watch = new Watch(map);
        map.Send("zoom", 11);
        map.WaitForPicture("the enlarged map", picture => map.Shows(picture, Session.Start, 11), seconds: 1);
        PrepareHeldTiles(map);
        Thread.Sleep(300);
        map.Tiles.Release();
        map.WaitForMap(Session.Start, 11);
        foreach (var (frame, time, pointer) in watch.Images)
        {
            map.LastSeen = frame;
            var now = FindAll(frame);
            if (Sizes(now).Zip(Sizes(before)).Any(pair => Math.Abs(pair.First - pair.Second) > 2))
                throw new WrongBehaviorException(FormattableString.Invariant(
                    $"Expected the sizes {string.Join(' ', Sizes(before))} of marker, label and line; saw {string.Join(' ', Sizes(now))} at {time:F0} ms."));
            var picture = Pattern.Read(frame, map.Area, pointer) ?? throw new WrongBehaviorException(FormattableString.Invariant($"Expected a map under the marker; saw none at {time:F0} ms."));
            double[] off =
            [
                picture.Distance(place, now.Marker.X, now.Marker.Y),
                Math.Max(Math.Abs(now.Label.X - now.Marker.X - before.Label.X + before.Marker.X), Math.Abs(now.Label.Y - now.Marker.Y - before.Label.Y + before.Marker.Y)),
                picture.Distance(picture.CellAt(now.Line.X, now.Line.Y) with { X = lineX }, now.Line.X, now.Line.Y),
            ];
            if (off.Any(distance => distance > 2))
                throw new WrongBehaviorException(FormattableString.Invariant(
                    $"Expected marker, label and line at their places on the map; they were {off[0]:F0}, {off[1]:F0} and {off[2]:F0} px away at {time:F0} ms, with {picture}."));
        }

        (Shape Marker, Shape Label, Shape Line) FindAll(Frame frame)
        {
            return (Find(Pattern.MarkerInk), Find(Pattern.TextInk), Find(Pattern.LineInk));
            Shape Find(int ink) => Pattern.Find(frame, map.Area, ink) ?? new(0, 0, 0, 0);
        }

        // Width and height of the marker and of the label, and the width of the line, which is longer than the map.
        static int[] Sizes((Shape Marker, Shape Label, Shape Line) all) => [all.Marker.Width, all.Marker.Height, all.Label.Width, all.Label.Height, all.Line.Width];
    }

    // A click on the map and a click on a marker are each reported once, with the place that is drawn under the pointer.
    private static void ClickReportedOnce(Session map)
    {
        PutMarker(map, "add-marker", new(3201, 1600));
        Session.Prepare("the marker on the screen", () => map.Find(Pattern.MarkerInk) is not null);
        ClickAt(map, map.Middle.X - 90, map.Middle.Y + 70);
        ClickMarker(map);
    }

    private static void ClickMarkerDuringZoom(Session map)
    {
        PutMarker(map, "add-marker", new(3201, 1600));
        Session.Prepare("the marker on the screen", () => map.Find(Pattern.MarkerInk) is not null);
        EnlargeByApp(map);
        ClickMarker(map);
    }

    private static void ClickThenZoomReportsClick(Session map) =>
        ClickAt(map, map.Middle.X - 90, map.Middle.Y + 70, thenAtOnce: () => map.Send("zoom", 11));

    private static void DoubleClickReportsOneClick(Session map)
    {
        map.Mouse("mousemove", (int)map.Middle.X, (int)map.Middle.Y, "click", "--repeat", 2, "--delay", 90, 1);
        Thread.Sleep(1000);
        if (map.Clicks.Count != 1) throw new WrongBehaviorException($"Expected one click report; got {map.Clicks.Count}.");
    }

    private static void ShakyClickIsAClick(Session map)
    {
        var (x, y) = Press(map);
        map.Mouse("mousemove", x + 2, y + 1);
        map.KeepsShowing("the unmoved map", picture => map.Shows(picture, Session.Start, Session.StartZoom, tolerance: .8), seconds: .3);
        map.Mouse("mouseup", 1);
        Session.Expect("a click report", () => map.Clicks.Count == 1, seconds: 1);
    }

    private static void ClickRightAfterMovement(Session map)
    {
        // After a drag.
        Drag(100, 40);
        ClickAt(map, map.Middle.X - 90, map.Middle.Y + 70);
        // After a zoom and a drag.
        WheelOneLevel(map);
        Drag(-80, 30);
        ClickAt(map, map.Middle.X + 110, map.Middle.Y - 60);
        // After a zoom by the application, before the new tiles are there.
        map.Tiles.Hold();
        map.Send("zoom", 12);
        map.WaitForPicture("the old picture at zoom 12", picture => Math.Abs(picture.Zoom - 12) < .02, seconds: 1);
        ClickAt(map, map.Middle.X - 120, map.Middle.Y + 90);

        void Drag(int dx, int dy)
        {
            var (x, y) = Press(map);
            // The rest before the release keeps the map from sliding.
            map.Mouse("mousemove", x + dx / 2, y + dy / 2, "sleep", .03, "mousemove", x + dx, y + dy, "sleep", .25, "mouseup", 1);
        }
    }

    private static void ClickRightAfterResize(Session map)
    {
        map.Tiles.Hold();
        foreach (var (width, height) in ((int, int)[])[(800, 560), (900, 640), (780, 600), (860, 580)])
        {
            map.Resize(width, height);
            map.WaitForPicture("the old map in the middle of the resized window", picture => map.Shows(picture, Session.Start, Session.StartZoom), seconds: 1);
            // Still long before the new tiles, but past the first images after the change.
            Thread.Sleep(100);
            ClickAt(map, map.Middle.X - 90, map.Middle.Y + 70);
        }
    }

    private static void LargerWindowKeepsMap(Session map)
    {
        var (before, middle) = (ReadMap(map), map.Middle);
        map.Tiles.Hold();
        using var watch = new Watch(map);
        map.Resize(1060, 760);
        PrepareHeldTiles(map);
        Thread.Sleep(500);
        map.Tiles.Release();
        map.WaitForMap(Session.Start, Session.StartZoom);
        watch.Expect(
            ("the old map where it was", picture => picture.Shows(Session.Start, middle.X, middle.Y, Session.StartZoom) && picture.Keeps(before)),
            ("the old map in the middle of the larger window", picture => map.Shows(picture, Session.Start, Session.StartZoom) && picture.Keeps(before)));
    }

    private static void NewStyleKeepsOldMap(Session map)
    {
        map.Tiles.Hold();
        using var watch = new Watch(map);
        map.Send("style", map.Tiles.OtherStyleUri);
        PrepareHeldTiles(map);
        Thread.Sleep(500);
        map.Tiles.Release();
        map.WaitForPicture("the finished map of the new style", IsFinished);
        watch.Expect(
            ("the map of the old style", picture => IsWhole(picture) && picture.Styles is [0]),
            ("the same place with the new style", picture => IsWhole(picture) && picture.Styles.Contains(1)),
            ("the finished map of the new style", IsFinished));

        bool IsFinished(Picture picture) => IsWhole(picture) && picture.Styles is [1] && picture.Levels is [(int)Session.StartZoom];
        bool IsWhole(Picture picture) => map.Shows(picture, Session.Start, Session.StartZoom) && picture.Coverage == 1;
    }

    private static void TabReturnContinues(Session map)
    {
        var place = new Cell(Session.Start.X + 1, Session.Start.Y + 1);
        map.SetCenter(place);
        map.Send("zoom", 11);
        map.WaitForMap(place, 11);
        map.Send("tab", 1);
        Session.Prepare("the map to leave the screen", () => map.Look() is null);
        map.Send("tab", 0);
        map.WaitForMap(place, 11);
        var (x, y) = Press(map);
        map.Mouse("mousemove", x + 40, y + 20, "sleep", .03, "mousemove", x + 80, y + 40);
        map.WaitForPicture("the map following a drag again", picture => picture.Shows(place, map.Middle.X + 80, map.Middle.Y + 40, 11, tolerance: 4), seconds: 2);
        map.Mouse("mouseup", 1);
    }

    private static void LoadStatesReported(Session map)
    {
        Session.Expect("the reports Loading and Loaded", () => map.LoadStates is ["Loading", .., "Loaded"]);
        var before = map.LoadStates.Length;
        map.Send("style", map.Tiles.MissingStyleUri);
        Session.Expect("the reports Loading and Failed for a missing style", () => map.LoadStates[before..] is ["Loading", .., "Failed"]);
    }

    // The style asked for first arrives last, and must not replace the newer one.
    private static void LastStyleWins(Session map)
    {
        map.Send("style", map.Tiles.SlowStyleUri);
        map.Send("style", map.Tiles.OtherStyleUri);
        map.WaitForPicture("the map of the style asked for last", IsOtherStyle);
        Thread.Sleep(TileServer.SlowStyleDelay);
        map.KeepsShowing("the map of the style asked for last", IsOtherStyle, seconds: .5);
    }

    private static void CreditsVisibleAndLinked(Session map)
    {
        var corner = new Area(map.Area.Right - 76, map.Area.Bottom + 20, map.Area.Right - 8, map.Area.Bottom + 36);
        Session.Expect("credits in the corner", AreCreditsVisible);
        map.Mouse("mousemove", corner.Left + 30, corner.Top + 9, "sleep", .1, "click", 1);
        Session.Expect("the link of the credits opened", () => map.OpenedLinks is [Pattern.CreditLink], seconds: 3);
        map.Mouse("mousemove", (int)map.Middle.X, (int)map.Middle.Y);
        var state = map.Send("app-credits");
        if (state.Credits is not ["Synthetic map"]) throw new WrongBehaviorException($"Expected the credits for the application; got [{string.Join(',', state.Credits)}].");
        Session.Expect("no credits on the map when the application shows them", () => !AreCreditsVisible());

        bool AreCreditsVisible() => Pattern.Covered(map.Capture(), corner) > .3;
    }

    private static (int X, int Y) Press(Session map)
    {
        var (x, y) = ((int)map.Middle.X, (int)map.Middle.Y);
        map.Mouse("mousemove", x, y, "mousedown", 1);
        return (x, y);
    }

    /// <summary>Whether the starting place, grabbed in the middle, is that far from it. A few pixels are allowed for telling a drag from a click.</summary>
    private static bool IsGrabbed(Session map, Picture picture, int dx, int dy, double zoom = Session.StartZoom) =>
        picture.Shows(Session.Start, map.Middle.X + dx, map.Middle.Y + dy, zoom, tolerance: 4);

    private static bool IsOtherStyle(Picture picture) => picture.Coverage == 1 && picture.Styles is [1];

    private static Cell PlaceOf(HostState state) => Pattern.FromLocation(state.Longitude, state.Latitude);

    private static Picture ReadMap(Session map) => map.Look() ?? throw new NotPreparedException("The test needs a readable map.");

    private static bool IsSliding(Session map, Picture picture) =>
        Math.Abs(picture.Zoom - Session.StartZoom) < .02 && picture.Distance(picture.CellAt(map.Middle.X, map.Middle.Y) with { Y = Session.Start.Y }, map.Middle.X, map.Middle.Y) <= 2;

    /// <summary>Drags a part of the map into view that has no tiles yet, and keeps the button pressed.</summary>
    private static Picture UncoverArea(Session map)
    {
        int left = map.Area.Left + 60, y = (int)map.Middle.Y;
        map.Tiles.Hold();
        map.Mouse("mousemove", left + 700, y, "mousedown", 1);
        for (var x = 650; x >= 0; x -= 50) map.Mouse("mousemove", left + x, y, "sleep", .02);
        Picture? picture = null;
        Session.Prepare("an area without tiles after the drag", () => (picture = map.Look()) is { Coverage: < .9 }
            && picture.Shows(Session.Start, map.Middle.X - 700, map.Middle.Y, Session.StartZoom, tolerance: 4) && map.Tiles.Waiting > 1);
        return picture!;
    }

    /// <summary>Flicks the map to the right and returns how it would look at the release without a slide.</summary>
    private static Picture Flick(Session map)
    {
        var start = ReadMap(map);
        var (x, y) = ((int)map.Middle.X - 150, (int)map.Middle.Y);
        List<object> path = ["mousemove", x, y, "mousedown", 1];
        for (var step = 1; step <= 8; step++) path.AddRange(["sleep", .01, "mousemove", x + step * FlickStep, y]);
        map.Mouse([.. path, "mouseup", 1]);
        return start with { Left = start.Left + 8 * FlickStep };
    }

    /// <summary>Waits until the screen shows a place beyond the one where a flick from the start released the map.</summary>
    private static void PrepareSliding(Session map) => Session.Prepare("a map that is sliding",
        () => map.Look() is { } picture && Ahead(Session.Start, CenterOf(map, picture)) > 8 * FlickStep + 8, seconds: 1);

    private static Cell CenterOf(Session map, Picture picture) => picture.CellAt(map.Middle.X, map.Middle.Y);

    /// <summary>How far a slide after a flick went from one center to another, in pixels. It goes to the right, so the center goes to the left.</summary>
    private static double Ahead(Cell from, Cell to) => Math.IEEERemainder(from.X - to.X, Pattern.Repeat) * Pattern.Scale(Session.StartZoom);

    /// <summary>Waits until the picture stays at the place that the map reports.</summary>
    private static Picture WaitForRest(Session map)
    {
        Picture? rest = null;
        var since = Stopwatch.StartNew();
        Session.Expect("the map to come to rest", () =>
        {
            var state = map.State();
            var picture = map.Look();
            if (picture is not null && map.Shows(picture, PlaceOf(state), state.Zoom)
                && rest is not null && Math.Abs(picture.MovedRightSince(rest)) <= 1) return since.Elapsed.TotalSeconds > .4;
            rest = picture;
            since.Restart();
            return false;
        }, seconds: 8);
        return rest!;
    }

    private static void PrepareHeldTiles(Session map) => Session.Prepare("requests for new tiles", () => map.Tiles.Waiting > 0);

    /// <summary>Turns the wheel until the map reports the next whole zoom.</summary>
    private static double WheelOneLevel(Session map)
    {
        map.Mouse("click", "--repeat", NotchesPerLevel, "--delay", 20, 4);
        Session.Prepare("the wheel to change the zoom by one level", () => Math.Abs(map.State().Zoom - 11) < 1e-9, seconds: 2);
        return 11;
    }

    /// <summary>Lets the application zoom while tiles are held back, so that the enlarged old picture stays.</summary>
    private static void EnlargeByApp(Session map)
    {
        map.Tiles.Hold();
        map.Send("zoom", 11);
        map.WaitForPicture("the old picture enlarged to zoom 11",
            picture => map.Shows(picture, Session.Start, 11) && picture.Levels is [10], seconds: 1);
        PrepareHeldTiles(map);
    }

    private static void PutMarker(Session map, string command, Cell place, params object[] label)
    {
        var (longitude, latitude) = Pattern.ToLocation(place);
        map.Send([command, "pin", longitude, latitude, .. label]);
    }

    private static void ClickMarker(Session map)
    {
        var marker = map.Find(Pattern.MarkerInk) ?? throw new NotPreparedException("The test needs the marker on the screen.");
        ClickAt(map, marker.X, marker.Y, "pin");
    }

    /// <summary>Clicks, and expects one report with the place that is drawn there.</summary>
    private static void ClickAt(Session map, double x, double y, string? overlay = null, Action? thenAtOnce = null)
    {
        var (left, top) = ((int)x, (int)y);
        var before = map.Clicks.Count;
        var seen = ReadMap(map);
        map.Mouse("mousemove", left, top, "click", 1);
        thenAtOnce?.Invoke();
        Session.Expect($"a click report for ({left}, {top})", () => map.Clicks.Count > before, seconds: 2);
        // Longer than a double click, so that a late second report is seen.
        Thread.Sleep(700);
        var reports = map.Clicks.Skip(before).ToArray();
        if (reports.Length != 1) throw new WrongBehaviorException($"Expected one click report; got {reports.Length}.");
        if (!reports[0].Overlays.SequenceEqual(overlay is null ? [] : [overlay]))
            throw new WrongBehaviorException($"Expected marker '{overlay}'; got [{string.Join(',', reports[0].Overlays)}].");
        var distance = seen.Distance(Pattern.FromLocation(reports[0].Longitude, reports[0].Latitude), left, top);
        if (distance > 2) throw new WrongBehaviorException(FormattableString.Invariant($"The reported place is drawn {distance:F1} px from the pointer."));
    }

    /// <summary>Changes a marker about 60 times a second until disposed. It stays between the squares, so the map stays readable.</summary>
    private sealed class MarkerChanges : IDisposable
    {
        private readonly Thread _thread;
        private volatile bool _stop;
        private long _last = Stopwatch.GetTimestamp();

        internal MarkerChanges(Session map)
        {
            PutMarker(map, "add-marker", new(3201, 1601));
            _thread = new(() =>
            {
                for (var turn = 0; !_stop; turn++)
                {
                    try { PutMarker(map, "move-marker", new(3201 + turn % 5 * .005, 1601)); }
                    catch (Exception) { return; } // ExpectRunning notices it.
                    Volatile.Write(ref _last, Stopwatch.GetTimestamp());
                    Thread.Sleep(14);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        /// <summary>Checks that the changes went on until now.</summary>
        internal void ExpectRunning() => Session.Prepare("a marker that keeps changing",
            () => _thread.IsAlive && Stopwatch.GetElapsedTime(Volatile.Read(ref _last)).TotalSeconds < .5, seconds: 0);

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }
}
