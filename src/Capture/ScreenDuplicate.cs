using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// A second way to see a monitor (desktop duplication). It still gets the picture when an old game takes the whole
/// screen for itself, where the normal capture can go blind. It doesn't see the mouse pointer, so it's only used then.
/// </summary>
public sealed unsafe class ScreenDuplicate : IDisposable
{
    static readonly Guid IidOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");

    [StructLayout(LayoutKind.Sequential)]
    struct FrameInfo { public long Presented, MouseMoved; public uint Count; public int Coalesced, Protected, X, Y, PointerVisible; public uint Metadata, PointerShape; }

    nint dup;

    /// <summary>Null if this monitor can't be seen this way (it belongs to another graphics card, is rotated, or too many programs do it already).</summary>
    public static ScreenDuplicate? TryOpen(Gpu gpu, string device)
    {
        nint dxgi = gpu.DxgiDevice(), adapter = 0;
        try
        {
            nint a = 0;
            if (((delegate* unmanaged<nint, nint*, int>)Com.Vt(dxgi)[7])(dxgi, &a) < 0) return null;   // GetAdapter
            adapter = a;
            var desc = stackalloc byte[96];
            for (uint i = 0; ; i++)
            {
                nint o = 0, o1 = 0;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(adapter)[7])(adapter, i, &o) < 0) return null;   // EnumOutputs
                try
                {
                    if (((delegate* unmanaged<nint, byte*, int>)Com.Vt(o)[7])(o, desc) < 0 || new string((char*)desc) != device) continue;
                    if (*(int*)(desc + 84) is not (0 or 1)) return null;   // comes out sideways
                    if (Com.TryQuery(o, IidOutput1, out o1) < 0) return null;
                    nint d = 0;
                    return ((delegate* unmanaged<nint, nint, nint*, int>)Com.Vt(o1)[22])(o1, gpu.Device, &d) < 0 ? null : new ScreenDuplicate { dup = d };
                }
                finally { Com.Release(ref o1); Com.Release(ref o); }
            }
        }
        finally { Com.Release(ref adapter); Com.Release(ref dxgi); }
    }

    /// <summary>
    /// Hands the newest picture to use, like ScreenCapture does. False if nothing changed. Throws when Windows takes it
    /// away (another mode, another desktop): open it again then.
    /// </summary>
    public bool TakeLatest(Action<nint, int, int, long> use)
    {
        FrameInfo info;
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, uint, FrameInfo*, nint*, int>)Com.Vt(dup)[8])(dup, 0, &info, &res);   // AcquireNextFrame
        if (hr == unchecked((int)0x887A0027)) return false;   // nothing new
        Com.Check(hr, "AcquireNextFrame");
        try
        {
            if (info.Presented == 0) return false;   // only the mouse moved
            var t = Com.Query(res, Gpu.IidTexture2D);
            try { var d = Gpu.Describe(t); use(t, (int)d.Width, (int)d.Height, info.Presented); }
            finally { Com.Release(ref t); }
            return true;
        }
        finally
        {
            Com.Release(ref res);
            ((delegate* unmanaged<nint, int>)Com.Vt(dup)[14])(dup);   // ReleaseFrame. Right away: as long as it's held, nothing new comes in.
        }
    }

    public void Dispose() => Com.Release(ref dup);
}
