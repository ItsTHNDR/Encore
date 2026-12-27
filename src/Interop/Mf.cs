using System.Runtime.InteropServices;

namespace Encore.Interop;

/// <summary>The few pieces of Windows' Media Foundation used here: encoding sound and video, and reading clips back in the editor.</summary>
public static unsafe class Mf
{
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(nint* sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint max, nint* buffer);
    [DllImport("mfplat.dll")] static extern int MFCreateDXGISurfaceBuffer(Guid* iid, nint surface, uint slice, int bottomUp, nint* buffer);
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(nint* type);
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(nint* attributes, uint size);

    public const int NeedMoreInput = unchecked((int)0xC00D6D72), StreamChange = unchecked((int)0xC00D6D61);

    static readonly Lazy<bool> started = new(() => { Com.RoInitialize(1); Com.Check(MFStartup(0x00020070, 0), "Media Foundation"); return true; });
    public static void Start() => _ = started.Value;

    static Guid Fmt(uint tag) => new(tag, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);
    public static readonly Guid Audio = new("73647561-0000-0010-8000-00aa00389b71"), Video = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid H264 = Fmt(0x34363248), Hevc = Fmt(0x43564548), Nv12 = Fmt(0x3231564e), Rgb32 = Fmt(0x16), Argb32 = Fmt(0x15), Aac = Fmt(0x1610), Float = Fmt(3), Pcm = Fmt(1);

    public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d"), FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    public static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d"), BytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    public static readonly Guid AacPayload = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188"), AacProfile = new("7632f0e6-9538-4d61-acda-ea29c8c14456");

    public static readonly Guid AverageBitRate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036"), SequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    static readonly Guid Interlacing = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"), PixelShape = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid Primaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935"), Transfer = new("5fb0fce9-be5c-4935-a811-ec838f8eed93"), Matrix = new("3e23d450-2c75-4d25-a00e-b91670d12327"), Range = new("c21b8ee5-b956-4071-8daf-325edf5cab11");

    public static nint MediaType() { nint t = 0; Com.Check(MFCreateMediaType(&t), "MFCreateMediaType"); return t; }
    public static nint Attributes(uint size) { nint a = 0; Com.Check(MFCreateAttributes(&a, size), "MFCreateAttributes"); return a; }

    public static void Set(nint a, in Guid key, uint v) { fixed (Guid* k = &key) Com.Check(((delegate* unmanaged<nint, Guid*, uint, int>)Com.Vt(a)[21])(a, k, v), "SetUINT32"); }
    public static void Set64(nint a, in Guid key, ulong v) { fixed (Guid* k = &key) Com.Check(((delegate* unmanaged<nint, Guid*, ulong, int>)Com.Vt(a)[22])(a, k, v), "SetUINT64"); }
    public static void Set(nint a, in Guid key, in Guid v) { fixed (Guid* k = &key, g = &v) Com.Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Com.Vt(a)[24])(a, k, g), "SetGUID"); }
    public static void Set(nint a, in Guid key, byte[] v) { fixed (Guid* k = &key) fixed (byte* b = v) Com.Check(((delegate* unmanaged<nint, Guid*, byte*, uint, int>)Com.Vt(a)[26])(a, k, b, (uint)v.Length), "SetBlob"); }
    public static void SetObject(nint a, in Guid key, nint v) { fixed (Guid* k = &key) Com.Check(((delegate* unmanaged<nint, Guid*, nint, int>)Com.Vt(a)[27])(a, k, v), "SetUnknown"); }
    public static uint Get(nint a, in Guid key, uint fallback = 0) { uint v; fixed (Guid* k = &key) return ((delegate* unmanaged<nint, Guid*, uint*, int>)Com.Vt(a)[7])(a, k, &v) < 0 ? fallback : v; }
    public static ulong Get64(nint a, in Guid key, ulong fallback = 0) { ulong v; fixed (Guid* k = &key) return ((delegate* unmanaged<nint, Guid*, ulong*, int>)Com.Vt(a)[8])(a, k, &v) < 0 ? fallback : v; }

    /// <summary>Empty if it isn't there.</summary>
    public static byte[] Bytes(nint a, in Guid key)
    {
        uint n;
        fixed (Guid* k = &key)
        {
            if (((delegate* unmanaged<nint, Guid*, uint*, int>)Com.Vt(a)[14])(a, k, &n) < 0) return [];
            var b = new byte[n];
            fixed (byte* p = b) return ((delegate* unmanaged<nint, Guid*, byte*, uint, uint*, int>)Com.Vt(a)[15])(a, k, p, n, &n) < 0 ? [] : b;
        }
    }

    public static string Text(nint a, in Guid key)
    {
        uint n;
        fixed (Guid* k = &key)
        {
            if (((delegate* unmanaged<nint, Guid*, uint*, int>)Com.Vt(a)[11])(a, k, &n) < 0) return "";
            var s = new char[n + 1];
            fixed (char* p = s) return ((delegate* unmanaged<nint, Guid*, char*, uint, uint*, int>)Com.Vt(a)[12])(a, k, p, n + 1, &n) < 0 ? "" : new string(p, 0, (int)n);
        }
    }

    /// <summary>A kind of video: this format, size and speed, whole frames, square pixels, BT.709 colors in video range.</summary>
    public static nint Picture(in Guid format, int width, int height, int fps, int fpsDen)
    {
        var t = MediaType();
        Set(t, MajorType, Video);
        Set(t, Subtype, format);
        Set64(t, FrameSize, (ulong)width << 32 | (uint)height);
        Set64(t, FrameRate, (ulong)fps << 32 | (uint)fpsDen);
        Set64(t, PixelShape, 1UL << 32 | 1);
        Set(t, Interlacing, 2);
        Set(t, Primaries, 2); Set(t, Transfer, 5); Set(t, Matrix, 1); Set(t, Range, 2);
        return t;
    }

    public static nint Buffer(int bytes) { nint b = 0; Com.Check(MFCreateMemoryBuffer((uint)bytes, &b), "MFCreateMemoryBuffer"); return b; }

    /// <summary>A sample holding a copy of the data. time and duration in 100 ns units.</summary>
    public static nint Sample(void* data, int bytes, long time, long duration)
    {
        var b = Buffer(bytes);
        nint s = 0;
        try
        {
            Com.Check(MFCreateSample(&s), "MFCreateSample");
            if (data != null)
            {
                var p = Lock(b, out _);
                System.Buffer.MemoryCopy(data, p, bytes, bytes);
                Unlock(b);
                SetLength(b, bytes);
            }
            Com.Check(((delegate* unmanaged<nint, nint, int>)Com.Vt(s)[42])(s, b), "AddBuffer");
            ((delegate* unmanaged<nint, long, int>)Com.Vt(s)[36])(s, time);
            ((delegate* unmanaged<nint, long, int>)Com.Vt(s)[38])(s, duration);
            return s;
        }
        catch { Com.Release(ref s); throw; }
        finally { Com.Release(ref b); }
    }

    /// <summary>A sample that is a picture on the graphics card, nothing is copied.</summary>
    public static nint Sample(nint texture, long time, long duration)
    {
        nint b = 0, s = 0;
        try
        {
            fixed (Guid* g = &Gpu.IidTexture2D) Com.Check(MFCreateDXGISurfaceBuffer(g, texture, 0, 0, &b), "MFCreateDXGISurfaceBuffer");
            uint most;
            if (((delegate* unmanaged<nint, uint*, int>)Com.Vt(b)[7])(b, &most) >= 0) SetLength(b, (int)most);   // some drivers take 0 bytes for an empty picture
            Com.Check(MFCreateSample(&s), "MFCreateSample");
            Com.Check(((delegate* unmanaged<nint, nint, int>)Com.Vt(s)[42])(s, b), "AddBuffer");
            ((delegate* unmanaged<nint, long, int>)Com.Vt(s)[36])(s, time);
            ((delegate* unmanaged<nint, long, int>)Com.Vt(s)[38])(s, duration);
            return s;
        }
        catch { Com.Release(ref s); throw; }
        finally { Com.Release(ref b); }
    }

    public static byte* Lock(nint buffer, out int length)
    {
        byte* p; uint max, cur;
        Com.Check(((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Com.Vt(buffer)[3])(buffer, &p, &max, &cur), "Buffer lock");
        length = (int)cur;
        return p;
    }
    public static void Unlock(nint buffer) => ((delegate* unmanaged<nint, int>)Com.Vt(buffer)[4])(buffer);
    public static void SetLength(nint buffer, int length) => ((delegate* unmanaged<nint, uint, int>)Com.Vt(buffer)[6])(buffer, (uint)length);
    public static nint BufferOf(nint sample) { nint b = 0; Com.Check(((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(sample)[40])(sample, 0, &b), "GetBufferByIndex"); return b; }
    /// <summary>All of a sample's data as one block of memory.</summary>
    public static nint Joined(nint sample) { nint b = 0; Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(sample)[41])(sample, &b), "ConvertToContiguousBuffer"); return b; }
    public static long TimeOf(nint sample) => TimeOf(sample, out long t) ? t : 0;
    public static bool TimeOf(nint sample, out long time) { long t; bool has = ((delegate* unmanaged<nint, long*, int>)Com.Vt(sample)[35])(sample, &t) >= 0; time = has ? t : 0; return has; }
}
