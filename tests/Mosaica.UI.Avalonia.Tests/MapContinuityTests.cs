using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;
using SkiaSharp;
using Mosaica.Control;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class MapContinuityTests
{
    [Fact]
    public void RuntimeHarnessHasAccessToExactlyFiveDevelopmentAssemblies()
    {
        string[] products = [
            "Control", "Control.Http", "Control.PmTiles", "Core", "Core.Http", "Hosting.Skia", "PmTiles",
            "PmTiles.Http", "PmTiles.Io", "Rendering", "Rendering.Skia", "Style", "Style.Http", "UI.Avalonia",
        ];
        var grants = products.Where(product =>
            System.Reflection.Assembly.Load("Mosaica." + product)
                .GetCustomAttributes(typeof(System.Runtime.CompilerServices.InternalsVisibleToAttribute), false)
                .Cast<System.Runtime.CompilerServices.InternalsVisibleToAttribute>()
                .Any(attribute => string.Equals(attribute.AssemblyName.Split(',')[0].Trim(),
                    "Mosaica.UI.Avalonia.RuntimeHarness", StringComparison.OrdinalIgnoreCase))).ToArray();
        Assert.Equal(new[] { "Control", "Core", "Rendering", "Style", "UI.Avalonia" }, grants);
    }

    [Fact]
    public void M10_OverlayMissingFeatureReturnsBeforeLease()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "src/Mosaica.UI.Avalonia/OverlayDrawOperation.cs"));
        Assert.Contains("if (feature is null) return;", source, StringComparison.Ordinal);
        Assert.Contains("using var lease = feature.Lease();", source, StringComparison.Ordinal);
    }

    [Fact]
    public void M15a_OverlayFeatureLookupUsesTestHookOnlyWhenProvided()
    {
        var source = File.ReadAllText(LocateRepositoryFile(
            "src/Mosaica.UI.Avalonia/OverlayDrawOperation.cs")).ReplaceLineEndings("\n");
        Assert.Contains(
            "var feature = featureLookup is null\n                ? context.TryGetFeature<ISkiaSharpApiLeaseFeature>()\n                : featureLookup(context);",
            source,
            StringComparison.Ordinal);
    }
    [Fact]
    public Task A6_ProductionRefreshRetainsOldAcceptedFrameUntilNewFrameCompletes() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var source = new RecordingMvtTileSource(maxZoom: 14, payload: CreateFullTileMvt("land"));
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://example.test/{z}/{x}/{y}.pbf\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":{\"stops\":[[2,\"#8132c8\"],[4,\"#f97316\"]]},\"fill-opacity\":1}}]}"u8,
                new StyleBaseLocation("file:///continuity.json"));
            var control = new MapControl();
            var window = new Window { Content = control, Width = 480, Height = 320 };
            window.Show();
            await using var model = new MapModel(control.CreatePresentationAdapterForTesting(),
                new MapCamera(new LngLat(135, 35), 2), new MapViewport(480, 320, 1));
            var declaration = new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
                AttributionDeclaration.NotRequired("test"));
            var presentations = new List<FrameColorSignature>();
            try
            {
                model.SetContent(new MapContent(
                    [MapSourceBinding.CreateCaller(source, context.Style, "source", "land",
                        AttributionResourceOriginKind.Caller, [declaration])],
                    MapStyleBinding.Create(context.Style, [declaration]),
                    new StyleRuntimeBinding(context, new RecordingAssetResolver()), [], AttributionPolicy.RequireResolved));
                await model.StartAsync();

                // (a) Before refresh: the accepted old pixel and the old
                // public snapshot must be observed together.
                var oldSeen = false;
                ulong oldRevision = 0;
                double oldZoom = 0;
                LngLat oldCenter = default;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    using var frame = await CaptureWindowCheckpointAsync(window);
                    var signature = ClassifyContinuityFrame(frame);
                    if (signature == FrameColorSignature.Old)
                    {
                        presentations.Add(signature);
                        oldRevision = model.Snapshot.Revision;
                        oldZoom = model.Snapshot.Camera.Zoom;
                        oldCenter = model.Snapshot.Camera.Center;
                        oldSeen = true;
                        break;
                    }

                    await Task.Delay(20);
                }

                Assert.True(oldSeen, "checkpoint (a) did not present the old basemap pixel");
                Assert.Equal(oldRevision, model.Snapshot.Revision);
                Assert.Equal(oldZoom, model.Snapshot.Camera.Zoom);
                Assert.Equal(oldCenter, model.Snapshot.Camera.Center);

                source.BlockNextFetch();
                model.SetCamera(new MapCamera(new LngLat(135.5, 35), 4));
                await source.FetchBlockedForTesting.WaitAsync(TimeSpan.FromSeconds(10));
                var requestedRevision = model.Snapshot.Revision;
                Assert.True(requestedRevision > oldRevision);
                Assert.Equal(4, model.Snapshot.Camera.Zoom);

                // (b) The worker is waiting on the source barrier.  Snapshot
                // is already new, while the compositor framebuffer is old.
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, model.Snapshot.Revision);
                Assert.Equal(4, model.Snapshot.Camera.Zoom);

                // (c) Ask the production adapter state machine to evaluate an
                // old-generation admission.  It must reject it without
                // replacing the retained compositor frame.
                Assert.True(control.RejectStaleAdapterFrameForTesting());
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, model.Snapshot.Revision);
                Assert.Equal(4, model.Snapshot.Camera.Zoom);

                // (d) Immediately before admitting the new frame, the same
                // old framebuffer must still be visible.
                using (var frame = await CaptureWindowCheckpointAsync(window))
                {
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    Assert.Equal(FrameColorSignature.Old, signature);
                }
                Assert.Equal(requestedRevision, model.Snapshot.Revision);
                Assert.Equal(4, model.Snapshot.Camera.Zoom);

                source.ReleaseFetches();
                // (e) Once the worker completes and the new frame is admitted,
                // the requested snapshot remains stable and the new pixel is
                // visible.  Every intermediate capture is also checked to be
                // exactly old or new; blank/intermediate images fail here.
                var acceptedNew = false;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    using var frame = await CaptureWindowCheckpointAsync(window);
                    var signature = ClassifyContinuityFrame(frame);
                    presentations.Add(signature);
                    if (signature == FrameColorSignature.New)
                    {
                        acceptedNew = true;
                        break;
                    }
                    Assert.Equal(FrameColorSignature.Old, signature);
                    await Task.Delay(10);
                }
                Assert.True(acceptedNew);
                Assert.Equal(requestedRevision, model.Snapshot.Revision);
                Assert.Equal(4, model.Snapshot.Camera.Zoom);
                Assert.All(presentations, signature =>
                    Assert.True(signature is FrameColorSignature.Old or FrameColorSignature.New));
            }
            finally
            {
                source.ReleaseFetches();
                window.Close();
            }
        });
    private static bool ContainsOpaqueColor(SKBitmap bitmap, SKColor expected)
    {
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            if (bitmap.GetPixel(x, y) == expected) return true;
        }

        return false;
    }

    private static async Task<SKBitmap> CaptureWindowCheckpointAsync(Window window)
    {
        // A dispatcher fence followed by a compositor tick makes the
        // checkpoint deterministic without dirtying the visual or forcing a
        // fresh surface/replay of a retained operation.
        await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
        await Task.Delay(10);
        using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
        Assert.NotNull(frame);
        var scale = window.RenderScaling;
        Assert.Equal(checked((int)Math.Round(window.ClientSize.Width * scale)), frame!.PixelSize.Width);
        Assert.Equal(checked((int)Math.Round(window.ClientSize.Height * scale)), frame.PixelSize.Height);
        return DecodeBitmap(frame);
    }

    private static SKBitmap DecodeBitmap(WriteableBitmap frame)
    {
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return SKBitmap.Decode(stream)
            ?? throw new InvalidDataException("Headless window frame did not decode as PNG.");
    }

    private enum FrameColorSignature
    {
        Old,
        New,
        Invalid,
    }

    private static FrameColorSignature ClassifyContinuityFrame(SKBitmap bitmap)
    {
        var hasOld = ContainsOpaqueColor(bitmap, new SKColor(129, 50, 200, 255));
        var hasNew = ContainsOpaqueColor(bitmap, new SKColor(249, 115, 22, 255));
        if (!hasOld && !hasNew)
        {
            var nearOld = ContainsOpaqueColor(bitmap, new SKColor(129, 50, 200, 254));
            var nearNew = ContainsOpaqueColor(bitmap, new SKColor(249, 115, 22, 254));
            hasOld = nearOld;
            hasNew = nearNew;
        }
        return (hasOld, hasNew) switch
        {
            (true, false) => FrameColorSignature.Old,
            (false, true) => FrameColorSignature.New,
            _ => FrameColorSignature.Invalid,
        };
    }

    private static byte[] CreateFullTileMvt(string layerName)
    {
        var geometry = new uint[]
        {
            MvtCommand(1, 1), MvtZigZag(1), MvtZigZag(1),
            MvtCommand(2, 3), MvtZigZag(510), MvtZigZag(0),
            MvtZigZag(0), MvtZigZag(510), MvtZigZag(-510), MvtZigZag(0),
            MvtCommand(7, 1),
        };
        var packed = new List<byte>();
        foreach (var value in geometry) WriteMvtVarint(packed, value);
        var feature = new List<byte>();
        WriteMvtTag(feature, 3, 0);
        WriteMvtVarint(feature, 3);
        WriteMvtTag(feature, 4, 2);
        WriteMvtBytes(feature, packed.ToArray());
        var layer = new List<byte>();
        WriteMvtTag(layer, 1, 2);
        WriteMvtBytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        WriteMvtTag(layer, 2, 2);
        WriteMvtBytes(layer, feature.ToArray());
        WriteMvtTag(layer, 5, 0);
        WriteMvtVarint(layer, 512);
        WriteMvtTag(layer, 15, 0);
        WriteMvtVarint(layer, 2);
        var tile = new List<byte>();
        WriteMvtTag(tile, 3, 2);
        WriteMvtBytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static uint MvtCommand(uint id, uint count) => (count << 3) | id;
    private static uint MvtZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void WriteMvtTag(List<byte> output, int field, int wireType) =>
        WriteMvtVarint(output, (uint)((field << 3) | wireType));
    private static void WriteMvtBytes(List<byte> output, byte[] value)
    {
        WriteMvtVarint(output, (uint)value.Length);
        output.AddRange(value);
    }
    private static void WriteMvtVarint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }
        output.Add((byte)value);
    }
    private sealed class RecordingMvtTileSource : IMvtTileSource
    {
        private readonly object _gate = new();
        private TaskCompletionSource? _fetchBlocked;
        private TaskCompletionSource? _fetchRelease;
        private readonly byte[]? _payload;

        internal RecordingMvtTileSource(int maxZoom, byte[]? payload = null)
        {
            _payload = payload;
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                new TilePyramidSpec(0, maxZoom, wrapX: false));
        }

        internal MvtTileSourceDescriptor Descriptor { get; }

        MvtTileSourceDescriptor IMvtTileSource.Descriptor => Descriptor;

        internal Task FetchBlockedForTesting
        {
            get
            {
                lock (_gate) return _fetchBlocked?.Task
                    ?? throw new InvalidOperationException("No fetch barrier is armed.");
            }
        }

        internal void BlockNextFetch()
        {
            lock (_gate)
            {
                if (_fetchRelease is not null) throw new InvalidOperationException("A fetch barrier is already armed.");
                _fetchBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _fetchRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal void ReleaseFetches()
        {
            TaskCompletionSource? release;
            lock (_gate)
            {
                release = _fetchRelease;
                _fetchRelease = null;
                _fetchBlocked = null;
            }
            release?.TrySetResult();
        }

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? release = null;
            lock (_gate)
            {
                if (_fetchRelease is not null)
                {
                    _fetchBlocked!.TrySetResult();
                    release = _fetchRelease.Task;
                }
            }
            if (release is not null) await release.WaitAsync(cancellationToken);
            return _payload is null
                ? MvtFetchResult.FromNoData(tile, NoDataReason.Empty)
                : MvtFetchResult.FromData(tile, _payload);
        }
    }

    private sealed class RecordingAssetResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());
    }
    private static string LocateRepositoryFile(string relativePath)
    {
        var directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            var candidate = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new FileNotFoundException(relativePath);
    }
}
