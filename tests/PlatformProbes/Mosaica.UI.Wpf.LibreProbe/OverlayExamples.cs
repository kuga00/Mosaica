using System.Windows;
using Mosaica.Control;
using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.UI.Wpf.LibreProbe;

internal static class OverlayExamples
{
    internal static MapOverlay[] Create(int count, WpfMap map, double width, double height)
    {
        var blue = new MapOverlayColor(34, 58, 214, 255);
        var orange = new MapOverlayColor(230, 100, 24, 192);
        using var pixels = new SKBitmap(12, 12);
        pixels.Erase(SKColors.Gold);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        var icon = new MapMarkerIcon(png.ToArray(), 12, 12);
        var text = new MapMarkerText("Map", blue);

        int columns = (int)Math.Ceiling(Math.Sqrt(count * width / height));
        int rows = (count - 1) / columns + 1;
        var overlays = new MapOverlay[count];
        for (int i = 0; i < count; i++)
        {
            var x = width * (i % columns + 0.5) / columns;
            var y = height * (i / columns + 0.5) / rows;
            LngLat At(double dx, double dy) => map.LocationAt(new Point(x + dx, y + dy));
            var id = i.ToString();
            overlays[i] = (i % 5) switch
            {
                0 => new MapMarker(id, At(0, 0), blue, icon, null),
                1 => new MapMarker(id, At(0, 0), orange, null, text),
                2 => new MapMarker(id, At(0, 0), blue),
                3 => new MapPolyline(id, [At(-12, 6), At(0, -6), At(12, 6)], blue, 4),
                _ => new MapPolygon(id, [At(-10, 8), At(0, -9), At(10, 8)], [], orange)
            };
        }
        return overlays;
    }
}
