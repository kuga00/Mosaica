using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class ViewportTests
{
    private static CameraState Camera =>
        new(new WorldXY(1_000_000, 2_000_000), 13.7, 45.0, new Insets(10, 20, 30, 40));

    private static ViewportMetrics Metrics(double w = 800, double h = 600, double scale = 1.0) =>
        new(new SizeD(w, h), scale);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Metrics_NonFiniteDeviceScale_Throws(double scale)
    {
        Assert.Throws<ArgumentException>(() => new ViewportMetrics(new SizeD(800, 600), scale));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(-0.5)]
    public void Metrics_NonPositiveDeviceScale_Throws(double scale)
    {
        // Reject DeviceScale = 0 because it would erase the physical dimensions.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ViewportMetrics(new SizeD(800, 600), scale));
    }

    [Theory]
    [InlineData(800, 600, 1.0, 800, 600)]
    [InlineData(800, 600, 2.0, 1600, 1200)]
    [InlineData(800, 600, 1.5, 1200, 900)]
    public void Metrics_PhysicalSize_IsDerived(
        double w, double h, double scale, double pw, double ph)
    {
        var metrics = Metrics(w, h, scale);

        Assert.Equal(pw, metrics.PhysicalSize.Width);
        Assert.Equal(ph, metrics.PhysicalSize.Height);
    }

    [Theory]
    [InlineData(double.MaxValue, 1.0)]   // Width overflows.
    [InlineData(1.0, double.MaxValue)]   // Height overflows.
    public void Metrics_PhysicalSizeOverflow_ThrowsAtConstruction(double width, double height)
    {
        // Finite factors can overflow when multiplied. Reject this at construction, not on property access.
        // Checking only one axis could let infinity through on the other.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ViewportMetrics(new SizeD(width, height), 2.0));
    }

    [Fact]
    public void Metrics_ZeroSize_IsValid()
    {
        // Valid state before layout completes.
        var metrics = new ViewportMetrics(new SizeD(0, 0), 1.0);

        Assert.True(metrics.LogicalSize.IsEmpty);
        Assert.True(metrics.PhysicalSize.IsEmpty);
    }

    [Fact]
    public void Metrics_Equality_ComparesSizeAndScale()
    {
        Assert.Equal(Metrics(800, 600, 2.0), Metrics(800, 600, 2.0));
        Assert.NotEqual(Metrics(800, 600, 2.0), Metrics(800, 600, 1.0));
        Assert.NotEqual(Metrics(800, 600, 2.0), Metrics(801, 600, 2.0));
    }

    [Fact]
    public void Snapshot_NullMetrics_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ViewportSnapshot(Camera, null!));
    }

    [Fact]
    public void WithMetrics_NullMetrics_Throws()
    {
        var snapshot = new ViewportSnapshot(Camera, Metrics());

        Assert.Throws<ArgumentNullException>(() => snapshot.WithMetrics(null!));
    }

    [Fact]
    public void WithMetrics_OnResize_PreservesCamera()
    {
        // Widening the window changes only the visible extent, not the scale.
        var original = new ViewportSnapshot(Camera, Metrics(800, 600));

        var resized = original.WithMetrics(Metrics(1600, 900));

        Assert.Equal(original.Camera, resized.Camera);
        Assert.Equal(13.7, resized.Camera.Zoom);
        Assert.Equal(new WorldXY(1_000_000, 2_000_000), resized.Camera.CenterWorld);
        Assert.Equal(45.0, resized.Camera.BearingDegrees);

        // Only the metrics change.
        Assert.NotEqual(original.Metrics, resized.Metrics);
        Assert.Equal(new SizeD(1600, 900), resized.Metrics.LogicalSize);
    }

    [Fact]
    public void WithMetrics_OnDpiChange_PreservesCamera()
    {
        // Moving between monitors replaces the metrics to reflect the new DPI.
        var original = new ViewportSnapshot(Camera, Metrics(800, 600, 1.0));

        var moved = original.WithMetrics(Metrics(800, 600, 2.0));

        Assert.Equal(original.Camera, moved.Camera);
        Assert.Equal(2.0, moved.Metrics.DeviceScale);
        Assert.Equal(new SizeD(1600, 1200), moved.Metrics.PhysicalSize);

        // Logical dimensions stay the same.
        Assert.Equal(original.Metrics.LogicalSize, moved.Metrics.LogicalSize);
    }

    [Fact]
    public void WithMetrics_SimultaneousResizeAndDpiChange_IsAtomic()
    {
        var original = new ViewportSnapshot(Camera, Metrics(800, 600, 1.0));

        var updated = original.WithMetrics(Metrics(1024, 768, 1.5));

        Assert.Equal(original.Camera, updated.Camera);
        Assert.Equal(new SizeD(1024, 768), updated.Metrics.LogicalSize);
        Assert.Equal(1.5, updated.Metrics.DeviceScale);
    }

    [Fact]
    public void WithMetrics_DoesNotMutateOriginal()
    {
        var metrics = Metrics(800, 600);
        var original = new ViewportSnapshot(Camera, metrics);

        original.WithMetrics(Metrics(1600, 900));

        Assert.Equal(metrics, original.Metrics);
    }

    [Fact]
    public void Snapshot_Equality_ComparesCameraAndMetrics()
    {
        var a = new ViewportSnapshot(Camera, Metrics());
        var b = new ViewportSnapshot(Camera, Metrics());

        Assert.Equal(a, b);
        Assert.NotEqual(a, new ViewportSnapshot(Camera, Metrics(1024, 768)));
    }
}
