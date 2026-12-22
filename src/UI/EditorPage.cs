using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Encore.Capture;
using Encore.Core;
using Encore.Edit;
using Encore.Interop;

namespace Encore.UI;

/// <summary>One clip: watch it, trim it, turn tracks up or down, crop it, make it small enough for Discord. Screenshots can be cropped here too.</summary>
sealed class EditorPage : ClipCanvas
{
    const double Shortest = 0.2;
    const int Smallest = 160;   // the graphics card can't encode less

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
    string shape = "Off";
    RectangleF crop;   // in the clip's own pixels
    long maxBytes;

    double seeFrom, seeTo;   // the part of the clip the timeline shows
    long[] sizes = [];       // bytes of video before each frame
    CancellationTokenSource? saving;
    double progress;

    public bool Busy => saving != null;
    /// <summary>It's decided: no more questions about unsaved changes.</summary>
    public bool Leaving { get; set; }
    public bool Edited => player != null && (from > 0.001 || to < player.Length - 0.001 || player.Sounds.Any(t => VolumeOf(t.Name) != 1) || maxBytes > 0) || Cropped;
    bool Cropped => shape != "Off" && (crop.Width < SourceWidth - 1 || crop.Height < SourceHeight - 1);
    int SourceWidth => player?.Width ?? picture?.Width ?? 0;
    int SourceHeight => player?.Height ?? picture?.Height ?? 0;
    double VolumeOf(string track) => muted.Contains(track) ? 0 : volume.GetValueOrDefault(track, 1);

    public EditorPage(MainWindow window, ClipStore store, Clip c) : base(window, store)
    {
        clip = c;
        if (c.Picture)
            try { using var s = new FileStream(c.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var i = Image.FromStream(s); picture = new Bitmap(i); }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException or UnauthorizedAccessException) { trouble = "This picture can't be opened"; Log.Error("Opening a picture", e); }
        else Load();
    }

    async void Load()
    {
        ClipPlayer? p = null;
        long[]? before = null;
        try
        {
            p = await Task.Run(() =>
            {
                var made = new ClipPlayer(clip.Path, new Size(640, 360));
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
        p.Loudness = (float)Window.Loudness;
        p.Changed += NewFrame;
        int h = S(56), w = Math.Max(S(16), h * p.Width / p.Height);
        film = new Filmstrip(p.File, Math.Clamp((int)(p.Length / 2), 12, 90), w, h, 3000);
        film.Changed += () => { strip = null; NewFrame(); };
        Invalidate();
        Focus();
    }

    volatile bool refreshing;
    Rectangle left;

    /// <summary>A new frame. Only what moves is drawn again.</summary>
    void NewFrame()
    {
        if (refreshing || gone) return;
        refreshing = true;
        try { BeginInvoke(() => { refreshing = false; if (!gone) if (left != default && saving == null) Invalidate(left); else Invalidate(); }); }
        catch (InvalidOperationException) { refreshing = false; }
    }

    // ---- the page ----

    protected override void Draw(Graphics g)
    {
        int pad = S(24), side = S(292), top = S(66);
        var panel = new Rectangle(Width - pad - side, top, side, Height - top - pad);
        int lw = panel.X - S(18) - pad;
        left = new Rectangle(0, top - S(2), panel.X - S(4), Height - top + S(2));

        if (Dirty(new Rectangle(0, 0, Width, top - S(3)))) Bar(g, pad, top);
        bool ready = player != null || picture != null;
        int below = player != null ? S(54) + S(122) : 0;
        var stage = new Rectangle(pad, top, lw, Math.Max(S(80), Height - top - pad - below));
        if (Dirty(left))
        {
            Stage(g, stage, ready);
            if (player != null)
            {
                Transport(g, new Rectangle(pad, stage.Bottom + S(6), lw, S(48)));
                Timeline(g, new Rectangle(pad, stage.Bottom + S(54), lw, S(122)));
            }
        }
        if (ready && Dirty(panel)) Panel(g, panel);

        if (saving == null) return;
        Cover(g);
        var b = Box(g, S(380), S(150));
        int x = b.X + S(24), w = b.Width - S(48);
        Write(g, "Saving...", Theme.Heading, Theme.TextMain, new Rectangle(x, b.Y + S(20), w, S(28)));
        Write(g, $"{progress * 100:0}%", Theme.Strong, Theme.Text2, new Rectangle(x, b.Y + S(20), w, S(28)), Theme.Right);
        Theme.Fill(g, Theme.Track, new RectangleF(x, b.Y + S(62), w, S(6)), S(3));
        Theme.Fill(g, Theme.Accent, new RectangleF(x, b.Y + S(62), Math.Max(S(6), (float)(w * progress)), S(6)), S(3));
        Button(g, "cancel", new Rectangle(b.Right - S(24) - S(90), b.Bottom - S(20) - S(36), S(90), S(36)), "Cancel", () => saving?.Cancel());
    }

    void Bar(Graphics g, int pad, int top)
    {
        Button(g, "back", new Rectangle(pad - S(6), S(17), S(36), S(36)), "", GoBack, Look.Quiet, Glyphs.Back, tip: "Back (Esc)");
        int x = pad + S(42), bx = Width - pad;
        Write(g, TitleOf(clip), Theme.Heading, Theme.TextMain, new Rectangle(x, S(13), Width - x - S(200), S(24)));
        var about = $"{KindName(clip.Kind)}, {Day(clip.When)} {clip.When:h:mm tt} \u00b7 {(SourceWidth > 0 ? $"{SourceWidth}x{SourceHeight}{(player != null ? $", {player.Fps} fps" : "")} \u00b7 " : "")}{Bytes(clip.Size)}";
        Write(g, about, Theme.Small, Theme.Text2, new Rectangle(x, S(36), Width - x - S(200), S(20)));
        void Tool(string id, string glyph, string tip, Action click) { bx -= S(38); Button(g, id, new Rectangle(bx, S(17), S(36), S(36)), "", click, Look.Quiet, glyph, tip: tip); }
        Tool("delete", Glyphs.Delete, "Delete", () => Delete(clip, () => { Close(); Window.Back(); }));
        Tool("rename", Glyphs.Rename, "Rename", () => Rename(clip, p => Window.Reopen(p)));
        Tool("copy", Glyphs.Copy, "Copy the file, to paste it into Discord", () => CopyFile(clip));
        Tool("folder", Glyphs.Folder, "Open where it's saved", () => Reveal(clip.Path));
    }

    // ---- the picture ----

    RectangleF video;

    void Stage(Graphics g, Rectangle r, bool ready)
    {
        var black = Theme.Current.Dark ? Color.FromArgb(6, 6, 8) : Color.FromArgb(28, 28, 32);
        Theme.Fill(g, black, r, S(10));
        if (!ready || trouble != null || player?.Problem != null)
        {
            var text = trouble ?? player?.Problem ?? "Opening...";
            if (trouble != null) Glyph(g, Glyphs.Warning, Theme.Text3, new Rectangle(r.X, r.Y + r.Height / 2 - S(44), r.Width, S(40)), Theme.IconsBig);
            Write(g, text, Theme.Strong, Theme.Hex("#A1A1AD"), r, Theme.Center);
            return;
        }
        var fit = Scaler.Fit(SourceWidth, SourceHeight, r.Width, r.Height);
        var at = new Rectangle(r.X + fit.Left, r.Y + fit.Top, Math.Max(2, fit.Width), Math.Max(2, fit.Height));
        video = at;
        if (player != null)
        {
            // Big windows get a slightly softer preview instead of a stuttering one
            double most = Math.Min(1, 1600.0 / at.Width);
            player.Resize(most == 1 ? at.Size : new Size((int)(at.Width * most), (int)(at.Height * most)));
            g.InterpolationMode = InterpolationMode.Bilinear;
            player.Paint(g, at);
        }
        else { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(picture!, at); }

        if (shape != "Off") { CropBox(g, at); return; }
        if (player == null) return;
        Hit("video", at, player.Toggle);
        float a = Ease("big", !player.Playing && Hot("video"));
        if (a > 0)
        {
            int n = S(64);
            var o = new RectangleF(at.X + (at.Width - n) / 2f, at.Y + (at.Height - n) / 2f, n, n);
            using (var b = new SolidBrush(Color.FromArgb((int)(170 * a), 0, 0, 0))) g.FillEllipse(b, o);
            if (a > 0.5f) Glyph(g, Glyphs.Play, Color.White, Rectangle.Round(o), Theme.IconsBig);
        }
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
        float k = at.Width / (float)SourceWidth;
        var c = new RectangleF(at.X + crop.X * k, at.Y + crop.Y * k, crop.Width * k, crop.Height * k);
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

        Hit("crop", Rectangle.Round(c), drag: p => DragCrop(0, 0, p), dropped: () => grab = null, cursor: Cursors.SizeAll);
        int n = S(18), t = S(4);
        using var grip = new SolidBrush(Theme.Accent);
        void Edge(string id, float x, float y, int ex, int ey, Cursor cursor)
        {
            float w = ex == 0 ? S(26) : ey == 0 ? t : 0, h = ey == 0 ? S(26) : ex == 0 ? t : 0;
            if (w > 0) g.FillRectangle(grip, x - w / 2, y - h / 2, w, h);
            else
            {
                // An L in the corner
                float l = S(16);
                g.FillRectangle(grip, ex < 0 ? x - t / 2f : x - l + t / 2f, y - t / 2f, l, t);
                g.FillRectangle(grip, x - t / 2f, ey < 0 ? y - t / 2f : y - l + t / 2f, t, l);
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

        var r = CropPixels();
        var text = $"{r.Width}x{r.Height}";
        int tw = WidthOf(text, Theme.SmallStrong) + S(14);
        var tag = new Rectangle((int)c.X + S(10), (int)c.Y + S(10), tw, S(24));
        if (c.Width > tw + S(20) && c.Height > S(50)) { Theme.Fill(g, Color.FromArgb(170, 0, 0, 0), tag, S(6)); Write(g, text, Theme.SmallStrong, Color.White, tag, Theme.Center); }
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

    static string Stamp(double s) { int t = (int)Math.Round(Math.Max(0, s) * 10); return t < 36000 ? $"{t / 600}:{t / 10 % 60:00}.{t % 10}" : $"{t / 36000}:{t / 600 % 60:00}:{t / 10 % 60:00}.{t % 10}"; }

    void Transport(Graphics g, Rectangle r)
    {
        var p = player!;
        int mid = r.X + r.Width / 2, y = r.Y + S(4), h = S(38);
        var time = Stamp(p.Position);
        int w = WidthOf(time, Theme.Strong);
        Write(g, time, Theme.Strong, Theme.TextMain, new Rectangle(r.X, y, w + S(4), h));
        Write(g, "/ " + Stamp(p.Length), Theme.Body, Theme.Text2, new Rectangle(r.X + w + S(8), y, S(110), h));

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

        int lw = Math.Clamp(r.Right - mid - S(106) - S(40), S(44), S(112));   // a bit shorter in a small window
        Glyph(g, p.Loudness <= 0 ? Glyphs.Mute : Glyphs.Volume, Theme.Text2, new Rectangle(r.Right - lw - S(26), y, S(22), h));
        Slider(g, "loudness", new Rectangle(r.Right - lw, y, lw, h), Math.Sqrt(p.Loudness), v => { p.Loudness = (float)(v * v); Window.Loudness = p.Loudness; });
    }

    // ---- timeline ----

    Bitmap? strip;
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
        if (p.Playing && saving == null && Held("strip") == false) Follow(p.Position);

        // Pictures and sound, drawn once and kept until something about them changes
        var now = (seeFrom, seeTo, rail.Width, rail.Height);
        if (strip == null || stripFor != now) { strip?.Dispose(); strip = Strip(rail.Width, film, wave); stripFor = now; }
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
        double at = TimeAt(PointToClient(MousePosition).X), k = Math.Pow(0.8, delta / 120.0), length = Math.Clamp(span * k, Math.Min(2, player!.Length), player.Length);
        See(at - (at - seeFrom) * length / span, length);
    }

    /// <summary>Turns the page when playing runs out of what's in sight.</summary>
    void Follow(double t) { if (t > seeTo && seeTo < player!.Length - 0.01 || t < seeFrom - 0.05) { seeFrom = Math.Clamp(t - span * 0.05, 0, player!.Length - span); seeTo = seeFrom + stripSpan(); } }
    double stripSpan() => stripFor.Item2 > stripFor.Item1 ? stripFor.Item2 - stripFor.Item1 : player!.Length;

    // ---- the panel ----

    void Panel(Graphics g, Rectangle r)
    {
        Card(g, r);
        int x = r.X + S(18), w = r.Width - S(36), y = r.Y + S(14);
        if (player is { } p)
        {
            Write(g, "Sound", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
            y += S(28);
            if (p.Sounds.Count == 0) { Write(g, "This clip has none", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(24))); y += S(28); }
            foreach (var t in p.Sounds)
            {
                var name = t.Name;
                double v = VolumeOf(name);
                Button(g, "mute:" + name, new Rectangle(x - S(6), y + S(3), S(34), S(34)), "", () => { if (!muted.Remove(name)) muted.Add(name); Volumes(); }, Look.Quiet, v == 0 ? Glyphs.Mute : Glyphs.Volume, tip: v == 0 ? "Unmute" : "Mute", tint: v == 0 ? Theme.Red : null);
                Write(g, name == "All" || name == "" ? "Everything" : name, Theme.Small, v == 0 ? Theme.Text3 : Theme.TextMain, new Rectangle(x + S(34), y, w - S(90), S(20)));
                Write(g, v == 0 ? "Off" : $"{v * 100:0}%", Theme.Small, Theme.Text2, new Rectangle(x, y, w, S(20)), Theme.Right);
                Slider(g, "volume:" + name, new Rectangle(x + S(26), y + S(18), w - S(20), S(24)), v / 2, k => { muted.Remove(name); var n = Math.Round(k * 40) / 20; volume[name] = Math.Abs(n - 1) < 0.08 ? 1 : n; Volumes(); }, mark: 0.5);
                y += S(46);
            }
            y += S(8);
        }

        Write(g, "Crop", Theme.Strong, Theme.TextMain, new Rectangle(x, y, w, S(24)));
        y += S(30);
        y = Chips(g, "shape", x, y, w, 3, [.. Shapes.Select(s => s.Name)], Array.FindIndex(Shapes, s => s.Name == shape), i => Shape(Shapes[i].Name)) + S(14);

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
            y += Paragraph(g, text, Theme.Small, warn ? Theme.Warning : Theme.Text2, x, y, w);
        }

        int by = r.Bottom - S(18) - S(40);
        bool changed = Edited;
        Button(g, "save", new Rectangle(x, by, w, S(40)), "Save", Save, Look.Primary, Glyphs.Save, changed, tip: changed ? "Ctrl+S" : "Nothing's changed yet");
        if (changed && by - S(40) > y) Button(g, "undo", new Rectangle(x, by - S(40), w, S(34)), "Undo everything", Undo, Look.Quiet, Glyphs.Undo);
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

    void Volumes() { foreach (var t in player!.Sounds) player.Volume[t.Name] = VolumeOf(t.Name); Invalidate(); }

    /// <summary>What the file will be like.</summary>
    (string Text, bool Warn) SizeText()
    {
        var p = player!;
        double length = to - from;
        if (maxBytes > 0)
        {
            var c = shape == "Off" ? new RECT(0, 0, p.Width, p.Height) : CropPixels();
            var fit = Exporter.Plan(c.Width, c.Height, p.Fps, length, maxBytes, p.Sounds.Any(t => VolumeOf(t.Name) > 0));
            var who = maxBytes switch { 10_000_000 => "Fits Discord without Nitro. ", 50_000_000 => "Fits Discord with Nitro Basic. ", 500_000_000 => "Fits Discord with Nitro. ", _ => "" };
            return fit.Rough ? ($"{who}That's a lot of clip for so little space, so it'll look rough. Trim it shorter for a better picture.", true) : ($"{who}It'll be {fit.Text}, with all sound in one track.", false);
        }
        int a = Math.Clamp((int)(from * p.Fps), 0, sizes.Length - 1), z = Math.Clamp((int)(to * p.Fps), a, sizes.Length - 1);
        double bytes = sizes[z] - sizes[a], sound = p.File.Tracks.Count(t => !t.Video && VolumeOf(t.Name) > 0) * 24_000 * length;
        if (Cropped) bytes *= crop.Width * crop.Height / ((double)p.Width * p.Height);
        return ($"About {Bytes((long)(bytes + sound))}{(Cropped ? "" : ", exactly the same picture quality")}.", false);
    }

    void Undo()
    {
        volume.Clear(); muted.Clear(); shape = "Off"; maxBytes = 0;
        if (player != null) { from = 0; to = player.Length; player.From = 0; player.To = to; Volumes(); }
        Invalidate();
    }

    // ---- saving ----

    void Save()
    {
        if (!Edited || Busy) return;
        player?.Pause();
        Ask("Save your edit", "Replace the original with it, or keep both? A replaced original goes to the Recycle Bin.",
            ("Cancel", Look.Normal, null), ("Replace original", Look.Normal, () => Go(true)), ("New copy", Look.Primary, () => Go(false)));
    }

    async void Go(bool replace)
    {
        if (picture != null) { SavePicture(replace); return; }
        var edit = new Edit.Edit { From = from, To = to >= player!.Length - 0.001 ? 0 : to, MaxBytes = maxBytes, Crop = Cropped ? CropPixels() : null };
        foreach (var t in player.Sounds) edit.Volume[t.Name] = VolumeOf(t.Name);
        var folder = Path.GetDirectoryName(clip.Path)!;
        var target = replace ? clip.Path + ".new" : Library.Free(folder, CopyName(), ".mp4");
        saving = new CancellationTokenSource();
        progress = 0;
        Invalidate();
        Exception? wrong = null;
        var done = new TaskCompletionSource();
        new Thread(() =>
        {
            Com.RoInitialize(1);
            try { Exporter.Run(clip.Path, edit, target, p => { progress = p; NewFrame(); }, saving.Token); }
            catch (Exception e) { wrong = e; }
            done.SetResult();
        }) { IsBackground = true, Name = "Saving an edit" }.Start();
        await done.Task;
        bool cancelled = saving.IsCancellationRequested;
        saving.Dispose(); saving = null;
        Invalidate();
        if (wrong != null)
        {
            try { File.Delete(target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (cancelled) { Say("Cancelled, nothing was saved"); return; }
            Log.Error("Saving an edit", wrong);
            Ask("That didn't work", wrong is InvalidOperationException ? wrong.Message : wrong is IOException ? "The file couldn't be written. Is the drive full?" : "The clip couldn't be saved. Your original is untouched.", ("OK", Look.Primary, null));
            return;
        }
        Finish(target, replace);
    }

    string CopyName() => clip.Name + (clip.Name.Contains(" edited", StringComparison.Ordinal) ? "" : " edited");

    void SavePicture(bool replace)
    {
        var target = replace ? clip.Path + ".new" : Library.Free(Path.GetDirectoryName(clip.Path)!, CopyName(), ".png");
        try { using var b = CropPicture(); b.Save(target, ImageFormat.Png); }
        catch (Exception e) when (e is IOException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException) { Log.Error("Saving a picture", e); Say("Couldn't save it"); return; }
        Finish(target, replace);
    }

    Bitmap CropPicture()
    {
        var c = shape == "Off" ? new RECT(0, 0, picture!.Width, picture.Height) : CropPixels();
        return picture!.Clone(new Rectangle(c.Left, c.Top, c.Width, c.Height), PixelFormat.Format24bppRgb);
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
        if (Asking) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.Escape: GoBack(); return true;
            case Keys.Control | Keys.S: Save(); return true;
            case Keys.Control | Keys.C: if (picture != null) CopyPicture(); else CopyFile(clip); return true;
            case Keys.Delete: Delete(clip, () => { Close(); Window.Back(); }); return true;
        }
        if (player is not { } p) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.Space or Keys.K: p.Toggle(); return true;
            case Keys.Left: p.Seek(p.Position - 1); return true;
            case Keys.Right: p.Seek(Math.Min(p.Position + 1, p.Length - 1.0 / p.Fps)); return true;
            case Keys.Oemcomma or Keys.Shift | Keys.Left: p.Step(-1); return true;
            case Keys.OemPeriod or Keys.Shift | Keys.Right: p.Step(1); return true;
            case Keys.Home: p.Seek(from); return true;
            case Keys.End: p.Seek(to - 1.0 / p.Fps); return true;
            case Keys.I: SetStart(p.Position); return true;
            case Keys.O: SetEnd(p.Position); return true;
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    void CopyPicture()
    {
        try { using var b = CropPicture(); Clipboard.SetImage(b); Say("Copied. Paste it wherever you want."); }
        catch (System.Runtime.InteropServices.ExternalException e) { Log.Error("Copying", e); Say("Couldn't copy that"); }
    }

#if SELFTEST
    public ClipPlayer? Player => player;

    /// <summary>A few changes, for a picture of the page with something going on.</summary>
    public void Try(string what)
    {
        if (what == "editor") { SetStart(2.4); SetEnd(9.7); muted.Add("Mic"); volume["Discord"] = 0.6; maxBytes = 10_000_000; Volumes(); player!.Seek(4.6); }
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
        if (disposing) { Close(); strip?.Dispose(); strip = null; }
        base.Dispose(disposing);
    }
}
