using Avalonia;
using System.Buffers;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Mosaica.Demo.Avalonia;
using Mosaica.UI.Avalonia;
using SkiaSharp;
using System.Collections;
using System.Reflection;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class SampleFixtureTests
{
    [FixtureFact]
    public async Task RealFixtureVerticalSliceReachesReadyPixelsAndTearsDownExactlyOnce()
    {
        var style = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_STYLE");
        var pmTiles = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_PMTILES");
        var source = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_SOURCE_ID");
        var longitude = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_LONGITUDE");
        var latitude = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_LATITUDE");
        var zoom = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_ZOOM");
        var traceDirectory = Path.Combine(
            Path.GetTempPath(),
            "mosaica-label-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(traceDirectory);
        var tracePath = Path.Combine(traceDirectory, "labels.jsonl");

        var args = new[]
        {
            "--style", style!, "--pmtiles", pmTiles!, "--source-id", source!,
            "--longitude", longitude!, "--latitude", latitude!, "--zoom", zoom!,
            "--label-trace", tracePath,
            "--label-trace-layer", "poi_transit",
            "--label-trace-layer", "poi_transit-ja",
        };
        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);

        var requests = new List<Uri>();
        var previousFactory = SampleMapResources.HttpClientFactoryForTesting;
        var previousDisposeOrder = SampleMapResources.DisposeOrderObserverForTesting;
        var disposeOrder = new List<string>();
        SampleMapResources.HttpClientFactoryForTesting = () =>
            new HttpClient(new RecordingHttpMessageHandler(requests), disposeHandler: true);
        SampleMapResources.DisposeOrderObserverForTesting = disposeOrder.Add;

        SampleMapResources? resources = null;
        var beforeCleanup = SampleMapResources.CleanupCountsForTesting;
        try
        {
            resources = await SampleMapResources.ComposeAsync(options!, CancellationToken.None);
            Assert.NotNull(resources.LabelTraceCollectorForTesting);
            Assert.True(resources.LabelTraceFilterActiveForTesting);
            Assert.Equal(
                new[] { "poi_transit", "poi_transit-ja" },
                resources.LabelTraceLayerIdsForTesting);
            Assert.Equal(source, resources.Source.Descriptor.Id);
            Assert.Equal(source, resources.Context.CreateBindingRequest(source!).SourceId);
            Assert.NotEmpty(resources.Style.Layers);
            Assert.Equal(0, resources.DisposeCountForTesting);

            var templateMap = BuildSymbolTemplateMap(resources.Style);
            Assert.Contains("{name}", templateMap.Values);
            Assert.Contains("{name:ja}", templateMap.Values);
            Assert.Contains("{ref}", templateMap.Values);
            await SampleLifecycleTests.RunOnUiThread(async () =>
            {
                var map = new MapControl();
                var window = new Window { Width = 512, Height = 384, Content = map };
                var owner = new SampleCompositionOwner();
                var commitTarget = new MapControlCommitTarget(map);
                owner.Attach(resources!, commitTarget);
                try
                {
                    window.Show();
                    window.Measure(new Size(512, 384));
                    window.Arrange(new Rect(0, 0, 512, 384));
                    await owner.CommitAsync(() =>
                    {
                        resources!.Commit(commitTarget, options!);
                        return Task.CompletedTask;
                    });

                    Assert.True(map.Bounds.Width > 0);
                    Assert.True(map.Bounds.Height > 0);
                    Assert.Equal(options!.Longitude, map.Center.Longitude, precision: 12);
                    Assert.Equal(options.Latitude, map.Center.Latitude, precision: 12);
                    // Camera zoom is owned by MapControl.  The PMTiles native
                    // range only constrains the TileId selected for coverage.
                    Assert.Equal(options.Zoom, map.Zoom, precision: 12);

                    TileVisibilitySnapshot? snapshot = null;
                    for (var attempt = 0; attempt < 240; attempt++)
                    {
                        snapshot = map.TileVisibilitySnapshot;
                        var ready = snapshot?.Entries.Count(static entry =>
                            entry.State is TileVisibilityState.IncludedInDrawPlan
                                or TileVisibilityState.ReadyAwaitingDrawPlan
                                or TileVisibilityState.ReadyButExcludedFromDrawPlan) ?? 0;
                        if (snapshot is { Entries.Count: > 0 } && ready > 0)
                        {
                            break;
                        }

                        await Task.Delay(50);
                    }

                    Assert.NotNull(snapshot);
                    Assert.NotEmpty(snapshot!.Entries);
                    Assert.All(
                        snapshot.Entries,
                        entry => Assert.InRange(
                            entry.Placement.Tile.Z,
                            resources!.Source.Descriptor.Pyramid.MinZoom,
                            resources.Source.Descriptor.Pyramid.MaxZoom));
                    Assert.Contains(snapshot.Entries, static entry =>
                        entry.State is TileVisibilityState.IncludedInDrawPlan
                            or TileVisibilityState.ReadyAwaitingDrawPlan
                            or TileVisibilityState.ReadyButExcludedFromDrawPlan);

                    var observation = default(PreparedVisualObservation);
                    var observationDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                    while (DateTime.UtcNow < observationDeadline)
                    {
                        observation = ObservePrepared(map, snapshot, templateMap);
                        if (observation.HasGeometry
                            && observation.LabelPlacements > 0
                            && observation.HasRepresentativeLabel
                            && observation.IconRequested > 0)
                        {
                            break;
                        }

                        await Task.Delay(100);
                    }

                    Assert.True(observation.WaterFeatures > 0,
                        $"water geometry was not prepared: {observation}");
                    Assert.True(observation.RoadFeatures > 0,
                        $"road geometry was not prepared: {observation}");
                    Assert.True(observation.BuildingFeatures > 0,
                        $"building geometry was not prepared: {observation}");
                    Assert.True(observation.LabelPlacements > 0,
                        $"no label placement reached the frame plan: {observation}");
                    Assert.True(observation.HasRepresentativeLabel,
                        $"none of the viewport's {{name}}/{{name:ja}}/{{ref}} labels reached preparation: {observation}");
                    Assert.True(observation.ReadyGlyphs > 0,
                        $"no glyph used by a prepared label was ready: {observation}");
                    Assert.True(observation.IconRequested > 0,
                        $"no sprite icon reached preparation: {observation}");

                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                    Assert.NotNull(frame);
                    using var bitmap = Decode(frame!);
                    Assert.True(HasVisiblePixel(bitmap),
                        "the fixture frame must not be transparent only");
                }
                finally
                {
                    window.Close();
                    await owner.DisposeAsync();
                    Assert.True(resources!.IsDisposed);
                    Assert.Equal(1, resources.DisposeCountForTesting);
                }
            });

            Assert.Contains(requests, static uri =>
                (uri.Scheme is "http" or "https")
                && uri.AbsolutePath.Contains("/fonts/", StringComparison.Ordinal));
            // IconRequested records that icon-image exists on prepared labels.
            // This viewport's representative feature is missing the evaluated
            // property, so SkipLabel occurs before an atlas intent exists and
            // must not make a sprite HTTP request a fixture prerequisite.
            Assert.Contains(
                "IconSprite/InvalidValue/",
                resources.DiagnosticSink.FormatSummary(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(resources.DiagnosticSink.FormatSummary(),
                "Glyph/InvalidValue");
        }
        finally
        {
            SampleMapResources.HttpClientFactoryForTesting = previousFactory;
            if (resources is not null && !resources.IsDisposed)
            {
                await resources.DisposeAsync();
            }

            SampleMapResources.DisposeOrderObserverForTesting = previousDisposeOrder;

            Assert.Equal(1, resources?.DisposeCountForTesting);
        }

        var afterCleanup = SampleMapResources.CleanupCountsForTesting;
        Assert.Equal(beforeCleanup.Source + 1, afterCleanup.Source);
        Assert.Equal(beforeCleanup.Reader + 1, afterCleanup.Reader);
        Assert.Equal(beforeCleanup.Client + 1, afterCleanup.Client);
        Assert.Equal(0, SampleMapResources.ActiveOwnerCountForTesting);
        Assert.True(File.Exists(tracePath));
        Assert.True(
            disposeOrder.IndexOf("collector-retire") >= 0
            && disposeOrder.IndexOf("writer-dispose") > disposeOrder.IndexOf("collector-retire"),
            string.Join(",", disposeOrder));
        try { Directory.Delete(traceDirectory, recursive: true); }
        catch { }
    }

    [FixtureFact]
    public async Task ResourceDisposePublishesSharedCompletionBeforeCleanupRunner()
    {
        var style = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_STYLE");
        var pmTiles = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_PMTILES");
        var source = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_SOURCE_ID");
        var longitude = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_LONGITUDE");
        var latitude = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_LATITUDE");
        var zoom = Environment.GetEnvironmentVariable("MOSAICA_SAMPLE_ZOOM");
        var traceDirectory = Path.Combine(
            Path.GetTempPath(),
            "mosaica-label-dispose-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(traceDirectory);
        var tracePath = Path.Combine(traceDirectory, "labels.jsonl");
        var args = new[]
        {
            "--style", style!, "--pmtiles", pmTiles!, "--source-id", source!,
            "--longitude", longitude!, "--latitude", latitude!, "--zoom", zoom!,
            "--label-trace", tracePath,
        };
        Assert.True(SampleOptions.TryParse(args, out var options, out var error), error);
        Assert.Null(options!.LabelTraceLayerIds);

        var requests = new List<Uri>();
        var previousFactory = SampleMapResources.HttpClientFactoryForTesting;
        var previousRunner = SampleMapResources.DisposeRunnerObserverForTesting;
        var previousOrder = SampleMapResources.DisposeOrderObserverForTesting;
        var disposeOrder = new List<string>();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var reentrantCompletions = new List<Task>();
        var gateHeldByRunner = false;
        SampleMapResources.HttpClientFactoryForTesting = () =>
            new HttpClient(new RecordingHttpMessageHandler(requests), disposeHandler: true);
        SampleMapResources.DisposeOrderObserverForTesting = disposeOrder.Add;
        SampleMapResources? resources = null;
        try
        {
            resources = await SampleMapResources.ComposeAsync(options!, CancellationToken.None);
            // --label-trace without any --label-trace-layer options preserves
            // the legacy unfiltered collector at the real composition seam.
            Assert.NotNull(resources.LabelTraceCollectorForTesting);
            Assert.False(resources.LabelTraceFilterActiveForTesting);
            Assert.Empty(resources.LabelTraceLayerIdsForTesting);
            SampleMapResources.DisposeRunnerObserverForTesting = () =>
            {
                gateHeldByRunner = resources!.IsDisposeGateHeldForTesting;
                lock (reentrantCompletions)
                {
                    reentrantCompletions.Add(resources!.DisposeAsync().AsTask());
                }

                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            };

            var first = resources.DisposeAsync().AsTask();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var second = resources.DisposeAsync().AsTask();
            var concurrent = Task.Run(() => resources.DisposeAsync().AsTask());
            Assert.Same(first, second);
            release.Set();
            await Task.WhenAll(first, second, concurrent);
            Task[] reentrant;
            lock (reentrantCompletions) reentrant = reentrantCompletions.ToArray();
            Assert.True(reentrant.Length == 1);
            Assert.Same(first, reentrant[0]);
            Assert.False(gateHeldByRunner);
            Assert.True(resources.IsDisposed);
            Assert.Equal(1, resources.DisposeCountForTesting);
            Assert.True(
                disposeOrder.IndexOf("collector-retire") >= 0
                && disposeOrder.IndexOf("writer-dispose") > disposeOrder.IndexOf("collector-retire"),
                string.Join(",", disposeOrder));
        }
        finally
        {
            release.Set();
            SampleMapResources.DisposeRunnerObserverForTesting = previousRunner;
            SampleMapResources.DisposeOrderObserverForTesting = previousOrder;
            SampleMapResources.HttpClientFactoryForTesting = previousFactory;
            if (resources is not null && !resources.IsDisposed)
            {
                await resources.DisposeAsync();
            }

            try { Directory.Delete(traceDirectory, recursive: true); }
            catch { }
        }
    }

    private static SKBitmap Decode(Bitmap frame)
    {
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return SKBitmap.Decode(stream)
            ?? throw new InvalidDataException("Headless Avalonia frame did not decode as PNG.");
    }

    private static bool HasVisiblePixel(SKBitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyDictionary<string, string> BuildSymbolTemplateMap(
        Mosaica.Style.CompiledStyle style)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var symbolProperty = typeof(Mosaica.Style.CompiledLayer).GetProperty(
            "Symbol", BindingFlags.Instance | BindingFlags.NonPublic);
        if (symbolProperty is null)
        {
            return result;
        }

        foreach (var layer in style.Layers)
        {
            var symbol = symbolProperty.GetValue(layer);
            if (symbol is null)
            {
                continue;
            }

            var field = symbol.GetType().GetProperty(
                "TextField", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(symbol);
            var segments = field?.GetType().GetField(
                "_segments", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as IEnumerable;
            if (segments is null)
            {
                continue;
            }

            var template = new System.Text.StringBuilder();
            foreach (var segment in segments)
            {
                var segmentType = segment.GetType();
                var isToken = (bool)segmentType.GetProperty("IsToken")!.GetValue(segment)!;
                var text = (string)segmentType.GetProperty("Text")!.GetValue(segment)!;
                template.Append(isToken ? "{" + text + "}" : text);
            }

            result[layer.Id] = template.ToString();
        }

        return result;
    }

    private static PreparedVisualObservation ObservePrepared(
        MapControl map,
        TileVisibilitySnapshot snapshot,
        IReadOnlyDictionary<string, string> templateMap)
    {
        var controller = typeof(MapControl).GetProperty(
            "Controller", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(map)!;
        var session = controller.GetType().GetField(
            "_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!;
        var runtimeOwner = session.GetType().GetField(
            "_runtimeOwner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var runtime = runtimeOwner.GetType().GetProperty(
            "Runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtimeOwner)!;
        var glyphManager = runtime.GetType().GetField(
            "_glyphManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;
        var tryGetGlyph = glyphManager.GetType().GetMethod(
            "TryGetGlyph", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handle = controller.GetType().GetProperty("CurrentHandle")!.GetValue(controller);
        if (handle is null)
        {
            return default;
        }

        var tryAcquire = handle.GetType().GetMethod("TryAcquire")!;
        var water = 0;
        var roads = 0;
        var buildings = 0;
        var labels = 0;
        var nameLabels = 0;
        var nameJaLabels = 0;
        var refLabels = 0;
        var icons = 0;
        var readyGlyphs = 0;

        foreach (var entry in snapshot.Entries)
        {
            var result = tryAcquire.Invoke(handle, [entry.Placement.Tile]);
            var lease = (IDisposable?)result?.GetType().GetProperty("Lease")?.GetValue(result);
            if (lease is null)
            {
                continue;
            }

            try
            {
                var pin = (IDisposable)lease.GetType().GetMethod(
                    "AcquireDrawPin", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(lease, null)!;
                try
                {
                    var raw = pin.GetType().GetProperty(
                        "Raw", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pin)!;
                    var drawables = (IEnumerable)raw.GetType().GetProperty("TypedDrawables")!.GetValue(raw)!;
                    foreach (var drawable in drawables)
                    {
                        var layer = drawable.GetType().GetProperty("Layer")!.GetValue(drawable)!;
                        var type = (Mosaica.Style.StyleLayerType)layer.GetType().GetProperty("Type")!.GetValue(layer)!;
                        var sourceLayer = (string)layer.GetType().GetProperty("SourceLayer")!.GetValue(layer)!;
                        var featureCount = 0;
                        var batches = (IEnumerable)drawable.GetType().GetProperty("Batches")!.GetValue(drawable)!;
                        foreach (var batch in batches)
                        {
                            var features = (IEnumerable)batch.GetType().GetProperty("Features")!.GetValue(batch)!;
                            foreach (var _ in features) featureCount++;
                        }

                        if (type == Mosaica.Style.StyleLayerType.Fill
                            && string.Equals(sourceLayer, "water", StringComparison.Ordinal))
                        {
                            water += featureCount;
                        }
                        else if (type == Mosaica.Style.StyleLayerType.Line
                            && string.Equals(sourceLayer, "transportation", StringComparison.Ordinal))
                        {
                            roads += featureCount;
                        }
                        else if (type == Mosaica.Style.StyleLayerType.Fill
                            && string.Equals(sourceLayer, "building", StringComparison.Ordinal))
                        {
                            buildings += featureCount;
                        }
                    }

                    var prepared = raw.GetType().GetProperty(
                        "PreparedSymbols", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(raw);
                    if (prepared is null)
                    {
                        continue;
                    }

                    var labelValues = (IEnumerable)prepared.GetType().GetProperty(
                        "Labels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(prepared)!;
                    foreach (var label in labelValues)
                    {
                        var labelType = label.GetType();
                        var text = labelType.GetProperty(
                            "Text", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(label);
                        if (text is not null)
                        {
                            var layer = labelType.GetProperty(
                                "Layer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(label)!;
                            var layerId = (string)layer.GetType().GetProperty("Id")!.GetValue(layer)!;
                            var resolved = (string)text.GetType().GetProperty(
                                "ResolvedText", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(text)!;
                            if (!string.IsNullOrWhiteSpace(resolved))
                            {
                                labels++;
                                if (templateMap.TryGetValue(layerId, out var template))
                                {
                                    if (string.Equals(template, "{name}", StringComparison.Ordinal)) nameLabels++;
                                    if (string.Equals(template, "{name:ja}", StringComparison.Ordinal)) nameJaLabels++;
                                    if (string.Equals(template, "{ref}", StringComparison.Ordinal)) refLabels++;
                                }
                            }

                            var codePoints = (IReadOnlyList<int>)text.GetType().GetProperty(
                                "CodePoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(text)!;
                            var fontStack = (IReadOnlyList<string>)text.GetType().GetProperty(
                                "FontStack", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(text)!;
                            if (codePoints.Count > 0)
                            {
                                var arguments = new object?[] { fontStack, codePoints[0], null };
                                if ((bool)tryGetGlyph.Invoke(glyphManager, arguments)!) readyGlyphs++;
                            }
                        }

                        if ((bool)labelType.GetProperty(
                            "IconRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(label)!)
                        {
                            icons++;
                        }
                    }
                }
                finally
                {
                    pin.Dispose();
                }
            }
            finally
            {
                lease.Dispose();
            }
        }

        var placements = 0;
        var frame = session.GetType().GetMethod("TryAcquireFrame")!.Invoke(session, null);
        if (frame is not null)
        {
            try
            {
                var plan = frame.GetType().GetField(
                    "_labelPlan", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame);
                if (plan is not null)
                {
                    var values = (IEnumerable)plan.GetType().GetProperty("Placements")!.GetValue(plan)!;
                    placements = values.Cast<object>().Count();
                }
            }
            finally
            {
                ((IDisposable)frame).Dispose();
            }
        }

        return new PreparedVisualObservation(
            water,
            roads,
            buildings,
            labels,
            nameLabels,
            nameJaLabels,
            refLabels,
            icons,
            readyGlyphs,
            placements);
    }

    private readonly record struct PreparedVisualObservation(
        int WaterFeatures,
        int RoadFeatures,
        int BuildingFeatures,
        int Labels,
        int NameLabels,
        int NameJaLabels,
        int RefLabels,
        int IconRequested,
        int ReadyGlyphs,
        int LabelPlacements)
    {
        internal bool HasGeometry => WaterFeatures > 0 && RoadFeatures > 0 && BuildingFeatures > 0;

        internal bool HasRepresentativeLabel =>
            NameLabels > 0 || NameJaLabels > 0 || RefLabels > 0;
    }

    private sealed class RecordingHttpMessageHandler : DelegatingHandler
    {
        private readonly IList<Uri> _requests;

        internal RecordingHttpMessageHandler(IList<Uri> requests)
            : base(new HttpClientHandler()) => _requests = requests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_requests)
            {
                _requests.Add(request.RequestUri!);
            }

            var requestUri = request.RequestUri;
            if (requestUri is not null
                && requestUri.AbsolutePath.Contains("/fonts/", StringComparison.Ordinal)
                && requestUri.AbsolutePath.EndsWith(".pbf", StringComparison.OrdinalIgnoreCase))
            {
                var encodedRange = requestUri.Segments[^1].TrimEnd('/');
                var range = Uri.UnescapeDataString(
                    encodedRange[..^".pbf".Length]);
                if (TryParseRange(range, out var start, out var end))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(CreateGlyphPbf(range, start, end)),
                        RequestMessage = request,
                    };
                }
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool TryParseRange(string range, out uint start, out uint end)
    {
        start = 0;
        end = 0;
        var parts = range.Split('-', StringSplitOptions.None);
        return parts.Length == 2
            && uint.TryParse(parts[0], out start)
            && uint.TryParse(parts[1], out end)
            && end >= start
            && end - start <= 255;
    }

    private static byte[] CreateGlyphPbf(string range, uint start, uint end)
    {
        var stack = new ArrayBufferWriter<byte>();
        Field(stack, 1, Encoding.UTF8.GetBytes("deterministic-fixture"));
        Field(stack, 2, Encoding.UTF8.GetBytes(range));
        for (var id = start; id <= end; id++)
        {
            Field(stack, 3, Glyph(id));
        }

        return FieldBytes(1, stack.WrittenSpan.ToArray());
    }

    private static byte[] Glyph(uint id)
    {
        var glyph = new ArrayBufferWriter<byte>();
        Varint(glyph, 8, id);
        Field(glyph, 2, Enumerable.Repeat((byte)255, 49).ToArray());
        Varint(glyph, 24, 1);
        Varint(glyph, 32, 1);
        Varint(glyph, 40, Zig(0));
        Varint(glyph, 48, Zig(1));
        Varint(glyph, 56, 16);
        return glyph.WrittenSpan.ToArray();
    }

    private static byte[] FieldBytes(uint field, byte[] value)
    {
        var writer = new ArrayBufferWriter<byte>();
        Field(writer, field, value);
        return writer.WrittenSpan.ToArray();
    }

    private static void Field(ArrayBufferWriter<byte> writer, uint field, byte[] value)
    {
        Varint(writer, field << 3 | 2, (uint)value.Length);
        writer.Write(value);
    }

    private static void Varint(ArrayBufferWriter<byte> writer, uint tag, ulong value)
    {
        VarintCore(writer, tag);
        VarintCore(writer, value);
    }

    private static void VarintCore(ArrayBufferWriter<byte> writer, ulong value)
    {
        while (value >= 0x80)
        {
            writer.GetSpan(1)[0] = (byte)(value | 0x80);
            writer.Advance(1);
            value >>= 7;
        }

        writer.GetSpan(1)[0] = (byte)value;
        writer.Advance(1);
    }

    private static ulong Zig(int value) => (ulong)((value << 1) ^ (value >> 31));
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class FixtureFactAttribute : FactAttribute
{
    public FixtureFactAttribute()
    {
        var required = new[]
        {
            "MOSAICA_SAMPLE_STYLE",
            "MOSAICA_SAMPLE_PMTILES",
            "MOSAICA_SAMPLE_SOURCE_ID",
            "MOSAICA_SAMPLE_LONGITUDE",
            "MOSAICA_SAMPLE_LATITUDE",
            "MOSAICA_SAMPLE_ZOOM",
        };
        if (required.Any(static name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
        {
            Skip = "Local fixture environment variables are not set.";
        }
    }
}
