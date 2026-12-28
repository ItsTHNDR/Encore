using System.Diagnostics;
using System.Globalization;
using Encore.App;
using Encore.Audio;
using Encore.Capture;
using Encore.Core;
using Encore.Edit;
using Encore.Interop;

namespace Encore.UI;

/// <summary>Everything that can be chosen. Changes count right away, there's no save button.</summary>
sealed partial class SettingsPage : Canvas
{
    readonly MainWindow window;
    List<MonitorInfo> monitors = [];
    List<AudioDevice> mics = [];
    string? defaultMic;
    bool apart, blocked, hevcPlays = true;

    readonly MicTest test = new();
#if SELFTEST
    public MicTest Mic => test;
#endif
    readonly System.Windows.Forms.Timer ticking = new() { Interval = 40 };
    Rectangle testing;

    /// <summary>The mic's level is on screen.</summary>
    public bool Listening { get; private set; }

    public SettingsPage(MainWindow w)
    {
        window = w;
        apart = Apart(w.Link.Settings);
        ticking.Tick += (_, _) =>
        {
            if (!test.Recording && !test.Playing) ticking.Stop();
            Invalidate(testing);
        };
        meter.Tick += (_, _) => { if (Visible) Measure(); else Watch(false); };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) { test.Dispose(); Watch(false); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { test.Dispose(); ticking.Dispose(); meter.Dispose(); scene?.Dispose(); numbers?.Dispose(); if (!reading) sensors.Dispose(); }
        base.Dispose(disposing);
    }

    static bool Apart(AppSettings s) => (s.ReplayFolder ?? s.RecordingFolder ?? s.ScreenshotFolder) != null;

    /// <summary>What's plugged in may have changed since last time.</summary>
    public async void Look()
    {
        apart |= Apart(window.Link.Settings);
        blocked = Autostart.BlockedByWindows;
        try
        {
            (monitors, mics, defaultMic, hevcPlays) = await Task.Run(() => (Monitors.All(), Wasapi.Microphones(), Wasapi.DefaultMicrophone()?.Name, VideoDecoder.HevcWorks));
        }
        catch (NativeError e) { Log.Error("Looking for microphones", e); }
        if (!IsDisposed) Invalidate();
    }

    // ---- layout ----

    int x, width, y, top;
    Rectangle card;

    void Section(Graphics g, string title, int rows, int height)
    {
        Write(g, title, Theme.Heading, Theme.TextMain, new Rectangle(x, y, width, S(28)));
        y += S(36);
        card = new Rectangle(x, y, width, height);
        Card(g, card);
        top = y;
    }

    const int RowHeight = 62;

    /// <summary>One line: what it is on the left, room for the control on the right.</summary>
    Rectangle Row(Graphics g, string name, string about, int control, Color? tint = null, int indent = 0)
    {
        var r = new Rectangle(x + S(20), y, width - S(40), S(RowHeight));
        if (y > top) { using var line = new Pen(Theme.Line); g.DrawLine(line, r.X, y, r.Right, y); }
        r.X += indent; r.Width -= indent;
        int tw = r.Width - control - S(16);
        if (about == "") Write(g, name, Theme.Strong, Theme.TextMain, new Rectangle(r.X, r.Y, tw, r.Height));
        else
        {
            Write(g, name, Theme.Strong, Theme.TextMain, new Rectangle(r.X, r.Y + S(10), tw, S(22)));
            Write(g, about, Theme.Small, tint ?? Theme.Text2, new Rectangle(r.X, r.Y + S(31), tw, S(20)));
        }
        y += S(RowHeight);
        return new Rectangle(r.Right - control, r.Y + (r.Height - S(36)) / 2, control, S(36));
    }

    void Switch(Graphics g, string id, string name, string about, bool on, Action<AppSettings, bool> set, Color? tint = null) =>
        Toggle(g, id, Row(g, name, about, S(60), tint), on, v => window.Link.Set(s => set(s, v)));

    protected override void Draw(Graphics g)
    {
        var s = window.Link.Settings;
        x = S(30); width = Math.Min(Width - x * 2, S(860));
        y = BeginScroll(g, ClientRectangle) + S(26);
        Write(g, "Settings", Theme.Title, Theme.TextMain, new Rectangle(x, y, S(300), S(34)));
        y += S(52);

        var main = monitors.FirstOrDefault(m => m.Primary);
        Section(g, main == null ? "Main monitor" : $"Main monitor: {main.Name}, {main.DesktopWidth}x{main.DesktopHeight}, {main.Hz} Hz", 0, S(RowHeight) * 4);
        Video(g, "main", s.Main, main, a => a.Main);
        y += S(28);

        var others = monitors.Where(m => !m.Primary).ToList();
        bool filmed = s.OtherMonitors || others.Count > 0;   // the second monitor's own key records it even if it's not in the replays
        Section(g, "Other monitors", 0, S(RowHeight) * ((s.OtherMonitors ? 2 : 1) + (filmed ? 4 : 0)));
        Switch(g, "others", "Record my other monitors too", others.Count == 0 && monitors.Count > 0 ? "No other monitor is connected right now" : "Each one gets its own video file. Needs more memory and graphics power", s.OtherMonitors, (a, v) => a.OtherMonitors = v);
        if (s.OtherMonitors) Switch(g, "one-key", others.Count > 1 ? "One key for all monitors" : "One key for both monitors", s.OneKey ? "The normal keys save and record all of them at once" : "The normal keys only do the main monitor. The second one has its own, see Keybinds", s.OneKey, (a, v) => a.OneKey = v);
        if (filmed) Video(g, "other", s.Others, others.FirstOrDefault(), a => a.Others);
        y += S(28);

        Section(g, "Sound", 0, S(RowHeight) * (s.Mic ? 6 : 2));
        Switch(g, "mic", "Microphone", "On a track of its own, so it can be muted or turned up later", s.Mic, (a, v) => a.Mic = v);
        if (s.Mic)
        {
            var name = s.MicId == null ? $"Windows' default{(defaultMic != null ? $" ({defaultMic})" : "")}" : mics.FirstOrDefault(m => m.Id == s.MicId)?.Name ?? "Not plugged in";
            var problem = window.Link.Status.MicProblem;
            Choice(g, "mic-which", Row(g, "Which one", problem ?? "Follows along when you plug in another one", S(320), problem != null ? Theme.Warning : null), name, () =>
                mics.Select(m => (m.Name, s.MicId == m.Id, (Action)(() => Use(m.Id)))).Prepend(($"Windows' default{(defaultMic != null ? $" ({defaultMic})" : "")}", s.MicId == null, () => Use(null))));
            void Use(string? id) { test.Dispose(); window.Link.Set(a => a.MicId = id); }
            var r = Row(g, "Mic volume", "How loud you are in clips. The bar below should stay out of the yellow", S(320));
            Slider(g, "mic-volume", new Rectangle(r.X, r.Y - S(4), S(262), S(28)), s.MicVolume / 3, v => { var m = Math.Round(v * 30) / 10; window.Link.Set(a => a.MicVolume = Math.Abs(m - 1) < 0.11 ? 1 : m); }, mark: 1 / 3.0);
            Write(g, $"{s.MicVolume * 100:0}%", Theme.SmallStrong, Theme.TextMain, new Rectangle(r.Right - S(56), r.Y - S(4), S(56), S(28)), Theme.Right);
            float l = window.Link.Status.MicMuted ? 0 : HomePage.Level(window.Link.Status.MicLevel);
            var bar = new RectangleF(r.X + S(8), r.Bottom - S(8), S(246), S(4));
            Theme.Fill(g, Theme.Track, bar, S(2));
            if (l > 0.01f) Theme.Fill(g, l > 0.92f ? Theme.Warning : Theme.Good, bar with { Width = Math.Max(S(4), bar.Width * l) }, S(2));
            Listening = ScrollView.IntersectsWith(Rectangle.Round(bar));
            Switch(g, "clean", "Noise suppression", "Takes out fans and hiss, and key clicks while you're not talking", s.CleanMic, (a, v) => a.CleanMic = v);
            Test(g, s);
        }
        else Listening = false;
        Switch(g, "discord", "Record Discord", "Your friends get a track of their own, so you can turn them down or off in a clip later", s.Discord, (a, v) => a.Discord = v);
        y += S(28);

        Section(g, "Keyboard and mouse", 0, S(RowHeight) * (s.Overlay ? 2 : 1));
        Switch(g, "overlay", "Show what I press in clips of games", "Keys and mouse buttons, drawn on the clip. Encore only listens to them while a game is in front", s.Overlay, (a, v) => a.Overlay = v);
        if (s.Overlay)
        {
            string[] corners = ["Top left", "Top right", "Bottom left", "Bottom right"];
            int cw = SegmentsWidth(corners);
            Segments(g, "corner", Row(g, "Where", "Move it or take it off later in the editor", cw), corners, (int)s.OverlayCorner, i => window.Link.Set(a => a.OverlayCorner = (Media.Corner)i));
        }
        y += S(28);

        Performance(g, s);
        y += S(28);

        Section(g, "Where clips go", 0, S(RowHeight) * (apart ? 5 : 2));
        var seg = new[] { "All together", "Separate" };
        int sw = SegmentsWidth(seg);
        Segments(g, "apart", Row(g, "Replays, recordings and screenshots", "Sorted into a folder for each game or app either way", sw), seg, apart ? 1 : 0, i =>
        {
            apart = i == 1;
            if (!apart) window.Link.Set(a => { KeepOld(a, a.ReplayFolder); KeepOld(a, a.RecordingFolder); KeepOld(a, a.ScreenshotFolder); a.ReplayFolder = a.RecordingFolder = a.ScreenshotFolder = null; });
            Invalidate();
        });
        Place(g, "folder", apart ? "Main folder" : "Folder", s.Folder, null, a => a.Folder, (a, f) => a.Folder = f ?? AppSettings.DefaultFolder);
        if (apart)
        {
            Place(g, "place-replays", "Instant Replay", s.ReplayFolder, s.Folder, a => a.ReplayFolder, (a, f) => a.ReplayFolder = f);
            Place(g, "place-recordings", "Recorder", s.RecordingFolder, s.Folder, a => a.RecordingFolder, (a, f) => a.RecordingFolder = f);
            Place(g, "place-shots", "Screenshots", s.ScreenshotFolder, s.Folder, a => a.ScreenshotFolder, (a, f) => a.ScreenshotFolder = f);
        }
        y += S(28);

        Section(g, "Encore", 0, S(RowHeight) * (s.Updates ? 7 : 6));
        Switch(g, "startup", "Start with Windows", blocked && s.StartWithWindows ? "Turned off in Task Manager under \"Startup apps\", which wins over this" : "So Instant Replay is always there without thinking about it", s.StartWithWindows, (a, v) => a.StartWithWindows = v, blocked && s.StartWithWindows ? Theme.Warning : null);
        Switch(g, "popups", "Popups", "The little card at the top right. It's never in your clips", s.Popups, (a, v) => a.Popups = v);
        Switch(g, "sounds", "Sounds", "A quiet blip when something is saved", s.Sounds, (a, v) => a.Sounds = v);
        Switch(g, "cursor", "Show the mouse pointer in clips", "Games that hide it stay hidden", s.Cursor, (a, v) => a.Cursor = v);
        Updating(g, s);
        if (s.Updates) Switch(g, "auto-update", "Auto Update", "Puts a new version in by itself when Encore starts, then restarts", s.AutoUpdate, (a, v) => a.AutoUpdate = v);
        var sr = Row(g, "Look", s.Theme, S(36) * Themes.All.Length);
        for (int i = 0; i < Themes.All.Length; i++)
        {
            var p = Themes.All[i];
            var c = new Rectangle(sr.X + i * S(36) + S(4), sr.Y + S(4), S(28), S(28));
            bool me = Theme.Current == p;
            using (var b = new SolidBrush(Theme.Hex(p.Card))) g.FillEllipse(b, c);
            using (var b = new SolidBrush(Theme.Hex(p.Accent))) g.FillPie(b, c.X, c.Y, c.Width, c.Height, 45, 180);
            using (var pen = new Pen(me ? Theme.TextMain : Theme.Mix(Theme.Text3, Theme.Card, Hot("look" + i) ? 0f : 0.5f), me ? S(2) : 1)) g.DrawEllipse(pen, c);
            Hit("look" + i, Rectangle.Inflate(c, S(3), S(3)), () => window.Link.Set(a => a.Theme = p.Name), p.Name);
        }
        y += S(28);

        Section(g, "More from ItsTHNDR", 0, S(RowHeight) * MoreApp.All.Length);
        foreach (var app in MoreApp.All)
        {
            int size = S(36), at = y + (S(RowHeight) - size) / 2, get = ButtonWidth("Get");
            var mr = Row(g, app.Name, app.About, get, indent: size + S(14));
            g.DrawImage(app.Icon(size), new Rectangle(x + S(20), at, size, size));
            Button(g, "more-" + app.Name, new Rectangle(mr.X, mr.Y + S(1), get, S(34)), "Get", () => ClipCanvas.Start(app.Page), tip: "Opens its GitHub page");
        }
        y += S(24);

        Write(g, $"Encore {Updates.Current} ({Program.Card})", Theme.Small, Theme.Text3, new Rectangle(x, y, S(200), S(34)));
        int bx = x + width;
        Button(g, "quit", new Rectangle(bx -= ButtonWidth("Quit Encore"), y, ButtonWidth("Quit Encore"), S(34)), "Quit Encore", () => Ask("Quit Encore?", "Instant Replay stops until you start Encore again.", ("Cancel", Encore.UI.Look.Normal, null), ("Quit", Encore.UI.Look.Red, window.Quit)), Encore.UI.Look.Quiet, enabled: window.Link.Alive);
        Button(g, "log", new Rectangle(bx -= ButtonWidth("Open the log") + S(6), y, ButtonWidth("Open the log"), S(34)), "Open the log", () => ClipCanvas.Start(Paths.LogFile), Encore.UI.Look.Quiet);
        EndScroll(g, y + S(60));
    }

    /// <summary>Five seconds of the mic, played back right away. With and without the noise to compare.</summary>
    void Test(Graphics g, AppSettings s)
    {
        test.Volume = (float)s.MicVolume;
        void Do(Action a) { a(); ticking.Start(); Invalidate(); }
        void Record() => Do(() => test.Record(s.MicId, () => window.Link.Settings.CleanMic));
        int start = ButtonWidth("Start", Glyphs.Mic), stop = ButtonWidth("Stop", Glyphs.Stop), without = ButtonWidth("Without", Glyphs.Play), with = ButtonWidth("With", Glyphs.Play), again = S(36), gap = S(6), level = S(150);
        var about = test switch
        {
            { Problem: { } p } => p,
            { Recording: true } => $"Say something... {Math.Ceiling(MicTest.Seconds * (1 - test.Part)):0}",
            { Playing: true } => test.Cleaned ? "This is with noise suppression" : "This is without noise suppression",
            { Ready: true } => "Compare how you sound with and without noise suppression",
            _ => $"Talk for {MicTest.Seconds} seconds, then hear how you sound in clips. It's never saved",
        };
        testing = new Rectangle(x, y, width, S(RowHeight));
        var r = Row(g, "Mic test", about, test.Recording ? level + S(16) + stop : test.Ready ? without + with + again + gap * 2 : start, test.Problem != null ? Theme.Warning : test.Recording || test.Playing ? Theme.Accent : null);
        r = new Rectangle(r.X, r.Y + S(1), r.Width, S(34));
        if (test.Recording)
        {
            float l = HomePage.Level(test.Level);
            var bar = new RectangleF(r.X, r.Y + r.Height / 2 - S(3), level, S(6));
            Theme.Fill(g, Theme.Track, bar, S(3));
            if (l > 0.01f) Theme.Fill(g, l > 0.92f ? Theme.Warning : Theme.Good, bar with { Width = Math.Max(S(6), level * l) }, S(3));
            Button(g, "mic-stop", new Rectangle(r.Right - stop, r.Y, stop, r.Height), "Stop", () => Do(test.Stop), glyph: Glyphs.Stop);
        }
        else if (test.Ready)
        {
            void Version(string id, string name, bool cleaned, int at, int w)
            {
                bool me = test.Playing && test.Cleaned == cleaned;
                Button(g, id, new Rectangle(at, r.Y, w, r.Height), name, () => Do(() => { if (me) test.Stop(); else test.Play(cleaned); }), me ? Encore.UI.Look.Primary : Encore.UI.Look.Normal, me ? Glyphs.Stop : Glyphs.Play);
            }
            Version("mic-without", "Without", false, r.X, without);
            Version("mic-with", "With", true, r.X + without + gap, with);
            Button(g, "mic-again", new Rectangle(r.Right - again, r.Y, again, r.Height), "", Record, Encore.UI.Look.Quiet, Glyphs.Refresh, tip: "Record again");
        }
        else Button(g, "mic-test", new Rectangle(r.X, r.Y, start, r.Height), "Start", Record, glyph: Glyphs.Mic);
    }

    string updates = "";
    /// <summary>What it says about updates isn't true anymore.</summary>
    public bool UpdateChanged => updates != AboutUpdates();

    string AboutUpdates()
    {
        if (!window.Link.Alive || window.Link.Status.Update is not { } u) return "Looks on GitHub when Encore starts, and once a day";
        if (u.Waits) return $"Encore {u.Version} is here and goes in when you're done playing";
        if (u.Ready) return $"Encore {u.Version} is here and goes in when nothing is being recorded";
        if (u.Got is { } got) return $"Getting Encore {u.Version}, {got:0%}";
        if (u.Looking) return "Looking...";
        if (u.Problem != null) return u.Problem;
        if (u.Version != null) return $"Encore {u.Version} is out";
        if (u.Checked?.ToLocalTime() is not { } t) return "Looks on GitHub when Encore starts, and once a day";
        var day = ClipCanvas.Day(t);
        return $"You have the newest one. Last looked {(day is "Today" or "Yesterday" ? day.ToLowerInvariant() : "on " + day)} at {t.ToString("h:mm tt", CultureInfo.InvariantCulture)}";
    }

    void Updating(Graphics g, AppSettings s)
    {
        updates = AboutUpdates();
        var u = window.Link.Alive ? window.Link.Status.Update : null;
        bool newer = u?.Version != null, hand = newer && u!.Problem == Updates.ByHand;
        var what = hand ? "Open GitHub" : newer ? "Update" : "Look now";
        int bw = ButtonWidth(what);
        var r = Row(g, "Look for updates", updates, bw + S(76), u is { Problem: not null, Looking: false, Got: null } ? Theme.Warning : null);
        Button(g, "look", new Rectangle(r.X, r.Y + S(1), bw, S(34)), what, () => { if (hand) ClipCanvas.Start(Updates.Page); else window.Link.Do(newer ? "update" : "look"); }, newer ? Encore.UI.Look.Primary : Encore.UI.Look.Normal, enabled: u is { Looking: false, Got: null });
        Toggle(g, "updates", r, s.Updates, v => window.Link.Set(a => a.Updates = v));
    }

    static readonly Quality[] Qualities = Enum.GetValues<Quality>();
    static readonly (int Height, string Name)[] Sizes = [(0, ""), (1440, "1440p"), (1080, "1080p"), (720, "720p")];

    void Video(Graphics g, string id, VideoChoice v, MonitorInfo? m, Func<AppSettings, VideoChoice> pick)
    {
        int mw = m?.DesktopWidth ?? 1920, mh = m?.DesktopHeight ?? 1080, side = Math.Min(mw, mh);
        var cfg = v.With(true).For(mw, mh);
        void Set(Action<VideoChoice> change) => window.Link.Set(a => change(pick(a)));

        var names = Qualities.Select(q => q.ToString()).ToArray();
        Segments(g, id + "-quality", Row(g, "Quality", $"Up to {Math.Round(cfg.MaxKbps * 60 / 8000.0 / 10) * 10:0} MB a minute in wild scenes, a lot less in calm ones", SegmentsWidth(names)), names, (int)v.Quality, i => Set(c => c.Quality = (Quality)i));

        int[] rates = [.. new[] { 30, 60, 120 }.Where(f => f <= Math.Max(60, m?.Hz ?? 60))];
        var fps = rates.Select(f => f.ToString()).ToArray();
        Segments(g, id + "-fps", Row(g, "Frames per second", v.Fps > 60 ? "Smoother, but twice the work and bigger files" : v.Fps < 60 ? "Half the work and smaller files, but less smooth" : "Smooth, and what most videos use", SegmentsWidth(fps)), fps, Array.FindLastIndex(rates, f => f <= Math.Max(30, v.Fps)), i => Set(c => c.Fps = rates[i]));

        var sizes = Sizes.Where(z => z.Height < side).ToArray();
        string Name(int h) => h == 0 ? $"Same as the monitor ({side}p)" : h + "p";
        var now = v.MaxHeight > 0 && v.MaxHeight < side ? v.MaxHeight : 0;
        Choice(g, id + "-size", Row(g, "Size", $"Clips are {cfg.Width}x{cfg.Height}", S(230)), Name(now), () => sizes.Select(z => (Name(z.Height), z.Height == now, (Action)(() => Set(c => c.MaxHeight = z.Height)))));

        Segments(g, id + "-format", Row(g, "Format", !v.Hevc ? "Plays everywhere, Discord included" : hevcPlays ? "Smaller files, but not every app or website plays them" : "Windows needs its HEVC extension from the Store to play these", SegmentsWidth(["H.264", "HEVC"]), v.Hevc && !hevcPlays ? Theme.Warning : null), ["H.264", "HEVC"], v.Hevc ? 1 : 0, i => Set(c => c.Hevc = i == 1));
    }

    // ---- folders ----

    /// <summary>A folder that isn't used anymore, but clips may still be in there.</summary>
    static void KeepOld(AppSettings a, string? folder) { if (folder != null && Directory.Exists(folder)) a.OldFolders.Add(folder); }

    void Place(Graphics g, string id, string name, string? folder, string? otherwise, Func<AppSettings, string?> get, Action<AppSettings, string?> set)
    {
        int change = ButtonWidth("Change"), control = change + S(42) + (otherwise != null && folder != null ? S(42) : 0);
        var free = Room(folder ?? otherwise!);
        var r = Row(g, name, folder == null ? $"Same as the main folder" : folder + (free == "" ? "" : $"  ({free} free)"), control);
        Button(g, id, new Rectangle(r.Right - change, r.Y, change, r.Height), "Change", () => Pick(folder ?? otherwise!, f => window.Link.Set(a => { KeepOld(a, get(a)); set(a, f); })));
        Button(g, id + "-open", new Rectangle(r.Right - change - S(42), r.Y, S(36), r.Height), "", () => { try { Directory.CreateDirectory(folder ?? otherwise!); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Process.Start("explorer.exe", $"\"{folder ?? otherwise}\"")?.Dispose(); }, Encore.UI.Look.Quiet, Glyphs.Folder, tip: "Open this folder");
        if (otherwise != null && folder != null) Button(g, id + "-same", new Rectangle(r.X, r.Y, S(36), r.Height), "", () => window.Link.Set(a => { KeepOld(a, get(a)); set(a, null); }), Encore.UI.Look.Quiet, Glyphs.Close, tip: "Use the main folder");
    }

    readonly Dictionary<string, (string Text, long At)> room = [];
    string Room(string folder)
    {
        if (room.TryGetValue(folder, out var r) && Clock.Now - r.At < 10 * Clock.Second) return r.Text;
        string t = "";
        try { t = ClipCanvas.Bytes(new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace); } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        room[folder] = (t, Clock.Now);
        return t;
    }

    void Pick(string start, Action<string> use)
    {
        while (start.Length > 3 && !Directory.Exists(start)) start = Path.GetDirectoryName(start) ?? "";
        using var d = new FolderBrowserDialog { InitialDirectory = start, UseDescriptionForTitle = true, Description = "Where should clips go?" };
        if (d.ShowDialog(window) != DialogResult.OK) return;
        // Better to find out now than when a clip is saved
        try { var test = Path.Combine(d.SelectedPath, $"encore-{Environment.ProcessId}.tmp"); File.WriteAllText(test, ""); File.Delete(test); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Say("Windows doesn't let Encore write in that folder"); return; }
        use(d.SelectedPath);
    }
}
