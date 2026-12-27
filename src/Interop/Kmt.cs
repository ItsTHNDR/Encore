using System.Runtime.InteropServices;

namespace Encore.Interop;

/// <summary>
/// What Windows itself knows about the graphics cards: the numbers behind its Task Manager. The same for every make of
/// card, no special rights needed, and nothing goes near a game.
/// </summary>
public static unsafe class Kmt
{
    [StructLayout(LayoutKind.Sequential)] struct Question { public uint Adapter; public int Type; public void* Data; public uint Size; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct ByLuid { public long Luid; public uint Adapter; }
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryStatistics(byte* q);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(Question* q);
    [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ByLuid* o);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(uint* adapter);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);

    static bool Info(uint adapter, int type, void* data, int size)
    {
        var q = new Question { Adapter = adapter, Type = type, Data = data, Size = (uint)size };
        return D3DKMTQueryAdapterInfo(&q) == 0;
    }

    // One question for all statistics: what about, which card, which program, which part of the card
    const int StatsSize = 0x328, Answer = 24;
    static bool Stats(byte* q, int about, long luid, nint process, uint part)
    {
        new Span<byte>(q, StatsSize).Clear();
        *(int*)q = about; *(long*)(q + 4) = luid; *(nint*)(q + 16) = process; *(uint*)(q + 0x320) = part;
        return D3DKMTQueryStatistics(q) == 0;
    }

    /// <summary>One card, to ask again and again.</summary>
    public sealed class Card : IDisposable
    {
        public long Luid { get; }
        uint handle;
        /// <summary>The parts of the card that work on their own, and which of them draw.</summary>
        readonly List<uint> drawing = [];
        readonly Dictionary<uint, long> busy = [];
        long lastBusy;

        Card(long luid, uint adapter) { Luid = luid; handle = adapter; }

        /// <summary>Null if Windows doesn't know it (anymore).</summary>
        public static Card? Open(long luid)
        {
            var o = new ByLuid { Luid = luid };
            if (D3DKMTOpenAdapterFromLuid(&o) != 0) return null;
            var c = new Card(luid, o.Adapter);
            var q = stackalloc byte[StatsSize];
            for (uint n = 0; n < 64 && Stats(q, 5, luid, 0, n); n++) if (n == 0 || c.Draws(n)) c.drawing.Add(n);   // the first one always does
            return c;
        }

        /// <summary>Whether this part of the card is for 3D.</summary>
        bool Draws(uint node)
        {
            const int size = 4 + 74;   // number, then kind, name, flags and two more bytes, with nothing in between
            var m = stackalloc byte[size];
            new Span<byte>(m, size).Clear();
            *(uint*)m = node;
            return Info(handle, 25, m, size) && *(int*)(m + 4) == 1;
        }

        /// <summary>A real card that draws. False for virtual monitors, which go by the name of the card behind them.</summary>
        public bool Real { get { uint t = 1; return !Info(handle, 15, &t, 4) || (t & 0x45) == 1; } }

        /// <summary>Where it's plugged in.</summary>
        public (uint Bus, uint Device)? Slot { get { var a = stackalloc uint[3]; return Info(handle, 6, a, 12) ? (a[0], a[1]) : null; } }

        /// <summary>In °C. Null if the driver doesn't say.</summary>
        public double? Temperature
        {
            get
            {
                var p = stackalloc byte[64];
                new Span<byte>(p, 64).Clear();
                if (!Info(handle, 62, p, 64)) return null;
                double t = *(uint*)(p + 56) / 10.0;
                return t is > 0 and < 200 ? t : null;
            }
        }

        /// <summary>How fast it runs right now, in MHz.</summary>
        public double? Clock
        {
            get
            {
                var p = stackalloc byte[56];
                new Span<byte>(p, 56).Clear();
                return Info(handle, 61, p, 56) && *(ulong*)(p + 8) is var hz and > 0 ? hz / 1e6 : null;
            }
        }

        /// <summary>Its own memory: how much is in use by all programs together, and how much there is. In bytes.</summary>
        public (double Used, double All)? Memory
        {
            get
            {
                var q = stackalloc byte[StatsSize];
                double used = 0, all = 0;
                for (uint i = 0; i < 32 && Stats(q, 3, Luid, 0, i); i++)
                {
                    byte* r = q + Answer;
                    if (*(uint*)(r + 40) != 0) continue;   // that's a part of the PC's memory it may use too
                    all += *(ulong*)r; used += *(ulong*)(r + 16);
                }
                return all > 0 ? (used, all) : null;
            }
        }

        /// <summary>How much of the time since the last call it was drawing, from 0 to 1. Null the first time.</summary>
        public double? Busy()
        {
            var q = stackalloc byte[StatsSize];
            long now = Win32.Now, passed = now - lastBusy;
            bool first = lastBusy == 0;
            double most = 0;
            foreach (var n in drawing)
            {
                if (!Stats(q, 5, Luid, 0, n)) continue;
                long t = *(long*)(q + Answer);
                if (!first) most = Math.Max(most, (double)(t - busy.GetValueOrDefault(n, t)) / Math.Max(1, passed));
                busy[n] = t;
            }
            lastBusy = now;
            return first || passed > 50_000_000 ? null : Math.Min(1, most);
        }

        public void Dispose() { uint h = handle; handle = 0; if (h != 0) D3DKMTCloseAdapter(&h); }
    }

    /// <summary>
    /// A counter that goes up with every picture one program hands over. Windows counts the packets each program puts in
    /// line at the card: one kind of them is a finished picture on its way to the screen. Which one depends on whether the
    /// game has the screen for itself, so it's found out by looking which one moves.
    /// </summary>
    public sealed class Pictures : IDisposable
    {
        static readonly int[] Kinds = [3, 7];   // handed straight to the screen, or to Windows, which puts it there
        readonly nint process;
        readonly List<(long Luid, uint Node)> places = [];
        readonly uint[] before;
        int at = -1;          // the place and kind that counts pictures
        uint last;
        int still;

        Pictures(nint h, List<(long, uint)> p) { process = h; places = p; before = new uint[p.Count * Kinds.Length]; }

        /// <summary>Null if Windows doesn't let us look at that program: one that runs as administrator, for example.</summary>
        public static Pictures? Open(uint pid, IEnumerable<long> cards)
        {
            nint h = OpenProcess(0x400, false, pid);
            if (h == 0) return null;
            var q = stackalloc byte[StatsSize];
            var p = new List<(long, uint)>();
            foreach (var luid in cards) for (uint n = 0; n < 32 && Stats(q, 6, luid, h, n); n++) p.Add((luid, n));
            if (p.Count == 0) { Win32.CloseHandle(h); return null; }
            var it = new Pictures(h, p);
            it.Compare();
            return it;
        }

        uint Count(int i)
        {
            var q = stackalloc byte[StatsSize];
            var (luid, node) = places[i / Kinds.Length];
            return Stats(q, 6, luid, process, node) ? *(uint*)(q + Answer + 76 + Kinds[i % Kinds.Length] * 8) : 0;
        }

        /// <summary>Which of them moved most since the last time.</summary>
        int Compare()
        {
            int best = -1; uint most = 0;
            for (int i = 0; i < before.Length; i++)
            {
                uint n = Count(i), more = n - before[i];
                if (before[i] != 0 && more < 1u << 20 && more > most) { most = more; best = i; }
                before[i] = n;
            }
            return best;
        }

        /// <summary>How many pictures since the last call. Meant to be called all the time.</summary>
        public int New()
        {
            if (at < 0) return 0;
            uint n = Count(at), more = n - last;
            last = n;
            return more < 1000 ? (int)more : 0;
        }

        /// <summary>Once in a while: is this still the right counter? moved: how many it counted since the last time.</summary>
        public void Check(int moved)
        {
            int best = Compare();
            still = moved == 0 ? still + 1 : 0;
            if (best < 0 || best == at || at >= 0 && still < 2) return;
            at = best; last = before[best]; still = 0;
        }

        public void Dispose() => Win32.CloseHandle(process);
    }
}
