using System.Runtime.InteropServices;

namespace Encore.Interop;

/// <summary>Something from Windows or the graphics card said no. Keeps the error code so callers can tell cases apart.</summary>
public sealed class NativeError(int code, string what) : Exception($"{what} failed (0x{code:X8})")
{
    public int Code => code;
}

/// <summary>
/// Bare COM: pointers are plain nint and methods are called by their slot number. No runtime wrappers, so nothing
/// waits on the garbage collector and per-frame calls cost nothing. Slots and ids come from the Windows SDK headers.
/// </summary>
public static unsafe class Com
{
    public static readonly Guid IUnknown = new("00000000-0000-0000-c000-000000000046");
    public static readonly Guid IAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");

    public static void** Vt(nint p) => *(void***)p;

    public static int Check(int hr, string what) => hr >= 0 ? hr : throw new NativeError(hr, what);

    public static nint Query(nint p, in Guid iid, string what = "QueryInterface")
    {
        Check(TryQuery(p, iid, out var r), what);
        return r;
    }

    public static int TryQuery(nint p, in Guid iid, out nint result)
    {
        nint r = 0;
        int hr;
        fixed (Guid* g = &iid) hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(p)[0])(p, g, &r);
        result = hr >= 0 ? r : 0;
        return hr;
    }

    public static void AddRef(nint p) => ((delegate* unmanaged<nint, uint>)Vt(p)[1])(p);

    public static void Release(ref nint p)
    {
        var x = p;
        p = 0;
        if (x != 0) ((delegate* unmanaged<nint, uint>)Vt(x)[2])(x);
    }

    public static nint Create(in Guid clsid, in Guid iid, string what)
    {
        nint r = 0;
        fixed (Guid* c = &clsid, i = &iid) Check(CoCreateInstance(c, 0, 0x17, i, &r), what);
        return r;
    }

    [DllImport("ole32.dll")] static extern int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);
    [DllImport("ole32.dll")] public static extern void CoTaskMemFree(nint p);
    [DllImport("combase.dll")] public static extern int RoInitialize(int type);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string s, int length, out nint h);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint h);
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint classId, Guid* iid, nint* factory);

    /// <summary>The factory of a Windows Runtime class (that's how the screen capture API is reached).</summary>
    public static nint Factory(string className, in Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var h), "WindowsCreateString");
        try
        {
            nint f = 0;
            fixed (Guid* g = &iid) Check(RoGetActivationFactory(h, g, &f), className);
            return f;
        }
        finally { WindowsDeleteString(h); }
    }
}

/// <summary>
/// A tiny COM object made in C# that has one method after the usual three, for the few Windows calls that want to
/// call us back. It lives as long as Windows holds it.
/// </summary>
public sealed unsafe class Callback
{
    struct Layout { public nint* Vtbl; public nint Self; public int Refs; }

    readonly Guid iid;
    readonly Action<nint, nint> invoke;

    Callback(Guid iid, Action<nint, nint> invoke) { this.iid = iid; this.invoke = invoke; }

    static readonly nint* Table = MakeTable();

    static nint* MakeTable()
    {
        var t = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
        t[0] = (nint)(delegate* unmanaged<Layout*, Guid*, nint*, int>)&QueryInterface;
        t[1] = (nint)(delegate* unmanaged<Layout*, uint>)&AddRef;
        t[2] = (nint)(delegate* unmanaged<Layout*, uint>)&Release;
        t[3] = (nint)(delegate* unmanaged<Layout*, nint, nint, int>)&Invoke;
        return t;
    }

    /// <summary>Makes the object with one reference, which the caller releases when done handing it over.</summary>
    public static nint Create(in Guid iid, Action<nint, nint> invoke)
    {
        var o = (Layout*)NativeMemory.Alloc((nuint)sizeof(Layout));
        o->Vtbl = Table;
        o->Self = GCHandle.ToIntPtr(GCHandle.Alloc(new Callback(iid, invoke)));
        o->Refs = 1;
        return (nint)o;
    }

    static Callback Me(Layout* o) => (Callback)GCHandle.FromIntPtr(o->Self).Target!;

    [UnmanagedCallersOnly]
    static int QueryInterface(Layout* o, Guid* want, nint* result)
    {
        if (*want == Com.IUnknown || *want == Com.IAgileObject || *want == Me(o).iid)
        {
            Interlocked.Increment(ref o->Refs);
            *result = (nint)o;
            return 0;
        }
        *result = 0;
        return unchecked((int)0x80004002);   // E_NOINTERFACE
    }

    [UnmanagedCallersOnly] static uint AddRef(Layout* o) => (uint)Interlocked.Increment(ref o->Refs);

    [UnmanagedCallersOnly]
    static uint Release(Layout* o)
    {
        int left = Interlocked.Decrement(ref o->Refs);
        if (left == 0) { GCHandle.FromIntPtr(o->Self).Free(); NativeMemory.Free(o); }
        return (uint)left;
    }

    [UnmanagedCallersOnly]
    static int Invoke(Layout* o, nint a, nint b)
    {
        try { Me(o).invoke(a, b); } catch { }   // an exception must never cross back into Windows
        return 0;
    }
}
