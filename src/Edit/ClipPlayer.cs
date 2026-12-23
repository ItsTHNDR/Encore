using System.Runtime.InteropServices;
using Encore.Audio;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>
/// Plays a clip in the editor. The picture follows the sound's clock, and each sound track has its own volume that can
/// change while playing, so what you hear is what gets saved.
/// </summary>
public sealed unsafe class ClipPlayer : IDisposable
{
    readonly Mp4Reader file;
    readonly Track video;
    readonly Thread pictures, sound;
    readonly AutoResetEvent wake = new(false), soundWake = new(false);
    readonly object gate = new();
    volatile bool closing;

    // What's wanted. Under the lock.
    bool playing;
    double position;          // where it stands, or where playing began
    long began = long.MaxValue;   // when playing began, on the clock. Known once the sound is running.
    int turn;                 // goes up when the sound has to start over from somewhere else
    double? seek;
    Size view;
    RECT? part;
    bool redraw;

    Bitmap? front, back;

    /// <summary>A new picture, or it started or stopped. Comes from a background thread.</summary>
    public event Action? Changed;

    public double Length { get; }
    public int Width => video.Width;
    public int Height => video.Height;
    public int Fps { get; }
    /// <summary>The sound tracks with something to hear on them: Game, Discord, Mic. Or just the one there is.</summary>
    public List<Track> Sounds { get; }
    public Mp4Reader File => file;
    /// <summary>Volume by track name. Missing = 1.</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> Volume = new();
    /// <summary>Comes on top of every track's own volume.</summary>
    public volatile float Overall = 1;
    /// <summary>How loud the editor itself plays. Not saved into the clip.</summary>
    public volatile float Loudness = 1;
    /// <summary>Playing stays between these two.</summary>
    public double From, To;
    public string? Problem { get; private set; }
    /// <summary>How many pictures were shown so far.</summary>
    public long Shown { get; private set; }
    public bool Showing => Shown > 0;

    public ClipPlayer(string path, Size size)
    {
        file = new Mp4Reader(path);
        file.Listen();
        video = file.Tracks.FirstOrDefault(t => t.Video) ?? throw new InvalidDataException("There's no video in this file");
        var all = file.Tracks.Where(t => !t.Video).ToList();
        Sounds = all.Where(t => t.Name != AudioEngine.Names[AudioEngine.All]).ToList();
        if (Sounds.Count == 0) Sounds = all;
        Sounds = [.. Sounds.Where(t => t.Heard != false)];
        Length = video.Seconds;
        To = Length;
        Fps = Exporter.Fps(video);
        view = size;
        seek = 0;
        pictures = new Thread(Pictures) { IsBackground = true, Name = "Player picture", Priority = ThreadPriority.AboveNormal };
        sound = new Thread(PlaySound) { IsBackground = true, Name = "Player sound", Priority = ThreadPriority.Highest };
        pictures.Start();
        sound.Start();
    }

    public bool Playing { get { lock (gate) return playing; } }

    public double Position
    {
        get
        {
            lock (gate)
            {
                if (!playing) return position;
                long now = Clock.Now;
                return began > now ? position : Math.Min(To, position + (now - began) / 1e7);
            }
        }
    }

    public void Play()
    {
        lock (gate)
        {
            if (playing) return;
            if (position >= To - 0.05 || position < From) { position = From; seek = From; }
            playing = true;
            began = long.MaxValue;
            turn++;
        }
        soundWake.Set(); wake.Set();
        Changed?.Invoke();
    }

    public void Pause()
    {
        double at = Position;
        lock (gate) { if (!playing) return; playing = false; position = at; turn++; }
        soundWake.Set(); wake.Set();
        Changed?.Invoke();
    }

    public void Toggle() { if (Playing) Pause(); else Play(); }

    /// <summary>Goes to this moment. Keeps playing if it was.</summary>
    public void Seek(double to)
    {
        lock (gate)
        {
            position = Math.Clamp(to, 0, Length);
            seek = position;
            if (playing) { began = long.MaxValue; turn++; }
        }
        soundWake.Set(); wake.Set();
    }

    /// <summary>One frame on or back.</summary>
    public void Step(int frames) { Pause(); Seek(Position + (double)frames / Fps); }

    /// <summary>How big the picture is shown.</summary>
    public void Resize(Size s)
    {
        s = new Size(Math.Max(16, s.Width), Math.Max(16, s.Height));
        lock (gate) { if (s == view) return; view = s; redraw = true; }
        wake.Set();
    }

    /// <summary>Shows only this part of the picture, scaled up to fill all of it. Null is everything.</summary>
    public void Zoom(RECT? to)
    {
        lock (gate) { if (to == part) return; part = to; redraw = true; }
        wake.Set();
    }

    double frontAt;

    /// <summary>Draws the current picture. Returns the moment it's from, or null if there's none yet.</summary>
    public double? Paint(Graphics g, Rectangle r)
    {
        lock (this)
        {
            if (front == null) return null;
            if (front.Size == r.Size) g.DrawImageUnscaled(front, r.Location); else g.DrawImage(front, r);
            return frontAt;
        }
    }

    // ---- picture ----

    void Pictures()
    {
        Com.RoInitialize(1);
        while (!closing)
        {
            try { Show(); }
            catch (Exception e)
            {
                Log.Error("Playing the picture", e);
                Problem = e is NativeError ? "The picture can't be played" : e.Message;
                Changed?.Invoke();
                lock (gate) seek ??= position;
                wake.WaitOne(2000);
            }
        }
        lock (this) { front?.Dispose(); back?.Dispose(); front = back = null; }
    }

    void Show()
    {
        using var gpu = new Gpu();
        using var d = new VideoDecoder(gpu, video);
        using var timer = new Timer100ns();
        BitmapMaker? maker = null;
        Picture now = default, next = default;   // what's on screen, and the one after it
        bool started = false, ended = false;
        try
        {
            void Present()
            {
                Size s; RECT? only;
                lock (gate) { s = view; only = part; redraw = false; }
                if (!now.Ok) return;
                if (maker == null || maker.Width != s.Width || maker.Height != s.Height) { maker?.Dispose(); maker = new BitmapMaker(gpu, s.Width, s.Height); }
                if (back == null || back.Size != s) { back?.Dispose(); back = new Bitmap(s.Width, s.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb); }
                maker.Into(back, now, d.Width, d.Height, only);
                lock (this) { (front, back) = (back, front); frontAt = Math.Max(0, (now.Time - d.Units(video.Skip)) / 1e7); }
                Shown++;
                Changed?.Invoke();
            }
            void Ahead() { next.Dispose(); next = d.Next(); ended = !next.Ok; }
            long T(double seconds) => d.Units(video.Skip) + (long)(seconds * 1e7);
            const long Close = 20_000;   // times get rounded on the way, 2 ms is well under a frame

            while (!closing)
            {
                double? go; bool on, again;
                lock (gate) { go = seek; seek = null; on = playing; again = redraw; }
                if (go is { } to)
                {
                    long want = T(to) + Close;
                    int key = d.KeyBefore(want);
                    // Going on from here is quicker than starting over, unless there's a full picture closer by
                    bool near = started && now.Ok && now.Time <= want && d.TimeOf(key) <= now.Time;
                    if (!near) { now.Dispose(); next.Dispose(); d.Start(key); started = true; Ahead(); }
                    int since = 0;
                    while (next.Ok && next.Time <= want)
                    {
                        now.Dispose(); now = next; next = default;
                        Ahead();
                        // Dragging through a clip: show something on the way instead of freezing until the mouse stops
                        if (++since % 40 == 0) { bool newer; lock (gate) newer = seek != null; if (newer) break; }
                    }
                    if (!now.Ok && next.Ok) { now = next; next = default; Ahead(); }
                    Present();
                    continue;
                }
                if (again) Present();
                if (!on) { wake.WaitOne(); continue; }

                double at = Position;
                if (at >= To - 0.0005 || ended && at >= Length - 0.05)
                {
                    lock (gate) { playing = false; position = To; turn++; }
                    soundWake.Set();
                    Changed?.Invoke();
                    continue;
                }
                long due = T(at) + Close;
                bool moved = false;
                while (next.Ok && next.Time <= due) { now.Dispose(); now = next; next = default; Ahead(); moved = true; }
                if (moved) Present();
                timer.Wait(next.Ok ? Math.Clamp(next.Time - T(Position), 3_000, 80_000) : 80_000);
            }
        }
        finally { now.Dispose(); next.Dispose(); maker?.Dispose(); }
    }

    // ---- sound ----

    void PlaySound()
    {
        Com.RoInitialize(1);
        using var _ = new OnTime("Audio");
        while (!closing)
        {
            bool on; int mine; double from;
            lock (gate) { on = playing && began == long.MaxValue; mine = turn; from = position; }
            if (!on) { soundWake.WaitOne(); continue; }
            try { Speak(from, mine); }
            catch (Exception e)
            {
                Log.Error("Playing the sound", e);
                Begin(mine, Clock.Now);   // no speakers: play without
                while (!closing && Same(mine)) soundWake.WaitOne(200);
            }
        }
    }

    bool Same(int mine) { lock (gate) return playing && turn == mine; }
    void Begin(int mine, long at) { lock (gate) if (turn == mine) began = at; wake.Set(); }

    void Speak(double from, int mine)
    {
        var parts = Sounds.Where(AacDecoder.Works).Select(t => (Track: t, Decoder: new AacDecoder(t))).ToList();
        nint client = 0, render = 0;
        try
        {
            uint size;
            (client, render, size) = Wasapi.OpenSpeakers();
            foreach (var p in parts) p.Decoder.Seek((long)(from * AacEncoder.Rate) + p.Track.Skip);
            float limit = 1;
            void Fill()
            {
                uint queued;
                Com.Check(((delegate* unmanaged<nint, uint*, int>)Com.Vt(client)[6])(client, &queued), "Speakers");
                int n = (int)(size - queued);
                if (n < 240) return;
                float* d;
                Com.Check(((delegate* unmanaged<nint, uint, float**, int>)Com.Vt(render)[3])(render, (uint)n, &d), "Speakers");
                new Span<float>(d, n * 2).Clear();
                foreach (var p in parts) p.Decoder.Read(d, n, (float)Volume.GetValueOrDefault(p.Track.Name, 1) * Overall);
                Sound.Limit(d, n, Sound.Peak(d, n * 2), ref limit);
                float loud = Loudness;
                if (loud != 1) for (int i = 0; i < n * 2; i++) d[i] *= loud;
                Com.Check(((delegate* unmanaged<nint, uint, uint, int>)Com.Vt(render)[4])(render, (uint)n, 0), "Speakers");
            }
            Fill();
            if (!Same(mine)) return;
            Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(client)[10])(client), "Speakers start");
            long late;
            if (((delegate* unmanaged<nint, long*, int>)Com.Vt(client)[5])(client, &late) < 0) late = 0;
            Begin(mine, Clock.Now + Math.Clamp(late, 0, 1_000_000));
            while (!closing && Same(mine)) { soundWake.WaitOne(10); Fill(); }
            ((delegate* unmanaged<nint, int>)Com.Vt(client)[11])(client);
        }
        finally
        {
            Com.Release(ref render); Com.Release(ref client);
            foreach (var p in parts) p.Decoder.Dispose();
        }
    }

    public void Dispose()
    {
        closing = true;
        wake.Set(); soundWake.Set();
        pictures.Join(3000); sound.Join(3000);
        file.Dispose();
    }
}

/// <summary>What's drawn along the timeline: small pictures and how loud the sound is. Made in the background.</summary>
public sealed unsafe class Filmstrip : IDisposable
{
    readonly Thread worker;
    volatile bool closing;
    public readonly Bitmap?[] Pictures;
    /// <summary>Loudness along the clip, 0 to 1.</summary>
    public readonly float[] Levels;
    public event Action? Changed;

    public Filmstrip(Mp4Reader file, int count, int width, int height, int levels)
    {
        Pictures = new Bitmap?[count];
        Levels = new float[levels];
        worker = new Thread(() =>
        {
            Com.RoInitialize(1);
            try { Film(file, count, width, height); if (!closing) Listen(file, levels); }
            catch (Exception e) { Log.Write($"Timeline: {e.Message}"); }
        }) { IsBackground = true, Name = "Timeline", Priority = ThreadPriority.BelowNormal };
        worker.Start();
    }

    void Film(Mp4Reader file, int count, int width, int height)
    {
        var v = file.Tracks.First(t => t.Video);
        using var gpu = new Gpu();
        using var d = new VideoDecoder(gpu, v);
        using var m = new BitmapMaker(gpu, width, height);
        int last = -1;
        for (int i = 0; i < count && !closing; i++)
        {
            int key = d.KeyBefore(d.Units(v.Skip) + (long)(v.Seconds * 1e7 * (i + 0.5) / count));
            if (key == last) { Pictures[i] = Pictures[i - 1]; continue; }
            last = key;
            d.Start(key);
            using var p = d.Next();
            if (p.Ok) Pictures[i] = m.Make(p, v.Width, v.Height);
            if (i % 4 == 3) Changed?.Invoke();
        }
        Changed?.Invoke();
    }

    void Listen(Mp4Reader file, int levels)
    {
        var t = file.Tracks.FirstOrDefault(x => !x.Video);
        if (t == null || !AacDecoder.Works(t)) return;
        using var a = new AacDecoder(t);
        a.Seek(t.Skip);
        long total = (long)(t.Seconds * AacEncoder.Rate), done = 0;
        var buf = new float[4096 * 2];
        fixed (float* p = buf)
            while (done < total && !closing)
            {
                int at = (int)(done * levels / total), n = (int)Math.Min(4096, Math.Max(1, (at + 1) * total / levels - done));
                Array.Clear(buf);
                a.Read(p, n, 1);
                Levels[Math.Min(at, levels - 1)] = Math.Max(Levels[Math.Min(at, levels - 1)], Sound.Peak(p, n * 2));
                done += n;
                if (done / 4096 % 2000 == 0) Changed?.Invoke();
            }
        Changed?.Invoke();
    }

    public void Dispose() { closing = true; worker.Join(3000); }
}
