using System.Windows;
using System.Windows.Media.Imaging;
using Mosaica.Core;
using Mosaica.Rendering.Skia;
using Mosaica.UI.Wpf;
using SkiaSharp;

namespace Mosaica.UI.Wpf.Tests;

public sealed class WpfSkiaBackBufferTests
{
    [Theory]
    [InlineData(320, 200, 1.0, 320, 200)]
    [InlineData(320, 200, 1.25, 400, 250)]
    [InlineData(320, 200, 2.0, 640, 400)]
    [InlineData(320.1, 200.1, 1.0, 321, 201)]
    [InlineData(0, 0, 2.0, 0, 0)]
    public void A2_PhysicalSizeUsesCheckedCeilingAndDeviceScale(
        double width, double height, double scale, int expectedWidth, int expectedHeight)
    {
        var actual = WpfSkiaBackBuffer.PhysicalSize(new SizeD(width, height), scale);
        Assert.Equal(expectedWidth, actual.Width);
        Assert.Equal(expectedHeight, actual.Height);
    }

    [Fact]
    public void A2_ActualBackendUsesPbgra32AndBgraPremulBorrowedSurface()
    {
        var backend = ActualWpfBitmapBackend.Instance;
        var resource = backend.Create(new WpfPhysicalSize(4, 3), 1, 1);
        backend.Lock(resource);
        try
        {
            Assert.NotEqual(IntPtr.Zero, backend.BackBuffer(resource));
            Assert.True(backend.BackBufferStride(resource) >= 16);
            resource.Bitmap.WritePixels(new Int32Rect(0, 0, 1, 1), new byte[] { 3, 2, 1, 255 }, 4, 0);
        }
        finally { backend.Unlock(resource); }
        var pixels = new byte[4 * 3 * 4];
        resource.Bitmap.CopyPixels(pixels, 4 * 4, 0);
        Assert.Equal(new byte[] { 3, 2, 1, 255 }, pixels[..4]);
    }

    [Fact]
    public void A2_RenderedPixelUsesBgraPremultipliedChannelOrder()
    {
        using var buffer = new WpfSkiaBackBuffer();
        Assert.True(buffer.Render(new SizeD(1, 1), 1, surface =>
        {
            surface.Canvas.Clear(new SKColor(10, 20, 30, 255));
        }, out var accepted));
        Assert.NotNull(accepted);
        var pixels = new byte[4];
        accepted!.CopyPixels(pixels, 4, 0);
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, pixels);
    }

    [Fact]
    public void A2_RenderFailureUnlocksAndDoesNotPublishCandidate()
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        var rendered = buffer.Render(new SizeD(8, 8), 1, _ => throw new InvalidOperationException("render"), out var accepted);
        Assert.False(rendered);
        Assert.Null(accepted);
        Assert.Equal(new[] { "create", "lock", "backbuffer", "stride", "unlock" }, backend.Stages);
    }

    [Fact]
    public void A2_BackBufferFailureUnlocksWithoutDirtyOrSwap()
    {
        var backend = new RecordingBackend { ThrowOnBackBuffer = true };
        using var buffer = new WpfSkiaBackBuffer(backend);
        var rendered = buffer.Render(new SizeD(8, 8), 1, _ => { }, out var accepted);
        Assert.False(rendered);
        Assert.Null(accepted);
        Assert.Equal(new[] { "create", "lock", "backbuffer", "unlock" }, backend.Stages);
    }

    [Fact]
    public void A2_SurfaceCreateFailureIsContainedAndRetainsPreviousAccepted()
    {
        var backend = new RecordingBackend { ThrowOnCreate = true };
        using var buffer = new WpfSkiaBackBuffer(backend);
        Assert.False(buffer.Render(new SizeD(8, 8), 1, _ => { }, out var accepted));
        Assert.Null(accepted);
        Assert.Equal(["create"], backend.Stages);
        Assert.Contains("surface", buffer.LastFaultForTesting?.Message ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void A2_DirtyFailureDoesNotPublishCandidate()
    {
        var backend = new RecordingBackend { ThrowOnDirty = true };
        using var buffer = new WpfSkiaBackBuffer(backend);
        var rendered = buffer.Render(new SizeD(8, 8), 1, surface =>
        {
            surface.Canvas.Clear(new SKColor(10, 20, 30, 255));
        }, out var accepted);
        Assert.False(rendered);
        Assert.Null(accepted);
        Assert.Equal(new[] { "create", "lock", "backbuffer", "stride", "flush", "dirty", "unlock" }, backend.Stages);
    }

    [Fact]
    public void A3_RenderFailureRetainsThePreviouslyAcceptedBitmap()
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        Assert.True(buffer.Render(new SizeD(8, 8), 1, surface =>
        {
            surface.Canvas.Clear(new SKColor(10, 20, 30, 255));
        }, out var first));
        Assert.NotNull(first);
        var identity = buffer.AcceptedBitmapIdentityForTesting;

        Assert.False(buffer.Render(new SizeD(8, 8), 1,
            _ => throw new InvalidOperationException("second render"), out var retained));
        Assert.NotNull(retained);
        Assert.Equal(identity, buffer.AcceptedBitmapIdentityForTesting);
    }

    [Fact]
    public void A2_SuccessFlushesDirtyBeforeUnlockAndPublishes()
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        var rendered = buffer.Render(new SizeD(8, 8), 1, surface =>
        {
            surface.Canvas.Clear(new SKColor(10, 20, 30, 255));
        }, out var accepted);
        Assert.True(rendered);
        Assert.NotNull(accepted);
        Assert.Equal(new[] { "create", "lock", "backbuffer", "stride", "flush", "dirty", "unlock" }, backend.Stages);
    }

    [Fact]
    public void A2_FlushFailureDoesNotDirtyOrPublishCandidate()
    {
        var backend = new RecordingBackend { ThrowOnFlush = true };
        using var buffer = new WpfSkiaBackBuffer(backend);
        var rendered = buffer.Render(new SizeD(8, 8), 1, surface =>
        {
            surface.Canvas.Clear(new SKColor(10, 20, 30, 255));
        }, out var accepted);
        Assert.False(rendered);
        Assert.Null(accepted);
        Assert.Equal(new[] { "create", "lock", "backbuffer", "stride", "flush", "unlock" }, backend.Stages);
    }

    [Fact]
    public void A2_BorrowerAndOwnerCleanupFailuresPreserveOrderAndSkipDirty()
    {
        var backend = new RecordingBackend();
        var ownership = new RecordingOwnership { ThrowOnBorrower = true, ThrowOnOwner = true };
        using var buffer = new WpfSkiaBackBuffer(backend, ownership);

        Assert.False(buffer.Render(new SizeD(8, 8), 1,
            surface => surface.Canvas.Clear(new SKColor(10, 20, 30, 255)), out var accepted));
        Assert.Null(accepted);
        Assert.Equal(["borrower", "owner"], ownership.Stages);
        Assert.Equal(["create", "lock", "backbuffer", "stride", "flush", "unlock"], backend.Stages);
        Assert.NotNull(buffer.LastFaultForTesting);
        Assert.Contains("borrower", buffer.LastFaultForTesting!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A2_RenderFailureRemainsPrimaryWhenCleanupAlsoThrows()
    {
        var backend = new RecordingBackend();
        var ownership = new RecordingOwnership { ThrowOnBorrower = true, ThrowOnOwner = true };
        using var buffer = new WpfSkiaBackBuffer(backend, ownership);

        Assert.False(buffer.Render(new SizeD(8, 8), 1,
            _ => throw new InvalidOperationException("render-primary"), out _));
        Assert.Equal("render-primary", buffer.LastFaultForTesting?.Message);
        Assert.Equal(["borrower", "owner"], ownership.Stages);
        Assert.DoesNotContain("dirty", backend.Stages);
        Assert.Equal(1, backend.Stages.Count(stage => stage == "unlock"));
    }

    private sealed class RecordingBackend : IWpfBitmapBackend
    {
        internal List<string> Stages { get; } = [];
        internal bool ThrowOnCreate { get; init; }
        internal bool ThrowOnBackBuffer { get; init; }
        internal bool ThrowOnFlush { get; init; }
        internal bool ThrowOnDirty { get; init; }
        public WpfBitmapResource Create(WpfPhysicalSize size, double dpiScaleX, double dpiScaleY)
        {
            Stages.Add("create");
            if (ThrowOnCreate) throw new InvalidOperationException("surface create");
            return new WpfBitmapResource(new WriteableBitmap(size.Width, size.Height, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32, null), size.Width, size.Height, size.Width * 4);
        }
        public void Lock(WpfBitmapResource resource) => Stages.Add("lock");
        public IntPtr BackBuffer(WpfBitmapResource resource)
        {
            Stages.Add("backbuffer");
            if (ThrowOnBackBuffer) throw new InvalidOperationException("backbuffer");
            return resource.Bitmap.BackBuffer;
        }
        public int BackBufferStride(WpfBitmapResource resource) { Stages.Add("stride"); return resource.Bitmap.BackBufferStride; }
        public void Flush(SKCanvas canvas)
        {
            Stages.Add("flush");
            if (ThrowOnFlush) throw new InvalidOperationException("flush");
        }
        public void AddDirtyRect(WpfBitmapResource resource, Int32Rect rect)
        {
            Stages.Add("dirty");
            if (ThrowOnDirty) throw new InvalidOperationException("dirty");
        }
        public void Unlock(WpfBitmapResource resource) => Stages.Add("unlock");
        public void Copy(WpfBitmapResource source, WpfBitmapResource destination) => Stages.Add("copy");
    }

    private sealed class RecordingOwnership : IWpfBackBufferOwnershipOperations
    {
        internal List<string> Stages { get; } = [];
        internal bool ThrowOnBorrower { get; init; }
        internal bool ThrowOnOwner { get; init; }

        public void DisposeBorrowed(SkiaRenderSurface borrowed)
        {
            Stages.Add("borrower");
            borrowed.Dispose();
            if (ThrowOnBorrower) throw new InvalidOperationException("borrower cleanup");
        }

        public void DisposeOwner(SKSurface owner)
        {
            Stages.Add("owner");
            owner.Dispose();
            if (ThrowOnOwner) throw new InvalidOperationException("owner cleanup");
        }
    }
}
