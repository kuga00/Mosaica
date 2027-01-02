using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mosaica.Behavior;

/// <summary>Serves the synthetic map on 127.0.0.1. Tiles can be delayed, or held back until released.</summary>
internal sealed class TileServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _root;
    private readonly Lock _gate = new();
    private readonly List<TaskCompletionSource> _held = [];
    private bool _holding;

    internal TileServer()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        _root = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_root);
        _listener.Start();
        _ = AcceptAsync();
    }

    internal string StyleUri => _root + "0/style.json";
    internal string OtherStyleUri => _root + "1/style.json";
    /// <summary>The first style under another name, served only after <see cref="SlowStyleDelay"/>.</summary>
    internal string SlowStyleUri => _root + "0/slow.json";
    internal string MissingStyleUri => _root + "missing.json";

    internal static readonly TimeSpan SlowStyleDelay = TimeSpan.FromMilliseconds(700);

    /// <summary>The time each tile takes.</summary>
    internal TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(20);

    /// <summary>The number of tile requests that are being held back.</summary>
    internal int Waiting { get { lock (_gate) return _held.Count; } }

    internal void Hold() { lock (_gate) _holding = true; }

    /// <summary>Lets everything through, now and from now on.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            _holding = false;
            foreach (var request in _held) request.SetResult();
            _held.Clear();
        }
    }

    /// <summary>Lets the oldest request through and keeps holding the others.</summary>
    internal void ReleaseOne()
    {
        lock (_gate)
        {
            if (_held.Count == 0) return;
            _held[0].SetResult();
            _held.RemoveAt(0);
        }
    }

    private Task WaitForRelease()
    {
        lock (_gate)
        {
            if (!_holding) return Task.CompletedTask;
            var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _held.Add(request);
            return request.Task;
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = AnswerAsync(await _listener.GetContextAsync());
        }
        catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url!.AbsolutePath.Split('/')[1..];
            byte[] content = [];
            if (path is [var style, "style.json" or "slow.json"])
            {
                if (path[1] == "slow.json") await Task.Delay(SlowStyleDelay);
                content = Encoding.UTF8.GetBytes(Pattern.Style($"{_root}{style}/{{z}}/{{x}}/{{y}}", int.Parse(style)));
            }
            else if (path.Length == 4)
            {
                await WaitForRelease();
                await Task.Delay(Delay);
                var place = path.Select(int.Parse).ToArray();
                content = Pattern.Tile(place[0], place[1], place[2], place[3]);
            }
            else context.Response.StatusCode = 404;
            await context.Response.OutputStream.WriteAsync(content);
            context.Response.Close();
        }
        // The map can cancel a request, and the server can stop before the answer.
        catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or IOException) { }
    }

    public void Dispose()
    {
        Release();
        _listener.Close();
    }
}
