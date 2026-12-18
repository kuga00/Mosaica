using System.Reflection;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class SharedTileImageTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task AcquireRacingFinalReleaseEitherOwnsPixelsOrRejectsDisposedOwner()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            using var surface = SKSurface.Create(new SKImageInfo(1, 1));
            surface.Canvas.Clear(SKColors.Red);
            var image = surface.Snapshot();
            var owner = new SharedTileImage(image);
            SharedTileImage.Reference? acquired = null;
            using var start = new ManualResetEventSlim();
            var acquire = Task.Run(() =>
            {
                start.Wait();
                try { acquired = owner.Acquire(); }
                catch (ObjectDisposedException) { }
            });
            var retire = Task.Run(() => { start.Wait(); owner.Dispose(); owner.Dispose(); });
            start.Set();
            await Task.WhenAll(acquire, retire);
            if (acquired is not null)
            {
                Assert.Same(image, acquired.Image);
                Assert.NotEqual(IntPtr.Zero, image.Handle);
                using var pixels = SKBitmap.FromImage(acquired.Image);
                Assert.Equal(SKColors.Red, pixels.GetPixel(0, 0));
                acquired.Dispose(); acquired.Dispose();
            }
            Assert.Equal(IntPtr.Zero, image.Handle);
        }
    }

    [Fact]
    public void ReferenceOverflowRejectsWithoutChangingCountOrDisposingPixels()
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1));
        var image = surface.Snapshot();
        using var owner = new SharedTileImage(image);
        var count = typeof(SharedTileImage).GetField("_references", BindingFlags.Instance | BindingFlags.NonPublic)!;
        count.SetValue(owner, int.MaxValue);
        try
        {
            Assert.Throws<OverflowException>(() => owner.Acquire());
            Assert.Equal(int.MaxValue, count.GetValue(owner));
            Assert.NotEqual(IntPtr.Zero, image.Handle);
        }
        finally { count.SetValue(owner, 1); }
        owner.Dispose();
        Assert.Equal(IntPtr.Zero, image.Handle);
    }
}
