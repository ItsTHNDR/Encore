using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Encore.Capture;
using Encore.Core;
using Encore.Edit;
using Encore.Interop;
using Encore.Media;

namespace Encore.UI;

/// <summary>
/// One clip: watch it, trim it, turn tracks up or down, zoom in, crop it, move the keyboard and mouse around, make it
/// small enough for Discord. Screenshots can be zoomed and cropped here too.
/// </summary>
sealed class EditorPage : ClipCanvas
{
    const double Shortest = 0.2;
    const int Smallest = 160;   // the graphics card can't encode less
    const float MostZoom = 8;
    const string Everything = "*";   // the volume on top of the others. No track is called that.

    readonly Clip clip;
    ClipPlayer? player;
    Filmstrip? film;
    Bitmap? picture;
    string? trouble;
    bool gone;

    // The edit so far
    double from, to;
    readonly Dictionary<string, double> volume = [];
    readonly HashSet<string> muted = [];
    RectangleF zoom;   // the part that's scaled up to fill the whole picture, in the clip's own pixels
    string shape = "Off";
    RectangleF crop;   // in pixels of what's seen, so after the zoom
    long maxBytes;
    KeyTrack? keys;    // what was pressed, if the clip knows
    bool keysOff;
    PointF? keysAt;    // where they were dragged to, see KeyOverlay.Spot

    double seeFrom, seeTo;   // the part of the clip the timeline shows
    long[] sizes = [];       // bytes of video before each frame

    public ClipPlayer? Player => player;
    /// <summary>It's decided: no more questions about unsaved changes.</summary>
    public bool Leaving { get; set; }
    /// <summary>Something was changed here that would be lost.</summary>
    public bool Edited => Changed || keys != null && (keysOff || keysAt != null);
    /// <summary>Something about the clip's own picture or sound is different.</summary>
    bool Changed => player != null && (from > 0.001 || to < player.Length - 0.001 || player.Sounds.Any(t => VolumeOf(t.Name) * VolumeOf(Everything) != 1) || maxBytes > 0) || Cropped || Zoomed;
    bool Cropped => shape != "Off" && (crop.Width < SourceWidth - 1 || crop.Height < SourceHeight - 1);
    float ZoomedBy => zoom.Width > 0 ? SourceWidth / zoom.Width : 1;
    bool Zoomed => zoom.Width > 0 && zoom.Width < SourceWidth - 0.5f;
    /// <summary>The keyboard and mouse are on the picture.</summary>
    bool WithKeys => keys != null && !keysOff && player != null;
    int SourceWidth => player?.Width ?? picture?.Width ?? 0;
    int SourceHeight => player?.Height ?? picture?.Height ?? 0;
    double VolumeOf(string track) => muted.Contains(track) ? 0 : volume.GetValueOrDefault(track, 1);

    public EditorPage(MainWindow window, ClipStore store, Clip c) : base(window, store)
    {
        clip = c;
        still.Tick += (_, _) => Doze();
        if (c.Picture)
            try { using var s = new FileStream(c.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var i = Image.FromStream(s); picture = new Bitmap(i); }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException or UnauthorizedAccessException) { trouble = "This picture can't be opened"; Log.Error("Opening a picture", e); }
        else Load();
        zoom = new(0, 0, SourceWidth, SourceHeight);
    }

    async void Load()
    {
        ClipPlayer? p = null;
        long[]? before = null;
        try
        {
            p = await Task.Run(() =>
            {
                var made = new ClipPlayer(clip.Path);
                var list = made.File.Tracks.First(t => t.Video).Samples;
                before = new long[list.Count + 1];
                for (int i = 0; i < list.Count; i++) before[i + 1] = before[i] + list[i].Size;
                return made;
            });
        }
        catch (Exception e) { Log.Error($"Opening {clip.Path}", e); trouble = e is IOException && e is not EndOfStreamException ? "This clip can't be opened right now" : "This clip is damaged"; Invalidate(); return; }
        if (gone) { p.Dispose(); return; }
        player = p; sizes = before!;
        to = seeTo = p.Length;
        zoom = new(0, 0, p.Width, p.Height);
        keys = p.File.Keys;
        p.Loudness = (float)Window.Loudness;
        p.Changed += NewFrame;
        int h = S(56), w = Math.Max(S(16), h * p.Width / p.Height);
        film = new Filmstrip(p.File, Math.Clamp((int)(p.Length / 2), 12, 90), w, h, 3000);
        film.Changed += () => { more = true; NewFrame(); };   // from another thread, maybe while it's being painted
        Put();
        ToWindow();
        Invalidate();
        Focus();
    }

#if SELFTEST
    /// <summary>Clips are painted like everything else on the page. That's how it goes on a PC that can't do better.</summary>
    public static bool Plain;
    void ToWindow() { if (!Plain) player?.On(Handle); }
#else
    void ToWindow() => player?.On(Handle);
#endif

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ToWindow(); }
    protected override void OnHandleDestroyed(EventArgs e) { player?.On(0); base.OnHandleDestroyed(e); }
    /// <summary>The picture doesn't wait until the page is painted.</summary>
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); if (player != null) Put(); }

    volatile bool refreshing;
    bool wasLive;

    /// <summary>A new frame. Only what moves is drawn again.</summary>
    void NewFrame()
    {
        if (refreshing || gone) return;
        refreshing = true;
        try { BeginInvoke(() => { refreshing = false; if (!gone) Again(); }); }
        catch (InvalidOperationException) { refreshing = false; }
    }

    void Again()
    {
        bool live = player is { Live: true };
        if (live != wasLive || Busy || player is null or { Flat: true }) { wasLive = live; Invalidate(); }
        else if (Window.Full)
        {
            // What's on top of a live picture isn't on the page, and most of the time nothing is
            if (!live) Invalidate(); else if (awake || !player.Playing) Invalidate(new Rectangle(0, 0, 1, 1));
        }
        else { var s = Scene; Invalidate(live ? new Rectangle(0, s.Bottom + 1, s.Right + S(14), Height - s.Bottom) : new Rectangle(0, s.Y - S(2), s.Right + S(14), Height - s.Y + S(2))); }
    }

    // ---- the page ----

    int Pad => S(24);
    int Below => S(66);   // where the bar at the top ends
    Rectangle PanelRoom => new(Width - Pad - S(292), Below, S(292), Height - Below - Pad);
    /// <summary>The room for the picture.</summary>
    Rectangle Scene => Window.Full ? ClientRectangle : new Rectangle(Pad, Below, PanelRoom.X - S(18) - Pad, Math.Max(S(80), Height - Below - Pad - (player != null ? S(54) + S(122) : 0)));

    protected override void Draw(Graphics g)
    {
        Covered();
        if (Window.Full) { WholeScreen(g); return; }
        if (hidden) Rouse(false);
        var stage = Scene;
        if (Dirty(new Rectangle(0, 0, Width, Below - S(3)))) Bar(g);
        bool ready = player != null || picture != null;
        if (Dirty(stage)) Stage(g, stage, ready);
        if (player != null && Dirty(new Rectangle(0, stage.Bottom, stage.Right + S(14), Height - stage.Bottom)))
        {
            Transport(g, new Rectangle(Pad, stage.Bottom + S(6), stage.Width, S(48)));
            Timeline(g, new Rectangle(Pad, stage.Bottom + S(54), stage.Width, S(122)));
        }
        if (ready && Dirty(PanelRoom)) Panel(g, PanelRoom);
    }

    bool resume;

    /// <summary>Something lies over the whole page. The clip waits for that long, and is part of the page instead of on top of it.</summary>
    void Covered()
    {
        if (player is not { } p) return;
        bool on = Asking || Busy;
        if (on && p.Playing) { p.Pause(); resume = true; }
        p.Flat = on;
        if (!on && resume) { resume = false; p.Play(); }
    }

    void Bar(Graphics g)
    {
        int pad = Pad;
        Button(g, "back", new Rectangle(pad - S(6), S(17), S(36), S(36)), "", GoBack, Look.Quiet, Glyphs.Back, tip: "Back (Esc)");
        int x = pad + S(42), bx = Width - pad;
        int tools = S(38) * (picture != null ? 5 : 4), tw = Math.Min(WidthOf(TitleOf(clip), Theme.Heading), Math.Max(S(40), bx - tools - x - S(48)));
        Write(g, TitleOf(clip), Theme.Heading, Theme.TextMain, new Rectangle(x, S(13), tw + S(4), S(24)));
        bool star = Store.Favorites.Has(clip.Path);
        Button(g, "star", new Rectangle(x + tw + S(9), S(9), S(30), S(30)), "", () => { Star([clip], !star); Invalidate(); }, Look.Quiet, star ? Glyphs.StarFull : Glyphs.Star, tip: star ? "Remove from favorites" : "Add to favorites", tint: star ? Theme.Gold : null);
        var about = $"{KindName(clip.Kind)}, {Day(clip.When)} {clip.When:h:mm tt} \u00b7 {(SourceWidth > 0 ? $"{SourceWidth}x{SourceHeight}{(player != null ? $", {player.Fps} fps" : "")} \u00b7 " : "")}{Bytes(clip.Size)}";
        Write(g, about, Theme.Small, Theme.Text2, new Rectangle(x, S(36), Width - x - S(200), S(20)));
        void Tool(string id, string glyph, string tip, Action click) { bx -= S(38); Button(g, id, new Rectangle(bx, S(17), S(36), S(36)), "", click, Look.Quiet, glyph, tip: tip); }
        Tool("delete", Glyphs.Delete, "Delete", () => Delete(clip, () => { Close(); Window.Back(); }));
        Tool("rename", Glyphs.Rename, "Rename", () => Rename(clip, p => Window.Reopen(p)));
        Tool("copy", Glyphs.Copy, "Copy it like this, to paste it into Discord (Ctrl+C)", CopyThis);
        Tool("folder", Glyphs.Folder, "Open where it's saved", () => Reveal(clip.Path));
        if (picture != null) Tool("full", Glyphs.Full, "Fill the screen (F)", () => Whole(true));
    }

    // ---- the picture ----

    RectangleF video;   // where the picture is on the page
    RectangleF kept;    // and the part of it that the crop leaves
    Rectangle keysRoom; // where the keyboard and mouse are

    /// <summary>Works out where the picture goes and what of it is seen, and tells the player.</summary>
    void Put()
    {
        var r = Scene;
        var size = Window.Full ? Final : new Size(SourceWidth, SourceHeight);
        if (size.Width <= 0 || size.Height <= 0 || r.Width < 16 || r.Height < 16) return;   // the last one is a minimized window
        var fit = Scaler.Fit(size.Width, size.Height, r.Width, r.Height);
        var at = new Rectangle(r.X + fit.Left, r.Y + fit.Top, Math.Max(2, fit.Width), Math.Max(2, fit.Height));
        video = kept = at;
        if (shape != "Off" && !Window.Full) { float k = at.Width / (float)SourceWidth; kept = new RectangleF(at.X + crop.X * k, at.Y + crop.Y * k, crop.Width * k, crop.Height * k); }
        if (player is not { } p) return;
        Rectangle? keys = null;
        if (WithKeys)
        {
            var o = KeyOverlay.Place(KeysSpot, kept.Width, kept.Height);
            var on = Edit.Edit.Whole(new RectangleF(kept.X + o.X - at.X, kept.Y + o.Y - at.Y, Math.Max(8, o.Width), Math.Max(8, o.Height)), at.Width, at.Height);
            keys = new(on.Left, on.Top, on.Width, on.Height);
            keysRoom = new(at.X + on.Left, at.Y + on.Top, on.Width, on.Height);
        }
        p.Place(at, Window.Full ? Seen() : Zoomed ? Edit.Edit.Whole(zoom, SourceWidth, SourceHeight) : null, keys);
    }

    /// <summary>What's left of the picture in the end.</summary>
    RECT? Seen() => new Edit.Edit { Zoom = Zoomed ? zoom : null, Crop = Cropped ? CropPixels() : null }.Part(SourceWidth, SourceHeight);

    void Stage(Graphics g, Rectangle r, bool ready)
    {
        staged = true;
        Theme.Fill(g, Window.Full ? Color.Black : Theme.Current.Dark ? Color.FromArgb(6, 6, 8) : Color.FromArgb(28, 28, 32), r, Window.Full ? 0 : S(10));
        if (!ready || trouble != null || player?.Problem != null)
        {
            var text = trouble ?? player?.Problem ?? "Opening...";
            if (trouble != null) Glyph(g, Glyphs.Warning, Theme.Text3, new Rectangle(r.X, r.Y + r.Height / 2 - S(44), r.Width, S(40)), Theme.IconsBig);
            Write(g, text, Theme.Strong, Theme.Hex("#A1A1AD"), r, Theme.Center);
            return;
        }
        Put();
        var at = Rectangle.Round(video);
        if (!Window.Full) Hit("stage", r, wheel: ZoomPicture, cursor: Cursors.Default);
        if (player is { } p)
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            // While something covers the page the picture has to be a part of it. Once it is, the live one can go.
            if ((!p.Live || p.Flat) && p.Paint(g, at) && p.Live) BeginInvoke(p.Hide);
        }
        else
        {
            var part = Window.Full && Seen() is { } c ? new RectangleF(c.Left, c.Top, c.Width, c.Height) : zoom;
            if (view == null || view.Size != at.Size || viewOf != part) { view?.Dispose(); view = Scaled(part, at.Size); viewOf = part; }
            g.DrawImage(view, at);
        }
        if (Window.Full) return;

        Hit("video", at, player == null || shape != "Off" ? null : () => { if (!pulled) player.Toggle(); }, drag: Pull, dropped: () => { pulled = pull is { Far: true }; pull = null; }, twice: shape != "Off" ? null : () => { player?.Toggle(); Whole(true); }, cursor: Zoomed ? Cursors.SizeAll : player == null || shape != "Off" ? Cursors.Default : Cursors.Hand);
        if (shape != "Off") CropBox(g, at);
        if (WithKeys) Keyboard(g);
        if (shape != "Off" || player == null) return;
        float a = Ease("big", !player.Playing && Hot("video") && pull is not { Far: true });
        if (a <= 0) return;
        int n = S(64);
        var o = new Rectangle(at.X + (at.Width - n) / 2, at.Y + (at.Height - n) / 2, n, n);
        OnTop(g, "big", o, a, g =>
        {
            using (var b = new SolidBrush(Color.FromArgb((int)(170 * a), 0, 0, 0))) g.FillEllipse(b, o);
            if (a > 0.5f) Glyph(g, Glyphs.Play, Color.White, o, Theme.IconsBig);
        });
    }

    // ---- on top of a live picture ----

    readonly Dictionary<string, (Rectangle R, object Look)> laid = [];
    readonly HashSet<string> laidNow = [];
    int pane;
    bool staged;

    protected override void OnTop(Graphics g, string id, Rectangle r, object look, Action<Graphics> draw)
    {
        if (player is not { Live: true, Flat: false } p || !Window.Full && !r.IntersectsWith(Rectangle.Round(video))) { draw(g); return; }
        if (pane != p.Panes) { laid.Clear(); pane = p.Panes; }   // a new one with nothing on it
        laidNow.Add(id);
        if (laid.TryGetValue(id, out var was) && was.R == r && was.Look.Equals(look)) return;
        p.Lay(id, r.Location, Glass(r, draw));
        laid[id] = (r, look);
    }

    protected override void Drawn()
    {
        // What wasn't there this time has to go
        if (staged && player is { Live: true, Flat: false } p)
            foreach (var id in laid.Keys.Where(id => !laidNow.Contains(id)).ToList()) { p.Lay(id, default, null); laid.Remove(id); }
        staged = false;
        laidNow.Clear();
    }

    // ---- the whole monitor ----

    readonly System.Windows.Forms.Timer still = new() { Interval = 2500 };
    bool awake, hidden;   // the controls are there, and the mouse pointer isn't
    Point mouse;

    /// <summary>The clip fills the monitor, just the way it'll be saved. Or it goes back into the window.</summary>
    void Whole(bool on)
    {
        if (on && player == null && picture == null) return;
        mouse = PointToClient(MousePosition);
        Window.FullScreen(on);
        Rouse(on);
    }

    /// <summary>Shows the controls, and hides them again when the mouse has been still for a while.</summary>
    void Rouse(bool on)
    {
        still.Stop();
        if (on) still.Start();
        if (hidden) { hidden = false; Cursor.Show(); }
        if (awake == on) return;
        awake = on;
        Invalidate();
    }

    void Doze()
    {
        if (!Window.Full) { still.Stop(); return; }
        if (Asking || Busy || player is { Playing: false } || new[] { "play", "seek", "loudness", "mute", "full" }.Any(id => Hot(id) || Held(id))) return;
        still.Stop();
        awake = false;
        if (!hidden) { hidden = true; Cursor.Hide(); }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // Windows also sends this when only something under the mouse changed
        if (Window.Full && e.Location != mouse) { mouse = e.Location; Rouse(true); }
        base.OnMouseMove(e);
    }

    void WholeScreen(Graphics g)
    {
        Stage(g, ClientRectangle, player != null || picture != null);
        Hit("video", ClientRectangle, player == null ? null : () => { player?.Toggle(); Rouse(true); }, twice: () => { player?.Toggle(); Whole(false); }, cursor: Cursors.Default,
            wheel: d => { if (player == null) return; Loud(Math.Clamp(Math.Sqrt(player.Loudness) + d / 120.0 * 0.05, 0, 1)); Rouse(true); });
        float a = Ease("controls", awake || player is { Playing: false });
        if (a <= 0) return;

        int pad = S(28), h = S(140), row = Height - S(62), n = S(42);
        var all = new Rectangle(0, Height - h, Width, h);
        OnTop(g, "shade", all, a, g =>
        {
            using var b = new LinearGradientBrush(Rectangle.Inflate(all, 0, 1), Color.Transparent, Color.FromArgb((int)(200 * a), 0, 0, 0), LinearGradientMode.Vertical);
            g.FillRectangle(b, all);
        });
        var leave = new Rectangle(Width - pad - n + S(8), row, n, n);
        Hit("full", leave, () => Whole(false), "Back into the window (Esc)");
        if (player is not { } p)
        {
            OnTop(g, "controls", leave, (a, Hot("full")), g => Glyph(g, Glyphs.Unfull, White(a, Hot("full")), leave));
            return;
        }

        var play = new Rectangle(pad - S(8), row, n, n);
        var seek = new Rectangle(pad - S(8), row - S(28), Width - pad * 2 + S(16), S(24));
        var loud = new Rectangle(leave.X - S(8) - S(112), row, S(112), n);
        var mute = new Rectangle(loud.X - n, row, n, n);
        double now = Math.Clamp(p.Position - from, 0, to - from), length = Math.Max(0.001, to - from);
        Hit("play", play, () => { p.Toggle(); Rouse(true); }, p.Playing ? "Pause (Space)" : "Play (Space)");
        Hit("mute", mute, Mute, p.Loudness <= 0 ? "Unmute" : "Mute");
        Hit("seek", seek, drag: m => { p.Seek(Snap(from + Math.Clamp((m.X - seek.X - S(8)) / (double)(seek.Width - S(16)), 0, 1) * Math.Max(0, length - 1.0 / p.Fps))); Rouse(true); });
        Hit("loudness", loud, drag: m => { Loud(Math.Clamp((m.X - loud.X - S(8)) / (double)(loud.Width - S(16)), 0, 1)); Rouse(true); });

        var strip = Rectangle.FromLTRB(0, seek.Y, Width, row + n);
        OnTop(g, "controls", strip, (a, now, length, p.Playing, p.Loudness, Hot("play"), Hot("mute"), Hot("full"), Hot("seek") || Held("seek"), Hot("loudness") || Held("loudness")), g =>
        {
            void Bar(Rectangle r, double value, bool on)
            {
                float d = S(on ? 7 : 5), x0 = r.X + S(8), w = r.Width - S(16), y = r.Y + r.Height / 2f, x = x0 + (float)(Math.Clamp(value, 0, 1) * w), t = S(on ? 5 : 4);
                Theme.Fill(g, Color.FromArgb((int)(80 * a), 255, 255, 255), new RectangleF(x0, y - t / 2, w, t), t / 2);
                Theme.Fill(g, Color.FromArgb((int)(255 * a), Theme.Accent), new RectangleF(x0, y - t / 2, x - x0, t), t / 2);
                using var b = new SolidBrush(Color.FromArgb((int)(255 * a), 255, 255, 255));
                g.FillEllipse(b, x - d, y - d, d * 2, d * 2);
            }
            Bar(seek, now / length, Hot("seek") || Held("seek"));
            Glyph(g, p.Playing ? Glyphs.Pause : Glyphs.Play, White(a, Hot("play")), play, Theme.IconsBig);
            Write(g, $"{Stamp(now)} / {Stamp(length)}", Theme.Strong, White(a, false), new Rectangle(play.Right + S(8), row, S(300), n));
            Glyph(g, p.Loudness <= 0 ? Glyphs.Mute : Glyphs.Volume, White(a, Hot("mute")), mute);
            Bar(loud, Math.Sqrt(p.Loudness), Hot("loudness") || Held("loudness"));
            Glyph(g, Glyphs.Unfull, White(a, Hot("full")), leave);
        });
    }

    static Color White(float a, bool hot) => Color.FromArgb((int)((hot ? 255 : 215) * a), 255, 255, 255);
    protected override int SaidAbove => Window.Full ? S(110) : 0;

    float unmuted = 1;
    void Loud(double v) { player!.Loudness = (float)(v * v); Window.Loudness = player.Loudness; Invalidate(); }
    void Mute() { var p = player!; if (p.Loudness > 0) { unmuted = p.Loudness; Loud(0); } else Loud(Math.Sqrt(unmuted)); }

    Bitmap? view;   // the screenshot as it was last drawn
    RectangleF viewOf;

    /// <summary>A part of the screenshot, this big.</summary>
    Bitmap Scaled(RectangleF part, Size size)
    {
        var b = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(b);
        using var edge = new ImageAttributes();
        edge.SetWrapMode(WrapMode.TileFlipXY);   // or the borders come out darker
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(picture!, [new PointF(0, 0), new PointF(size.Width, 0), new PointF(0, size.Height)], part, GraphicsUnit.Pixel, edge);
        return b;
    }

    // ---- zoom ----

    /// <summary>Makes the picture bigger or smaller. The point around, on the page, stays where it is.</summary>
    void ZoomTo(float scale, PointF around)
    {
        scale = scale < 1.02f ? 1 : Math.Min(scale, MostZoom);
        float w = SourceWidth / scale, h = SourceHeight / scale, u = Math.Clamp((around.X - video.X) / video.Width, 0, 1), v = Math.Clamp((around.Y - video.Y) / video.Height, 0, 1);
        zoom = new(Math.Clamp(zoom.X + (zoom.Width - w) * u, 0, SourceWidth - w), Math.Clamp(zoom.Y + (zoom.Height - h) * v, 0, SourceHeight - h), w, h);
        Invalidate();
    }

    void ZoomPicture(int delta) { if (zoom.Width > 0) ZoomTo(ZoomedBy * MathF.Pow(1.2f, delta / 120f), Pointer); }

    (Point From, RectangleF Zoom, bool Far)? pull;
    bool pulled;

    /// <summary>Moves a picture that's zoomed in around.</summary>
    void Pull(Point p)
    {
        if (!Zoomed) return;
        pull ??= (p, zoom, false);
        var (start, was, far) = pull.Value;
        if (!far && Math.Abs(p.X - start.X) + Math.Abs(p.Y - start.Y) < S(4)) return;   // that's still a click
        pull = (start, was, true);
        float k = was.Width / video.Width;
        zoom = was with { X = Math.Clamp(was.X - (p.X - start.X) * k, 0, SourceWidth - was.Width), Y = Math.Clamp(was.Y - (p.Y - start.Y) * k, 0, SourceHeight - was.Height) };
        Invalidate();
    }

    // ---- the keyboard and mouse ----

    (Point From, PointF At, bool Far)? carry;

    /// <summary>Where they are, unless they were put somewhere else.</summary>
    PointF KeysSpot { get { var s = Final; return keysAt ?? KeyOverlay.Spot(keys!.Corner, s.Width, s.Height); } }
    /// <summary>The size the picture has in the end.</summary>
    Size Final { get { if (shape == "Off") return new(SourceWidth, SourceHeight); var c = CropPixels(); return new(c.Width, c.Height); } }

    /// <summary>The player draws them into the picture. Here's just what the mouse can do with them.</summary>
    void Keyboard(Graphics g)
    {
        var r = keysRoom;
        Hit("keys", r, drag: Carry, dropped: () => carry = null, cursor: Cursors.SizeAll, tip: "Drag it where you want it");
        float a = Ease("keys~", Hot("keys") || Held("keys") || Hot("keys-off"));
        if (a <= 0) return;
        var frame = Rectangle.Inflate(r, S(4), S(4));
        var x = new Rectangle(frame.Right - S(13), frame.Y - S(11), S(24), S(24));
        bool hot = Hot("keys-off");
        OnTop(g, "keys", Rectangle.Inflate(Rectangle.Union(frame, x), S(2), S(2)), (a, hot, r), g =>
        {
            using (var line = new Pen(Color.FromArgb((int)(210 * a), 255, 255, 255), S(1.5f)) { DashStyle = DashStyle.Dash }) g.DrawRectangle(line, frame);
            using (var b = new SolidBrush(Color.FromArgb((int)(255 * a), hot ? Theme.Red : Color.FromArgb(30, 30, 36)))) g.FillEllipse(b, x);
            if (a > 0.5f) Glyph(g, Glyphs.Close, Color.White, x, Theme.IconsSmall);
        });
        Hit("keys-off", x, () => { keysOff = true; Invalidate(); }, "Take it off");
    }

    void Carry(Point p)
    {
        carry ??= (p, KeysSpot, false);
        var (start, was, far) = carry.Value;
        if (!far && Math.Abs(p.X - start.X) + Math.Abs(p.Y - start.Y) < S(3)) return;
        carry = (start, was, true);
        var r = KeyOverlay.Place(was, kept.Width, kept.Height);
        float edge = KeyOverlay.Margin(kept.Width, kept.Height);
        // It holds on a little in the corners and in the middle
        float Settle(float at, float room)
        {
            foreach (var s in new[] { edge, room / 2, room - edge }) if (Math.Abs(at - s) < S(7)) return s / room;
            return Math.Clamp(at / room, 0, 1);
        }
        keysAt = new(Settle(r.X + p.X - start.X, kept.Width - r.Width), Settle(r.Y + p.Y - start.Y, kept.Height - r.Height));
        Invalidate();
    }

    static readonly (string Name, float Ratio)[] Shapes = [("Off", 0), ("Free", 0), ("16:9", 16 / 9f), ("9:16", 9 / 16f), ("1:1", 1), ("4:3", 4 / 3f)];
    float Ratio => Shapes.First(s => s.Name == shape).Ratio;

    void Shape(string name)
    {
        shape = name;
        float w = SourceWidth, h = SourceHeight, r = Ratio;
        if (r > 0) { if (w / h > r) w = h * r; else h = w / r; }
        crop = new RectangleF((SourceWidth - w) / 2, (SourceHeight - h) / 2, w, h);
        Invalidate();
    }

    void CropBox(Graphics g, Rectangle at)
    {
        var c = kept;
        Hit("crop", Rectangle.Round(c), drag: p => DragCrop(0, 0, p), dropped: () => grab = null, cursor: Cursors.SizeAll);
        int n = S(18), t = S(4);
        var grips = new List<RectangleF>();
        void Edge(string id, float x, float y, int ex, int ey, Cursor cursor)
        {
            float w = ex == 0 ? S(26) : ey == 0 ? t : 0, h = ey == 0 ? S(26) : ex == 0 ? t : 0;
            if (w > 0) grips.Add(new(x - w / 2, y - h / 2, w, h));
            else
            {
                // An L in the corner
                float l = S(16);
                grips.Add(new(ex < 0 ? x - t / 2f : x - l + t / 2f, y - t / 2f, l, t));
                grips.Add(new(x - t / 2f, ey < 0 ? y - t / 2f : y - l + t / 2f, t, l));
            }
            Hit(id, new Rectangle((int)x - n / 2 - (ex == 0 ? S(8) : 0), (int)y - n / 2 - (ey == 0 ? S(8) : 0), n + (ex == 0 ? S(16) : 0), n + (ey == 0 ? S(16) : 0)), drag: p => DragCrop(ex, ey, p), dropped: () => grab = null, cursor: cursor);
        }
        if (Ratio == 0)
        {
            Edge("crop-l", c.X, c.Y + c.Height / 2, -1, 0, Cursors.SizeWE); Edge("crop-r", c.Right, c.Y + c.Height / 2, 1, 0, Cursors.SizeWE);
            Edge("crop-t", c.X + c.Width / 2, c.Y, 0, -1, Cursors.SizeNS); Edge("crop-b", c.X + c.Width / 2, c.Bottom, 0, 1, Cursors.SizeNS);
        }
        Edge("crop-tl", c.X, c.Y, -1, -1, Cursors.SizeNWSE); Edge("crop-br", c.Right, c.Bottom, 1, 1, Cursors.SizeNWSE);
        Edge("crop-tr", c.Right, c.Y, 1, -1, Cursors.SizeNESW); Edge("crop-bl", c.X, c.Bottom, -1, 1, Cursors.SizeNESW);

        OnTop(g, "crop", Rectangle.Inflate(at, t, t), (at, c, shape, Theme.Accent), g =>
        {
            using (var dim = new SolidBrush(Color.FromArgb(165, 0, 0, 0)))
            {
                g.FillRectangle(dim, at.X, at.Y, at.Width, c.Y - at.Y);
                g.FillRectangle(dim, at.X, c.Bottom, at.Width, at.Bottom - c.Bottom);
                g.FillRectangle(dim, at.X, c.Y, c.X - at.X, c.Height);
                g.FillRectangle(dim, c.Right, c.Y, at.Right - c.Right, c.Height);
            }
            using (var thin = new Pen(Color.FromArgb(90, 255, 255, 255)))
                for (int i = 1; i < 3; i++) { g.DrawLine(thin, c.X + c.Width * i / 3, c.Y, c.X + c.Width * i / 3, c.Bottom); g.DrawLine(thin, c.X, c.Y + c.Height * i / 3, c.Right, c.Y + c.Height * i / 3); }
            using (var line = new Pen(Color.White, S(1.5f))) g.DrawRectangle(line, c.X, c.Y, c.Width, c.Height);
            using (var grip = new SolidBrush(Theme.Accent)) foreach (var x in grips) g.FillRectangle(grip, x);

            var r = CropPixels();
            var text = $"{r.Width}x{r.Height}";
            int tw = WidthOf(text, Theme.SmallStrong) + S(14);
            var tag = new Rectangle((int)c.X + S(10), (int)c.Y + S(10), tw, S(24));
            if (c.Width > tw + S(20) && c.Height > S(50)) { Theme.Fill(g, Color.FromArgb(170, 0, 0, 0), tag, S(6)); Write(g, text, Theme.SmallStrong, Color.White, tag, Theme.Center); }
        });
    }

    (RectangleF Crop, PointF From)? grab;

    /// <summary>ex, ey: which side is being pulled. -1 left or top, 1 right or bottom, both 0 moves it.</summary>
    void DragCrop(int ex, int ey, Point p)
    {
        float k = video.Width / SourceWidth, W = SourceWidth, H = SourceHeight, min = Math.Min(player != null ? Smallest : 16, Math.Min(W, H));
        var at = new PointF((p.X - video.X) / k, (p.Y - video.Y) / k);
        grab ??= (crop, at);
        var (c, start) = grab.Value;
        float dx = at.X - start.X, dy = at.Y - start.Y;
        if (ex == 0 && ey == 0) crop = c with { X = Math.Clamp(c.X + dx, 0, W - c.Width), Y = Math.Clamp(c.Y + dy, 0, H - c.Height) };
        else
        {
            float l = c.Left, t = c.Top, r = c.Right, b = c.Bottom, ratio = Ratio;
            if (ex < 0) l = Math.Clamp(l + dx, 0, r - min); else if (ex > 0) r = Math.Clamp(r + dx, l + min, W);
            if (ey < 0) t = Math.Clamp(t + dy, 0, b - min); else if (ey > 0) b = Math.Clamp(b + dy, t + min, H);
            if (ratio > 0)
            {
                // As big as the mouse wants, as long as it fits between the corner that stays and the edges
                float w = Math.Max(r - l, (b - t) * ratio), most = Math.Min(ex < 0 ? c.Right : W - c.Left, (ey < 0 ? c.Bottom : H - c.Top) * ratio);
                w = Math.Clamp(w, Math.Min(most, Math.Max(min, min * ratio)), most);
                float h = w / ratio;
                if (ex < 0) l = r - w; else r = l + w;
                if (ey < 0) t = b - h; else b = t + h;
            }
            crop = RectangleF.FromLTRB(l, t, r, b);
        }
        Invalidate();
    }

    /// <summary>The crop in whole pixels. Video needs even ones.</summary>
    RECT CropPixels()
    {
        int even = player != null ? 2 : 1;
        int w = Math.Min(SourceWidth / even * even, (int)Math.Round(crop.Width / even) * even), h = Math.Min(SourceHeight / even * even, (int)Math.Round(crop.Height / even) * even);
        int x = Math.Clamp((int)Math.Round(crop.X / even) * even, 0, SourceWidth - w), y = Math.Clamp((int)Math.Round(crop.Y / even) * even, 0, SourceHeight - h);
        return new RECT(x, y, x + w, y + h);
    }

    // ---- playing ----

    /// <summary>What was typed, as a moment of the clip: 1:23.45, 83.45, or f120 for a frame. Null if it's none of that.</summary>
    double? Moment(string text, bool frame)
    {
        text = text.Trim().ToLowerInvariant().Replace(',', '.');
        foreach (var f in new[] { "frame", "f", "#" }) if (text.StartsWith(f, StringComparison.Ordinal)) { text = text[f.Length..].Trim(); frame = true; break; }
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (frame && !text.Contains(':') && !text.Contains('.')) return long.TryParse(text, System.Globalization.NumberStyles.None, inv, out var n) ? (double)n / player!.Fps : null;
        var parts = text.TrimEnd('s').Split(':');
        double t = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, System.Globalization.NumberStyles.AllowDecimalPoint, inv, out var v)) return null;
            t = t * 60 + v;
        }
        return parts.Length <= 3 ? t : null;
    }

    void GoTo(string text, bool frame)
    {
        if (player is not { } p) return;
        if (Moment(text, frame) is not { } t) { Say("Type a time like 1:23.5, or f120 for frame 120"); return; }
        t = Math.Clamp(Snap(t), 0, Math.Max(0, p.Length - 1.0 / p.Fps));
        p.Seek(t);
        if (t < seeFrom || t > seeTo) See(t - span / 2, span);
        Invalidate();
    }

    static string Stamp(double s) { int t = (int)Math.Round(Math.Max(0, s) * 10); return t < 36000 ? $"{t / 600}:{t / 10 % 60:00}.{t % 10}" : $"{t / 36000}:{t / 600 % 60:00}:{t / 10 % 60:00}.{t % 10}"; }

    /// <summary>Exact enough that typing it again ends up at the same frame.</summary>
    static string Exact(double s, int fps)
    {
        int digits = fps > 100 ? 3 : 2, one = fps > 100 ? 1000 : 100;
        long t = (long)Math.Round(Math.Max(0, s) * one), whole = t / one;
        return (whole < 3600 ? $"{whole / 60}:{whole % 60:00}" : $"{whole / 3600}:{whole / 60 % 60:00}:{whole % 60:00}") + "." + (t % one).ToString().PadLeft(digits, '0');
    }

    void Transport(Graphics g, Rectangle r)
    {
        var p = player!;
        int mid = r.X + r.Width / 2, y = r.Y + S(4), h = S(38);
        double now = p.Position;
        int x0 = r.X;
        // Both can be typed over to go somewhere exactly
        void Typed(string id, string text, Color c, string tip, string value, bool frame, int room)
        {
            int tw = WidthOf(text, Theme.Strong);
            var t = new Rectangle(x0 - S(8), y + S(5), tw + S(16), h - S(10));
            float over = Ease(id + "~", Hot(id));
            if (over > 0) Theme.Fill(g, Color.FromArgb((int)(255 * over), Theme.Field), t, S(6));
            Write(g, text, Theme.Strong, Theme.Mix(c, Theme.TextMain, over), new Rectangle(x0, y, tw + S(4), h));
            Hit(id, t, () => { p.Pause(); TypeOver(t with { Width = Math.Max(t.Width, room) }, value, s => GoTo(s, frame)); }, tip, Cursors.IBeam);
            x0 += tw + S(8);
        }
        Typed("time", Stamp(now), Theme.TextMain, "Click to type a time", Exact(now, p.Fps), false, S(90));
        var length = "/ " + Stamp(p.Length);
        Write(g, length, Theme.Body, Theme.Text2, new Rectangle(x0, y, S(110), h));
        x0 += WidthOf(length, Theme.Body) + S(24);
        int n = (int)Math.Round(now * p.Fps), room = mid - S(116) - x0;
        var most = Math.Round(p.Length * p.Fps).ToString();   // so it doesn't change its looks while playing
        var word = WidthOf("Frame " + most, Theme.Strong) < room ? "Frame " : WidthOf("#" + most, Theme.Strong) < room ? "#" : null;
        if (word != null) Typed("frame", word + n, Theme.Text2, "Click to type a frame number", n.ToString(), true, S(80));

        void Do(string id, int x, string glyph, string tip, Action click) => Button(g, id, new Rectangle(x, y + S(2), S(36), S(34)), "", click, Look.Quiet, glyph, tip: tip);
        Do("to-start", mid - S(106), Glyphs.Start, "To the start of your cut (Home)", () => p.Seek(from));
        Do("frame-back", mid - S(66), Glyphs.Left, "One frame back (,)", () => p.Step(-1));
        Do("frame-on", mid + S(30), Glyphs.Right, "One frame on (.)", () => p.Step(1));
        Do("to-end", mid + S(70), Glyphs.End, "To the end of your cut (End)", () => p.Seek(to - 1.0 / p.Fps));
        var o = new RectangleF(mid - S(20), y - S(1), S(40), S(40));
        float a = Ease("play~", Hot("play"));
        using (var b = new SolidBrush(Held("play") ? Theme.AccentDown : Theme.Mix(Theme.AccentButton, Theme.AccentHover, a))) g.FillEllipse(b, o);
        Glyph(g, p.Playing ? Glyphs.Pause : Glyphs.Play, Color.White, Rectangle.Round(o));
        Hit("play", Rectangle.Round(o), p.Toggle, p.Playing ? "Pause (Space)" : "Play (Space)");

        // Whatever fits between those and the edge
        var end = new Rectangle(r.Right - S(36), y + S(2), S(36), S(34));
        Button(g, "full", end, "", () => Whole(true), Look.Quiet, Glyphs.Full, tip: "Fill the screen (F)");
        int free = end.X - S(4) - (mid + S(110)), lw = Math.Min(free - S(38), S(112));
        if (lw < S(44)) lw = 0;
        if (free >= S(34)) Button(g, "mute", new Rectangle(end.X - S(4) - lw - S(34), y + S(2), S(34), S(34)), "", Mute, Look.Quiet, p.Loudness <= 0 ? Glyphs.Mute : Glyphs.Volume, tip: p.Loudness <= 0 ? "Unmute" : "Mute");
        if (lw > 0) Slider(g, "loudness", new Rectangle(end.X - S(4) - lw, y, lw, h), Math.Sqrt(p.Loudness), Loud);
    }

    // ---- timeline ----

    Bitmap? strip;
    volatile bool more;   // there are new pictures for it
    (double, double, int, int) stripFor;
    double span => Math.Max(0.001, seeTo - seeFrom);
    Rectangle rail;

    double TimeAt(int x) => Math.Clamp(seeFrom + (x - rail.X) * span / rail.Width, 0, player!.Length);
    float XOf(double t) => (float)(rail.X + (t - seeFrom) / span * rail.Width);
    double Snap(double t) => Math.Round(t * player!.Fps) / player.Fps;

    void Timeline(Graphics g, Rectangle r)
    {
        var p = player!;
        // What stays, in numbers
        bool cut = from > 0.001 || to < p.Length - 0.001;
        var keep = cut ? $"Keeping {Stamp(from)} to {Stamp(to)}, {Stamp(to - from)} long" : "Drag the ends to trim. Scroll to zoom in.";
        Write(g, keep, Theme.Small, cut ? Theme.TextMain : Theme.Text2, new Rectangle(r.X, r.Y, r.Width - S(210), S(26)));
        Button(g, "end-here", new Rectangle(r.Right - S(90), r.Y - S(1), S(90), S(27)), "End here", () => SetEnd(p.Position), Look.Quiet, tip: "Cut everything after this moment (O)");
        Button(g, "start-here", new Rectangle(r.Right - S(188), r.Y - S(1), S(94), S(27)), "Start here", () => SetStart(p.Position), Look.Quiet, tip: "Cut everything before this moment (I)");

        int grip = S(12), film = S(56), wave = S(24);
        rail = new Rectangle(r.X + grip, r.Y + S(32), r.Width - grip * 2, film + wave);
        if (p.Playing && !Busy && !Held("strip")) Follow(p.Position);

        // Pictures and sound, drawn once and kept until something about them changes
        var now = (seeFrom, seeTo, rail.Width, rail.Height);
        if (strip == null || stripFor != now || more) { more = false; strip?.Dispose(); strip = Strip(rail.Width, film, wave); stripFor = now; }
        var clip = g.Save();
        using (var shape = Theme.Round(rail, S(6))) g.SetClip(shape);
        g.DrawImageUnscaled(strip, rail.Location);
        float x0 = Math.Clamp(XOf(from), rail.X, rail.Right), x1 = Math.Clamp(XOf(to), rail.X, rail.Right);
        using (var dim = new SolidBrush(Color.FromArgb(Theme.Current.Dark ? 175 : 150, Theme.Current.Dark ? Color.Black : Theme.Window)))
        {
            g.FillRectangle(dim, rail.X, rail.Y, x0 - rail.X, rail.Height);
            g.FillRectangle(dim, x1, rail.Y, rail.Right - x1, rail.Height);
        }
        g.Restore(clip);

        Hit("strip", Rectangle.Inflate(rail, 0, S(4)), drag: m => { p.Seek(Snap(TimeAt(m.X))); }, wheel: Zoom, cursor: Cursors.Default);

        // The part that's kept, with a handle at each end
        using (var edge = new SolidBrush(Theme.Accent))
        {
            g.FillRectangle(edge, x0, rail.Y - S(2), x1 - x0, S(3));
            g.FillRectangle(edge, x0, rail.Bottom - S(1), x1 - x0, S(3));
            void Handle(string id, float x, bool start, Action<double> set)
            {
                if (start ? from < seeFrom - 0.001 : to > seeTo + 0.001) return;   // out of sight
                var h = new RectangleF(start ? x - grip : x, rail.Y - S(2), grip, rail.Height + S(4));
                bool on = Hot(id) || Held(id);
                Theme.Fill(g, on ? Theme.AccentHover : Theme.Accent, h, S(5));
                g.FillRectangle(edge, start ? h.Right - S(4) : h.X, h.Y, S(4), h.Height);
                if (on) { using var hb = new SolidBrush(Theme.AccentHover); g.FillRectangle(hb, start ? h.Right - S(4) : h.X, h.Y, S(4), h.Height); }
                Theme.Fill(g, Color.FromArgb(230, 255, 255, 255), new RectangleF(h.X + h.Width / 2 - S(1), h.Y + h.Height / 2 - S(9), S(2), S(18)), S(1));
                Hit(id, Rectangle.Round(RectangleF.Inflate(h, S(4), S(3))), drag: m => set(TimeAt(m.X + (start ? grip / 2 : -grip / 2))), cursor: Cursors.SizeWE, wheel: Zoom);
            }
            Handle("in", x0, true, SetStart);
            Handle("out", x1, false, SetEnd);
        }

        float px = XOf(p.Position);
        if (px >= rail.X - 1 && px <= rail.Right + 1)
        {
            var c = Theme.Current.Dark ? Color.White : Color.Black;
            using var b = new SolidBrush(c);
            g.FillRectangle(b, px - S(1), rail.Y - S(5), S(2), rail.Height + S(10));
            g.FillEllipse(b, px - S(5), rail.Y - S(9), S(10), S(10));
        }

        if (span < p.Length - 0.01)
        {
            var bar = new Rectangle(rail.X, rail.Bottom + S(6), rail.Width, S(5));
            Theme.Fill(g, Theme.Track, bar, S(3));
            float w = (float)Math.Max(S(20), bar.Width * span / p.Length), x = bar.X + (float)((bar.Width - w) * seeFrom / Math.Max(0.001, p.Length - span));
            Theme.Fill(g, Hot("pan") || Held("pan") ? Theme.Text2 : Theme.Text3, new RectangleF(x, bar.Y, w, bar.Height), S(3));
            Hit("pan", Rectangle.Inflate(bar, 0, S(5)), drag: m => See((m.X - bar.X) / (double)bar.Width * p.Length - span / 2, span), cursor: Cursors.Default);
        }
    }

    Bitmap Strip(int width, int film, int wave)
    {
        var p = player!;
        var b = new Bitmap(width, film + wave, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.Clear(Theme.Field);
        var f = this.film;
        int tile = Math.Max(S(16), film * p.Width / p.Height);
        if (f != null)
            for (int x = 0; x < width; x += tile)
            {
                double t = seeFrom + (x + tile / 2.0) / width * span;
                if (f.Pictures[Math.Clamp((int)(t / p.Length * f.Pictures.Length), 0, f.Pictures.Length - 1)] is { } i) lock (i) g.DrawImage(i, x, 0, tile, film);
            }
        using (var back = new SolidBrush(Theme.Card)) g.FillRectangle(back, 0, film, width, wave);
        if (f != null)
        {
            // Loudness as bars, quiet things made visible too
            using var bar = new SolidBrush(Theme.Mix(Theme.Card, Theme.Accent, 0.75f));
            int step = S(3), each = Math.Max(1, step - S(1));
            for (int x = 0; x < width; x += step)
            {
                int a = (int)((seeFrom + x * span / width) / p.Length * f.Levels.Length), z = (int)((seeFrom + (x + step) * span / width) / p.Length * f.Levels.Length);
                float most = 0;
                for (int i = Math.Max(0, a); i <= z && i < f.Levels.Length; i++) most = Math.Max(most, f.Levels[i]);
                float h = Math.Max(1, MathF.Sqrt(Math.Min(1, most)) * (wave - S(4)));
                g.FillRectangle(bar, x, film + (wave - h) / 2, each, h);
            }
        }
        return b;
    }

    void SetStart(double t) { from = Math.Clamp(Snap(t), 0, Math.Max(0, to - Shortest)); player!.From = from; player.Seek(from); Invalidate(); }
    void SetEnd(double t) { to = Math.Clamp(t >= player!.Length - 0.5 / player.Fps ? player.Length : Snap(t), Math.Min(player.Length, from + Shortest), player.Length); player.To = to; player.Seek(to - 1.0 / player.Fps); Invalidate(); }

    void See(double start, double length)
    {
        length = Math.Clamp(length, Math.Min(2, player!.Length), player.Length);
        seeFrom = Math.Clamp(start, 0, player.Length - length);
        seeTo = seeFrom + length;
        Invalidate();
    }

    void Zoom(int delta)
    {
        double at = TimeAt(Pointer.X), k = Math.Pow(0.8, delta / 120.0), length = Math.Clamp(span * k, Math.Min(2, player!.Length), player.Length);
        See(at - (at - seeFrom) * length / span, length);
    }

    /// <summary>Turns the page when playing runs out of what's in sight.</summary>
    void Follow(double t) { if (t > seeTo && seeTo < player!.Length - 0.01 || t < seeFrom - 0.05) { seeFrom = Math.Clamp(t - span * 0.05, 0, player!.Length - span); seeTo = seeFrom + stripSpan(); } }
    double stripSpan() => stripFor.Item2 > stripFor.Item1 ? stripFor.Item2 - stripFor.Item1 : player!.Length;

    // ---- the panel ----

    void Panel(Graphics g, Rectangle r)
    {
        Card(g, r);
        int x = r.X + S(18), w = r.Width - S(36), by = r.Bottom - S(18) - S(40);
        // In a small window not all of it fits, so everything but the buttons scrolls
        int y = BeginScroll(g, new Rectangle(r.X, r.Y + S(6), r.Width, Math.Max(1, by - S(8) - r.Y - S(6)))) + S(8);
        if (player is { } p)
        {
            Write(g, "Sound", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
            y += S(28);
            void Loud(string name, string label, double most)
            {
                double v = VolumeOf(name);
                Button(g, "mute:" + label, new Rectangle(x - S(6), y + S(3), S(34), S(34)), "", () => { if (!muted.Remove(name)) muted.Add(name); Volumes(); }, Look.Quiet, v == 0 ? Glyphs.Mute : Glyphs.Volume, tip: v == 0 ? "Unmute" : "Mute", tint: v == 0 ? Theme.Red : null);
                Write(g, label, Theme.Small, v == 0 ? Theme.Text3 : Theme.TextMain, new Rectangle(x + S(34), y, w - S(90), S(20)));
                Write(g, v == 0 ? "Off" : $"{v * 100:0}%", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(20)), Theme.Right);
                Slider(g, "volume:" + label, new Rectangle(x + S(26), y + S(18), w - S(20), S(24)), v / most, k => { muted.Remove(name); var n = Math.Round(k * most * 20) / 20; volume[name] = Math.Abs(n - 1) < 0.04 * most ? 1 : n; Volumes(); }, mark: 1 / most);
                y += S(41);
            }
            if (p.Sounds.Count == 0) { Write(g, "Nothing to hear in this clip", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(24))); y += S(28); }
            else Loud(Everything, "Everything", 3);
            if (p.Sounds.Count > 1) foreach (var t in p.Sounds) Loud(t.Name, t.Name == "" ? "Other sound" : t.Name, 2);
            y += S(8);

            if (keys != null)
            {
                Write(g, "Keyboard and mouse", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w - S(50), S(24)));
                Toggle(g, "keys-on", new Rectangle(x, y, w, S(24)), !keysOff, on => { keysOff = !on; Invalidate(); });
                Write(g, keysOff ? "Won't be in what you save" : "Drag it where you want it", Theme.Small, Theme.Text2, new Rectangle(x, y + S(22), w, S(20)));
                y += S(54);
            }
        }

        Write(g, "Zoom", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
        if (Zoomed) { int bw = WidthOf("Back to 100%", Theme.Strong) + S(20); Button(g, "zoom-off", new Rectangle(x + w + S(8) - bw, y - S(2), bw, S(28)), "Back to 100%", () => ZoomTo(1, video.Location), Look.Quiet); }
        else Write(g, "Scroll on the picture", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(24)), Theme.Right);
        y += S(28);
        Slider(g, "zoom", new Rectangle(x - S(8), y, w - S(38), S(24)), Math.Log(ZoomedBy) / Math.Log(MostZoom), v => ZoomTo(MathF.Pow(MostZoom, (float)v), new(video.X + video.Width / 2, video.Y + video.Height / 2)));
        Write(g, $"{ZoomedBy * 100:0}%", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(24)), Theme.Right);
        y += S(34);

        Write(g, "Crop", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
        y += S(30);
        y = Chips(g, "shape", x, y, w, 3, [.. Shapes.Select(s => s.Name)], Array.FindIndex(Shapes, s => s.Name == shape), i => Shape(Shapes[i].Name)) + S(10);

        if (player != null)
        {
            Write(g, "File size", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
            y += S(30);
            long[] limits = [0, 10, 50, 500];
            int now = Array.FindIndex(limits, l => l * 1_000_000 == maxBytes);
            y = Chips(g, "limit", x, y, w, 3, ["Original", "10 MB", "50 MB", "500 MB", now < 0 ? $"{maxBytes / 1e6:0.#} MB" : "Other..."], now < 0 ? 4 : now, i =>
            {
                if (i < 4) { maxBytes = limits[i] * 1_000_000; Invalidate(); return; }
                AskText("How big may it get, in MB?", now < 0 ? $"{maxBytes / 1e6:0.#}" : "25", "Set", t => { if (double.TryParse(t.Replace("MB", "", StringComparison.OrdinalIgnoreCase).Trim(), out var mb) && mb is >= 0.5 and <= 100_000) { maxBytes = (long)(mb * 1e6); Invalidate(); } else Say("That's not a size I can use"); });
            }) + S(4);
            var (text, warn) = SizeText();
            y += Paragraph(g, text, Theme.Small, warn ? Theme.Warning : Theme.Text2, x, y, w) + S(8);
        }
        var seen = ScrollView;
        EndScroll(g, y);
        if (y > seen.Bottom) using (var line = new Pen(Theme.Line)) g.DrawLine(line, r.X, seen.Bottom, r.Right - 1, seen.Bottom);

        bool worth = Edited || WithKeys;
        int back = Edited ? S(46) : 0;
        if (back > 0) Button(g, "undo", new Rectangle(x, by, S(40), S(40)), "", Undo, glyph: Glyphs.Undo, tip: "Undo everything");
        Button(g, "save", new Rectangle(x + back, by, w - back, S(40)), "Save", Save, Look.Primary, Glyphs.Save, worth, tip: worth ? "Ctrl+S" : "Nothing's changed yet");
    }

    int Chips(Graphics g, string id, int x, int y, int w, int columns, string[] items, int picked, Action<int> pick)
    {
        int gap = S(6), cw = (w - gap * (columns - 1)) / columns, h = S(32);
        for (int i = 0; i < items.Length; i++)
        {
            int k = i;
            var r = new Rectangle(x + i % columns * (cw + gap), y + i / columns * (h + gap), cw, h);
            var me = id + i;
            float on = Ease(me, i == picked), hot = Ease(me + "~", Hot(me));
            Theme.Fill(g, Theme.Mix(Theme.Mix(Theme.Button, Theme.ButtonHover, hot), Theme.AccentButton, on), r, S(8));
            Write(g, items[i], Theme.SmallStrong, Theme.Mix(Theme.Mix(Theme.Text2, Theme.TextMain, hot), Color.White, on), r, Theme.Center);
            Hit(me, r, () => pick(k));
        }
        return y + ((items.Length + columns - 1) / columns) * (h + gap);
    }

    void Volumes() { foreach (var t in player!.Sounds) player.Volume[t.Name] = VolumeOf(t.Name); player.Overall = (float)VolumeOf(Everything); Invalidate(); }

    /// <summary>What the file will be like.</summary>
    (string Text, bool Warn) SizeText()
    {
        var p = player!;
        double length = to - from;
        if (maxBytes > 0)
        {
            var c = Final;
            var fit = Exporter.Plan(c.Width, c.Height, p.Fps, length, maxBytes, VolumeOf(Everything) > 0 && p.Sounds.Any(t => VolumeOf(t.Name) > 0));
            var who = maxBytes switch { 10_000_000 => "Fits Discord without Nitro. ", 50_000_000 => "Fits Discord with Nitro Basic. ", 500_000_000 => "Fits Discord with Nitro. ", _ => "" };
            return fit.Rough ? ($"{who}That's a lot of clip for so little space, so it'll look rough. Trim it shorter for a better picture.", true) : ($"{who}It'll be {fit.Text}, with all sound in one track.", false);
        }
        int a = Math.Clamp((int)(from * p.Fps), 0, sizes.Length - 1), z = Math.Clamp((int)(to * p.Fps), a, sizes.Length - 1);
        double bytes = sizes[z] - sizes[a], sound = VolumeOf(Everything) == 0 ? 0 : p.File.Tracks.Count(t => !t.Video && !t.Unused && VolumeOf(t.Name) > 0) * 24_000 * length;
        if (Cropped) bytes *= crop.Width * crop.Height / ((double)p.Width * p.Height);
        return ($"About {Bytes((long)(bytes + sound))}{(Cropped || Zoomed || WithKeys ? "" : ", exactly the same picture quality")}.", false);
    }

    void Undo()
    {
        volume.Clear(); muted.Clear(); shape = "Off"; maxBytes = 0; keysOff = false; keysAt = null;
        zoom = new(0, 0, SourceWidth, SourceHeight);
        if (player != null) { from = 0; to = player.Length; player.From = 0; player.To = to; Volumes(); }
        Invalidate();
    }

    // ---- saving ----

    void Save()
    {
        if (!Edited && !WithKeys || Busy) return;
        player?.Pause();
        Ask("Save your edit", "Replace the original with it, or keep both? A replaced original goes to the Recycle Bin." + (WithKeys ? " The keyboard and mouse become part of the picture. Only the original lets you move them again." : ""),
            ("Cancel", Look.Normal, null), ("Replace original", Look.Normal, () => Go(true)), ("New copy", Look.Primary, () => Go(false)));
    }

    async void Go(bool replace)
    {
        if (picture != null) { SavePicture(replace); return; }
        var target = replace ? clip.Path + ".new" : Library.Free(Path.GetDirectoryName(clip.Path)!, CopyName(), ".mp4");
        if (await Make("Saving", clip.Path, Changes(), target)) Finish(target, replace);
    }

    /// <summary>Everything that was changed here.</summary>
    Edit.Edit Changes()
    {
        var e = new Edit.Edit
        {
            From = from, To = to >= player!.Length - 0.001 ? 0 : to, MaxBytes = maxBytes, Overall = VolumeOf(Everything),
            Zoom = Zoomed ? zoom : null, Crop = Cropped ? CropPixels() : null, Keys = WithKeys ? KeysSpot : null,
        };
        foreach (var t in player.Sounds) e.Volume[t.Name] = VolumeOf(t.Name);
        return e;
    }

    string CopyName() => clip.Name + (clip.Name.Contains(" edited", StringComparison.Ordinal) ? "" : " edited");

    void SavePicture(bool replace)
    {
        var target = replace ? clip.Path + ".new" : Library.Free(Path.GetDirectoryName(clip.Path)!, CopyName(), ".png");
        try { using var b = FinalPicture(); b.Save(target, ImageFormat.Png); }
        catch (Exception e) when (e is IOException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException) { Log.Error("Saving a picture", e); Say("Couldn't save it"); return; }
        Finish(target, replace);
    }

    /// <summary>The screenshot, zoomed and cropped.</summary>
    Bitmap FinalPicture()
    {
        var c = shape == "Off" ? new RECT(0, 0, picture!.Width, picture.Height) : CropPixels();
        if (!Zoomed) return picture!.Clone(new Rectangle(c.Left, c.Top, c.Width, c.Height), PixelFormat.Format24bppRgb);
        float k = zoom.Width / picture!.Width;
        return Scaled(new(zoom.X + c.Left * k, zoom.Y + c.Top * k, c.Width * k, c.Height * k), new(c.Width, c.Height));
    }

    /// <summary>The new file is complete. Puts it in its place and goes back to the list.</summary>
    void Finish(string made, bool replace)
    {
        string? note = null;
        try
        {
            File.SetCreationTime(made, File.GetCreationTime(clip.Path));
            if (replace)
            {
                Close();   // lets go of the original
                if (Trash(clip.Path)) { File.Move(made, clip.Path); made = clip.Path; }
                else
                {
                    var free = Library.Free(Path.GetDirectoryName(clip.Path)!, CopyName(), Path.GetExtension(clip.Path));
                    File.Move(made, free); made = free;
                    note = "The original couldn't be moved to the Recycle Bin, so this is a new copy next to it.";
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Putting the edited clip in place", e); note = $"It's saved as {Path.GetFileName(made)}."; }
        if (made != clip.Path) Store.Favorites.Set([made], false);   // a star from a file that had this name before isn't its own
        Store.Scan();
        Window.Back().Saved(made, note);
    }

    // ---- leaving ----

    void GoBack() => LeaveFor(() => Window.Back());

    /// <summary>Asks first if there's something to lose.</summary>
    public void LeaveFor(Action go)
    {
        if (Busy) { Say("Still saving, one moment"); return; }
        if (!Edited) { go(); return; }
        player?.Pause();
        Ask("Leave without saving?", "What you changed here is gone then. The clip itself stays as it was.", ("Leave", Look.Normal, go), ("Keep editing", Look.Primary, null));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (Busy) return true;
        if (Asking || Typing) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.Escape when Window.Full: Whole(false); return true;
            case Keys.F or Keys.F11: Whole(!Window.Full); return true;
            case Keys.Escape: GoBack(); return true;
            case Keys.Control | Keys.S: Save(); return true;
            case Keys.Control | Keys.C: CopyThis(); return true;
            case Keys.Delete: Delete(clip, () => { Close(); Window.Back(); }); return true;
        }
        if (player is not { } p) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.Space or Keys.K: p.Toggle(); break;
            case Keys.Left: p.Seek(p.Position - 1); break;
            case Keys.Right: p.Seek(Math.Min(p.Position + 1, p.Length - 1.0 / p.Fps)); break;
            case Keys.Oemcomma or Keys.Shift | Keys.Left: p.Step(-1); break;
            case Keys.OemPeriod or Keys.Shift | Keys.Right: p.Step(1); break;
            case Keys.Home: p.Seek(from); break;
            case Keys.End: p.Seek(to - 1.0 / p.Fps); break;
            case Keys.I: SetStart(p.Position); break;
            case Keys.O: SetEnd(p.Position); break;
            default: return base.ProcessCmdKey(ref msg, key);
        }
        if (Window.Full) Rouse(true);
        return true;
    }

    /// <summary>Copies it the way it looks here.</summary>
    void CopyThis()
    {
        if (picture == null && player == null) return;
        if (!Changed && !WithKeys) { CopyFile(clip.Path, clip.Picture); return; }
        if (picture == null) { player!.Pause(); CopyWith(clip, Changes()); return; }
#if SELFTEST
        if (Copied != null) { using var c = FinalPicture(); Copied(c); return; }
#endif
        try { using var b = FinalPicture(); Clipboard.SetImage(b); Say("Copied. Paste it wherever you want."); }
        catch (System.Runtime.InteropServices.ExternalException e) { Log.Error("Copying", e); Say("Couldn't copy that"); }
    }

#if SELFTEST
    public RectangleF ZoomNow => zoom;

    /// <summary>A few changes, for a picture of the page with something going on.</summary>
    public void Try(string what)
    {
        if (what == "editor") { SetStart(2.4); SetEnd(9.7); muted.Add("Mic"); volume["Discord"] = 0.6; maxBytes = 10_000_000; Volumes(); player!.Seek(4.7); }
        if (what is "overlay" or "zoomed") player!.Seek(9);
        if (what == "zoomed") ZoomTo(2.6f, new(video.X + video.Width * 0.62f, video.Y + video.Height * 0.4f));
        if (what is "vertical" or "picture") { Shape(what == "vertical" ? "9:16" : "1:1"); if (what == "vertical") Shape("4:3"); player?.Seek(3); }
    }
#endif

    /// <summary>Lets go of the file.</summary>
    void Close()
    {
        film?.Dispose(); film = null;
        player?.Dispose(); player = null;
        picture?.Dispose(); picture = null;
        gone = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Close(); strip?.Dispose(); strip = null; view?.Dispose(); still.Dispose(); if (hidden) Cursor.Show(); }
        base.Dispose(disposing);
    }
}
