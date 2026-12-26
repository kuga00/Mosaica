using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapStyleEntryTests
{
    private const string ArchiveKey = "pmtiles://https://maps.example/archive.pmtiles";
    private static readonly byte[] Tile = [26, 0];
    private static readonly Uri Base = new("https://maps.example/a/style.json");
    private static readonly Uri OtherOrigin = new("https://other.example/next.json");

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StyleEntry_DrawsMapLibrePaddedGlyphs()
    {
        const string glyphPath = "/glyphs/NotoSansJP-Regular/0-255.pbf";
        const string json = """
            {"version":8,"glyphs":"/glyphs/{fontstack}/{range}.pbf",
            "sources":{"v":{"type":"vector","minzoom":0,"maxzoom":0,"tiles":["https://maps.example/tiles/{z}/{x}/{y}"]}},
            "layers":[{"id":"label","type":"symbol","source":"v","source-layer":"points",
            "layout":{"text-field":"A","text-font":["NotoSansJP-Regular"],"text-size":24},
            "paint":{"text-color":"#00ff00"}}]}
            """;
        var point = Proto((3, 0, [1]), (4, 2, [9, .. Varint(512), .. Varint(512)]));
        var layer = Proto((1, 2, "points"u8.ToArray()), (2, 2, point), (5, 0, Varint(512).ToArray()), (15, 0, [2]));
        var tile = Proto((3, 2, layer));

        // The PBF metrics exclude the 3px border; its SDF bitmap includes it on each side.
        const int width = 8, height = 10, border = 3, stride = width + 2 * border;
        var bitmap = new byte[stride * (height + 2 * border)];
        for (int y = 0; y < height; y++) bitmap.AsSpan((y + border) * stride + border, width).Fill(255);
        var glyph = Proto((1, 0, [65]), (2, 2, bitmap), (3, 0, [width]), (4, 0, [height]), (6, 0, [20]), (7, 0, [width]));
        var stack = Proto((1, 2, "NotoSansJP-Regular"u8.ToArray()), (2, 2, "0-255"u8.ToArray()), (3, 2, glyph));
        var pbf = Proto((1, 2, stack));
        var http = new HttpFake((request, _) => ValueTask.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/a/style.json" => Json(request, json),
            glyphPath => Reply(request, pbf),
            "/tiles/0/0/0" => Reply(request, tile),
            _ => Reply(request, [], HttpStatusCode.NotFound),
        }));
        using var client = new HttpClient(http);
        var style = await MapStyle.LoadAsync(Base, new() { HttpClient = client });
        await using var prepared = await style.BuildContentAsync(default);
        var runtime = prepared.Content.RuntimeBinding;
        var bytes = Assert.IsType<StyleAssetResult.Found>(await runtime.AssetResolver.ResolveAsync(
            runtime.Context.CreateGlyphAssetBindingRequest(["NotoSansJP-Regular"], "0-255"), default));
        new GlyphPbfDecoder().Decode(bytes.Bytes, "0-255", GlyphBitmapLayout.Create(runtime.GlyphPaddingX, runtime.GlyphPaddingY));

        var snapshot = await HeadlessMapRendererCoreTests.SnapshotAsync(prepared.Content, 256, 256);
        int placements = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => placements = frame.LabelPlanForTesting.Placements.Count,
        });
        var image = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));
        Assert.True(image.IsComplete);
        Assert.True(placements > 0, "The padded glyph must reach label placement.");
        using var rendered = Assert.IsType<SKBitmap>(SKBitmap.Decode(image.ImageBytes.ToArray()));
        Assert.Contains(rendered.Pixels, pixel => pixel.Alpha > 0 && pixel.Green > pixel.Red && pixel.Green > pixel.Blue);

        static byte[] Proto(params (uint Field, uint Wire, byte[] Value)[] fields) => fields
            .SelectMany(f => Varint((f.Field << 3) | f.Wire).Concat(f.Wire == 2 ? Varint((uint)f.Value.Length) : []).Concat(f.Value))
            .ToArray();
        static IEnumerable<byte> Varint(uint value)
        {
            while (value >= 128)
            {
                yield return (byte)(value | 0x80);
                value >>= 7;
            }
            yield return (byte)value;
        }
    }

    [Theory]
    [InlineData("range")]
    [InlineData("relativeFile")]
    [InlineData("tileJson")]
    [InlineData("direct")]
    public async Task StyleEntry_SelectsSourceFromDeclaration(string mode)
    {
        using var folder = new FixtureDirectory();
        var archive = Archive();
        File.WriteAllBytes(Path.Combine(folder.Path, "archive.pmtiles"), archive);
        var http = new HttpFake((request, _) => ValueTask.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("archive.pmtiles") ? Range(request, archive)
            : request.RequestUri.AbsolutePath.EndsWith("index.json") ? Json(request, TileJson)
            : Reply(request, Tile)));
        using var client = new HttpClient(http);
        string source = mode switch
        {
            "range" => """ "tiles":["pmtiles://https://maps.example/archive.pmtiles/{z}/{x}/{y}"] """,
            "relativeFile" => """ "url":"pmtiles://./archive.pmtiles" """,
            "tileJson" => """ "url":"./index.json" """,
            _ => """ "tiles":["http://maps.example/tiles/{z}/{x}/{y}"] """,
        };
        Uri basis = mode == "relativeFile" ? new(Path.Combine(folder.Path, "style.json")) : Base;
        await using var prepared = await MapStyle.Parse(Style(source), basis, new() { HttpClient = client }).BuildContentAsync(default);
        Assert.Equal(mode != "relativeFile", prepared.Content.HasNetworkTileSource);
        await ReadTile(prepared);
        if (mode == "range") Assert.All(http.Requests, request => Assert.NotNull(request.Range));
        if (mode == "relativeFile") Assert.Empty(http.Requests);
        if (mode == "tileJson") Assert.Equal(new[] { "/a/index.json", "/tiles/0/0/0" }, http.Requests.Select(r => r.Uri.AbsolutePath));
        if (mode == "direct") Assert.Equal("/tiles/0/0/0", Assert.Single(http.Requests).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData(""" "tiles":["https://t.example/{z}/{x}/{y}","https://b.example/{z}/{x}/{y}"] """, "vector")]
    [InlineData(""" "url":"https://t.example/t.json","tiles":["https://t.example/{z}/{x}/{y}"] """, "vector")]
    [InlineData(""" "url":"ftp://t.example/t.json" """, "vector")]
    [InlineData(""" "url":"http://t.example/t.json" """, "vector")]
    [InlineData(""" "url":"https://t.example/t.json" """, "raster")]
    [InlineData(""" "tiles":["pmtiles://https://t.example/file.pmtiles/{x}/{y}/{z}"] """, "vector")]
    public void StyleEntry_RejectsUnsupportedSourceWithReason(string source, string type)
    {
        var error = Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse(Style(source, type: type), Base));
        var cause = Assert.IsType<StyleCompileException>(error.Cause);
        Assert.Equal(StyleErrorCode.Unsupported, cause.Code);
        Assert.StartsWith("sources.v", cause.JsonPath);
        Assert.False(string.IsNullOrWhiteSpace(cause.Message));
    }

    [Fact]
    public async Task ResourceResolver_AuthenticationReachesEveryHttpPathAndClientIsBorrowed()
    {
        var archive = Archive();
        const string sources = """
            "v":{"type":"vector","url":"https://maps.example/index.json"},
            "archive":{"type":"vector","url":"pmtiles://https://maps.example/archive.pmtiles"}
            """;
        var fake = new HttpFake((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return ValueTask.FromResult(path switch
            {
                "/a/style.json" => Json(request, Style("", customSources: sources, assets: true)),
                "/index.json" => Json(request, TileJson),
                "/archive.pmtiles" => Range(request, archive),
                _ => Reply(request, Tile),
            });
        });
        using var client = new HttpClient(fake);
        client.DefaultRequestHeaders.Add("X-Fixture-Auth", "auth-marker");
        var doc = await MapStyle.LoadAsync(Base, new() { HttpClient = client });
        await using (var prepared = await doc.BuildContentAsync(default))
        {
            foreach (var binding in prepared.Content.Sources)
                Assert.IsType<MvtFetchResult.Data>(await binding.Source.FetchAsync(new TileId(0, 0, 0), default));
            var runtime = prepared.Content.RuntimeBinding;
            Assert.IsType<StyleAssetResult.Found>(await runtime.AssetResolver.ResolveAsync(
                runtime.Context.CreateGlyphAssetBindingRequest(["Font"], "0-255"), default));
            Assert.IsType<StyleAssetResult.Found>(await runtime.AssetResolver.ResolveAsync(
                runtime.Context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX), default));
        }
        foreach (var expected in new[] { "/a/style.json", "/index.json", "/tiles/0/0/0", "/archive.pmtiles", "/a/glyph/Font/0-255.pbf", "/a/sprite.json" })
            Assert.Contains(fake.Requests, r => r.Uri.AbsolutePath == expected);
        Assert.All(fake.Requests, r => Assert.Equal("auth-marker", r.Auth));
        using var after = await client.GetAsync(new Uri(Base, "/still-open"));
        Assert.True(after.IsSuccessStatusCode);
    }

    [Fact]
    public async Task ResourceResolver_UsesOverridesAndDeclinesUnknownKind()
    {
        var archive = Archive();
        var owned = new CountingOwner();
        var resolver = new Resolver
        {
            Fetch = (kind, request, _) => ValueTask.FromResult<HttpResponseMessage?>(kind switch
            {
                MapResourceKind.Tile when request.RequestUri!.Host == "maps.example" => Reply(request, Tile),
                MapResourceKind.Tile when request.RequestUri!.Host == "notfound.example" =>
                    new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => null,
            }),
            Open = (_, _, _) => ValueTask.FromResult<MapRangeSource?>(Reader(archive, owned)),
        };
        var fake = new HttpFake((request, _) => ValueTask.FromResult(Reply(request, Tile)));
        using var client = new HttpClient(fake);
        var options = new MapStyleLoadOptions { HttpClient = client, ResourceResolver = resolver };
        await using (var http = await MapStyle.Parse(Style(""" "tiles":["https://maps.example/{z}/{x}/{y}"] """), Base, options).BuildContentAsync(default))
            await ReadTile(http);
        await using (var range = await MapStyle.Parse(Style(""" "url":"pmtiles://https://maps.example/archive.pmtiles" """), Base, options).BuildContentAsync(default))
            await ReadTile(range);
        await using (var missing = await MapStyle.Parse(Style(""" "tiles":["https://notfound.example/{z}/{x}/{y}"] """), Base, options).BuildContentAsync(default))
            Assert.IsType<MvtFetchResult.NoData>(await missing.Content.Sources[0].Source.FetchAsync(new TileId(0, 0, 0), default));
        Assert.Equal(1, owned.Closed);
        Assert.Empty(fake.Requests);
        var route = new MapResourceRouter(options);
        using var request = new HttpRequestMessage(HttpMethod.Get, Base);
        await Assert.ThrowsAsync<NotSupportedException>(() => route.FetchAsync((MapResourceKind)177, request, Base, default).AsTask());
        using var fallback = await route.FetchAsync(MapResourceKind.Style, request, Base, default);
        Assert.Single(fake.Requests);
    }

    [Theory]
    [InlineData("relative", true)]
    [InlineData("otherOrigin", true)]
    [InlineData("http", false)]
    [InlineData("missingEffective", false)]
    [InlineData("wrongEffective", false)]
    public async Task TileJsonEntry_AuthenticatedRedirectUsesExistingPolicy(string mode, bool succeeds)
    {
        var physical = new Uri("https://physical.example/fixtures/meta.json");
        var logical = new Uri("https://maps.example/a/index.json");
        var fake = new HttpFake((request, _) =>
        {
            if (request.RequestUri == physical)
            {
                var redirect = Reply(request, [], HttpStatusCode.Redirect);
                redirect.Headers.Location = mode switch
                {
                    "otherOrigin" => OtherOrigin,
                    "http" => new Uri("http://other.example/next.json"),
                    _ => new Uri("next.json", UriKind.Relative),
                };
                if (mode == "missingEffective") redirect.RequestMessage = null;
                if (mode == "wrongEffective") redirect.RequestMessage = new HttpRequestMessage(HttpMethod.Get, logical);
                return ValueTask.FromResult(redirect);
            }
            return ValueTask.FromResult(Json(request, TileJson));
        }, authHost: physical.Host);
        using var client = new HttpClient(fake);
        var style = MapStyle.Parse(Style(""" "url":"index.json" """), Base, new()
        {
            HttpClient = client, MapResourceUri = key => key == logical.AbsoluteUri ? physical : null,
        });
        if (succeeds)
        {
            await using var prepared = await style.BuildContentAsync(default);
            Assert.Equal(mode == "otherOrigin" ? OtherOrigin : new Uri(logical, "next.json"), fake.Requests.Last().Uri);
            Assert.Null(fake.Requests.Last().Auth);
        }
        else
        {
            var fail = await Assert.ThrowsAsync<MapStylePreparationFailure>(() => style.BuildContentAsync(default).AsTask());
            Assert.Equal("v", fail.SourceId);
            Assert.IsAssignableFrom<HttpRequestException>(fail.InnerException);
            Assert.Single(fake.Requests);
        }
        Assert.Equal("auth-marker", fake.Requests.First().Auth);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StyleEntry_ResolvesRelativeUriBeforeMapping(bool mapped)
    {
        using var directory = new FixtureDirectory();
        var file = new Uri(Path.Combine(directory.Path, "cached.json"));
        var styleJson = Style(""" "tiles":["./tiles/{z}/{x}/{y}"] """);
        File.WriteAllText(file.LocalPath, styleJson);
        var keys = new List<string>();
        var resolver = new Resolver
        {
            Fetch = (kind, request, _) =>
                ValueTask.FromResult<HttpResponseMessage?>(kind == MapResourceKind.Style && !mapped
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(styleJson) }
                    : kind == MapResourceKind.Tile ? Reply(request, Tile) : null),
        };
        var options = new MapStyleLoadOptions
        {
            MapResourceUri = key =>
            {
                keys.Add(key);
                return mapped && key == Base.AbsoluteUri ? file : null;
            },
            ResourceResolver = resolver,
        };
        await using var content = await (await MapStyle.LoadAsync(Base, options)).BuildContentAsync(default);
        await ReadTile(content);
        Assert.Equal(new[] { Base.AbsoluteUri, "https://maps.example/a/tiles/0/0/0" }, keys);
        Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse(styleJson));
        Assert.NotNull(MapStyle.Parse(Style(""" "tiles":["https://maps.example/{z}/{x}/{y}"] """)));
    }

    [Fact]
    public async Task PmTilesEntry_UsesRangesAndSkipsOriginalHttpWhenMapped()
    {
        using var folder = new FixtureDirectory();
        var archive = Archive();
        var archiveUri = new Uri(Path.Combine(folder.Path, "archive.pmtiles"));
        File.WriteAllBytes(archiveUri.LocalPath, archive);
        var fake = new HttpFake((request, _) => ValueTask.FromResult(Range(request, archive)));
        using var client = new HttpClient(fake);
        const string source = """ "tiles":["pmtiles://https://maps.example/archive.pmtiles/{z}/{x}/{y}"] """;
        await using (var remote = await MapStyle.Parse(Style(source), Base, new() { HttpClient = client }).BuildContentAsync(default))
            await ReadTile(remote);
        Assert.NotEmpty(fake.Requests);
        Assert.All(fake.Requests, request => Assert.NotNull(request.Range));
        Assert.Contains(fake.Requests, r => r.Range!.From >= 65536);
        Assert.DoesNotContain(fake.Requests, r => r.Range!.From <= 50000 && r.Range.To >= 50000);
        var count = fake.Requests.Count;
        await using (var mapped = await MapStyle.Parse(Style(source), Base,
            new() { HttpClient = client, MapResourceUri = key => key == ArchiveKey ? archiveUri : null }).BuildContentAsync(default))
            await ReadTile(mapped);
        Assert.Equal(count, fake.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StyleEntry_PreservesStyleAndArchiveAttribution(bool fromStyle)
    {
        const string gsi = "国土地理院最適化ベクトルタイル(標準地図風スタイル)";
        const string license = "https://maps.example/license";
        string fields = """ "url":"pmtiles://https://maps.example/archive.pmtiles" """;
        if (fromStyle) fields += ",\"attribution\":" + System.Text.Json.JsonSerializer.Serialize(gsi);
        var archive = Archive(fromStyle ? "{}" :
            """{"attribution":"<a href=\"https://maps.example/license\">Fixture archive</a>"}""");
        var options = new MapStyleLoadOptions
        {
            ResourceResolver = new Resolver { Open = (_, _, _) => ValueTask.FromResult<MapRangeSource?>(Reader(archive, new CountingOwner())) },
        };
        await using var prepared = await MapStyle.Parse(Style(fields), Base, options).BuildContentAsync(default);
        var snapshot = await HeadlessMapRendererCoreTests.SnapshotAsync(
            prepared.Content, 256, 256, camera: new MapCamera(new LngLat(139.767, 35.681), 14));
        var entry = Assert.Single(snapshot.Attribution.Entries);
        Assert.Equal("v", entry.ProviderId);
        Assert.Equal(fromStyle ? gsi : "Fixture archive", entry.DisplayText);
        if (fromStyle) Assert.Empty(entry.Links);
        else
        {
            var link = Assert.Single(entry.Links);
            Assert.Equal("Fixture archive", link.Label);
            Assert.Equal(license, link.Uri.AbsoluteUri);
        }
    }

    [Fact]
    public async Task StyleEntry_ReadsOriginalOsmCreditAndKeepsTheSupplementSeparate()
    {
        const string original = """Date 2026/08/06 / <a href="https://openstreetmap.org">&copy OpenStreetMap contributors</a>""";
        const string fields = """ "url":"pmtiles://./japan-20260806.pmtiles" """;
        var json = Style(fields + ",\"attribution\":" + System.Text.Json.JsonSerializer.Serialize(original))
            .Replace("\"v\"", "\"openmaptiles\"", StringComparison.Ordinal);
        var archive = Archive("{}");
        var resolver = new Resolver { Open = (_, _, _) => ValueTask.FromResult<MapRangeSource?>(Reader(archive, new CountingOwner())) };
        var address = new Uri("https://maps.example/credit");
        var custom = new MapCustomAttribution { Text = "Extra credit", Link = address };
        var camera = new MapCamera(new LngLat(139.767, 35.681), 14);

        await using var auto = await MapStyle.Parse(json, Base, new() { ResourceResolver = resolver }).BuildContentAsync(default);
        var ordinary = (await HeadlessMapRendererCoreTests.SnapshotAsync(auto.Content, 256, 256, camera: camera)).Attribution;
        var credit = Assert.Single(ordinary.Entries);
        Assert.Equal("openmaptiles", credit.ProviderId);
        Assert.Equal("Date 2026/08/06 / © OpenStreetMap contributors", credit.DisplayText);
        var link = Assert.Single(credit.Links);
        Assert.Equal("© OpenStreetMap contributors", link.Label);
        Assert.Equal("https://openstreetmap.org", link.Uri.OriginalString);
        Assert.Null(ordinary.SupplementalEntry);

        var options = new MapStyleLoadOptions { ResourceResolver = resolver, CustomAttribution = custom };
        var style = MapStyle.Parse(json, Base, options);
        custom.Text = "Changed after parse";
        await using var added = await style.BuildContentAsync(default);
        var both = (await HeadlessMapRendererCoreTests.SnapshotAsync(added.Content, 256, 256, camera: camera)).Attribution;
        Assert.Equal(credit, Assert.Single(both.Entries));
        var supplemental = Assert.IsType<AttributionEntry>(both.SupplementalEntry);
        Assert.Equal("Extra credit", supplemental.DisplayText);
        Assert.Equal(address, Assert.Single(supplemental.Links).Uri);

        await using var empty = await MapStyle.Parse(Style(fields), Base, options).BuildContentAsync(default);
        var without = (await HeadlessMapRendererCoreTests.SnapshotAsync(empty.Content, 256, 256, camera: camera)).Attribution;
        Assert.Empty(without.Entries);
        Assert.NotNull(without.SupplementalEntry);
        var gap = Assert.Single(without.SourceGaps);
        Assert.Equal(("v", AttributionSourceGapReason.Missing), (gap.SourceId, gap.Reason));
    }

    [Theory]
    [InlineData("http://maps.example/credit")]
    [InlineData("/relative-credit")]
    public async Task StyleEntry_RejectsAnInvalidSupplementBeforeFetching(string link)
    {
        var calls = 0;
        var resolver = new Resolver
        {
            Fetch = (_, req, _) => { calls++; return ValueTask.FromResult<HttpResponseMessage?>(Json(req, "{}")); },
        };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MapStyle.LoadAsync(Base,
            new() { ResourceResolver = resolver, CustomAttribution = new() { Text = "Credit", Link = new Uri(link, UriKind.RelativeOrAbsolute) } })
            .AsTask());
        Assert.Contains("CustomAttribution.Link", error.Message);
        Assert.Contains("HTTPS", error.Message);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MapStyle_RejectsOversizeStyleAndDisposesResponse(bool declaredLength, bool customResolver)
    {
        using var content = new OversizeContent(declaredLength);
        ValueTask<HttpResponseMessage> Respond(HttpRequestMessage req, CancellationToken _) =>
            ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = content });
        using var http = new HttpClient(new HttpFake(Respond));
        var options = new MapStyleLoadOptions
        {
            HttpClient = http,
            ResourceResolver = customResolver ? new Resolver { Fetch = async (_, req, token) => await Respond(req, token) } : null,
        };

        var failure = await Assert.ThrowsAsync<MapStyleLoadException>(() => MapStyle.LoadAsync(Base, options).AsTask());
        Assert.Equal("The map style could not be read.", failure.Message);
        Assert.Equal(declaredLength ? 0 : MapStyle.MaxStyleBytes + 1, content.BytesAttempted);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task MapStyle_CancellationWhileCopyingDisposesResponse()
    {
        using var cancel = new CancellationTokenSource();
        using var content = new OversizeContent(false, cancel.Cancel);
        using var http = new HttpClient(new HttpFake((req, _) => ValueTask.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = content })));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MapStyle.LoadAsync(Base, new() { HttpClient = http }, cancel.Token).AsTask());
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task MapStyle_RejectsOversizeFileAndReleasesTheHandle()
    {
        using var folder = new FixtureDirectory();
        string path = Path.Combine(folder.Path, "oversize.json");
        using (var stream = File.Create(path)) stream.SetLength(MapStyle.MaxStyleBytes + 1L);

        var failure = await Assert.ThrowsAsync<MapStyleLoadException>(() => MapStyle.LoadFileAsync(path).AsTask());
        Assert.Equal("The map style could not be read.", failure.Message);
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(MapStyle.MaxStyleBytes + 1L, exclusive.Length);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StyleEntry_CancellationAndReplacementReleaseOwnedResources()
    {
        var owner = new CountingOwner();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new Resolver { Open = (_, _, _) => ValueTask.FromResult<MapRangeSource?>(Reader(Archive(), owner)) };
        await using var previous = await MapStyle.Parse(Style(""" "url":"pmtiles://https://maps.example/archive.pmtiles" """), Base,
            new() { ResourceResolver = resolver }).BuildContentAsync(default);
        await using var next = await MapStyle.Parse(Style(""" "tiles":["http://maps.example/{z}/{x}/{y}"] """), Base,
            new() { ResourceResolver = new Resolver { Fetch = (_, req, _) => ValueTask.FromResult<HttpResponseMessage?>(Reply(req, Tile)) } })
            .BuildContentAsync(default);
        var view = new ViewportSnapshot(new CameraState(default, 0, 0, Insets.Zero), new ViewportMetrics(new SizeD(64, 64), 1));
        await using var session = new MultiSourceMapSession(view, new SkiaTileRenderer());
        Assign(previous);
        session.Start();
        int retirements = 0;
        session.RetirementCleanupStartedForTesting = () =>
        {
            if (Interlocked.Increment(ref retirements) != 1) return;
            firstStarted.SetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var first = Task.Run(() =>
            session.SetViewport(new ViewportSnapshot(new CameraState(default, 0, 0, new Insets(1, 0, 0, 0)), view.Metrics)));
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assign(next);
            await previous.DisposeAsync();
            await session.RetirementCompletionForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, owner.Closed);
        }
        finally { release.TrySetResult(); await first; }
        await owner.ClosedOnce.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, owner.Closed);
        void Assign(OwnedMapContent item)
        {
            var content = item.Content;
            session.SetContentWithCorrelation(content.Style.Style, content.RuntimeBinding,
                content.Sources.Select(s => new MultiSourceBranchBinding(
                    new CompositeSourceIdentity(s.ResourceKey.BindingId, s.StyleSourceId), s.Source)).ToArray(), default, item);
        }
    }

    [Fact]
    public async Task StyleEntry_CancelsRangeOpenAndDisposesPartialAssembly()
    {
        var owner = new CountingOwner();
        using var cancel = new CancellationTokenSource();
        var style = MapStyle.Parse(Style("", customSources: """
            "v":{"type":"vector","url":"pmtiles://https://maps.example/ok.pmtiles"},
            "bad":{"type":"vector","url":"pmtiles://https://maps.example/bad.pmtiles"}
            """), Base, new()
        {
            ResourceResolver = new Resolver
            {
                Open = (_, uri, _) =>
                {
                    if (uri.AbsolutePath.EndsWith("bad.pmtiles")) cancel.Cancel();
                    return ValueTask.FromResult<MapRangeSource?>(Reader(Archive(), owner));
                },
            },
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => style.BuildContentAsync(cancel.Token).AsTask());
        Assert.Equal(2, owner.Closed); // Two independent opens returned a lease to the counting fake.
    }

    [Fact]
    public async Task StyleEntry_LaterSourceFailureDisposesTheFirstOpenedSource()
    {
        var owner = new CountingOwner();
        var style = MapStyle.Parse(Style("", customSources: """
            "v":{"type":"vector","url":"pmtiles://https://maps.example/ok.pmtiles"},
            "bad":{"type":"vector","url":"pmtiles://https://maps.example/bad.pmtiles"}
            """), Base, new()
        {
            ResourceResolver = new Resolver
            {
                Open = (_, uri, _) => uri.AbsolutePath.EndsWith("/bad.pmtiles", StringComparison.Ordinal)
                    ? throw new IOException("Could not open the second source.")
                    : ValueTask.FromResult<MapRangeSource?>(Reader(Archive(), owner)),
            },
        });
        var failure = await Assert.ThrowsAsync<MapStylePreparationFailure>(() => style.BuildContentAsync(default).AsTask());
        Assert.Equal("bad", failure.SourceId);
        Assert.Equal(1, owner.Closed);
    }

    [Fact]
    public async Task MapStyle_NewEntryReportsOneLoadException()
    {
        const string uriMarker = "uri-secret-sentinel";
        const string authMarker = "auth-secret-sentinel";
        var uri = new Uri($"https://{uriMarker}@{uriMarker}.example/{uriMarker}?value={uriMarker}");
        using var client = new HttpClient(new HttpFake((_, _) => throw new HttpRequestException(authMarker,
            new IOException(uriMarker))));
        var io = await Assert.ThrowsAsync<MapStyleLoadException>(() =>
            MapStyle.LoadAsync(uri, new() { HttpClient = client }).AsTask());
        foreach (var exposed in new[] { io.Message, io.StyleUri?.ToString() ?? "", io.ToString() })
        {
            Assert.DoesNotContain(uriMarker, exposed);
            Assert.DoesNotContain(authMarker, exposed);
        }
        Assert.Null(io.InnerException);
        var parse = Assert.Throws<MapStyleLoadException>(() => MapStyle.Parse("""{"version":1,"sources":{},"layers":[]}""", uri));
        Assert.Equal("version", parse.JsonPath);
        Assert.Null(parse.InnerException);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MapStyle.LoadAsync(uri, cancellationToken: new CancellationToken(true)).AsTask());
    }

    [Theory]
    [InlineData("{", MapLoadProblem.InvalidContent)]
    [InlineData("""{"version":7,"sources":{},"layers":[]}""", MapLoadProblem.UnsupportedStyleVersion)]
    [InlineData("""{"version":8.5,"sources":{},"layers":[]}""", MapLoadProblem.InvalidStyle)]
    [InlineData("""{"version":8,"sources":{}}""", MapLoadProblem.InvalidStyle)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"raster"}},"layers":[]}""", MapLoadProblem.UnsupportedSourceType)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector","tiles":["https://private.example/private-path/{z}/{x}/{y}","tile"]}},"layers":[]}""", MapLoadProblem.MultipleTileUrls)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector","url":"http://private.example/private-path"}},"layers":[]}""", MapLoadProblem.InsecureTileJsonUrl)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector","url":"http://private.example/private-path#fragment"}},"layers":[]}""", MapLoadProblem.Unspecified)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector","url":"http://private.example/private-path","tiles":["one","two"]}},"layers":[]}""", MapLoadProblem.Unspecified)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector","url":"ftp://private.example/private-path"}},"layers":[]}""", MapLoadProblem.Unspecified)]
    [InlineData("""{"version":8,"sources":{"private-source":{"type":"vector"}},"layers":[]}""", MapLoadProblem.Unspecified)]
    public void MapStyle_ParseReportsASafeProblem(string style, MapLoadProblem problem)
    {
        var failure = Assert.Throws<MapStyleLoadException>(() =>
            MapStyle.Parse(style, new Uri("https://private.example/private-path")));
        AssertSafeProblem(failure, problem);
    }

    [Theory]
    [InlineData(400, MapLoadProblem.Unspecified)]
    [InlineData(401, MapLoadProblem.AccessDenied)]
    [InlineData(403, MapLoadProblem.AccessDenied)]
    [InlineData(404, MapLoadProblem.NotFound)]
    [InlineData(408, MapLoadProblem.Unavailable)]
    [InlineData(410, MapLoadProblem.NotFound)]
    [InlineData(429, MapLoadProblem.Unavailable)]
    [InlineData(503, MapLoadProblem.Unavailable)]
    public async Task MapStyle_LoadReportsASafeHttpProblem(int status, MapLoadProblem problem)
    {
        var uri = new Uri("https://private.example/private-path");
        using var client = new HttpClient(new HttpFake((_, _) => ValueTask.FromResult(
            new HttpResponseMessage((HttpStatusCode)status)
            {
                ReasonPhrase = "private-body",
                Content = new StringContent("private-body"),
            })));
        var failure = await Assert.ThrowsAsync<MapStyleLoadException>(() =>
            MapStyle.LoadAsync(uri, new() { HttpClient = client }).AsTask());
        AssertSafeProblem(failure, problem);
    }

    private static void AssertSafeProblem(MapStyleLoadException failure, MapLoadProblem problem)
    {
        Assert.Equal(problem, failure.Problem);
        foreach (var text in new[] { failure.Message, failure.ToString() })
        {
            Assert.DoesNotContain("private.example", text);
            Assert.DoesNotContain("private-path", text);
            Assert.DoesNotContain("private-body", text);
            Assert.DoesNotContain("private-source", text);
        }
        Assert.Null(failure.InnerException);
        Assert.Empty(failure.Data);
        Assert.Equal(new Uri("https://redacted.invalid/"), failure.StyleUri);
    }

    private const string TileJson = """{"tiles":["https://maps.example/tiles/{z}/{x}/{y}"],"attribution":"Fixture"}""";
    private static string Style(string fields, string type = "vector", bool assets = false, string? customSources = null) =>
        "{\"version\":8,\"sources\":{" + (customSources ?? ("\"v\":{\"type\":\"" + type + "\"," + fields + "}")) + "}," +
        (assets ? """ "glyphs":"./glyph/{fontstack}/{range}.pbf","sprite":"./sprite", """ : "") +
        """ "layers":[{"id":"base","type":"fill","source":"v","source-layer":"demo","paint":{"fill-color":"#ff0000"}}]} """;

    private static async Task ReadTile(OwnedMapContent prepared)
    {
        var source = Assert.Single(prepared.Content.Sources).Source;
        var tile = Assert.IsType<MvtFetchResult.Data>(await source.FetchAsync(new TileId(0, 0, 0), default));
        Assert.Equal(Tile, tile.Payload);
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, byte[] content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { RequestMessage = request, Content = new ByteArrayContent(content) };
    private static HttpResponseMessage Json(HttpRequestMessage request, string value) => Reply(request, System.Text.Encoding.UTF8.GetBytes(value));
    private static HttpResponseMessage Range(HttpRequestMessage request, byte[] content)
    {
        var item = Assert.Single(Assert.IsType<RangeHeaderValue>(request.Headers.Range).Ranges);
        var start = (int)item.From!.Value;
        var end = (int)Math.Min(item.To!.Value, content.Length - 1);
        var reply = Reply(request, content[start..(end + 1)], HttpStatusCode.PartialContent);
        reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, content.Length);
        return reply;
    }

    private static byte[] Archive(string metadataJson = """{"attribution":"Fixture archive"}""")
    {
        byte[] bytes = new byte[98304];
        "PMTiles"u8.CopyTo(bytes);
        bytes[7] = 3;
        byte[] root = [1, 0, 1, (byte)Tile.Length, 1]; // one z0 directory entry; tile offset is 0 + 1
        byte[] metadata = System.Text.Encoding.UTF8.GetBytes(metadataJson);
        Write(8, 127); Write(16, (ulong)root.Length);
        Write(24, 32780); Write(32, (ulong)metadata.Length);
        Write(40, 65536); Write(56, 65536); Write(64, (ulong)(bytes.Length - 65536));
        Write(72, 1); Write(80, 1); Write(88, 1);
        bytes[96] = bytes[97] = bytes[98] = bytes[99] = 1;
        root.CopyTo(bytes, 127); metadata.CopyTo(bytes, 32780); Tile.CopyTo(bytes, 65536);
        return bytes;
        void Write(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
    }

    private static MapRangeSource Reader(byte[] bytes, IAsyncDisposable owner) => new(bytes.Length,
        (offset, target, _) => { bytes.AsMemory((int)offset, target.Length).CopyTo(target); return ValueTask.FromResult(target.Length); }, owner);

    private sealed class CountingOwner : IAsyncDisposable
    {
        internal int Closed;
        internal readonly TaskCompletionSource ClosedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Closed); ClosedOnce.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private sealed class OversizeContent(bool declaredLength, Action? beforeWrite = null) : HttpContent
    {
        internal int BytesAttempted { get; private set; }
        internal bool Disposed { get; private set; }

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength ? MapStyle.MaxStyleBytes + 1 : 0;
            return declaredLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            beforeWrite?.Invoke();
            byte[] chunk = new byte[64 * 1024];
            while (BytesAttempted < MapStyle.MaxStyleBytes + 1)
            {
                int count = Math.Min(chunk.Length, MapStyle.MaxStyleBytes + 1 - BytesAttempted);
                BytesAttempted += count;
                await stream.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class Resolver : IMapResourceResolver
    {
        internal Func<MapResourceKind, HttpRequestMessage, CancellationToken, ValueTask<HttpResponseMessage?>>? Fetch { get; init; }
        internal Func<MapResourceKind, Uri, CancellationToken, ValueTask<MapRangeSource?>>? Open { get; init; }
        public ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind, HttpRequestMessage request, CancellationToken token) =>
            Fetch?.Invoke(kind, request, token) ?? ValueTask.FromResult<HttpResponseMessage?>(null);
        public ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind, Uri uri, CancellationToken token) =>
            Open?.Invoke(kind, uri, token) ?? ValueTask.FromResult<MapRangeSource?>(null);
    }

    private sealed class HttpFake(Func<HttpRequestMessage, CancellationToken, ValueTask<HttpResponseMessage>> respond,
        string? authHost = null) : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<(Uri Uri, RangeItemHeaderValue? Range, string? Auth)> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == authHost) request.Headers.Add("X-Fixture-Auth", "auth-marker");
            var auth = request.Headers.TryGetValues("X-Fixture-Auth", out var values) ? values.Single() : null;
            Requests.Enqueue((request.RequestUri, request.Headers.Range?.Ranges.SingleOrDefault(), auth));
            return respond(request, token).AsTask();
        }
    }

    private sealed class FixtureDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("mosaica-style-test-").FullName;
        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Path)) File.Delete(file);
            Directory.Delete(Path);
        }
    }
}
