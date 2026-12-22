using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// Live picture of one monitor, through Windows' own screen capture (nothing is injected into games, so anti-cheat has
/// nothing to object to). Windows drops new pictures into a small pool; the reader takes the newest and gives it back.
/// </summary>
public sealed unsafe class ScreenCapture : IDisposable
{
    static readonly Guid IidItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    static readonly Guid IidItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    static readonly Guid IidPoolStatics2 = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");
    static readonly Guid IidDirect3DDevice = new("a37624ab-8d5f-4650-9d3e-9eae3d9bc670");
    static readonly Guid IidDxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    static readonly Guid IidSession2 = new("2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
    static readonly Guid IidSession3 = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");
    static readonly Guid IidSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");
    static readonly Guid IidClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");

    [StructLayout(LayoutKind.Sequential)] public struct Size { public int Width, Height; }

    [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, nint* device);

    const int Buffers = 4;
    nint winrtDevice, item, pool, session;
    Size poolSize;
    readonly int format;

    public Size Current => poolSize;

    /// <summary>minInterval: don't bother us more often than this (100 ns units), so a 220 Hz monitor doesn't cost 220 copies a second.</summary>
    public ScreenCapture(Gpu gpu, nint monitor, bool cursor, long minInterval, int pixelFormat = Dxgi.Bgra8)
    {
        format = pixelFormat;
        try
        {
            Com.RoInitialize(1);   // fine if this thread already did
            var dxgi = gpu.DxgiDevice();
            nint insp = 0;
            try { Com.Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, &insp), "CreateDirect3D11DeviceFromDXGIDevice"); }
            finally { Com.Release(ref dxgi); }
            try { winrtDevice = Com.Query(insp, IidDirect3DDevice); } finally { Com.Release(ref insp); }

            var interop = Com.Factory("Windows.Graphics.Capture.GraphicsCaptureItem", IidItemInterop);
            try
            {
                nint it = 0;
                fixed (Guid* g = &IidItem)
                    Com.Check(((delegate* unmanaged<nint, nint, Guid*, nint*, int>)Com.Vt(interop)[4])(interop, monitor, g, &it), "CreateForMonitor");
                item = it;
            }
            finally { Com.Release(ref interop); }

            Size sz;
            Com.Check(((delegate* unmanaged<nint, Size*, int>)Com.Vt(item)[7])(item, &sz), "Monitor size");
            poolSize = sz;

            var statics = Com.Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IidPoolStatics2);
            try
            {
                nint p = 0;
                Com.Check(((delegate* unmanaged<nint, nint, int, int, Size, nint*, int>)Com.Vt(statics)[6])(statics, winrtDevice, format, Buffers, sz, &p), "CreateFreeThreaded");
                pool = p;
            }
            finally { Com.Release(ref statics); }

            nint s = 0;
            Com.Check(((delegate* unmanaged<nint, nint, nint*, int>)Com.Vt(pool)[10])(pool, item, &s), "CreateCaptureSession");
            session = s;

            Option(IidSession2, x => ((delegate* unmanaged<nint, byte, int>)Com.Vt(x)[7])(x, cursor ? (byte)1 : (byte)0));
            Option(IidSession3, x => ((delegate* unmanaged<nint, byte, int>)Com.Vt(x)[7])(x, 0));                             // no yellow border
            if (minInterval > 0) Option(IidSession5, x => ((delegate* unmanaged<nint, long, int>)Com.Vt(x)[7])(x, minInterval));

            Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(session)[6])(session), "StartCapture");
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Settings that older Windows versions don't have: use them when they're there.</summary>
    void Option(in Guid iid, Func<nint, int> set)
    {
        if (Com.TryQuery(session, iid, out var x) < 0) return;
        set(x);
        Com.Release(ref x);
    }

    /// <summary>
    /// Hands the newest picture to use (texture, width, height, when it was shown). False if nothing changed on screen
    /// since last time. The texture is only valid inside the call.
    /// </summary>
    public bool TakeLatest(Action<nint, int, int, long> use)
    {
        nint newest = 0;
        while (true)
        {
            nint f = 0;
            Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(pool)[7])(pool, &f), "TryGetNextFrame");
            if (f == 0) break;
            GiveBack(ref newest);
            newest = f;
        }
        if (newest == 0) return false;

        nint surface = 0, texture = 0;
        try
        {
            Size size; long time;
            Com.Check(((delegate* unmanaged<nint, Size*, int>)Com.Vt(newest)[8])(newest, &size), "Frame size");
            Com.Check(((delegate* unmanaged<nint, long*, int>)Com.Vt(newest)[7])(newest, &time), "Frame time");
            nint s = 0;
            Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(newest)[6])(newest, &s), "Frame surface");
            surface = s;
            var access = Com.Query(surface, IidDxgiAccess);
            try
            {
                nint t = 0;
                fixed (Guid* g = &Gpu.IidTexture2D) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(access)[3])(access, g, &t), "Frame texture");
                texture = t;
            }
            finally { Com.Release(ref access); }

            // The picture can be smaller than the pool's textures for a moment after the resolution changed
            use(texture, Math.Min(size.Width, poolSize.Width), Math.Min(size.Height, poolSize.Height), time);

            if (size.Width != poolSize.Width || size.Height != poolSize.Height)
            {
                if (size.Width > 0 && size.Height > 0)
                {
                    poolSize = size;
                    Com.Check(((delegate* unmanaged<nint, nint, int, int, Size, int>)Com.Vt(pool)[6])(pool, winrtDevice, format, Buffers, size), "Recreate");
                }
            }
            return true;
        }
        finally
        {
            Com.Release(ref texture);
            Com.Release(ref surface);
            GiveBack(ref newest);
        }
    }

    static void GiveBack(ref nint frame) { Close(frame); Com.Release(ref frame); }

    static void Close(nint p)
    {
        if (p == 0 || Com.TryQuery(p, IidClosable, out var c) < 0) return;
        ((delegate* unmanaged<nint, int>)Com.Vt(c)[6])(c);
        Com.Release(ref c);
    }

    public void Dispose()
    {
        Close(session); Com.Release(ref session);
        Close(pool); Com.Release(ref pool);
        Com.Release(ref item);
        Com.Release(ref winrtDevice);
    }
}
