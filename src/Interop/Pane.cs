using System.Runtime.InteropServices;

namespace Encore.Interop;

/// <summary>
/// A picture from the graphics card right on a window: above what the window paints by itself, below the controls in it.
/// It never goes through normal memory, so even a big one can change 60 times a second and more. Smaller see-through
/// pictures can lie on top of it. All of this is for one thread.
/// </summary>
public sealed unsafe class Pane : IDisposable
{
    static readonly Guid IidFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0"), IidComposition = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

    [StructLayout(LayoutKind.Sequential)]
    struct ChainDesc { public uint Width, Height; public int Format, Stereo; public uint SampleCount, SampleQuality, Usage, Buffers; public int Scaling, Effect, Alpha; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct Box { public uint Left, Top, Front, Right, Bottom, Back; }

    [DllImport("dcomp.dll")] static extern int DCompositionCreateDevice(nint dxgiDevice, Guid* iid, nint* device);

    readonly Gpu gpu;
    nint device, target, root, video, chain, buffer;
    int width, height;
    bool shown;

    sealed class Layer { public nint Visual, Surface; public Size Size; }
    readonly Dictionary<string, Layer> layers = [];

    public Pane(Gpu gpu, nint window)
    {
        this.gpu = gpu;
        var dxgi = gpu.DxgiDevice();
        nint d = 0;
        try { fixed (Guid* g = &IidComposition) Com.Check(DCompositionCreateDevice(dxgi, g, &d), "DirectComposition"); }
        finally { Com.Release(ref dxgi); }
        device = d;
        try
        {
            nint t = 0;
            Com.Check(((delegate* unmanaged<nint, nint, int, nint*, int>)Com.Vt(device)[6])(device, window, 0, &t), "CreateTargetForHwnd");
            target = t;
            root = Visual();
            video = Visual();
            Com.Check(((delegate* unmanaged<nint, nint, int, nint, int>)Com.Vt(root)[16])(root, video, 0, 0), "AddVisual");
        }
        catch { Dispose(); throw; }
    }

    nint Visual() { nint v = 0; Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(device)[7])(device, &v), "CreateVisual"); return v; }
    static void Move(nint visual, Point to)
    {
        ((delegate* unmanaged<nint, float, int>)Com.Vt(visual)[4])(visual, to.X);
        ((delegate* unmanaged<nint, float, int>)Com.Vt(visual)[6])(visual, to.Y);
    }

    // ---- the picture ----

    /// <summary>Where the next picture has to be drawn, in this size. Before asking for another size, let go of everything that was made for the last one.</summary>
    public nint Next(int w, int h)
    {
        if (buffer != 0 && w == width && h == height) return buffer;
        Com.Release(ref buffer);
        if (chain == 0)
        {
            var desc = new ChainDesc { Width = (uint)w, Height = (uint)h, Format = Dxgi.Bgra8, SampleCount = 1, Usage = 0x20, Buffers = 3, Scaling = 0, Effect = 3, Alpha = 3 };
            nint dxgi = gpu.DxgiDevice(), adapter = 0, factory = 0, c = 0;
            try
            {
                Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(dxgi)[7])(dxgi, &adapter), "GetAdapter");
                fixed (Guid* g = &IidFactory2) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(adapter)[6])(adapter, g, &factory), "DXGI factory");
                Com.Check(((delegate* unmanaged<nint, nint, ChainDesc*, nint, nint*, int>)Com.Vt(factory)[24])(factory, gpu.Device, &desc, 0, &c), "CreateSwapChainForComposition");
                chain = c;
            }
            finally { Com.Release(ref factory); Com.Release(ref adapter); Com.Release(ref dxgi); }
            Com.Check(((delegate* unmanaged<nint, nint, int>)Com.Vt(video)[15])(video, chain), "SetContent");
        }
        else
        {
            gpu.Flush();
            Com.Check(((delegate* unmanaged<nint, uint, uint, uint, int, uint, int>)Com.Vt(chain)[13])(chain, 0, (uint)w, (uint)h, 0, 0), "ResizeBuffers");
        }
        nint b = 0;
        fixed (Guid* g = &Gpu.IidTexture2D) Com.Check(((delegate* unmanaged<nint, uint, Guid*, nint*, int>)Com.Vt(chain)[9])(chain, 0, g, &b), "Swap chain buffer");
        width = w; height = h;
        return buffer = b;
    }

    /// <summary>Puts what was drawn on the screen with the monitor's next refresh.</summary>
    public void Show() => Com.Check(((delegate* unmanaged<nint, uint, uint, int>)Com.Vt(chain)[8])(chain, 0, 0), "Present");

    /// <summary>Where on the window it is. Counts from the next Commit on.</summary>
    public void Move(Point to) => Move(video, to);

    // ---- on top of it ----

    /// <summary>Lays a see-through picture on top, or changes it. The pixels are BGRA with the color already multiplied by the alpha.</summary>
    public void Put(string id, Point at, Size size, nint pixels, int stride)
    {
        if (!layers.TryGetValue(id, out var l))
        {
            l = layers[id] = new Layer { Visual = Visual() };
            Com.Check(((delegate* unmanaged<nint, nint, int, nint, int>)Com.Vt(root)[16])(root, l.Visual, 0, 0), "AddVisual");   // below nothing, that's how "on top" is said
        }
        if (l.Size != size)
        {
            Com.Release(ref l.Surface);
            nint s = 0;
            Com.Check(((delegate* unmanaged<nint, uint, uint, int, int, nint*, int>)Com.Vt(device)[8])(device, (uint)size.Width, (uint)size.Height, Dxgi.Bgra8, 1, &s), "CreateSurface");
            l.Surface = s; l.Size = size;
            Com.Check(((delegate* unmanaged<nint, nint, int>)Com.Vt(l.Visual)[15])(l.Visual, s), "SetContent");
        }
        nint t = 0; Point off;
        fixed (Guid* g = &Gpu.IidTexture2D) Com.Check(((delegate* unmanaged<nint, RECT*, Guid*, nint*, Point*, int>)Com.Vt(l.Surface)[3])(l.Surface, null, g, &t, &off), "BeginDraw");
        try
        {
            var b = new Box { Left = (uint)off.X, Top = (uint)off.Y, Right = (uint)(off.X + size.Width), Bottom = (uint)(off.Y + size.Height), Back = 1 };
            ((delegate* unmanaged<nint, nint, uint, Box*, nint, uint, uint, void>)Com.Vt(gpu.Context)[48])(gpu.Context, t, 0, &b, pixels, (uint)stride, 0);
        }
        finally { Com.Release(ref t); ((delegate* unmanaged<nint, int>)Com.Vt(l.Surface)[4])(l.Surface); }
        Move(l.Visual, at);
    }

    public void Take(string id)
    {
        if (!layers.Remove(id, out var l)) return;
        ((delegate* unmanaged<nint, nint, int>)Com.Vt(root)[17])(root, l.Visual);
        Com.Release(ref l.Surface); Com.Release(ref l.Visual);
    }

    // ---- all of it ----

    /// <summary>In sight or not. Counts from the next Commit on.</summary>
    public bool Shown
    {
        get => shown;
        set { if (shown == value) return; shown = value; Com.Check(((delegate* unmanaged<nint, nint, int>)Com.Vt(target)[3])(target, value ? root : 0), "SetRoot"); }
    }

    public void Commit() => Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(device)[3])(device), "Commit");

    public void Dispose()
    {
        if (shown && target != 0) { ((delegate* unmanaged<nint, nint, int>)Com.Vt(target)[3])(target, 0); ((delegate* unmanaged<nint, int>)Com.Vt(device)[3])(device); }
        foreach (var l in layers.Values) { Com.Release(ref l.Surface); Com.Release(ref l.Visual); }
        layers.Clear();
        Com.Release(ref buffer); Com.Release(ref video); Com.Release(ref root); Com.Release(ref target); Com.Release(ref chain); Com.Release(ref device);
    }
}
