using Mosaica.Rendering;

namespace Mosaica.Control.Tests;

public sealed class MapPanInertiaTests
{
    [Fact]
    public void InertiaClampsVectorSpeedWithoutChangingDirection()
    {
        var path = Assert.IsType<MapPanInertia>(MapPanInertia.TryCreate(new(300, -400), 0.01));
        Assert.Equal(1400.0 / 750, path.Duration.TotalSeconds, 6);
        var length = double.Hypot(path.Displacement.X, path.Displacement.Y);
        Assert.Equal(1400 * (1400.0 / 750) / 2, length, 3);
        Assert.Equal(-4.0 / 3.0, path.Displacement.Y / path.Displacement.X, 8);
    }
}
