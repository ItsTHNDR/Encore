using Encore.App;
using Encore.Core;
using Encore.Engine;

namespace Encore.UI;

/// <summary>What's going on right now, and the buttons for it.</summary>
sealed class HomePage(MainWindow window, ClipStore store) : ClipCanvas(window, store)
{
    /// <summary>What the length slider stops at, in minutes.</summary>
    static readonly double[] Stops = [0.25, 0.5, .. Enumerable.Range(1, 20).Select(i => (double)i)];

    object? shape;
    int moving;

    /// <summary>New numbers. Usually only the cards at the top have to be drawn again, not the clips.</summary>
    public void Fresh()
    {
        var s = Window.Link.Status;
        var now = (Window.Link.Alive, s.ReplayOn, s.Recording, s.Paused, s.MicOn, s.MicMuted, (s.Problem, s.MicProblem), (s.Saving > 0, s.ReplaySeconds > 0.5, s.App), (s.Update?.Version, s.Update?.Got, s.Update?.Ready, s.Update?.Problem));
        if (now.Equals(shape) && moving > 0) Invalidate(new Rectangle(0, 0, Width, moving));
        else { shape = now; Invalidate(); }
    }

    protected override void Draw(Graphics g)
    {
        var s = Window.Link.Status;
        var set = Window.Link.Settings;
        bool alive = Window.Link.Alive;
        int pad = S(30), w = Width - pad * 2, gap = S(16);
        int y = BeginScroll(g, ClientRectangle) + S(26);

        Write(g, "Home", Theme.Title, Theme.TextMain, new Rectangle(pad, y, S(300), S(34)));
        if (alive && s.App != "")
        {
            var text = $"Clips go to {s.App} right now";
            Write(g, text, Theme.Small, Theme.Text2, new Rectangle(pad + S(200), y + S(4), w - S(200), S(30)), Theme.Right);
        }
        y += S(50);

        if (!alive) y = Banner(g, y, pad, w, "Encore isn't running, so nothing is being recorded.", "Start it", Link.StartEngine);
        else if (s.Problem != null) y = Banner(g, y, pad, w, s.Problem, null, null);
        else if (s.MicProblem != null && s.MicOn) y = Banner(g, y, pad, w, s.MicProblem, "Settings", () => Window.Go(Page.Settings));
        else if (s.Update is { Version: { } v } u)
        {
            void Update() => Window.Link.Do("update");
            y = u.Ready ? Banner(g, y, pad, w, s.Recording ? $"Encore {v} is here and goes in when the recording ends." : $"Putting in Encore {v}, back in a moment.", null, null, Theme.Accent, Glyphs.Download, 1)
              : u.Got is { } got ? Banner(g, y, pad, w, $"Getting Encore {v}, {got:0%}", null, null, Theme.Accent, Glyphs.Download, got)
              : u.Problem == Updates.ByHand ? Banner(g, y, pad, w, $"Encore {v} is out. {u.Problem}.", "Open GitHub", () => Start(Updates.Page))
              : u.Problem != null ? Banner(g, y, pad, w, $"Encore {v}: {u.Problem}", "Try again", Update)
              : Banner(g, y, pad, w, $"Encore {v} is out. The replay starts over when it updates.", "Update", Update, Theme.Accent, Glyphs.Download);
        }

        int half = (w - gap) / 2, h = S(266);
        Replay(g, new Rectangle(pad, y, half, h), s, set, alive);
        Recorder(g, new Rectangle(pad + half + gap, y, w - half - gap, h), s, set, alive);
        y += h + gap;
        Mic(g, new Rectangle(pad, y, half, S(84)), s, set, alive);
        Shot(g, new Rectangle(pad + half + gap, y, w - half - gap, S(84)), set, alive);
        y += S(84) + S(28);
        moving = y;

        Write(g, "Latest clips", Theme.Heading, Theme.TextMain, new Rectangle(pad, y, S(300), S(28)));
        if (Store.Clips.Count > 0) Button(g, "all", new Rectangle(pad + w - S(90), y - S(2), S(90), S(32)), "See all", () => Window.Go(Page.Clips), Look.Quiet);
        y += S(40);
        if (Store.Clips.Count == 0)
        {
            var r = new Rectangle(pad, y, w, S(110));
            Card(g, r);
            var key = KeyCombo.For(set, Command.SaveReplay).ToString();
            Write(g, Store.Loaded ? "Nothing here yet" : "Looking for clips...", Theme.Strong, Theme.TextMain, new Rectangle(r.X, r.Y + S(32), r.Width, S(24)), Theme.Center);
            if (Store.Loaded) Write(g, key == "" ? "Save a replay and it shows up here." : $"Something cool happened? Press {key} and it shows up here.", Theme.Small, Theme.Text2, new Rectangle(r.X, r.Y + S(56), r.Width, S(22)), Theme.Center);
            y += r.Height;
        }
        else
        {
            int n = Math.Clamp((w + gap) / (S(212) + gap), 3, 6), cw = (w - gap * (n - 1)) / n, i = 0;
            foreach (var c in Store.Clips.Take(n)) { var r = new Rectangle(pad + i++ * (cw + gap), y, cw, CardHeight(cw)); if (Dirty(r)) ClipCard(g, r, c); }
            y += CardHeight(cw);
        }
        EndScroll(g, y + S(26));
    }

    int Banner(Graphics g, int y, int x, int w, string text, string? button, Action? click, Color? color = null, string glyph = Glyphs.Warning, double? done = null)
    {
        var r = new Rectangle(x, y, w, S(52));
        var c = color ?? Theme.Warning;
        Theme.Fill(g, Theme.Mix(Theme.Card, c, 0.13f), r, S(12));
        Glyph(g, glyph, c, new Rectangle(r.X + S(14), r.Y, S(24), r.Height));
        if (done is { } d)
        {
            var bar = new RectangleF(r.Right - S(180), r.Y + (r.Height - S(4)) / 2f, S(160), S(4));
            Theme.Fill(g, Theme.Track, bar, S(2));
            if (d > 0.02) Theme.Fill(g, c, bar with { Width = (float)(bar.Width * d) }, S(2));
        }
        Write(g, text, Theme.Body, Theme.TextMain, new Rectangle(r.X + S(50), r.Y, r.Width - S(190), r.Height));
        if (button != null) { int bw = ButtonWidth(button); Button(g, "banner", new Rectangle(r.Right - bw - S(10), r.Y + S(9), bw, S(34)), button, click!, Look.Primary); }
        return r.Bottom + S(16);
    }

    /// <summary>The colored square with an icon that every card starts with.</summary>
    void Badge(Graphics g, int x, int y, string glyph, Color c)
    {
        var r = new Rectangle(x, y, S(40), S(40));
        Theme.Fill(g, Theme.Mix(Theme.Card, c, 0.18f), r, S(11));
        Glyph(g, glyph, c, r);
    }

    void Replay(Graphics g, Rectangle r, EngineStatus s, AppSettings set, bool alive)
    {
        Card(g, r);
        int x = r.X + S(20), w = r.Width - S(40), y = r.Y + S(18);
        bool on = set.ReplayOn && alive;
        var length = RecordingEngine.Say(set.ReplayMinutes);
        Badge(g, x, y, Glyphs.Replay, on ? Theme.Accent : Theme.Text3);
        Write(g, "Instant Replay", Theme.Heading, Theme.TextMain, new Rectangle(x + S(54), y - S(1), w - S(110), S(24)));
        Write(g, on ? "Keeps what just happened" : "Off, nothing is being kept", Theme.Small, Theme.Text2, new Rectangle(x + S(54), y + S(21), w - S(110), S(20)));
        Toggle(g, "replay", new Rectangle(x, y, w, S(40)), set.ReplayOn, v => Window.Link.Do("replay", v), alive);

        // No timer or bar: it slides along, and a save gets the last minutes whenever it happens
        y += S(60);
        double have = on ? s.ReplaySeconds : 0, want = set.ReplayMinutes * 60;
        int bw = WidthOf(length, Theme.Big), room = w - bw - S(10);
        Write(g, length, Theme.Big, on ? Theme.TextMain : Theme.Text3, new Rectangle(x, y, bw + S(8), S(40)));
        var note = on ? "up to the moment you save" : "";
        if (WidthOf(note, Theme.Body) <= room) Write(g, note, Theme.Body, Theme.Text2, new Rectangle(x + bw + S(10), y + S(8), room, S(30)));

        y += S(44);
        int at = Array.FindLastIndex(Stops, v => v <= set.ReplayMinutes + 0.01);
        Slider(g, "minutes", new Rectangle(x - S(8), y, w + S(16), S(28)), Math.Max(0, at) / (double)(Stops.Length - 1),
            v => { var m = Stops[(int)Math.Round(v * (Stops.Length - 1))]; if (m != Window.Link.Settings.ReplayMinutes) Window.Link.Set(a => a.ReplayMinutes = m); });
        if (on && have > 8) Write(g, Takes(s, want / have), Theme.Small, Theme.Text3, new Rectangle(x, y + S(30), w, S(20)));

        int by = r.Bottom - S(20) - S(38);
        var label = s.Saving > 0 ? "Saving..." : $"Save the last {length}";
        int sw = Math.Max(S(170), ButtonWidth(label, "x"));
        Button(g, "save", new Rectangle(x, by, sw, S(38)), label, () => Window.Link.Do("save"), Look.Primary, Glyphs.Save, on && have > 0.5);
        KeyCaps(g, KeyCombo.For(set, Command.SaveReplay).ToString(), x + w, by + S(7), S(24), right: true, room: w - sw - S(10));
    }

    /// <summary>What it takes once it's full, going by the last minutes. Rounded, so it doesn't change all the time.</summary>
    static string Takes(EngineStatus s, double more)
    {
        static string Round(double b) => b < 1e8 ? $"{Math.Max(1, Math.Round(b / 1e7)) * 10} MB" : b < 9.75e8 ? $"{Math.Round(b / 5e7) * 50} MB" : $"{b / 1e9:0.0} GB";
        double all = (s.MemoryBytes + s.DiskBytes) * more, memory = s.MemoryLimit > 0 ? Math.Min(all, s.MemoryLimit) : all;
        return $"About {Round(memory)} of memory" + (all - memory > 5e7 ? $" and {Round(all - memory)} on disk" : "");
    }

    void Recorder(Graphics g, Rectangle r, EngineStatus s, AppSettings set, bool alive)
    {
        Card(g, r);
        int x = r.X + S(20), w = r.Width - S(40), y = r.Y + S(18);
        bool on = s.Recording && alive;
        Badge(g, x, y, Glyphs.Video, on ? s.Paused ? Theme.Warning : Theme.Red : Theme.Red);
        Write(g, "Recorder", Theme.Heading, Theme.TextMain, new Rectangle(x + S(54), y - S(1), w - S(60), S(24)));
        Write(g, !on ? "Records from when you start until you stop" : s.Paused ? "Paused, nothing is being recorded" : "Recording", Theme.Small, on && !s.Paused ? Theme.Red : Theme.Text2, new Rectangle(x + S(54), y + S(21), w - S(60), S(20)));

        y += S(60);
        var time = Length(Math.Floor(on ? s.RecordedSeconds : 0));
        int bw = WidthOf(time, Theme.Big);
        Write(g, time, Theme.Big, !on ? Theme.Text3 : s.Paused ? Theme.Warning : Theme.TextMain, new Rectangle(x, y, bw + S(8), S(40)));
        if (on) Write(g, Bytes(s.RecordedBytes), Theme.Body, Theme.Text2, new Rectangle(x + bw + S(12), y + S(8), w / 2, S(30)));
        y += S(52);
        Paragraph(g, "Pause cuts that part out of the video. It never touches Instant Replay, and a crash or power cut won't lose what's recorded so far.", Theme.Small, Theme.Text2, x, y, w);

        int by = r.Bottom - S(20) - S(38);
        string start = on ? "Stop and save" : "Start recording", pause = s.Paused ? "Resume" : "Pause";
        int sw = Math.Max(S(150), ButtonWidth(start, "x")), pw = on ? ButtonWidth(pause, "x") + S(10) : 0;
        Button(g, "record", new Rectangle(x, by, sw, S(38)), start, () => Window.Link.Do("record"), on ? Look.Normal : Look.Red, on ? Glyphs.Stop : Glyphs.Record, alive, tint: on ? Theme.Red : null);
        if (on) Button(g, "pause", new Rectangle(x + sw + S(10), by, pw - S(10), S(38)), pause, () => Window.Link.Do("pause"), Look.Normal, s.Paused ? Glyphs.Play : Glyphs.Pause,
            tip: KeyCombo.For(set, Command.Pause) is { Empty: false } k ? $"{pause}: {k}" : null);
        KeyCaps(g, KeyCombo.For(set, on && s.Paused ? Command.Pause : Command.Record).ToString(), x + w, by + S(7), S(24), right: true, room: w - sw - pw - S(10));
    }

    void Mic(Graphics g, Rectangle r, EngineStatus s, AppSettings set, bool alive)
    {
        Card(g, r);
        int x = r.X + S(20), y = r.Y + (r.Height - S(40)) / 2;
        bool on = s.MicOn && alive, muted = s.MicMuted;
        Badge(g, x, y, muted || !on ? Glyphs.MicOff : Glyphs.Mic, !on ? Theme.Text3 : muted ? Theme.Red : Theme.Good);
        int bw = Math.Max(S(84), ButtonWidth(muted ? "Unmute" : "Mute")), kw = 0;
        var key = KeyCombo.For(set, Command.MuteMic).ToString();
        if (on && key != "" && r.Width > S(400)) kw = KeyCaps(g, key, r.Right - S(20) - bw - S(12), r.Y + (r.Height - S(24)) / 2, S(24), right: true) + S(12);
        int tw = r.Width - S(74) - S(20) - bw - kw - S(16);
        Write(g, "Microphone", Theme.Strong, Theme.TextMain, new Rectangle(x + S(54), y - S(1), tw, S(22)));
        Write(g, !on ? "Off" : muted ? "Muted" : s.MicName ?? "", Theme.Small, muted && on ? Theme.Red : Theme.Text2, new Rectangle(x + S(54), y + S(18), tw, S(19)));
        if (on && !muted)
        {
            Theme.Fill(g, Theme.Track, new RectangleF(x + S(54), y + S(39), tw, S(4)), S(2));
            float l = Level(s.MicLevel);
            if (l > 0.01f) Theme.Fill(g, l > 0.92f ? Theme.Warning : Theme.Good, new RectangleF(x + S(54), y + S(39), Math.Max(S(4), tw * l), S(4)), S(2));
        }
        if (on) Button(g, "mute", new Rectangle(r.Right - S(20) - bw, r.Y + (r.Height - S(36)) / 2, bw, S(36)), muted ? "Unmute" : "Mute", () => Window.Link.Do("mute", !muted));
        else if (alive) Button(g, "mic-on", new Rectangle(r.Right - S(20) - bw, r.Y + (r.Height - S(36)) / 2, bw, S(36)), "Turn on", () => Window.Link.Set(a => a.Mic = true));
    }

    /// <summary>Loudness the way ears hear it: -50 dB is empty, 0 dB is full.</summary>
    public static float Level(float peak) => peak <= 0 ? 0 : Math.Clamp((float)(1 + 20 * Math.Log10(peak) / 50), 0, 1);

    void Shot(Graphics g, Rectangle r, AppSettings set, bool alive)
    {
        Card(g, r);
        int x = r.X + S(20), y = r.Y + (r.Height - S(40)) / 2, bw = S(84);
        Badge(g, x, y, Glyphs.Camera, Theme.Accent);
        var key = KeyCombo.For(set, Command.Screenshot).ToString();
        int kw = key == "" || r.Width <= S(400) ? 0 : KeyCaps(g, key, r.Right - S(20) - bw - S(12), r.Y + (r.Height - S(24)) / 2, S(24), right: true) + S(12);
        int tw = r.Width - S(74) - S(20) - bw - kw - S(6);
        Write(g, "Screenshot", Theme.Strong, Theme.TextMain, new Rectangle(x + S(54), y + S(1), tw, S(22)));
        Write(g, "The monitor your mouse is on", Theme.Small, Theme.Text2, new Rectangle(x + S(54), y + S(20), tw, S(19)));
        Button(g, "shot", new Rectangle(r.Right - S(20) - bw, r.Y + (r.Height - S(36)) / 2, bw, S(36)), "Take", TakeShot, enabled: alive);
    }

    /// <summary>A screenshot without this window in it.</summary>
    async void TakeShot()
    {
        Interop.Win32.SetWindowDisplayAffinity(Window.Handle, 0x11);
        await Task.Delay(120);
        Window.Link.Do("shot");
        await Task.Delay(700);
        Interop.Win32.SetWindowDisplayAffinity(Window.Handle, 0);
    }
}
