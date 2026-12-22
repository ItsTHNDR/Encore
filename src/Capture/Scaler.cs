using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// Turns a picture into the size and color format the encoder (or the preview) wants, on the graphics card's own video
/// unit. Keeps the shape: a picture that doesn't fit gets black bars, never stretched.
/// </summary>
public sealed unsafe class Scaler(Gpu gpu, int outWidth, int outHeight, int inColor, int outColor) : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct ContentDesc { public int FrameFormat; public uint InNum, InDen, InWidth, InHeight, OutNum, OutDen, OutWidth, OutHeight; public int Usage; }
    [StructLayout(LayoutKind.Sequential)]
    struct InputDesc { public uint FourCC; public int Dimension; public uint Mip, Slice; }
    [StructLayout(LayoutKind.Sequential)]
    struct OutputDesc { public int Dimension; public uint Mip, FirstSlice, Slices; }
    [StructLayout(LayoutKind.Sequential)]
    struct Stream { public int Enable; public uint OutputIndex, InputFrame, Past, Future; public nint PastViews, Input, FutureViews, PastRight, InputRight, FutureRight; }

    nint enumerator, processor;
    uint inW, inH;
    RECT lastSrc;
    readonly Dictionary<nint, nint> outputs = [];

    public int Width => outWidth;
    public int Height => outHeight;

    void Setup(uint w, uint h, RECT src)
    {
        Reset();
        var d = new ContentDesc { InNum = 60, InDen = 1, InWidth = w, InHeight = h, OutNum = 60, OutDen = 1, OutWidth = (uint)outWidth, OutHeight = (uint)outHeight, Usage = 2 };
        nint e = 0, p = 0;
        Com.Check(((delegate* unmanaged<nint, ContentDesc*, nint*, int>)Com.Vt(gpu.VideoDevice)[10])(gpu.VideoDevice, &d, &e), "CreateVideoProcessorEnumerator");
        enumerator = e;
        Com.Check(((delegate* unmanaged<nint, nint, uint, nint*, int>)Com.Vt(gpu.VideoDevice)[4])(gpu.VideoDevice, e, 0, &p), "CreateVideoProcessor");
        processor = p;
        inW = w; inH = h; lastSrc = src;

        var c = gpu.VideoContext;
        var vt = Com.Vt(c);
        ((delegate* unmanaged<nint, nint, uint, int, void>)vt[27])(c, p, 0, 0);            // progressive
        ((delegate* unmanaged<nint, nint, uint, int, void>)vt[37])(c, p, 0, 0);            // no driver "enhancements"
        ((delegate* unmanaged<nint, nint, uint, int, void>)vt[74])(c, p, 0, inColor);
        ((delegate* unmanaged<nint, nint, int, void>)vt[70])(c, p, outColor);
        var black = stackalloc float[] { 0, 0, 0, 1 };
        ((delegate* unmanaged<nint, nint, int, float*, void>)vt[14])(c, p, 0, black);

        var full = new RECT(0, 0, outWidth, outHeight);
        ((delegate* unmanaged<nint, nint, int, RECT*, void>)vt[13])(c, p, 1, &full);
        ((delegate* unmanaged<nint, nint, uint, int, RECT*, void>)vt[30])(c, p, 0, 1, &src);
        var dst = Fit(src.Width, src.Height, outWidth, outHeight);
        ((delegate* unmanaged<nint, nint, uint, int, RECT*, void>)vt[31])(c, p, 0, 1, &dst);
    }

    /// <summary>Biggest spot of the same shape inside the output, centered, on even pixels.</summary>
    public static RECT Fit(int w, int h, int outW, int outH)
    {
        if ((long)w * outH == (long)h * outW) return new(0, 0, outW, outH);
        double s = Math.Min((double)outW / w, (double)outH / h);
        int dw = Math.Clamp((int)Math.Round(w * s / 2) * 2, 2, outW), dh = Math.Clamp((int)Math.Round(h * s / 2) * 2, 2, outH);
        int x = (outW - dw) / 4 * 2, y = (outH - dh) / 4 * 2;
        return new(x, y, x + dw, y + dh);
    }

    nint OutputView(nint texture)
    {
        if (outputs.TryGetValue(texture, out var v)) return v;
        var d = new OutputDesc { Dimension = 1 };
        nint o = 0;
        Com.Check(((delegate* unmanaged<nint, nint, nint, OutputDesc*, nint*, int>)Com.Vt(gpu.VideoDevice)[9])(gpu.VideoDevice, texture, enumerator, &d, &o), "CreateVideoProcessorOutputView");
        return outputs[texture] = o;
    }

    /// <summary>Draws source into target. crop: the part of the source to use, or null for all of width x height.</summary>
    public void Draw(nint source, uint slice, int width, int height, nint target, RECT? crop = null)
    {
        var src = crop ?? new RECT(0, 0, width, height);
        var desc = Gpu.Describe(source);
        if (processor == 0 || inW != desc.Width || inH != desc.Height || src.Left != lastSrc.Left || src.Top != lastSrc.Top || src.Right != lastSrc.Right || src.Bottom != lastSrc.Bottom)
            Setup(desc.Width, desc.Height, src);

        var d = new InputDesc { Dimension = 1, Slice = slice };
        nint view = 0;
        Com.Check(((delegate* unmanaged<nint, nint, nint, InputDesc*, nint*, int>)Com.Vt(gpu.VideoDevice)[8])(gpu.VideoDevice, source, enumerator, &d, &view), "CreateVideoProcessorInputView");
        try
        {
            var s = new Stream { Enable = 1, Input = view };
            Com.Check(((delegate* unmanaged<nint, nint, nint, uint, uint, Stream*, int>)Com.Vt(gpu.VideoContext)[53])(gpu.VideoContext, processor, OutputView(target), 0, 1, &s), "VideoProcessorBlt");
        }
        finally { Com.Release(ref view); }
    }

    /// <summary>Forget views of textures that are about to be destroyed.</summary>
    public void Reset()
    {
        foreach (var v in outputs.Values) { var x = v; Com.Release(ref x); }
        outputs.Clear();
        Com.Release(ref processor);
        Com.Release(ref enumerator);
    }

    public void Dispose() => Reset();
}
