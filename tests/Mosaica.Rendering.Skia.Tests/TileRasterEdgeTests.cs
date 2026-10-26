using System.Runtime.InteropServices;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileRasterEdgeTests
{
    [Theory]
    [InlineData(SKColorType.Rgba8888)]
    [InlineData(SKColorType.Bgra8888)]
    public void ExtendsOnlyGeometricRemainderWithIndependentXYAndCorner(SKColorType type)
    {
        foreach(var p in new[]{512d,896d,1267.1353518862932,1266.9999,1267.0001,1267.4999,1267.5001})
        foreach(var stride in new[]{0,16})
        {
            var layout=new TileRasterLayout(12,12,p/512);
            var n=layout.PixelSide; var rowBytes=n*4+stride;
            var bytes=new byte[rowBytes*n];
            var last=layout.LastCoreCenter;
            for(var y=0;y<=last;y++) for(var x=0;x<=last;x++)
            {
                var offset=y*rowBytes+x*4;
                var alpha=(byte)((x*7+y*11)%256);
                bytes[offset]=(byte)Math.Min(alpha,(x*13)%256);
                bytes[offset+1]=(byte)Math.Min(alpha,(y*17)%256);
                bytes[offset+2]=(byte)Math.Min(alpha,(x*19+y*23)%256);
                bytes[offset+3]=alpha;
            }
            // Unique corner and transparent core-edge pixel detect wrong source and alpha filling.
            bytes[last*rowBytes+last*4]=51; bytes[last*rowBytes+last*4+1]=37;
            bytes[last*rowBytes+last*4+2]=11; bytes[last*rowBytes+last*4+3]=73;
            Array.Clear(bytes,10*rowBytes+last*4,4);
            var storage=Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes,0,storage,bytes.Length);
                using var surface=SKSurface.Create(new SKImageInfo(n,n,type,SKAlphaType.Premul),storage,rowBytes)!;
                using var before=surface.Snapshot();
                using var original=SKBitmap.FromImage(before);
                TileRasterEdge.Extend(surface,layout);
                using var after=surface.Snapshot(); using var actual=SKBitmap.FromImage(after);
                using var preserved=SKBitmap.FromImage(before);
                Assert.Equal(original.Bytes,preserved.Bytes);
                var expected=original.Bytes; var source=original.Bytes;
                for(var y=0;y<n;y++) for(var x=0;x<n;x++)
                    if(x+.5>=p || y+.5>=p)
                        Array.Copy(source,(Math.Min(y,last)*n+Math.Min(x,last))*4,expected,(y*n+x)*4,4);
                Assert.Equal(expected,actual.Bytes);
            }
            finally { Marshal.FreeHGlobal(storage); }
        }
    }

    [Theory]
    [InlineData(false,0)] [InlineData(false,1)] [InlineData(false,2)]
    [InlineData(true,0)] [InlineData(true,1)] [InlineData(true,2)]
    public void EveryCopyAndDrawFailureReleasesAllOwnedStrips(bool draw,int failAt)
    {
        var layout=new TileRasterLayout(12.5,12,1.75);
        using var surface=SKSurface.Create(new SKImageInfo(layout.PixelSide,layout.PixelSide,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        surface.Canvas.Clear(new SKColor(30,60,90,128));
        var strips=new List<SKImage>();
        var fault=new InvalidOperationException("injected");
        var hooks=new TileRasterEdgeHooks {
            BeforeCopy=i=> { if(!draw && i==failAt) throw fault; },
            AfterCopy=strips.Add,
            BeforeDraw=i=> { if(draw && i==failAt) throw fault; }
        };
        Assert.Same(fault,Assert.Throws<InvalidOperationException>(()=>TileRasterEdge.Extend(surface,layout,hooks)));
        Assert.All(strips,image=>Assert.Equal(IntPtr.Zero,image.Handle));
        Assert.Equal(SKMatrix.Identity,surface.Canvas.TotalMatrix);
    }

    [Theory]
    [InlineData(1,512)] [InlineData(1.25,640)] [InlineData(1.75,896)] [InlineData(2,1024)]
    public void StandardDpiHasNoEdgeAllocation(double dpi,int side)
    {
        var layout=new TileRasterLayout(12,12,dpi);
        Assert.Equal(side,layout.PixelSide); Assert.Equal(4L*side*side,layout.PixelBytes);
        Assert.Equal(0,layout.ScratchPixelBytes);
        using var surface=SKSurface.Create(new SKImageInfo(side,side,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        TileRasterEdge.Extend(surface,layout,new TileRasterEdgeHooks { BeforeCopy=_=>throw new Exception("unexpected") });
    }
}
