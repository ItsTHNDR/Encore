using System.Runtime.InteropServices;
using Encore.Audio;
using Encore.Capture;
using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>
/// Plays a clip in the editor. The picture follows the sound's clock, and each sound track has its own volume that can
/// change while playing, so what you hear is what gets saved.
/// The picture goes from the graphics card right onto the window, in step with the monitor. While something lies over
/// the whole page, or where that doesn't work, it comes as a bitmap for the page to paint.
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
    bool paused;              // just now
    double seen = -1;         // the moment of the picture that's on screen

    // How it's shown. Under the lock too.
    nint window;
    Rectangle place;
    RECT? part;
    Rectangle? keys;
    bool flat, hide, redraw;
    readonly Dictionary<string, (Point At, Bitmap? Picture)> laid = [];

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
#if SELFTEST
    /// <summary>What wasn't on time, and why.</summary>
    public static List<string>? Late;
    /// <summary>How long after a refresh of the monitor a clip starts, in 100 ns units.</summary>
    public static long? Phase;
#endif
    /// <summary>How many pictures were shown so far.</summary>
    public long Shown { get; private set; }
    public bool Showing => Shown > 0;

    public ClipPlayer(string path)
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
        seek = 0;
        pictures = new Thread(Pictures) { IsBackground = true, Name = "Player picture", Priority = ThreadPriority.Highest };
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
        lock (gate) { if (!playing) return; playing = false; position = Settled(at); paused = true; turn++; }
        soundWake.Set(); wake.Set();
        Changed?.Invoke();
    }

    /// <summary>When it stops, it stops at the picture that's on screen. The clock may be a few ms further.</summary>
    double Settled(double at) => Math.Abs(seen - at) < 0.1 ? seen : at;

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

    // ---- where it's shown ----

    /// <summary>The window it's on. 0 for none: then it only comes as a bitmap.</summary>
    public void On(nint window) { lock (gate) { if (this.window == window) return; this.window = window; } wake.Set(); }

    /// <summary>
    /// Where on the window the picture is, and how big. Nothing is shown before that's known. If only a part of it is wanted,
    /// that's scaled up to fill all of it. The keyboard and mouse go to that place on it, if the clip has them.
    /// </summary>
    public void Place(Rectangle at, RECT? only, Rectangle? keysAt)
    {
        lock (gate)
        {
            if (at == place && only == part && keysAt == keys) return;
            (place, part, keys, redraw) = (at, only, keysAt, true);
        }
        wake.Set();
    }

    /// <summary>The picture is on the window by itself, over what the page paints there.</summary>
    public bool Live { get => live; private set => live = value; }
    volatile bool live;

    /// <summary>
    /// Something is about to cover the whole page, so the picture is wanted as a bitmap for a while. The live one stays
    /// until the page has painted that and says so with Hide.
    /// </summary>
    public bool Flat { get { lock (gate) return flat; } set { lock (gate) { if (flat == value) return; flat = value; hide = false; } wake.Set(); } }
    public void Hide() { lock (gate) hide = flat; wake.Set(); }

    /// <summary>Lays a see-through picture over the live one, or takes it away again. It belongs to the player from then on.</summary>
    public void Lay(string id, Point at, Bitmap? picture)
    {
        lock (gate) { if (laid.Remove(id, out var old)) old.Picture?.Dispose(); laid[id] = (at, picture); }
        wake.Set();
    }

    /// <summary>Goes up when the live picture had to be made anew. Nothing lies on it then.</summary>
    public int Panes { get; private set; }

    /// <summary>Paints the picture. False if there's no bitmap of it.</summary>
    public bool Paint(Graphics g, Rectangle r)
    {
        lock (this)
        {
            if (front == null) return false;
            if (front.Size == r.Size) g.DrawImageUnscaled(front, r.Location); else g.DrawImage(front, r);
            return true;
        }
    }

    // ---- picture ----

    void Pictures()
    {
        Com.RoInitialize(1);
        using var _ = new OnTime("Playback");
        while (!closing)
        {
            try { Show(); }
            catch (Exception e)
            {
                Log.Error("Playing the picture", e);
                Problem = e is NativeError ? "The picture can't be played" : e.Message;
                Changed?.Invoke();
                wake.WaitOne(2000);
            }
        }
        DropBitmaps();
        lock (gate) { foreach (var l in laid.Values) l.Picture?.Dispose(); laid.Clear(); }
    }

    void DropBitmaps() { lock (this) { front?.Dispose(); front = null; } back?.Dispose(); back = null; }

    void Show()
    {
        using var gpu = new Gpu();
        using var frames = new DecodeAhead(gpu, video);
        using var timer = new Timer100ns();
        using var sticker = new KeySticker(gpu);
        Scaler? scaler = null;
        BitmapMaker? maker = null;
        Pane? pane = null;
        Beat? beat = null;
        nint on = 0;                  // the window it's on now
        Point at0 = default;
        Frame now = default;          // the picture that's on screen
        long goal = 0;                // the one it's looking for
        bool going = false;
        long when = 0, whenOf = long.MinValue, whenFor = 0, lean = 0;
        long first = frames.Units(video.Skip);
        const long Close = DecodeAhead.Close;
#if SELFTEST
        long empty = 0, took = 0, phased = 0;
#endif

        long T(double seconds) => first + (long)(seconds * 1e7);

        void Present()
        {
            Rectangle at; RECT? only; Rectangle? held; bool direct;
            lock (gate) { at = place; only = part; held = keys; direct = pane != null && !flat; redraw = false; }
            if (!now.Ok || at.Width < 2 || at.Height < 2) return;
            double moment = Math.Max(0, (now.Time - first) / 1e7);
            nint over = 0;
            RECT spot = default;
            if (held is { } k && file.Keys is { } track)
            {
                over = sticker.Show(k.Size, track.During(moment, moment + 1.0 / Fps), t => { scaler?.Forget(t); maker?.Forget(t); });
                spot = new(k.Left, k.Top, k.Right, k.Bottom);
            }
            if (direct)
            {
                if (scaler == null || scaler.Width != at.Width || scaler.Height != at.Height) { scaler?.Dispose(); scaler = new Scaler(gpu, at.Width, at.Height, Dxgi.YuvStudio709, Dxgi.RgbFull709); }
                scaler.Draw(now.Texture, 0, Width, Height, pane!.Next(at.Width, at.Height), only, true, over, spot);
                pane.Show();
                if (!pane.Shown || at0 != at.Location) { pane.Move(at0 = at.Location); pane.Shown = true; pane.Commit(); }
                if (!Live) { Live = true; DropBitmaps(); }
            }
            else
            {
                // Painting a big one takes long. If that's the only way, a slightly softer picture is better than a stuttering one.
                float less = pane != null ? 1 : Math.Min(1, 1600f / at.Width);
                var s = new Size(Math.Max(16, (int)(at.Width * less)), Math.Max(16, (int)(at.Height * less)));
                if (over != 0 && less < 1) spot = Edit.Whole(new RectangleF(spot.Left * less, spot.Top * less, spot.Width * less, spot.Height * less), s.Width, s.Height);
                if (maker == null || maker.Width != s.Width || maker.Height != s.Height) { maker?.Dispose(); maker = new BitmapMaker(gpu, s.Width, s.Height); }
                if (back == null || back.Size != s) { back?.Dispose(); back = new Bitmap(s.Width, s.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb); }
                maker.Into(back, now.Texture, 0, Width, Height, only, true, over, spot);
                lock (this) (front, back) = (back, front);
            }
            lock (gate) seen = moment;
            Problem = null;
            Shown++;
            Changed?.Invoke();
        }

        void OnTop()
        {
            KeyValuePair<string, (Point At, Bitmap? Picture)>[] fresh;
            lock (gate) { if (laid.Count == 0) return; fresh = [.. laid]; laid.Clear(); }
            foreach (var (id, (to, b)) in fresh)
            {
                if (b == null) { pane!.Take(id); continue; }
                using (b)
                {
                    var bits = b.LockBits(new Rectangle(Point.Empty, b.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    try { pane!.Put(id, to, b.Size, bits.Scan0, bits.Stride); } finally { b.UnlockBits(bits); }
                }
            }
            pane!.Commit();
        }

        // When to put a picture up that's due at this moment: halfway between two refreshes of the monitor, so it doesn't
        // matter if somebody is a little late. Which two stays the same for as long as it's not far off, or pictures
        // that are due right at a refresh would come early once and late the next time.
        long Turn(long due)
        {
            long p = beat?.Period ?? 0;
            if (p == 0) { lean = 0; return due; }
            long at = beat!.Near(due + lean);
            if (Math.Abs(at - due) > p * 7 / 10) at = beat.Near(due);
            lean = at - due;
            return at + p / 2;
        }

        try
        {
            lock (gate) seek ??= position;
            while (!closing)
            {
                double? to; bool play, again, stopped, still, over; nint wanted;
                lock (gate)
                {
                    to = seek; seek = null; play = playing; again = redraw; stopped = paused; paused = false;
                    wanted = window; still = flat; over = hide; hide = false;
                }

                if (wanted != on)
                {
                    beat?.Dispose(); beat = null;
                    scaler?.Dispose(); scaler = null;
                    pane?.Dispose(); pane = null;
                    Live = false;
                    on = wanted;
                    if (on != 0)
                        try { pane = new Pane(gpu, on); beat = new Beat(on); Panes++; }
                        catch (Exception e) when (e is NativeError or DllNotFoundException or EntryPointNotFoundException) { Log.Write($"Clips are shown the slow way: {e.Message}"); }
                    again = true;
                }
                if (beat != null) beat.On = play;
                if (pane != null)
                {
                    if (still ? front == null : !Live) again = true;
                    if (!still && Live && front != null) DropBitmaps();   // for something that was gone again before the page got to it
                    if (still && over && front != null && Live) { pane.Shown = false; pane.Commit(); Live = false; }
                    OnTop();
                }

                if (to is { } moment)
                {
                    long t = frames.At(T(moment) + Close);
                    if (going || !now.Ok || Math.Abs(now.Time - t) > Close) { goal = t; going = true; frames.Go(t); }
                    else again = true;   // that one is on screen already
                    whenOf = long.MinValue;
                }
                if (again) Present();
                if (going)
                {
                    if (frames.Peek(out var f))
                    {
                        frames.Take();
                        bool there = f.Time >= goal - Close, more;
                        lock (gate) more = seek != null;
                        // Dragging through a clip: show something on the way instead of freezing until the mouse stops
                        if (there || more) { frames.GiveBack(ref now); now = f; Present(); } else frames.GiveBack(ref f);
                        going = !there;
                        continue;
                    }
                    if (!frames.Ended) { WaitHandle.WaitAny([wake, frames.Ready]); continue; }
                    going = false;
                }
                if (!play)
                {
                    if (stopped)
                    {
                        lock (gate) if (!playing && seek == null) position = Settled(position);   // one more may have come up since
                        Changed?.Invoke();
                    }
                    wake.WaitOne();
                    continue;
                }

                double at = Position;
                if (at >= To - 0.0005 || frames.Ended && at >= Length - 0.05)
                {
                    lock (gate) { if (!playing || seek != null) continue; playing = false; position = To; turn++; }
                    soundWake.Set();
                    Changed?.Invoke();
                    continue;
                }
                long start; double from;
                lock (gate) { start = began; from = position; }
#if SELFTEST
                if (Phase is { } ph && start != long.MaxValue && start != phased) { long wait = Clock.Now + 5_000_000; while (beat?.Period == 0 && Clock.Now < wait) Thread.Sleep(5); lock (gate) if (began == start) began = phased = start = (beat?.Near(Clock.Now) ?? start) + 400_000 + ph; }
                if (Late != null && start != long.MaxValue && !frames.Peek(out _)) { long t0 = Clock.Now; WaitHandle.WaitAny([wake, frames.Ready], 20); empty += Clock.Now - t0; continue; }
#endif
                if (start == long.MaxValue || !frames.Peek(out var next)) { WaitHandle.WaitAny([wake, frames.Ready], 20); continue; }
                long end = T(To) - Close, offset = start - T(from);
                if (next.Time >= end) { timer.Wait(Math.Clamp((long)((To - at) * 1e7), 1_000, 100_000)); continue; }   // that one is cut off
                if (whenOf != next.Time || whenFor != offset) { when = Turn(offset + next.Time); whenOf = next.Time; whenFor = offset; }
                long left = when - Clock.Now;
                if (left > 500) { timer.Wait(Math.Min(left, 200_000)); continue; }

#if SELFTEST
                long due = offset + next.Time, was = Clock.Now, took0 = took; int skipped = 0;
#endif
                frames.Take();
                // So late that it's the next one's turn as well: straight on to that one
                while (frames.Peek(out var later) && later.Time < end)
                {
                    when = Turn(offset + later.Time); whenOf = later.Time;
                    if (when > Clock.Now) break;
                    frames.GiveBack(ref next); next = frames.Take();
#if SELFTEST
                    skipped++;
#endif
                }
                frames.GiveBack(ref now);
                now = next;
                Present();
#if SELFTEST
                took = Clock.Now - was;
                if (Late is { } l && (skipped > 0 || was - due > 250_000)) l.Add($"at {at:0.00}: {skipped} skipped, {(was - due) / 1e4:0.0} ms after it was due, nothing decoded for {empty / 1e4:0.0} ms, the one before took {took0 / 1e4:0.0} ms, this one {took / 1e4:0.0} ms");
                empty = 0;
#endif
            }
        }
        finally
        {
            Live = false;
            beat?.Dispose(); scaler?.Dispose(); maker?.Dispose(); pane?.Dispose();
        }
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
        try
        {
            using var speakers = new Speakers();
            foreach (var p in parts) p.Decoder.Seek((long)(from * AacEncoder.Rate) + p.Track.Skip);
            float limit = 1;
            void Fill(float* d, int n)
            {
                foreach (var p in parts) p.Decoder.Read(d, n, (float)Volume.GetValueOrDefault(p.Track.Name, 1) * Overall);
                Sound.Limit(d, n, Sound.Peak(d, n * 2), ref limit);
                float loud = Loudness;
                if (loud != 1) for (int i = 0; i < n * 2; i++) d[i] *= loud;
            }
            speakers.Write(Fill);
            if (!Same(mine)) return;
            Begin(mine, Clock.Now + speakers.Start());
            while (!closing && Same(mine)) { soundWake.WaitOne(10); speakers.Write(Fill); }
        }
        finally { foreach (var p in parts) p.Decoder.Dispose(); }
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
