using Mosaica.Control;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.UI.Avalonia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class Stage1ControllerTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControlCoercesMercatorLatitudeAndUsesIndependentCameraRange() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        EnsureAvaloniaHeadless();

        var control = new MapControl();
        try
        {
            control.Center = new LngLat(12, 90);
            Assert.Equal(WebMercator.MaxLatitudeDegrees, control.Center.Latitude, precision: 12);

            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(control.Center, control.Zoom),
                new MapViewport(80, 80, 1));
            model.SetContent(D1PresentationAdapterTests.ContentForIndependentCameraRange());
            await model.StartAsync();
            control.Zoom = 16;
            Assert.Equal(16, control.Zoom);
            control.Zoom = 99;
            Assert.Equal(TileId.MaxZoomLevel, control.Zoom);
        }
        finally
        {
            await control.DisposeAsync();
        }
    });

    private static void EnsureAvaloniaHeadless()
    {
        if (Application.Current is not null)
        {
            return;
        }

        AppBuilder.Configure<Application>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
    }
}
