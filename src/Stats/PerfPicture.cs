using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using Encore.Core;
using Encore.UI;

namespace Encore.Stats;

/// <summary>Everything the performance overlay can show, at one moment.</summary>
public sealed record PerfReading(Smoothness? Frames, Health Health, DateTime Now);

/// <summary>Draws the performance overlay: for the game, and for the preview in the settings.</summary>
public static class PerfPicture
{
    static readonly Color Ground = Color.FromArgb(11, 11, 16);

    /// <summary>How big the numbers are, in pixels. In a small window not quite as small as the window: they have to be readable.</summary>
    public static float SizeOn(Size monitor, PerfSize size, Size? window = null)
    {
        float big = Math.Min(monitor.Width, monitor.Height), here = window is { } w ? Math.Clamp(Math.Min(w.Width, w.Height), big * 0.65f, big) : big;
        return Math.Max(11, here * size switch { PerfSize.Small => 0.0125f, PerfSize.Large => 0.021f, _ => 0.0162f });
    }

    /// <summary>One number with what comes after it. Widest: how much room to keep, so nothing jumps around when it changes.</summary>
    readonly record struct Value(string Number, string Unit, string Widest);
    sealed record Line(string Name, Value[] Values);

    static string Say(double v, string how = "0") => v.ToString(how, CultureInfo.InvariantCulture);

    /// <summary>Null when this PC can't tell.</summary>
    static Value? Of(PerfItem i, PerfReading r)
    {
        const double gb = 1 << 30;
        static Value Room((double Used, double All) m) => new($"{Say(m.Used / gb, "0.0")}/{Say(Math.Ceiling(m.All / gb - 0.05))}", "GB", $"{(m.All > 99 * gb ? "000" : m.All > 9.9 * gb ? "00" : "0")}.0/{Say(Math.Ceiling(m.All / gb - 0.05))}");
        var h = r.Health;
        return i switch
        {
            PerfItem.Fps => new(r.Frames is { } f ? Say(f.Fps) : "–", "", "000"),
            PerfItem.Low => new(r.Frames is { } f ? Say(f.Low) : "–", "", "000"),
            PerfItem.FrameTime => new(r.Frames is { FrameMs: > 0 } f ? Say(f.FrameMs, "0.0") : "–", "ms", "00.0"),
            PerfItem.GpuUse when h.GpuUse is { } v => new(Say(v * 100), "%", "100"),
            PerfItem.GpuTemp when h.GpuTemp is { } v => new(Say(v), "°C", "00"),
            PerfItem.GpuClock when h.GpuMhz is { } v => new(Say(v), "MHz", "0000"),
            PerfItem.GpuPower when h.GpuWatts is { } v => new(Say(v), "W", "000"),
            PerfItem.Vram when h.Vram is { } v => Room(v),
            PerfItem.CpuUse when h.CpuUse is { } v => new(Say(v * 100), "%", "100"),
            PerfItem.CpuTemp when h.CpuTemp is { } v => new(Say(v), "°C", "00"),
            PerfItem.Ram when h.Ram is { } v => Room(v),
            PerfItem.Time => new(r.Now.ToString("t", CultureInfo.CurrentCulture), "", ""),
            _ => null,
        };
    }

    static List<Line> Lines(PerfChoice c, PerfReading r)
    {
        var all = new List<Line>();
        void Add(string name, params PerfItem[] items)
        {
            var v = items.Where(c.Items.Contains).Select(i => Of(i, r)).OfType<Value>().ToArray();
            if (v.Length > 0) all.Add(new(name, v));
        }
        Add("FPS", PerfItem.Fps); Add("1% LOW", PerfItem.Low); Add("FRAME", PerfItem.FrameTime);
        if (c.Horizontal) Add("GPU", PerfItem.GpuUse, PerfItem.GpuTemp, PerfItem.GpuClock, PerfItem.GpuPower);
        else
        {
            Add("GPU", PerfItem.GpuUse, PerfItem.GpuTemp);
            Add(all.Count > 0 && all[^1].Name == "GPU" ? "" : "GPU", PerfItem.GpuClock, PerfItem.GpuPower);
        }
        Add("VRAM", PerfItem.Vram); Add("CPU", PerfItem.CpuUse, PerfItem.CpuTemp); Add("RAM", PerfItem.Ram); Add("TIME", PerfItem.Time);
        return all;
    }

    /// <summary>What would be written, to see whether anything changed.</summary>
    public static string Text(PerfChoice c, PerfReading r) => string.Join("  ", Lines(c, r).Select(l => $"{l.Name} {string.Join(" ", l.Values.Select(v => v.Number + v.Unit))}"));

    /// <summary>The letters in one size, and how wide they are.</summary>
    sealed class Letters
    {
        public readonly float Size, Digit;
        public readonly Font Big, Small, Tiny;
        public readonly StringFormat Format = new(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces };
        readonly Dictionary<(string, Font), float> known = [];
        static readonly Graphics ruler = Ruler();
        static Graphics Ruler() { var g = Graphics.FromImage(new Bitmap(1, 1)); g.TextRenderingHint = TextRenderingHint.AntiAlias; return g; }

        public Letters(float size)
        {
            Size = size;
            Big = new(face.Name, size * 1.18f, face.Style, GraphicsUnit.Pixel); Small = new(face.Name, size * 0.86f, face.Style, GraphicsUnit.Pixel); Tiny = new(face.Name, size * 0.78f, face.Style, GraphicsUnit.Pixel);
            Digit = Enumerable.Range(0, 10).Max(d => Wide(d.ToString(), Big));
        }

        public float Wide(string s, Font f)
        {
            if (s == "") return 0;
            if (known.TryGetValue((s, f), out float w)) return w;
            if (known.Count > 500) known.Clear();
            lock (ruler) return known[(s, f)] = ruler.MeasureString(s, f, 10000, Format).Width;
        }

        readonly Dictionary<(string, Font), Bitmap> edges = [];
        float dark;
        public float Room => Size * 0.2f;
        /// <summary>The dark edge around it, with a bit of room on all sides. Kept, because making one takes longer than everything else.</summary>
        public Bitmap Edge(string s, Font f, float strength)
        {
            if (strength != dark || edges.Count > 200) Clear();
            dark = strength;
            if (edges.TryGetValue((s, f), out var b)) return b;
            edges[(s, f)] = b = new Bitmap((int)Math.Ceiling(Wide(s, f) + Room * 2 + 2), (int)Math.Ceiling(f.Size * 1.4f + Room * 2), PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(b);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var shape = new GraphicsPath(FillMode.Winding);
            shape.AddString(s, f.FontFamily, (int)f.Style, f.Size, new PointF(Room, Room), Format);
            using var wide = new Pen(Color.FromArgb((int)(70 * strength), 0, 0, 0), Size * 0.3f) { LineJoin = LineJoin.Round };
            using var tight = new Pen(Color.FromArgb((int)(190 * strength), 0, 0, 0), Size * 0.15f) { LineJoin = LineJoin.Round };
            g.DrawPath(wide, shape); g.DrawPath(tight, shape);
            return b;
        }

        void Clear() { foreach (var b in edges.Values) b.Dispose(); edges.Clear(); }
        void Close() { Clear(); Big.Dispose(); Small.Dispose(); Tiny.Dispose(); Format.Dispose(); }

        /// <summary>All digits get the same room.</summary>
        public float Wide(char c) => char.IsAsciiDigit(c) ? Digit : Wide(c.ToString(), Big);
        public float Number(string s) => s.Sum(Wide);

        static readonly (string Name, FontStyle Style) face = Face();
        static (string, FontStyle) Face()
        {
            foreach (var name in new[] { "Bahnschrift SemiBold SemiConden", "Bahnschrift SemiCondensed", "Bahnschrift", "Segoe UI" })
                try { using var f = new FontFamily(name); return (name, f.IsStyleAvailable(FontStyle.Bold) && !name.Contains("SemiBold") ? FontStyle.Bold : FontStyle.Regular); } catch (ArgumentException) { }
            return ("Arial", FontStyle.Bold);
        }

        // It's drawn again and again in the same size. On one thread each, the overlay and the settings are different programs.
        [ThreadStatic] static Letters? last;
        public static Letters Of(float size)
        {
            if (last?.Size == size) return last;
            last?.Close();
            return last = new(size);
        }
    }

    /// <summary>Null when there's nothing to show.</summary>
    public static Bitmap? Draw(PerfChoice c, PerfReading r, float size)
    {
        var lines = Lines(c, r);
        if (lines.Count == 0) return null;
        var a = Letters.Of(size);
        float unit = size * 0.12f, apart = size * 0.62f, group = size * 1.15f, padX = size * 0.62f, padY = size * 0.42f, row = size * 1.36f, name = size * 0.8f, after = size * 0.42f;
        float Room(Value v) => Math.Max(a.Number(v.Widest), a.Number(v.Number)) + (v.Unit == "" ? 0 : unit + a.Wide(v.Unit, a.Tiny));
        float Values(Line l) => l.Values.Sum(Room) + apart * (l.Values.Length - 1);

        float w = c.Horizontal ? lines.Sum(l => a.Wide(l.Name, a.Small) + after + Values(l)) + group * (lines.Count - 1) : lines.Max(l => a.Wide(l.Name, a.Small)) + name + lines.Max(Values);
        float h = c.Horizontal ? row : row * lines.Count;
        var bmp = new Bitmap((int)Math.Ceiling(w + padX * 2), (int)Math.Ceiling(h + padY * 2), PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;   // the crisp kind needs a solid background
        if (c.Background > 0) Theme.Fill(g, Color.FromArgb((int)Math.Round(255 * c.Background), Ground), new RectangleF(0, 0, bmp.Width, bmp.Height), size * 0.42f);

        using var text = new SolidBrush(Theme.Hex(c.TextColor));
        using var number = new SolidBrush(Theme.Hex(c.NumberColor));
        // The less there is behind it, the more it needs an edge to be readable in front of snow
        float faint = (float)Math.Clamp(1 - c.Background / 0.6, 0, 1);
        var todo = new List<(string, Font, Brush, float X, float Y)>();
        void Put(string s, Font f, Brush b, float x, float baseline)
        {
            if (s == "") return;
            var family = f.FontFamily;
            float y = baseline - f.Size * family.GetCellAscent(f.Style) / family.GetEmHeight(f.Style);
            todo.Add((s, f, b, x, y));
        }
        // One value after the other, starting at the left
        void Run(Line l, float x, float baseline)
        {
            foreach (var v in l.Values)
            {
                float room = Room(v), u = a.Wide(v.Unit, a.Tiny), at = x + room - (u > 0 ? u + unit : 0) - a.Number(v.Number);
                foreach (var ch in v.Number)
                {
                    float cell = a.Wide(ch);
                    Put(ch.ToString(), a.Big, number, at + (cell - a.Wide(ch.ToString(), a.Big)) / 2, baseline);
                    at += cell;
                }
                Put(v.Unit, a.Tiny, text, x + room - u, baseline);
                x += room + apart;
            }
        }
        float left = padX, down = padY + row * 0.78f;
        foreach (var l in lines)
        {
            Put(l.Name, a.Small, text, left, down);
            if (c.Horizontal) { float x = left + a.Wide(l.Name, a.Small) + after; Run(l, x, down); left = x + Values(l) + group; }
            else { Run(l, padX + w - Values(l), down); down += row; }
        }
        if (faint > 0) foreach (var (s, f, _, x, y) in todo) g.DrawImage(a.Edge(s, f, faint), x - a.Room, y - a.Room);
        foreach (var (s, f, b, x, y) in todo) g.DrawString(s, f, b, x, y, a.Format);
        return bmp;
    }
}
