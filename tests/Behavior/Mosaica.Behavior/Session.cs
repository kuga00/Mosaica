using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Mosaica.Behavior;

/// <summary>The map did not behave as the row says.</summary>
internal sealed class WrongBehaviorException(string message) : Exception(message);

/// <summary>The situation that a row needs did not come about, so the row says nothing about the map.</summary>
internal sealed class NotPreparedException(string message) : Exception(message);

internal sealed record Click(double Longitude, double Latitude, string[] Overlays);

internal sealed record HostState(double Longitude, double Latitude, double Zoom, string[] Credits);

/// <summary>One host application on its own display, with its own tile server.</summary>
internal sealed class Session : IDisposable
{
    /// <summary>The place every row starts from, in cells, at zoom 10.</summary>
    internal static readonly Cell Start = new(3200.3, 1600.6);
    internal const double StartZoom = 10;

    private readonly Display _display = null!;
    private readonly Process _host = null!;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _replies = new();
    private readonly TaskCompletionSource _ready = new();
    private readonly List<Click> _clicks = [];
    private readonly List<string> _loadStates = [];
    private readonly string _browserFolder = Directory.CreateTempSubdirectory("mosaica-behavior-").FullName;
    private readonly Task<string> _errors = null!;
    private int _commands;

    internal Session(string hostPath)
    {
        try
        {
            _display = new();
            // A stand-in for the command that opens the browser writes down the address.
            var browser = Path.Combine(_browserFolder, "xdg-open");
            File.WriteAllText(browser, $"#!/bin/sh\nprintf '%s\\n' \"$1\" >> '{_browserFolder}/opened'\n");
            File.SetUnixFileMode(browser, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Nothing here needs the network; an unusable proxy makes an accidental request fail.
            _host = Programs.Start("dotnet", [hostPath], ("DISPLAY", _display.Name), ("LC_ALL", "C.UTF-8"),
                ("PATH", $"{_browserFolder}:{Environment.GetEnvironmentVariable("PATH")}"), ("no_proxy", "127.0.0.1"),
                ("http_proxy", "http://127.0.0.1:9"), ("https_proxy", "http://127.0.0.1:9"));
            _errors = _host.StandardError.ReadToEndAsync();
            new Thread(ReadOutput) { IsBackground = true }.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void WaitForHost() => Await(_ready.Task, "start");

    /// <summary>Waits until the host shows the finished map of the starting place.</summary>
    internal void Open()
    {
        WaitForHost();
        // The synthetic map has no tiles for the zoom that a new control starts with.
        SetCenter(Start);
        Send("zoom", StartZoom);
        Send("style", Tiles.StyleUri);
        WaitForMap(Start, StartZoom);
    }

    internal TileServer Tiles { get; } = new();

    /// <summary>A measured value to print next to the result.</summary>
    internal string Note { get; set; } = "";

    /// <summary>The addresses that the map asked the browser to open.</summary>
    internal string[] OpenedLinks => File.Exists($"{_browserFolder}/opened") ? File.ReadAllLines($"{_browserFolder}/opened") : [];

    /// <summary>The load states reported so far.</summary>
    internal string[] LoadStates { get { lock (_loadStates) return [.. _loadStates]; } }

    internal IReadOnlyList<Click> Clicks { get { lock (_clicks) return [.. _clicks]; } }

    /// <summary>The map's rectangle, without the strip at the bottom where the credits are.</summary>
    internal Area Area { get; private set; }

    /// <summary>The middle of the whole map, on the screen.</summary>
    internal (double X, double Y) Middle { get; private set; }

    internal HostState State() => Send("state");

    /// <summary>Runs a host command and waits until it is done.</summary>
    internal HostState Send(params object[] command) => Post(command)();

    /// <summary>Starts a host command. Call the result to wait until it is done.</summary>
    internal Func<HostState> Post(params object[] command)
    {
        var number = Interlocked.Increment(ref _commands);
        var reply = _replies.GetOrAdd(number, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        var text = string.Join(' ', command.Select(word => FormattableString.Invariant($"{word}")));
        lock (_host)
        {
            _host.StandardInput.WriteLine($"{number} {text}");
            _host.StandardInput.Flush();
        }
        return () => ReadReply(Await(reply.Task, text), text);
    }

    private HostState ReadReply(JsonElement message, string text)
    {
        if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException($"Host command '{text}' failed: {error}");
        var bounds = message.GetProperty("bounds").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        if (bounds.Length == 4)
        {
            Area = new((int)bounds[0], (int)bounds[1], (int)(bounds[0] + bounds[2]), (int)(bounds[1] + bounds[3]) - 40);
            Middle = (bounds[0] + bounds[2] / 2, bounds[1] + bounds[3] / 2);
        }
        return new(message.GetProperty("lng").GetDouble(), message.GetProperty("lat").GetDouble(),
            message.GetProperty("zoom").GetDouble(), [.. message.GetProperty("credits").EnumerateArray().Select(credit => credit.GetString()!)]);
    }

    /// <summary>Lets the application change the center.</summary>
    internal void SetCenter(Cell center)
    {
        var (longitude, latitude) = Pattern.ToLocation(center);
        Send("center", longitude, latitude);
    }

    /// <summary>Resizes the window and waits until the map has its new size.</summary>
    internal void Resize(int width, int height)
    {
        var before = Area;
        Send("size", width, height);
        Prepare("the map to take its new size", () => { State(); return Area != before; });
    }

    internal void Mouse(params object[] actions) => _display.Mouse(actions);

    internal Picture? Look() => Pattern.Read(Capture(), Area, _display.Pointer);

    internal Shape? Find(int ink) => Pattern.Find(Capture(), Area, ink);

    /// <summary>The image that is saved when the test fails.</summary>
    internal Frame? LastSeen { private get; set; }

    internal (int X, int Y) Pointer => _display.Pointer;

    /// <summary>Copies the screen into the memory of an old image.</summary>
    internal Frame CopyScreen(int[]? pixels) => _display.Capture(pixels);

    /// <summary>Copies the screen, and keeps the image in case the test fails on it.</summary>
    internal Frame Capture() => LastSeen = _display.Capture();

    /// <summary>Saves the last image that the test looked at.</summary>
    internal void SaveScreen(string path) => (LastSeen ?? Capture()).SavePng(path);

    /// <summary>Watches the screen until it shows what is expected.</summary>
    internal Picture WaitForPicture(string expectation, Func<Picture, bool> isExpected, double seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var late = clock.Elapsed.TotalSeconds > seconds;
            var picture = Look();
            if (picture is not null && isExpected(picture)) return picture;
            if (late) throw new WrongBehaviorException($"Expected {expectation}; saw {picture?.ToString() ?? "no readable map"}.");
            Thread.Sleep(5);
        }
    }

    /// <summary>Checks every screen image for a while.</summary>
    internal void KeepsShowing(string expectation, Func<Picture, bool> isExpected, double seconds)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; Thread.Sleep(5))
        {
            var picture = Look();
            if (picture is null || !isExpected(picture))
                throw new WrongBehaviorException($"Expected that it keeps showing {expectation}; saw {picture?.ToString() ?? "no readable map"}.");
        }
    }

    /// <summary>Waits until the finished map of a place is on the screen.</summary>
    internal Picture WaitForMap(Cell center, double zoom, double seconds = 10)
    {
        var level = Math.Clamp((int)Math.Floor(zoom + 1e-9), Pattern.MinimumLevel, Pattern.MaximumLevel);
        return WaitForPicture($"the finished map at zoom {zoom}",
            picture => Shows(picture, center, zoom) && picture.Coverage == 1 && picture.Levels.All(seen => seen == level), seconds);
    }

    /// <summary>Whether a picture has this center and zoom.</summary>
    internal bool Shows(Picture picture, Cell center, double zoom, double tolerance = 2) =>
        picture.Shows(center, Middle.X, Middle.Y, zoom, tolerance);

    /// <summary>Waits for a behavior that is not a picture of the map.</summary>
    internal static void Expect(string expectation, Func<bool> condition, double seconds = 5)
    {
        if (!Waits(condition, seconds)) throw new WrongBehaviorException($"Expected {expectation}.");
    }

    /// <summary>Waits for a situation that the test needs, but that is not what it checks.</summary>
    internal static void Prepare(string situation, Func<bool> condition, double seconds = 5)
    {
        if (!Waits(condition, seconds)) throw new NotPreparedException($"The test needs {situation}.");
    }

    private static bool Waits(Func<bool> condition, double seconds)
    {
        for (var clock = Stopwatch.StartNew(); !condition(); Thread.Sleep(5))
            if (clock.Elapsed.TotalSeconds > seconds) return false;
        return true;
    }

    private T Await<T>(Task<T> task, string step)
    {
        Await((Task)task, step);
        return task.Result;
    }

    private void Await(Task task, string step)
    {
        for (var clock = Stopwatch.StartNew(); !task.Wait(50);)
        {
            if (_host.HasExited) throw new InvalidOperationException($"The host ended during '{step}': {_errors.Result}");
            if (clock.Elapsed.TotalSeconds > 20) throw new TimeoutException($"The host did not answer '{step}'.");
        }
    }

    private void ReadOutput()
    {
        while (_host.StandardOutput.ReadLine() is { } line)
        {
            // UI frameworks may print lines of their own.
            if (!line.StartsWith('{')) continue;
            var message = JsonDocument.Parse(line).RootElement;
            if (message.TryGetProperty("reply", out var number))
            {
                _replies.GetOrAdd(number.GetInt32(), _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(message);
                continue;
            }
            switch (message.GetProperty("event").GetString())
            {
                case "ready": _ready.SetResult(); break;
                case "load":
                    lock (_loadStates) _loadStates.Add(message.GetProperty("state").GetString()!);
                    break;
                case "click":
                    var click = new Click(message.GetProperty("lng").GetDouble(), message.GetProperty("lat").GetDouble(),
                        [.. message.GetProperty("overlays").EnumerateArray().Select(id => id.GetString()!)]);
                    lock (_clicks) _clicks.Add(click);
                    break;
            }
        }
    }

    public void Dispose()
    {
        if (_host is not null)
        {
            try { _host.StandardInput.Close(); }
            catch (IOException) { }
            _host.WaitForExit(2000);
            Programs.Stop(_host);
        }
        Tiles.Dispose();
        _display?.Dispose();
        Directory.Delete(_browserFolder, recursive: true);
    }
}
