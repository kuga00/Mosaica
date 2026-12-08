using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Mosaica.UI.Avalonia;
using Mosaica.UI.Avalonia.Tests;
using SkiaSharp;

namespace S7bProbe;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] is not ("--api-only" or "--launch"))
                throw new ArgumentException("Use --api-only or --launch and an assembly hash manifest.");
            var expected = File.ReadLines(args[1]).Select(line => line.Split('\t'))
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
            ProbeAssert.Equal(14, expected.Count);
            var loaded = new Dictionary<string, Assembly>(StringComparer.Ordinal);
            foreach (var (name, digest) in expected)
            {
                if (!name.StartsWith("Mosaica.", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\']) >= 0)
                    throw new InvalidDataException($"Unexpected assembly name: {name}");
                var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name));
                ProbeAssert.Equal(path, assembly.Location);
                ProbeAssert.Equal(digest, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
                loaded.Add(name, assembly);
            }
            foreach (var assembly in loaded.Values)
                foreach (var reference in assembly.GetReferencedAssemblies()
                    .Where(reference => reference.Name!.StartsWith("Mosaica.", StringComparison.Ordinal)))
                    ProbeAssert.Equal(loaded[reference.Name!], Assembly.Load(reference));

            var contract = new ShippingPublicApiTests();
            contract.ShippingAssembliesExposeOnlyApprovedTypes();
            contract.ShippingTypesExposeOnlyApprovedMembersAndSignatures();
            Console.WriteLine("PACKAGE_PUBLIC_API_OK assemblies=14 exportedTypes=34");
            if (args[0] == "--api-only") return 0;
            using var bitmap = new SKBitmap(2, 2);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Red);
            ProbeAssert.Equal(SKColors.Red, bitmap.GetPixel(1, 1));
            Console.WriteLine("PACKAGE_SKIA_NATIVE_PIXEL_OK");
            return AppBuilder.Configure<ProbeApplication>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}

public sealed class ProbeApplication : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new ProbeWindow();
            desktop.MainWindow = window;
            window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
            {
                var map = window.FindControl<MapControl>("MapView");
                if (!window.IsVisible || window.TryGetPlatformHandle() is not { Handle: var handle } ||
                    handle == IntPtr.Zero || map is null || !map.IsVisible ||
                    map.Bounds.Width <= 0 || map.Bounds.Height <= 0)
                {
                    desktop.Shutdown(1);
                    return;
                }
                Console.WriteLine("PACKAGE_XAML_WINDOW_OK");
                desktop.Shutdown(0);
            }, TimeSpan.FromMilliseconds(400));
        }
        base.OnFrameworkInitializationCompleted();
    }
}

public sealed partial class ProbeWindow : Window
{
    public ProbeWindow() => AvaloniaXamlLoader.Load(this);
}

internal static class ProbeAssert
{
    internal static void True(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidDataException(message ?? "Package assertion failed.");
    }

    internal static void Equal<T>(T expected, T actual) =>
        True(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, observed {actual}.");
}
