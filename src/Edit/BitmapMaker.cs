using System.Drawing.Imaging;
using Encore.Capture;
using Encore.Interop;

namespace Encore.Edit;

/// <summary>Shrinks decoded pictures on the graphics card and hands them to the window as ordinary bitmaps.</summary>
public sealed unsafe class BitmapMaker : IDisposable
{
    readonly Gpu gpu;
    readonly Scaler scaler;
    readonly Timer100ns timer = new();
    nint target, staging;
    public int Width { get; }
    public int Height { get; }

    public BitmapMaker(Gpu gpu, int width, int height)
    {
        this.gpu = gpu; Width = width; Height = height;
        scaler = new Scaler(gpu, width, height, Dxgi.YuvStudio709, Dxgi.RgbFull709);
        target = gpu.CreateTexture(width, height, Dxgi.Bgra8, 0x20);
        staging = gpu.CreateTexture(width, height, Dxgi.Bgra8, 0, usage: 3, cpu: 0x20000);
    }

    /// <summary>srcWidth, srcHeight: the real size of the picture (textures are often a bit bigger).</summary>
    public Bitmap Make(in Picture p, int srcWidth, int srcHeight)
    {
        var b = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        Into(b, p.Texture, p.Slice, srcWidth, srcHeight);
        return b;
    }

    /// <summary>part, fill, over, place: like in Scaler.Draw.</summary>
    public void Into(Bitmap b, nint texture, uint slice, int srcWidth, int srcHeight, RECT? part = null, bool fill = false, nint over = 0, RECT place = default)
    {
        scaler.Draw(texture, slice, srcWidth, srcHeight, target, part, fill, over, place);
        gpu.Copy(staging, target);
        var m = gpu.Map(staging, timer);
        try
        {
            var d = b.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try { for (int y = 0; y < Height; y++) Buffer.MemoryCopy(m.Data + (long)y * m.RowPitch, (byte*)d.Scan0 + (long)y * d.Stride, Width * 4, Width * 4); }
            finally { b.UnlockBits(d); }
        }
        finally { gpu.Unmap(staging); }
    }

    /// <summary>A texture that was laid on top is about to be destroyed.</summary>
    public void Forget(nint texture) => scaler.Forget(texture);

    public void Dispose() { scaler.Dispose(); timer.Dispose(); Com.Release(ref target); Com.Release(ref staging); }
}
