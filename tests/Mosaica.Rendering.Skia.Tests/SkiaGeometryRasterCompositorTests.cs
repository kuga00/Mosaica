using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class SkiaGeometryRasterCompositorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TargetAdmissionUsesPeekPixelsForNullAndSrgbCpuRgbaTargets(bool explicitSrgb)
    {
        using var colorSpace = explicitSrgb ? SKColorSpace.CreateSrgb() : null;
        Assert.True(IsSupportedTarget(
            new SizeD(48, 32), 1.75, SKColorType.Rgba8888, SKAlphaType.Premul,
            colorSpace, canvasHasDeviceScale: true, scaleStart: 1.75f,
            origin: new PhysicalPoint(2, 3)));
    }

    [Fact]
    public void TargetAdmissionRejectsUnknownProfileWrongPixelFormatsScaleMismatchAndFractionalPixels()
    {
        using var linearSrgb = SKColorSpace.CreateSrgbLinear();
        Assert.False(IsSupportedTarget(new SizeD(48, 32), 1, SKColorType.Rgba8888,
            SKAlphaType.Premul, linearSrgb, canvasHasDeviceScale: false));
        Assert.False(IsSupportedTarget(new SizeD(48, 32), 1, SKColorType.Bgra8888,
            SKAlphaType.Premul, null, canvasHasDeviceScale: false));
        Assert.False(IsSupportedTarget(new SizeD(48, 32), 1, SKColorType.Rgba8888,
            SKAlphaType.Opaque, null, canvasHasDeviceScale: false));
        Assert.False(IsSupportedTarget(new SizeD(48, 32), 1, SKColorType.Rgba8888,
            SKAlphaType.Premul, null, canvasHasDeviceScale: true, scaleStart: 2));
        Assert.False(IsSupportedTarget(new SizeD(41.2, 32), 1.25, SKColorType.Rgba8888,
            SKAlphaType.Premul, null, canvasHasDeviceScale: true, scaleStart: 1.25f));
    }

    [Fact]
    public void TargetAdmissionRejectsFractionalPhysicalTranslationWithoutRounding()
    {
        Assert.False(IsSupportedTarget(
            new SizeD(48, 32), 1.75, SKColorType.Rgba8888, SKAlphaType.Premul,
            null, canvasHasDeviceScale: true, scaleStart: 1.75f,
            origin: new PhysicalPoint(0.5, 3)));
    }

    private static bool IsSupportedTarget(
        SizeD logicalSize,
        double deviceScale,
        SKColorType colorType,
        SKAlphaType alphaType,
        SKColorSpace? colorSpace,
        bool canvasHasDeviceScale,
        float? scaleStart = null,
        PhysicalPoint? origin = null)
    {
        var physicalWidth = logicalSize.Width * deviceScale;
        var physicalHeight = logicalSize.Height * deviceScale;
        var backingWidth = checked((int)Math.Ceiling(physicalWidth) + 24);
        var backingHeight = checked((int)Math.Ceiling(physicalHeight) + 24);
        using var nativeSurface = SKSurface.Create(new SKImageInfo(
            backingWidth, backingHeight, colorType, alphaType, colorSpace))!;
        if (scaleStart is { } scale) nativeSurface.Canvas.Scale(scale);
        using var surface = SkiaRenderSurface.Borrow(
            nativeSurface.Canvas,
            new SizeD(backingWidth, backingHeight),
            origin ?? new PhysicalPoint(0, 0),
            canvasHasDeviceScale);
        var startMatrix = surface.Adapter.TotalMatrix;
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero),
            new ViewportMetrics(logicalSize, deviceScale));
        var pixelWidth = checked((int)Math.Ceiling(physicalWidth));
        var pixelHeight = checked((int)Math.Ceiling(physicalHeight));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        return !frame.IsNoOp && SkiaGeometryRasterCompositor.IsSupportedTarget(
            surface, startMatrix, deviceScale, logicalSize, pixelWidth, pixelHeight);
    }
}
