using System.Runtime.InteropServices;
using System.Text.Json;
using Encore.App;
using Encore.Core;
using Encore.Engine;
using Encore.Interop;
using static Encore.Interop.Win32;

namespace Encore.UI;

public enum Page { Home, Clips, Keys, Settings }

/// <summary>
/// The window. It's a process of its own next to the part that records, so closing it (or it going wrong) never
/// touches Instant Replay.
/// </summary>
public sealed class MainWindow : Form
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>What's remembered from last time.</summary>
    sealed class Memory
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
        public double Loudness { get; set; } = 1;
        /// <summary>The clips page leaves out the ones with a star.</summary>
        public bool HideFavorites { get; set; }
        /// <summary>Was told once that Encore goes on without the window.</summary>
        public bool KnowsTray { get; set; }
    }

    /// <summary>Comes up behind whatever is being used (for tests).</summary>
    public bool Quietly { get; init; }
    protected override bool ShowWithoutActivation => Quietly;

    static string MemoryFile => Path.Combine(Paths.Data, "window.json");

    public Link Link { get; }
    public ClipStore Store { get; }
    readonly Sidebar side;
    readonly Dictionary<Page, Canvas> pages;
    readonly Memory memory;
    Canvas shown;
    public Page Current { get; private set; }
    /// <summary>The page that's in front.</summary>
    public Canvas Front => shown;
    public bool InClip => shown is EditorPage;
    /// <summary>How loud clips play in here.</summary>
    public double Loudness { get => memory.Loudness; set => memory.Loudness = value; }
    public bool HideFavorites { get => memory.HideFavorites; set { memory.HideFavorites = value; Remember(memory); } }

    /// <summary>Opens the window, or brings up the one that's already open.</summary>
    public static int Run()
    {
        Log.Role("window");
        using var only = new Mutex(false, Ipc.Name("Window"));
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, Ipc.Name("ShowWindow"));
        using var close = new EventWaitHandle(false, EventResetMode.AutoReset, Ipc.Name("CloseWindow"));
        if (!Ipc.Take(only, 0)) { AllowSetForegroundWindow(-1); show.Set(); return 0; }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("Window", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Window crash: {e.ExceptionObject}");
        ApplicationConfiguration.Initialize();
        Theme.Apply(Themes.ByName(AppSettings.Load().Theme));
#if SELFTEST
        using var w = new MainWindow { Quietly = Paths.Quiet };
#else
        using var w = new MainWindow();
#endif
        using var seen = new EventWaitHandle(false, EventResetMode.ManualReset, Ipc.Name("WindowSeen"));
        w.seen = seen;
        _ = w.Handle;
        RegisteredWaitHandle On(WaitHandle told, Action act) => ThreadPool.RegisterWaitForSingleObject(told, (_, _) => { try { w.BeginInvoke(act); } catch (InvalidOperationException) { } }, null, -1, false);
        RegisteredWaitHandle showing = On(show, w.ComeUp), closing = On(close, w.End);
        w.Shown += async (_, _) =>
        {
            w.ComeUp();
            ClipCanvas.SweepCopies();
            await w.Link.Start();
            _ = Task.Run(OwnFile.LoadAll);
            if (w.Link.Settings.Updates && w.Link.Status.Update is { Looking: false } u && !(DateTime.UtcNow - u.Checked < TimeSpan.FromHours(1))) w.Link.Do("look");
        };
        Application.Run(w);
        showing.Unregister(null);
        closing.Unregister(null);
        return 0;
    }

    public MainWindow()
    {
        Text = "Encore";
        Icon = Logo.Icon();
        BackColor = Theme.Window;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        memory = Remember();
        Link = new Link();
        Store = new ClipStore(this, Link.Settings);
        side = new Sidebar(this);
        pages = new() { [Page.Home] = new HomePage(this, Store), [Page.Clips] = new ClipsPage(this, Store), [Page.Keys] = new KeysPage(this), [Page.Settings] = new SettingsPage(this) };
        foreach (var p in pages.Values) { p.Visible = false; Controls.Add(p); }
        Controls.Add(side);
        shown = pages[Page.Home];
        rest.Tick += (_, _) => { if (shown is not EditorPage { Busy: true } and not EditorPage { Edited: true } && !pages.Values.Any(p => p is ClipCanvas { Busy: true })) End(); };
        Link.Changed += Fresh;
        Link.SettingsChanged += SettingsChanged;
        Store.Changed += () => shown.Invalidate();
        Go(Page.Home);
    }

    static Memory Remember()
    {
        try { return JsonSerializer.Deserialize<Memory>(File.ReadAllText(MemoryFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    static void Remember(Memory m)
    {
        try { Directory.CreateDirectory(Paths.Data); File.WriteAllText(MemoryFile, JsonSerializer.Serialize(m)); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Log.Error("Remembering the window", x); }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.TitleBar(Handle);
        MinimumSize = new Size(this.S(980), this.S(660));
        if (placed) return;
        placed = true;
        var last = new Rectangle(memory.X, memory.Y, memory.Width, memory.Height);
        if (memory.Width > 0 && Screen.AllScreens.Any(s => { var i = Rectangle.Intersect(s.WorkingArea, last); return i.Width > 200 && i.Height > 150; })) Bounds = last;
        else
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            Size = new Size(Math.Min(this.S(1200), area.Width - 40), Math.Min(this.S(800), area.Height - 40));
            Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        }
        if (memory.Maximized) WindowState = FormWindowState.Maximized;
    }
    bool placed;

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (side == null || shown == null) return;   // still being built
        if (!Full) side.Bounds = new Rectangle(0, 0, this.S(212), ClientSize.Height);
        shown.Bounds = Room;
    }

    /// <summary>Where the page goes: next to the strip on the left, or everywhere.</summary>
    Rectangle Room => Full ? ClientRectangle : new Rectangle(side.Width, 0, Math.Max(0, ClientSize.Width - side.Width), ClientSize.Height);

    protected override void OnDpiChanged(DpiChangedEventArgs e) { base.OnDpiChanged(e); MinimumSize = new Size(this.S(980), this.S(660)); PerformLayout(); Invalidate(true); }

    public void Go(Page p)
    {
        if (shown is EditorPage { Leaving: false } e) { e.LeaveFor(() => { Current = p; Back(); }); return; }
        Current = p;
        Show(pages[p]);
        if (p is Page.Clips or Page.Home) { Store.Use(Link.Settings); Store.Scan(); }
        if (p == Page.Settings) ((SettingsPage)pages[p]).Look();
    }

    /// <summary>Opens a clip to watch, trim and save, or a screenshot.</summary>
    public void Open(Clip c) => Show(new EditorPage(this, Store, c));

    /// <summary>From a clip back to the page it was opened on.</summary>
    public ClipCanvas Back()
    {
        if (shown is EditorPage e) e.Leaving = true;
        Go(Current);
        return shown as ClipCanvas ?? (ClipCanvas)pages[Page.Clips];
    }

    /// <summary>The open clip has a new name.</summary>
    public void Reopen(string path)
    {
        var was = Store.Clips.FirstOrDefault(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (was != null) Open(was); else Back();
    }

    void Show(Canvas next)
    {
        if (next == shown && next.Visible) return;
        if (next is not EditorPage) FullScreen(false);
        var old = shown;
        shown = next;
        SuspendLayout();
        if (!Controls.Contains(next)) Controls.Add(next);
        next.Bounds = Room;
        next.Visible = true;
        next.BringToFront();
        if (old != next) { old.Visible = false; if (old is EditorPage) { Controls.Remove(old); old.Dispose(); } }
        ResumeLayout();
        next.Focus();
        side.Invalidate();
        Pace();
    }

    public void Toast(string text) => shown.Say(text);

    // ---- what the running part says ----

    int saved;

    void Fresh()
    {
        if (Link.Status.Saved != saved) { saved = Link.Status.Saved; Store.Scan(); }
        if (Away) return;
        side.Fresh();
        if (shown is HomePage h) h.Fresh();
        else if (shown is KeysPage || shown is SettingsPage p && (p.Listening || p.UpdateChanged)) shown.Invalidate();
    }

    void SettingsChanged()
    {
        if (!Theme.Current.Name.Equals(Themes.ByName(Link.Settings.Theme).Name, StringComparison.Ordinal))
        {
            Theme.Apply(Themes.ByName(Link.Settings.Theme));
            BackColor = Theme.Window;
            Theme.TitleBar(Handle);
        }
        Store.Use(Link.Settings);
        Invalidate(true);
        foreach (Control c in Controls) c.Invalidate();
    }

    /// <summary>Asks often while levels and timers are on screen, rarely otherwise.</summary>
    void Pace()
    {
        Link.Every = Away ? 2000 : shown is HomePage or SettingsPage ? ContainsFocus || ActiveForm == this ? 100 : 250 : 500;
        if (Away) seen?.Reset(); else seen?.Set();
    }
    /// <summary>Tells the running part whether there's a window to bring back after an update.</summary>
    EventWaitHandle? seen;

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); Pace(); shown?.Invalidate(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Pace(); }
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState != FormWindowState.Minimized && !Full) big = WindowState == FormWindowState.Maximized;
        if (Link != null) Pace();
    }
    /// <summary>Maximized, or it was before it was minimized.</summary>
    bool big;

    bool Away => !Visible || WindowState == FormWindowState.Minimized;
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Link != null) Pace(); }

    // ---- the whole monitor ----

    /// <summary>A clip covers the whole monitor: no title bar, no taskbar, nothing next to it.</summary>
    public bool Full { get; private set; }
    WINDOWPLACEMENT before; RECT was, covered;   // how the window was, where, and on which monitor

    public unsafe void FullScreen(bool on)
    {
        if (on == Full) return;
        const int Style = -16;
        const nint Frame = 0xC50000;   // Title, border, and the button that makes it big. If it's maximized it stays that, so Windows knows where it goes back to.
        const uint Quietly = 0x20 | 0x4 | 0x10;   // another frame, but the same place in the stack, and the keyboard stays where it is
        var now = new WINDOWPLACEMENT { Length = 44 };
        Win32.GetWindowPlacement(Handle, &now);
        var monitor = Whole(Win32.MonitorFromWindow(Handle, 2));
        if (on) { (before, covered) = (now, monitor); Win32.GetWindowRect(Handle, out was); }
        SuspendLayout();
        Full = on;
        side.Visible = !on;
        nint style = Win32.GetWindowLongPtr(Handle, Style);
        Win32.SetWindowLongPtr(Handle, Style, on ? style & ~Frame : style | Frame);
        var to = on ? monitor : was;
        if (now.Show == before.Show && monitor == covered) Win32.SetWindowPos(Handle, 0, to.Left, to.Top, to.Width, to.Height, Quietly);
        else
        {
            // Something happened to it in the meantime, so Windows has to work out its place
            const uint Maximized = 3, Minimized = 2;
            var back = before;
            if (now.Show == Minimized) (back.Show, back.Flags) = (7, before.Show == Maximized ? 2u : 0);   // it stays down there
            else Win32.SetWindowLongPtr(Handle, Style, (style | Frame) & ~0x1000000);   // or it takes a maximized one to be where it belongs
            Win32.SetWindowPlacement(Handle, &back);
            Win32.SetWindowPos(Handle, 0, 0, 0, 0, 0, Quietly | 3);
        }
        ResumeLayout(true);
        shown.Focus();
        // Painted right away, so nobody sees it half done
        shown.Update();
        side.Update();
        Taskbar(!on);
    }

    static RECT Whole(nint monitor)
    {
        var m = new MONITORINFOEX { Size = 104 };
        Win32.GetMonitorInfoW(monitor, ref m);
        return m.Monitor;
    }

    protected override unsafe void WndProc(ref Message m)
    {
        const int Changing = 0x46, OtherResolution = 0x7E;
        if (m.Msg == Changing && Full)
        {
            // Whatever wants to move it (Win and the arrow keys, a taskbar that comes or goes), it goes on covering a monitor
            var p = (WINDOWPOS*)m.LParam;
            const uint SameSize = 1, SamePlace = 2;
            if ((p->Flags & (SameSize | SamePlace)) != (SameSize | SamePlace) && p->X > -30_000)   // minimized ones are at -32000
            {
                Win32.GetWindowRect(Handle, out var now);
                int x = (p->Flags & SamePlace) != 0 ? now.Left : p->X, y = (p->Flags & SamePlace) != 0 ? now.Top : p->Y;
                RECT to = new() { Left = x, Top = y, Right = x + ((p->Flags & SameSize) != 0 ? now.Width : p->Width), Bottom = y + ((p->Flags & SameSize) != 0 ? now.Height : p->Height) };
                to = Whole(Win32.MonitorFromRect(&to, 2));
                (p->X, p->Y, p->Width, p->Height) = (to.Left, to.Top, to.Width, to.Height);
                p->Flags &= ~(SameSize | SamePlace);
            }
        }
        base.WndProc(ref m);
        if (m.Msg == OtherResolution && Full && WindowState != FormWindowState.Minimized) Win32.SetWindowPos(Handle, 0, Left, Top, Width, Height, 0x14);   // see above
    }

    /// <summary>Has the taskbar stay behind this window for as long as it's in front.</summary>
    unsafe void Taskbar(bool there)
    {
        nint t = 0;
        try
        {
            t = Com.Create(new("56FDF344-FD6D-11D0-958A-006097C9A090"), new("602D4995-B13A-429B-A66E-1935E44F4317"), "Taskbar");
            Com.Check(((delegate* unmanaged<nint, int>)Com.Vt(t)[3])(t), "HrInit");
            Com.Check(((delegate* unmanaged<nint, nint, int, int>)Com.Vt(t)[8])(t, Handle, there ? 0 : 1), "MarkFullscreenWindow");
        }
        catch (NativeError e) { Log.Write($"Taskbar: {e.Message}"); }
        finally { Com.Release(ref t); }
    }

    // ---- into the tray and back ----

    /// <summary>Nobody has asked for the window in a while, so it doesn't have to be there and take memory. Encore itself goes on.</summary>
    readonly System.Windows.Forms.Timer rest = new() { Interval = 5 * 60_000 };
    /// <summary>The window really goes, not just out of sight.</summary>
    bool ending;

    /// <summary>What the X does: out of sight, but just as it was when it comes back.</summary>
    void IntoTray()
    {
        if (shown is EditorPage { Player: { Playing: true } p }) p.Pause();
        FullScreen(false);
        Hide();
        rest.Start();
        // The first time, it's worth saying that Encore goes on
        if (memory.KnowsTray) return;
        memory.KnowsTray = true;
        Link.Do("tray");
    }

    /// <summary>Closes for real. Still asks first if a clip has changes that aren't saved.</summary>
    public void End() { ending = true; Close(); }

    public void Quit() { ending = true; Link.Do("quit"); Close(); }

#if SELFTEST
    public void RestAfter(int ms) => rest.Interval = ms;
    public void FromTray() => ComeUp();
#endif

    void ComeUp()
    {
        rest.Stop();
        Store.Scan();
        Show();
        if (WindowState == FormWindowState.Minimized) Win32.ShowWindow(Handle, Quietly ? 4 : 9);   // as big as it was
        if (Quietly) return;
        Activate();
        Win32.SetForegroundWindow(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            // It goes for real without a tray icon to get it back with, or if an update waits for that
            if (!ending && Link.Alive && Link.Status.Update is not { Ready: true, Waits: false }) { e.Cancel = true; IntoTray(); return; }
            if (shown is EditorPage { Leaving: false } clip && (clip.Busy || clip.Edited))
            {
                e.Cancel = true;
                ending = false;   // unless the answer is yes
                if (Away) ComeUp();
                clip.LeaveFor(() => { clip.Leaving = true; End(); });
                return;
            }
        }
        base.OnFormClosing(e);
        rest.Stop();
        FullScreen(false);
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        (memory.X, memory.Y, memory.Width, memory.Height, memory.Maximized) = (b.X, b.Y, b.Width, b.Height, big);
        Remember(memory);
        Hide();
        if (shown is EditorPage) shown.Dispose();
        Store.Dispose();
        Link.Dispose();
    }
}

/// <summary>The strip on the left: logo, pages, and how the recording is doing.</summary>
sealed class Sidebar(MainWindow window) : Canvas
{
    static readonly (Page Page, string Name, string Glyph)[] Items =
        [(Page.Home, "Home", Glyphs.Home), (Page.Clips, "Clips", Glyphs.Clips), (Page.Keys, "Keybinds", Glyphs.Keyboard), (Page.Settings, "Settings", Glyphs.Settings)];

    protected override Color Back => Theme.Side;
    string had = "";

    /// <summary>Draws again if what it says isn't true anymore.</summary>
    public void Fresh()
    {
        var s = window.Link.Status;
        var now = $"{window.Link.Alive} {s.Problem} {s.ReplayOn} {string.Join(' ', s.Recordings.Select(r => (r.Main, r.Paused, (int)Math.Round(r.Seconds))))}";
        if (now == had) return;
        had = now;
        Invalidate();
    }

    protected override void Draw(Graphics g)
    {
        var s = window.Link.Status;
        bool alive = window.Link.Alive;
        Logo.Draw(g, new RectangleF(S(20), S(20), S(32), S(32)), !alive ? Logo.Look.Off : s.Recording ? s.Paused ? Logo.Look.Paused : Logo.Look.Recording : s.ReplayOn ? Logo.Look.Normal : Logo.Look.Off);
        Write(g, "Encore", Theme.Brand, Theme.TextMain, new Rectangle(S(62), S(20), Width - S(66), S(32)));

        int y = S(76), pad = S(12), w = Width - pad * 2;
        foreach (var (page, name, glyph) in Items)
        {
            var id = "nav:" + name;
            var r = new Rectangle(pad, y, w, S(42));
            bool on = (window.InClip ? Page.Clips : window.Current) == page;
            float a = Ease(id, on), h = Ease(id + "~", Hot(id));
            var bg = Theme.Mix(Theme.Side, Theme.TextMain, 0.05f * h + 0.08f * a - 0.03f * h * a);
            Theme.Fill(g, bg, r, S(9));
            if (a > 0) Theme.Fill(g, Color.FromArgb((int)(255 * a), Theme.Accent), new RectangleF(r.X, r.Y + (r.Height - S(18)) / 2f, S(3), S(18)), S(2));
            var c = Theme.Mix(Theme.Mix(Theme.Text2, Theme.TextMain, h), Theme.TextMain, a);
            Glyph(g, glyph, Theme.Mix(c, Theme.Accent, a), new Rectangle(r.X + S(14), r.Y, S(22), r.Height));
            Write(g, name, Theme.Strong, c, new Rectangle(r.X + S(48), r.Y, r.Width - S(52), r.Height));
            Hit(id, r, () => window.Go(page));
            y += S(46);
        }

        // How it's doing, always in sight
        var lines = new List<(Color Dot, string Text, string Small)>();
        if (!alive) lines.Add((Theme.Red, "Not running", "Nothing is recorded"));
        else
        {
            lines.Add(s.Problem != null ? (Theme.Warning, "Instant Replay", "Has a problem") : s.ReplayOn ? (Theme.Good, "Instant Replay", "On") : (Theme.Text3, "Instant Replay", "Off"));
            foreach (var r in s.Recordings)
                lines.Add((r.Paused ? Theme.Warning : Theme.Red, r.Main ? "Recorder" : s.Screens > 2 ? "Other monitors" : "Second monitor", (r.Paused ? "Paused at " : "") + ClipCanvas.Length(r.Seconds)));
        }
        int each = S(42), height = each * lines.Count + S(14);
        var card = new Rectangle(pad, Height - pad - height, w, height);
        Theme.Fill(g, Theme.Mix(Theme.Side, Theme.Card, 0.8f + 0.2f * Ease("state~", Hot("state"))), card, S(10));
        int ly = card.Y + S(7);
        foreach (var (dot, text, small) in lines)
        {
            using (var b = new SolidBrush(dot)) g.FillEllipse(b, card.X + S(14), ly + S(9), S(8), S(8));
            Write(g, text, Theme.SmallStrong, Theme.TextMain, new Rectangle(card.X + S(32), ly + S(3), w - S(40), S(19)));
            Write(g, small, Theme.Small, Theme.Text2, new Rectangle(card.X + S(32), ly + S(20), w - S(40), S(19)));
            ly += each;
        }
        Hit("state", card, () => window.Go(Page.Home));
    }
}
