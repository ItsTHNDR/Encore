using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using V = System.Runtime.Intrinsics.Vector256;

namespace Encore.Audio;

/// <summary>
/// Takes the noise out of a microphone: fans, hiss and hum at any time, and keyboard or mouse clicks while nobody talks.
/// It works on short, overlapping pieces of sound. For every frequency it keeps track of how loud the noise is, and turns
/// down whatever doesn't stand out from that. Nobody is listening live, so it can hear a fifth of a second ahead before it
/// decides whether something is a voice. Everything comes out with the time it was heard at, so nothing moves.
/// </summary>
public sealed unsafe class NoiseCleaner
{
    public delegate void Clean(float* data, int frames, long time, bool gap);

    const MethodImplOptions Fast = MethodImplOptions.AggressiveOptimization;   // .NET would run the slow version for the first few seconds
    const int N = 1024, Hop = N / 4, Bins = N / 2 + 1, Room = Bins + 7 & ~7, Rate = 48000;
    const int Ahead = 34;     // hops it listens ahead: 181 ms
    const int Hold = 45;      // hops it stays open after a voice: 240 ms
    const float Floor = 0.1f, Shut = 0.04f;   // what's left of the noise, and of everything while nobody talks
    const float Nothing = 1e-5f;   // -80 dB: there's always a bit of noise, even if a mic claims there isn't
    /// <summary>How much later the sound comes out again, in samples.</summary>
    public const int Delay = (4 + Ahead) * Hop;

    readonly Clean output;
    readonly Fft fft = new(N);
    readonly float[] window = new float[N];
    readonly float[] last = new float[N * 2], sum = new float[N * 2], re = new float[N], im = new float[N];
    readonly float[] ready = new float[(Ahead + 1) * Hop * 2];   // cleaned, waiting for the decision
    readonly Queue<(long Sample, long Time)> marks = new();

    // Per frequency
    readonly float[] power = new float[Room], noise = new float[Room], calm = new float[Room], presence = new float[Room], before = new float[Room];
    readonly float[] prior = new float[Room], post = new float[Room], around = new float[Room], near = new float[Room], gain = new float[Room];
    int learned;              // hops heard so far, up to Learning
    const int Learning = Rate / Hop;   // it fades in over the first second: better some noise than half a word missing

    // Where in the stream it is, in samples since it began
    long heard, given;
    int fresh;                // samples of the next hop that are there already
    long hop;                 // hops since the beginning
    bool jumped = true;

    // Is it a voice?
    const int Slower = 4, Look = 360, MinLag = 30, MaxLag = 171;   // at 12 kHz: 30 ms, 400 to 70 Hz
    readonly float[] low = new float[Look + MaxLag + 1];
    float f1, f2, f3, f4;
    const int Syllable = 14, Breath = 40;   // hops: 75 ms with a pitch, or 213 without
    int pitched, steady, pitch;   // the last hops as bits: something with a pitch, and the same pitch as just before
    ulong busy;                   // same: louder than the noise
    readonly float[] levels = new float[Breath], strengths = new float[Syllable];
    float lately;
    long voice;                   // the last hop that was part of a voice. The start counts as one: it may be in the middle of a word
    long spoken = Never, since;   // the last hop with a pitch, and where that began
    const long Never = long.MinValue / 2;
    float gate = Shut;

    public NoiseCleaner(Clean output)
    {
        this.output = output;
        for (int i = 0; i < N; i++) window[i] = MathF.Sqrt(0.5f - 0.5f * MathF.Cos(MathF.Tau * i / N));
        Array.Fill(noise, Nothing);
    }

    /// <summary>data: stereo, null for silence. time: when its first sample was heard, 0 if unknown.</summary>
    public void Push(float* data, int n, long time, bool gap)
    {
        if (time != 0)
        {
            if (marks.Count > 0)
            {
                // The same rules as for putting it on the timeline: small differences are only the clock being a bit off
                double off = Math.Abs(time - TimeOf(heard)) * (Rate / 1e7);
                if (off > Rate / 20 || gap && off > Rate / 100) Flush();
            }
            marks.Enqueue((heard, time));
        }
        heard += n;
        fixed (float* l = last)
            while (n > 0)
            {
                int k = Math.Min(n, Hop - fresh);
                var to = new Span<float>(l + (N - Hop + fresh) * 2, k * 2);
                if (data == null) to.Clear(); else { new ReadOnlySpan<float>(data, k * 2).CopyTo(to); data += k * 2; }
                fresh += k; n -= k;
                if (fresh == Hop) Step(long.MaxValue);
            }
    }

    /// <summary>Hands out what it still has. After that something new can begin. What it knows about the noise stays.</summary>
    public void Flush()
    {
        long end = heard;
        while (given < end)
        {
            Array.Clear(last, (N - Hop + fresh) * 2, (Hop - fresh) * 2);
            Step(end);
        }
        foreach (var a in new[] { last, sum, ready, before, low, levels, strengths }) Array.Clear(a);
        marks.Clear();
        heard = given = hop = 0; fresh = pitched = steady = pitch = 0; busy = 0; f1 = f2 = f3 = f4 = lately = 0;
        voice = 0; spoken = Never; gate = Shut; jumped = true;
    }

    long TimeOf(long sample)
    {
        var (s, t) = (0L, 0L);
        foreach (var m in marks) { if (m.Sample > sample) break; (s, t) = m; }
        return t == 0 ? 0 : t + (sample - s) * 10_000_000 / Rate;
    }

    /// <summary>Another hop is there. end: where the sound stops, if it does.</summary>
    [MethodImpl(Fast)]
    void Step(long end)
    {
        fixed (float* l = last, r = re, i = im, w = window, s = sum, g = gain, p = power)
        {
            if (new ReadOnlySpan<float>(l, N * 2).ContainsAnyExcept(0f))
            {
                // Left and right at once, as the two halves of a complex number. What's done to a frequency is done to both.
                for (int k = 0; k < N; k++) { r[k] = l[k * 2] * w[k]; i[k] = l[k * 2 + 1] * w[k]; }
                fft.Run(r, i);
                p[0] = r[0] * r[0] + i[0] * i[0];
                for (int k = 1; k < Bins; k++) { int m = N - k; p[k] = 0.5f * (r[k] * r[k] + i[k] * i[k] + r[m] * r[m] + i[m] * i[m]); }
                Weigh();
                r[0] *= g[0]; i[0] *= g[0]; r[N / 2] *= g[N / 2]; i[N / 2] *= g[N / 2];
                for (int k = 1; k < N / 2; k++) { int m = N - k; r[k] *= g[k]; i[k] *= g[k]; r[m] *= g[k]; i[m] *= g[k]; }
                fft.Run(i, r);   // swapped, that's the way back
                const float scale = 0.5f / N;   // four windows on top of each other add up to two
                for (int k = 0; k < N; k++) { s[k * 2] += r[k] * w[k] * scale; s[k * 2 + 1] += i[k] * w[k] * scale; }
            }
            else { Array.Clear(before); Note(0); }
            Listen(s);

            // This hop is complete now. It waits in line until it's known what comes after it.
            new ReadOnlySpan<float>(s, Hop * 2).CopyTo(ready.AsSpan((int)(hop % (Ahead + 1)) * Hop * 2));
            Buffer.MemoryCopy(s + Hop * 2, s, N * 2 * 4, (N - Hop) * 2 * 4);
            new Span<float>(s + (N - Hop) * 2, Hop * 2).Clear();
            Buffer.MemoryCopy(l + Hop * 2, l, N * 2 * 4, (N - Hop) * 2 * 4);
        }
        fresh = 0;

        long done = hop++ - Ahead, at = (done - 3) * Hop;
        float want = done - voice <= Hold || learned < Learning ? 1 : Shut, was = jumped ? want : gate;
        gate = want > was ? Math.Min(want, was + 0.1f) : Math.Max(want, was * 0.9f);   // open in 50 ms, closed in 160
        int n = (int)Math.Min(Hop, end - at);
        if (at < 0 || n <= 0) return;
        fixed (float* o = &ready[(int)(done % (Ahead + 1)) * Hop * 2])
        {
            if (was != 1 || gate != 1)
                for (int k = 0; k < Hop; k++) { float g = was + (gate - was) * k / Hop; o[k * 2] *= g; o[k * 2 + 1] *= g; }
            output(o, n, TimeOf(at), jumped);
        }
        jumped = false;
        given = at + n;
        while (marks.Count > 1 && marks.ElementAt(1).Sample <= given) marks.Dequeue();
    }

    /// <summary>Finds out how much of each frequency is noise, and with that how far to turn it down.</summary>
    [MethodImpl(Fast)]
    void Weigh()
    {
        // Just switched on, and somebody may be talking already: the quietest moment of the first second is the noise.
        // The first three hops don't count, they aren't full yet.
        if (learned < Learning && ++learned > 3)
            for (int k = 0; k < Room; k++)
            {
                calm[k] += (power[k] + Nothing - calm[k]) * (learned == 4 ? 1 : 0.2f);
                noise[k] = learned == 4 ? calm[k] : Math.Min(noise[k], calm[k]);
            }
        float least = Math.Max(Floor, 1 - learned / (float)Learning);
        var one = V.Create(1f);
        // Whatever goes on for a second is a new, louder noise. Unless it's somebody shouting, who has to breathe at some point.
        var sure = V.Create(hop - spoken < Hold && hop - since < 5 * Rate / Hop ? 1 : 0.99f);
        fixed (float* pw = power, ns = noise, pr = presence, be = before, xi = prior, po = post, ar = around, ne = near, g = gain)
        {
            for (int k = 0; k < Room; k += 8)
            {
                Vector256<float> p = V.Load(pw + k) + V.Create(Nothing), l = V.Load(ns + k), seen = V.Load(pr + k);
                // Gerkmann and Hendriks, 2012: how likely is this more than noise, if what's worth hearing stands out by 15 dB?
                var likely = one / (one + 32.62f * V.Exp(-0.9693f * V.Min(p / l, V.Create(80f))));
                seen += (likely - seen) * 0.035f;
                likely = V.ConditionalSelect(V.GreaterThan(seen, V.Create(0.99f)), V.Min(likely, sure), likely);
                l += (one - likely) * (p - l) * 0.07f;
                // How far it stands out, going by the moment before and by now (Ephraim and Malah, 1984), and once more
                // with what that gives, which gets the beginning of a word right (Plapous, 2006)
                Vector256<float> o = V.Min(p / l, V.Create(1e6f)), x = V.Max(0.9f * V.Load(be + k) / l + 0.1f * V.Max(o - one, Zero), V.Create(0.003f)), part = x / (one + x), a = V.Load(ar + k);
                l.Store(ns + k); seen.Store(pr + k); o.Store(po + k);
                V.Max(part * part * o, V.Create(0.003f)).Store(xi + k);
                (a + (x - a) * 0.25f).Store(ar + k);
            }
            float loud = 0, quiet = 0, most = 0;
            for (int k = 3; k < 170; k++) { loud += pw[k]; quiet += ns[k]; most += ar[k]; }
            Note(loud / quiet);

            // A voice covers many frequencies next to each other for a while. What pops up alone is only noise having a loud moment.
            const int wide = 15;
            float total = 0;
            for (int k = 0; k < wide; k++) total += ar[k];
            for (int k = 0; k < Bins; k++)
            {
                if (k + wide < Bins) total += ar[k + wide];
                if (k - wide - 1 >= 0) total -= ar[k - wide - 1];
                ne[k] = total / (Math.Min(k + wide, Bins - 1) - Math.Max(k - wide, 0) + 1);
                g[k] = (ar[Math.Max(k - 1, 0)] + 2 * ar[k] + ar[Math.Min(k + 1, Bins - 1)]) / 4;
            }
            var frame = Clear(V.Create(most / 167));
            var quietest = V.Create(MathF.Log(Floor));
            for (int k = 0; k < Room; k += 8)
            {
                Vector256<float> x = V.Load(xi + k), part = x / (one + x), v = V.Max(part * V.Load(po + k), V.Create(0.0001f));
                var none = V.Min(one - Clear(V.Load(g + k)) * Clear(V.Load(ne + k)) * frame, V.Create(0.95f));
                var there = one / (one + none / (one - none) * (one + x) * V.Exp(-V.Min(v, V.Create(80f))));
                var turn = V.Min(V.Log(part) + 0.5f * E1(v), Zero);   // as a logarithm
                (V.Exp(2 * turn) * V.Load(pw + k)).Store(be + k);
                V.Exp(there * turn + (one - there) * quietest).Store(pw + k);
            }
            for (int k = 1; k < Bins - 1; k++) g[k] = Math.Max(Math.Max(0.25f * pw[k - 1] + 0.5f * pw[k] + 0.25f * pw[k + 1], pw[k]), least);
            g[0] = g[1] = g[Bins - 1] = least;   // nothing that low is a voice
        }
    }

    static Vector256<float> Zero => Vector256<float>.Zero;

    /// <summary>0 when it doesn't stand out from the noise at all (-10 dB), 1 when it clearly does (-5 dB).</summary>
    static Vector256<float> Clear(Vector256<float> x) => V.Min(V.Max(V.Log(V.Max(x, V.Create(1e-6f)) * 10) * 0.8685890f, Zero), V.Create(1f));

    /// <summary>The exponential integral, for x above 0.</summary>
    static Vector256<float> E1(Vector256<float> x)
    {
        var small = -V.Log(x) - V.Create(0.57721566f) + x * (V.Create(0.99999193f) - x * (V.Create(0.24991055f) - x * (V.Create(0.05519968f) - x * (V.Create(0.00976004f) - x * 0.00107857f))));
        var large = V.Exp(-V.Min(x, V.Create(80f))) / x * ((x + V.Create(2.334733f)) * x + V.Create(0.250621f)) / ((x + V.Create(3.330657f)) * x + V.Create(1.681534f));
        return V.ConditionalSelect(V.LessThanOrEqual(x, V.Create(1f)), small, large);
    }

    /// <summary>Remembers how far this hop stands out from the noise.</summary>
    void Note(float ratio)
    {
        levels[(int)(hop % Breath)] = ratio;
        busy = busy << 1 | (ratio > 3 ? 1ul : 0);
    }

    /// <summary>
    /// Looks for a voice in the cleaned sound: something that repeats 70 to 400 times a second, for at least a syllable.
    /// Or a whisper: anything that stands out from the noise long enough.
    /// </summary>
    [MethodImpl(Fast)]
    void Listen(float* s)
    {
        const int add = Hop / Slower;
        fixed (float* x = low)
        {
            int total = low.Length, at = 0;
            Buffer.MemoryCopy(x + add, x, total * 4, (total - add) * 4);
            float strength = 0, best = 0;
            for (int k = 0; k < Hop; k++)
            {
                // Two gentle low passes at 1 kHz
                float v = (s[k * 2] + s[k * 2 + 1]) * 0.5f;
                f1 += (v - f1) * 0.123f; f2 += (f1 - f2) * 0.123f; f3 += (f2 - f3) * 0.123f; f4 += (f3 - f4) * 0.123f;
                strength += f4 * f4;
                if (k % Slower == Slower - 1) x[total - add + k / Slower] = f4;
            }
            strengths[(int)(hop % Syllable)] = strength + lately;
            lately = strength;
            float* now = x + total - Look;
            float mine;
            if (levels[(int)(hop % Breath)] > 2.5f && (mine = Dot(now, now)) > 1e-7f)
            {
                float other = Dot(now - MinLag, now - MinLag);
                for (int lag = MinLag; lag <= MaxLag; lag++)
                {
                    float c = Dot(now, now - lag);
                    if (c > 0 && c / MathF.Sqrt(mine * other + 1e-12f) is var how && how > best) (best, at) = (how, lag);
                    other += now[-lag - 1] * now[-lag - 1] - now[Look - lag - 1] * now[Look - lag - 1];
                }
            }
            bool some = best > 0.5f, same = some && (pitched & 1) != 0 && Math.Abs(at - pitch) <= Math.Max(at * 0.05f, 1.5f);
            pitched = pitched << 1 | (some ? 1 : 0); steady = steady << 1 | (same ? 1 : 0); pitch = at;
        }
        // A click can have a pitch too, but it dies away in no time, and the next one has another
        bool word = Count((uint)pitched, Syllable) >= 12 && Count((uint)steady, Syllable - 1) >= 10 && Lasting(strengths, 12);
        if (word)
        {
            if (hop - spoken > Hold) since = hop;
            spoken = voice = hop;
        }
        else if (Count(busy, Breath) >= 34 && Lasting(levels, 32)) voice = hop;
    }

    static int Count(ulong bits, int last) => BitOperations.PopCount(bits & (1ul << last) - 1);

    /// <summary>That many of them are within 12 dB of the loudest.</summary>
    static bool Lasting(float[] l, int enough)
    {
        float most = 0; int n = 0;
        foreach (var x in l) most = Math.Max(most, x);
        foreach (var x in l) if (x >= most * 0.063f) n++;
        return n >= enough;
    }

    static float Dot(float* a, float* b)
    {
        Vector256<float> t = Zero, u = Zero, v = Zero;
        for (int i = 0; i < Look; i += 24)
        {
            t += V.Load(a + i) * V.Load(b + i);
            u += V.Load(a + i + 8) * V.Load(b + i + 8);
            v += V.Load(a + i + 16) * V.Load(b + i + 16);
        }
        return V.Sum(t + u + v);
    }
}

/// <summary>Fast Fourier transform for sizes that are a power of two.</summary>
public sealed unsafe class Fft
{
    readonly int size;
    readonly int[] swaps;
    readonly float[] cos, sin;   // for every step the ones it needs, in a row

    public Fft(int size)
    {
        this.size = size;
        int bits = BitOperations.Log2((uint)size);
        var l = new List<int>();
        for (int i = 0; i < size; i++)
        {
            int j = 0;
            for (int b = 0; b < bits; b++) if ((i >> b & 1) != 0) j |= 1 << bits - 1 - b;
            if (j > i) { l.Add(i); l.Add(j); }
        }
        swaps = [.. l];
        cos = new float[size]; sin = new float[size];
        for (int half = 1; half < size; half *= 2)
            for (int k = 0; k < half; k++) { cos[half + k] = (float)Math.Cos(Math.PI * k / half); sin[half + k] = -(float)Math.Sin(Math.PI * k / half); }
    }

    /// <summary>In place. With re and im swapped it goes the other way, size times too big.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Run(float* re, float* im)
    {
        for (int i = 0; i < swaps.Length; i += 2)
        {
            int a = swaps[i], b = swaps[i + 1];
            (re[a], re[b]) = (re[b], re[a]); (im[a], im[b]) = (im[b], im[a]);
        }
        fixed (float* co = cos, si = sin)
            for (int half = 1; half < size; half *= 2)
            {
                float* c = co + half, s = si + half;
                for (int start = 0; start < size; start += half * 2)
                {
                    float* ra = re + start, ia = im + start, rb = ra + half, ib = ia + half;
                    int k = 0;
                    for (; k <= half - 8; k += 8)
                    {
                        Vector256<float> vc = V.Load(c + k), vs = V.Load(s + k), br = V.Load(rb + k), bi = V.Load(ib + k), ar = V.Load(ra + k), ai = V.Load(ia + k);
                        Vector256<float> x = br * vc - bi * vs, y = br * vs + bi * vc;
                        (ar - x).Store(rb + k); (ai - y).Store(ib + k); (ar + x).Store(ra + k); (ai + y).Store(ia + k);
                    }
                    for (; k < half; k++)
                    {
                        float x = rb[k] * c[k] - ib[k] * s[k], y = rb[k] * s[k] + ib[k] * c[k];
                        rb[k] = ra[k] - x; ib[k] = ia[k] - y; ra[k] += x; ia[k] += y;
                    }
                }
            }
    }
}
