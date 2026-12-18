using System.Buffers.Binary;
using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class MapStyleEntryWindow : Window
{
    public MapStyleEntryWindow() => AvaloniaXamlLoader.Load(this);
}

public sealed class MapStyleEntryTests
{
    [Theory]
    [InlineData(false, false, 500)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task PanMarginUsesActualArchiveReaderAndAllSources(bool external, bool mixed, int margin)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, CountingArchive.Bytes());
            var extra = mixed ? ""","net":{"type":"vector","tiles":["https://example.test/{z}/{x}/{y}"]}""" : "";
            var json = $$$"""
                {"version":8,"sources":{"map":{"type":"vector","url":"pmtiles://https://example.test/map.pmtiles"}{{{extra}}}},
                 "layers":[{"id":"base","type":"fill","source":"map","source-layer":"v"}]}
                """;
            var archive = new CountingArchive { UseFile = !external };
            var style = MapStyle.Parse(json, options: new()
            {
                MapResourceUri = _ => new Uri(path),
                ResourceResolver = archive
            });
            await using var owned = await style.BuildContentAsync(default);
            Assert.Equal(external ? 1 : 0, archive.Opened);
            var viewport = PanBufferViewport.Create(new MapCamera(new LngLat(0, 0), 3),
                new MapViewport(320, 320, 1), owned.Content);
            Assert.Equal(new SizeD(320 + margin * 2, 320 + margin * 2), viewport.Metrics.LogicalSize);
        }
        finally { File.Delete(path); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NetworkRequestsExactlyVisibleTileCoverage()
    {
        const string json = """
            {"version":8,"sources":{"v":{"type":"vector","tiles":["https://example.test/{z}/{x}/{y}"]}},
             "layers":[{"id":"base","type":"fill","source":"v","source-layer":"v"}]}
            """;
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var http = new HttpClient(new EntryHandler(_ => null, requests));
        await using var owned = await MapStyle.Parse(json, options: new() { HttpClient = http }).BuildContentAsync(default);
        var content = owned.Content;
        var binding = Assert.Single(content.Sources);
        var view = PanBufferViewport.Create(new MapCamera(new LngLat(139.75, 35.68), 14),
            new MapViewport(1280, 784, 1), content);
        Assert.Equal(new SizeD(1280, 784), view.Metrics.LogicalSize);
        var expected = TileCoverage.ComputeNorthUp(view.Camera.CenterWorld, 14, view.Metrics,
            binding.Source.Descriptor.Pyramid).Select(p => $"/{p.Tile.Z}/{p.Tile.X}/{p.Tile.Y}").Order().ToArray();
        await using var session = new MultiSourceMapSession(view);
        session.SetContent(content.Style.Style, content.RuntimeBinding,
            [new MultiSourceBranchBinding(new CompositeSourceIdentity(binding.ResourceKey.BindingId, "v"), binding.Source)]);
        session.Start();
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, requests.Order());
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StyleEntry_XamlSupplementCreatesAnActualLinkTarget(bool ordinaryCredit) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string json = """
                {"version":8,"sources":{"visible":{"type":"vector","tiles":["https://maps.example/{z}/{x}/{y}"]ATTR}},
                "layers":[{"id":"base","type":"fill","source":"visible","source-layer":"v","paint":{"fill-color":"#ff0000"}}]}
                """;
            const string ordinary = ",\"attribution\":\"<a href='https://maps.example/ordinary'>Ordinary</a>\"";
            var window = new MapStyleEntryWindow();
            var map = window.FindControl<MapControl>("FixtureMap")!;
            using var http = new HttpClient(new EntryHandler(_ => json.Replace("ATTR", ordinaryCredit ? ordinary : "")));
            var custom = Assert.IsType<MapCustomAttribution>(map.StyleLoadOptions?.CustomAttribution);
            Assert.Equal("Supplement", custom.Text);
            map.StyleLoadOptions = new() { HttpClient = http, CustomAttribution = custom };
            try
            {
                window.Show();
                await ObserveAsync(() => map.CurrentAttribution?.SupplementalEntry is not null
                    && map.AdapterAcceptedSnapshotForTesting is not null);
                var snapshot = map.CurrentAttribution!;
                Assert.Equal("Supplement", snapshot.SupplementalEntry!.DisplayText);
                Assert.Equal(ordinaryCredit ? 1 : 0, snapshot.Entries.Count);
                if (ordinaryCredit) Assert.Empty(snapshot.SourceGaps);
                else Assert.Equal("visible", Assert.Single(snapshot.SourceGaps).SourceId);

                map.InvalidateVisual();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                var targets = map.AttributionHitTargetsForTesting.Select(t => t.Uri.AbsoluteUri);
                Assert.Equal(ordinaryCredit ? ["https://maps.example/ordinary", "https://maps.example/credit"]
                    : new[] { "https://maps.example/credit" }, targets);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MapControl_StyleUriAndParsedStyleReachContent(bool xaml) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const string json = """
                {"version":8,"sources":{
                "visible":{"type":"vector","tiles":["https://maps.example/visible/{z}/{x}/{y}"]},
                "unused":{"type":"vector","tiles":["https://maps.example/unused/{z}/{x}/{y}"]}},
                "layers":[{"id":"base","type":"fill","source":"visible","source-layer":"v","paint":{"fill-color":"#ff0000"}}]}
                """;
            Window window = xaml ? new MapStyleEntryWindow() : new Window { Width = 100, Height = 80, Content = new MapControl() };
            var map = xaml ? window.FindControl<MapControl>("FixtureMap")! : (MapControl)window.Content!;
            using var http = new HttpClient(new EntryHandler(_ => json));
            var options = new MapStyleLoadOptions { HttpClient = http };
            try
            {
                if (xaml)
                {
                    Assert.Equal("https://maps.example/unused.json", map.StyleUri?.AbsoluteUri);
                    map.StyleLoadOptions = options;
                }
                else map.SetMapStyle(MapStyle.Parse(json, options: options));
                window.Show();
                await ObserveAsync(() => map.AdapterAcceptedSnapshotForTesting?.Content is not null);
                var accepted = Assert.IsType<MapContent>(map.AdapterAcceptedSnapshotForTesting!.Content);
                Assert.Equal(["visible", "unused"], accepted.Sources.Select(s => s.StyleSourceId));
                Assert.Equal(["visible"], map.AdapterAcceptedSnapshotForTesting.VisibleSourceIds);
                Assert.Throws<ArgumentException>(() => new MapContent(accepted.Sources, accepted.Style,
                    accepted.RuntimeBinding, accepted.Assets, accepted.AttributionPolicy));
                Assert.NotNull(new MapContent([accepted.Sources[0]], accepted.Style,
                    accepted.RuntimeBinding, accepted.Assets, accepted.AttributionPolicy));
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MapControl_StyleEntryPublishesOnlyLatestRequest(bool newestSucceeds) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var oldReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            const string a = """{"version":8,"sources":{},"layers":[{"id":"A","type":"background","paint":{"background-color":"#ff0000"}}]}""";
            const string b = """
                {"version":8,"sources":{"archive":{"type":"vector","url":"pmtiles://https://maps.example/test.pmtiles"}},
                "layers":[{"id":"B","type":"fill","source":"archive","source-layer":"v","paint":{"fill-color":"#00ff00"}}]}
                """;
            const string c = """{"version":8,"sources":{},"layers":[{"id":"C","type":"background","paint":{"background-color":"#0000ff"}}]}""";
            using var http = new HttpClient(new EntryHandler(uri => uri.AbsolutePath switch
            {
                "/a.json" => a,
                "/b.json" => newestSucceeds ? null : b,
                _ => newestSucceeds ? c : null,
            }));
            var archive = new CountingArchive();
            var map = new MapControl { StyleLoadOptions = new() { HttpClient = http, ResourceResolver = archive } };
            var window = new Window { Width = 100, Height = 80, Content = map };
            map.BeforeStyleEntryPublicationForTesting = uri =>
            {
                if (uri!.AbsolutePath != "/b.json") return Task.CompletedTask;
                oldReady.TrySetResult();
                return release.Task;
            };
            try
            {
                window.Show();
                map.StyleUri = new("https://maps.example/a.json");
                await ObserveAsync(() => map.AdapterAcceptedSnapshotForTesting?.Content is not null);
                var initial = map.AdapterAcceptedSnapshotForTesting!.Content;
                var model = map.StyleEntryModelForTesting!;
                var snapshots = new System.Collections.Concurrent.ConcurrentQueue<MapSnapshot>();
                model.SnapshotChanged += (_, change) => snapshots.Enqueue(change.Current);
                map.StyleUri = new("https://maps.example/b.json");
                await oldReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(newestSucceeds ? 0 : 1, archive.Opened);
                Assert.Equal(0, archive.Closed);
                Assert.Same(initial, model.Snapshot.Content);
                map.StyleUri = new("https://maps.example/c.json");
                await ObserveAsync(() => newestSucceeds
                    ? !ReferenceEquals(initial, map.AdapterAcceptedSnapshotForTesting?.Content)
                    : map.LatestStyleEntryFailure is not null);
                var expected = model.Snapshot.Content;
                var expectedFault = map.LatestStyleEntryFailure;
                release.TrySetResult();
                await ObserveAsync(() => map.StyleEntryPendingWorkForTesting == 0);
                Assert.NotNull(expected);
                Assert.Same(expected, model.Snapshot.Content);
                Assert.Same(expectedFault, map.LatestStyleEntryFailure);
                Assert.Equal(newestSucceeds ? 0 : 1, archive.Closed);
                Assert.All(snapshots, snapshot => Assert.NotNull(snapshot.Content));
                if (!newestSucceeds) Assert.Same(initial, expected);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControl_ClearingInactiveStyleUriDoesNotCancelParsedStyle() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var parsedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            const string initial = """{"version":8,"sources":{},"layers":[{"id":"A","type":"background","paint":{"background-color":"#ff0000"}}]}""";
            const string next = """
                {"version":8,"sources":{"v":{"type":"vector","tiles":["https://maps.example/{z}/{x}/{y}"]}},
                "layers":[{"id":"B","type":"fill","source":"v","source-layer":"v","paint":{"fill-color":"#00ff00"}}]}
                """;
            using var http = new HttpClient(new EntryHandler(_ => initial));
            var map = new MapControl { StyleLoadOptions = new() { HttpClient = http } };
            var window = new Window { Width = 100, Height = 80, Content = map };
            map.BeforeStyleEntryPublicationForTesting = uri =>
            {
                if (uri is not null) return Task.CompletedTask;
                parsedReady.TrySetResult();
                return release.Task;
            };
            try
            {
                window.Show();
                map.StyleUri = new("https://maps.example/a.json");
                await ObserveAsync(() => map.AdapterAcceptedSnapshotForTesting?.Content is not null);
                var old = map.AdapterAcceptedSnapshotForTesting!.Content;
                map.SetMapStyle(MapStyle.Parse(next, options: map.StyleLoadOptions));
                await parsedReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                map.StyleUri = null;
                Assert.Same(old, map.AdapterAcceptedSnapshotForTesting.Content);
                release.TrySetResult();
                await ObserveAsync(() => map.StyleEntryPendingWorkForTesting == 0);
                Assert.NotSame(old, map.StyleEntryModelForTesting!.Snapshot.Content);
                await ObserveAsync(() => !ReferenceEquals(old, map.AdapterAcceptedSnapshotForTesting?.Content));
                var accepted = Assert.IsType<MapContent>(map.AdapterAcceptedSnapshotForTesting?.Content);
                Assert.Equal("B", Assert.Single(accepted.Style.Style.Layers).Id);
            }
            finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
        });

    private static async Task ObserveAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private sealed class EntryHandler(Func<Uri, string?> style,
        System.Collections.Concurrent.ConcurrentQueue<string>? requests = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests?.Enqueue(request.RequestUri!.AbsolutePath);
            string? json = request.RequestUri!.AbsolutePath.EndsWith(".json") ? style(request.RequestUri) : null;
            return Task.FromResult(new HttpResponseMessage(json is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(json ?? ""),
            });
        }
    }

    private sealed class CountingArchive : IMapResourceResolver, IAsyncDisposable
    {
        internal int Opened;
        internal int Closed;

        public ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind, HttpRequestMessage request,
            CancellationToken cancellationToken) => ValueTask.FromResult<HttpResponseMessage?>(null);

        public ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind, Uri uri, CancellationToken cancellationToken)
        {
            if (UseFile) return ValueTask.FromResult<MapRangeSource?>(null);
            var bytes = Bytes();
            Interlocked.Increment(ref Opened);
            return ValueTask.FromResult<MapRangeSource?>(new(bytes.Length, (offset, target, _) =>
            {
                bytes.AsMemory((int)offset, target.Length).CopyTo(target);
                return ValueTask.FromResult(target.Length);
            }, this));
        }

        internal bool UseFile { get; init; }

        internal static byte[] Bytes()
        {
            byte[] bytes = new byte[512];
            "PMTiles"u8.CopyTo(bytes);
            bytes[7] = 3;
            Write(8, 127); Write(16, 5); Write(24, 132); Write(32, 2);
            Write(40, 134); Write(56, 134); Write(64, 2); Write(72, 1); Write(80, 1); Write(88, 1);
            bytes[96] = bytes[97] = bytes[98] = bytes[99] = 1;
            new byte[] { 1, 0, 1, 2, 1 }.CopyTo(bytes, 127);
            "{}"u8.CopyTo(bytes.AsSpan(132));
            bytes[134] = 26;
            return bytes;

            void Write(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        }

        public ValueTask DisposeAsync() { Interlocked.Increment(ref Closed); return ValueTask.CompletedTask; }
    }
}
