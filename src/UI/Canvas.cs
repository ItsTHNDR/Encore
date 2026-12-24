using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace Encore.UI;

public enum Look { Normal, Primary, Red, Quiet }

/// <summary>
/// A page that draws itself, buttons and all. Everything is described while drawing: a button is drawn and says what a
/// click on it does in the same line. No child controls means no flicker and one look everywhere.
/// </summary>
public abstract class Canvas : Control
{
    sealed class Spot
    {
        public required string Id;
        public Rectangle R;
        public Action? Click, Dropped, Double;
        public Action<Point>? Drag, Menu;
        public Action<int>? Wheel;
        public Cursor? Cursor;
        public string? Tip;
    }

    readonly List<Spot> spots = [];
    Rectangle dirty;
    bool partly;
    readonly Dictionary<string, float> eased = [];
    readonly HashSet<string> easedNow = [];
    readonly System.Windows.Forms.Timer frames = new() { Interval = 15 }, tipTimer = new() { Interval = 550 };
    readonly ToolTip tip = new() { UseAnimation = false, UseFading = false };
    long lastFrame;
    float step = 1;
    string? hot, held, barDrag;
    Rectangle view;
    int scroll, contentHeight, barFrom, barScroll;
    protected bool Moving { get; private set; }
    /// <summary>Where the mouse was the last time it did something here.</summary>
    protected Point Pointer { get; private set; }

    /// <summary>How much bigger than normal this monitor shows things.</summary>
    protected float K => this.Zoom();
    protected int S(float v) => (int)Math.Round(v * K);

    protected Canvas()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        frames.Tick += (_, _) => { if (Visible) Invalidate(); else frames.Stop(); };
        tipTimer.Tick += (_, _) => { tipTimer.Stop(); ShowTip(); };
        hush.Tick += (_, _) => { hush.Stop(); saying = false; Invalidate(); };
    }

    /// <summary>Paints everything. Called whenever anything might have changed.</summary>
    protected abstract void Draw(Graphics g);

    /// <summary>Everything is painted.</summary>
    protected virtual void Drawn() { }

    /// <summary>What covers the whole page for a while, if anything does.</summary>
    protected virtual void DrawCover(Graphics g) { }

    protected virtual Color Back => Theme.Window;

#if SELFTEST
    /// <summary>How long drawing took lately, in ms.</summary>
    public sealed class PaintTimes
    {
        readonly List<double> all = [];
        public void Add(double ms) { Count++; if (all.Count > 500) all.RemoveAt(0); all.Add(ms); }
        public void Clear() { all.Clear(); Count = 0; }
        public int Count { get; private set; }
        public double Typical => all.Count == 0 ? 0 : all.Order().ElementAt(all.Count / 2);
        public override string ToString() => all.Count == 0 ? "never" : $"{Typical:0.0} ms, at worst {all.Max():0.0} ms, {all.Count} times";
    }
    public new readonly PaintTimes Paint = new();
    public Rectangle? Where(string id) => spots.FindLast(s => s.Id == id)?.R;
    public IEnumerable<string> Ids => spots.Select(s => s.Id);

    public bool DragBy(string id, int dx, int dy)
    {
        if (Where(id) is not { } r) return false;
        var p = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        MouseEventArgs At(Point q) => new(MouseButtons.Left, 1, q.X, q.Y, 0);
        pretend = new(p.X + dx, p.Y + dy);
        OnMouseMove(At(p)); OnMouseDown(At(p));
        for (int i = 1; i <= 4 && (dx | dy) != 0; i++) OnMouseMove(At(new Point(p.X + dx * i / 4, p.Y + dy * i / 4)));
        OnMouseUp(At(new Point(p.X + dx, p.Y + dy)));
        return true;
    }
    public bool Press(string id) => DragBy(id, 0, 0);

    /// <summary>A double click, with everything Windows sends for one.</summary>
    public bool Twice(string id)
    {
        if (!Press(id) || Where(id) is not { } r) return false;
        MouseEventArgs e = new(MouseButtons.Left, 2, r.X + r.Width / 2, r.Y + r.Height / 2, 0);
        OnMouseDown(e); OnMouseDoubleClick(e); OnMouseUp(e);
        return true;
    }

    /// <summary>Moves the mouse to where nothing is.</summary>
    public void Nowhere() { pretend = new(1, 1); OnMouseMove(new(MouseButtons.None, 0, 1, 1, 0)); }

    /// <summary>Moves the mouse there.</summary>
    public void Hover(string id) { if (Where(id) is { } r) { pretend = new(r.X + r.Width / 2, r.Y + r.Height / 2); OnMouseMove(new(MouseButtons.None, 0, pretend.Value.X, pretend.Value.Y, 0)); } }

    /// <summary>Turns the wheel over a part of it.</summary>
    public bool Roll(string id, int delta, float across = 0.5f, float down = 0.5f)
    {
        if (Where(id) is not { } r) return false;
        pretend = new(r.X + (int)(r.Width * across), r.Y + (int)(r.Height * down));
        OnMouseWheel(new(MouseButtons.None, 0, r.X + (int)(r.Width * across), r.Y + (int)(r.Height * down), delta));
        return true;
    }

    public TextBox? Field => typing ?? question?.Box;
#endif

    protected override void OnPaint(PaintEventArgs e)
    {
#if SELFTEST
        long t0 = Stopwatch.GetTimestamp();
        try { PaintAll(e); } finally { Paint.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); }
    }

    void PaintAll(PaintEventArgs e)
    {
#endif
        var g = e.Graphics;
        g.Clear(Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        long now = Stopwatch.GetTimestamp();
        step = lastFrame == 0 ? 1 : Math.Clamp((float)((now - lastFrame) / (double)Stopwatch.Frequency / 0.12), 0, 1);
        lastFrame = now;
        dirty = e.ClipRectangle;
        partly = spots.Count > 0 && !dirty.Contains(ClientRectangle);   // just a video frame: what can be clicked is still where it was
        if (!partly) { spots.Clear(); easedNow.Clear(); }
        Moving = false;
        view = default;
        Draw(g);
        DrawCover(g);
        if (question != null) DrawQuestion(g);
        DrawSaid(g);
        Drawn();
        if (!partly) foreach (var gone in eased.Keys.Except(easedNow).ToList()) eased.Remove(gone);
        if (Moving) { if (!frames.Enabled) frames.Start(); } else { frames.Stop(); lastFrame = 0; }
        // What's under the mouse may have moved
        if (held == null && hot != null && IsHandleCreated && Visible) { var was = hot; Track(Mouse); if (was != hot) Invalidate(); }
    }

#if SELFTEST
    Point? pretend;   // tests bring a mouse of their own
    Point Mouse => pretend ?? PointToClient(MousePosition);
#else
    Point Mouse => PointToClient(MousePosition);
#endif

    /// <summary>Whether this part has to be drawn again. Only worth asking for parts that cost something.</summary>
    protected bool Dirty(Rectangle r) => dirty.IntersectsWith(r);

    /// <summary>Goes smoothly to 1 while on, back to 0 while not.</summary>
    protected float Ease(string id, bool on)
    {
        float to = on ? 1 : 0;
        easedNow.Add(id);
        if (!eased.TryGetValue(id, out float v)) { eased[id] = to; return to; }
        if (v != to) { v = v < to ? Math.Min(to, v + step) : Math.Max(to, v - step); eased[id] = v; if (v != to) Moving = true; }
        return v * v * (3 - 2 * v);
    }

    protected bool Hot(string id) => hot == id && (held == null || held == id) && Enabled;
    protected bool Held(string id) => held == id;

    // ---- what can be clicked ----

    protected void Hit(string id, Rectangle r, Action? click = null, string? tip = null, Cursor? cursor = null, Action<Point>? drag = null, Action? dropped = null, Action<int>? wheel = null, Action<Point>? menu = null, Action? twice = null)
    {
        if (partly) return;
        if (view != default) r = Rectangle.Intersect(r, view);
        if (r.Width <= 0 || r.Height <= 0) return;
        spots.Add(new Spot { Id = id, R = r, Click = click, Drag = drag, Dropped = dropped, Wheel = wheel, Menu = menu, Double = twice, Tip = tip, Cursor = cursor ?? (click != null || drag != null ? Cursors.Hand : null) });
    }

    Spot? At(Point p) { for (int i = spots.Count - 1; i >= 0; i--) if (spots[i].R.Contains(p)) return spots[i]; return null; }
    Spot? ById(string? id) => id == null ? null : spots.FindLast(s => s.Id == id);

    void Track(Point p)
    {
        var s = ClientRectangle.Contains(p) ? At(p) : null;
        if (s?.Id == hot) return;
        hot = s?.Id;
        Cursor = s?.Cursor ?? Cursors.Default;
        tip.Hide(this);
        tipTimer.Stop();
        if (s?.Tip != null) tipTimer.Start();
    }

    void ShowTip()
    {
        if (ById(hot) is not { Tip: { } t } s || held != null) return;
        // Under it, or over it if the screen ends there
        bool room = PointToScreen(new(0, s.R.Bottom)).Y + S(36) < Screen.FromControl(this).Bounds.Bottom;
        tip.Show(t, this, s.R.Left, room ? s.R.Bottom + S(6) : s.R.Top - S(30), 4000);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Pointer = e.Location;
        if (barDrag != null) { ScrollTo(barScroll + (int)((e.Y - barFrom) * (long)Math.Max(1, contentHeight) / Math.Max(1, barHeight))); return; }
        if (held != null) { ById(held)?.Drag?.Invoke(e.Location); return; }
        var was = hot;
        Track(e.Location);
        if (was != hot) Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (held == null && hot != null) { hot = null; tip.Hide(this); tipTimer.Stop(); Invalidate(); } }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Pointer = e.Location;
        Focus();
        tip.Hide(this); tipTimer.Stop();
        Track(e.Location);
        if (e.Button != MouseButtons.Left || At(e.Location) is not { } s) return;
        held = s.Id;
        Capture = true;
        s.Drag?.Invoke(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (barDrag != null) { barDrag = null; Invalidate(); }
        if (e.Button == MouseButtons.Right) { At(e.Location)?.Menu?.Invoke(e.Location); return; }
        if (e.Button != MouseButtons.Left || held == null) return;
        var s = ById(held);
        held = null;
        Capture = false;
        Track(e.Location);
        Invalidate();
        s?.Dropped?.Invoke();
        if (s?.Click != null && s.R.Contains(e.Location)) s.Click();
    }

    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture && held != null) { var s = ById(held); held = null; s?.Dropped?.Invoke(); Invalidate(); } }

    /// <summary>The first click already did what a click does. The second one does only this.</summary>
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || At(e.Location) is not { Double: { } twice } s) return;
        held = null;
        s.Dropped?.Invoke();
        twice();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Pointer = e.Location;
        for (int i = spots.Count - 1; i >= 0; i--) if (spots[i].Wheel != null && spots[i].R.Contains(e.Location)) { spots[i].Wheel!(e.Delta); return; }
        ScrollTo(scroll - e.Delta * S(90) / 120);
    }

    // ---- a word at the bottom ----

    string said = "";
    bool saying;
    readonly System.Windows.Forms.Timer hush = new() { Interval = 2600 };

    /// <summary>Tells something at the bottom of the page for a moment.</summary>
    public void Say(string text) { said = text; saying = true; hush.Stop(); hush.Start(); Invalidate(); }

#if SELFTEST
    public string Said => said;
#endif

    void DrawSaid(Graphics g)
    {
        float a = Ease("said", saying);
        if (a <= 0 || said == "") return;
        int w = WidthOf(said, Theme.Strong) + S(40), h = S(42);
        var r = new Rectangle((Width - w) / 2, Height - S(24) - SaidAbove - h + (int)(S(14) * (1 - a)), w, h);
        OnTop(g, "said", Rectangle.Inflate(r, S(9), S(9)), (said, a), g =>
        {
            for (int i = 4; i > 0; i--) Theme.Fill(g, Color.FromArgb((int)(14 * a), 0, 0, 0), Rectangle.Inflate(r, S(i * 2), S(i * 2)), S(12 + i * 2));
            Theme.Fill(g, Color.FromArgb((int)(255 * a), Theme.Mix(Theme.Card, Theme.TextMain, 0.09f)), r, S(12));
            if (a > 0.4f) Write(g, said, Theme.Strong, Theme.TextMain, r, Theme.Center);
        });
    }

    /// <summary>How much room has to stay free under it.</summary>
    protected virtual int SaidAbove => 0;

    // ---- on top of a picture ----

    bool glass;   // drawing on something see-through right now

    /// <summary>
    /// Draws something that can lie over a playing clip. That one is on the window by itself, so what's over it has to be
    /// as well. look says everything it depends on: while that's the same it doesn't have to be drawn again.
    /// </summary>
    protected virtual void OnTop(Graphics g, string id, Rectangle r, object look, Action<Graphics> draw) => draw(g);

    /// <summary>A see-through picture of this part of the page.</summary>
    protected Bitmap Glass(Rectangle r, Action<Graphics> draw)
    {
        var b = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.TranslateTransform(-r.X, -r.Y);
        glass = true;
        try { draw(g); } finally { glass = false; }
        return b;
    }

    /// <summary>Dims the page so far. Nothing on it can be clicked until this isn't called anymore.</summary>
    protected void Cover(Graphics g, Action? click = null)
    {
        if (!partly) spots.Clear();
        using (var dim = new SolidBrush(Color.FromArgb(Theme.Current.Dark ? 150 : 90, 0, 0, 0))) g.FillRectangle(dim, ClientRectangle);
        Hit("cover", ClientRectangle, click ?? (() => { }), cursor: Cursors.Default);
    }

    /// <summary>A box in the middle of the covered page.</summary>
    protected Rectangle Box(Graphics g, int width, int height)
    {
        int w = Math.Min(width, Width - S(40));
        var r = new Rectangle((Width - w) / 2, (Height - height) / 2, w, height);
        for (int i = 5; i > 0; i--) Theme.Fill(g, Color.FromArgb(16, 0, 0, 0), Rectangle.Inflate(r, S(i * 2), S(i * 2)), S(14 + i * 2));
        Theme.Fill(g, Theme.Card, r, S(14));
        Theme.Outline(g, Theme.Line, r, S(14), Math.Max(1, K));
        Hit("box", r, () => { }, cursor: Cursors.Default);
        return r;
    }

    // ---- questions ----

    sealed record Question(string Title, string Text, (string Text, Look Look, Action? Do)[] Buttons, TextBox? Box);
    Question? question;

    /// <summary>Asks something in the middle of the page. The last button is the one Enter picks, Esc picks none.</summary>
    protected void Ask(string title, string text, params (string Text, Look Look, Action? Do)[] buttons) { Unask(); question = new(title, text, buttons, null); Focus(); Invalidate(); }

    /// <summary>Asks for a bit of text.</summary>
    protected void AskText(string title, string value, string ok, Action<string> done)
    {
        Unask();
        var box = new TextBox { Text = value, BorderStyle = BorderStyle.None, BackColor = Theme.Field, ForeColor = Theme.TextMain, Font = Theme.At(Theme.Body, K) };
        void Go() { var t = box.Text.Trim(); Unask(); if (t.Length > 0) done(t); }
        question = new(title, "", [("Cancel", Look.Normal, null), (ok, Look.Primary, Go)], box);
        box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Go(); } else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Unask(); } };
        Controls.Add(box);
        box.Focus(); box.SelectAll();
        Invalidate();
    }

    protected bool Asking => question != null;

    TextBox? typing;
    protected bool Typing => typing != null;

    /// <summary>Types over a piece of text right where it is. Enter takes it. Esc or going somewhere else leaves it as it was.</summary>
    protected void TypeOver(Rectangle r, string value, Action<string> done)
    {
        StopTyping();
        var box = new TextBox { Text = value, BorderStyle = BorderStyle.None, BackColor = Theme.Field, ForeColor = Theme.TextMain, Font = Theme.At(Theme.Strong, K) };
        box.Bounds = new Rectangle(r.X + S(8), r.Y + (r.Height - box.PreferredHeight) / 2, r.Width - S(12), box.PreferredHeight);
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Escape)) return;
            e.SuppressKeyPress = true;
            var t = box.Text.Trim();
            StopTyping();
            Focus();
            if (e.KeyCode == Keys.Enter && t != "") done(t);
        };
        box.LostFocus += (_, _) => { if (typing == box) StopTyping(); };
        typing = box;
        Controls.Add(box);
        box.Focus(); box.SelectAll();
        Invalidate();
    }

    void StopTyping()
    {
        if (typing is not { } b) return;
        typing = null;
        Controls.Remove(b);
        if (IsHandleCreated) BeginInvoke(b.Dispose); else b.Dispose();   // it may still be in the middle of telling us
        Invalidate();
    }

    void Unask() { if (question?.Box is { } b) { Controls.Remove(b); b.Dispose(); } question = null; Invalidate(); }

    void DrawQuestion(Graphics g)
    {
        var q = question!;
        Cover(g, Unask);
        int w = Math.Min(S(440), Width - S(40)), pad = S(22), inner = w - pad * 2;
        int text = q.Text == "" ? 0 : Theme.ParagraphHeight(q.Text, Theme.At(Theme.Body, K), inner) + S(14);
        int h = pad + S(26) + S(10) + text + (q.Box != null ? S(38) + S(14) : 0) + S(4) + S(36) + pad;
        var r = Box(g, w, h);
        int y = r.Y + pad;
        Write(g, q.Title, Theme.Heading, Theme.TextMain, new Rectangle(r.X + pad, y, inner, S(26)));
        y += S(36);
        if (text > 0) { Paragraph(g, q.Text, Theme.Body, Theme.Text2, r.X + pad, y, inner); y += text; }
        if (q.Box is { } box)
        {
            var f = new Rectangle(r.X + pad, y, inner, S(38));
            Theme.Fill(g, Theme.Field, f, S(8));
            box.Bounds = new Rectangle(f.X + S(12), f.Y + (f.Height - box.PreferredHeight) / 2, f.Width - S(24), box.PreferredHeight);
            y += S(52);
        }
        y += S(4);
        int x = r.Right - pad;
        for (int i = q.Buttons.Length - 1; i >= 0; i--)
        {
            var (t, look, act) = q.Buttons[i];
            int bw = Math.Max(S(84), ButtonWidth(t));
            x -= bw;
            Button(g, "ask" + i, new Rectangle(x, y, bw, S(36)), t, () => { if (q.Box == null) Unask(); if (act != null) act(); else Unask(); }, look);
            x -= S(10);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (question is { Box: null } q)
        {
            if (key == Keys.Escape) { Unask(); return true; }
            if (key == Keys.Enter) { Unask(); q.Buttons[^1].Do?.Invoke(); return true; }
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    // ---- scrolling ----

    int barHeight;

    /// <summary>
    /// Starts a part of the page that scrolls. Returns where its top is now. Call EndScroll with where the content ended;
    /// anything drawn after that stays put and covers what scrolled under it.
    /// </summary>
    protected int BeginScroll(Graphics g, Rectangle area)
    {
        view = area;
        g.SetClip(area);
        return area.Top - scroll;
    }

    protected Rectangle ScrollView => view;
    protected int ScrollPosition => scroll;

    protected void EndScroll(Graphics g, int bottom)
    {
        var area = view;
        contentHeight = bottom - (area.Top - scroll);
        g.ResetClip();
        view = default;
        barHeight = area.Height;
        int most = Math.Max(0, contentHeight - area.Height);
        if (scroll > most) { scroll = most; Moving = true; }
        if (most == 0) return;
        float h = Math.Max(S(32), area.Height * (float)area.Height / contentHeight), y = area.Top + (area.Height - h) * scroll / most;
        var bar = new Rectangle(area.Right - S(12), (int)y, S(12), (int)h);
        bool on = Hot("scrollbar") || barDrag != null;
        Theme.Fill(g, on ? Theme.Text3 : Theme.Mix(Back, Theme.Text3, 0.45f), new RectangleF(bar.Right - S(on ? 8 : 6), bar.Y + S(2), S(on ? 6 : 4), bar.Height - S(4)), S(3));
        Hit("scrollbar", bar, cursor: Cursors.Default, drag: p => { if (barDrag == null) { barDrag = "scrollbar"; barFrom = p.Y; barScroll = scroll; } }, dropped: () => barDrag = null);
    }

    public void ScrollBy(int d) => ScrollTo(scroll + d);

    protected void ScrollTo(int v)
    {
        v = Math.Clamp(v, 0, Math.Max(0, contentHeight - barHeight));
        if (v == scroll) return;
        scroll = v;
        tip.Hide(this);
        Invalidate();
    }

    // ---- drawing helpers ----

    protected void Write(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags = Theme.Left)
    {
        if (glass) { Theme.TextOnGlass(g, s, Theme.At(f, K), c, r, flags); return; }
        if (view != default) flags |= TextFormatFlags.PreserveGraphicsClipping;
        Theme.Text(g, s, Theme.At(f, K), c, r, flags);
    }

    protected int WidthOf(string s, Font f) => Theme.Width(s, Theme.At(f, K));

    protected int Paragraph(Graphics g, string s, Font f, Color c, int x, int y, int width)
    {
        var font = Theme.At(f, K);
        int h = Theme.ParagraphHeight(s, font, width);
        TextRenderer.DrawText(g, s, font, new Rectangle(x, y, width, h + S(2)), c, TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping);
        return h;
    }

    protected void Glyph(Graphics g, string glyph, Color c, Rectangle r, Font? f = null)
    {
        if (glyph is Glyphs.Full or Glyphs.Unfull) { int n = S(16); Theme.Brackets(g, c, new RectangleF(r.X + (r.Width - n) / 2f, r.Y + (r.Height - n) / 2f, n, n), glyph == Glyphs.Unfull); }
        else if (glass) Theme.TextOnGlass(g, glyph, Theme.At(f ?? Theme.Icons, K), c, r, Theme.Center);
        else TextRenderer.DrawText(g, glyph, Theme.At(f ?? Theme.Icons, K), r, c, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping);
    }

    protected void Card(Graphics g, Rectangle r, Color? c = null) => Theme.Fill(g, c ?? Theme.Card, r, S(12));

    // ---- controls ----

    protected int ButtonWidth(string text, string? glyph = null) => text == "" ? S(36) : WidthOf(text, Theme.Strong) + S(32) + (glyph != null ? S(24) : 0);

    /// <param name="drawn">It's on a picture that was made before: only says where it is and what it does.</param>
    protected void Button(Graphics g, string id, Rectangle r, string text, Action click, Look look = Look.Normal, string? glyph = null, bool enabled = true, string? tip = null, Color? tint = null, bool drawn = false)
    {
        float h = Ease(id + "~", enabled && Hot(id));
        if (drawn) { if (enabled) Hit(id, r, click, tip); return; }
        bool down = enabled && Held(id);
        var (rest, over, press, fg) = look switch
        {
            Look.Primary => (Theme.AccentButton, Theme.AccentHover, Theme.AccentDown, Color.White),
            Look.Red => (Theme.Red, Theme.RedHover, Theme.RedDown, Color.White),
            Look.Quiet => (Color.Empty, Theme.ButtonHover, Theme.ButtonDown, Theme.Text2),
            _ => (Theme.Button, Theme.ButtonHover, Theme.ButtonDown, Theme.TextMain),
        };
        if (!enabled) { fg = Theme.Text3; rest = look == Look.Quiet ? Color.Empty : Theme.Mix(Theme.Card, Theme.Button, 0.6f); }
        else if (look == Look.Quiet && h > 0) fg = Theme.Mix(fg, Theme.TextMain, h);
        if (tint is { } t && enabled) fg = t;
        if (rest != Color.Empty || h > 0)
        {
            var bg = down ? press : rest == Color.Empty ? Color.FromArgb((int)(255 * h), over) : Theme.Mix(rest, over, h);
            Theme.Fill(g, bg, r, S(8));
        }
        if (text == "") Glyph(g, glyph!, fg, r, glyph == Glyphs.Close ? Theme.IconsSmall : null);
        else if (glyph == null) Write(g, text, Theme.Strong, fg, r, Theme.Center);
        else
        {
            int w = WidthOf(text, Theme.Strong), x = r.X + (r.Width - w - S(24)) / 2;
            Glyph(g, glyph, fg, new Rectangle(x, r.Y, S(18), r.Height));
            Write(g, text, Theme.Strong, fg, new Rectangle(x + S(24), r.Y, w + S(6), r.Height));
        }
        if (enabled) Hit(id, r, click, tip);
        else if (tip != null) Hit(id, r, tip: tip, cursor: Cursors.Default);
    }

    /// <summary>On/off switch, right-aligned in r.</summary>
    protected void Toggle(Graphics g, string id, Rectangle r, bool on, Action<bool> set, bool enabled = true)
    {
        int w = S(42), h = S(24);
        var t = new Rectangle(r.Right - w, r.Y + (r.Height - h) / 2, w, h);
        float a = Ease(id, on), o = Ease(id + "~", enabled && Hot(id));
        var off = Theme.Mix(Theme.Track, Theme.Text3, 0.35f + o * 0.2f);
        var c = Theme.Mix(off, Theme.Mix(Theme.AccentButton, Theme.AccentHover, o), a);
        Theme.Fill(g, enabled ? c : Theme.Mix(c, Theme.Card, 0.6f), t, h / 2f);
        float d = h - S(6), x = t.X + S(3) + (w - S(6) - d) * a;
        using var b = new SolidBrush(enabled ? Color.White : Theme.Mix(Color.White, Theme.Card, 0.5f));
        g.FillEllipse(b, x, t.Y + S(3), d, d);
        if (enabled) Hit(id, Rectangle.Inflate(t, S(6), S(6)), () => set(!on));
    }

    /// <summary>value and set work from 0 to 1. done is called when the mouse lets go.</summary>
    protected void Slider(Graphics g, string id, Rectangle r, double value, Action<double> set, Action? done = null, bool enabled = true, Color? color = null, double? mark = null)
    {
        int d = S(16), pad = d / 2;
        float y = r.Y + r.Height / 2f, x0 = r.X + pad, w = r.Width - d, x = x0 + (float)(Math.Clamp(value, 0, 1) * w);
        Theme.Fill(g, Theme.Track, new RectangleF(x0, y - S(2), w, S(4)), S(2));
        if (mark is { } m) Theme.Fill(g, Theme.Text3, new RectangleF(x0 + (float)(m * w) - S(1), y - S(6), S(2), S(12)), 1);
        var c = enabled ? color ?? Theme.Accent : Theme.Text3;
        Theme.Fill(g, c, new RectangleF(x0, y - S(2), x - x0, S(4)), S(2));
        float grow = Ease(id + "~", enabled && (Hot(id) || Held(id))) * S(2);
        using (var ring = new SolidBrush(Theme.Card)) g.FillEllipse(ring, x - pad - S(2) - grow / 2, y - pad - S(2) - grow / 2, d + S(4) + grow, d + S(4) + grow);
        using (var b = new SolidBrush(enabled ? Theme.Mix(c, Color.White, 0.15f) : Theme.Text3)) g.FillEllipse(b, x - pad + S(1) - grow / 2, y - pad + S(1) - grow / 2, d - S(2) + grow, d - S(2) + grow);
        if (enabled) Hit(id, r, drag: p => { set(Math.Clamp((p.X - x0) / Math.Max(1.0, w), 0, 1)); Invalidate(); }, dropped: done, wheel: null);
    }

    protected int SegmentsWidth(string[] items) => items.Sum(i => WidthOf(i, Theme.SmallStrong) + S(28)) + S(8);

    /// <summary>A few choices next to each other, one of them picked.</summary>
    protected void Segments(Graphics g, string id, Rectangle r, string[] items, int picked, Action<int> pick, bool enabled = true)
    {
        Theme.Fill(g, Theme.Field, r, S(9));
        int pad = S(4), x = r.X + pad, extra = Math.Max(0, r.Width - SegmentsWidth(items)) / Math.Max(1, items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            int k = i, w = WidthOf(items[i], Theme.SmallStrong) + S(28) + extra;
            var s = new Rectangle(x, r.Y + pad, w, r.Height - pad * 2);
            var me = id + i;
            float on = Ease(me, i == picked), h = Ease(me + "~", enabled && Hot(me));
            if (on > 0) Theme.Fill(g, Color.FromArgb((int)(255 * on), enabled ? Theme.AccentButton : Theme.Track), s, S(6));
            Write(g, items[i], Theme.SmallStrong, !enabled ? Theme.Text3 : Theme.Mix(Theme.Mix(Theme.Text2, Theme.TextMain, h), Color.White, on), s, Theme.Center);
            if (enabled && i != picked) Hit(me, s, () => pick(k));
            x += w;
        }
    }

    /// <summary>A button that opens a list to pick from.</summary>
    protected void Choice(Graphics g, string id, Rectangle r, string text, Func<IEnumerable<(string Text, bool Picked, Action Pick)>> items, bool enabled = true)
    {
        float h = Ease(id + "~", enabled && Hot(id));
        Theme.Fill(g, Theme.Mix(Theme.Button, Theme.ButtonHover, h), r, S(8));
        Write(g, text, Theme.Body, enabled ? Theme.TextMain : Theme.Text3, new Rectangle(r.X + S(12), r.Y, r.Width - S(40), r.Height));
        Glyph(g, Glyphs.Down, Theme.Text2, new Rectangle(r.Right - S(28), r.Y, S(18), r.Height), Theme.IconsSmall);
        if (enabled) Hit(id, r, () => OpenMenu(items(), new Point(r.X, r.Bottom + S(4)), r.Width));
    }

    protected void OpenMenu(IEnumerable<(string Text, bool Picked, Action Pick)> items, Point at, int width = 0)
    {
        var m = new ContextMenuStrip { Renderer = new MenuLook(), Font = Theme.At(Theme.Body, K), ShowCheckMargin = true, ShowImageMargin = false };
        foreach (var (t, on, pick) in items)
        {
            if (t == "-") { m.Items.Add(new ToolStripSeparator()); continue; }
            m.Items.Add(new ToolStripMenuItem(t, null, (_, _) => pick()) { Checked = on, Padding = new Padding(0, S(3), 0, S(3)) });
        }
        if (width > 0) m.MinimumSize = new Size(width, 0);
        m.Closed += (_, _) => BeginInvoke(m.Dispose);
        m.Show(this, at);
    }

    /// <summary>Keys drawn like keys. Returns the width, or 0 if they don't fit in the room there is.</summary>
    protected int KeyCaps(Graphics g, string combo, int x, int y, int height, bool right = false, Color? face = null, Color? ink = null, int room = int.MaxValue)
    {
        var keys = combo == "" ? ["not set"] : combo.EndsWith("++") ? [.. combo[..^2].Split('+'), "+"] : combo.Split('+');
        int gap = S(4), total = keys.Sum(k => WidthOf(k, Theme.SmallStrong) + S(14)) + gap * (keys.Length - 1);
        if (total > room) return 0;
        if (right) x -= total;
        foreach (var k in keys)
        {
            int w = WidthOf(k, Theme.SmallStrong) + S(14);
            var r = new Rectangle(x, y, w, height);
            Theme.Fill(g, face ?? Theme.Field, r, S(5));
            Write(g, k, Theme.SmallStrong, combo == "" ? Theme.Text3 : ink ?? Theme.Text2, r, Theme.Center);
            x += w + gap;
        }
        return total;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (!Visible) { hot = held = null; tip.Hide(this); } }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { frames.Dispose(); tipTimer.Dispose(); hush.Dispose(); tip.Dispose(); }
        base.Dispose(disposing);
    }
}
