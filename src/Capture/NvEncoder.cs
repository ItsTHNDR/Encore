using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>What to encode. Quality is the "constant quality" number: lower looks better and takes more space.</summary>
public sealed record EncoderConfig(int Width, int Height, int Fps, bool Hevc, int Quality, int MaxKbps)
{
    public int FpsDen { get; init; } = 1;
    /// <summary>Set for a fixed size (exports that must fit a limit). 0 = quality decides.</summary>
    public int AverageKbps { get; init; }
    public int BFrames { get; init; }
    /// <summary>1 = fastest, 7 = best.</summary>
    public int Preset { get; init; } = 4;
    public int Lookahead { get; init; }
    public bool TwoPass { get; init; }
    public bool Spread { get; init; } = true;
}

/// <summary>One finished video frame, still in the encoder's own format (start codes between the pieces).</summary>
public unsafe delegate void EncodedFrame(byte* data, int size, long pts, bool key);

/// <summary>
/// The Nvidia card's video encoder, driven directly. The capture thread draws into a texture from here and submits it;
/// a second thread waits for finished frames, so a busy card never makes the capture thread late.
/// </summary>
public sealed unsafe class NvEncoder : IDisposable
{
    const uint Api = 12 | 1 << 24;   // 12.1: works on every driver since early 2023
    static uint Ver(uint v, bool ext = false) => Api | v << 16 | 0x7u << 28 | (ext ? 1u << 31 : 0);

    static readonly Guid H264 = new(0x6bc82762, 0x4e63, 0x4ca4, 0xaa, 0x85, 0x1e, 0x50, 0xf3, 0x21, 0xf6, 0xbf);
    static readonly Guid Hevc = new(0x790cdc88, 0x4522, 0x4d7b, 0x94, 0x25, 0xbd, 0xa9, 0x97, 0x5f, 0x76, 0x03);
    static readonly Guid ProfileHigh = new(0xe7cbc309, 0x4f7a, 0x4b89, 0xaf, 0x2a, 0xd5, 0x37, 0xc9, 0x2b, 0xe3, 0x10);
    static readonly Guid ProfileMain = new(0xb514c39a, 0xb55b, 0x40fa, 0x87, 0x8f, 0xf1, 0x25, 0x3b, 0x4d, 0xfd, 0xec);
    static readonly Guid[] Presets =
    [
        new(0xfc0a8d3e, 0x45f8, 0x4cf8, 0x80, 0xc7, 0x29, 0x88, 0x71, 0x59, 0x0e, 0xbf),
        new(0xf581cfb8, 0x88d6, 0x4381, 0x93, 0xf0, 0xdf, 0x13, 0xf9, 0xc2, 0x7d, 0xab),
        new(0x36850110, 0x3a07, 0x441f, 0x94, 0xd5, 0x36, 0x70, 0x63, 0x1f, 0x91, 0xf6),
        new(0x90a7b826, 0xdf06, 0x4862, 0xb9, 0xd2, 0xcd, 0x6d, 0x73, 0xa0, 0x86, 0x81),
        new(0x21c6e6b4, 0x297a, 0x4cba, 0x99, 0x8f, 0xb6, 0xcb, 0xde, 0x72, 0xad, 0xe3),
        new(0x8e75c279, 0x6299, 0x4ab6, 0x83, 0x02, 0x0b, 0x21, 0x5a, 0x33, 0x5c, 0xf5),
        new(0x84848c12, 0x6f71, 0x4c13, 0x93, 0x1b, 0x53, 0xe2, 0x83, 0xf5, 0x79, 0x74),
    ];

    // Sizes and offsets from nvEncodeAPI.h 12.1. Only the fields used here are named; the rest stays zero.
    [StructLayout(LayoutKind.Explicit, Size = 2552)] struct Functions { [FieldOffset(0)] public uint Version; }
    [StructLayout(LayoutKind.Explicit, Size = 1552)] struct OpenParams { [FieldOffset(0)] public uint Version; [FieldOffset(4)] public int DeviceType; [FieldOffset(8)] public nint Device; [FieldOffset(24)] public uint ApiVersion; }
    [StructLayout(LayoutKind.Explicit, Size = 3584)]
    struct Config
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public Guid Profile;
        [FieldOffset(20)] public uint GopLength;
        [FieldOffset(24)] public int FrameIntervalP;
        // rate control
        [FieldOffset(40)] public uint RcVersion;
        [FieldOffset(44)] public int RcMode;
        [FieldOffset(60)] public uint AverageBitRate;
        [FieldOffset(64)] public uint MaxBitRate;
        [FieldOffset(68)] public uint VbvBufferSize;
        [FieldOffset(72)] public uint VbvInitialDelay;
        [FieldOffset(76)] public uint RcFlags;
        [FieldOffset(128)] public byte TargetQuality;
        [FieldOffset(130)] public ushort LookaheadDepth;
        [FieldOffset(140)] public int MultiPass;
        // H.264
        [FieldOffset(168)] public uint AvcFlags;
        [FieldOffset(172)] public uint AvcLevel;
        [FieldOffset(176)] public uint AvcIdrPeriod;
        [FieldOffset(228)] public uint AvcMaxRefFrames;
        [FieldOffset(240)] public Vui AvcVui;
        [FieldOffset(360)] public uint AvcChromaFormat;
        // HEVC (same memory)
        [FieldOffset(168)] public uint HevcLevel;
        [FieldOffset(172)] public uint HevcTier;
        [FieldOffset(184)] public uint HevcFlags;
        [FieldOffset(188)] public uint HevcIdrPeriod;
        [FieldOffset(232)] public Vui HevcVui;
    }
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    struct Vui
    {
        [FieldOffset(8)] public uint SignalPresent;
        [FieldOffset(12)] public uint Format;
        [FieldOffset(16)] public uint FullRange;
        [FieldOffset(20)] public uint ColorPresent;
        [FieldOffset(24)] public uint Primaries;
        [FieldOffset(28)] public uint Transfer;
        [FieldOffset(32)] public uint Matrix;
        [FieldOffset(48)] public uint RestrictionPresent;
    }
    [StructLayout(LayoutKind.Explicit, Size = 5128)] struct PresetConfig { [FieldOffset(0)] public uint Version; [FieldOffset(8)] public Config Config; }
    [StructLayout(LayoutKind.Explicit, Size = 1808)]
    struct InitParams
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public Guid Encode;
        [FieldOffset(20)] public Guid Preset;
        [FieldOffset(36)] public uint Width;
        [FieldOffset(40)] public uint Height;
        [FieldOffset(44)] public uint DarWidth;
        [FieldOffset(48)] public uint DarHeight;
        [FieldOffset(52)] public uint FpsNum;
        [FieldOffset(56)] public uint FpsDen;
        [FieldOffset(60)] public uint EnableEvents;
        [FieldOffset(64)] public uint EnablePtd;
        [FieldOffset(88)] public Config* Config;
        [FieldOffset(136)] public int Tuning;
    }
    [StructLayout(LayoutKind.Explicit, Size = 776)] struct CreateBitstream { [FieldOffset(0)] public uint Version; [FieldOffset(16)] public nint Buffer; }
    [StructLayout(LayoutKind.Explicit, Size = 1536)]
    struct Register
    {
        [FieldOffset(0)] public uint Version; [FieldOffset(4)] public int Type; [FieldOffset(8)] public uint Width; [FieldOffset(12)] public uint Height;
        [FieldOffset(24)] public nint Resource; [FieldOffset(32)] public nint Registered; [FieldOffset(40)] public int Format;
    }
    [StructLayout(LayoutKind.Explicit, Size = 1544)] struct MapInput { [FieldOffset(0)] public uint Version; [FieldOffset(16)] public nint Registered; [FieldOffset(24)] public nint Mapped; [FieldOffset(32)] public int Format; }
    [StructLayout(LayoutKind.Explicit, Size = 3344)]
    struct PicParams
    {
        [FieldOffset(0)] public uint Version; [FieldOffset(4)] public uint Width; [FieldOffset(8)] public uint Height; [FieldOffset(16)] public uint Flags;
        [FieldOffset(24)] public ulong TimeStamp; [FieldOffset(40)] public nint Input; [FieldOffset(48)] public nint Output; [FieldOffset(56)] public nint Event;
        [FieldOffset(64)] public int Format; [FieldOffset(68)] public int Structure;
    }
    [StructLayout(LayoutKind.Explicit, Size = 2048)]
    struct LockBits { [FieldOffset(0)] public uint Version; [FieldOffset(8)] public nint Buffer; [FieldOffset(36)] public uint Bytes; [FieldOffset(40)] public ulong TimeStamp; [FieldOffset(56)] public byte* Data; [FieldOffset(64)] public int PictureType; }
    [StructLayout(LayoutKind.Explicit, Size = 1544)] struct SequenceParams { [FieldOffset(0)] public uint Version; [FieldOffset(4)] public uint InSize; [FieldOffset(16)] public byte* Buffer; [FieldOffset(24)] public uint* OutSize; }

    [StructLayout(LayoutKind.Explicit, Size = 256)] struct CapsParam { [FieldOffset(0)] public uint Version; [FieldOffset(4)] public int What; }
    [StructLayout(LayoutKind.Explicit, Size = 1544)] struct EventParams { [FieldOffset(0)] public uint Version; [FieldOffset(8)] public nint Event; }

    [DllImport("nvEncodeAPI64.dll")] static extern int NvEncodeAPICreateInstance(Functions* list);
    [DllImport("nvEncodeAPI64.dll")] static extern int NvEncodeAPIGetMaxSupportedVersion(uint* version);

    sealed class Input { public nint Texture, Registered, Mapped; public int InFlight; }
    sealed class Output { public nint Buffer; public Input? In; public AutoResetEvent? Done; }

    readonly nint* fn = (nint*)NativeMemory.AllocZeroed(2552);
    readonly EncoderConfig cfg;
    readonly EncodedFrame sink;
    nint session;
    readonly Input[] inputs;
    readonly Output[] outputs;
    readonly BlockingCollection<Output> free = [], busy = [];
    readonly Queue<Output> held = [];   // given to the encoder, but it may want more frames first
    readonly int delay;
    readonly Thread reader;
    readonly AutoResetEvent returned = new(false);   // a texture came back
    AutoResetEvent? end;
    Input? current;
    volatile Exception? failure;
    volatile bool closing, stuck;

    /// <summary>Codec setup data every player needs first (SPS/PPS), with start codes.</summary>
    public byte[] Header { get; }
    public EncoderConfig Settings => cfg;

    public static bool Available
    {
        get { try { uint v; return NvEncodeAPIGetMaxSupportedVersion(&v) == 0 && v >= (12 << 4 | 1); } catch { return false; } }
    }

    static int Check(int status, string what) => status == 0 ? 0 : throw new NativeError(status, "Video encoder: " + what);

    readonly Gpu gpu;

    public NvEncoder(Gpu gpu, EncoderConfig config, EncodedFrame onFrame, int inputCount = 4)
    {
        this.gpu = gpu;
        cfg = config; sink = onFrame;
        // With B-frames or lookahead the encoder sits on this many frames. Asking for one of those would block for good.
        int extra = config.BFrames + config.Lookahead;
        delay = extra == 0 ? 0 : extra + 3;
        inputs = new Input[inputCount + delay];
        outputs = new Output[8 + delay];
        reader = new Thread(ReadLoop) { IsBackground = true, Name = "Encoder output", Priority = ThreadPriority.AboveNormal };
        try
        {
            *(uint*)fn = Ver(2);
            Check(NvEncodeAPICreateInstance((Functions*)fn), "start (is the Nvidia driver installed?)");

            var open = new OpenParams { Version = Ver(1), DeviceType = 0, Device = gpu.Device, ApiVersion = Api };
            nint s = 0;
            Check(((delegate* unmanaged<OpenParams*, nint*, int>)Fn(29))(&open, &s), "open");
            session = s;

            var codec = config.Hevc ? Hevc : H264;
            var ask = new CapsParam { Version = Ver(1), What = 30 };
            int events = 0;
            if (((delegate* unmanaged<nint, Guid, CapsParam*, int*, int>)Fn(7))(s, codec, &ask, &events) != 0) events = 0;   // whether it can say when a frame is done
            var preset = Presets[Math.Clamp(config.Preset, 1, 7) - 1];
            var pc = (PresetConfig*)NativeMemory.AllocZeroed(5128);
            try
            {
                pc->Version = Ver(4, true);
                pc->Config.Version = Ver(8, true);
                Check(((delegate* unmanaged<nint, Guid, Guid, int, PresetConfig*, int>)Fn(39))(s, codec, preset, 1, pc), "preset");   // tuning 1 = high quality
                var c = &pc->Config;
                Configure(c);
                var init = new InitParams
                {
                    Version = Ver(6, true), Encode = codec, Preset = preset, Width = (uint)config.Width, Height = (uint)config.Height,
                    DarWidth = (uint)config.Width, DarHeight = (uint)config.Height, FpsNum = (uint)config.Fps, FpsDen = (uint)config.FpsDen, EnableEvents = events != 0 ? 1u : 0, EnablePtd = 1, Config = c, Tuning = 1,
                };
                Check(((delegate* unmanaged<nint, InitParams*, int>)Fn(11))(s, &init), $"setup {config.Width}x{config.Height}");
            }
            finally { NativeMemory.Free(pc); }

            for (int i = 0; i < inputs.Length; i++)
            {
                var t = gpu.CreateTexture(config.Width, config.Height, Dxgi.Nv12, 0x20);   // render target
                inputs[i] = new Input { Texture = t };
                var r = new Register { Version = Ver(4), Type = 0, Width = (uint)config.Width, Height = (uint)config.Height, Resource = t, Format = 1 };
                Check(((delegate* unmanaged<nint, Register*, int>)Fn(30))(s, &r), "register texture");
                inputs[i].Registered = r.Registered;
            }
            for (int i = 0; i < outputs.Length; i++)
            {
                var b = new CreateBitstream { Version = Ver(1) };
                Check(((delegate* unmanaged<nint, CreateBitstream*, int>)Fn(14))(s, &b), "output buffer");
                outputs[i] = new Output { Buffer = b.Buffer };
                if (events != 0) Share(outputs[i].Done = new(false), true);
                free.Add(outputs[i]);
            }
            if (events != 0) Share(end = new(false), true);

            var buf = stackalloc byte[1024];
            uint size = 0;
            var sp = new SequenceParams { Version = Ver(1), InSize = 1024, Buffer = buf, OutSize = &size };
            Check(((delegate* unmanaged<nint, SequenceParams*, int>)Fn(22))(s, &sp), "header");
            Header = new ReadOnlySpan<byte>(buf, (int)size).ToArray();
            reader.Start();
        }
        catch { Dispose(); throw; }
    }

    nint Fn(int i) => fn[1 + i];

    /// <summary>Lets the driver know an event it can set, or takes it away again.</summary>
    void Share(AutoResetEvent e, bool on)
    {
        var p = new EventParams { Version = Ver(1), Event = e.SafeWaitHandle.DangerousGetHandle() };
        int st = ((delegate* unmanaged<nint, EventParams*, int>)Fn(on ? 23 : 24))(session, &p);
        if (on) Check(st, "events");
    }

    void Configure(Config* c)
    {
        c->Profile = cfg.Hevc ? ProfileMain : ProfileHigh;
        c->GopLength = 0xFFFFFFFF;                      // key frames only when we ask, so they line up with the clock
        c->FrameIntervalP = 1 + cfg.BFrames;
        c->RcMode = 1;                                  // variable bitrate
        c->MaxBitRate = (uint)Math.Min(cfg.MaxKbps * 1000L, uint.MaxValue);
        c->AverageBitRate = (uint)(cfg.AverageKbps * 1000L);
        c->VbvBufferSize = c->MaxBitRate;               // one second of slack for sudden action
        c->VbvInitialDelay = c->MaxBitRate / 2;
        c->TargetQuality = (byte)(cfg.AverageKbps > 0 ? 0 : cfg.Quality);
        c->MultiPass = cfg.TwoPass ? 2 : 0;
        uint flags = cfg.Spread ? 1u << 3 | 8u << 12 : 0;   // more bits for flat areas (sky, menus), medium strength
        if (cfg.Lookahead > 0) { flags |= 1u << 5; c->LookaheadDepth = (ushort)cfg.Lookahead; }
        if (cfg.BFrames == 0) flags |= 1u << 9;         // never hold frames back
        c->RcFlags = flags;

        var vui = new Vui { SignalPresent = 1, Format = 5, FullRange = 0, ColorPresent = 1, Primaries = 1, Transfer = 1, Matrix = 1, RestrictionPresent = 1 };   // BT.709
        if (cfg.Hevc)
        {
            c->HevcTier = 0; c->HevcLevel = 0;
            c->HevcFlags = (c->HevcFlags & ~(1u << 7)) | 1u << 6;   // header kept out of the stream, it goes in the file once
            c->HevcIdrPeriod = 0xFFFFFFFF;
            c->HevcVui = vui;
        }
        else
        {
            c->AvcFlags = (c->AvcFlags & ~(1u << 12)) | 1u << 7;
            c->AvcLevel = 0;
            c->AvcIdrPeriod = 0xFFFFFFFF;
            c->AvcVui = vui;
        }
    }

    /// <summary>A texture to draw the next picture into. Null if the card is so far behind that none is free.</summary>
    public nint NextTexture(int waitMs = 50)
    {
        long until = Environment.TickCount64 + waitMs;
        while (true)
        {
            foreach (var i in inputs)
            {
                if (i == current || Volatile.Read(ref i.InFlight) != 0) continue;
                if (i.Mapped != 0)
                {
                    Check(((delegate* unmanaged<nint, nint, int>)Fn(26))(session, i.Mapped), "unmap");
                    i.Mapped = 0;
                }
                current = i;
                return i.Texture;
            }
            if (failure is { } f) throw f;
            long left = until - Environment.TickCount64;
            if (left <= 0) return 0;
            returned.WaitOne((int)left);
        }
    }

    /// <summary>Encodes the current picture (again, if nothing new was drawn). False = the card is too busy, frame skipped.</summary>
    public bool Encode(long pts, bool key, int waitMs = 50)
    {
        if (failure is { } f) throw f;
        if (current == null) return false;
        if (!free.TryTake(out var o, waitMs)) return false;
        if (current.Mapped == 0)
        {
            var m = new MapInput { Version = Ver(4), Registered = current.Registered };
            Check(((delegate* unmanaged<nint, MapInput*, int>)Fn(25))(session, &m), "map");
            current.Mapped = m.Mapped;
        }
        var p = new PicParams
        {
            Version = Ver(6, true), Width = (uint)cfg.Width, Height = (uint)cfg.Height, Flags = key ? 2u : 0, TimeStamp = (ulong)pts,
            Input = current.Mapped, Output = o.Buffer, Event = o.Done?.SafeWaitHandle.DangerousGetHandle() ?? 0, Format = 1, Structure = 1,
        };
        o.In = current;
        Interlocked.Increment(ref current.InFlight);
        int st = ((delegate* unmanaged<nint, PicParams*, int>)Fn(16))(session, &p);
        held.Enqueue(o);
        if (st == 17) return true;   // needs more frames before it can finish this one
        if (st != 0) throw new NativeError(st, "Video encoder: encode");
        while (held.Count > delay) busy.Add(held.Dequeue());
        return true;
    }

    /// <summary>No more frames: push out what's left and wait for it.</summary>
    public void Finish()
    {
        var p = new PicParams { Version = Ver(6, true), Flags = 8, Event = end?.SafeWaitHandle.DangerousGetHandle() ?? 0 };
        int st = ((delegate* unmanaged<nint, PicParams*, int>)Fn(16))(session, &p);
        if (st != 0 && st != 17) throw new NativeError(st, "Video encoder: finish");
        while (held.TryDequeue(out var r)) busy.Add(r);
        busy.CompleteAdding();
        reader.Join();
        if (failure is { } f) throw f;
    }

    /// <summary>
    /// Sleeps until the card has finished this frame. Reading it right away would wait too, but inside the driver, which
    /// lets nobody else near the card meanwhile: capturing and decoding would have to take turns with the encoder.
    /// </summary>
    void Await(Output o)
    {
        for (int i = 0; o.Done is { } done && !Came(done); i++)
        {
            int lost = gpu.LostReason;
            if (lost != 0) throw new NativeError(lost, "Graphics card");
            if (i < 40) continue;
            stuck = true;
            throw new TimeoutException("The video encoder doesn't answer");
        }
    }

#if SELFTEST
    /// <summary>Tests can act as if the card never finished a frame.</summary>
    public static volatile bool Silent;
    static bool Came(AutoResetEvent done) { if (!Silent) return done.WaitOne(250); Thread.Sleep(250); return false; }
#else
    static bool Came(AutoResetEvent done) => done.WaitOne(250);
#endif

    void ReadLoop()
    {
        var l = (LockBits*)NativeMemory.AllocZeroed((nuint)sizeof(LockBits));
        try
        {
            foreach (var o in busy.GetConsumingEnumerable())
            {
                Await(o);
                new Span<byte>(l, sizeof(LockBits)).Clear();
                l->Version = Ver(1, true);
                l->Buffer = o.Buffer;
                Check(((delegate* unmanaged<nint, LockBits*, int>)Fn(17))(session, l), "read frame");
                try { if (!closing) sink(l->Data, (int)l->Bytes, (long)l->TimeStamp, l->PictureType == 3); }
                finally { ((delegate* unmanaged<nint, nint, int>)Fn(18))(session, o.Buffer); }
                Interlocked.Decrement(ref o.In!.InFlight);
                returned.Set();
                o.In = null;
                free.Add(o);
            }
        }
        catch (Exception e) { failure = e; returned.Set(); }
        finally { NativeMemory.Free(l); }
    }

    public void Dispose()
    {
        closing = true;
        if (!busy.IsAddingCompleted) busy.CompleteAdding();
        if (reader.IsAlive && !reader.Join(3000) || stuck) { gpu.Troubled = true; return; }   // stuck inside the driver: leave it alone, touching it now could take the app down
        if (session != 0)
        {
            foreach (var i in inputs)
            {
                if (i == null) continue;
                if (i.Mapped != 0) ((delegate* unmanaged<nint, nint, int>)Fn(26))(session, i.Mapped);
                if (i.Registered != 0) ((delegate* unmanaged<nint, nint, int>)Fn(31))(session, i.Registered);
            }
            foreach (var o in outputs)
            {
                if (o == null) continue;
                if (o.Done != null) Share(o.Done, false);
                ((delegate* unmanaged<nint, nint, int>)Fn(15))(session, o.Buffer);
            }
            if (end != null) Share(end, false);
            ((delegate* unmanaged<nint, int>)Fn(27))(session);
            session = 0;
        }
        foreach (var i in inputs) if (i != null) Com.Release(ref i.Texture);
        foreach (var o in outputs) o?.Done?.Dispose();
        end?.Dispose();
        returned.Dispose();
        NativeMemory.Free(fn);
    }
}
