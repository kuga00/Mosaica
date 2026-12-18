using System.Threading;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class FrameContractExtendedTests
{
    [Fact]
    public void P9_5a_OwnedSurfaceDiagnosticsCountCreateAndDisposeWithoutChangingBorrowedOwnership()
    {
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using (var owned = SkiaRenderSurface.CreateOwned(4, 4, diagnostics))
        {
            Assert.True(owned.IsOwned);
            Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
            Assert.Equal(0, diagnostics.NativeSurfaceDisposeCount);
        }
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);

        using var native = SKSurface.Create(new SKImageInfo(4, 4));
        using var borrowed = SkiaRenderSurface.Borrow(native.Canvas,
            new SizeD(4, 4), new PhysicalPoint(0, 0));
        Assert.False(borrowed.IsOwned);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        borrowed.Canvas.Clear(SKColors.Transparent);
        Assert.Equal(1, diagnostics.NativeSurfaceDisposeCount);
    }

    [Fact]
    public void BeginFrame_AppliesTranslateThenScaleThenLogicalClip()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 80),
            new PhysicalPoint(7, 11));
        var renderer = new SkiaTileRenderer();

        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 16), deviceScale: 2.5));

        Assert.Equal(
            ["save", "translate:7:11", "scale:2.5", "clip:0:0:20:16"],
            canvas.Operations.Take(4));
    }

    [Fact]
    public void IdentityBorrowAppliesDeviceScaleAtTwoX()
    {
        using var native = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(40, 40));
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(40, 40),
            new PhysicalPoint(0, 0));

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        Assert.Equal(2, native.Canvas.TotalMatrix.ScaleX);
        Assert.Equal(2, native.Canvas.TotalMatrix.ScaleY);
    }

    [Fact]
    public void CreateOwnedAppliesDeviceScaleAtTwoX()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), deviceScale: 2);

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        Assert.Equal(2, surface.Canvas.TotalMatrix.ScaleX);
        Assert.Equal(2, surface.Canvas.TotalMatrix.ScaleY);
    }

    [Fact]
    public void DeviceScaledBorrowPreservesExistingScaleWithoutApplyingItAgain()
    {
        using var native = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(40, 40));
        native.Canvas.Scale(2);
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(40, 40),
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        Assert.Equal(2, native.Canvas.TotalMatrix.ScaleX);
        Assert.Equal(2, native.Canvas.TotalMatrix.ScaleY);
    }

    [Fact]
    public void DeviceScaledBorrowAllowsAnAlreadyScaledTestCanvas()
    {
        var canvas = new TestCanvasAdapter
        {
            TotalMatrix = SKMatrix.CreateScale(2, 2),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(40, 40),
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        Assert.DoesNotContain("scale:2", canvas.Operations);
        Assert.Equal(2, canvas.TotalMatrix.ScaleX);
    }

    [Fact]
    public void DeviceScaledBorrowKeepsAnAlreadyScaledCanvasWhenViewportScaleIsOne()
    {
        var canvas = new TestCanvasAdapter
        {
            TotalMatrix = SKMatrix.CreateScale(2, 2),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(40, 40),
            new PhysicalPoint(0, 0),
            canvasHasDeviceScale: true);

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(40, 40), deviceScale: 1));

        Assert.DoesNotContain("scale:1", canvas.Operations);
        Assert.Equal(2, canvas.TotalMatrix.ScaleX);
        Assert.Equal(2, canvas.TotalMatrix.ScaleY);
    }

    [Fact]
    public void DeviceScaledBorrowConvertsPhysicalViewportOriginToCanvasUnits()
    {
        var canvas = new TestCanvasAdapter
        {
            TotalMatrix = SKMatrix.CreateScale(2, 2),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(64, 64),
            new PhysicalPoint(10, 12),
            canvasHasDeviceScale: true);

        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));

        Assert.Equal(
            ["save", "translate:5:6", "clip:0:0:20:20"],
            canvas.Operations.Take(3));
    }

    [Fact]
    public void DeviceScaledBorrowRejectsNonRepresentableOriginBeforeCanvasTouch()
    {
        var canvas = new TestCanvasAdapter
        {
            TotalMatrix = SKMatrix.CreateScale(float.Epsilon, float.Epsilon),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(64, 64),
            new PhysicalPoint(10, 12),
            canvasHasDeviceScale: true);
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2);
        var operationsBefore = canvas.Operations.ToArray();
        var saveCountBefore = canvas.SaveCount;

        SkiaRenderFrame? unexpectedFrame = null;
        Exception? exception = null;
        try
        {
            unexpectedFrame = renderer.BeginFrame(surface, viewport);
        }
        catch (Exception caught)
        {
            exception = caught;
        }
        finally
        {
            unexpectedFrame?.Dispose();
        }

        if (exception is null)
        {
            Assert.Fail(
                $"non-representable origin was accepted; operations=[{string.Join(",", canvas.Operations)}], "
                + $"saveCount={canvas.SaveCount}, faulted={surface.IsFaulted}");
        }

        var originException = Assert.IsType<ArgumentOutOfRangeException>(exception);
        Assert.Contains("finite float", originException.Message, StringComparison.Ordinal);
        Assert.Equal(operationsBefore, canvas.Operations);
        Assert.Equal(saveCountBefore, canvas.SaveCount);
        Assert.False(surface.IsFaulted);

        canvas.TotalMatrix = SKMatrix.CreateScale(2, 2);
        using var reopened = renderer.BeginFrame(surface, viewport);
        Assert.False(reopened.IsNoOp);
        Assert.Equal(["translate:5:6"], canvas.Operations.Skip(1).Take(1));
    }

    [Fact]
    public void DeviceScaledBorrowRejectsNonScaleStartMatrices()
    {
        var invalidMatrices = new[]
        {
            ("rotation", SKMatrix.CreateRotationDegrees(15), false),
            ("skew", SKMatrix.CreateSkew(0.25f, 0), false),
            ("perspective", new SKMatrix
            {
                ScaleX = 2,
                ScaleY = 2,
                Persp0 = 0.01f,
                Persp2 = 1,
            }, false),
            ("non-uniform", SKMatrix.CreateScale(2, 3), false),
            ("zero-scale", SKMatrix.CreateScale(0, 0), false),
            ("negative-scale", SKMatrix.CreateScale(-2, -2), false),
            ("nan-scale", SKMatrix.CreateScale(float.NaN, float.NaN), false),
            ("infinite-scale", SKMatrix.CreateScale(float.PositiveInfinity, float.PositiveInfinity), false),
            ("translation-outside-clip", CreateTranslatedScale(65, 0), true),
        };

        foreach (var (name, matrix, isTranslationClipFailure) in invalidMatrices)
        {
            var canvas = new TestCanvasAdapter
            {
                TotalMatrix = matrix,
                DeviceClipBounds = new SKRectI(0, 0, 100, 100),
            };
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(40, 40),
                new PhysicalPoint(0, 0),
                canvasHasDeviceScale: true);

            var exception = Assert.Throws<InvalidOperationException>(() =>
            {
                using var frame = new SkiaTileRenderer().BeginFrame(
                    surface,
                    SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2));
            });

            if (!isTranslationClipFailure)
            {
                Assert.Contains(
                    "device-scaled borrowed canvas start matrix contract violation",
                    exception.Message,
                    StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("device-scaled borrowed canvas start matrix contract violation", exception.Message);
            }

            Assert.True(exception.Message.Length > 0, $"invalid matrix case {name} should be diagnosed");
        }
    }

    private static SKMatrix CreateTranslatedScale(float x, float y)
    {
        var matrix = SKMatrix.CreateScale(2, 2);
        matrix.TransX = x;
        matrix.TransY = y;
        return matrix;
    }

    [Fact]
    public void BeginFrame_ClipFailureRollsBackAndReleasesClaim()
    {
        var canvas = new TestCanvasAdapter { ThrowOnClip = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
        Assert.Equal(1, canvas.SaveCount);
        Assert.False(surface.IsFaulted);

        canvas.ThrowOnClip = false;
        using var reopened = renderer.BeginFrame(surface, viewport);
        Assert.False(reopened.IsNoOp);
    }

    [Fact]
    public void BeginFrame_SaveFailureDoesNotRestoreBorrowedStack()
    {
        var canvas = new TestCanvasAdapter { ThrowOnSave = true };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
        Assert.Equal(1, canvas.SaveCount);
        Assert.DoesNotContain(canvas.Operations, operation => operation.StartsWith("restore:", StringComparison.Ordinal));

        canvas.ThrowOnSave = false;
        using var reopened = renderer.BeginFrame(surface, viewport);
        Assert.False(reopened.IsNoOp);
    }

    [Fact]
    public void BeginFrame_RollbackFailureFaultsSurfaceButPropagatesOriginalFailure()
    {
        var canvas = new TestCanvasAdapter
        {
            ThrowOnClip = true,
            RestoreFailure = count => count == 1
                ? new InvalidOperationException("injected rollback failure")
                : null,
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20))));

        Assert.Equal("injected clip failure", exception.Message);
        Assert.True(surface.IsFaulted);
        Assert.Equal("injected rollback failure", surface.FaultCause!.Message);
        Assert.Throws<InvalidOperationException>(() =>
            renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20))));
    }

    [Fact]
    public void ActiveFrameExcludesSecondBeginFrame()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        using var first = renderer.BeginFrame(surface, viewport);

        Assert.Throws<InvalidOperationException>(() => renderer.BeginFrame(surface, viewport));
    }

    [Fact]
    public void NoOpDrawDoesNotTouchCanvas()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(20, 20),
            new PhysicalPoint(0, 0));
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(0, 20), zoom: 1024));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));

        Assert.True(frame.IsNoOp);
        Assert.Empty(canvas.Operations);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void FrameCannotBeDrawnFromAnotherThread()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Exception? exception = null;
        var thread = new Thread(() => exception = Record.Exception(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0))));
        thread.Start();
        thread.Join();

        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void DisposedFrameCannotBeDrawn()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        frame.Dispose();

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));
    }

    [Fact]
    public void ActiveFramePreventsSurfaceDispose()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        Assert.Throws<InvalidOperationException>(() => surface.Dispose());
    }

    [Fact]
    public void BorrowedSurfaceDisposeDoesNotDisposeBorrowedCanvas()
    {
        using var native = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(8, 8));
        var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(8, 8),
            new PhysicalPoint(0, 0));

        surface.Dispose();
        native.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        Assert.False(surface.IsOwned);
    }

    [Fact]
    public void PreparedTileKeyPreservesPrepareInputs()
    {
        var style = SkiaTestFixtures.LineStyle();
        var renderer = new SkiaTileRenderer();
        var tile = new TileId(2, 1, 2);
        using var prepared = renderer.PrepareTile(
            "s",
            tile,
            SkiaTestFixtures.LineTile(),
            style,
            new TileContentRevision(42));

        Assert.Equal("s", prepared.Key.SourceId);
        Assert.Equal(tile, prepared.Key.Tile);
        Assert.Equal(new TileContentRevision(42), prepared.Key.ContentRevision);
        Assert.Equal(style.Revision, prepared.Key.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, prepared.Key.BackendKind);
    }

    [Fact]
    public void PlacementTileMismatchIsRejected()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        using var frame = renderer.BeginFrame(surface, viewport);
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Assert.Throws<ArgumentException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(1, 0, 1), 0)));
    }

    [Fact]
    public void PreparedTileDisposeIsIdempotentAndDrawAfterDisposeIsRejected()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        prepared.Dispose();
        prepared.Dispose();

        Assert.Throws<ObjectDisposedException>(() => renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TwoSurfacesCanDrawTheSamePreparedTileConcurrently()
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        using var surfaceA = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        using var surfaceB = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
        var gate = new Barrier(2);

        var taskA = Task.Run(() =>
        {
            using var frame = renderer.BeginFrame(surfaceA, viewport);
            gate.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        });
        var taskB = Task.Run(() =>
        {
            using var frame = renderer.BeginFrame(surfaceB, viewport);
            gate.SignalAndWait();
            renderer.DrawTile(frame, prepared, new TilePlacement(new TileId(0, 0, 0), 0));
        });

        await Task.WhenAll(taskA, taskB);
        Assert.False(prepared.IsDisposed);
    }
}
