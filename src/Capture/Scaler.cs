using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// Turns a picture into the size and color format the encoder (or the preview) wants, on the graphics card's own video
/// unit. Keeps the shape: a picture that doesn't fit gets black bars, never stretched. Can lay a second, see-through
/// picture on top.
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
    RECT from, to, overTo;
    readonly Dictionary<nint, nint> outputs = [], overs = [];

    public int Width => outWidth;
    public int Height => outHeight;

    void Setup(uint w, uint h)
    {
        Reset();
        var d = new ContentDesc { InNum = 60, InDen = 1, InWidth = w, InHeight = h, OutNum = 60, OutDen = 1, OutWidth = (uint)outWidth, OutHeight = (uint)outHeight, Usage = 2 };
        nint e = 0, p = 0;
        Com.Check(((delegate* unmanaged<nint, ContentDesc*, nint*, int>)Com.Vt(gpu.VideoDevice)[10])(gpu.VideoDevice, &d, &e), "CreateVideoProcessorEnumerator");
        enumerator = e;
        Com.Check(((delegate* unmanaged<nint, nint, uint, nint*, int>)Com.Vt(gpu.VideoDevice)[4])(gpu.VideoDevice, e, 0, &p), "CreateVideoProcessor");
        processor = p;
        inW = w; inH = h; from = to = overTo = default;

        var c = gpu.VideoContext;
        var vt = Com.Vt(c);
        for (uint i = 0; i < 2; i++)
        {
            ((delegate* unmanaged<nint, nint, uint, int, void>)vt[27])(c, p, i, 0);            // progressive
            ((delegate* unmanaged<nint, nint, uint, int, void>)vt[37])(c, p, i, 0);            // no driver "enhancements"
            ((delegate* unmanaged<nint, nint, uint, int, void>)vt[74])(c, p, i, i == 0 ? inColor : Dxgi.RgbFull709);
        }
        ((delegate* unmanaged<nint, nint, int, void>)vt[70])(c, p, outColor);
        var black = stackalloc float[] { 0, 0, 0, 1 };
        ((delegate* unmanaged<nint, nint, int, float*, void>)vt[14])(c, p, 0, black);

        var full = new RECT(0, 0, outWidth, outHeight);
        ((delegate* unmanaged<nint, nint, int, RECT*, void>)vt[13])(c, p, 1, &full);
    }

    /// <summary>Which part of a picture goes where.</summary>
    void Put(uint stream, RECT part, RECT place)
    {
        var c = gpu.VideoContext;
        ((delegate* unmanaged<nint, nint, uint, int, RECT*, void>)Com.Vt(c)[30])(c, processor, stream, 1, &part);
        ((delegate* unmanaged<nint, nint, uint, int, RECT*, void>)Com.Vt(c)[31])(c, processor, stream, 1, &place);
    }

    /// <summary>Biggest spot of the same shape inside the output, centered, on even pixels.</summary>
    public static RECT Fit(int w, int h, int outW, int outH)
    {
        if ((long)w * outH == (long)h * outW) return new(0, 0, outW, outH);
        double s = Math.Min((double)outW / w, (double)outH / h);
        int dw = Math.Clamp((int)Math.Round(w * s / 2) * 2, 2, outW), dh = Math.Clamp((int)Math.Round(h * s / 2) * 2, 2, outH);
        if (outW - dw <= 2 && outH - dh <= 2) return new(0, 0, outW, outH);   // off by a hair, that's not worth a black line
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

    nint InputView(nint texture, uint slice)
    {
        var d = new InputDesc { Dimension = 1, Slice = slice };
        nint view = 0;
        Com.Check(((delegate* unmanaged<nint, nint, nint, InputDesc*, nint*, int>)Com.Vt(gpu.VideoDevice)[8])(gpu.VideoDevice, texture, enumerator, &d, &view), "CreateVideoProcessorInputView");
        return view;
    }

    /// <summary>
    /// Draws source into target. part: which part of the source to use, or null for all of width x height. fill: all of
    /// the target, even if the shape is a bit off. over: a BGRA texture to lay on top at this place, blended by its alpha.
    /// </summary>
    public void Draw(nint source, uint slice, int width, int height, nint target, RECT? part = null, bool fill = false, nint over = 0, RECT place = default)
    {
        var desc = Gpu.Describe(source);
        if (processor == 0 || inW != desc.Width || inH != desc.Height) Setup(desc.Width, desc.Height);
        var src = part ?? new RECT(0, 0, width, height);
        var dst = fill ? new RECT(0, 0, outWidth, outHeight) : Fit(src.Width, src.Height, outWidth, outHeight);
        if (src != from || dst != to) { Put(0, src, dst); from = src; to = dst; }
        if (over != 0 && place != overTo)
        {
            var o = Gpu.Describe(over);
            Put(1, new RECT(0, 0, (int)o.Width, (int)o.Height), place);
            ((delegate* unmanaged<nint, nint, uint, int, float, void>)Com.Vt(gpu.VideoContext)[32])(gpu.VideoContext, processor, 1, 1, 1);
            overTo = place;
        }

        var streams = stackalloc Stream[2];
        nint view = InputView(source, slice);
        try
        {
            streams[0] = new Stream { Enable = 1, Input = view };
            if (over != 0)
            {
                if (!overs.TryGetValue(over, out var v)) overs[over] = v = InputView(over, 0);
                streams[1] = new Stream { Enable = 1, Input = v };
            }
            Com.Check(((delegate* unmanaged<nint, nint, nint, uint, uint, Stream*, int>)Com.Vt(gpu.VideoContext)[53])(gpu.VideoContext, processor, OutputView(target), 0, over != 0 ? 2u : 1u, streams), "VideoProcessorBlt");
        }
        finally { Com.Release(ref view); }
    }

    /// <summary>Lets go of one texture that's about to be destroyed.</summary>
    public void Forget(nint texture)
    {
        foreach (var views in new[] { outputs, overs }) if (views.Remove(texture, out var v)) Com.Release(ref v);
    }

    /// <summary>Forget views of textures that are about to be destroyed.</summary>
    public void Reset()
    {
        foreach (var v in outputs.Values.Concat(overs.Values)) { var x = v; Com.Release(ref x); }
        outputs.Clear(); overs.Clear();
        Com.Release(ref processor);
        Com.Release(ref enumerator);
    }

    public void Dispose() => Reset();
}
