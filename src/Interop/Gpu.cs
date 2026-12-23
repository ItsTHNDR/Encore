using System.Runtime.InteropServices;

namespace Encore.Interop;

public static class Dxgi
{
    public const int Bgra8 = 87, Rgba16F = 10, Nv12 = 103;
    // Color spaces
    public const int RgbFull709 = 0, YuvStudio709 = 8, YuvFull709 = 9, YuvStudio601 = 6, Hdr10 = 12, RgbLinear709 = 1;
    /// <summary>The graphics card went away: driver update, crash, reset. Everything on it has to be made again.</summary>
    public static bool IsDeviceLost(int code) => code is unchecked((int)0x887A0005) or unchecked((int)0x887A0006) or unchecked((int)0x887A0007) or unchecked((int)0x887A0020);
}

[StructLayout(LayoutKind.Sequential)]
public struct TextureDesc
{
    public uint Width, Height, MipLevels, ArraySize;
    public int Format;
    public uint SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Mapped { public byte* Data; public uint RowPitch, DepthPitch; }

/// <summary>One graphics device: textures, copies, reading back pixels. Safe to use from more than one thread.</summary>
public sealed unsafe class Gpu : IDisposable
{
    static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid IidMultithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static readonly Guid IidVideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    static readonly Guid IidVideoContext1 = new("a7f026da-a5f8-4487-a564-15e34357651e");
    public static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    public nint Device, Context, VideoDevice, VideoContext;
    public string Name { get; private set; } = "";
    public uint Vendor { get; private set; }
    public bool IsNvidia => Vendor == 0x10DE;

    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(Guid* iid, nint* factory);
    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, int* levels, uint levelCount, uint sdk, nint* device, int* level, nint* context);

    /// <summary>Opens the Nvidia card if there is one, otherwise the first real card.</summary>
    public Gpu()
    {
        nint factory = 0, pick = 0;
        fixed (Guid* g = &IidDxgiFactory1) Com.Check(CreateDXGIFactory1(g, &factory), "CreateDXGIFactory1");
        try
        {
            var desc = stackalloc byte[304];
            for (uint i = 0; ; i++)
            {
                nint a = 0;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(factory)[12])(factory, i, &a) < 0) break;   // EnumAdapters1
                ((delegate* unmanaged<nint, byte*, int>)Com.Vt(a)[8])(a, desc);                                        // GetDesc
                uint vendor = *(uint*)(desc + 256);
                bool software = vendor == 0x1414;
                if (!software && (pick == 0 || (vendor == 0x10DE && Vendor != 0x10DE)))
                {
                    Com.Release(ref pick);
                    pick = a; Vendor = vendor; Name = new string((char*)desc);
                }
                else Com.Release(ref a);
            }
            if (pick == 0) throw new InvalidOperationException("No graphics card found");

            var levels = stackalloc int[] { 0xb100, 0xb000 };
            int got;
            nint dev = 0, ctx = 0;
            Com.Check(D3D11CreateDevice(pick, 0, 0, 0x20 | 0x800 | 0x8, levels, 2, 7, &dev, &got, &ctx), "D3D11CreateDevice");   // BGRA, video, and no driver thread of its own: that one spins and eats a third of a core
            Device = dev; Context = ctx;
        }
        finally { Com.Release(ref pick); Com.Release(ref factory); }

        var mt = Com.Query(Device, IidMultithread);
        ((delegate* unmanaged<nint, int, int>)Com.Vt(mt)[5])(mt, 1);
        Com.Release(ref mt);
        VideoDevice = Com.Query(Device, IidVideoDevice, "Video device");
        VideoContext = Com.Query(Context, IidVideoContext1, "Video context");
    }

    /// <summary>Asks Windows to run our tiny copies ahead of a game that's using the whole card. True if it agreed.</summary>
    public bool RaisePriority()
    {
        var d = Com.Query(Device, IidDxgiDevice);
        int hr = ((delegate* unmanaged<nint, int, int>)Com.Vt(d)[10])(d, 7);
        Com.Release(ref d);
        return hr >= 0;
    }

    public nint DxgiDevice() => Com.Query(Device, IidDxgiDevice);

    public nint CreateTexture(int width, int height, int format, uint bind, uint usage = 0, uint cpu = 0, uint misc = 0, uint array = 1)
    {
        var d = new TextureDesc
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = array, Format = format,
            SampleCount = 1, Usage = usage, BindFlags = bind, CpuAccess = cpu, MiscFlags = misc,
        };
        nint t = 0;
        Com.Check(((delegate* unmanaged<nint, TextureDesc*, nint, nint*, int>)Com.Vt(Device)[5])(Device, &d, 0, &t), "CreateTexture2D");
        return t;
    }

    public static TextureDesc Describe(nint texture)
    {
        TextureDesc d;
        ((delegate* unmanaged<nint, TextureDesc*, void>)Com.Vt(texture)[10])(texture, &d);
        return d;
    }

    public void Copy(nint dst, nint src) => ((delegate* unmanaged<nint, nint, nint, void>)Com.Vt(Context)[47])(Context, dst, src);

    public void CopyRegion(nint dst, nint src, uint srcSlice) =>
        ((delegate* unmanaged<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)Com.Vt(Context)[46])(Context, dst, 0, 0, 0, 0, src, srcSlice, 0);

    /// <summary>Puts pixels from memory on a whole texture.</summary>
    public void Write(nint texture, nint pixels, int stride) => ((delegate* unmanaged<nint, nint, uint, nint, nint, uint, uint, void>)Com.Vt(Context)[48])(Context, texture, 0, 0, pixels, (uint)stride, 0);

    public Mapped Map(nint texture)
    {
        Mapped m;
        Com.Check(((delegate* unmanaged<nint, nint, uint, uint, uint, Mapped*, int>)Com.Vt(Context)[14])(Context, texture, 0, 1, 0, &m), "Map");
        return m;
    }

    /// <summary>Same, but sleeps until the card is done. A plain Map spins the whole time, which costs a third of a core at 60 a second.</summary>
    public Mapped Map(nint texture, Timer100ns timer)
    {
        Flush();
        for (int i = 0; ; i++)
        {
            Mapped m;
            int hr = ((delegate* unmanaged<nint, nint, uint, uint, uint, Mapped*, int>)Com.Vt(Context)[14])(Context, texture, 0, 1, i < 400 ? 0x100000u : 0, &m);
            if (hr != unchecked((int)0x887A000A)) { Com.Check(hr, "Map"); return m; }   // anything but "still drawing"
            timer.Wait(5000);
        }
    }

    public void Unmap(nint texture) => ((delegate* unmanaged<nint, nint, uint, void>)Com.Vt(Context)[15])(Context, texture, 0);

    public void Flush() => ((delegate* unmanaged<nint, void>)Com.Vt(Context)[111])(Context);

    /// <summary>0 while the card is fine, otherwise why it was lost.</summary>
#if SELFTEST
    /// <summary>Tests can act as if the driver crashed.</summary>
    public static volatile bool Crashed;
    public int LostReason => Crashed ? unchecked((int)0x887A0007) : ((delegate* unmanaged<nint, int>)Com.Vt(Device)[39])(Device);
#else
    public int LostReason => ((delegate* unmanaged<nint, int>)Com.Vt(Device)[39])(Device);
#endif

    /// <summary>Copies a BGRA texture into memory, top row first, no padding.</summary>
    public byte[] ReadPixels(nint texture, out int width, out int height)
    {
        var d = Describe(texture);
        width = (int)d.Width; height = (int)d.Height;
        var staging = CreateTexture(width, height, d.Format, 0, usage: 3, cpu: 0x20000);
        try
        {
            Copy(staging, texture);
            var m = Map(staging);
            try
            {
                int row = width * 4;
                var px = new byte[row * height];
                fixed (byte* dst = px)
                    for (int y = 0; y < height; y++) Buffer.MemoryCopy(m.Data + (long)y * m.RowPitch, dst + (long)y * row, row, row);
                return px;
            }
            finally { Unmap(staging); }
        }
        finally { Com.Release(ref staging); }
    }

    // ---- using one again ----

    static readonly Stack<Gpu> idle = [];
    /// <summary>Something on it got stuck, so nobody else should use it.</summary>
    public bool Troubled { get; set; }

    /// <summary>
    /// One that was used before, if there is one. Windows' screen capture leaves something behind in memory for every
    /// new device it's used with, and Encore runs for weeks.
    /// </summary>
    public static Gpu Borrow()
    {
        lock (idle)
            while (idle.TryPop(out var g))
            {
                if (g.LostReason == 0) return g;
                g.Dispose();
            }
        return new Gpu();
    }

    /// <summary>Done with it, and nothing went wrong. After trouble, Dispose it instead: a new one is the better bet.</summary>
    public void GiveBack()
    {
        ((delegate* unmanaged<nint, void>)Com.Vt(Context)[110])(Context);   // ClearState
        Flush();
        lock (idle) if (idle.Count < 2 && !Troubled && LostReason == 0) { idle.Push(this); return; }
        Dispose();
    }

    public void Dispose()
    {
        Com.Release(ref VideoContext);
        Com.Release(ref VideoDevice);
        if (Context != 0) { ((delegate* unmanaged<nint, void>)Com.Vt(Context)[110])(Context); Flush(); }
        Com.Release(ref Context);
        Com.Release(ref Device);
    }
}
