using System.Diagnostics;

namespace Mosaica.Behavior;

/// <summary>Copies the screen without a pause, from before an action until its result has settled, so that a short flash is not missed.</summary>
internal sealed class Watch : IDisposable
{
    /// <summary>A longer time between two copies could hide a flash, so the run then says nothing.</summary>
    private const double LongestGap = 50;

    /// <summary>An image that stayed for a shorter time was still being drawn. In milliseconds.</summary>
    private const double ShortestStay = 10;

    private readonly Session _map;
    private readonly Thread _thread;
    private readonly List<(Frame Frame, double Time, (int X, int Y) Pointer)> _images = [];
    private volatile bool _stop;
    private double _gap;

    internal Watch(Session map)
    {
        _map = map;
        using var started = new ManualResetEventSlim();
        _thread = new(() => Copy(started)) { IsBackground = true };
        _thread.Start();
        started.Wait();
    }

    // The screen can be copied while a program is still drawing on it. Such a half drawn image is gone after a few
    // milliseconds, while a finished one stays until the next screen refresh, about 16 ms later. So only an image
    // that stays for most of that time counts.
    private void Copy(ManualResetEventSlim started)
    {
        var clock = Stopwatch.StartNew();
        Frame? last = null;
        int[]? spare = null;
        var kept = false;
        double lastTime = 0, since = 0;
        while (!_stop)
        {
            var time = clock.Elapsed.TotalMilliseconds;
            var pointer = _map.Pointer;
            var frame = _map.CopyScreen(spare);
            _gap = Math.Max(_gap, time - lastTime);
            lastTime = time;
            if (last is not null && frame.Equals(last))
            {
                if (!kept && time - since >= ShortestStay)
                {
                    _images.Add((last, since, pointer));
                    kept = true;
                }
                spare = frame.Pixels;
                if (_images.Count == 1) started.Set();
            }
            else
            {
                spare = kept ? null : last?.Pixels;
                (last, kept, since) = (frame, false, time);
            }
            Thread.Sleep(1);
        }
    }

    /// <summary>Ends the watch and returns every different image with its time in milliseconds.</summary>
    internal IReadOnlyList<(Frame Frame, double Time, (int X, int Y) Pointer)> Images
    {
        get
        {
            Dispose();
            if (_gap > LongestGap) throw new NotPreparedException(FormattableString.Invariant($"The test needs a copy of the screen at least every {LongestGap} ms; one took {_gap:F0} ms."));
            _map.Note = FormattableString.Invariant($"{_images.Count} images, longest gap {_gap:F0} ms");
            return _images;
        }
    }

    /// <summary>Ends the watch and expects each image to be of the same stage as the one before it or of a later stage. An image that fits several stages counts as the last of them.</summary>
    internal void Expect(params (string Name, Func<Picture, bool> Shows)[] stages)
    {
        var stage = 0;
        var images = Images;
        for (var i = 0; i < images.Count; i++)
        {
            var (frame, time, pointer) = images[i];
            var picture = Pattern.Read(frame, _map.Area, pointer);
            var next = picture is null ? -1 : Array.FindLastIndex(stages, item => item.Shows(picture));
            if (next < stage)
            {
                _map.LastSeen = frame;
                throw new WrongBehaviorException(FormattableString.Invariant(
                    $"Expected only {string.Join(", then ", stages[stage..].Select(item => item.Name))}; saw {picture?.ToString() ?? "no readable map"} at {time:F0} ms{(i + 1 < images.Count ? FormattableString.Invariant($", for {images[i + 1].Time - time:F0} ms") : "")}."));
            }
            stage = next;
        }
        if (stage != stages.Length - 1) throw new WrongBehaviorException($"Expected {stages[^1].Name} at the end; saw only {stages[stage].Name}.");
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
    }
}
