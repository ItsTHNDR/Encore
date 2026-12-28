using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Encore.Core;
using Encore.Interop;

namespace Encore.Audio;

public sealed record AudioSettings(bool Discord = true, bool Mic = true, string? MicId = null, float MicGain = 1, float GameGain = 1, float DiscordGain = 1, bool CleanMic = false);

/// <summary>
/// Listens to every program that makes sound, plus the microphone, and turns it into four sound tracks: everything
/// together, the game (and other programs), Discord, and the mic. Each program is listened to on its own: asking Windows
/// for "everything but Discord" drops about 30 ms of sound each time any program starts or stops playing. Voice chat that
/// Windows hides from this is picked out of what the speakers play, see Notice.
/// </summary>
public sealed unsafe class AudioEngine : IDisposable
{
    public const int All = 0, Game = 1, Discord = 2, Mic = 3, Tracks = 4;
    public static readonly string[] Names = ["All", "Game", "Discord", "Mic"];
    /// <summary>track, frame number (1024 samples each since the clock started), encoded data.</summary>
    public delegate void PacketSink(int track, long frame, byte[] data);

    const int Frame = AacEncoder.Frame, Rate = AacEncoder.Rate;
    const int Ring = Frame * 192;              // about 4 s
    const int Latency = Rate * 3 / 10;         // how long to wait for late sound before mixing, at least
    const int MaxPrograms = 24;
    const int Nowhere = 0;                     // the track of programs that aren't recorded, only taken out of something else

    sealed class Source
    {
        public required AudioStream Stream;
        public required int Track;
        public required string Name;
        public uint Pid;
        public string? Speakers;               // listens to everything on these instead of to a program
        public long Pos;
        public double Drift;
        public bool Started;
        public volatile bool Dead;
        public AudioStream.Packet Write = null!, Rest = null!;
        public NoiseCleaner? Cleaner;
        public readonly long Since = Clock.Now;
        public long Sounded;                   // when there was last something to hear, from itself
        public bool Renew, Renewed;            // open it once more

        // When not all of it belongs on its track: what it played lately, and the others that have to be taken out again
        public Past? Past;
        public Remainder? Remainder;
        public Past[] Others = [];
        public volatile Past[] Sure = [];      // these certainly are in there
        public int Depth;                      // 1: others have to be taken out. 2: from one of those as well, and that comes first
        /// <summary>What it plays by itself.</summary>
        public Past Own => Remainder?.Left ?? (Past ??= new());

        // Only for speakers: is there really a voice, or does somebody just listen to them too?
        public volatile bool Trust, Proven;
        public float Proof;
        public int Nothing;
        public long Loud, Strange;
        public bool Told;
    }

    // Programs that take sound from other programs and play it again. Recording them too would double everything.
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
    readonly float[] limiters = [1, 1, 1, 1];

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
    public string[] Listening => [.. sources.Where(s => s.Track != Nowhere).Select(s => $"{Names[s.Track]}: {s.Name}").Distinct()];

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
        HashSet<uint> known = [], heardOf = [];
        AudioSettings? last = null;
        long scanned = 0, updated = 0;
        bool woken = true;
        while (!stopping)
        {
            bool all = woken || Clock.Now - scanned > Clock.Second * 9 / 10;
            if (all) scanned = Clock.Now;
            Try("Programs with sound", () =>
            {
                if (all) sessions.Scan(); else sessions.Poll();
                var who = sessions.All;
#if SELFTEST
                if (Only != null) who = [.. who.Where(x => Only(x.Pid))];
#endif
                Notice(who);
                HashSet<uint> pids = [.. who.Select(x => x.Pid)], loud = [.. who.Where(x => x.Loud > 0).Select(x => x.Pid)];
                var now = settings;
                bool changed = now != last || !pids.SetEquals(known) || !loud.SetEquals(heardOf) || sources.Any(s => (s.Dead || s.Renew) && s.Track != Mic) || !ears.Keys.ToHashSet().SetEquals(sources.Where(s => s.Speakers != null).Select(s => s.Speakers!));
                if (!changed && Clock.Now - updated < 5 * Clock.Second) return;
                known = pids; heardOf = loud; last = now; updated = Clock.Now;
                UpdatePrograms(who);
            });
            if (all || resting) Try("Microphone", UpdateMic);
            woken = wake.WaitOne(ears.Count > 0 ? 100 : sessions.All.Any(x => x.Playing) || resting ? 200 : 1000);
            if (woken && !stopping) Thread.Sleep(5);   // several notifications at once: handle them together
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

    // Who is heard through which process, who is in another one's sound as well (or may be), and which processes are Discord
    Dictionary<uint, uint> home = [];
    List<(uint Who, uint In, bool Sure)> also = [];
    HashSet<uint> friends = [];
    /// <summary>The speakers that have to be listened to, with the track for what's found there.</summary>
    Dictionary<string, (int Track, string Name)> ears = [];
    /// <summary>Programs Windows was seen hiding. They'll do it again.</summary>
    readonly HashSet<string> hidden = [];
    /// <summary>Speakers that couldn't be opened, and when to try again.</summary>
    readonly Dictionary<string, long> later = [];
    const int Enough = 3;
    long calm;

    Source? SourceOf(SoundSession x) => home.TryGetValue(x.Pid, out var pid) ? sources.FirstOrDefault(s => s.Pid == pid && s.Speakers == null && s.Track != Mic && !s.Dead) : null;

    /// <summary>
    /// Windows keeps voice chat from everyone who listens to a program, all they get is silence. Discord often asks for
    /// that. Its own meter does show it, though, so when that moves and nothing arrives, the speakers are listened to as
    /// well, and everyone else on them is taken out again.
    /// </summary>
    void Notice(IReadOnlyCollection<SoundSession> sessions)
    {
        long now = Clock.Now;
        foreach (var x in sessions)
        {
            if (!x.Playing) continue;
            x.Last = now;
            if (x.Peak > 0.001f) x.Loud = now;
            if (x.Odd is < 0 or >= Enough || SourceOf(x) is not { Track: Game or Discord } s) continue;
            if (hidden.Contains(s.Name)) x.Odd = Enough;
            else if (now - s.Sounded < Clock.Second / 2) x.Odd = 0;
            else if (x.Peak > 0.001f && now - s.Since > Clock.Second / 2 && ++x.Odd == Enough)
            {
                // Once in a while a stream that was opened just when the program started stays silent, and a new one works
                Log.Write($"{s.Name} plays something on {x.DeviceName}, but all Windows hands over is silence");
                s.Renew = !s.Renewed;
            }
        }

        foreach (var s in sources)
        {
            var there = sessions.Where(x => s.Speakers == null ? also.Contains((x.Pid, s.Pid, true)) : x.Device == s.Speakers);
            if (s.Remainder != null) s.Sure = [.. there.Where(x => now - x.Loud < 2 * Clock.Second).Select(x => SourceOf(x)?.Past).OfType<Past>().Distinct()];
            if (s.Speakers == null) continue;
            bool loud = false;
            foreach (var x in sessions)
            {
                if (x.Device != s.Speakers || !x.Playing) continue;
                if (x.Peak > 0.0003f && x.Odd >= Enough) loud = true;
                if (x.Peak > 0.0003f && SourceOf(x) == null) s.Strange = now;     // Windows' own beeps, or a program nobody can listen to
            }
            if (loud) s.Loud = now;
            s.Trust = loud && now - s.Strange > Clock.Second / 2 && now - Math.Max(calm, s.Since) > Clock.Second;
            if (s.Proven && !s.Told)
            {
                s.Told = true;
                var names = sessions.Where(x => x.Device == s.Speakers && x.Odd >= Enough).Select(SourceOf).OfType<Source>().ToArray();
                var name = (names.FirstOrDefault(n => n.Track == Discord) ?? names.FirstOrDefault())?.Name;
                if (name != null && hidden.Add(name)) Log.Write($"Windows hides what {name} plays, taking it from the speakers");
            }
            // Some programs only listen to the speakers themselves, and that moves their meter too. Discord does both
            if (!s.Proven && s.Nothing > 1000)
                foreach (var x in sessions) if (x.Device == s.Speakers && x.Odd >= Enough && SourceOf(x)?.Track != Discord) x.Odd = -1;
        }

        ears = [];
        foreach (var x in sessions)
            if (x.Odd >= Enough && now - x.Last < 5 * Clock.Second && SourceOf(x) is { } s && (s.Track == Discord || !ears.ContainsKey(x.Device)))
                ears[x.Device] = (s.Track, x.DeviceName);
        if (!settings.Discord) foreach (var x in sessions) if (x.Playing && friends.Contains(x.Pid)) ears.Remove(x.Device);   // they'd be in there
        foreach (var (id, until) in later) if (now < until) ears.Remove(id); else later.Remove(id);
    }

    void UpdatePrograms(IReadOnlyCollection<SoundSession> sessions)
    {
        var all = Processes.Snapshot();
        uint me = (uint)Environment.ProcessId;
        int TrackOf(ProcessInfo p) => p.Pid == me || Is(p.Name, Mixers) ? Nowhere : !Is(p.Name, DiscordNames) ? Game : settings.Discord ? Discord : Nowhere;

        var who = sessions.Select(x => x.Pid).Where(x => x != 0 && all.TryGetValue(x, out var p) && !p.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)).ToHashSet();
        var mute = who.Where(x => !sessions.Any(y => y.Pid == x && y.Loud > 0)).ToHashSet();
        var open = sources.Where(s => s.Pid != 0 && !s.Dead && all.TryGetValue(s.Pid, out var p) && p.Name == s.Name).Select(s => s.Pid).ToHashSet();
        var plan = Family.Listen(all, who, mute, open, TrackOf, ears.Count > 0);
        friends = [.. who.Where(x => Is(all[x].Name, DiscordNames))];
        home = plan.Home; also = plan.Also;

        // Those that aren't recorded only matter where they're in the way
        var want = plan.Open;
        foreach (var (pid, track) in want.ToArray())
            if (track == Nowhere && !also.Any(x => x.Who == pid && want.ContainsKey(x.In)) && !sessions.Any(x => ears.ContainsKey(x.Device) && home.TryGetValue(x.Pid, out var h) && h == pid)) want.Remove(pid);

        // If there are too many, whoever never played anything has to wait
        foreach (var pid in want.Keys.OrderBy(x => mute.Contains(x)).Skip(MaxPrograms).ToArray()) want.Remove(pid);

        var keep = new List<Source>();
        var drop = new List<Source>();
        foreach (var s in sources)
            if (s.Track == Mic) keep.Add(s);
            else if (s.Speakers != null) { if (!s.Dead && ears.TryGetValue(s.Speakers, out var e)) { s.Track = e.Track; keep.Add(s); } else drop.Add(s); }
            else if (!s.Dead && !s.Renew && want.Remove(s.Pid, out int track)) { s.Track = track; keep.Add(s); }
            else drop.Add(s);
        foreach (var (pid, track) in want)
        {
            var name = all[pid].Name;
            try
            {
                var s = Make(Wasapi.OpenProgram(pid, true), track, name, pid);
                s.Renewed = drop.Any(x => x.Pid == pid && x.Renew);
                keep.Add(s);
                calm = Clock.Now;
                complained.Remove(name);
            }
            catch (Exception e) { if (complained.Add(name)) Log.Error($"Can't listen to {name}", e); }
        }
        foreach (var (id, e) in ears)
        {
            if (keep.Any(s => s.Speakers == id)) continue;
            try
            {
                var s = Make(Wasapi.OpenOutput(id), e.Track, $"what else is on {e.Name}", 0);
                s.Speakers = id;
                s.Proven = s.Told = sessions.Any(x => x.Device == id && SourceOf(x) is { } o && hidden.Contains(o.Name));
                keep.Add(s);
                complained.Remove(id);
            }
            catch (Exception x) { later[id] = Clock.Now + 5 * Clock.Second; if (complained.Add(id)) Log.Error($"Can't listen to {e.Name}", x); }
        }

        // Who is in whose sound? What the children of a program play isn't in the same place there as it is on the speakers. So what
        // is taken out of anything is always what someone plays by themselves, and those who have nobody else in them come first.
        var inside = keep.Where(s => s.Track != Mic).ToDictionary(s => s, s =>
            (s.Speakers == null ? also.Where(x => x.In == s.Pid).Select(x => x.Who) : sessions.Where(x => x.Device == s.Speakers).Select(x => x.Pid))
            .Select(x => home.TryGetValue(x, out var h) ? keep.Find(o => o.Pid == h) : null).OfType<Source>().Distinct().ToArray());
        var depths = new Dictionary<Source, int>();
        int Depth(Source s) => depths.TryGetValue(s, out int d) ? d : depths[s] = !inside.TryGetValue(s, out var o) || o.Length == 0 ? 0 : 1 + o.Max(Depth);
        keep = [.. keep.OrderBy(Depth)];

        Swap(keep, drop, () =>
        {
            foreach (var s in keep)
            {
                if (!inside.TryGetValue(s, out var others)) continue;
                s.Depth = Depth(s);
                if (others.Length > 0 || s.Speakers != null) s.Remainder ??= new(s.Past ??= new() { Wobbles = s.Speakers != null });
                else if (s.Remainder == null && !inside.Values.Any(o => o.Contains(s))) s.Past = null;
                // Someone who just left is still in what hasn't been worked through yet
                var gone = s.Others.Where(o => !keep.Any(k => k.Past == o.Root) && o.TimeOf(o.End) > Win32.Now - Clock.Second);
                s.Others = [.. others.Select(o => o.Own), .. gone];
            }
        });
    }

    string? micId;
#if SELFTEST
    /// <summary>Tests can act as if everyone has been gone for a while.</summary>
    public static volatile bool Away;
    /// <summary>And they only listen to programs of their own.</summary>
    public static Func<uint, bool>? Only;
    /// <summary>The first stream of this program stays silent.</summary>
    public static volatile string? Deaf;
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
        s.Write = track == Mic ? (d, n, time, gap) => Voice(s, d, n, time, gap) : (d, n, time, gap) => Program(s, d, n, time, gap);
        s.Rest = (d, n, time, gap) => Left(s, d, n, time);
        return s;
    }

    /// <summary>Straight onto its track, unless something has to be taken out of it first.</summary>
    void Program(Source s, float* data, int n, long time, bool gap)
    {
#if SELFTEST
        if (s.Name == Deaf && !s.Renewed) data = null;
#endif
        if (data != null && !new ReadOnlySpan<float>(data, n * 2).ContainsAnyExcept(0f)) data = null;
        if (s.Remainder == null && data != null) s.Sounded = Clock.Now;
        s.Past?.Add(data, n, time);
        if (s.Remainder == null && s.Track != Nowhere) Place(s, data, n, time, gap);
    }

    /// <summary>What's left after everyone who doesn't belong there was taken out.</summary>
    void Left(Source s, float* data, int n, long time)
    {
        bool some = Sound.Peak(data, n * 2) > 0.0005f;
        if (s.Speakers != null)
        {
            // Until it's certain that there's a voice, nothing of it is used. For someone who only listens there's never anything left
            if (s.Trust)
            {
                if (!some) { s.Nothing++; s.Proof = Math.Max(0, s.Proof - 0.02f); }
                else if (!s.Remainder!.Touched || s.Remainder.Exact) { if (++s.Proof > 30) s.Proven = true; }
            }
            if (!some || !s.Proven || time - Clock.Epoch > s.Loud + Clock.Second * 3 / 10) data = null;
        }
        else if (some) s.Sounded = Clock.Now;
        if (s.Track != Nowhere) Place(s, data, n, time, false);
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

    void Swap(List<Source> keep, List<Source> drop, Action? with = null)
    {
        var before = Listening;
        lock (gate) { sources = [.. keep]; with?.Invoke(); }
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
                long behind = Latency;
                lock (gate)
                {
                    foreach (var s in sources)
                    {
                        if (s.Dead) continue;
                        try { s.Stream.Read(s.Write); }
                        catch (NativeError e) { s.Dead = true; s.Cleaner?.Flush(); s.Cleaner = null; Log.Write($"Lost {s.Name} ({e.Code:X8}), reconnecting"); wake.Set(); }
                    }
                    foreach (var s in sources)
                    {
                        s.Remainder?.Work(Win32.Now - Remainder.Hold * s.Depth, s.Others, s.Sure, s.Rest);
                        behind = Math.Max(behind, Latency + Clock.ToSamples(Remainder.Hold) * (s.Depth - 1));
                    }
                }
                long ready = Clock.ToSamples(Clock.Now) - behind - (sources.Any(s => s.Cleaner != null) ? NoiseCleaner.Delay : 0);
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
        bool silent = data == null || !new ReadOnlySpan<float>(data, n * 2).ContainsAnyExcept(0f);   // like most programs most of the time
        // The clock of a microphone is its own, so it's followed gently. Programs only ever are off when Windows dropped some
        // of their sound, now and then it does so without a word. That's a hole then, and what comes after it is right where it is.
        if (!s.Started || silent || Math.Abs(off) > (s.Track == Mic ? Rate / 20 : Rate / 200) || (gap && Math.Abs(off) > Rate / 100)) { s.Pos = at; s.Drift = 0; s.Started = true; }
        else s.Drift += (off - s.Drift) * 0.02;

        int count = n;
        if (n >= 64)
        {
            if (s.Drift > 1.5) { count = n + 1; s.Drift -= 1; }
            else if (s.Drift < -1.5) { count = n - 1; s.Drift += 1; }
        }
        long pos = s.Pos;
        s.Pos += count;
        if (silent) return;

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
            float peak = Max(loud);
            Sound.Limit(d2, Frame, peak, ref limiters[t]);
            Sound.Pcm(d2, pcm, Frame * 2);
            Levels[t] = Math.Max(peak, Levels[t] * 0.85f);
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
