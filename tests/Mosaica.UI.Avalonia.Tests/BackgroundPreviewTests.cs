using Avalonia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class BackgroundPreviewTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 1.5)]
    [InlineData(true, 2)]
    public async Task CapturedBackgroundSurvivesZoomPanAndAcceptedOwnerRetirement(bool separated, double dpi)
    {
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{},"layers":[{"id":"bg","type":"background",
            "paint":{"background-color":"#ff000080"}}]}
            """), new StyleBaseLocation("base"));
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), dpi));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()), []);
        session.Start();
        var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        var budget = new RetainedImageBudget();
        var pixels = (long)Math.Ceiling(32 * dpi) * (long)Math.Ceiling(32 * dpi);
        var lifetime = separated
            ? new AcceptedFrameLifetime(frame!, budget, budget.TryReserve(4 * pixels)!)
            : new AcceptedFrameLifetime(frame!);
        var owner = lifetime.AcquireOwnerReference();
        try
        {
            if (separated) lifetime.GenerateSeparatedImages();
            using var captured = PanPreviewImage.Capture(lifetime, null);
            owner.Dispose(); // Preview owns independent pixels, not the frame.
            Assert.Equal(1, frame!.DisposeCountForTesting);
            Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            using var original = SKBitmap.FromImage(captured.Image);
            Assert.Equal(new SKColor(255, 0, 0, 128), original.GetPixel(original.Width / 2, original.Height / 2));
            var target = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero), viewport.Metrics);
            Assert.True(RetainedImageTransform.TryCreate(viewport, target, out var transform));
            var shifted = transform.Destination.Translate(new Vector(3, 2));
            using var transformed = captured.CaptureTransformed(
                new ReadyPreviewDisplay(captured, target, shifted, null!, new PanPreviewDisplayEligibility()), null);
            using var actual = SKBitmap.FromImage(transformed.Image);
            Assert.Equal(new SKColor(255, 0, 0, 128), actual.GetPixel(actual.Width / 2, actual.Height / 2));
        }
        finally { owner.Dispose(); }
        Assert.Equal(0, budget.Used);
    }

    private sealed class UnusedResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No glyph demand expected.");
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No sprite demand expected.");
    }
}
