using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Mosaica.Behavior;

const string usage = "Usage: Mosaica.Behavior [--host avalonia|wpf] [--row <number>[,<number>...]] [--repeat <count>] [--jobs <1-3>] [--images <folder>]";
var options = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i += 2)
{
    if (args[i] is not ("--host" or "--row" or "--repeat" or "--jobs" or "--images") || i + 1 == args.Length)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
    options[args[i]] = args[i + 1];
}

var root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Mosaica.slnx"))) root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("Run this from a build inside the repository.");
#if DEBUG
const string configuration = "Debug";
#else
const string configuration = "Release";
#endif
var behavior = Path.Combine(root, "tests", "Behavior");
(string Name, string Path)[] hosts =
[
    ("avalonia", Path.Combine(behavior, "Mosaica.Behavior.AvaloniaHost", "bin", configuration, "net10.0", "Mosaica.Behavior.AvaloniaHost.dll")),
    ("wpf", Path.Combine(behavior, "Mosaica.Behavior.WpfHost", "bin", configuration, "net10.0-windows", "Mosaica.Behavior.WpfHost.dll")),
];
if (options.TryGetValue("--host", out var onlyHost)) hosts = [.. hosts.Where(host => host.Name == onlyHost)];
var rows = Rows.All;
if (options.TryGetValue("--row", out var onlyRows)) rows = [.. rows.Where(row => onlyRows.Split(',').Contains(row.Number))];
var repeat = int.Parse(options.GetValueOrDefault("--repeat", "1"));
var jobs = Math.Clamp(int.Parse(options.GetValueOrDefault("--jobs", "2")), 1, 3);
var images = Directory.CreateDirectory(options.GetValueOrDefault("--images", Path.Combine(behavior, "artifacts"))).FullName;
if (hosts.Length == 0 || rows.Length == 0)
{
    Console.Error.WriteLine(usage);
    return 2;
}
foreach (var host in hosts)
{
    if (File.Exists(host.Path)) continue;
    Console.Error.WriteLine($"Build the {host.Name} host first: {host.Path}");
    return 2;
}

using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupt);
static void Interrupt(PosixSignalContext context)
{
    Programs.StopAll();
    Environment.Exit(130);
}

var total = Stopwatch.StartNew();
var results = new ConcurrentDictionary<(string Row, string Host, int Turn), (char Mark, string Detail)>();
var work = new ConcurrentQueue<(Row Row, string Host, string Path, int Turn)>(
    from turn in Enumerable.Range(1, repeat) from row in rows from host in hosts select (row, host.Name, host.Path, turn));
var threads = Enumerable.Range(0, jobs).Select(_ => new Thread(() =>
{
    while (work.TryDequeue(out var item)) results[(item.Row.Number, item.Host, item.Turn)] = RunOne(item.Row, item.Host, item.Path, item.Turn);
})).ToArray();
foreach (var thread in threads) thread.Start();
foreach (var thread in threads) thread.Join();

// ○ behaves as described, × does not, ! the test itself could not run, - not covered.
Console.WriteLine();
Console.WriteLine($"{"",-42}{string.Concat(hosts.Select(host => $"{host.Name,-12}"))}");
foreach (var (number, name) in Rows.All.Select(row => (row.Number, row.Name)).Concat(Rows.NotCovered).OrderBy(row => row.Number, StringComparer.Ordinal))
{
    var covered = rows.Any(row => row.Number == number);
    if (!covered && onlyRows is not null) continue;
    Console.WriteLine($"{number,-4}{name,-38}{string.Concat(hosts.Select(host => $"{(covered ? Marks(number, host.Name) : "-"),-12}"))}");
}
Console.WriteLine();
var failures = 0;
foreach (var ((row, host, turn), (mark, detail)) in results.OrderBy(result => result.Key))
{
    var known = Rows.KnownFailures.GetValueOrDefault((row, host));
    if (mark == '○' && known is null) continue;
    // A test that could not run is never expected.
    var expected = known is not null && (mark == '×' && known.Steps.Any(step => detail.StartsWith(step, StringComparison.Ordinal)) || mark == '○' && known.Varies);
    if (!expected) failures++;
    var note = known is null ? "" : $"({(expected || mark == '○' ? "known" : "not the known failure")}{(known.Varies ? ", varies" : "")}: {known.Reason}) ";
    Console.WriteLine($"{mark} {row} {host} #{turn}: {note}{(mark != '○' ? detail : expected ? "" : "now behaves as described; remove it from the known failures")}");
}
Console.WriteLine($"{results.Count} runs, {failures} unexpected, {total.Elapsed.TotalSeconds:F0} s");
return failures == 0 ? 0 : 1;

string Marks(string row, string host) => string.Concat(Enumerable.Range(1, repeat).Select(turn => results[(row, host, turn)].Mark));

(char Mark, string Detail) RunOne(Row row, string host, string path, int turn)
{
    var clock = Stopwatch.StartNew();
    (char Mark, string Detail) result;
    try
    {
        using var session = new Session(path);
        var opened = false;
        try
        {
            if (!row.OpensItself) session.Open();
            opened = true;
            row.Run(session);
            result = ('○', session.Note);
        }
        catch (Exception error)
        {
            var image = Path.Combine(images, $"{row.Number}-{host}-{turn}.png");
            session.SaveScreen(image);
            result = opened && error is WrongBehaviorException ? ('×', $"{error.Message} {image}") : ('!', $"{error} {image}");
        }
    }
    catch (Exception error)
    {
        result = ('!', error.ToString());
    }
    Console.WriteLine($"{result.Mark} {row.Number} {row.Name} {host} #{turn} ({clock.Elapsed.TotalSeconds:F1} s){(result.Mark == '○' && result.Detail.Length > 0 ? " " + result.Detail : "")}");
    return result;
}
