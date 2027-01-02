using System.Net;
using System.Net.Http;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed class FixtureTiles(bool immediate = false) : HttpMessageHandler
{
    private const string Json = """
        {
          "version": 8,
          "sources": {
            "fixture": {
              "type": "vector",
              "tiles": ["https://fixture.invalid/{z}/{x}/{y}.pbf"],
              "minzoom": 3,
              "maxzoom": 3,
              "attribution": "Synthetic map"
            }
          },
          "layers": [
            {"id":"water","type":"background","paint":{"background-color":"#e0f1fa"}},
            {"id":"land","type":"fill","source":"fixture","source-layer":"land","paint":{"fill-color":"#359b7c"}},
            {"id":"marker","type":"fill","source":"fixture","source-layer":"marker","paint":{"fill-color":"#d12742"}}
          ]
        }
        """;

    // Two self-contained MVT polygons in a 4096-unit tile: an L shape and a center diamond.
    private static readonly byte[] Tile = Convert.FromHexString("1A270A046C616E64121A18032216099003D2012AB4290000EA1CD31B0000B817DF0D000F28802078021A260A066D61726B6572121718032213098020E01C1AA003A0039F03A0039F039F030F2880207802");

    private const string BackgroundLayer = """{"id":"water","type":"background","paint":{"background-color":"#e0f1fa"}},""";

    internal static MapStyle Style(HttpClient client, bool translucent = false, string? background = "#e0f1fa",
        bool partial = false, string attribution = "Synthetic map", MapCustomAttribution? extra = null)
    {
        var json = background is null ? Json.Replace(BackgroundLayer, "", StringComparison.Ordinal)
            : Json.Replace("#e0f1fa", background, StringComparison.Ordinal);
        if (translucent)
            json = json.Replace("\"background-color\":", "\"background-opacity\":0.5,\"background-color\":", StringComparison.Ordinal);
        json = json.Replace("Synthetic map", attribution, StringComparison.Ordinal);
        if (partial)
            json = json.Replace("\"fixture\": {", "\"ignored\":{\"type\":\"raster\"},\"fixture\": {", StringComparison.Ordinal);
        return MapStyle.Parse(json, new Uri("https://fixture.invalid/style.json"), new MapStyleLoadOptions { HttpClient = client, CustomAttribution = extra });
    }

    internal static void WriteArchive(string path)
    {
        byte[] root = [1, 0, 1, (byte)Tile.Length, 1];
        byte[] metadata = "{}"u8.ToArray();
        const int headerSize = 127;
        int metadataOffset = headerSize + root.Length;
        int tileOffset = metadataOffset + metadata.Length;
        var bytes = new byte[tileOffset + Tile.Length];
        "PMTiles"u8.CopyTo(bytes);
        bytes[7] = 3;
        Write(8, headerSize);
        Write(16, root.Length);
        Write(24, metadataOffset);
        Write(32, metadata.Length);
        Write(40, tileOffset);
        Write(56, tileOffset);
        Write(64, Tile.Length);
        Write(72, 1);
        Write(80, 1);
        Write(88, 1);
        bytes[96] = bytes[97] = bytes[98] = bytes[99] = 1;
        root.CopyTo(bytes, headerSize);
        metadata.CopyTo(bytes, metadataOffset);
        Tile.CopyTo(bytes, tileOffset);
        System.IO.File.WriteAllBytes(path, bytes);

        void Write(int offset, int value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), (ulong)value);
    }

    private TaskCompletionSource? gate;
    private int waiting;
    internal int Waiting => Volatile.Read(ref waiting);
    internal void Pause() => Interlocked.CompareExchange(ref gate,
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
    internal void Resume() => Interlocked.Exchange(ref gate, null)?.TrySetResult();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.Host != "fixture.invalid" || !request.RequestUri.AbsolutePath.EndsWith(".pbf", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (Volatile.Read(ref gate) is { } pending)
        {
            Console.WriteLine($"TILES waiting={Interlocked.Increment(ref waiting)} path={request.RequestUri.AbsolutePath}");
            try { await pending.Task.WaitAsync(cancellationToken); }
            finally { Interlocked.Decrement(ref waiting); }
        }
        if (!immediate) await Task.Delay(300, cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Tile) };
    }
}
