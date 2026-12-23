using Encore.Audio;
using Encore.Capture;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Engine;

public enum NoticeKind { Saving, ReplaySaved, RecordingStarted, RecordingPaused, RecordingResumed, RecordingSaved, Screenshot, MicMuted, MicOn, ReplayOn, ReplayOff, Tray, Updating, Updated, Problem }

/// <summary>Something the user should see for a moment.</summary>
public sealed record Notice(NoticeKind Kind, string Title, string Detail = "", string? Path = null);

/// <summary>What the window shows. Sent as JSON to the window's own process.</summary>
public sealed class EngineStatus
{
    public bool ReplayOn { get; set; }
    public double ReplaySeconds { get; set; }
    public double ReplayLimit { get; set; }
    public long MemoryBytes { get; set; }
    public long DiskBytes { get; set; }
    /// <summary>What doesn't fit in this much memory goes to disk.</summary>
    public long MemoryLimit { get; set; }
    public bool Recording { get; set; }
    public bool Paused { get; set; }
    public double RecordedSeconds { get; set; }
    public long RecordedBytes { get; set; }
    public bool MicOn { get; set; }
    public bool MicMuted { get; set; }
    public float MicLevel { get; set; }
    public string? MicName { get; set; }
    public string? MicProblem { get; set; }
    public string? Problem { get; set; }
    public string App { get; set; } = "";
    public string[] Monitors { get; set; } = [];
    public int Saving { get; set; }
    /// <summary>Goes up with every file that's saved, so the window knows there's something new.</summary>
    public int Saved { get; set; }
    public App.UpdateStatus? Update { get; set; }
}

/// <summary>
/// The part that must never stop: films the monitors, listens to the sound, keeps the last minutes ready and writes
/// recordings. Looks after itself once a second and restarts whatever got stuck.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    /// <summary>One monitor being filmed.</summary>
    sealed class Channel(RecordingEngine engine, string device, bool main, ReplayMemory memory) : IVideoSink
    {
        public readonly string Device = device;
        public readonly bool Main = main;
        public readonly PacketBuffer Buffer = new(memory);
        public VideoPipeline? Pipeline;
        public volatile RecordingFile? File;
        public volatile bool WantFile;
        public readonly List<RecordingFile> Older = [];
        public int StartedPipelines;
        public long Missing;   // since when its monitor is gone, 0 while it's there

        readonly object writing = new();

        public unsafe void Video(byte* data, int size, long time, bool key, VideoFormat format)
        {
            lock (writing) Store(data, size, time, key, format);   // a video thread that was given up on may still be finishing
        }

        unsafe void Store(byte* data, int size, long time, bool key, VideoFormat format)
        {
            if (time <= Buffer.NewestTime) return;   // two threads for a moment: only ever go forward
            int n = Nal.ToLengths(data, size, Buffer.Reserve(size + Nal.Slack));
            var p = Buffer.Commit(n, time, 0, key, format);
            if (WantFile && key && (File == null || !File.Format.Same(format)))
            {
                // First frame, or the picture's size changed: a file can't change size, so carry on in a new one
                if (File is { } old) { old.EndAt(time); lock (Older) Older.Add(old); }
                File = engine.NewRecording(this, format);
            }
            File?.Video(p);
            if (key) Buffer.TrimBefore(time - engine.keep);
            if (engine.memory.Overflowing) Buffer.DropOldest();
        }
    }

    sealed class Session
    {
        public DateTime StartedAt = DateTime.Now;
        public long Start = Clock.Now, PausedAt = long.MinValue, PausedTotal;
        public string App = Library.DesktopFolder;
        public bool Stopping;
        public readonly List<string> Done = [];   // files that had to end earlier
        public bool Paused => PausedAt != long.MinValue;
        public long Length => (Paused ? PausedAt : Clock.Now) - Start - PausedTotal;
    }

    readonly ReplayMemory memory;
    readonly PacketBuffer sound;
    readonly object gate = new();
    readonly Thread keeper;
    readonly ManualResetEvent stop = new(false);
    readonly AutoResetEvent nudge = new(false);
    readonly AppTracker tracker = new();
    volatile Channel[] channels = [];
    volatile AudioEngine? audio;
    volatile AppSettings settings;
    volatile Session? session;
    long keep;
    int saving;
    long lastSave = long.MinValue / 2, lastRound = Clock.Now;
    string? shownProblem;

    /// <summary>Raised on a background thread.</summary>
    public event Action<Notice>? Notify;

    public RecordingEngine(AppSettings s, long memoryLimit = 0)
    {
        settings = s;
        memory = new ReplayMemory(memoryLimit > 0 ? memoryLimit : ReplayMemory.DefaultLimit(), System.IO.Path.Combine(System.IO.Path.GetTempPath(), Paths.Scratch ? "EncoreTest" : "Encore"));
        sound = new PacketBuffer(memory);
        Monitors.Refresh();
        lock (gate) Arrange();
        keeper = new Thread(Keep) { IsBackground = true, Name = "Keeper" };
        keeper.Start();
    }

    // ---- what should be running ----

    bool Needed => settings.ReplayOn || session != null;
    const long Grace = 20 * Clock.Second;

    /// <summary>Starts and stops filming so it matches the settings and the monitors that exist. Hold the lock.</summary>
    void Arrange()
    {
        var s = settings;
        Interlocked.Exchange(ref keep, s.ReplayOn ? (long)(s.ReplayMinutes * 60 * Clock.Second) : 5 * Clock.Second);
        var there = Monitors.Current;
        long now = Clock.Now;

        // A monitor that just vanished is often back in a moment (another resolution, the driver starting over, a loose
        // plug), so for a while everything stays as if it was still there, and nothing it filmed is lost.
        foreach (var c in channels)
            if (there.All(m => m.Device != c.Device)) { if (c.Missing == 0) c.Missing = now; }
            else if (c.Missing != 0) { c.Missing = 0; c.Pipeline?.Retry(); }
        var next = channels.Where(c => Needed && c.Missing != 0 && now - c.Missing < Grace && (c.Main || s.OtherMonitors)).ToList();
        bool mainIsAway = next.Any(c => c.Main);
        foreach (var m in there)
        {
            bool main = m.Primary && !mainIsAway;
            if (!Needed || !main && !s.OtherMonitors) continue;
            var c = channels.FirstOrDefault(x => x.Device == m.Device && x.Main == main) ?? new Channel(this, m.Device, main, memory);
            var v = (main ? s.Main : s.Others).With(s.Cursor);
            if (c.Pipeline == null || c.Pipeline.Settings != v)
            {
                c.Pipeline?.Dispose();
                c.Pipeline = new VideoPipeline(m.Device, v, c);
                c.StartedPipelines++;
            }
            if (session != null) c.WantFile = true;
            next.Add(c);
        }
        var gone = channels.Except(next).ToArray();
        channels = [.. next.OrderByDescending(c => c.Main)];
        foreach (var c in gone)
        {
            c.Pipeline?.Dispose();
            if (c.File != null || c.Older.Count > 0) FinishFiles(c, Clock.Now, session, "monitor gone");
            c.Buffer.Dispose();
        }
        if (Needed && audio == null) { audio = NewAudio(); }
        else if (!Needed && audio != null) { audio.Dispose(); audio = null; sound.Clear(); }
        else audio?.Apply(s.ForAudio());
        if (audio is { } listening) listening.Busy = session != null;
    }

    AudioEngine NewAudio()
    {
        AudioEngine? me = null;
        me = new AudioEngine(settings.ForAudio(), (track, frame, data) =>
        {
            if (audio != null && audio != me) return;   // one that was given up on
            long time = Clock.FromSamples(frame * AacEncoder.Frame);
            sound.Add(data, time, track);
            foreach (var c in channels)
            {
                c.File?.Sound(track, time, data);
                if (c.Older.Count > 0) lock (c.Older) foreach (var f in c.Older) f.Sound(track, time, data);   // still waiting for its last bit
            }
        }) { MicMuted = settings.MicMuted };
        return me;
    }

    public void Apply(AppSettings s)
    {
        lock (gate)
        {
            bool was = settings.ReplayOn;
            settings = s;
            if (audio is { } a) a.MicMuted = s.MicMuted;
            Arrange();
            if (was && !s.ReplayOn) foreach (var c in channels) c.Buffer.TrimBefore(Clock.Now - 5 * Clock.Second);
        }
    }

    public AppSettings Settings => settings;

    /// <summary>Monitors were plugged in, unplugged or changed: look right away instead of at the next round.</summary>
    public void DisplaysChanged() => nudge.Set();

    volatile bool locked;
    /// <summary>While the PC is locked Windows may not show us the screen. That's no reason for an alarm.</summary>
    public bool Locked
    {
        set
        {
            locked = value;
            if (!value) { unlockedAt = Clock.Now; foreach (var c in channels) c.Pipeline?.Retry(); nudge.Set(); }
        }
    }
    long unlockedAt, everFilmed;

    /// <summary>
    /// The picture was there and has been gone for a minute, however often it was tried again. A graphics driver update
    /// does that: a program that was already running can't use the new driver. Only starting over helps.
    /// </summary>
    public bool Hopeless
    {
        get
        {
            var c = channels.FirstOrDefault(c => c.Main);
            if (c?.Pipeline is not { } p || locked || Clock.Now - unlockedAt < 60 * Clock.Second) return false;
            if (p.Frames > 0) everFilmed = 1;
            return everFilmed != 0 && Clock.Now - p.LastFrame > 60 * Clock.Second && Monitors.Current.Any(m => m.Device == c.Device);
        }
    }

    /// <summary>When the once-a-second check last ran. If this gets old, the whole engine is stuck.</summary>
    public long LastRound => Interlocked.Read(ref lastRound);

    // ---- looking after things ----

    void Keep()
    {
        var both = new WaitHandle[] { stop, nudge };
        long lastTrim = 0;
        while (WaitHandle.WaitAny(both, 1000) != 0)
        {
            try
            {
                if (Monitors.Refresh())
                {
                    Log.Write("Monitors: " + string.Join(", ", Monitors.Current.Select(m => $"{m.Device} {m.Name} {m.DesktopWidth}x{m.DesktopHeight}{(m.Primary ? " main" : "")}")));
                    lock (gate) Arrange();
                }
                long now = Clock.Now;
                if (channels.Any(c => c.Missing != 0 && now - c.Missing > Grace)) lock (gate) Arrange();
                if (now - lastTrim > 5 * Clock.Second) { sound.TrimBefore(now - Interlocked.Read(ref keep) - 4 * Clock.Second); lastTrim = now; }

                lock (gate)
                {
                    if (audio is { } a && now - a.LastTick > 8 * Clock.Second)
                    {
                        Log.Write("Sound is stuck, starting it again");
                        audio = null;
                        Task.Run(a.Dispose);
                        audio = NewAudio();
                    }
                    foreach (var c in channels)
                        if (c.Pipeline is { Stuck: true } p)
                        {
                            Log.Write($"Video {c.Device} is stuck, starting it again");
                            Task.Run(p.Dispose);
                            c.Pipeline = new VideoPipeline(c.Device, p.Settings, c);
                            c.StartedPipelines++;
                        }
                }

                if (session is { Stopping: false })
                {
                    var bad = channels.Select(c => c.File).FirstOrDefault(f => f is { OutOfSpace: true } or { Failed: not null });
                    if (bad != null)
                    {
                        Log.Write($"Recording has to end: {(bad.OutOfSpace ? "drive full" : bad.Failed!.Message)}");
                        Tell(new(NoticeKind.Problem, bad.OutOfSpace ? "Drive almost full" : "Can't write to the drive", "Recording stopped and saved"));
                        StopRecording();
                    }
                }

                var problem = Problem;
                if (problem != shownProblem)
                {
                    shownProblem = problem;
                    if (problem != null) Tell(new(NoticeKind.Problem, "Instant Replay has a problem", problem));
                }
            }
            catch (Exception e) { Log.Error("Keeper", e); }
            Interlocked.Exchange(ref lastRound, Clock.Now);
        }
    }

    /// <summary>What's wrong, if it has lasted a while. Short hiccups fix themselves and aren't worth a word.</summary>
    string? Problem
    {
        get
        {
            foreach (var c in channels)
                if (c.Pipeline is { } p && c.Missing == 0 && !locked && Clock.Now - Math.Max(p.LastFrame, unlockedAt) > 15 * Clock.Second) return p.Problem ?? "The picture isn't coming in";
            if (memory.DiskProblem) return "The drive is full, so the replay is shorter than it should be";
            return null;
        }
    }

    int saved;
    void Tell(Notice n) { if (n.Path != null) Interlocked.Increment(ref saved); Log.Write($"{n.Kind}: {n.Title}{(n.Detail == "" ? "" : ", " + n.Detail)}{(n.Path == null ? "" : " -> " + n.Path)}"); Notify?.Invoke(n); }

    // ---- Instant Replay ----

    /// <summary>Saves the last minutes. Returns the files when they're written. Safe to call from anywhere.</summary>
    public Task<List<string>> SaveReplay()
    {
        long to = Clock.Now;
        var when = DateTime.Now;
        if (!settings.ReplayOn) { Tell(new(NoticeKind.Problem, "Instant Replay is off", "Turn it on in Encore first")); return Task.FromResult(new List<string>()); }
        if (to - Interlocked.Exchange(ref lastSave, to) < Clock.Second) return Task.FromResult(new List<string>());   // key bounced
        Interlocked.Increment(ref saving);
        return Task.Run(() =>
        {
            var files = new List<string>();
            using var slow = new System.Threading.Timer(_ => Tell(new(NoticeKind.Saving, "Saving the replay", "A long one takes a few seconds")), null, 900, Timeout.Infinite);
            try
            {
                var s = settings;
                long from = to - (long)(s.ReplayMinutes * 60 * Clock.Second);
                WaitFor(() => sound.NewestTime >= to, 1500);
                double length = 0;
                string app = "";
                foreach (var c in channels)
                {
                    WaitFor(() => c.Buffer.NewestTime >= to - Clock.Second / 30, 500);
                    var video = c.Buffer.Take(from, to);
                    if (video.Length == 0) continue;
                    var audio = sound.Take(video[0].Time - Clock.Second / 10, to);
                    try
                    {
                        var id = tracker.Decide(c.Device, video[0].Time, to, false);
                        if (c.Main || app == "") app = id.Name;
                        foreach (var (tracks, _, _) in ClipBuilder.Build(video, audio, Sounds(s), to))
                        {
                            if (tracks[0].Seconds < 0.5 && files.Count > 0) continue;
                            var path = s.NewFile(ClipKind.Replay, id.Name, when, c.Main ? null : Monitors.Current.FirstOrDefault(m => m.Device == c.Device)?.Number ?? 2);
                            Mp4Writer.Write(path, tracks, when);
                            files.Add(path);
                            if (c.Main) length = Math.Max(length, tracks[0].Seconds);
                        }
                    }
                    finally { PacketBuffer.Release(video); PacketBuffer.Release(audio); }
                }
                slow.Change(Timeout.Infinite, Timeout.Infinite);
                if (files.Count == 0) Tell(new(NoticeKind.Problem, "Nothing to save yet", "Instant Replay just started"));
                else Tell(new(NoticeKind.ReplaySaved, "Replay saved", $"{Short(length)} \u00b7 {app}", files[0]));
            }
            catch (Exception e)
            {
                Log.Error("Saving the replay", e);
                Tell(new(NoticeKind.Problem, "Couldn't save the replay", Explain(e)));
            }
            finally { Interlocked.Decrement(ref saving); }
            return files;
        });
    }

    static int[] Sounds(AppSettings s)
    {
        var t = new List<int> { AudioEngine.All, AudioEngine.Game };
        if (s.Discord) t.Add(AudioEngine.Discord);
        if (s.Mic) t.Add(AudioEngine.Mic);
        return [.. t];
    }

    static void WaitFor(Func<bool> ready, int ms) { for (int i = 0; i < ms / 10 && !ready(); i++) Thread.Sleep(10); }

    static string Explain(Exception e) => e switch
    {
        IOException { HResult: unchecked((int)0x80070070) } => "The drive is full",
        UnauthorizedAccessException => "Windows doesn't allow saving in that folder",
        DirectoryNotFoundException or DriveNotFoundException => "The save folder isn't there. Is the drive plugged in?",
        _ => e.Message,
    };

    /// <summary>A length the way people say it: 5 minutes, 30 seconds.</summary>
    public static string Say(double minutes) => minutes < 1 ? $"{Math.Round(minutes * 60)} seconds" : minutes == 1 ? "1 minute" : $"{minutes:0.#} minutes";

    public static string Short(double seconds)
    {
        int s = (int)Math.Round(seconds);
        return s < 60 ? $"{s} sec" : s < 3600 ? $"{s / 60}:{s % 60:00} min" : $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}";
    }

    // ---- Recorder ----

    RecordingFile NewRecording(Channel c, VideoFormat f)
    {
        var now = session!;
        var app = tracker.Latest(c.Device).Name;
        var path = settings.NewFile(ClipKind.Recording, app, DateTime.Now, c.Main ? null : Monitors.Current.FirstOrDefault(m => m.Device == c.Device)?.Number ?? 2);
        var file = new RecordingFile(path, f, Sounds(settings));
        if (now.Paused) file.Pause(now.PausedAt);
        return file;
    }

    public bool Recording => session is { Stopping: false };

    public void ToggleRecording() { if (session == null) StartRecording(); else StopRecording(); }   // while one is being finished, both do nothing

    public void StartRecording()
    {
        lock (gate)
        {
            if (session != null) return;
            foreach (var root in new[] { settings.Root(ClipKind.Recording) })
                if (RecordingFile.Free(root) is { } free && free < RecordingFile.MinimumFree) { Tell(new(NoticeKind.Problem, "Drive almost full", "Free up some space to record")); return; }
            session = new Session();
            Arrange();
            foreach (var c in channels) { c.WantFile = true; c.Pipeline?.RequestKey(); }
        }
        Tell(new(NoticeKind.RecordingStarted, "Recording"));
    }

    public Task<List<string>> StopRecording()
    {
        Session? s;
        Channel[] all;
        long to = Clock.Now;
        lock (gate)
        {
            s = session;
            if (s == null || s.Stopping) return Task.FromResult(new List<string>());
            s.Stopping = true;
            all = channels;
        }
        Interlocked.Increment(ref saving);
        return Task.Run(() =>
        {
            var files = new List<string>();
            try
            {
                WaitFor(() => all.All(c => c.Buffer.NewestTime >= to - Clock.Second / 30), 500);
                var work = all.Select(c => { c.WantFile = false; return (Channel: c, Files: TakeFiles(c)); }).ToList();
                foreach (var (c, list) in work) files.AddRange(Finish(c, list, to, s));
                foreach (var c in all) c.File = null;
                lock (gate) { session = null; Arrange(); }
                lock (s.Done) files.AddRange(s.Done);
                if (files.Count == 0) Tell(new(NoticeKind.Problem, "Nothing was recorded", ""));
                else Tell(new(NoticeKind.RecordingSaved, "Recording saved", $"{Short(s.Length / 1e7 - (Clock.Now - to) / 1e7)} \u00b7 {Path.GetFileName(Path.GetDirectoryName(files[0]))}", files[0]));
            }
            catch (Exception e)
            {
                Log.Error("Finishing the recording", e);
                Tell(new(NoticeKind.Problem, "The recording didn't finish cleanly", "Encore repairs it at the next start"));
                lock (gate) { session = null; Arrange(); }
            }
            finally { Interlocked.Decrement(ref saving); }
            return files;
        });
    }

    static List<RecordingFile> TakeFiles(Channel c)
    {
        var l = new List<RecordingFile>();
        lock (c.Older) { l.AddRange(c.Older); c.Older.Clear(); }
        if (c.File is { } f) l.Add(f);
        return l;
    }

    void FinishFiles(Channel c, long to, Session? s, string why)
    {
        Log.Write($"Recording of {c.Device} ends: {why}");
        c.WantFile = false;
        var list = TakeFiles(c);
        s ??= new Session();
        Task.Run(() => { try { var l = Finish(c, list, to, s); lock (s.Done) s.Done.AddRange(l); } catch (Exception e) { Log.Error("Finishing the recording", e); } });
    }

    List<string> Finish(Channel c, List<RecordingFile> list, long to, Session s)
    {
        var done = new List<string>();
        foreach (var f in list)
        {
            if (f.Finish(to) is not { } path) continue;
            // It started in whatever was open then. Now it's known what it's really of.
            var app = tracker.Decide(c.Device, s.Start, to, true);
            var home = Path.Combine(settings.Root(ClipKind.Recording), Library.FolderName(app.Name));
            if (!string.Equals(Path.GetDirectoryName(path), home, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Directory.CreateDirectory(home);
                    var better = Library.Free(home, Path.GetFileNameWithoutExtension(path), ".mp4");
                    var old = Path.GetDirectoryName(path)!;
                    File.Move(path, better);
                    path = better;
                    if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
                }
                catch (IOException e) { Log.Error("Moving the recording", e); }
            }
            done.Add(path);
        }
        return done;
    }

    public void TogglePause()
    {
        Notice n;
        lock (gate)
        {
            if (session is not { Stopping: false } s) return;
            long now = Clock.Now;
            if (s.Paused)
            {
                s.PausedTotal += now - s.PausedAt;
                s.PausedAt = long.MinValue;
                foreach (var c in channels) { c.File?.Resume(now); c.Pipeline?.RequestKey(); }
                n = new(NoticeKind.RecordingResumed, "Recording again");
            }
            else
            {
                s.PausedAt = now;
                foreach (var c in channels) c.File?.Pause(now);
                n = new(NoticeKind.RecordingPaused, "Recording paused", Short(s.Length / 1e7));
            }
        }
        Tell(n);
    }

    // ---- the rest ----

    public Task<string?> TakeScreenshot()
    {
        var when = DateTime.Now;
        return Task.Run(() =>
        {
            try
            {
                var m = Screenshot.UnderMouse();
                var app = AppTracker.Now(m.Device);
                var path = settings.NewFile(ClipKind.Screenshot, app.Name, when);
                Screenshot.Take(m, path);
                Tell(new(NoticeKind.Screenshot, "Screenshot saved", app.Name, path));
                return path;
            }
            catch (Exception e)
            {
                Log.Error("Screenshot", e);
                Tell(new(NoticeKind.Problem, "Couldn't take a screenshot", Explain(e)));
                return (string?)null;
            }
        });
    }

    public void SetMicMuted(bool muted, bool tell = true)
    {
        settings.MicMuted = muted;
        if (audio is { } a) a.MicMuted = muted;
        if (tell) Tell(muted ? new(NoticeKind.MicMuted, "Mic muted", "Clips won't have your voice") : new(NoticeKind.MicOn, "Mic on"));
    }

    /// <summary>Finishes recordings a crash or power cut left behind.</summary>
    public void RecoverLeftovers()
    {
        foreach (var root in settings.Roots())
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root).Prepend(root))
            {
                foreach (var f in Directory.GetFiles(dir, "*" + RecordingFile.Unfinished))
                    try
                    {
                        var clip = RecordingFile.Recover(f);
                        Log.Write($"Recovered {f}: {clip ?? "nothing in it"}");
                        if (clip != null) Tell(new(NoticeKind.RecordingSaved, "Saved a recording that was cut off", Path.GetFileName(dir), clip));
                    }
                    catch (IOException e) when (e is not EndOfStreamException) { Log.Error($"Recovering {f}", e); }   // still being written
                    catch (Exception e) { Log.Error($"Recovering {f}", e); try { File.Move(f, f + ".broken"); } catch (IOException) { } }
                foreach (var f in Directory.GetFiles(dir, "*.part")) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-10)) try { File.Delete(f); } catch (IOException) { }
            }
        }
    }

    public EngineStatus Status()
    {
        var s = settings;
        var a = audio;
        var main = channels.FirstOrDefault(c => c.Main);
        long oldest = main?.Buffer.OldestTime ?? long.MaxValue, newest = main?.Buffer.NewestTime ?? long.MinValue;
        var rec = session;
        return new EngineStatus
        {
            ReplayOn = s.ReplayOn, ReplayLimit = s.ReplayMinutes * 60,
            ReplaySeconds = s.ReplayOn && newest > oldest ? Math.Min((newest - oldest) / 1e7, s.ReplayMinutes * 60) : 0,
            MemoryBytes = memory.InMemory, DiskBytes = memory.OnDisk, MemoryLimit = memory.Limit,
            Recording = rec is { Stopping: false }, Paused = rec?.Paused ?? false, RecordedSeconds = (rec?.Length ?? 0) / 1e7,
            RecordedBytes = channels.Sum(c => c.File?.Bytes ?? 0),
            MicOn = s.Mic, MicMuted = s.MicMuted, MicLevel = a?.Levels[AudioEngine.Mic] ?? 0, MicName = a?.MicName, MicProblem = a?.MicProblem,
            Problem = Problem, App = main == null ? "" : tracker.Latest(main.Device).Name,
            Monitors = [.. channels.Select(c => c.Device)], Saving = saving, Saved = saved,
        };
    }

    /// <summary>Total restarts of filming, for the stress test.</summary>
    public int Restarts => channels.Sum(c => (c.Pipeline?.Restarts ?? 0) + c.StartedPipelines - 1);
    public long Skipped => channels.Sum(c => c.Pipeline?.Skipped ?? 0);

    public void Dispose()
    {
        if (stop.WaitOne(0)) return;
        stop.Set();
        keeper.Join(3000);
        if (session != null) StopRecording().Wait(15000);
        for (int i = 0; i < 300 && Volatile.Read(ref saving) > 0; i++) Thread.Sleep(100);   // let a save finish
        lock (gate)
        {
            foreach (var c in channels) c.Pipeline?.Dispose();
            audio?.Dispose();
            foreach (var c in channels) c.Buffer.Dispose();
            channels = [];
        }
        sound.Dispose();
        tracker.Dispose();
        memory.Dispose();
    }
}
