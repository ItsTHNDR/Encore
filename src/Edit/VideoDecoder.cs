using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>One decoded picture, still on the graphics card. Give it back with Dispose soon: the decoder only has a few.</summary>
public struct Picture : IDisposable
{
    public nint Texture;
    public uint Slice;
    /// <summary>When it's shown, in 100 ns units from the start of the track (before anything the file says to skip).</summary>
    public long Time;
    internal nint Sample;
    public readonly bool Ok => Texture != 0;
    public void Dispose() { Com.Release(ref Texture); Com.Release(ref Sample); }
}

/// <summary>Plays back a clip's video on the graphics card, starting from any frame.</summary>
public sealed unsafe class VideoDecoder : IDisposable
{
    static readonly Guid IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d"), IidDxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    static readonly Guid Decoders = new("d6c02d4b-6833-45b4-971a-05a4b04bab91"), LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    [StructLayout(LayoutKind.Sequential)] struct TypeInfo { public Guid Major, Sub; }
    [StructLayout(LayoutKind.Sequential)] struct OutputData { public uint Stream; public nint Sample; public uint Status; public nint Events; }
    [DllImport("mfplat.dll")] static extern int MFTEnumEx(Guid category, uint flags, TypeInfo* input, TypeInfo* output, nint** list, uint* count);
    [DllImport("mfplat.dll")] static extern int MFCreateDXGIDeviceManager(uint* token, nint* manager);

    readonly Track track;
    readonly byte[] header;
    readonly long[] times;
    readonly bool hevc;
    nint mft, manager;
    int next;
    bool draining, drained;
    byte[] buffer = new byte[1 << 20];

    public Track Track => track;
    public int Width => track.Width;
    public int Height => track.Height;
    public int Count => track.Samples.Count;
    public double Rate => track.Timescale;

    /// <summary>Whether Windows can play HEVC here. It's an extra from the Store that most PCs come with.</summary>
    public static bool HevcWorks { get { try { Mf.Start(); var m = Find(Mf.Hevc); Com.Release(ref m); return true; } catch (NativeError) { return false; } } }

    public VideoDecoder(Gpu gpu, Track video)
    {
        track = video;
        var kind = System.Text.Encoding.ASCII.GetString(video.Entry, 4, 4);
        hevc = kind is "hvc1" or "hev1";
        if (!hevc && kind is not ("avc1" or "avc3")) throw new NotSupportedException($"Encore can't play {kind} video");
        header = SetupOf(video);
        times = new long[video.Samples.Count];
        long at = 0;
        var s = CollectionsMarshal.AsSpan(video.Samples);
        for (int i = 0; i < s.Length; i++) { times[i] = Units(at + s[i].Shift); at += s[i].Duration; }

        Mf.Start();
        try
        {
            mft = Find(hevc ? Mf.Hevc : Mf.H264);
            uint token; nint m = 0;
            Com.Check(MFCreateDXGIDeviceManager(&token, &m), "MFCreateDXGIDeviceManager");
            manager = m;
            Com.Check(((delegate* unmanaged<nint, nint, uint, int>)Com.Vt(m)[7])(m, gpu.Device, token), "ResetDevice");
            Message(2, (nuint)m);   // decode on the card

            nint a = 0;
            if (((delegate* unmanaged<nint, nint*, int>)Com.Vt(mft)[8])(mft, &a) >= 0)
            {
                // Without B-frames nothing has to be put back in order, so don't hold pictures back
                if (video.Table.Shifts.List.Count <= 1) Mf.Set(a, LowLatency, 1);
                Com.Release(ref a);
            }

            var t = Mf.MediaType();
            try
            {
                Mf.Set(t, Mf.MajorType, Mf.Video);
                Mf.Set(t, Mf.Subtype, hevc ? Mf.Hevc : Mf.H264);
                Mf.Set64(t, Mf.FrameSize, (ulong)video.Width << 32 | (uint)video.Height);
                Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[15])(mft, 0, t, 0), "Video decoder input");
            }
            finally { Com.Release(ref t); }
            PickOutput();
            Message(0x10000000, 0);
            Message(0x10000003, 0);
        }
        catch { Dispose(); throw; }
    }

    static nint Find(in Guid codec)
    {
        var want = new TypeInfo { Major = Mf.Video, Sub = codec };
        nint* list = null; uint n = 0;
        Com.Check(MFTEnumEx(Decoders, 0x1 | 0x40, &want, null, &list, &n), "Video decoders");   // plain ones, best first
        nint found = 0;
        for (uint i = 0; i < n; i++)
        {
            var a = list[i];
            if (found == 0) { nint m = 0; fixed (Guid* g = &IidTransform) if (((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(a)[33])(a, g, &m) >= 0) found = m; }   // ActivateObject
            Com.Release(ref a);
        }
        Com.CoTaskMemFree((nint)list);
        return found != 0 ? found : throw new NativeError(unchecked((int)0xC00D5212), "Finding a video decoder");
    }

    void Message(int what, nuint value) => Com.Check(((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, what, value), $"Video decoder message {what:X}");

    void PickOutput()
    {
        for (uint i = 0; ; i++)
        {
            nint t = 0;
            Com.Check(((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Vt(mft)[14])(mft, 0, i, &t), "Video decoder output");
            try
            {
                Guid sub;
                fixed (Guid* k = &Mf.Subtype) Com.Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Com.Vt(t)[10])(t, k, &sub), "Video format");
                if (sub != Mf.Nv12) continue;
                Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[16])(mft, 0, t, 0), "Video decoder output");
                return;
            }
            finally { Com.Release(ref t); }
        }
    }

    /// <summary>The decoder setup data (SPS, PPS) from the file, back in the encoder's own form.</summary>
    public static byte[] SetupOf(Track v)
    {
        var e = v.Entry;
        int at = 86;   // boxes start after the fixed part
        var o = new List<byte>();
        void Unit(int from, int n) { o.AddRange([0, 0, 0, 1]); o.AddRange(e.AsSpan(from, n)); }
        int U16(int p) => e[p] << 8 | e[p + 1];
        while (at + 8 <= e.Length)
        {
            int size = e[at] << 24 | e[at + 1] << 16 | e[at + 2] << 8 | e[at + 3];
            if (size < 8 || at + size > e.Length) break;
            var tag = System.Text.Encoding.ASCII.GetString(e, at + 4, 4);
            int p = at + 8;
            if (tag == "avcC")
            {
                p += 5;
                for (int n = e[p++] & 31; n > 0; n--) { int l = U16(p); Unit(p + 2, l); p += 2 + l; }
                for (int n = e[p++]; n > 0; n--) { int l = U16(p); Unit(p + 2, l); p += 2 + l; }
            }
            else if (tag == "hvcC")
            {
                p += 22;
                for (int sets = e[p++]; sets > 0; sets--)
                {
                    p++;
                    int n = U16(p); p += 2;
                    for (; n > 0; n--) { int l = U16(p); Unit(p + 2, l); p += 2 + l; }
                }
            }
            at += size;
        }
        return [.. o];
    }

    public long Units(long t) => (long)((Int128)t * Clock.Second / track.Timescale);
    /// <summary>When frame i is shown, in 100 ns units of the track.</summary>
    public long TimeOf(int i) => times[i];

    /// <summary>The full picture to start decoding from to get to this moment.</summary>
    public int KeyBefore(long time)
    {
        var keys = track.Table.Keys;
        int lo = 0, hi = keys.Count - 1, best = 0;
        while (lo <= hi) { int m = (lo + hi) / 2; if (times[keys[m]] <= time) { best = m; lo = m + 1; } else hi = m - 1; }
        return keys.Count == 0 ? 0 : keys[best];
    }

    /// <summary>Continues from this full picture.</summary>
    public void Start(int key)
    {
        if (next != 0 || draining) { Message(0, 0); draining = drained = false; }   // flush
        next = key;
    }

    /// <summary>The next picture in the order they're shown. Not Ok at the end.</summary>
    public Picture Next()
    {
        while (true)
        {
            if (drained) return default;
            var o = new OutputData();
            uint status;
            int hr = ((delegate* unmanaged<nint, uint, uint, OutputData*, uint*, int>)Com.Vt(mft)[25])(mft, 0, 1, &o, &status);
            Com.Release(ref o.Events);
            if (hr == Mf.StreamChange) { Com.Release(ref o.Sample); PickOutput(); continue; }
            if (hr == Mf.NeedMoreInput)
            {
                if (draining) { drained = true; return default; }
                if (next >= Count) { Message(1, 0); draining = true; continue; }
                Feed(next++);
                continue;
            }
            Com.Check(hr, "Video decoder");
            if (o.Sample == 0) continue;
            var p = new Picture { Sample = o.Sample, Time = Mf.TimeOf(o.Sample) };
            nint b = Mf.BufferOf(o.Sample), d = 0;
            try
            {
                d = Com.Query(b, IidDxgiBuffer, "Decoded picture");
                nint tex = 0; uint slice;
                fixed (Guid* g = &Gpu.IidTexture2D) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(d)[3])(d, g, &tex), "Decoded picture");
                ((delegate* unmanaged<nint, uint*, int>)Com.Vt(d)[4])(d, &slice);
                p.Texture = tex; p.Slice = slice;
                return p;
            }
            catch { p.Dispose(); throw; }
            finally { Com.Release(ref d); Com.Release(ref b); }
        }
    }

    void Feed(int i)
    {
        var s = track.Samples[i];
        int extra = s.Key ? header.Length : 0, size = extra + s.Size;
        if (buffer.Length < size) buffer = new byte[size * 3 / 2];
        if (extra > 0) header.CopyTo(buffer, 0);
        Read(s, buffer.AsSpan(extra, s.Size));
        ToStartCodes(buffer.AsSpan(extra, s.Size));
        fixed (byte* p = buffer)
        {
            var sample = Mf.Sample(p, size, times[i], Units(s.Duration));
            try { Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[24])(mft, 0, sample, 0), "Video decoder"); }
            finally { Com.Release(ref sample); }
        }
    }

    /// <summary>Lengths become start codes again. Both take four bytes, so everything stays where it is.</summary>
    static void ToStartCodes(Span<byte> d)
    {
        int at = 0;
        while (at + 4 <= d.Length)
        {
            int n = d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3];
            d[at] = d[at + 1] = d[at + 2] = 0; d[at + 3] = 1;
            if (n <= 0) return;
            at += 4 + n;
        }
    }

    internal static void Read(in Sample s, Span<byte> to)
    {
        if (s.Where is byte[] a) { a.AsSpan((int)s.Offset, s.Size).CopyTo(to); return; }
        var h = (Microsoft.Win32.SafeHandles.SafeFileHandle)s.Where!;
        for (int got = 0; got < to.Length;)
        {
            int k = RandomAccess.Read(h, to[got..], s.Offset + got);
            if (k <= 0) throw new EndOfStreamException("The clip is cut short");
            got += k;
        }
    }

    public void Dispose() { Com.Release(ref mft); Com.Release(ref manager); }
}
