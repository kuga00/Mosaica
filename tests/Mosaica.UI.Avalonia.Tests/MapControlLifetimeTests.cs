using Avalonia.Controls;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class MapControlLifetimeTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task PublicDisposeIsUiAffineAndSingleFlight() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var first = control.DisposeAsync().AsTask();
            var second = control.DisposeAsync().AsTask();

            await Task.WhenAll(first, second);
            var before = control.Zoom;
            control.Zoom = before + 10;
            Assert.Equal(before, control.Zoom);
            await control.DisposeAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await Task.Run(() => control.DisposeAsync().AsTask());
            });
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DetachDoesNotDisposeTheControl() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 32, Height = 32, Content = control };
            try
            {
                window.Show();
                window.Close();
                // A new control remains usable after visual detachment; the
                // explicit lifetime boundary is DisposeAsync, not detach.
                control.Center = new Mosaica.Core.LngLat(1, 1);
                Assert.Equal(1, control.Center.Longitude);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ThrowingControllerShutdownIsBoundedAndRecorded() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var previous = MapControl.DisposeControllerForTesting;
            try
            {
                MapControl.DisposeControllerForTesting = static () =>
                    Task.FromException(new InvalidOperationException("controller shutdown failed"));
                var control = new MapControl();
                await control.DisposeAsync();
                Assert.NotNull(control.DisposeFaultForTesting);
                Assert.Contains(
                    "controller shutdown failed",
                    control.DisposeFaultForTesting!.Message,
                    StringComparison.Ordinal);
                await control.DisposeAsync();
            }
            finally
            {
                MapControl.DisposeControllerForTesting = previous;
            }
        });
}
