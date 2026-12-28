using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Encore.Core;

namespace Encore.Audio;

/// <summary>The last second or so of a stream, just as it came in.</summary>
public sealed unsafe class Past
{
    public const int Size = 1 << 16;
    const int Packet = 480;   // 10 ms, that's how Windows cuts everything
    readonly float[] ring = new float[Size * 2];
    readonly long[] cuts = new long[16];   // where it broke off and went on again, lately
    int cut;
    bool heard;
    long due;                 // when the next sample should be there
    readonly Past? of;

    /// <summary>The times of speakers wobble by up to a millisecond, their samples don't. Those of programs are right to the sample.</summary>
    public bool Wobbles { get; init; }
    public Past() { }
    /// <summary>For what's left of a stream after others were taken out of it. Every sample is in the same place in both. Until now nobody was.</summary>
    public Past(Past from) { of = from; cuts = from.cuts; from.ring.CopyTo(ring, 0); End = from.End; }
    /// <summary>The stream itself.</summary>
    public Past Root => of ?? this;

    /// <summary>How many samples there were so far.</summary>
    public long End { get; private set; }

    public void Add(float* d, int n, long time)
    {
        // Now and then Windows drops a packet without a word, and speakers send nothing at all while nobody plays.
        // Counting on as if there had been silence, everything after that keeps its place.
        long off = time == 0 ? 0 : time - due;
        long missing = End == 0 ? 0 : (long)Math.Round(off * 0.0048 / Packet) * Packet;
        if (missing > 0) { Cut(); Skip(missing); Cut(); }
        if (d != null && !heard) { heard = true; Cut(); }   // it was opened in the middle of a sound
        due += (End == 0 || missing != 0 || !Wobbles || Math.Abs(off) > Clock.Second / 200 ? off : off / 128) + Clock.FromSamples(n);
        Put(d, n);
    }

    void Skip(long n) { Put(null, (int)Math.Min(n, Size)); End += n - Math.Min(n, Size); }
    /// <summary>What was left at this place.</summary>
    public void Leave(long at, float* d, int n) { if (at > End) Skip(at - End); Put(d, n); }

    void Cut() => cuts[cut++ & 15] = End;
    /// <summary>Where it broke off or went on again between these two. For a filter that's a loud click that nobody else has.</summary>
    public bool IsCut(long from, long to) { foreach (var c in cuts) if (c > from && c < to) return true; return false; }
    public ReadOnlySpan<long> Cuts => cuts;

    void Put(float* d, int n)
    {
        for (int done = 0; done < n;)
        {
            int at = (int)((End + done) & (Size - 1)), run = Math.Min(n - done, Size - at);
            var to = ring.AsSpan(at * 2, run * 2);
            if (d == null) to.Clear(); else new ReadOnlySpan<float>(d + done * 2, run * 2).CopyTo(to);
            done += run;
        }
        End += n;
    }

    public long TimeOf(long sample) => of != null ? of.TimeOf(sample) : due - Clock.FromSamples(End - sample);
    public long SampleAt(long time) => of != null ? of.SampleAt(time) : End - Clock.ToSamples(due - time);

    /// <summary>What isn't there yet, or any more, is silent.</summary>
    public void Copy(long from, float* to, int n)
    {
        long first = Math.Max(from, Math.Max(0, End - Size)), last = Math.Min(from + n, End);
        if (first > from || last < from + n) new Span<float>(to, n * 2).Clear();
        for (long i = first; i < last;)
        {
            int at = (int)(i & (Size - 1)), run = (int)Math.Min(last - i, Size - at);
            ring.AsSpan(at * 2, run * 2).CopyTo(new Span<float>(to + (i - from) * 2, run * 2));
            i += run;
        }
    }
}

/// <summary>
/// What speakers play besides the programs that are listened to one by one. Windows hides voice chat from everyone who
/// listens to a program, but whoever listens to the speakers gets it. Both get the very same samples, so once it's clear
/// how far apart they are, the programs can be taken out again and leave no trace. A program has what its children play in
/// its sound, that's taken out the same way.
/// </summary>
public sealed unsafe class Remainder
{
    const int Block = 480;                       // 10 ms
    const int Order = 24;                        // how many samples back Noise looks
    const int Lead = Order + 4;                  // samples before a block that Band and Noise need
    const int Reach = 2400;                      // the clocks of two streams can be this far apart
    const int Longest = 9600;                    // how much is compared to find out where a program is
    const double Silent = 1e-8;                  // -80 dB
    const double Loose = 8;                      // voices don't become perfect noise, so only every eighth sample counts as news
    /// <summary>How far behind it works. Programs arrive a bit after the speakers, and finding them takes a bit of what follows.</summary>
    public const long Hold = Clock.Second * 15 / 100;

    sealed class Part
    {
        public bool In, Elsewhere;               // neither: not clear yet
        public bool Certain;                     // it's right there to the sample, no need to look again
        public long Distance;                    // sample in here = sample in there + this
        public long Again, Wait, Since, Missing; // when to look for it again, how long until the next time, when it was found, and since when it isn't there
        public int Tries;
        public bool Seen, Heard;
        public double With, Its, Rest, Count;    // see Check
        public readonly float[] Sound = new float[(Block + Lead) * 2], Edges = new float[Block + Order];
    }

    readonly Past mine;
    readonly Dictionary<Past, Part> parts = [];
    readonly float[] now = new float[(Block + Lead) * 2], edges = new float[Block + Order], sum = new float[Block + Order], left = new float[Block], one = new float[Block], around = new float[(Block + Reach * 2) * 2];
    const int Room = Longest + Reach * 2 + Lead + 32;
    readonly float[] raw = new float[Room * 2], other = new float[Room * 2], bandHere = new float[Room], bandThere = new float[Room], here = new float[Room], there = new float[Room], fits = new float[Reach * 2 + 1];
    long done;
    float open = 1;

    // What the volume of these speakers does to everything on them. With most of them that happens later, so it's exactly 1.
    double level = 1, unsure, offWith, offIts, offRest, offCount;
    bool full = true;

    /// <summary>Was something taken out of the last 10 ms?</summary>
    public bool Touched { get; private set; }
    /// <summary>
    /// With effects on the speakers, an equalizer for example, a program can't be taken out completely, and a bit of it would
    /// pass for a voice. What's left follows the program then, like an echo. This says that it doesn't.
    /// </summary>
    public bool Exact => compared >= 10 && !(follows > 6 * luck && follows > taken * 1e-3);
    double follows, luck, taken;
    int compared;

    /// <summary>How many times 10 ms were left out because a program couldn't be told apart, and how often one was looked for.</summary>
    public int Unclear { get; private set; }
    public int Looked { get; private set; }

    /// <summary>What was left lately, for someone else who has to take that out in turn.</summary>
    public Past Left { get; }

    public Remainder(Past of) { mine = of; done = of.End; Left = new(of); }

    /// <summary>Hands over what's left, up to this time. others: everything that may be in it, each only once. sure: the streams of what certainly is.</summary>
    public void Work(long until, ReadOnlySpan<Past> others, ReadOnlySpan<Past> sure, Interop.AudioStream.Packet use)
    {
        foreach (var k in parts.Keys) { bool there = false; foreach (var o in others) there |= o.Root == k; if (!there) parts.Remove(k); }
        foreach (var o in others) if (!parts.ContainsKey(o.Root)) parts[o.Root] = new();
        done = Math.Max(done, mine.End - Past.Size / 2);   // after the PC slept
        fixed (float* all = now)
            for (var x = all + Lead * 2; done + Block <= mine.End && mine.TimeOf(done + Block) <= until; done += Block)
            {
                mine.Copy(done - Lead, all, Block + Lead);
                bool clean = true;
                Touched = false;
                if (new ReadOnlySpan<float>(x, Block * 2).ContainsAnyExcept(0f)) clean = Separate(all, others, sure, until);

                float goal = clean ? 1 : 0;      // rather nothing than a program that's heard twice
                if (!clean) Unclear++;
                if (goal != 1 || open != 1 || level != 1)
                {
                    float up = (float)(1 / Math.Max(level, 0.05));
                    for (int i = 0; i < Block; i++) { float g = (open + (goal - open) * Math.Min(1, i / 128f)) * up; x[i * 2] *= g; x[i * 2 + 1] *= g; }
                }
                open = goal;
                Left.Leave(done, x, Block);
                use(x, Block, mine.TimeOf(done), false);
            }
    }

    /// <summary>Takes everyone out of this block. False when that didn't work with someone who matters.</summary>
    bool Separate(float* all, ReadOnlySpan<Past> others, ReadOnlySpan<Past> sure, long until)
    {
        // A steady sound fits in more than one place, and the first time there's little to compare. So better check
        foreach (var o in others)
            if (parts[o.Root] is { In: true, Certain: false } p && until >= p.Again)
            {
                Looked++;
                Find(o, p, others);
                p.Again = until + p.Wait;
                p.Wait = Math.Min(p.Wait * 4, 60 * Clock.Second);
            }

        float before = (float)level;
        foreach (var o in others) if (parts[o.Root] is { In: true } p) fixed (float* s = p.Sound) o.Copy(done - p.Distance - Lead, s, Block + Lead);
        Check(all, others, until);
        foreach (var o in others) if (parts[o.Root] is { In: true } p) Subtract(all, p.Sound, before, (float)level);

        // Then whoever isn't clear yet, the loudest first: it's in the way of finding the others
        bool clean = true;
        while (true)
        {
            Past? next = null; double most = Silent;
            foreach (var o in others) if (parts[o.Root] is { In: false, Seen: false } && Around(o) is var loud && loud > most) { most = loud; next = o; }
            if (next == null) break;
            var p = parts[next.Root];
            p.Seen = true;
            if (until >= p.Again) Look(next, p, others, sure.Contains(next.Root), until);
            if (p.In)
            {
                fixed (float* s = p.Sound) next.Copy(done - p.Distance - Lead, s, Block + Lead);
                Subtract(all, p.Sound, (float)level, (float)level);
            }
            else if (!p.Elsewhere && most * level * level > Power(all + Lead * 2, Block) * 0.1) clean = false;   // when the rest is a lot louder, it doesn't matter
        }
        foreach (var o in others) parts[o.Root].Seen = false;
        return clean;
    }

    /// <summary>
    /// Is everyone still where they were, and as loud as they were? What's left has nothing to do with them, so whatever
    /// it still has in common with one of them says how far off that is.
    /// </summary>
    void Check(float* all, ReadOnlySpan<Past> others, long until)
    {
        if (mine.IsCut(done - Lead, done + Block)) return;
        const int n = Block + Order;
        fixed (float* e = edges, t = sum, w = left, q = one)
        {
            Band(all, e, n);
            new Span<float>(t, n).Clear();
            bool some = false, lost = false;
            foreach (var o in others) if (parts[o.Root] is { In: true } p)
                fixed (float* s = p.Sound, b = p.Edges)
                {
                    Band(s, b, n);
                    p.Heard = Along(b, b, Block) > 1e-9;
                    if (!p.Heard) continue;
                    if (o.IsCut(done - p.Distance - Lead, done - p.Distance + Block)) { some = false; break; }
                    some = true;
                    for (int i = 0; i < n; i++) { e[i] -= (float)level * b[i]; t[i] += b[i]; }
                }
            if (!some) return;

            var f = stackalloc float[Order];
            Learn(e, n, f);
            Noise(e + Order, w, Block, f);
            double rest = Along(w, w, Block);

            foreach (var o in others) if (parts[o.Root] is { In: true, Heard: true } p) fixed (float* b = p.Edges)
            {
                Noise(b + Order, q, Block, f);
                double its = Along(q, q, Block);
                p.With += Along(w, q, Block) + level * its; p.Its += its; p.Rest += rest; p.Count += Block;
                double off = Loose * p.Rest / p.Count / p.Its;               // how wrong With / Its can be, squared
                if (!(level * level > 64 * off)) continue;                   // too loud around it to say
                if (p.With / p.Its < 3 * Math.Sqrt(off))                     // it's not there any more
                {
                    p.In = p.Certain = false; lost = true;
                    if (until - p.Since > 2 * Clock.Second) p.Tries = 0;
                    if (p.Tries < 5) p.Again = 0;
                }
                p.With = p.Its = p.Rest = p.Count = 0;
            }
            if (lost) return;

            Noise(t + Order, q, Block, f);
            double same = Along(w, q, Block), whole = Along(q, q, Block);
            if (whole <= 0) return;

            const int part = Block - 32;
            double echo = 0;
            for (int k = 1; k <= 8; k++) { double c = Along(w + 16, q + 16 - k, part); echo += c * c / whole; }
            follows = follows * 0.95 + echo - rest * 8 / part; luck = luck * 0.95 + rest * 4 / part / 6; taken = taken * 0.95 + whole * level * level;
            compared++;

            offWith = offWith * 0.95 + same; offIts = offIts * 0.95 + whole; offRest = offRest * 0.95 + rest; offCount = offCount * 0.95 + Block;
            double by = offWith / offIts, wrong = Loose * offRest / offCount / offIts;
            if (by * by > 25 * wrong && Math.Abs(by) > 0.002) Level(level + by, wrong);   // someone turned the volume
            else if (!full)
            {
                unsure += 4e-8;
                double k = unsure / (unsure + Loose * rest / Block / whole);
                level += k * same / whole; unsure *= 1 - k;
                if (unsure < 1e-5 && (level - 1) * (level - 1) < 9 * unsure) { level = 1; full = true; }
            }
        }
    }

    void Level(double to, double wrong)
    {
        level = Math.Clamp(to, 0.005, 1.25); unsure = wrong; full = false; offWith = offIts = offRest = offCount = 0;
    }

    void Look(Past o, Part p, ReadOnlySpan<Past> others, bool sure, long until)
    {
        Looked++;
        Find(o, p, others);
        // Rather silence for a while than a program that's heard twice
        if (!p.Elsewhere) p.Missing = 0;
        else if (sure)
        {
            if (p.Missing == 0) p.Missing = until;
            p.Elsewhere = until - p.Missing > 5 * Clock.Second;
        }
        p.Again = until + (p.Elsewhere || ++p.Tries > 40 ? Clock.Second : Clock.Second / 20);
        if (p.In) { p.Since = until; p.Again = until + Clock.Second / 4; p.Wait = Clock.Second; }
    }

    /// <summary>How loud something is at about this time, its loudest 10 ms.</summary>
    double Around(Past o)
    {
        double most = 0;
        fixed (float* a = around)
        {
            o.Copy(o.SampleAt(mine.TimeOf(done)) - Reach, a, Block + Reach * 2);
            for (int i = 0; i < Block + Reach * 2; i += Block) most = Math.Max(most, Power(a + i * 2, Block));
        }
        return most;
    }

    /// <summary>Slides a program along what the speakers played until it fits.</summary>
    void Find(Past o, Part p, ReadOnlySpan<Past> others)
    {
        long about = done - o.SampleAt(mine.TimeOf(done)), to = Math.Min(mine.End, o.End + about - Reach), from = Math.Max(0, to - Longest);
        foreach (var k in others) if (k != o && parts[k.Root] is { In: true } q) from = Math.Max(from, q.Distance);   // before that nobody knows what it played
        int n = (int)(to - from) & ~31, m = n + Order;
        if (n < Block * 3) return;
        bool alone = true; Fit f; double now = 0;
        fixed (float* r = raw, l = other, a = bandHere, b = bandThere, h = here, t = there)
        {
            mine.Copy(from - Lead, r, n + Lead);
            foreach (var k in others) if (k != o && parts[k.Root] is { In: true } q)
            {
                k.Copy(from - q.Distance - Lead, l, n + Lead);
                for (int i = 0; i < (n + Lead) * 2; i++) r[i] -= (float)level * l[i];
                alone &= !new ReadOnlySpan<float>(l, (n + Lead) * 2).ContainsAnyExcept(0f);
            }
            var w = stackalloc float[Order];
            Band(r, a, m);
            o.Copy(from - about - Reach - Lead, r, n + Reach * 2 + Lead);
            Band(r, b, m + Reach * 2);
            Learn(a, m, w);
            void Filter(float* a, float* h, float* b, float* t, float* w)
            {
                Noise(a + Order, h, n, w); Mend(mine, h, from, n);
                Noise(b + Order, t, n + Reach * 2, w); Mend(o, t, from - about - Reach, n + Reach * 2);
            }
            Filter(a, h, b, t, w);
            f = Slide(h, t, n);
            double Now() => p.In && about + Reach - p.Distance is >= 0 and <= Reach * 2 and var k ? fits[k] : 0;   // how well it fits where it was so far
            now = Now();
            if (f.Second * 2 > f.Best && f.Best * n > f.All * 200)
            {
                // A steady tone fits again one wave further on, and it can be taken out there just as well. So what counts is how
                // much another place still explains once the best one is out. And the filter took the tone for something to get rid
                // of, it's more exact with one that only knows the rest.
                for (int i = 0; i < m; i++) r[i] = a[i] - (float)f.Gain * b[f.At + i];
                Learn(r, m, w);
                Filter(a, h, b, t, w);
                f = Slide(h, t, n);
                now = Now();
                for (int i = 0; i < n; i++) h[i] -= (float)f.Gain * t[f.At + i];
                f.Second = Slide(h, t, n).Best;
            }
        }

        // Among this many places the best one explains about 20 / n of any noise just by chance
        double chance = f.Best * n / Math.Max(f.All, 1e-20), share = f.Loudest * level * level;
        bool exact = f.Best > 0 && f.All - f.Best < f.All * 2e-5, expected = Math.Abs(f.Gain - level) < level * 0.15;
        if (f.Gain is > 0.005 and < 1.25 && (exact || f.Best > f.Second * 2 && (f.Best > f.All * 0.5 || expected && chance > 200 || alone && chance > 600)))
        {
            if (!p.In || (f.Best - now) * n > (f.All - f.Best) * 30) { p.Distance = about + Reach - f.At; p.With = p.Its = p.Rest = p.Count = 0; }
            if (exact ? Math.Abs(f.Gain - level) > 1e-4 : !expected && !p.In) Level(f.Gain, Loose * Math.Max(0, f.All - f.Best) / n / (f.Best / (f.Gain * f.Gain)));
            p.In = true; p.Certain = exact; p.Elsewhere = false;
        }
        else if (!p.In) p.Elsewhere = share > f.All * 0.04 && f.Best < Math.Min(share, f.All) * 0.25;   // it would be here by now
    }

    /// <summary>Takes the clicks out of a filtered sound that come from where it broke off.</summary>
    static void Mend(Past o, float* s, long from, int n)
    {
        foreach (var c in o.Cuts) for (long i = Math.Max(0, c - from); i < Math.Min(n, c - from + Lead); i++) s[i] = 0;
    }

    struct Fit { public double All, Best, Second, Loudest, Gain; public int At; }

    /// <summary>Where a sound fits best along another one, how much of it that explains, and how much the next best place would.</summary>
    Fit Slide(float* h, float* t, int n)
    {
        var f = new Fit { All = Along(h, h, n) };
        double its = 0; for (int i = 0; i < n; i++) its += t[i] * (double)t[i];   // exactly, because it's carried on from here
        for (int k = 0; k <= Reach * 2; k++)
        {
            if (k > 0) its += t[k + n - 1] * (double)t[k + n - 1] - t[k - 1] * (double)t[k - 1];
            f.Loudest = Math.Max(f.Loudest, its);
            fits[k] = 0;
            if (its < 1e-12 || f.All == 0) continue;
            double same = Along(h, t + k, n), fit = same * same / its;
            if (same <= 0) continue;
            fits[k] = (float)fit;
            if (fit > f.Best) { f.Best = fit; f.At = k; f.Gain = same / its; }
        }
        // Right next to the best place it nearly fits too. Is there another one further off that's about as good?
        int x = f.At, y = f.At;
        while (x > 0 && fits[x - 1] < fits[x]) x--;
        while (y < Reach * 2 && fits[y + 1] < fits[y]) y++;
        for (int k = 0; k <= Reach * 2; k++) if (k < x || k > y) f.Second = Math.Max(f.Second, fits[k]);
        return f;
    }

    /// <summary>
    /// Both channels in one, and less of the lowest and highest tones: when Windows converts the sample rate, the highest
    /// ones are where the two ways differ. s starts 4 samples early.
    /// </summary>
    static void Band(float* s, float* d, int n)
    {
        float a = Mono(s, 1), b = Mono(s, 2), c = Mono(s, 3);
        for (int i = 0; i < n; i++) { float v = Mono(s, i + 4); d[i] = v + c - b - a; a = b; b = c; c = v; }
    }
    static float Mono(float* s, int i) => s[i * 2] + s[i * 2 + 1] * 0.5f;

    /// <summary>
    /// Finds the filter that leaves nothing of a sound but noise (linear prediction). Only then does it mean something when
    /// two sounds are alike: two that only have low tones always are, a little, somewhere.
    /// </summary>
    static void Learn(float* s, int n, float* filter)
    {
        var r = stackalloc double[Order + 1]; var a = stackalloc double[Order + 1];
        var w = stackalloc float[1024 + Order + 32];
        for (int k = 0; k <= Order; k++) { r[k] = 0; a[k] = 0; }
        int step = Math.Min(n, 1024);                                        // in pieces that fade in and out, so their ends don't count
        for (int at = 0; at + step <= n; at += step / 2)
        {
            for (int i = 0; i < step; i++) { float v = (i + 0.5f) / step; w[i] = s[at + i] * 4 * v * (1 - v); }
            for (int i = step; i < 1024 + Order + 32; i++) w[i] = 0;
            for (int k = 0; k <= Order; k++) r[k] += Along(w, w + k, 1024);
        }
        double off = r[0] = r[0] * 1.00001 + 1e-20;
        for (int i = 1; i <= Order; i++)
        {
            double c = r[i]; for (int j = 1; j < i; j++) c += a[j] * r[i - j];
            double k = -c / off;
            for (int j = 1, m = i - 1; j <= m; j++, m--) { double u = a[j] + k * a[m], v = a[m] + k * a[j]; a[j] = u; a[m] = v; }
            a[i] = k; off *= 1 - k * k;
        }
        for (int i = 0; i < Order; i++) filter[i] = (float)a[Order - i];     // backwards, to lay it along the samples
    }

    /// <summary>s has Order samples before it.</summary>
    static void Noise(float* s, float* d, int n, float* filter)
    {
        Vector256<float> a = Vector256.Load(filter), b = Vector256.Load(filter + 8), c = Vector256.Load(filter + 16);
        for (int i = 0; i < n; i++) { var p = s + i - Order; d[i] = s[i] + Vector256.Sum(a * Vector256.Load(p) + b * Vector256.Load(p + 8) + c * Vector256.Load(p + 16)); }
    }

    void Subtract(float* all, float[] sound, float before, float after)
    {
        Touched |= sound.AsSpan(Lead * 2).ContainsAnyExcept(0f);
        var x = all + Lead * 2;
        fixed (float* p = sound)
        {
            var y = p + Lead * 2;
            if (before == after) { var g = Vector256.Create(after); for (int i = 0; i < Block * 2; i += 8) (Vector256.Load(x + i) - Vector256.Load(y + i) * g).Store(x + i); }
            else for (int i = 0; i < Block; i++) { float g = before + (after - before) * (i + 1) / Block; x[i * 2] -= y[i * 2] * g; x[i * 2 + 1] -= y[i * 2 + 1] * g; }
        }
    }

    static double Power(float* s, int frames)
    {
        var sum = Vector256<float>.Zero;
        for (int i = 0; i < frames * 2; i += 8) { var v = Vector256.Load(s + i); sum += v * v; }
        return Vector256.Sum(sum) / (frames * 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static double Along(float* a, float* b, int n)
    {
        Vector256<float> s = default, t = default, u = default, v = default;
        for (int i = 0; i < n; i += 32)
        {
            s += Vector256.Load(a + i) * Vector256.Load(b + i); t += Vector256.Load(a + i + 8) * Vector256.Load(b + i + 8);
            u += Vector256.Load(a + i + 16) * Vector256.Load(b + i + 16); v += Vector256.Load(a + i + 24) * Vector256.Load(b + i + 24);
        }
        return Vector256.Sum(s + t + (u + v));
    }
}
