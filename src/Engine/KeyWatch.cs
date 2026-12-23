using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Engine;

/// <summary>What was down when, on one monitor. Reaches back as far as the replay.</summary>
public sealed class KeyLog
{
    /// <summary>No game had the keyboard, so nothing was looked at.</summary>
    public const ulong Away = ulong.MaxValue;

    readonly List<(long Time, ulong Down)> list = [];
    readonly object gate = new();

    public void Add(long time, ulong down)
    {
        lock (gate) if (list.Count == 0 ? down != Away : list[^1].Down != down) list.Add((time, down));
    }

    /// <summary>Forgets what's older, except what was down at that moment.</summary>
    public void TrimBefore(long time)
    {
        lock (gate)
        {
            int n = list.FindLastIndex(x => x.Time <= time);
            if (n > 0) list.RemoveRange(0, n);
        }
    }

    public void Clear() { lock (gate) list.Clear(); }

    /// <summary>What was down at from, and every change until to.</summary>
    public List<(long Time, ulong Down)> Look(long from, long to)
    {
        lock (gate)
        {
            int a = list.FindLastIndex(x => x.Time <= from);
            var l = new List<(long, ulong)> { (from, a < 0 ? Away : list[a].Down) };
            for (int i = a + 1; i < list.Count && list[i].Time < to; i++) l.Add(list[i]);
            return l;
        }
    }

    /// <summary>
    /// Puts what was down in these stretches of real time onto a file's own timeline. done: how far it is already, for a
    /// recording that grows bit by bit. False if no game was in front so far.
    /// </summary>
    public bool Fill(KeyTrack t, IReadOnlyList<(long From, long To, long At)> pieces, long done = long.MinValue, long until = long.MaxValue)
    {
        bool any = t.Changes.Count > 0;
        foreach (var (from, to, at) in pieces)
        {
            long a = Math.Max(from, done), b = Math.Min(to, until);
            if (b <= a) continue;
            foreach (var (time, down) in Look(a, b))
            {
                if (!any && down == Away) continue;
                any = true;
                t.Add((time - from + at) / 10_000, down == Away ? 0 : down);
            }
        }
        return any;
    }
}

/// <summary>
/// Listens to the keys and mouse buttons of the overlay, but only while it's turned on and a game has the keyboard. Only
/// the keys that are drawn are looked at, and they're kept nowhere but in memory and in the clips.
/// </summary>
public sealed unsafe class KeyWatch : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort Page, Usage; public uint Flags; public nint Window; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(Device* d, uint n, uint size);
    [DllImport("user32.dll", SetLastError = true)] static extern int GetRawInputBuffer(byte* data, uint* size, uint header);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint p);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint h);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);

    // The keys on the right side of the keyboard light up the same ones. Up here they have bits of their own, so letting
    // go of one doesn't let go of the other.
    const int RightShift = 40, RightCtrl = 41, RightAlt = 42;

    /// <summary>Where the keys are on the keyboard, whatever is printed on them. 0xE000: the ones that were added later.</summary>
    static readonly (int Bit, uint Scan)[] Keys =
    [
        ((int)OverlayKey.Tilde, 0x29), ((int)OverlayKey.D1, 0x02), ((int)OverlayKey.D2, 0x03), ((int)OverlayKey.D3, 0x04), ((int)OverlayKey.D4, 0x05), ((int)OverlayKey.D5, 0x06),
        ((int)OverlayKey.Tab, 0x0F), ((int)OverlayKey.Q, 0x10), ((int)OverlayKey.W, 0x11), ((int)OverlayKey.E, 0x12), ((int)OverlayKey.R, 0x13), ((int)OverlayKey.T, 0x14),
        ((int)OverlayKey.A, 0x1E), ((int)OverlayKey.S, 0x1F), ((int)OverlayKey.D, 0x20), ((int)OverlayKey.F, 0x21), ((int)OverlayKey.G, 0x22),
        ((int)OverlayKey.Shift, 0x2A), ((int)OverlayKey.Z, 0x2C), ((int)OverlayKey.X, 0x2D), ((int)OverlayKey.C, 0x2E), ((int)OverlayKey.V, 0x2F), ((int)OverlayKey.B, 0x30),
        ((int)OverlayKey.Ctrl, 0x1D), ((int)OverlayKey.Alt, 0x38), ((int)OverlayKey.Space, 0x39), (RightShift, 0x36), (RightCtrl, 0xE01D), (RightAlt, 0xE038),
    ];
    static readonly (OverlayKey Key, int Down, int Up, int Virtual)[] Buttons =
        [(OverlayKey.Left, 1, 2, 1), (OverlayKey.Right, 4, 8, 2), (OverlayKey.Middle, 0x10, 0x20, 4), (OverlayKey.Back, 0x40, 0x80, 5), (OverlayKey.Forward, 0x100, 0x200, 6)];

    const long Every = Clock.Second / 125;
    /// <summary>Even the shortest tap is on screen this long, and so is a turn of the wheel, which has no end of its own.</summary>
    const long Tap = Clock.Second * 3 / 100, Turn = Clock.Second * 12 / 100;

    readonly AppTracker tracker;
    readonly Thread thread;
    readonly ManualResetEvent stop = new(false);
    readonly Dictionary<string, KeyLog> logs = [];
    readonly int[] byScan = new int[512], codes = new int[64];
    readonly long[] since = new long[64];
    ulong down, ending, sure, doubted;
    volatile bool on;
    long keep = 60 * Clock.Second;

    /// <summary>Turned off, it forgets everything.</summary>
    public bool On { set { on = value; tracker.WantFront = value; } }
    /// <summary>How far back it has to be known. A bit more is kept, for recordings on a slow drive.</summary>
    public long Keep { set => Interlocked.Exchange(ref keep, value + 60 * Clock.Second); }

    public KeyWatch(AppTracker tracker)
    {
        this.tracker = tracker;
        Array.Fill(byScan, -1);
        foreach (var (bit, scan) in Keys) { byScan[Index(scan)] = bit; codes[bit] = (int)MapVirtualKeyW(scan, 3); }
        foreach (var b in Buttons) codes[(int)b.Key] = b.Virtual;
        thread = new Thread(Run) { IsBackground = true, Name = "Overlay keys", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    static int Index(uint scan) => (int)(scan & 0xFF) | (scan > 0xFF ? 0x100 : 0);

    /// <summary>What was down while a game was on that monitor.</summary>
    public KeyLog Of(string device) { lock (logs) return logs.TryGetValue(device, out var l) ? l : logs[device] = new(); }

#if SELFTEST
    /// <summary>For tests: this instead of the real keyboard, as if a game was in front on the main monitor all the time.</summary>
    public static Func<long, ulong>? Pretend = Environment.GetEnvironmentVariable("ENCORE_KEYS") is { Length: > 0 } ? t => 1UL << (int)(t / (Clock.Second / 5) % 32) : null;
    /// <summary>For tests: this window counts as the game.</summary>
    public static AppTracker.InFront? PretendGame;
    public long Seen, SeenKeys, SeenWheel;
    static bool Pretending => Pretend != null;
#else
    const bool Pretending = false;
#endif

    void Run()
    {
        nint window = CreateWindowExW(0, "Static", "Encore overlay", 0, 0, 0, 0, 0, -3, 0, 0, 0);   // message-only
        var buffer = (byte*)NativeMemory.AlignedAlloc(Room, 8);
        using var timer = new Timer100ns();
        KeyLog? log = null;
        AppTracker.InFront? game = null;
        long lastCheck = 0, lastTrim = 0;
        bool was = false;
        try
        {
            while (!stop.WaitOne(log == null && !Pretending ? 200 : 0))
            {
                long now = Clock.Now;
                if (was && !on) lock (logs) foreach (var l in logs.Values) l.Clear();
                was = on;
                if (now - lastTrim > 10 * Clock.Second) { lastTrim = now; lock (logs) foreach (var l in logs.Values) l.TrimBefore(now - Interlocked.Read(ref keep)); }
#if SELFTEST
                if (Pretend is { } pretend) { if (on && Capture.Monitors.Current.FirstOrDefault(m => m.Primary) is { } p) Of(p.Device).Add(now, pretend(now)); timer.Wait(Every); continue; }
#endif
                var front = on ? tracker.Front : null;
                if (front != null && Win32.GetForegroundWindow() != front.Window) front = null;
#if SELFTEST
                if (on && PretendGame is { } g) front = g;
#endif
                if (front != game)
                {
                    log?.Add(now, KeyLog.Away);
                    if (front == null) { if (log != null) Listen(window, false); log = null; }
                    else
                    {
                        if (log == null && !Listen(window, true)) { stop.WaitOne(5000); continue; }
                        Drain(buffer, now, null);   // that was for something else
                        log = Of(front.Device);
                        down = sure = Held();
                        ending = doubted = 0;
                        log.Add(now, Shown);
                    }
                    game = front;
                }
                if (log == null) continue;
                timer.Wait(Every);
                now = Clock.Now;
#if SELFTEST
                if (PretendGame == null)
#endif
                if (Win32.GetForegroundWindow() != game!.Window) continue;   // what's typed there is none of our business
                Drain(buffer, now, log);
                if (ending != 0) LetGo(now, log);
                if (now - lastCheck > Clock.Second / 5) { lastCheck = now; Check(now, log); }
            }
        }
        catch (Exception e) { Log.Error("Overlay keys", e); }
        finally
        {
            if (log != null) Listen(window, false);
            DestroyWindow(window);
            NativeMemory.AlignedFree(buffer);
        }
    }

    const int Room = 64 << 10;

    static bool Listen(nint window, bool on)
    {
        var d = stackalloc Device[2];
        uint flags = on ? 0x100u : 1u;   // also while another program is in front, or not anymore
        d[0] = new() { Page = 1, Usage = 6, Flags = flags, Window = on ? window : 0 };
        d[1] = new() { Page = 1, Usage = 2, Flags = flags, Window = on ? window : 0 };
        bool ok = RegisterRawInputDevices(d, 2, (uint)sizeof(Device));
        if (!ok) Log.Write($"Overlay keys: Windows said no ({Marshal.GetLastPInvokeError()})");
        return ok;
    }

    /// <summary>
    /// Everything that happened since the last look, in one go. A fast mouse reports thousands of moves a second, and
    /// taking them one by one would cost more than all the rest.
    /// </summary>
    void Drain(byte* buffer, long now, KeyLog? log)
    {
        while (true)
        {
            uint size = Room;
            int n = GetRawInputBuffer(buffer, &size, Head);
            if (n <= 0) return;
            if (log != null) Take(buffer, n, now, log);
        }
    }

    const int Head = 24;

    /// <summary>n events as Windows hands them over.</summary>
    internal void Take(byte* p, int n, long now, KeyLog log)
    {
        for (; n > 0; n--, p += *(uint*)(p + 4) + 7 & ~7u)
        {
            var data = p + Head;
            uint type = *(uint*)p;
#if SELFTEST
            Seen++;
            if (type == 1 && *(ushort*)(data + 6) == 0xE8) SeenKeys += 1 + (*(ushort*)(data + 2) & 1) * 1000;
            if (type == 0 && *(ushort*)(data + 4) == 0x400) SeenWheel++;
#endif
            if (type == 1) Key(*(ushort*)data, *(ushort*)(data + 2), *(ushort*)(data + 6), now);
            else if (type == 0 && *(ushort*)(data + 4) != 0) Mouse(*(ushort*)(data + 4), *(short*)(data + 6), now);
            else continue;
            log.Add(now, Shown);
        }
    }

    void Key(uint scan, uint flags, int code, long now)
    {
        if (code == 0xFF || (flags & 4) != 0) return;   // half of a longer code, or the Pause key pretending to be Ctrl
        if (scan == 0) scan = MapVirtualKeyW((uint)code, 0);
        bool later = (flags & 2) != 0;
        if (scan > 0xFF || later && scan is 0x2A or 0x36) return;   // a shift that Windows makes up around some keys
        int bit = byScan[Index(scan | (later ? 0xE000u : 0))];
        if (bit < 0) return;
        if ((flags & 1) != 0) { Up(bit, now); return; }
        if (code is not (0x10 or 0x11 or 0x12)) codes[bit] = code;
        Down(bit, now);
    }

    void Mouse(int flags, short turned, long now)
    {
        foreach (var (key, pressed, let, _) in Buttons)
        {
            if ((flags & pressed) != 0) Down((int)key, now);
            if ((flags & let) != 0) Up((int)key, now);
        }
        if ((flags & 0x400) == 0 || turned == 0) return;
        var way = turned > 0 ? OverlayKey.WheelUp : OverlayKey.WheelDown;
        down &= ~KeyTrack.Bit(turned > 0 ? OverlayKey.WheelDown : OverlayKey.WheelUp);
        Down((int)way, now);
        ending |= KeyTrack.Bit(way);
    }

    void Down(int bit, long now)
    {
        ulong b = 1UL << bit;
        ending &= ~b;
        if ((down & b) != 0 && bit != (int)OverlayKey.WheelUp && bit != (int)OverlayKey.WheelDown) return;   // it's just held
        down |= b; doubted &= ~b;
        if (Pressed(codes[bit])) sure |= b; else sure &= ~b;
        since[bit] = now;
    }

    void Up(int bit, long now)
    {
        ulong b = 1UL << bit;
        if (now - since[bit] >= Tap) down &= ~b; else ending |= down & b;
    }

    /// <summary>Taps and turns of the wheel that have been on screen long enough.</summary>
    internal void LetGo(long now, KeyLog log)
    {
        for (int bit = 0; bit < 64; bit++)
        {
            ulong b = 1UL << bit;
            if ((ending & b) == 0 || now - since[bit] < (bit is (int)OverlayKey.WheelUp or (int)OverlayKey.WheelDown ? Turn : Tap)) continue;
            down &= ~b; ending &= ~b;
        }
        log.Add(now, Shown);
    }

    /// <summary>What the overlay shows: left or right doesn't matter there.</summary>
    ulong Shown => down & KeyTrack.All
        | ((down >> RightShift & 1) << (int)OverlayKey.Shift) | ((down >> RightCtrl & 1) << (int)OverlayKey.Ctrl) | ((down >> RightAlt & 1) << (int)OverlayKey.Alt);

    static bool Pressed(int code) => code != 0 && (GetAsyncKeyState(code) & 0x8000) != 0;

    /// <summary>What's held right now, for when a game comes to the front.</summary>
    ulong Held()
    {
        ulong all = 0;
        for (int bit = 0; bit < 64; bit++) if (Pressed(codes[bit])) all |= 1UL << bit;
        return all;
    }

    /// <summary>
    /// Windows doesn't tell about a key that's let go behind an admin prompt or the lock screen, and nothing may stay down
    /// forever. Only for keys that Windows itself called pressed before: with some games it doesn't keep track of them.
    /// </summary>
    void Check(long now, KeyLog log)
    {
        ulong gone = 0;
        for (int bit = 0; bit < 64; bit++)
        {
            ulong b = 1UL << bit;
            if ((down & ~ending & b) == 0) continue;
            if (Pressed(codes[bit])) sure |= b; else if ((sure & b) != 0) gone |= b;
        }
        down &= ~(gone & doubted);
        doubted = gone;
        log.Add(now, Shown);
    }

    public void Dispose() { stop.Set(); thread.Join(1000); }
}
