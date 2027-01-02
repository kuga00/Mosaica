using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Mosaica.Behavior;

/// <summary>A screen image. Pixels are 0xRRGGBB.</summary>
internal sealed class Frame(int width, int height, int[] pixels)
{
    internal int[] Pixels => pixels;

    internal bool Equals(Frame other) => pixels.AsSpan().SequenceEqual(other.Pixels);

    internal int this[int x, int y] => pixels[y * width + x] & 0xFFFFFF;

    internal void SavePng(string path)
    {
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        Chunk("IHDR"u8, header);
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var pixel = this[x, y];
                    (row[1 + x * 3], row[2 + x * 3], row[3 + x * 3]) = ((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel);
                }
                zlib.Write(row);
            }
        }
        Chunk("IDAT"u8, data.ToArray());
        Chunk("IEND"u8, []);

        void Chunk(ReadOnlySpan<byte> type, byte[] content)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
            file.Write(number);
            byte[] body = [.. type, .. content];
            file.Write(body);
            var crc = uint.MaxValue;
            foreach (var value in body)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
            }
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            file.Write(number);
        }
    }
}

/// <summary>A virtual X display of its own, with a real pointer driven by xdotool.</summary>
internal sealed class Display : IDisposable
{
    private static int s_last = 119;
    private readonly Process _server;
    private readonly string _folder;
    private readonly FileStream _screen;

    internal Display()
    {
        _folder = Directory.CreateTempSubdirectory("mosaica-behavior-").FullName;
        int number;
        do number = Interlocked.Increment(ref s_last);
        while (File.Exists($"/tmp/.X{number}-lock"));
        Name = $":{number}";
        _server = Programs.Start("Xvfb", [Name, "-screen", "0", "1100x800x24", "-nolisten", "tcp", "-fbdir", _folder]);
        _ = _server.StandardError.ReadToEndAsync();
        try { _screen = Open(number); }
        catch
        {
            Programs.Stop(_server);
            Directory.Delete(_folder, recursive: true);
            throw;
        }
    }

    private FileStream Open(int number)
    {
        var path = Path.Combine(_folder, "Xvfb_screen0");
        var clock = Stopwatch.StartNew();
        while (!File.Exists($"/tmp/.X11-unix/X{number}") || !File.Exists(path) || new FileInfo(path).Length == 0)
        {
            if (_server.HasExited || clock.Elapsed.TotalSeconds > 10) throw new InvalidOperationException($"Xvfb {Name} did not start.");
            Thread.Sleep(20);
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
    }

    internal string Name { get; }

    /// <summary>Where the last mouse action left the pointer.</summary>
    internal (int X, int Y) Pointer { get; private set; } = (550, 400); // X starts with the pointer in the middle.

    /// <summary>Copies the screen. Xvfb keeps it in a file in XWD format.</summary>
    /// <param name="pixels">Memory of an image that is no longer needed, or null.</param>
    internal Frame Capture(int[]? pixels = null)
    {
        Span<byte> header = stackalloc byte[100];
        RandomAccess.Read(_screen.SafeFileHandle, header, 0);
        int width = Field(header, 4), height = Field(header, 5), stride = Field(header, 12);
        if (Field(header, 11) != 32 || stride != width * 4) throw new InvalidOperationException("The screen does not use 32 bits per pixel.");
        pixels ??= new int[width * height];
        var bytes = MemoryMarshal.AsBytes(pixels.AsSpan());
        for (int done = 0, start = Field(header, 0) + Field(header, 19) * 12; done < bytes.Length;)
        {
            var count = RandomAccess.Read(_screen.SafeFileHandle, bytes[done..], start + done);
            if (count == 0) throw new EndOfStreamException("The screen ended early.");
            done += count;
        }
        return new(width, height, pixels);

        static int Field(Span<byte> header, int index) => BinaryPrimitives.ReadInt32BigEndian(header[(index * 4)..]);
    }

    /// <summary>Runs xdotool actions in one process, so that the time between them stays short.</summary>
    internal void Mouse(params object[] actions)
    {
        using var tool = Programs.Start("xdotool", actions.Select(action => FormattableString.Invariant($"{action}")), ("DISPLAY", Name));
        var error = tool.StandardError.ReadToEnd();
        tool.WaitForExit();
        if (tool.ExitCode != 0) throw new InvalidOperationException($"xdotool failed: {error}");
        var move = Array.LastIndexOf(actions, "mousemove");
        if (move >= 0) Pointer = ((int)actions[move + 1], (int)actions[move + 2]);
    }

    public void Dispose()
    {
        _screen.Dispose();
        Programs.Stop(_server);
        Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>The child processes of this run. They are stopped also when the run is interrupted.</summary>
internal static class Programs
{
    private static readonly HashSet<Process> Running = [];

    internal static Process Start(string file, IEnumerable<string> arguments, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var (name, value) in environment) start.Environment[name] = value;
        var process = Process.Start(start)!;
        lock (Running) Running.Add(process);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { lock (Running) Running.Remove(process); };
        return process;
    }

    internal static void Stop(Process process)
    {
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
        process.Dispose();
    }

    internal static void StopAll()
    {
        Process[] rest;
        lock (Running) rest = [.. Running];
        foreach (var process in rest)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        }
    }
}
