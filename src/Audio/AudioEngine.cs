using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Encore.Core;
using Encore.Interop;

namespace Encore.Audio;

public sealed record AudioSettings(bool Discord = true, bool Mic = true, string? MicId = null, float MicGain = 1, float GameGain = 1, float DiscordGain = 1, bool CleanMic = false);

/// <summary>
/// Listens to every program that makes sound, plus the microphone, and turns it into four sound tracks: everything
/// together, the game (and other programs), Discord, and the mic. Each program is listened to on its own: asking Windows
/// for "everything but Discord" drops about 30 ms of sound each time any program starts or stops playing.
/// </summary>
public sealed unsafe class AudioEngine : IDisposable
{
    public const int All = 0, Game = 1, Discord = 2, Mic = 3, Tracks = 4;
    public static readonly string[] Names = ["All", "Game", "Discord", "Mic"];
    /// <summary>track, frame number (1024 samples each since the clock started), encoded data.</summary>
    public delegate void PacketSink(int track, long frame, byte[] data);

    const int Frame = AacEncoder.Frame, Rate = AacEncoder.Rate;
    const int Ring = Frame * 192;              // about 4 s
    const int Latency = Rate * 3 / 10;         // how long to wait for late sound before mixing
    const int MaxPrograms = 24;

    sealed class Source
    {
        public required AudioStream Stream;
        public required int Track;
        public required string Name;
        public uint Pid;
        public long Pos;
        public double Drift;
        public bool Started;
        public volatile bool Dead;
        public AudioStream.Packet Write = null!;
        public NoiseCleaner? Cleaner;
    }

    // Programs that take sound from other programs and play it again. Listening to them too would double everything.
    static readonly string[] Mixers = ["voicemeeter", "steelseriessonar", "steelseriesgg", "wavelink", "elgato.wavelink", "beacn", "nvidia broadcast", "audiorelay"];
    static readonly string[] DiscordNames = ["discord", "vesktop", "legcord", "armcord", "webcord"];

    readonly PacketSink sink;
    readonly float*[] rings = new float*[Tracks];
    readonly AacEncoder?[] encoders = new AacEncoder?[Tracks];
    readonly Queue<long>[] waiting = [new(), new(), new(), new()];
    readonly int[] quiet = new int[Tracks];
    const int SettleFrames = 6;
    readonly Thread mixer, watcher;
    readonly AutoResetEvent wake = new(false);
    readonly object gate = new();
    readonly HashSet<string> complained = [];
    volatile Source[] sources = [];
    volatile AudioSettings settings;
    volatile bool stopping;
    long next;
    float limiter = 1;

    public volatile bool MicMuted;
    /// <summary>A recording is running, so the mic must stay on no matter how quiet it is.</summary>
    public volatile bool Busy;
    long heard = Clock.Now;
    bool resting;
    /// <summary>Loudest moment of the last bit of sound on each track, 0 to 1.</summary>
    public readonly float[] Levels = new float[Tracks];
    /// <summary>Why there's no mic, in words for the user. Null when it works or is off.</summary>
    public string? MicProblem { get; private set; }
    public string? MicName { get; private set; }
    /// <summary>When the mixer last did its rounds. If this gets old, sound is stuck.</summary>
    public long LastTick { get; private set; } = Clock.Now;
    public string[] Listening => [.. sources.Select(s => $"{Names[s.Track]}: {s.Name}")];

    public AudioEngine(AudioSettings s, PacketSink onPacket)
    {
        settings = s; sink = onPacket;
        for (int i = 1; i < Tracks; i++) rings[i] = (float*)NativeMemory.AllocZeroed(Ring * 2, sizeof(float));
        next = Clock.ToSamples(Clock.Now) / Frame;
        mixer = new Thread(Mix) { IsBackground = true, Name = "Sound", Priority = ThreadPriority.Highest };
        watcher = new Thread(Watch) { IsBackground = true, Name = "Sound devices" };
        mixer.Start();
        watcher.Start();
    }

    public void Apply(AudioSettings s) { settings = s; wake.Set(); }

    // ---- finding things to listen to ----

    void Watch()
    {
        Com.RoInitialize(1);
        using var sessions = new SoundSessions(() => wake.Set());
        var known = new HashSet<uint>();
        long lastFull = 0;
        while (!stopping)
        {
            Try("Programs with sound", () =>
            {
                var pids = sessions.Scan();
                bool changed = !pids.SetEquals(known) || sources.Any(s => s.Dead && s.Track != Mic);
                if (!changed && Clock.Now - lastFull < 5 * Clock.Second) return;
                known = pids; lastFull = Clock.Now;
                UpdatePrograms(pids);
            });
            Try("Microphone", UpdateMic);
            wake.WaitOne(resting ? 200 : 1000);
            if (!stopping) Thread.Sleep(5);   // several notifications at once: handle them together
        }
        mixer.Join();   // it may still be reading from them
        foreach (var s in sources) s.Stream.Dispose();
    }

    void Try(string what, Action a)
    {
        try { a(); complained.Remove(what); }
        catch (Exception e) { if (complained.Add(what)) Log.Error(what, e); }
    }

    static bool Is(string exe, string[] names)
    {
        var n = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        return names.Any(x => n.StartsWith(x, StringComparison.OrdinalIgnoreCase));
    }

    void UpdatePrograms(HashSet<uint> pids)
    {
        var all = Processes.Snapshot();
        var want = new Dictionary<uint, (int Track, string Name)>();
        foreach (var pid in pids)
        {
            if (pid == (uint)Environment.ProcessId || !all.TryGetValue(pid, out var p)) continue;
            var root = all.RootOf(p);
            if (root.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) || Is(root.Name, Mixers)) continue;
            want[root.Pid] = (Is(root.Name, DiscordNames) ? Discord : Game, root.Name);
        }
        // Keep listening to a program that went quiet: opening it again would cost the start of its next sound
        foreach (var s in sources)
            if (s.Track != Mic && !s.Dead && !want.ContainsKey(s.Pid) && all.TryGetValue(s.Pid, out var p) && p.Name == s.Name) want[s.Pid] = (s.Track, s.Name);

        // A program inside another one's family is already covered by it, unless they belong on different tracks
        foreach (var (pid, w) in want.ToArray())
        {
            if (!all.TryGetValue(pid, out var me)) continue;
            foreach (var (other, o) in want.ToArray())
            {
                if (other == pid || !all.IsInside(me, other)) continue;
                want.Remove(w.Track == o.Track ? pid : other);
            }
        }
        if (!settings.Discord) foreach (var (pid, w) in want.ToArray()) if (w.Track == Discord) want.Remove(pid);

        var keep = new List<Source>();
        var drop = new List<Source>();
        foreach (var s in sources)
            if (s.Track == Mic) keep.Add(s);
            else if (!s.Dead && want.Remove(s.Pid, out _)) keep.Add(s);
            else drop.Add(s);
        foreach (var (pid, w) in want)
        {
            if (keep.Count >= MaxPrograms) break;
            try
            {
                keep.Add(Make(Wasapi.OpenProgram(pid, true), w.Track, w.Name, pid));
                complained.Remove(w.Name);
            }
            catch (Exception e) { if (complained.Add(w.Name)) Log.Error($"Can't listen to {w.Name}", e); }
        }
        Swap(keep, drop);
    }

    string? micId;
#if SELFTEST
    /// <summary>Tests can act as if everyone has been gone for a while.</summary>
    public static volatile bool Away;
#endif

    void UpdateMic()
    {
        var s = settings;
        var current = sources.FirstOrDefault(x => x.Track == Mic);
        string? want = null;
        // An open mic keeps the PC from ever going to sleep by itself. So when nobody has touched it and nothing made a
        // sound for a good while, let go of the mic until somebody is back. Everything else keeps running.
        const long enough = 15 * 60 * Clock.Second;
        bool rest = s.Mic && !Busy && Win32.IdleTime > enough && Clock.Now - Interlocked.Read(ref heard) > enough;
#if SELFTEST
        if (Away) rest = true;
#endif
        if (rest != resting) { resting = rest; Log.Write(rest ? "Nobody's here, resting the mic" : "Mic back on"); }
        if (rest) MicProblem = null;
        else if (s.Mic)
        {
            // The chosen mic, or the Windows default while it's unplugged
            want = Wasapi.Pick(s.MicId);
            if (want == null) MicProblem = "No microphone found";
        }
        else { MicProblem = null; MicName = null; }
        if (current != null && !current.Dead && want == micId) return;

        var keep = sources.Where(x => x.Track != Mic).ToList();
        var drop = current == null ? new List<Source>() : [current];
        micId = null;
        if (want != null)
            try
            {
                var name = Wasapi.Microphones().FirstOrDefault(m => m.Id == want)?.Name ?? "Microphone";
                keep.Add(Make(Wasapi.OpenMicrophone(want), Mic, name, 0));
                micId = want; MicName = name; MicProblem = null;
                complained.Remove("mic");
            }
            catch (Exception e)
            {
                MicProblem = e is NativeError { Code: unchecked((int)0x80070005) } ? "Windows is blocking the mic for desktop apps" : "The microphone didn't open";
                if (complained.Add("mic")) Log.Error("Microphone", e);
            }
        if (drop.Count > 0 || keep.Count != sources.Length) Swap(keep, drop);
    }

    Source Make(AudioStream stream, int track, string name, uint pid)
    {
        var s = new Source { Stream = stream, Track = track, Name = name, Pid = pid };
        s.Write = track == Mic ? (d, n, time, gap) => Voice(s, d, n, time, gap) : (d, n, time, gap) => Place(s, d, n, time, gap);
        return s;
    }

    /// <summary>The mic can have the noise taken out before it goes anywhere.</summary>
    void Voice(Source s, float* data, int n, long time, bool gap)
    {
        if (settings.CleanMic) (s.Cleaner ??= new((d, k, t, g) => Place(s, d, k, t, g))).Push(data, n, time, gap);
        else
        {
            s.Cleaner?.Flush();   // just switched off, and it still has a bit
            s.Cleaner = null;
            Place(s, data, n, time, gap);
        }
    }

    void Swap(List<Source> keep, List<Source> drop)
    {
        var before = Listening;
        lock (gate) sources = [.. keep];
        foreach (var s in drop) s.Stream.Dispose();
        var after = Listening;
        if (!before.SequenceEqual(after)) Log.Write("Sound from " + (after.Length == 0 ? "nothing" : string.Join(", ", after)));
    }

    // ---- putting it together ----

    void Mix()
    {
        Com.RoInitialize(1);
        using var _ = new OnTime("Audio");
        using var timer = new Timer100ns();
        while (!stopping)
        {
            timer.Wait(20 * 10_000);
            try
            {
                lock (gate)
                    foreach (var s in sources)
                    {
                        if (s.Dead) continue;
                        try { s.Stream.Read(s.Write); }
                        catch (NativeError e) { s.Dead = true; s.Cleaner?.Flush(); s.Cleaner = null; Log.Write($"Lost {s.Name} ({e.Code:X8}), reconnecting"); wake.Set(); }
                    }
                long ready = Clock.ToSamples(Clock.Now) - Latency - (sources.Any(s => s.Cleaner != null) ? NoiseCleaner.Delay : 0);
                if (ready - next * Frame > Rate * 3)   // the PC slept, or froze: don't try to catch up
                {
                    for (int i = 1; i < Tracks; i++) new Span<float>(rings[i], Ring * 2).Clear();
                    next = ready / Frame;
                }
                for (; (next + 1) * Frame <= ready; next++) Encode(next);
                LastTick = Clock.Now;
            }
            catch (Exception e)
            {
                Log.Error("Sound", e);
                for (int i = 0; i < Tracks; i++) { encoders[i]?.Dispose(); encoders[i] = null; waiting[i].Clear(); }
                Thread.Sleep(200);
            }
        }
        for (int i = 0; i < Tracks; i++) encoders[i]?.Dispose();
    }

    /// <summary>Puts a piece of sound where its timestamp says it belongs, following slow clock drift one sample at a time.</summary>
    void Place(Source s, float* data, int n, long time, bool gap)
    {
        long at = time == 0 ? s.Pos : Clock.ToSamples(time - Clock.Epoch);
        double off = at - s.Pos;
        if (!s.Started || Math.Abs(off) > Rate / 20 || (gap && Math.Abs(off) > Rate / 100)) { s.Pos = at; s.Drift = 0; s.Started = true; }
        else s.Drift += (off - s.Drift) * 0.02;

        int count = n;
        if (n >= 64)
        {
            if (s.Drift > 1.5) { count = n + 1; s.Drift -= 1; }
            else if (s.Drift < -1.5) { count = n - 1; s.Drift += 1; }
        }
        long pos = s.Pos;
        s.Pos += count;
        if (data == null) return;

        if (!new ReadOnlySpan<float>(data, n * 2).ContainsAnyExcept(0f)) return;   // silent, like most programs most of the time

        var stretched = stackalloc float[count == n ? 0 : count * 2];
        if (count != n)
        {
            double step = (double)(n - 1) / (count - 1);
            for (int i = 0; i < count; i++)
            {
                double x = i * step;
                int k = Math.Min((int)x, n - 2);
                float f = (float)(x - k);
                stretched[i * 2] = Cubic(data, n, k, f, 0); stretched[i * 2 + 1] = Cubic(data, n, k, f, 1);
            }
            data = stretched;
        }
        var ring = rings[s.Track];
        long from = next * Frame, to = from + Ring;
        if (pos < from) { long cut = from - pos; if (cut >= count) return; data += cut * 2; count -= (int)cut; pos = from; }   // too late, already mixed
        if (pos + count > to) { long left = to - pos; if (left <= 0) return; count = (int)left; }
        while (count > 0)
        {
            int slot = (int)(pos % Ring), run = Math.Min(count, Ring - slot);
            Add(ring + slot * 2, data, run * 2);
            pos += run; data += run * 2; count -= run;
        }
    }

    static void Add(float* d, float* s, int n)
    {
        int i = 0;
        for (; i <= n - Vector256<float>.Count; i += Vector256<float>.Count) (Vector256.Load(d + i) + Vector256.Load(s + i)).Store(d + i);
        for (; i < n; i++) d[i] += s[i];
    }

    static float Cubic(float* d, int n, int k, float f, int ch)
    {
        float a = d[Math.Max(k - 1, 0) * 2 + ch], b = d[k * 2 + ch], c = d[(k + 1) * 2 + ch], e = d[Math.Min(k + 2, n - 1) * 2 + ch];
        return b + 0.5f * f * (c - a + f * (2 * a - 5 * b + 4 * c - e + f * (3 * (b - c) + e - a)));
    }

    void Encode(long frame)
    {
        var s = settings;
        int at = (int)(frame % (Ring / Frame)) * Frame * 2;
        var mix = stackalloc float[Frame * 2];
        var d2 = stackalloc float[Frame * 2];
        var pcm = stackalloc short[Frame * 2];
        for (int t = 1; t < Tracks; t++)
        {
            var d = rings[t] + at;
            float gain = t == Game ? s.GameGain : t == Discord ? s.DiscordGain : MicMuted ? 0 : s.MicGain;
            var g = Vector256.Create(gain);
            var loud = Vector256<float>.Zero;
            for (int i = 0; i < Frame * 2; i += 8)
            {
                var v = Vector256.Load(d + i) * g;
                Vector256<float>.Zero.Store(d + i);
                (Vector256.Load(mix + i) + v).Store(mix + i);
                loud = Vector256.Max(loud, Vector256.Abs(v));
                v.Store(d2 + i);
            }
            Sound.Pcm(d2, pcm, Frame * 2);
            Levels[t] = Math.Max(Max(loud), Levels[t] * 0.85f);
            Push(t, frame, pcm);
        }
        if (Levels[Game] > 0.001f || Levels[Discord] > 0.001f || Levels[Mic] > 0.03f) Interlocked.Exchange(ref heard, Clock.Now);

        var most = Vector256<float>.Zero;
        for (int i = 0; i < Frame * 2; i += 8) most = Vector256.Max(most, Vector256.Abs(Vector256.Load(mix + i)));
        float top = Max(most);
        Levels[All] = Math.Max(top, Levels[All] * 0.85f);
        Sound.Limit(mix, Frame, top, ref limiter);
        Sound.Pcm(mix, pcm, Frame * 2);
        Push(All, frame, pcm);
    }

    static float Max(Vector256<float> v) { float m = 0; for (int i = 0; i < 8; i++) m = Math.Max(m, v[i]); return m; }

    void Push(int track, long frame, short* pcm)
    {
        var q = waiting[track];
        // Discord with nobody talking, the game track on the desktop: every packet of silence is the same, so once the
        // encoder has nothing but silence left inside it, skip it. That's most of the work saved most of the time.
        if (new ReadOnlySpan<short>(pcm, Frame * 2).ContainsAnyExcept((short)0)) quiet[track] = 0;
        else if (++quiet[track] > SettleFrames)
        {
            for (int i = q.Count; i > 0; i--)
            {
                long f = q.Dequeue();
                if (f >= 0) sink(track, f, AacEncoder.Silence);
                q.Enqueue(-1);   // still comes out of the encoder later, but it's already been handed over
            }
            sink(track, frame, AacEncoder.Silence);
            return;
        }
        var e = encoders[track] ??= new AacEncoder();
        q.Enqueue(frame);
        e.Encode(pcm, b => { long f = q.Dequeue(); if (f >= 0) sink(track, f, b); });
    }

    int gone;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref gone, 1) != 0) return;
        stopping = true;
        wake.Set();
        bool a = mixer.Join(2000), b = watcher.Join(6000);
        if (a && b) for (int i = 1; i < Tracks; i++) NativeMemory.Free(rings[i]);
    }
}
