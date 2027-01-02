using System.Threading.Channels;
using Mosaica.Control;
using Mosaica.Core;
using Xunit;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapStyleEntryLifecycleTests
{
    private static readonly Uri First = new("https://fixture.invalid/first");
    private static readonly Uri Second = new("https://fixture.invalid/second");
    private static readonly MapStyle Style = MapStyle.Parse(
        """{"version":8,"sources":{},"layers":[{"id":"base","type":"background","paint":{"background-color":"#123456"}}]}""", First);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LatestRequestWinsRegardlessOfCompletionOrder(int completionOrder)
    {
        var host = new Host { Ready = true };
        var old = await Candidate.CreateAsync();
        var latest = await Candidate.CreateAsync();
        var first = await host.Request(First);
        var second = await host.Request(Second);
        await first.Canceled.Task.WaitAsync(host.Timeout);
        if (completionOrder == 0)
        {
            first.Result.SetResult(old.Content);
            await host.Dispatch();
            Assert.Null(host.Model.Snapshot.Content);
            second.Result.SetResult(latest.Content);
            await host.Dispatch();
        }
        else if (completionOrder == 1)
        {
            second.Result.SetResult(latest.Content);
            await host.Dispatch();
            first.Result.SetResult(old.Content);
            await host.Dispatch();
        }
        else
        {
            first.Result.SetResult(old.Content);
            second.Result.SetResult(latest.Content);
            await host.Dispatch();
            await host.Dispatch();
        }

        Assert.Same(latest.Content.Content, host.Model.Snapshot.Content);
        Assert.Equal([MapLoadState.Loading], host.States);
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
        Assert.Equal(1, old.Resource.Disposals);
        Assert.Equal(1, latest.Resource.Disposals);
    }

    [Fact]
    public async Task ClearingDisposesParkedAndLateContentAndCloseWaitsForWork()
    {
        var host = new Host { Ready = true };
        var parked = await Candidate.CreateAsync();
        var late = await Candidate.CreateAsync();
        var first = await host.Request(First);
        host.Ready = false;
        first.Result.SetResult(parked.Content);
        await host.Dispatch();
        Assert.Null(host.Model.Snapshot.Content);
        Assert.Equal(0, parked.Resource.Disposals);

        host.Entry.SetStyle((MapStyle?)null);
        Assert.Null(host.Model.LoadState);
        host.Ready = true;
        var next = await host.Request(Second);
        var close = host.Entry.CloseAsync();
        Assert.Same(close, host.Entry.CloseAsync());
        await next.Canceled.Task.WaitAsync(host.Timeout);
        Assert.False(close.IsCompleted);
        next.Result.SetResult(late.Content);
        await host.Dispatch();
        await close.WaitAsync(host.Timeout);
        Assert.Null(host.Model.Snapshot.Content);
        Assert.Null(host.Model.LoadState);
        Assert.Equal(1, parked.Resource.Disposals);
        Assert.Equal(1, late.Resource.Disposals);
    }

    [Fact]
    public async Task ReadinessUsesParkedContentOnceAndReplacementReleasesPreviousOwnership()
    {
        var host = new Host { Ready = true };
        var first = await Candidate.CreateAsync();
        var next = await Candidate.CreateAsync();
        var request = await host.Request(First);
        host.Ready = false;
        request.Result.SetResult(first.Content);
        await host.Dispatch();
        host.Entry.Resume();
        Assert.Null(host.Model.Snapshot.Content);
        host.Ready = true;
        host.Entry.Resume();
        host.Entry.Resume();
        Assert.Same(first.Content.Content, host.Model.Snapshot.Content);

        var replacement = await host.Request(Second);
        replacement.Result.SetResult(next.Content);
        await host.Dispatch();
        Assert.Same(next.Content.Content, host.Model.Snapshot.Content);
        await first.Resource.Disposed.Task.WaitAsync(host.Timeout);
        Assert.Equal(1, first.Resource.Disposals);
        Assert.Equal(0, next.Resource.Disposals);
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
        Assert.Equal(1, next.Resource.Disposals);
    }

    [Fact]
    public async Task OnlyTheLatestPendingRequestStartsWhenReady()
    {
        var host = new Host { Ready = true };
        var original = await Candidate.CreateAsync();
        var previous = await host.Request(First);
        previous.Result.SetResult(original.Content);
        await host.Dispatch();
        host.Entry.ReportDraw(host.Model.Snapshot, [], () => true);
        await host.Dispatch();
        Assert.Equal(MapLoadState.Loaded, host.Model.LoadState);

        host.Ready = false;
        host.Entry.SetStyle(First, null);
        Assert.Null(host.Model.LoadState);
        host.Entry.SetStyle(Second, null);
        host.Entry.Resume();
        Assert.Null(host.Model.LoadState);
        Assert.Empty(host.Model.LoadFailures);
        Assert.Same(original.Content.Content, host.Model.Snapshot.Content);
        Assert.False(host.Posts.Reader.TryRead(out _));
        Assert.False(host.Preparations.Reader.TryRead(out _));

        host.Ready = true;
        host.Entry.Resume();
        host.Entry.Resume();
        Assert.Equal(MapLoadState.Loading, host.Model.LoadState);
        await host.Dispatch();
        var latest = await host.TakePreparation(Second);
        var candidate = await Candidate.CreateAsync();
        latest.Result.SetResult(candidate.Content);
        await host.Dispatch();
        Assert.Same(candidate.Content.Content, host.Model.Snapshot.Content);
        Assert.Equal([MapLoadState.Loading, MapLoadState.Loaded, MapLoadState.Loading], host.States);
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
        Assert.False(host.Preparations.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ClearingAPendingRequestPreventsPreparationWhenReady()
    {
        var host = new Host();
        host.Entry.SetStyle(First, null);
        Assert.Null(host.Model.LoadState);
        host.Entry.SetStyle(null, null);
        host.Ready = true;
        host.Entry.Resume();
        Assert.Null(host.Model.LoadState);
        Assert.False(host.Posts.Reader.TryRead(out _));
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
        Assert.Empty(host.States);
        Assert.False(host.Preparations.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FailureIsClassifiedAndOnlyAnExplicitRequestRetries()
    {
        var host = new Host { Ready = true };
        var first = await host.Request(First);
        first.Result.SetException(new FileNotFoundException());
        await host.Dispatch();
        await host.Dispatch();
        Assert.Equal(MapLoadState.Failed, host.Model.LoadState);
        var failure = Assert.Single(host.Model.LoadFailures);
        Assert.Equal(MapLoadFailureKind.Style, failure.Kind);
        Assert.Equal(MapLoadProblem.NotFound, failure.Problem);
        host.Entry.Resume();
        host.Entry.Resume();
        Assert.False(host.Preparations.Reader.TryRead(out _));

        var retry = await host.Request(First);
        var content = await Candidate.CreateAsync();
        retry.Result.SetResult(content.Content);
        await host.Dispatch();
        host.Entry.ReportDraw(host.Model.Snapshot, [], () => true);
        await host.Dispatch();
        Assert.Equal([MapLoadState.Loading, MapLoadState.Failed, MapLoadState.Loading, MapLoadState.Loaded], host.States);
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
    }

    [Fact]
    public async Task DrawResultMustBeCurrentAndRepeatedFailureDetailsAreDeduplicated()
    {
        var host = new Host { Ready = true };
        var request = await host.Request(First);
        var candidate = await Candidate.CreateAsync();
        request.Result.SetResult(candidate.Content);
        await host.Dispatch();
        var snapshot = host.Model.Snapshot;
        Assert.Equal(MapLoadState.Loading, host.Model.LoadState);
        host.Entry.ReportDraw(snapshot, null, () => true);
        Assert.False(host.Posts.Reader.TryRead(out _));
        host.Entry.ReportDraw(snapshot, [], () => false);
        await host.Dispatch();
        Assert.Equal([MapLoadState.Loading], host.States);

        host.Entry.ReportDraw(snapshot, [new(MapLoadFailureKind.Tile, "tiles")], () => true);
        host.Entry.ReportDraw(snapshot, [new(MapLoadFailureKind.Tile, "tiles")], () => true);
        await host.Dispatch();
        Assert.Equal([MapLoadState.Loading, MapLoadState.PartiallyLoaded], host.States);
        Assert.Equal("tiles", Assert.Single(host.Model.LoadFailures).SourceId);
        host.Entry.ReportDrawFailure(snapshot, () => true);
        host.Entry.ReportDraw(snapshot, [], () => true);
        await host.Dispatch();
        Assert.Equal([MapLoadState.Loading, MapLoadState.PartiallyLoaded, MapLoadState.Failed, MapLoadState.Loaded], host.States);
        await host.Entry.CloseAsync().WaitAsync(host.Timeout);
    }

    [Fact]
    public async Task NotificationsAreSerialAndSurviveSubscriberFailureAndReentry()
    {
        var host = new Host { Ready = true };
        var order = new List<string>();
        Task? close = null;
        var camera = new MapCamera(new LngLat(1, 2), 3);
        host.Model.LoadStateChanged += (_, args) =>
        {
            order.Add("load-first");
            Assert.Equal(MapLoadState.Loading, args.State);
            host.Entry.ObserveCamera(camera);
            host.Entry.SetStyle(Second, null);
            throw new InvalidOperationException("subscriber");
        };
        host.Model.LoadStateChanged += (_, _) => order.Add("stale-load");
        host.Model.CameraChanged += (_, args) =>
        {
            order.Add("camera-first");
            Assert.Equal(camera, args.Current);
            throw new InvalidOperationException("subscriber");
        };
        host.Model.CameraChanged += (_, _) =>
        {
            order.Add("camera-second");
            close = host.Entry.CloseAsync();
        };
        host.Model.CameraChanged += (_, _) => order.Add("closed-camera");

        host.Entry.SetStyle(First, null);
        await host.Dispatch();
        Assert.Equal(["load-first", "camera-first", "camera-second"], order);
        Assert.Equal(2, host.Faults.Count);
        Assert.Null(host.Model.LoadState);
        await host.FinishCanceledRequests(close!);
    }

    private sealed class Host
    {
        internal TimeSpan Timeout { get; } = TimeSpan.FromSeconds(10);
        internal Channel<Action> Posts { get; } = Channel.CreateUnbounded<Action>();
        internal Channel<Preparation> Preparations { get; } = Channel.CreateUnbounded<Preparation>();
        internal List<MapLoadState> States { get; } = [];
        internal List<Exception> Faults { get; } = [];
        internal MapModel Model { get; } = new(new SnapshotAdapter(), new(new LngLat(0, 0), 1), new(200, 100, 1));
        internal MapStyleEntry Entry { get; }
        internal bool Ready { get; set; }

        internal Host()
        {
            Model.LoadStateChanged += (_, args) => States.Add(args.State);
            Entry = new(Model, action => Posts.Writer.TryWrite(action), () => Ready, () => Model.StartAsync(),
                Faults.Add, Prepare);
        }

        internal async Task<Preparation> Request(Uri uri)
        {
            Entry.SetStyle(uri, null);
            await Dispatch();
            return await TakePreparation(uri);
        }

        internal async Task<Preparation> TakePreparation(Uri uri)
        {
            var request = await Preparations.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.Equal(uri, request.Uri);
            return request;
        }

        private async ValueTask<OwnedMapContent> Prepare(MapStyleRequest input, CancellationToken token)
        {
            var request = new Preparation(input.Uri!);
            using var registration = token.Register(() => request.Canceled.TrySetResult());
            Preparations.Writer.TryWrite(request);
            return await request.Result.Task.ConfigureAwait(false);
        }

        internal async Task Dispatch() => (await Posts.Reader.ReadAsync().AsTask().WaitAsync(Timeout))();

        internal async Task FinishCanceledRequests(Task close)
        {
            while (!close.IsCompleted)
            {
                using var deadline = new CancellationTokenSource(Timeout);
                var wait = Posts.Reader.WaitToReadAsync(deadline.Token).AsTask();
                var started = Preparations.Reader.WaitToReadAsync(deadline.Token).AsTask();
                var ready = await Task.WhenAny(close, wait, started);
                if (ready == started && await started)
                    while (Preparations.Reader.TryRead(out var request))
                        request.Result.SetCanceled();
                if (ready == wait && await wait)
                    while (Posts.Reader.TryRead(out var action)) action();
                deadline.Cancel();
            }
            await close.WaitAsync(Timeout);
        }
    }

    private sealed record Preparation(Uri Uri)
    {
        internal TaskCompletionSource<OwnedMapContent> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Candidate(OwnedMapContent Content, CountedResource Resource)
    {
        internal static async Task<Candidate> CreateAsync()
        {
            await using var basis = await Style.BuildContentAsync(default);
            var data = basis.Content;
            var resource = new CountedResource();
            var content = new MapContent(data.Sources, data.Style, data.RuntimeBinding, data.Assets, data.AttributionPolicy);
            return new(new OwnedMapContent(content, [resource], Style), resource);
        }
    }

    private sealed class CountedResource : IDisposable
    {
        internal int Disposals;
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            Disposed.TrySetResult();
        }
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
