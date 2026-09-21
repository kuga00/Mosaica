using System.Windows;
using System.Windows.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;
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
    public void A3_SuccessfulReplacementRetiresPreviousOutsideGateAndDisposeIsIdempotent()
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        var gate = typeof(WpfSkiaBackBuffer)
            .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(buffer)!;
        backend.RetirementInsideGateProbe = () => Monitor.IsEntered(gate);

        Assert.True(buffer.Render(new SizeD(8, 8), 1, _ => { }, out var first));
        Assert.NotNull(first);
        Assert.Equal(1, backend.OwnedCount);

        Assert.True(buffer.Render(new SizeD(8, 8), 1, _ => { }, out var replacement));
        Assert.NotNull(replacement);
        Assert.Equal(1, backend.RetiredCount);
        Assert.Equal(1, backend.OwnedCount);
        Assert.InRange(backend.PeakOwnedCount, 1, 2);
        Assert.False(backend.RetirementCalledInsideGate);

        buffer.Dispose();
        Assert.Equal(2, backend.RetiredCount);
        Assert.Equal(0, backend.OwnedCount);
        buffer.Dispose();
        Assert.Equal(2, backend.RetiredCount);
        Assert.Equal(0, backend.DuplicateRetireCount);
    }

    [Theory]
    [InlineData("render")]
    [InlineData("flush")]
    [InlineData("dirty")]
    [InlineData("unlock")]
    public void A3_CandidateFailureRetiresCandidateAndRetainsAccepted(string phase)
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        Assert.True(buffer.Render(new SizeD(8, 8), 1, _ => { }, out var first));
        Assert.NotNull(first);
        var identity = buffer.AcceptedBitmapIdentityForTesting;

        backend.ThrowOnFlush = phase == "flush";
        backend.ThrowOnDirty = phase == "dirty";
        backend.ThrowOnUnlock = phase == "unlock";
        Action<SkiaRenderSurface> render = phase == "render"
            ? _ => throw new InvalidOperationException("render failure")
            : _ => { };

        Assert.False(buffer.Render(new SizeD(8, 8), 1, render, out var retained));
        Assert.NotNull(retained);
        Assert.Equal(identity, buffer.AcceptedBitmapIdentityForTesting);
        Assert.Equal(1, backend.OwnedCount);
        Assert.Equal(1, backend.RetiredCount);
        Assert.Contains(phase, buffer.LastFaultForTesting?.Message ?? "", StringComparison.OrdinalIgnoreCase);

        buffer.Dispose();
        Assert.Equal(0, backend.OwnedCount);
        Assert.Equal(2, backend.RetiredCount);
        Assert.Equal(0, backend.DuplicateRetireCount);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("copy")]
    public void A3_CopyFailureIsNonFatalAndRetiresOnlyCreatedCandidate(string phase)
    {
        var sourceBackend = new RecordingBackend();
        var destinationBackend = new RecordingBackend();
        using var source = new WpfSkiaBackBuffer(sourceBackend);
        using var destination = new WpfSkiaBackBuffer(destinationBackend);
        Assert.True(source.Render(new SizeD(8, 8), 1, _ => { }, out _));
        Assert.True(destination.Render(new SizeD(8, 8), 1, _ => { }, out _));
        var identity = destination.AcceptedBitmapIdentityForTesting;
        destinationBackend.ThrowOnCreate = phase == "create";
        destinationBackend.ThrowOnCopy = phase == "copy";

        Assert.False(source.CopyAcceptedTo(destination));
        Assert.Equal(identity, destination.AcceptedBitmapIdentityForTesting);
        Assert.Equal(1, destinationBackend.OwnedCount);
        Assert.Contains(phase, destination.LastFaultForTesting?.Message ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(phase == "copy" ? 1 : 0, destinationBackend.RetiredCount);

        destination.Dispose();
        source.Dispose();
        Assert.Equal(0, destinationBackend.OwnedCount);
        Assert.Equal(0, sourceBackend.OwnedCount);
        Assert.Equal(0, destinationBackend.DuplicateRetireCount);
    }

    [Fact]
    public void A3_CopySuccessRetiresPreviousAcceptedOutsideGateAndKeepsOneOwned()
    {
        var sourceBackend = new RecordingBackend();
        var destinationBackend = new RecordingBackend();
        using var source = new WpfSkiaBackBuffer(sourceBackend);
        using var destination = new WpfSkiaBackBuffer(destinationBackend);
        Assert.True(source.Render(new SizeD(8, 8), 1, _ => { }, out var sourceAccepted));
        Assert.NotNull(sourceAccepted);
        Assert.True(destination.Render(new SizeD(8, 8), 1, _ => { }, out var destinationAccepted));
        Assert.NotNull(destinationAccepted);
        var previousIdentity = destination.AcceptedBitmapIdentityForTesting;
        var gate = typeof(WpfSkiaBackBuffer)
            .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(destination)!;
        destinationBackend.RetirementInsideGateProbe = () => Monitor.IsEntered(gate);

        Assert.True(source.CopyAcceptedTo(destination));

        Assert.NotEqual(previousIdentity, destination.AcceptedBitmapIdentityForTesting);
        Assert.Equal(1, destinationBackend.RetiredCount);
        Assert.Equal(1, destinationBackend.OwnedCount);
        Assert.Equal(0, destinationBackend.DuplicateRetireCount);
        Assert.False(destinationBackend.RetirementCalledInsideGate);

        destination.Dispose();
        source.Dispose();
        Assert.Equal(2, destinationBackend.RetiredCount);
        Assert.Equal(0, destinationBackend.OwnedCount);
        Assert.Equal(0, destinationBackend.DuplicateRetireCount);
    }

    [Fact]
    public async Task A3_RenderRejectedByDisposeRetiresAcceptedAndCandidateExactlyOnce()
    {
        var backend = new RecordingBackend();
        using var buffer = new WpfSkiaBackBuffer(backend);
        Assert.True(buffer.Render(new SizeD(8, 8), 1, _ => { }, out var initial));
        Assert.NotNull(initial);
        var gate = typeof(WpfSkiaBackBuffer)
            .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(buffer)!;
        backend.RetirementInsideGateProbe = () => Monitor.IsEntered(gate);
        backend.FlushEntered = NewSignal();
        backend.FlushRelease = NewSignal();

        var worker = Task.Run(() =>
        {
            var result = buffer.Render(new SizeD(8, 8), 1, _ => { }, out var accepted);
            return (result, accepted);
        });
        try
        {
            await backend.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            buffer.Dispose();
            backend.FlushRelease.TrySetResult(true);

            var outcome = await worker.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(outcome.result);
            Assert.Null(outcome.accepted);
            Assert.Equal(0, backend.OwnedCount);
            Assert.Equal(2, backend.RetiredCount);
            Assert.Equal(0, backend.DuplicateRetireCount);
            Assert.False(backend.RetirementCalledInsideGate);
        }
        finally
        {
            backend.FlushRelease.TrySetResult(true);
            try { await worker.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            buffer.Dispose();
        }
    }

    [Fact]
    public async Task A3_CopyRejectedByDisposeRetiresAcceptedAndCandidateExactlyOnce()
    {
        var sourceBackend = new RecordingBackend();
        var destinationBackend = new RecordingBackend();
        WpfSkiaBackBuffer? source = null;
        WpfSkiaBackBuffer? destination = null;
        var ready = NewSignal();
        var result = NewSignal();
        var worker = new Thread(() =>
        {
            try
            {
                source = new WpfSkiaBackBuffer(sourceBackend);
                destination = new WpfSkiaBackBuffer(destinationBackend);
                if (!source.Render(new SizeD(8, 8), 1, _ => { }, out var sourceAccepted)
                    || sourceAccepted is null
                    || !destination.Render(new SizeD(8, 8), 1, _ => { }, out var destinationAccepted)
                    || destinationAccepted is null)
                    throw new InvalidOperationException("initial accepted pair was not created");
                var gate = typeof(WpfSkiaBackBuffer)
                    .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(destination)!;
                destinationBackend.RetirementInsideGateProbe = () => Monitor.IsEntered(gate);
                destinationBackend.CopyEntered = NewSignal();
                destinationBackend.CopyRelease = NewSignal();
                ready.TrySetResult(true);
                result.TrySetResult(source.CopyAcceptedTo(destination));
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
                result.TrySetException(exception);
            }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await destinationBackend.CopyEntered!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            destination!.Dispose();
            destinationBackend.CopyRelease!.TrySetResult(true);

            Assert.False(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, destination.AcceptedBitmapIdentityForTesting);
            Assert.Equal(0, destinationBackend.OwnedCount);
            Assert.Equal(2, destinationBackend.RetiredCount);
            Assert.Equal(0, destinationBackend.DuplicateRetireCount);
            Assert.False(destinationBackend.RetirementCalledInsideGate);
        }
        finally
        {
            destinationBackend.CopyRelease?.TrySetResult(true);
            try { await result.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            Assert.True(worker.Join(5000));
            destination?.Dispose();
            source?.Dispose();
        }
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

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
        private readonly HashSet<WpfBitmapResource> _owned = [];
        private readonly object _resourceGate = new();
        internal bool ThrowOnCreate { get; set; }
        internal bool ThrowOnBackBuffer { get; init; }
        internal bool ThrowOnFlush { get; set; }
        internal bool ThrowOnDirty { get; set; }
        internal bool ThrowOnUnlock { get; set; }
        internal bool ThrowOnCopy { get; set; }
        internal int OwnedCount { get { lock (_resourceGate) return _owned.Count; } }
        internal int PeakOwnedCount { get { lock (_resourceGate) return _peakOwnedCount; } }
        internal int RetiredCount { get { lock (_resourceGate) return _retiredCount; } }
        internal int DuplicateRetireCount { get { lock (_resourceGate) return _duplicateRetireCount; } }
        internal Func<bool>? RetirementInsideGateProbe { get; set; }
        internal bool RetirementCalledInsideGate { get { lock (_resourceGate) return _retirementCalledInsideGate; } }
        internal TaskCompletionSource<bool>? FlushEntered { get; set; }
        internal TaskCompletionSource<bool>? FlushRelease { get; set; }
        internal TaskCompletionSource<bool>? CopyEntered { get; set; }
        internal TaskCompletionSource<bool>? CopyRelease { get; set; }
        private int _peakOwnedCount;
        private int _retiredCount;
        private int _duplicateRetireCount;
        private bool _retirementCalledInsideGate;

        public WpfBitmapResource Create(WpfPhysicalSize size, double dpiScaleX, double dpiScaleY)
        {
            Stages.Add("create");
            if (ThrowOnCreate) throw new InvalidOperationException("surface create");
            var resource = new WpfBitmapResource(new WriteableBitmap(size.Width, size.Height, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32, null), size.Width, size.Height, size.Width * 4);
            lock (_resourceGate)
            {
                _owned.Add(resource);
                _peakOwnedCount = Math.Max(_peakOwnedCount, _owned.Count);
            }
            return resource;
        }

        public void Retire(WpfBitmapResource resource)
        {
            var insideGate = RetirementInsideGateProbe?.Invoke() == true;
            lock (_resourceGate)
            {
                if (insideGate) _retirementCalledInsideGate = true;
                if (_owned.Remove(resource)) _retiredCount++;
                else _duplicateRetireCount++;
            }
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
            FlushEntered?.TrySetResult(true);
            FlushRelease?.Task.GetAwaiter().GetResult();
        }
        public void AddDirtyRect(WpfBitmapResource resource, Int32Rect rect)
        {
            Stages.Add("dirty");
            if (ThrowOnDirty) throw new InvalidOperationException("dirty");
        }
        public void Unlock(WpfBitmapResource resource)
        {
            Stages.Add("unlock");
            if (ThrowOnUnlock) throw new InvalidOperationException("unlock failure");
        }
        public void Copy(WpfBitmapResource source, WpfBitmapResource destination)
        {
            Stages.Add("copy");
            if (ThrowOnCopy) throw new InvalidOperationException("copy");
            CopyEntered?.TrySetResult(true);
            CopyRelease?.Task.GetAwaiter().GetResult();
        }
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
