using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WideFormat { public WaveFormat Basic; public ushort Valid; public uint Places; public Guid Kind; }
    /// <summary>7.1. What programs play is always asked for like this and folded down in AudioStream, see there.</summary>
    static WideFormat Surround => new()
    {
        Basic = new() { Tag = 0xFFFE, Channels = 8, Rate = Rate, BytesPerSec = Rate * 32, BlockAlign = 32, Bits = 32, Extra = 22 },
        Valid = 32, Places = 0x63F, Kind = new("00000003-0000-0010-8000-00aa00389b71"),
    };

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
    internal static string NameOf(nint device) => Property(device, 14);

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
        return Start(c, 0x80000000 | 0x08000000, false);   // let Windows convert to 48 kHz stereo
    }

    /// <summary>
    /// Listens to one program and everything it started (include), or to everything except it. Not tied to a speaker
    /// or headset, so switching or unplugging them doesn't interrupt it.
    /// </summary>
    public static AudioStream OpenProgram(uint pid, bool include)
    {
        try { return Start(Program(pid, include), Loopback, true); }
        catch (NativeError e) when (e.Code is unchecked((int)0x88890008) or unchecked((int)0x80070057)) { return Start(Program(pid, include), Loopback, false); }   // a Windows that won't give 7.1
    }

    const uint Loopback = 0x00020000 | 0x80000000 | 0x08000000;

    static nint Program(uint pid, bool include)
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
        return client;
    }

    /// <summary>Everything that plays on one of the speakers or headsets. Sends nothing at all while nothing has it open.</summary>
    public static AudioStream OpenOutput(string id)
    {
        var e = Enumerator();
        nint d = 0, c = 0;
        try
        {
            fixed (char* s = id) Com.Check(((delegate* unmanaged<nint, char*, nint*, int>)Com.Vt(e)[5])(e, s, &d), "Listen to an output");
            fixed (Guid* g = &IidAudioClient) Com.Check(((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(d)[3])(d, g, 0x17, 0, &c), "Listen to an output");
        }
        finally { Com.Release(ref d); Com.Release(ref e); }
        return Start(c, Loopback, true);
    }

    public static string? DefaultSpeakersId()
    {
        var e = Enumerator();
        nint d = 0;
        try { return ((delegate* unmanaged<nint, int, int, nint*, int>)Com.Vt(e)[4])(e, 0, 0, &d) < 0 ? null : DeviceId(d); }
        finally { Com.Release(ref d); Com.Release(ref e); }
    }

    static AudioStream Start(nint client, uint flags, bool wide)
    {
        nint capture = 0;
        try
        {
            var f = Surround;
            if (!wide) f.Basic = Stereo;
            Com.Check(((delegate* unmanaged<nint, int, uint, long, long, WideFormat*, nint, int>)Com.Vt(client)[3])(client, 0, flags, 5_000_000, 0, &f, 0), "Audio setup");
            fixed (Guid* g = &IidCaptureClient) Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(client)[14])(client, g, &capture), "Audio capture");
            Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(client)[10])(client), "Audio start");
            return new AudioStream(client, capture, wide);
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

/// <summary>The sound one program has open on one of the speakers or headsets.</summary>
public sealed class SoundSession
{
    public required string Device, DeviceName;
    /// <summary>0 for Windows' own beeps.</summary>
    public required uint Pid;
    /// <summary>It's running, even if there's nothing to hear at the moment.</summary>
    public bool Playing;
    /// <summary>How loud it is right now, by Windows' own meter.</summary>
    public float Peak;
    /// <summary>How often it was heard on that meter while listening to the program gave nothing.</summary>
    public int Odd;
    /// <summary>When it was last playing, and when there was last something to hear.</summary>
    public long Last, Loud = long.MinValue / 2;
    internal nint Control, Meter;
    internal bool Seen;
}

/// <summary>Which programs have sound open, on every speaker and headset. Says so the moment a new one shows up.</summary>
public sealed unsafe class SoundSessions(Action appeared) : IDisposable
{
    static readonly Guid IidManager = new("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), IidControl2 = new("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d");
    static readonly Guid IidNotify = new("641dd20b-4d41-49cc-aba3-174b9477bb08"), IidMeter = new("c02216f6-8c67-4b5b-9d00-d008e73e0064");

    sealed class Endpoint { public nint Manager, Notify; public string Name = ""; public bool Seen; }
    readonly Dictionary<string, Endpoint> endpoints = [];
    readonly Dictionary<string, SoundSession> sessions = [];

    public IReadOnlyCollection<SoundSession> All => sessions.Values;

    /// <summary>Finds out what's there.</summary>
    public void Scan()
    {
        foreach (var e in endpoints.Values) e.Seen = false;
        foreach (var s in sessions.Values) s.Seen = false;
        Wasapi.EachSpeaker((id, device) =>
        {
            if (!endpoints.TryGetValue(id, out var e))
            {
                nint m = 0;
                fixed (Guid* g = &IidManager)
                    if (((delegate* unmanaged<nint, Guid*, uint, nint, nint*, int>)Com.Vt(device)[3])(device, g, 0x17, 0, &m) < 0) return;
                e = endpoints[id] = new Endpoint { Manager = m, Notify = Callback.Create(IidNotify, (_, _) => appeared()), Name = Wasapi.NameOf(device) };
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
                if (Com.TryQuery(s, IidControl2, out var c) >= 0) { if (!Keep(c, id, e.Name)) Com.Release(ref c); }
                Com.Release(ref s);
            }
            Com.Release(ref list);
        });
        foreach (var (id, e) in endpoints.ToArray()) if (!e.Seen) { Drop(e); endpoints.Remove(id); }
        foreach (var (key, s) in sessions.ToArray()) if (!s.Seen) { Drop(s); sessions.Remove(key); }
        Poll();
    }

    /// <summary>True when it's a new one, which then holds on to control.</summary>
    bool Keep(nint control, string device, string name)
    {
        int state = 0; uint pid = 0; char* key = null;
        ((delegate* unmanaged<nint, int*, int>)Com.Vt(control)[3])(control, &state);
        if (state == 2 || ((delegate* unmanaged<nint, char**, int>)Com.Vt(control)[13])(control, &key) < 0) return false;
        string k;
        try { k = new string(key); } finally { Com.CoTaskMemFree((nint)key); }
        if (sessions.TryGetValue(k, out var known)) { known.Seen = true; return false; }
        ((delegate* unmanaged<nint, uint*, int>)Com.Vt(control)[14])(control, &pid);
        Com.TryQuery(control, IidMeter, out var meter);
        sessions[k] = new SoundSession { Device = device, DeviceName = name, Pid = pid, Control = control, Meter = meter, Seen = true };
        return true;
    }

    /// <summary>Who's playing right now, and how loud? Cheap enough to ask many times a second.</summary>
    public void Poll()
    {
        foreach (var s in sessions.Values)
        {
            int state = 0; float peak = 0;
            ((delegate* unmanaged<nint, int*, int>)Com.Vt(s.Control)[3])(s.Control, &state);
            s.Playing = state == 1;
            if (s.Playing && s.Meter != 0) ((delegate* unmanaged<nint, float*, int>)Com.Vt(s.Meter)[3])(s.Meter, &peak);
            s.Peak = peak;
        }
    }

    static void Drop(Endpoint e)
    {
        ((delegate* unmanaged<nint, nint, int>)Com.Vt(e.Manager)[7])(e.Manager, e.Notify);
        Com.Release(ref e.Notify);
        Com.Release(ref e.Manager);
    }

    static void Drop(SoundSession s) { Com.Release(ref s.Meter); Com.Release(ref s.Control); }

    public void Dispose()
    {
        foreach (var e in endpoints.Values) Drop(e);
        foreach (var s in sessions.Values) Drop(s);
        endpoints.Clear(); sessions.Clear();
    }
}

/// <summary>
/// A running 48 kHz stream that hands over stereo. Read it whenever there's time, nothing gets lost meanwhile. Wide ones come
/// in with 7.1 channels and are folded down here. Windows can do that too, but it turns everything down to 21% so that eight
/// full channels would fit, and with a headset set to 7.1 that goes for every program that only plays stereo.
/// </summary>
public sealed unsafe class AudioStream : IDisposable
{
    // Front left and right, center, bass, back left and right, side left and right. The proportions are Windows' own.
    static readonly Vector256<float> Left = Vector256.Create(1, 0, 0.7071f, 0.3162f, 0.8546f, 0.5243f, 0.916f, 0.4054f), Right = Vector256.Create(0, 1, 0.7071f, 0.3162f, 0.5243f, 0.8546f, 0.4054f, 0.916f);

    /// <summary>data is null when Windows says "this part is silence".</summary>
    public delegate void Packet(float* data, int frames, long time, bool gap);

    /// <summary>What was picked up from Windows, one packet after the other. From is where its sound starts, -1 for silence.</summary>
    sealed class Pile
    {
        public float[] Sound = new float[8 * 480 * 2];
        public int Length;
        public readonly List<(int From, int Frames, long Time, bool Gap)> Packets = [];

        public Span<float> Room(int frames)
        {
            if (Length + frames * 2 > Sound.Length) Array.Resize(ref Sound, Math.Max(Sound.Length * 2, Length + frames * 2));
            Length += frames * 2;
            return Sound.AsSpan(Length - frames * 2, frames * 2);
        }
        public void Clear() { Length = 0; Packets.Clear(); }
    }

    nint client, capture;
    readonly bool wide;
    readonly object gate = new();
    Pile picked = new(), used = new();   // they swap places, so picking up never has to wait for someone who's still busy
    NativeError? gone;

    public AudioStream(nint client, nint capture, bool wide = false)
    {
        this.client = client; this.capture = capture; this.wide = wide;
        Pump.Add(this);
    }

    /// <summary>Picks up what Windows has. Only the pump does that.</summary>
    internal void PickUp()
    {
        lock (gate)
        {
            if (client == 0 || gone != null) return;
            if (picked.Packets.Count > 1000) picked.Clear();   // nobody has read it for ten seconds
            try
            {
                while (true)
                {
                    uint next = 0;
                    Com.Check(((delegate* unmanaged<nint, uint*, int>)Com.Vt(capture)[5])(capture, &next), "Audio read");
                    if (next == 0) return;
                    float* data; uint frames, flags; ulong pos, time;
                    Com.Check(((delegate* unmanaged<nint, float**, uint*, uint*, ulong*, ulong*, int>)Com.Vt(capture)[3])(capture, &data, &frames, &flags, &pos, &time), "Audio read");
                    int from = -1;
                    if (frames > 0 && (flags & 2) == 0)
                    {
                        from = picked.Length;
                        var to = picked.Room((int)frames);
                        if (!wide) new ReadOnlySpan<float>(data, to.Length).CopyTo(to);
                        else for (int i = 0; i < (int)frames; i++) { var v = Vector256.Load(data + i * 8); to[i * 2] = Vector256.Dot(v, Left); to[i * 2 + 1] = Vector256.Dot(v, Right); }
                    }
                    if (frames > 0) picked.Packets.Add((from, (int)frames, (flags & 4) != 0 ? 0 : (long)time, (flags & 1) != 0));
                    ((delegate* unmanaged<nint, uint, int>)Com.Vt(capture)[4])(capture, frames);
                }
            }
            catch (NativeError e) { gone = e; }
        }
    }

    /// <summary>Hands over everything recorded since last time. Throws when the device is gone.</summary>
    public int Read(Packet use)
    {
        lock (gate)
        {
            (picked, used) = (used, picked);
            picked.Clear();
            if (used.Packets.Count == 0 && gone != null) throw gone;
        }
        int total = 0;
        fixed (float* sound = used.Sound)
            foreach (var (from, frames, time, gap) in used.Packets) { use(from < 0 ? null : sound + from, frames, time, gap); total += frames; }
        return total;
    }

    public void Dispose()
    {
        Pump.Remove(this);
        lock (gate)
        {
            if (client != 0) ((delegate* unmanaged<nint, int>)Com.Vt(client)[11])(client);
            Com.Release(ref capture);
            Com.Release(ref client);
        }
    }

    /// <summary>
    /// Empties all open streams, all the time. For a single program Windows only ever keeps 30 ms, whatever it's asked for,
    /// and drops the rest without a word. A game that keeps every core busy makes others wait longer than that. So this one
    /// does nothing else, and goes before them.
    /// </summary>
    static class Pump
    {
        static readonly List<AudioStream> open = [];
        static volatile AudioStream[] streams = [];
        static readonly AutoResetEvent some = new(false);
        static bool running;

        public static void Add(AudioStream s)
        {
            lock (open)
            {
                open.Add(s); streams = [.. open];
                if (!running) new Thread(Run) { IsBackground = true, Name = "Sound pump", Priority = ThreadPriority.Highest }.Start();
                running = true;
            }
            some.Set();
        }

        public static void Remove(AudioStream s) { lock (open) { open.Remove(s); streams = [.. open]; } }

        static void Run()
        {
            Com.RoInitialize(1);
            using var _ = new OnTime("Pro Audio");
            using var timer = new Timer100ns();
            while (true)
            {
                if (streams is not { Length: > 0 } now) { some.WaitOne(); continue; }
                foreach (var s in now) s.PickUp();
                timer.Wait(5 * 10_000);
            }
        }
    }
}
