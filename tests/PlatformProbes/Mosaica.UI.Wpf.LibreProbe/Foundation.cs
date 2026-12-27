using System.IO;
using System.Windows;
using System.Windows.Media;
using Mosaica.UI.Wpf;
using SkiaSharp;

namespace Mosaica.UI.Wpf.LibreProbe;

internal static class Foundation
{
    private const int Width = 480;
    private const int Height = 360;

    internal static void Run(string output)
    {
        var bitmap = new MapBitmap();
        var library = typeof(MapBitmap).Assembly;
        var presentationCore = typeof(Visual).Assembly;
        Console.WriteLine($"Library: {library.FullName} at {library.Location}");
        Console.WriteLine($"Library PresentationCore reference: {library.GetReferencedAssemblies().Single(name => name.Name == "PresentationCore")}");
        Console.WriteLine($"Loaded PresentationCore: {presentationCore.FullName} at {presentationCore.Location}");

        var window = new Window
        {
            Title = "Mosaica WPF foundation",
            Width = Width,
            Height = Height,
            Left = 40,
            Top = 40,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Content = bitmap,
        };
        window.Loaded += async (_, _) =>
        {
            await PresentAsync(1);
            await Task.Delay(TimeSpan.FromSeconds(5));
            await PresentAsync(2);
        };
        new Application().Run(window);

        async Task PresentAsync(int index)
        {
            var frame = await Task.Run(() =>
            {
                using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                surface.Canvas.Clear(index == 1 ? new SKColor(28, 85, 162) : new SKColor(176, 53, 36));
                using var paint = new SKPaint { Color = new SKColor(165, 210, 70, 128) };
                surface.Canvas.DrawRect(50 + 90 * index, 54, 230, 185, paint);
                using var image = surface.Snapshot();
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                using (var file = File.Create(Path.Combine(output, $"frame-{index}-skia.png")))
                    png.SaveTo(file);

                using var pixels = surface.PeekPixels();
                return MapBitmap.Freeze(pixels, 96, 96);
            });
            await bitmap.Dispatcher.InvokeAsync(() =>
            {
                bitmap.Present(frame, Matrix.Identity);
                Console.WriteLine($"Presented {index}; frozen={frame.IsFrozen}");
            });
        }
    }
}
