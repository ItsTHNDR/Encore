using System.Diagnostics;
using System.Runtime.InteropServices;
using Encore.App;
using Encore.Core;
using Encore.Interop;

namespace Encore.Stats;

/// <summary>How a game runs. Low: how many frames a second it would be if all of them took as long as the slowest 1%.</summary>
public readonly record struct Smoothness(double Fps, double Low, double FrameMs);

/// <summary>When each frame came, for the last ten seconds.</summary>
public sealed class FrameTimes
{
    public const int Span = 10;
    readonly long[] at = new long[1 << 14];   // enough for 1600 a second
    long count;

    public void Add(long time) { at[count++ & at.Length - 1] = time; }
    public long Last => count == 0 ? long.MinValue / 2 : at[count - 1 & at.Length - 1];

    /// <summary>How many came after this moment.</summary>
    public int Since(long time)
    {
        int n = 0;
        while (n < count && n < at.Length && at[count - 1 - n & at.Length - 1] >= time) n++;
        return n;
    }

    /// <summary>Null as long as there's too little to say. now: a game that stopped drawing has 0 fps, not the ones from before.</summary>
    public Smoothness? Read(long now)
    {
        if (count < 2) return null;
        if (now - Last > 2 * Clock.Second) return new(0, 0, 0);
        int all = Since(Last - Span * Clock.Second), second = Math.Max(2, Since(Last - Clock.Second));
        long At(int back) => at[count - 1 - back & at.Length - 1];   // 0 is the last one
        double each = (Last - At(second - 1)) / 1e7 / (second - 1);
        if (each <= 0) return null;
        var took = new long[all - 1];
        for (int i = 0; i < took.Length; i++) took[i] = At(i) - At(i + 1);
        if (took.Length == 0) return new(1 / each, 1 / each, each * 1000);
        Array.Sort(took);
        int slow = Math.Max(1, (int)Math.Round(took.Length * 0.01));
        double worst = took[^slow..].Sum() / 1e7 / slow;
        return new(1 / each, Math.Min(1 / each, 1 / worst), each * 1000);
    }
}

/// <summary>
/// Counts the frames of the game in front without going near it: Windows notices every picture a program hands over.
/// It tells accounts that may listen in about each one as it happens. For all others it only has a counter for each
/// program, so that's looked at a thousand times a second.
/// </summary>
public sealed class FrameCounter : IDisposable
{
    readonly object gate = new();
    /// <summary>One for each window it draws in. The one with the most frames is the game.</summary>
    readonly Dictionary<ulong, FrameTimes> windows = [];
    readonly Func<IEnumerable<long>> cards;
    FrameEvents? events;
    Poll? poll;
    volatile uint pid;
    bool mayListen;
    long again;

    /// <summary>How it counts, for the log.</summary>
    public string Way => events != null ? "events" : poll != null ? "counter" : "nothing";

    public FrameCounter(Func<IEnumerable<long>> cards, bool mayListen = true) { this.cards = cards; this.mayListen = mayListen; }

    /// <summary>Whose frames to count. 0: nobody's.</summary>
    public void Watch(uint program)
    {
        if (program == pid && (program == 0 || events != null || poll is { Dead: false } || Clock.Now < again)) return;
        pid = program;
        poll?.Dispose(); poll = null;
        lock (gate) windows.Clear();
        if (program == 0) { events?.Dispose(); events = null; return; }
        if (events == null && mayListen) mayListen = (events = FrameEvents.Open(Got)) != null;   // a no stays a no until the next start
        if (events == null) poll = Poll.Open(program, cards(), t => Got(program, 0, t));
        again = Clock.Now + 10 * Clock.Second;
    }

    void Got(uint program, ulong window, long time)
    {
        if (program != pid) return;
        lock (gate)
        {
            if (!windows.TryGetValue(window, out var w)) { if (windows.Count > 50) windows.Clear(); windows[window] = w = new(); }
            w.Add(time);
        }
    }

    public Smoothness? Read()
    {
        long now = Clock.Now;
        lock (gate)
        {
            if (events is { Dead: true }) { events.Dispose(); events = null; }
            return windows.Values.MaxBy(w => w.Since(now - 2 * Clock.Second))?.Read(now);
        }
    }

    public void Dispose() { Watch(0); }

    /// <summary>Looks at Windows' counter all the time, on a thread of its own.</summary>
    sealed class Poll : IDisposable
    {
        readonly Kmt.Pictures pictures;
        readonly Action<long> got;
        readonly Thread thread;
        volatile bool stop;
        public bool Dead => !thread.IsAlive;

        Poll(Kmt.Pictures p, Action<long> onFrame)
        {
            pictures = p; got = onFrame;
            thread = new Thread(Run) { IsBackground = true, Name = "Frame counter", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public static Poll? Open(uint pid, IEnumerable<long> cards, Action<long> onFrame) => Kmt.Pictures.Open(pid, cards) is { } p ? new(p, onFrame) : null;

        void Run()
        {
            try
            {
                using var timer = new Timer100ns();
                int moved = 0;
                long check = Clock.Now + Clock.Second / 4;
                while (!stop)
                {
                    timer.Wait(Clock.Second / 1000);
                    long now = Clock.Now;
                    int n = pictures.New();
                    moved += n;
                    for (int i = 0; i < n; i++) got(now);
                    if (now < check) continue;
                    pictures.Check(moved);
                    (moved, check) = (0, now + Clock.Second);
                }
            }
            catch (Exception e) { Log.Error("Counting frames", e); }
            finally { pictures.Dispose(); }
        }

        public void Dispose() { stop = true; thread.Join(1000); }
    }
}

/// <summary>Windows' own diary of finished pictures (ETW), read while it's being written. Not everybody may.</summary>
public sealed unsafe class FrameEvents : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Session
    {
        public uint BufferSize, ProviderId; public ulong Historical; public long TimeStamp; public Guid Guid; public uint ClientContext, Flags;
        public uint KB, Min, Max, MaxFile, Mode, Flush, Enable; public int Age; public uint Buffers, Free, Lost, Written, LogLost, RealLost; public nint Thread; public uint LogFile, Name;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(ulong* session, string name, void* what);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong session, string? name, void* what, uint how);
    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong session, Guid* provider, uint how, byte level, ulong any, ulong all, uint timeout, void* more);
    [DllImport("advapi32.dll")] static extern ulong OpenTraceW(byte* log);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong* traces, uint count, long* from, long* to);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong trace);

    static readonly Guid GraphicsKernel = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    const ushort Present = 184;
    const ulong AboutPresents = 0x8000000;

    /// <summary>Windows calls back without saying for whom, so there can only be one.</summary>
    static FrameEvents? me;

    readonly Action<uint, ulong, long> got;
    readonly string name = Ipc.Name("Frames").Replace(@"Local\", "");
    ulong session, trace;
    Thread? thread;
    public bool Dead => thread is { IsAlive: false };

    FrameEvents(Action<uint, ulong, long> onFrame) => got = onFrame;

    /// <param name="onFrame">Gets the program, the window and the time.</param>
    /// <returns>Null if this Windows account isn't allowed to listen.</returns>
    public static FrameEvents? Open(Action<uint, ulong, long> onFrame)
    {
        if (me != null) return null;
        var e = new FrameEvents(onFrame);
        if (e.Start()) return e;
        e.Dispose();
        return null;
    }

    Session* Properties(byte* room, int size)
    {
        new Span<byte>(room, size).Clear();
        var p = (Session*)room;
        p->BufferSize = (uint)size; p->Flags = 0x20000; p->ClientContext = 1; p->Guid = Guid.NewGuid();
        p->KB = 64; p->Min = 8; p->Max = 32; p->Mode = 0x100 | 0x10; p->Flush = 100;   // straight to us, every 100 ms at least
        p->Name = (uint)sizeof(Session);
        return p;
    }

    bool Start()
    {
        const int size = 1024;
        var room = stackalloc byte[size];
        ControlTraceW(0, name, Properties(room, size), 1);   // one left behind by an Encore that crashed
        ulong s;
        uint e = StartTraceW(&s, name, Properties(room, size));
        if (e != 0) { Log.Write($"Windows doesn't let this account watch frames ({e}), counting them instead"); return false; }
        session = s;

        // Only this one kind of event
        var ids = stackalloc ushort[] { 1, 1, Present };   // wanted, how many, which
        var filter = stackalloc ulong[] { (ulong)ids, 6 | 0x80000200UL << 32 };
        var more = stackalloc byte[48];
        new Span<byte>(more, 48).Clear();
        *(uint*)more = 2; *(nint*)(more + 32) = (nint)filter; *(uint*)(more + 40) = 1;
        var provider = GraphicsKernel;
        if ((e = EnableTraceEx2(session, &provider, 1, 4, AboutPresents, 0, 0, more)) != 0) { Log.Write($"Watching frames doesn't work ({e}), counting them instead"); return false; }

        var log = stackalloc byte[512];
        new Span<byte>(log, 512).Clear();
        fixed (char* n = name)
        {
            *(nint*)(log + 8) = (nint)n; *(uint*)(log + 28) = 0x100 | 0x10000000 | 0x1000;   // live, one record at a time, times as they are
            *(nint*)(log + 424) = (nint)(delegate* unmanaged<byte*, void>)&Record;
            trace = OpenTraceW(log);
        }
        if (trace is ulong.MaxValue or 0) { trace = 0; Log.Write("Reading frames doesn't work, counting them instead"); return false; }
        me = this;
        thread = new Thread(() => { ulong t = trace; ProcessTrace(&t, 1, null, null); }) { IsBackground = true, Name = "Frames", Priority = ThreadPriority.BelowNormal };
        thread.Start();
        return true;
    }

    static readonly double ToClock = 1e7 / Stopwatch.Frequency;

    [UnmanagedCallersOnly]
    static void Record(byte* r)
    {
        if (*(ushort*)(r + 40) != Present || me is not { } it) return;
        long ticks = *(long*)(r + 16), time = (Stopwatch.Frequency == 10_000_000 ? ticks : (long)(ticks * ToClock)) - Clock.Epoch;
        ulong window = *(ushort*)(r + 86) >= 16 ? *(ulong*)(*(byte**)(r + 96) + 8) : 0;
        it.got(*(uint*)(r + 12), window, time);
    }

    public void Dispose()
    {
        if (session != 0) { var room = stackalloc byte[1024]; ControlTraceW(session, null, Properties(room, 1024), 1); session = 0; }
        if (trace != 0) { CloseTrace(trace); trace = 0; }
        thread?.Join(2000);
        if (me == this) me = null;
    }
}
