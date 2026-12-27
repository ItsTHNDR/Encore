using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Capture;

/// <summary>
/// Any graphics card's video encoder, through Windows. The card's driver brings its half along (AMD's, Intel's and
/// Nvidia's all do), so nothing here knows which card it is. The encoder asks for pictures and tells when a frame is
/// ready; the thread that waits for that also hands on the pictures it couldn't take right away.
/// </summary>
public sealed unsafe class MfEncoder : VideoEncoder
{
    static readonly Guid Encoders = new("f79eac7d-e545-4387-bdee-d647d7bde42a"), IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    static readonly Guid IidEvents = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d"), IidShutdown = new("97ec2ea4-0e42-4937-97ac-9d6d328824e1"), IidSettings = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    static readonly Guid OnCard = new("1d39518c-e220-4da8-a07f-ba172552d6b1"), MadeBy = new("3aecb0cc-035b-4bcc-8185-2b8d551ef3af"), Called = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    static readonly Guid Async = new("f81a699a-649a-497d-8c73-29f8fed6ad7a"), AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    // Settings
    static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423"), MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52"), MaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465"), BufferSize = new("0db96574-b6a4-4c8b-8106-3773de0310cd");
    static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1"), BPictures = new("8d390aac-dc5c-4200-b57f-814d04babab2"), QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee"), ForceKey = new("398c1b98-8353-475a-9ef2-8f265d260345");

    const int NotAccepting = unchecked((int)0xC00D36B5), NoEncoder = unchecked((int)0xC00D5212), ShutDown = unchecked((int)0xC00D3E85);

    [StructLayout(LayoutKind.Sequential)] struct TypeInfo { public Guid Major, Sub; }
    [StructLayout(LayoutKind.Sequential)] struct OutputData { public uint Stream; public nint Sample; public uint Status; public nint Events; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct Variant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public uint Number; [FieldOffset(8)] public short Bool; }
    [DllImport("mfplat.dll")] static extern int MFTEnumEx(Guid category, uint flags, TypeInfo* input, TypeInfo* output, nint** list, uint* count);
    [DllImport("mfplat.dll")] static extern int MFTEnum2(Guid category, uint flags, TypeInfo* input, TypeInfo* output, nint attributes, nint** list, uint* count);
    [DllImport("mfplat.dll")] static extern int MFCreateDXGIDeviceManager(uint* token, nint* manager);
    [DllImport("kernel32.dll")] static extern int QueryUnbiasedInterruptTime(long* time);

    sealed class Input { public nint Texture; public int InFlight; public long Used; }
    /// <summary>One picture on its way through. Index counts all of them, Warm ones are only there to get the encoder going.</summary>
    readonly record struct Job(Input In, long Index, long Pts, bool Key, bool Warm, long Since);

    readonly Gpu gpu;
    readonly EncoderConfig cfg;
    readonly EncodedFrame sink;
    readonly Thread reader;
    readonly object gate = new();                    // around everything that touches the encoder
    readonly Queue<Job> waiting = [], inside = [];   // drawn but not asked for yet; given to the encoder, but its frame didn't come out yet
    readonly List<Input> inputs = [];
    readonly AutoResetEvent returned = new(false);   // a texture came back
    readonly ManualResetEvent ready = new(false), finished = new(false);
    nint activate, mft, api, events, manager;
    bool ownSamples;
    int outputSize, wants;
    long index, uses, lastSign;
    Input? current;
    bool ending, told;
    byte[] room = [];
    volatile Exception? failure;
    volatile bool closing, stuck;   // closing: nobody wants the frames anymore
    static int resting;             // done, but not shut down yet

    public MfEncoder(Gpu gpu, EncoderConfig config, EncodedFrame onFrame, int inputCount = 6) : base(config)
    {
        this.gpu = gpu;
        cfg = config; sink = onFrame;
        reader = new Thread(ReadLoop) { IsBackground = true, Name = "Encoder output", Priority = ThreadPriority.AboveNormal };
        try
        {
            Mf.Start();
            for (int i = 0; i < 300 && Resting > 5; i++) Thread.Sleep(50);   // a card doesn't take any number of them at once
            Find(config.Hevc ? Mf.Hevc : Mf.H264);
            nint a = 0;
            Com.Check(((delegate* unmanaged<nint, nint*, int>)Com.Vt(mft)[8])(mft, &a), "Video encoder: attributes");
            try { Mf.Set(a, AsyncUnlock, 1); } finally { Com.Release(ref a); }

            uint token; nint m = 0;
            Com.Check(MFCreateDXGIDeviceManager(&token, &m), "MFCreateDXGIDeviceManager");
            manager = m;
            Com.Check(((delegate* unmanaged<nint, nint, uint, int>)Com.Vt(m)[7])(m, gpu.Device, token), "ResetDevice");
            Message(2, (nuint)m);   // pictures stay on the card

            events = Com.Query(mft, IidEvents, "Video encoder events");
            Tune();
            SetTypes();
            var info = stackalloc uint[3];
            Com.Check(((delegate* unmanaged<nint, uint, uint*, int>)Com.Vt(mft)[7])(mft, 0, info), "Video encoder: output info");
            ownSamples = (info[0] & 0x300) == 0;   // it doesn't bring memory for its frames along
            outputSize = (int)Math.Max(info[1], 1 << 20);
            Message(0, 0);
            Message(0x10000000, 0);
            Message(0x10000003, 0);
            lastSign = Awake;
            reader.Start();
            int held = Warm();
            while (inputs.Count < inputCount + held - 1) inputs.Add(NewInput());
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Time that doesn't run while the PC sleeps, in ms.</summary>
    static long Awake { get { long t; QueryUnbiasedInterruptTime(&t); return t / 10_000; } }

    /// <summary>The encoder that sits on this very card.</summary>
    void Find(in Guid codec)
    {
        const uint hardware = 0x4 | 0x40;   // best first
        var want = new TypeInfo { Major = Mf.Video, Sub = codec };
        nint* list = null; uint n = 0;
        var only = Mf.Attributes(1);
        try
        {
            Mf.Set(only, OnCard, BitConverter.GetBytes(gpu.Luid));
            if (MFTEnum2(Encoders, hardware, null, &want, only, &list, &n) < 0 || n == 0)
                Com.Check(MFTEnumEx(Encoders, hardware, null, &want, &list, &n), "Video encoders");
        }
        finally { Com.Release(ref only); }

        var found = new List<nint>();
        for (uint i = 0; i < n; i++) found.Add(list[i]);
        Com.CoTaskMemFree((nint)list);
        var maker = $"VEN_{gpu.Vendor:X4}";
        int last = NoEncoder;
        foreach (var a in found.OrderByDescending(a => Mf.Text(a, MadeBy).Contains(maker, StringComparison.OrdinalIgnoreCase)))
        {
            nint x = a, t = 0;
            if (mft == 0)
            {
                fixed (Guid* g = &IidTransform) last = ((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Vt(x)[33])(x, g, &t);   // ActivateObject
                if (last >= 0) { mft = t; activate = x; Name = Mf.Text(x, Called); continue; }
            }
            Com.Release(ref x);
        }
        if (mft != 0) return;
        if (last == NoEncoder) throw new NotSupportedException($"{gpu.Name} has no {(cfg.Hevc ? "HEVC" : "H.264")} video encoder");
        throw new NativeError(last, "Video encoder: open");
    }

    void Message(int what, nuint value) => Com.Check(((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, what, value), $"Video encoder message {what:X}");

    // ---- how to encode ----

    /// <summary>Bits per second it should come to on average, and at most. Kept off the limit in calm scenes by the encoder itself.</summary>
    (uint Mean, uint Most) Rates
    {
        get
        {
            long most = Math.Min(cfg.MaxKbps * 1000L, uint.MaxValue), mean = cfg.AverageKbps > 0 ? cfg.AverageKbps * 1000L : most * 6 / 10;
            return ((uint)Math.Min(mean, most), (uint)most);
        }
    }

    void Tune()
    {
        if (Com.TryQuery(mft, IidSettings, out api) < 0) { Log.Write($"{Name} has no settings"); return; }
        var (mean, most) = Rates;
        Say(RateControl, 1, "rate control");   // variable up to a limit: the one way every driver does well
        Say(MeanBitRate, mean, "average bitrate");
        Say(MaxBitRate, most, "top bitrate");
        Say(BufferSize, most, "slack");        // one second of it for sudden action
        Say(GopSize, (uint)Math.Max(1, cfg.Fps * 2 / cfg.FpsDen), "full pictures");   // they come when asked for. This is in case a driver doesn't listen.
        Say(BPictures, 0, "");                 // not every driver knows this one. The next one says it too.
        Say(LowLatency, 1, "low latency", 11);   // one picture in, one frame out
        Say(QualityVsSpeed, cfg.Preset switch { 1 => 0u, < 6 => 50, _ => 100 }, "");
    }

    /// <summary>Changes a setting. Drivers know different ones, so a no isn't the end of it.</summary>
    void Say(in Guid what, uint value, string name, ushort type = 19)
    {
        if (api == 0) return;
        var v = new Variant { Type = type };
        if (type == 11) v.Bool = (short)(value != 0 ? -1 : 0); else v.Number = value;
        int hr;
        fixed (Guid* g = &what) hr = ((delegate* unmanaged<nint, Guid*, Variant*, int>)Com.Vt(api)[9])(api, g, &v);
        if (hr < 0 && name != "") Log.Write($"{Name} doesn't take {name} (0x{hr:X8})");
    }

    void SetTypes()
    {
        var t = Mf.Picture(cfg.Hevc ? Mf.Hevc : Mf.H264, cfg.Width, cfg.Height, cfg.Fps, cfg.FpsDen);
        try
        {
            Mf.Set(t, Mf.AverageBitRate, Rates.Mean);
            Mf.Set(t, Mf.Profile, cfg.Hevc ? 1u : 100);   // Main, High
            Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[16])(mft, 0, t, 0), $"Video encoder: setup {cfg.Width}x{cfg.Height}");
        }
        finally { Com.Release(ref t); }
        t = Mf.Picture(Mf.Nv12, cfg.Width, cfg.Height, cfg.Fps, cfg.FpsDen);
        try { Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[15])(mft, 0, t, 0), $"Video encoder: picture {cfg.Width}x{cfg.Height}"); }
        finally { Com.Release(ref t); }
    }

    Input NewInput() => new() { Texture = gpu.CreateTexture(cfg.Width, cfg.Height, Dxgi.Nv12, 0x20 | 0x8) };   // render target, shader resource

    /// <summary>
    /// What players need first comes with the first full picture, so there has to be one before the real ones. Returns how
    /// many pictures it took until a frame came out.
    /// </summary>
    int Warm()
    {
        inputs.Add(NewInput());
        for (int n = 0; ;)
        {
            lock (gate)
                if (waiting.Count == 0 && n < 40 && (n == 0 || wants > 0)) { Add(inputs[0], 0, n == 0, true); n++; }
            if (ready.WaitOne(n < 2 ? 100 : 20)) { Alive(); return n; }
            Alive();
        }
    }

    // ---- pictures in ----

    public override nint NextTexture(int waitMs = 50)
    {
        long until = Environment.TickCount64 + waitMs;
        while (true)
        {
            Alive();
            // The one that wasn't used for longest: drivers may look at a picture a little longer than they need to
            Input? next = null;
            foreach (var i in inputs) if (i != current && Volatile.Read(ref i.InFlight) == 0 && (next == null || i.Used < next.Used)) next = i;
            if (next != null) { next.Used = ++uses; current = next; return next.Texture; }
            long left = until - Environment.TickCount64;
            if (left <= 0) { Lost(); return 0; }
            returned.WaitOne((int)left);
        }
    }

    public override bool Encode(long pts, bool key, int waitMs = 50)
    {
        Alive();
        if (current is not { } now) return false;
        if (Volatile.Read(ref now.InFlight) != 0)
        {
            // The same picture again while the encoder still has it. It gets one of its own, not every driver likes seeing one twice.
            if (NextTexture(waitMs) == 0) return false;
            gpu.Copy(current.Texture, now.Texture);
        }
        gpu.Flush();
        lock (gate) { Add(current, pts, key, false); }
        return true;
    }

    void Add(Input i, long pts, bool key, bool warm)
    {
        Interlocked.Increment(ref i.InFlight);
        waiting.Enqueue(new(i, index++, pts, key, warm, Awake));
        Feed();
    }

    /// <summary>Gives the encoder what it asked for. Only with the lock.</summary>
    void Feed()
    {
        while (wants > 0 && waiting.TryPeek(out var j))
        {
#if SELFTEST
            if (Drops > 0 && !j.Warm && j.Index % Drops == Drops / 2) { inside.Enqueue(waiting.Dequeue()); continue; }
#endif
            if (j.Key) Say(ForceKey, 1, "");
            var s = Mf.Sample(j.In.Texture, TimeOf(j.Index), TimeOf(j.Index + 1) - TimeOf(j.Index));
            int hr;
            try { hr = ((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[24])(mft, 0, s, 0); } finally { Com.Release(ref s); }
            if (hr == NotAccepting) return;   // it takes that back: once more when it has something else to say
            Com.Check(hr, "Video encoder: encode");
            wants--;
            waiting.Dequeue();
            inside.Enqueue(j);
        }
        if (ending && !told && waiting.Count == 0) { told = true; Message(0x10000002, 0); Message(1, 0); }   // that was all, out with the rest
    }

    /// <summary>The encoder gets a clock of its own without any gaps: it plans its bits by it.</summary>
    long TimeOf(long i) => (long)((Int128)i * Clock.Second * cfg.FpsDen / cfg.Fps);

    /// <summary>Throws if it can't go on: an error, or not a word for too long.</summary>
    void Alive()
    {
        if (failure is { } f) throw f;
        long since;
        lock (gate) since = inside.TryPeek(out var j) || waiting.TryPeek(out j) ? Math.Max(j.Since, lastSign) : long.MaxValue;
        if (Awake - since <= 10_000) return;
        stuck = true;
        throw new TimeoutException("The video encoder doesn't answer");
    }

    void Lost() { int why = gpu.LostReason; if (why != 0) throw new NativeError(why, "Graphics card"); }

    public override void Finish()
    {
        lock (gate) { ending = true; Feed(); }
        while (!finished.WaitOne(250))
        {
            Lost();
            Alive();
            lock (gate) if (told && inside.Count == 0 && Awake - lastSign > 2000) break;   // everything is out, it only didn't say so
        }
        if (failure is { } f) throw f;
    }

    // ---- frames out ----

    void ReadLoop()
    {
        Com.RoInitialize(1);
        try
        {
            while (true)
            {
                nint e = 0;
                int hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(events)[3])(events, 0, &e);   // GetEvent, waits
                if (hr == ShutDown) return;
                Com.Check(hr, "Video encoder: waiting");
                uint kind; int status;
                ((delegate* unmanaged<nint, uint*, int>)Com.Vt(e)[33])(e, &kind);
                ((delegate* unmanaged<nint, int*, int>)Com.Vt(e)[35])(e, &status);
                Com.Release(ref e);
                Com.Check(status, "Video encoder");
#if SELFTEST
                while (Silent) Thread.Sleep(50);
                if (Slow > 0 && kind == 602 && cfg.Preset > 1) Thread.Sleep(Slow);
#endif
                switch (kind)
                {
                    case 601: lock (gate) { lastSign = Awake; wants++; Feed(); } break;
                    case 602: Take(); lock (gate) { lastSign = Awake; Feed(); } break;
                    case 603: return;
                }
            }
        }
        catch (Exception e) { failure = e; }
        finally { finished.Set(); ready.Set(); returned.Set(); }
    }

    void Take()
    {
        var o = new OutputData();
        int hr;
        lock (gate)
        {
            if (ownSamples) o.Sample = Mf.Sample(null, outputSize, 0, 0);
            uint status;
            hr = ((delegate* unmanaged<nint, uint, uint, OutputData*, uint*, int>)Com.Vt(mft)[25])(mft, 0, 1, &o, &status);
            Com.Release(ref o.Events);
            if (hr == Mf.StreamChange) { Com.Release(ref o.Sample); SameAgain(); return; }
        }
        if (hr == Mf.NeedMoreInput) { Com.Release(ref o.Sample); return; }
        Com.Check(hr, "Video encoder: read frame");
        if (o.Sample == 0) return;
        try
        {
            var job = Done(o.Sample);
            var b = Mf.Joined(o.Sample);
            try
            {
                var p = Mf.Lock(b, out int n);
                try { Hand(p, n, job); }
                catch (Exception e) { failure = e; closing = true; }   // whoever gets the frames is in trouble, the encoder isn't: it goes on until it's empty
                finally { Mf.Unlock(b); }
            }
            finally { Com.Release(ref b); }
        }
        finally { Com.Release(ref o.Sample); }
    }

    /// <summary>It wants to agree on the kind of video once more. That's a formality.</summary>
    void SameAgain()
    {
        nint t = 0;
        Com.Check(((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Vt(mft)[14])(mft, 0, 0, &t), "Video encoder: new output");
        try { Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[16])(mft, 0, t, 0), "Video encoder: new output"); }
        finally { Com.Release(ref t); }
    }

    /// <summary>Which picture this frame is. All before it are through as well: they come in order, and a busy encoder may leave some out.</summary>
    Job? Done(nint sample)
    {
        long i = Mf.TimeOf(sample, out long t) ? (long)(((Int128)t * cfg.Fps + Clock.Second * cfg.FpsDen / 2) / (Clock.Second * cfg.FpsDen)) : -1;
        Job? it = null;
        lock (gate)
        {
            bool known = inside.Any(j => j.Index == i);
            while (it == null && inside.TryDequeue(out var j))
            {
                Interlocked.Decrement(ref j.In.InFlight);
                if (!known || j.Index == i) it = j;
            }
        }
        returned.Set();
        return it;
    }

    /// <summary>
    /// Passes on the picture and nothing else. What players need first goes in the file once, so it's taken out here, like
    /// the padding some drivers add.
    /// </summary>
    void Hand(byte* p, int n, Job? job)
    {
        var parts = Nal.Split(p, n);
        bool key = false, plain = true, setup = false;
        int size = 0;
        foreach (var (at, length) in parts)
        {
            if (Nal.IsPicture(p[at], cfg.Hevc)) { key |= Nal.IsKey(p[at], cfg.Hevc); size += 4 + length; continue; }
            plain = false;
            setup |= Nal.IsSetup(p[at], cfg.Hevc);
        }
        if (Header.Length == 0)
        {
            Header = setup ? Nal.Setup(p, parts, cfg.Hevc) : SetupFromType();
            if (Header.Length == 0) throw new InvalidDataException("The video encoder doesn't say how to play its video");
            ready.Set();
        }
        if (job is not { Warm: false } j || size == 0 || closing) return;
        if (plain) { sink(p, n, j.Pts, key); return; }

        // Different from the start? Then players have to get it here, with the picture.
        bool changed = setup && !Nal.Setup(p, parts, cfg.Hevc).AsSpan().SequenceEqual(Header);
        if (room.Length < n + parts.Count) room = new byte[(n + parts.Count) * 3 / 2];
        fixed (byte* to = room)
        {
            int at = 0;
            foreach (var (from, length) in parts)
            {
                if (!Nal.IsPicture(p[from], cfg.Hevc) && !(changed && Nal.IsSetup(p[from], cfg.Hevc))) continue;
                to[at] = to[at + 1] = to[at + 2] = 0; to[at + 3] = 1;
                Buffer.MemoryCopy(p + from, to + at + 4, length, length);
                at += 4 + length;
            }
            sink(to, at, j.Pts, key);
        }
    }

    byte[] SetupFromType()
    {
        nint t = 0;
        lock (gate) if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(mft)[18])(mft, 0, &t) < 0) return [];
        try
        {
            var b = Mf.Bytes(t, Mf.SequenceHeader);
            fixed (byte* p = b) return b.Length == 0 ? [] : Nal.Setup(p, Nal.Split(p, b.Length), cfg.Hevc);
        }
        finally { Com.Release(ref t); }
    }

    /// <summary>
    /// Everything that's inside has to come out first. Drivers have threads of their own in there, and shutting them down
    /// in the middle of a frame can take the whole app along.
    /// </summary>
    bool Emptied()
    {
        if (stuck || !Monitor.TryEnter(gate, 3000)) return false;
        try
        {
            if (!reader.IsAlive) return inside.Count == 0;
            while (waiting.TryDequeue(out var j)) Interlocked.Decrement(ref j.In.InFlight);
            ending = true;
            Feed();
        }
        catch (NativeError) { }   // the card is gone, it may still say so itself
        finally { Monitor.Exit(gate); }
        for (int i = 0; i < 30; i++)
        {
            if (finished.WaitOne(100)) return true;
            lock (gate) if (told && inside.Count == 0 && i > 10) return true;
        }
        return false;
    }

    public override void Dispose()
    {
        closing = true;
        if (!Emptied()) { gpu.Troubled = true; return; }   // stuck inside the driver: leave it alone, touching it now could take the app down
        foreach (var i in inputs) Com.Release(ref i.Texture);
        inputs.Clear();
        Interlocked.Increment(ref resting);
        new Thread(() => { try { Close(); } finally { Interlocked.Decrement(ref resting); } }) { IsBackground = true, Name = "Encoder closing" }.Start();
    }

    /// <summary>How many are done, but still have to be shut down.</summary>
    public static int Resting => Volatile.Read(ref resting);

    /// <summary>
    /// A driver says that it's done a little before it is: a thread of its own still has a few steps to go. On a busy PC
    /// they can take a while, and they crash the whole app if the encoder is gone by then. So it's left alone first, for
    /// longer than Windows ever lets a thread wait for its turn, and once more after shutting it down. That goes unnoticed:
    /// the next encoder doesn't wait for it.
    /// </summary>
    void Close()
    {
        static void Rest() { for (long t = Awake; Awake - t < 6000;) Thread.Sleep(200); }
        Rest();
        if (mft != 0)
        {
            ((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, 0x10000001, 0);
            if (Com.TryQuery(mft, IidShutdown, out var s) >= 0) { ((delegate* unmanaged<nint, int>)Com.Vt(s)[3])(s); Com.Release(ref s); }   // also wakes the thread that waits for it
        }
        if (activate != 0) ((delegate* unmanaged<nint, int>)Com.Vt(activate)[34])(activate);   // ShutdownObject
        if (reader.IsAlive && !reader.Join(3000)) return;
        Rest();
        Com.Release(ref api);
        Com.Release(ref events);
        Com.Release(ref mft);
        Com.Release(ref activate);
        Com.Release(ref manager);
        returned.Dispose();
        ready.Dispose();
        finished.Dispose();
    }
}
