using System.Drawing.Drawing2D;
using Encore.Core;
using Encore.Stats;

namespace Encore.UI;

/// <summary>The part of the settings about the performance overlay, with a preview that shows what this PC really says.</summary>
sealed partial class SettingsPage
{
    static readonly (PerfItem Item, string Name)[] Numbers =
    [
        (PerfItem.Fps, "FPS"), (PerfItem.Low, "1% low FPS"), (PerfItem.FrameTime, "Frame time"), (PerfItem.GpuUse, "GPU use"), (PerfItem.GpuTemp, "GPU °C"), (PerfItem.GpuClock, "GPU clock"), (PerfItem.GpuPower, "GPU power"),
        (PerfItem.Vram, "VRAM"), (PerfItem.CpuUse, "CPU use"), (PerfItem.CpuTemp, "CPU °C"), (PerfItem.Ram, "RAM"), (PerfItem.Time, "Time"),
    ];
    static readonly string[] Swatches = ["#FFFFFF", "#A9ADB8", "#B9A3FF", "#5AB0FF", "#4DE1E8", "#6BE675", "#FFD84D", "#FF9A3D", "#FF5C5C", "#FF7AC6"];

    // Only while the preview is on screen: this window has its own look at the sensors
    readonly Sensors sensors = new();
    readonly System.Windows.Forms.Timer meter = new() { Interval = 1000 };
    Health? health;
    bool reading, whole = true;
    Rectangle preview, chips;
    Bitmap? scene, numbers;
    string drawnNumbers = "";

    async void Measure()
    {
        if (reading) return;
        reading = true;
        try
        {
            bool first = health == null;
            var h = await Task.Run(() => { lock (sensors) { var r = sensors.Read(); if (!first) return r; Thread.Sleep(250); return sensors.Read(); } });   // shares need a moment to look at
            if (IsDisposed) return;
            bool other = health == null || (health.CpuTemp == null) != (h.CpuTemp == null) || (health.GpuWatts == null) != (h.GpuWatts == null);
            health = h;
            if (other) Invalidate(); else Invalidate(preview);
        }
        catch (Exception e) { Log.Error("Reading the sensors", e); }
        finally { reading = false; }
    }

    void Watch(bool on)
    {
        if (on == meter.Enabled) return;
        meter.Enabled = on;
        if (on) Measure();
    }

    /// <summary>Whether this PC tells it. True as long as nobody looked.</summary>
    bool Told(PerfItem i) => health is not { } h || i switch { PerfItem.GpuUse => h.GpuUse != null, PerfItem.GpuTemp => h.GpuTemp != null, PerfItem.GpuClock => h.GpuMhz != null, PerfItem.GpuPower => h.GpuWatts != null, PerfItem.Vram => h.Vram != null, PerfItem.CpuTemp => h.CpuTemp != null, _ => true };

    void Performance(Graphics g, AppSettings s)
    {
        var p = s.Perf;
        void Set(Action<PerfChoice> change) => window.Link.Set(a => change(a.Perf));
        const int previewHeight = 262, chipHeight = 32, chipGap = 8;

        // The chips take as many lines as they need
        int room = width - S(40), lines = 1, right = 0;
        var spots = new List<Rectangle>();
        foreach (var (_, name) in Numbers)
        {
            int w = WidthOf(name, Theme.SmallStrong) + S(28);
            if (right > 0 && right + w > room) { lines++; right = 0; }
            spots.Add(new(right, (lines - 1) * S(chipHeight + chipGap), w, S(chipHeight)));
            right += w + S(chipGap);
        }
        bool noCpu = p.Items.Contains(PerfItem.CpuTemp) && !Told(PerfItem.CpuTemp);
        const int head = 60;
        int choose = S(head) + lines * S(chipHeight + chipGap) + (noCpu ? S(26) : 0) + S(8);

        Section(g, "Performance overlay", 0, !p.On ? S(RowHeight) : S(RowHeight) * 8 + S(previewHeight) + choose);
        var key = KeyCombo.For(s, Command.PerfOverlay).ToString();
        Switch(g, "perf", "Show performance overlay", $"FPS, temperatures and more in a corner of your game while you play{(key == "" ? "" : $". {key} does it too")}", p.On, (a, v) => a.Perf.On = v);
        if (!p.On) { Watch(false); return; }
        Switch(g, "perf-clips", "Show performance overlay in clips", p.InClips ? "Replays, recordings and screenshots have it too" : "Only you see it. Your clips and screenshots stay clean", p.InClips, (a, v) => a.Perf.InClips = v);

        preview = new Rectangle(x + S(20), y + S(4), width - S(40), S(previewHeight - 34));
        Watch(Visible && ScrollView.IntersectsWith(preview));
        Preview(g, p, preview);
        Write(g, $"{(whole ? "This is how big it is in your game" : "Smaller than in your game, so all of it fits in here")}. The numbers are your PC's right now, only the frames are made up", Theme.Small, Theme.Text3, new Rectangle(preview.X, preview.Bottom + S(4), preview.Width, S(20)));
        y += S(previewHeight);

        int c = y;
        Row(g, "What it shows", "Click what you want to see", 0);
        y = c + S(head);
        chips = new Rectangle(x + S(20), y, room, lines * S(chipHeight + chipGap));
        for (int i = 0; i < Numbers.Length; i++)
        {
            var (item, name) = Numbers[i];
            var r = spots[i]; r.Offset(chips.Location);
            Chip(g, "perf-" + item, r, name, p.Items.Contains(item), Told(item), () => Set(q => { if (!q.Items.Remove(item)) q.Items.Add(item); }),
                item == PerfItem.CpuTemp && health?.CpuTempFrom is { } from ? $"Read by {from}" : Told(item) ? null : item == PerfItem.CpuTemp ? "Needs a program that reads it" : "This graphics card doesn't tell, so it's left out");
        }
        if (noCpu) Write(g, "CPU °C shows up while MSI Afterburner, Core Temp, HWiNFO or AIDA64 is running. Windows only lets drivers read it", Theme.Small, Theme.Warning, new Rectangle(chips.X, chips.Bottom, room, S(22)));
        y = c + choose;

        string[] corners = ["Top left", "Top right", "Bottom left", "Bottom right"];
        bool twice = p.InClips && s.Overlay && s.OverlayCorner == p.Corner;
        Segments(g, "perf-corner", Row(g, "Where", twice ? "The keys you press are in this corner of your clips too" : "The corner of your game", SegmentsWidth(corners), twice ? Theme.Warning : null), corners, (int)p.Corner, i => Set(q => q.Corner = (Media.Corner)i));
        string[] ways = ["Vertical", "Horizontal"];
        Segments(g, "perf-way", Row(g, "Layout", p.Horizontal ? "Everything next to each other in one line" : "Everything below each other", SegmentsWidth(ways)), ways, p.Horizontal ? 1 : 0, i => Set(q => q.Horizontal = i == 1));
        string[] sizes = ["Small", "Medium", "Large"];
        Segments(g, "perf-size", Row(g, "Size", "Goes with the size of your monitor", SegmentsWidth(sizes)), sizes, (int)p.Size, i => Set(q => q.Size = (PerfSize)i));
        Palette(g, "perf-text", "Text color", "What it's called, like FPS and GPU", p.TextColor, v => Set(q => q.TextColor = v));
        Palette(g, "perf-number", "Number color", "How many, how hot and how full", p.NumberColor, v => Set(q => q.NumberColor = v));
        var b = Row(g, "Background opacity", "How dark it is behind the numbers. At 0% there's no background", S(320));
        Slider(g, "perf-back", new Rectangle(b.X, b.Y + S(4), S(262), S(28)), p.Background, v => Set(q => q.Background = Math.Round(v * 20) / 20));
        Write(g, $"{p.Background * 100:0}%", Theme.SmallStrong, Theme.TextMain, new Rectangle(b.Right - S(56), b.Y + S(4), S(56), S(28)), Theme.Right);
    }

    /// <summary>One of many that can be on or off.</summary>
    void Chip(Graphics g, string id, Rectangle r, string text, bool on, bool told, Action click, string? tip)
    {
        float a = Ease(id, on), h = Ease(id + "~", Hot(id));
        var back = Theme.Mix(Theme.Mix(Theme.Field, Theme.ButtonHover, h), Theme.Mix(Theme.AccentButton, Theme.AccentHover, h), a);
        var ink = Theme.Mix(Theme.Mix(Theme.Text2, Theme.TextMain, h), Color.White, a);
        if (!told) { back = Theme.Mix(back, Theme.Card, 0.55f); ink = Theme.Mix(ink, Theme.Card, 0.35f); }
        Theme.Fill(g, back, r, r.Height / 2f);
        Write(g, text, Theme.SmallStrong, ink, r, Theme.Center);
        Hit(id, r, click, tip);
    }

    /// <summary>A few colors to pick from, and one of your own.</summary>
    void Palette(Graphics g, string id, string name, string about, string now, Action<string> set)
    {
        int each = S(31), d = S(22);
        var r = Row(g, name, about, each * (Swatches.Length + 1));
        bool own = !Swatches.Contains(now, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i <= Swatches.Length; i++)
        {
            bool last = i == Swatches.Length, me = last ? own : Swatches[i].Equals(now, StringComparison.OrdinalIgnoreCase);
            var spot = new Rectangle(r.X + i * each + (each - d) / 2, r.Y + (r.Height - d) / 2, d, d);
            var it = id + i;
            float h = Ease(it + "~", Hot(it));
            if (!last || own) { using var b = new SolidBrush(Theme.Hex(last ? now : Swatches[i])); g.FillEllipse(b, spot); }
            else Theme.Fill(g, Theme.Mix(Theme.Field, Theme.ButtonHover, h), spot, d / 2f);
            if (last && !own) { using var plus = new Pen(Theme.Mix(Theme.Text2, Theme.TextMain, h), S(2)); int m = d / 2, l = S(4); g.DrawLine(plus, spot.X + m - l, spot.Y + m, spot.X + m + l, spot.Y + m); g.DrawLine(plus, spot.X + m, spot.Y + m - l, spot.X + m, spot.Y + m + l); }
            using (var rim = new Pen(Color.FromArgb(Theme.Current.Dark ? 40 : 90, Theme.Text3))) g.DrawEllipse(rim, spot);
            if (me || h > 0) { using var ring = new Pen(me ? Theme.TextMain : Color.FromArgb((int)(150 * h), Theme.Text3), S(2)); g.DrawEllipse(ring, Rectangle.Inflate(spot, S(3), S(3))); }
            int k = i;
            Hit(it, Rectangle.Inflate(spot, S(4), S(6)), last ? () => Own(now, set) : () => set(Swatches[k]), last ? "Your own color" : null);
        }
    }

    void Own(string now, Action<string> set)
    {
        using var d = new ColorDialog { Color = Theme.Hex(now), FullOpen = true, AnyColor = true };
        if (d.ShowDialog(window) == DialogResult.OK) set($"#{d.Color.R:X2}{d.Color.G:X2}{d.Color.B:X2}");
    }

    void Preview(Graphics g, PerfChoice p, Rectangle r)
    {
        if (!Dirty(r) || !ScrollView.IntersectsWith(r)) return;
        if (scene?.Size != r.Size) { scene?.Dispose(); scene = Scene(r.Size, S(10)); }
        var before = g.InterpolationMode;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;   // it's exactly as big already
        g.DrawImage(scene, r);
        g.InterpolationMode = before;
        if (health == null) return;   // in a moment

        var main = monitors.FirstOrDefault(m => m.Primary);
        float size = PerfPicture.SizeOn(new(main?.DesktopWidth ?? 1920, main?.DesktopHeight ?? 1080), p.Size);
        var now = new PerfReading(new(144, 117, 6.9), health, DateTime.Now);
        var say = $"{PerfPicture.Text(p, now)}|{p.Horizontal}|{p.TextColor}|{p.NumberColor}|{p.Background}|{size}";
        if (say != drawnNumbers) { numbers?.Dispose(); numbers = PerfPicture.Draw(p, now, size); drawnNumbers = say; }
        if (numbers is not { } b) return;
        int edge = S(14);
        float k = Math.Min(1, Math.Min((r.Width - edge * 2f) / b.Width, (r.Height - edge * 2f) / b.Height));
        whole = k == 1;
        int w = (int)(b.Width * k), h = (int)(b.Height * k);
        var at = new Rectangle(p.Corner is Media.Corner.TopLeft or Media.Corner.BottomLeft ? r.X + edge : r.Right - edge - w, p.Corner is Media.Corner.TopLeft or Media.Corner.TopRight ? r.Y + edge : r.Bottom - edge - h, w, h);
        g.InterpolationMode = k < 1 ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
        g.DrawImage(b, at);
        g.InterpolationMode = before;
    }

    /// <summary>Something like a game to put it on: a bright sky, because that's where numbers are hard to read, and dark ground.</summary>
    static Bitmap Scene(Size size, float round)
    {
        var b = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float w = size.Width, h = size.Height;
        using var all = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var d = Graphics.FromImage(all))
        {
            d.SmoothingMode = SmoothingMode.AntiAlias;
            using (var sky = new LinearGradientBrush(new RectangleF(0, -1, w, h * 0.8f + 2), Theme.Hex("#5C9BD6"), Theme.Hex("#FBE3C0"), 90f)) d.FillRectangle(sky, 0, 0, w, h);
            using (var sun = new GraphicsPath())
            {
                float s = h * 0.75f;
                sun.AddEllipse(w * 0.62f - s, h * 0.42f - s, s * 2, s * 2);
                using var glow = new PathGradientBrush(sun) { CenterColor = Color.FromArgb(235, 255, 246, 222), SurroundColors = [Color.FromArgb(0, 255, 246, 222)] };
                glow.Blend = new Blend(4) { Factors = [0, 0.12f, 0.42f, 1], Positions = [0, 0.4f, 0.78f, 1] };
                d.FillPath(glow, sun);
            }
            foreach (var (from, wave, rough, color) in new[] { (0.62f, 2.1f, 0.16f, "#9DB4CC"), (0.72f, 3.3f, 0.13f, "#6C8AA3"), (0.83f, 2.4f, 0.10f, "#3E5F63"), (0.94f, 4.2f, 0.07f, "#1D3436") })
            {
                var line = new List<PointF> { new(0, h) };
                for (float px = 0; px <= w; px += 4)
                {
                    double t = px / w * wave * Math.PI + from * 40;
                    line.Add(new(px, (float)(h * (from - rough * (0.55 * Math.Sin(t) + 0.3 * Math.Sin(t * 2.7 + 1) + 0.15 * Math.Abs(Math.Sin(t * 6.1)))))));
                }
                line.Add(new(w, h));
                using var hill = new SolidBrush(Theme.Hex(color));
                d.FillPolygon(hill, [.. line]);
            }
        }
        using var fill = new TextureBrush(all);
        using var shape = Theme.Round(new RectangleF(0, 0, w, h), round);
        g.FillPath(fill, shape);
        return b;
    }
}
