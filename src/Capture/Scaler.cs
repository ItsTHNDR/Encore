using System.Runtime.InteropServices;
using Encore.Core;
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
    bool single;            // this video unit takes only one picture at a time
    nint spot, upper;     // for laying the second one on by hand: that part of the target, and the second picture
    Size spotSize, upperSize;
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
        var caps = stackalloc uint[9];
        single = ((delegate* unmanaged<nint, uint*, int>)Com.Vt(e)[9])(e, caps) < 0 || caps[7] < 2 || caps[8] < 2;   // how many pictures at once

        var c = gpu.VideoContext;
        var vt = Com.Vt(c);
        for (uint i = 0; i < (single ? 1 : 2); i++)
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
        if (over != 0 && !single) single = !Blends(gpu, target);
        if (over != 0 && single)
        {
            Draw(source, slice, width, height, target, part, fill);
            LayOn(target, over, place);
            return;
        }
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

    // ---- one on top of the other, by hand ----

    static readonly Dictionary<(long Card, int Format), bool> tried = [];
#if SELFTEST
    /// <summary>Tests can act as if the card couldn't do it.</summary>
    public static volatile bool ByHand;
#endif

    /// <summary>Not every card's video unit can lay a see-through picture on another, and some only say so. It's tried out once.</summary>
    static bool Blends(Gpu gpu, nint like)
    {
#if SELFTEST
        if (ByHand) return false;
#endif
        int format = Gpu.Describe(like).Format;
        lock (tried)
        {
            if (tried.TryGetValue((gpu.Luid, format), out bool works)) return works;
            tried[(gpu.Luid, format)] = true;   // while it's being tried, and that's what's left if something goes wrong
            const int n = 256, half = n / 2;
            bool yuv = format == Dxgi.Nv12;
            nint back = 0, front = 0, target = 0, read = 0;
            using var s = new Scaler(gpu, n, n, Dxgi.YuvStudio709, yuv ? Dxgi.YuvStudio709 : Dxgi.RgbFull709);
            try
            {
                back = gpu.CreateTexture(n, n, Dxgi.Nv12, 0x20);
                front = gpu.CreateTexture(half, half, Dxgi.Bgra8, 0x20);
                target = gpu.CreateTexture(n, n, format, 0x20);
                read = gpu.CreateTexture(n, n, format, 0, usage: 3, cpu: 0x20000);
                // White on dark: a quarter of it solid, a quarter half see-through, the rest not there at all
                var dark = new byte[n * n * 3 / 2];
                dark.AsSpan(0, n * n).Fill(50); dark.AsSpan(n * n).Fill(128);
                var white = new uint[half * half];
                for (int i = 0; i < white.Length; i++) white[i] = (i / half < half / 2 ? i % half < half / 2 ? 255u : 128 : 0) << 24 | 0xFFFFFF;
                fixed (byte* d = dark) gpu.Write(back, (nint)d, n);
                fixed (uint* w = white) gpu.Write(front, (nint)w, half * 4);
                s.Draw(back, 0, n, n, target, null, true, front, new RECT(half, half, n, n));
                gpu.Copy(read, target);
                var m = gpu.Map(read);
                int At(int x, int y) => m.Data[y * m.RowPitch + (yuv ? x : x * 4 + 1)];
                int none = At(20, 20), solid = At(half + 30, half + 30), mid = At(n - 30, half + 30), gone = At(half + 30, n - 30);
                gpu.Unmap(read);
                int top = yuv ? 235 : 255;
                works = solid > top - 12 && Math.Abs(gone - none) < 6 && Math.Abs(mid - (none + top) / 2) < 16 && none < 70;
                if (!works) Log.Write($"{gpu.Name} can't lay one picture on another (format {format}: {none}, {solid}, {mid}, {gone}), doing it by hand");
            }
            catch (NativeError e) { works = false; Log.Write($"{gpu.Name} can't lay one picture on another: {e.Message}"); }
            finally
            {
                s.Reset();
                Com.Release(ref back); Com.Release(ref front); Com.Release(ref target); Com.Release(ref read);
            }
            return tried[(gpu.Luid, format)] = works;
        }
    }

    /// <summary>A texture to read from or change in memory, this big at least once.</summary>
    nint InMemory(ref nint texture, ref Size have, int width, int height, int format)
    {
        if (texture != 0 && have == new Size(width, height)) return texture;
        Com.Release(ref texture);
        have = new(width, height);
        return texture = gpu.CreateTexture(width, height, format, 0, usage: 3, cpu: 0x30000);
    }

    void LayOn(nint target, nint over, RECT place)
    {
        var t = Gpu.Describe(target);
        var o = Gpu.Describe(over);
        bool yuv = t.Format == Dxgi.Nv12;
        // Colors in a video come in blocks of two by two
        int even = yuv ? 1 : 0;
        var r = new RECT(Math.Max(0, place.Left) & ~even, Math.Max(0, place.Top) & ~even, Math.Min((int)t.Width, place.Right + even & ~even), Math.Min((int)t.Height, place.Bottom + even & ~even));
        if (r.Width <= 0 || r.Height <= 0) return;
        var under = InMemory(ref spot, ref spotSize, r.Width, r.Height, t.Format);
        var top = InMemory(ref upper, ref upperSize, (int)o.Width, (int)o.Height, o.Format);
        gpu.CopyPart(under, 0, 0, target, r);
        gpu.Copy(top, over);
        var a = gpu.Map(top);
        var b = gpu.Map(under, 3);
        try
        {
            // Which pixel of the second picture ends up here, or null
            byte* From(int x, int y)
            {
                int sx = x + r.Left - place.Left, sy = y + r.Top - place.Top;
                if (sx < 0 || sy < 0 || sx >= place.Width || sy >= place.Height) return null;
                if (place.Width != (int)o.Width) sx = (int)((sx + 0.5) * o.Width / place.Width);
                if (place.Height != (int)o.Height) sy = (int)((sy + 0.5) * o.Height / place.Height);
                return a.Data + (long)sy * a.RowPitch + sx * 4;
            }
            static byte Mix(int was, double now, double alpha) => (byte)Math.Clamp(was + (now - was) * alpha + 0.5, 0, 255);
            for (int y = 0; y < r.Height; y++)
            {
                byte* line = b.Data + (long)y * b.RowPitch;
                for (int x = 0; x < r.Width; x++)
                {
                    var c = From(x, y);
                    if (c == null || c[3] == 0) continue;
                    double k = c[3] / 255.0;
                    if (yuv) line[x] = Mix(line[x], 16 + 0.1826 * c[2] + 0.6142 * c[1] + 0.0620 * c[0], k);
                    else for (int i = 0; i < 3; i++) line[x * 4 + i] = Mix(line[x * 4 + i], c[i], k);
                }
            }
            for (int y = 0; yuv && y < r.Height; y += 2)
            {
                byte* line = b.Data + (long)(r.Height + y / 2) * b.RowPitch;
                for (int x = 0; x < r.Width; x += 2)
                {
                    double blue = 0, green = 0, red = 0, sum = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        var c = From(x + (i & 1), y + (i >> 1));
                        if (c == null || c[3] == 0) continue;
                        blue += c[0] * c[3]; green += c[1] * c[3]; red += c[2] * c[3]; sum += c[3];
                    }
                    if (sum == 0) continue;
                    blue /= sum; green /= sum; red /= sum;
                    line[x] = Mix(line[x], 128 - 0.1006 * red - 0.3386 * green + 0.4392 * blue, sum / 1020);
                    line[x + 1] = Mix(line[x + 1], 128 + 0.4392 * red - 0.3989 * green - 0.0403 * blue, sum / 1020);
                }
            }
        }
        finally { gpu.Unmap(under); gpu.Unmap(top); }
        gpu.CopyPart(target, r.Left, r.Top, under, new RECT(0, 0, r.Width, r.Height));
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
        Com.Release(ref spot);
        Com.Release(ref upper);
    }

    public void Dispose() => Reset();
}
