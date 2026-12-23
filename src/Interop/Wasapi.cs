using System.Runtime.InteropServices;

namespace Encore.Interop;

public sealed record AudioDevice(string Id, string Name, bool Bluetooth);

/// <summary>Windows audio: list microphones, open one, or listen to what programs play.</summary>
public static unsafe class Wasapi
{
    static readonly Guid ClsidEnumerator = new("bcde0395-e52f-467c-8e3d-c4579291692e");
    static readonly Guid IidEnumerator = new("a95664d2-9614-4f35-a746-de8db63617e6");
    static readonly Guid IidAudioClient = new("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2");
    static readonly Guid IidCaptureClient = new("c8adbd64-e71e-48a0-a4de-185c395cd317");
    static readonly Guid IidRenderClient = new("f294acfc-3146-4483-a7bf-addca7c260e2");
    static readonly Guid IidActivateHandler = new("41d949ab-9862-444a-80f6-c261334da5eb");

    public const int Rate = 48000;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WaveFormat { public ushort Tag, Channels; public uint Rate, BytesPerSec; public ushort BlockAlign, Bits, Extra; }
    static WaveFormat Stereo => new() { Tag = 3, Channels = 2, Rate = Rate, BytesPerSec = Rate * 8, BlockAlign = 8, Bits = 32 };

    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public nint Pointer; [FieldOffset(8)] public uint BlobSize; [FieldOffset(16)] public nint Blob; }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Id; public uint Pid; }
    [StructLayout(LayoutKind.Sequential)] struct LoopbackParams { public int Type; public uint Pid; public int Mode; }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode)]
    static extern int ActivateAudioInterfaceAsync(string path, Guid* iid, PropVariant* args, nint handler, nint* operation);
    [DllImport("ole32.dll")] static extern int PropVariantClear(PropVariant* p);

    static nint Enumerator() => Com.Create(ClsidEnumerator, IidEnumerator, "Audio devices");

    static string DeviceId(nint device)
    {
        char* s = null;
        Com.Check(((delegate* unmanaged<nint, char**, int>)Com.Vt(device)[5])(device, &s), "Audio device id");
        try { return new string(s); } finally { Com.CoTaskMemFree((nint)s); }
    }

    static string Property(nint device, uint pid)
    {
        nint store = 0;
        if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(device)[4])(device, 0, &store) < 0) return "";
        var key = new PropertyKey { Id = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = pid };
        PropVariant v = default;
        try
        {
            if (((delegate* unmanaged<nint, PropertyKey*, PropVariant*, int>)Com.Vt(store)[5])(store, &key, &v) < 0 || v.Type != 31) return "";
            return new string((char*)v.Pointer);
        }
        finally { PropVariantClear(&v); Com.Release(ref store); }
    }

    static AudioDevice Describe(nint device) =>
        new(DeviceId(device), Property(device, 14), Property(device, 24).StartsWith("BTH", StringComparison.OrdinalIgnoreCase));

    public static List<AudioDevice> Microphones()
    {
        var list = new List<AudioDevice>();
        Each(1, d => list.Add(Describe(d)));
        return list;
    }

    internal static void EachSpeaker(Action<string, nint> use) => Each(0, d => use(DeviceId(d), d));

    static void Each(int kind, Action<nint> use)
    {
        var e = Enumerator();
        nint all = 0;
        try
        {
            Com.Check(((delegate* unmanaged<nint, int, uint, nint*, int>)Com.Vt(e)[3])(e, kind, 1, &all), "List audio devices");   // active ones
            uint n;
            ((delegate* unmanaged<nint, uint*, int>)Com.Vt(all)[3])(all, &n);
            for (uint i = 0; i < n; i++)
            {
                nint d = 0;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(all)[4])(all, i, &d) < 0) continue;
                try { use(d); } catch (NativeError) { } finally { Com.Release(ref d); }
            }
        }
        finally { Com.Release(ref all); Com.Release(ref e); }
    }

    public static string? DefaultMicrophoneId()
    {
        var e = Enumerator();
        nint d = 0;
        try { return ((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 1, 0, &d) < 0 ? null : DeviceId(d); }
        finally { Com.Release(ref d); Com.Release(ref e); }
    }

    /// <summary>The microphone Windows uses by default, or null when there's none.</summary>
    public static AudioDevice? DefaultMicrophone()
    {
        var e = Enumerator();
        nint d = 0;
        try
        {
            if (((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 1, 0, &d) < 0) return null;
            return Describe(d);
        }
        finally { Com.Release(ref d); Com.Release(ref e); }
    }

    /// <summary>The microphone the user chose, or the one Windows uses while that isn't plugged in. Null when there's none at all.</summary>
    public static string? Pick(string? chosen) => chosen != null && Microphones().Any(m => m.Id == chosen) ? chosen : DefaultMicrophoneId();

#if SELFTEST
    /// <summary>Tests bring a microphone of their own.</summary>
    public static Func<AudioStream>? FakeMicrophone;
#endif

    /// <summary>Opens a microphone. The caller owns the stream.</summary>
    public static AudioStream OpenMicrophone(string id)
    {
#if SELFTEST
        if (FakeMicrophone != null) return FakeMicrophone();
#endif
        var e = Enumerator();
        nint d = 0, c = 0;
        try
        {
            fixed (char* s = id) Com.Check(((delegate* unmanaged<nint, char*, nint*, int>)Com.Vt(e)[5])(e, s, &d), "Open microphone");
            fixed (Guid* g = &IidAudioClient) Com.Check(((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(d)[3])(d, g, 0x17, 0, &c), "Open microphone");
        }
        finally { Com.Release(ref d); Com.Release(ref e); }
        return Start(c, 0x80000000 | 0x08000000);   // let Windows convert to 48 kHz stereo
    }

    /// <summary>
    /// Listens to one program and everything it started (include), or to everything except it. Not tied to a speaker
    /// or headset, so switching or unplugging them doesn't interrupt it.
    /// </summary>
    public static AudioStream OpenProgram(uint pid, bool include)
    {
        var lp = new LoopbackParams { Type = 1, Pid = pid, Mode = include ? 0 : 1 };
        var pv = new PropVariant { Type = 65, BlobSize = (uint)sizeof(LoopbackParams), Blob = (nint)(&lp) };
        using var done = new ManualResetEventSlim();
        int result = -1;
        nint client = 0;
        var handler = Callback.Create(IidActivateHandler, (op, _) =>
        {
            int hr; nint unk = 0;
            int got = ((delegate* unmanaged<nint, int*, nint*, int>)Com.Vt(op)[3])(op, &hr, &unk);
            result = got < 0 ? got : hr;
            if (result >= 0) result = Com.TryQuery(unk, IidAudioClient, out client);
            Com.Release(ref unk);
            done.Set();
        });
        nint operation = 0;
        try
        {
            fixed (Guid* g = &IidAudioClient) Com.Check(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", g, &pv, handler, &operation), "Listen to a program");
            if (!done.Wait(5000)) throw new TimeoutException("Windows didn't open the program's sound");
            Com.Check(result, "Listen to a program");
        }
        finally { Com.Release(ref operation); Com.Release(ref handler); }
        return Start(client, 0x00020000 | 0x80000000 | 0x08000000);   // loopback
    }

    /// <summary>Everything playing on the default speakers or headset. Sends nothing at all while nothing plays.</summary>
    public static AudioStream OpenSpeakerMix(out string deviceId)
    {
        var e = Enumerator();
        nint d = 0, c = 0;
        try
        {
            Com.Check(((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 0, 0, &d), "Default speakers");
            deviceId = DeviceId(d);
            fixed (Guid* g = &IidAudioClient) Com.Check(((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(d)[3])(d, g, 0x17, 0, &c), "Speakers");
        }
        finally { Com.Release(ref d); Com.Release(ref e); }
        return Start(c, 0x00020000 | 0x80000000 | 0x08000000);
    }

    public static string? DefaultSpeakersId()
    {
        var e = Enumerator();
        nint d = 0;
        try { return ((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 0, 0, &d) < 0 ? null : DeviceId(d); }
        finally { Com.Release(ref d); Com.Release(ref e); }
    }

    static AudioStream Start(nint client, uint flags)
    {
        nint capture = 0;
        try
        {
            var f = Stereo;
            Com.Check(((delegate* unmanaged<nint, int, uint, long, long, WaveFormat*, nint, int>)Com.Vt(client)[3])(client, 0, flags, 5_000_000, 0, &f, 0), "Audio setup");
            fixed (Guid* g = &IidCaptureClient) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(client)[14])(client, g, &capture), "Audio capture");
            Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(client)[10])(client), "Audio start");
            return new AudioStream(client, capture);
        }
        catch { Com.Release(ref capture); Com.Release(ref client); throw; }
    }

    /// <summary>Returns (client, render client, buffer size in frames).</summary>
    internal static (nint Client, nint Render, uint Frames) OpenSpeakers()
    {
        var e = Enumerator();
        nint d = 0, c = 0, r = 0;
        try
        {
            Com.Check(((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 0, 0, &d), "Default speakers");
            fixed (Guid* g = &IidAudioClient) Com.Check(((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(d)[3])(d, g, 0x17, 0, &c), "Speakers");
            var f = Stereo;
            Com.Check(((delegate* unmanaged<nint, int, uint, long, long, WaveFormat*, nint, int>)Com.Vt(c)[3])(c, 0, 0x80000000 | 0x08000000, 1_000_000, 0, &f, 0), "Speakers setup");
            uint n;
            Com.Check(((delegate* unmanaged<nint, uint*, int>)Com.Vt(c)[4])(c, &n), "Speakers buffer");
            fixed (Guid* g = &IidRenderClient) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(c)[14])(c, g, &r), "Speakers");
            return (c, r, n);
        }
        catch { Com.Release(ref r); Com.Release(ref c); throw; }
        finally { Com.Release(ref d); Com.Release(ref e); }
    }
}

/// <summary>The speakers or headset Windows uses by default, in 48 kHz stereo.</summary>
public sealed unsafe class Speakers : IDisposable
{
    public delegate void Fill(float* data, int frames);

    nint client, render;
    readonly uint size;

    public Speakers() => (client, render, size) = Wasapi.OpenSpeakers();

    /// <summary>Frames that are still waiting to be heard.</summary>
    public int Waiting
    {
        get
        {
            uint n;
            Com.Check(((delegate* unmanaged<nint, uint*, int>)Com.Vt(client)[6])(client, &n), "Speakers");
            return (int)n;
        }
    }

    /// <summary>Fills up the room there is. It's silent before use puts something in.</summary>
    public void Write(Fill use)
    {
        int n = (int)size - Waiting;
        if (n < 240) return;
        float* d;
        Com.Check(((delegate* unmanaged<nint, uint, float**, int>)Com.Vt(render)[3])(render, (uint)n, &d), "Speakers");
        new Span<float>(d, n * 2).Clear();
        use(d, n);
        Com.Check(((delegate* unmanaged<nint, uint, uint, int>)Com.Vt(render)[4])(render, (uint)n, 0), "Speakers");
    }

    /// <summary>Starts playing. Returns how long it takes until the first bit is heard.</summary>
    public long Start()
    {
        Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(client)[10])(client), "Speakers start");
        long late;
        return ((delegate* unmanaged<nint, long*, int>)Com.Vt(client)[5])(client, &late) < 0 ? 0 : Math.Clamp(late, 0, 1_000_000);
    }

    public void Dispose()
    {
        if (client != 0) ((delegate* unmanaged<nint, int>)Com.Vt(client)[11])(client);
        Com.Release(ref render); Com.Release(ref client);
    }
}

/// <summary>Which programs have sound open, on every speaker and headset. Says so the moment a new one shows up.</summary>
public sealed unsafe class SoundSessions(Action appeared) : IDisposable
{
    static readonly Guid IidManager = new("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), IidControl2 = new("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d");
    static readonly Guid IidNotify = new("641dd20b-4d41-49cc-aba3-174b9477bb08");

    sealed class Endpoint { public nint Manager, Notify; public bool Seen; }
    readonly Dictionary<string, Endpoint> endpoints = [];

    /// <summary>Process ids with sound open. Windows' own beeps have none and are left out.</summary>
    public HashSet<uint> Scan()
    {
        var pids = new HashSet<uint>();
        foreach (var e in endpoints.Values) e.Seen = false;
        Wasapi.EachSpeaker((id, device) =>
        {
            if (!endpoints.TryGetValue(id, out var e))
            {
                nint m = 0;
                fixed (Guid* g = &IidManager)
                    if (((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(device)[3])(device, g, 0x17, 0, &m) < 0) return;
                e = endpoints[id] = new Endpoint { Manager = m, Notify = Callback.Create(IidNotify, (_, _) => appeared()) };
                ((delegate* unmanaged<nint, nint, int>)Com.Vt(m)[6])(m, e.Notify);
            }
            e.Seen = true;
            nint list = 0;
            if (((delegate* unmanaged<nint, nint*, int>)Com.Vt(e.Manager)[5])(e.Manager, &list) < 0) return;
            int n = 0;
            ((delegate* unmanaged<nint, int*, int>)Com.Vt(list)[3])(list, &n);
            for (int i = 0; i < n; i++)
            {
                nint s = 0;
                if (((delegate* unmanaged<nint, int, nint*, int>)Com.Vt(list)[4])(list, i, &s) < 0) continue;
                if (Com.TryQuery(s, IidControl2, out var c) >= 0)
                {
                    uint pid = 0; int state = 0;
                    ((delegate* unmanaged<nint, uint*, int>)Com.Vt(c)[14])(c, &pid);
                    ((delegate* unmanaged<nint, int*, int>)Com.Vt(c)[3])(c, &state);
                    if (pid != 0 && state != 2) pids.Add(pid);
                    Com.Release(ref c);
                }
                Com.Release(ref s);
            }
            Com.Release(ref list);
        });
        foreach (var (id, e) in endpoints.ToArray()) if (!e.Seen) { Drop(e); endpoints.Remove(id); }
        return pids;
    }

    static void Drop(Endpoint e)
    {
        ((delegate* unmanaged<nint, nint, int>)Com.Vt(e.Manager)[7])(e.Manager, e.Notify);
        Com.Release(ref e.Notify);
        Com.Release(ref e.Manager);
    }

    public void Dispose() { foreach (var e in endpoints.Values) Drop(e); endpoints.Clear(); }
}

/// <summary>A running 48 kHz stereo stream.</summary>
public sealed unsafe class AudioStream(nint client, nint capture) : IDisposable
{
    /// <summary>data is null when Windows says "this part is silence".</summary>
    public delegate void Packet(float* data, int frames, long time, bool gap);

    /// <summary>Hands over everything recorded since last time. Throws when the device is gone.</summary>
    public int Read(Packet use)
    {
        int total = 0;
        while (true)
        {
            uint next = 0;
            Com.Check(((delegate* unmanaged<nint, uint*, int>)Com.Vt(capture)[5])(capture, &next), "Audio read");
            if (next == 0) return total;
            float* data; uint frames, flags; ulong pos, time;
            Com.Check(((delegate* unmanaged<nint, float**, uint*, uint*, ulong*, ulong*, int>)Com.Vt(capture)[3])(capture, &data, &frames, &flags, &pos, &time), "Audio read");
            try { if (frames > 0) use((flags & 2) != 0 ? null : data, (int)frames, (flags & 4) != 0 ? 0 : (long)time, (flags & 1) != 0); }
            finally { ((delegate* unmanaged<nint, uint, int>)Com.Vt(capture)[4])(capture, frames); }
            total += (int)frames;
        }
    }

    public void Dispose()
    {
        if (client != 0) ((delegate* unmanaged<nint, int>)Com.Vt(client)[11])(client);
        Com.Release(ref capture);
        Com.Release(ref client);
    }
}
