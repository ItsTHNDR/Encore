using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Encore.UI;

/// <summary>The Encore logo: a play button inside a "do it again" arrow.</summary>
public static class Logo
{
    public enum Look { Normal, Recording, Paused, Off }

    static readonly Color Top = Theme.Hex("#A66BFF"), Bottom = Theme.Hex("#5B3BE8");

    public static void Draw(Graphics g, RectangleF r, Look look = Look.Normal)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float s = r.Width;
        using (var tile = Theme.Round(r, s * 0.24f))
        using (var b = new LinearGradientBrush(RectangleF.Inflate(r, 1, 1), look == Look.Off ? Color.FromArgb(120, 120, 130) : Top, look == Look.Off ? Color.FromArgb(80, 80, 90) : Bottom, 70f)) g.FillPath(b, tile);

        // The arrow: most of a circle, open at the top right, with a head at the end
        bool tiny = s < 28;
        float w = s * (tiny ? 0.105f : 0.085f), rad = s * 0.315f, cx = r.X + s * 0.5f, cy = r.Y + s * 0.515f;
        const float start = -28, sweep = 290;
        using (var pen = new Pen(Color.White, w) { StartCap = LineCap.Round, EndCap = LineCap.Flat }) g.DrawArc(pen, cx - rad, cy - rad, rad * 2, rad * 2, start, sweep);
        double end = (start + sweep) * Math.PI / 180;
        float ex = cx + rad * (float)Math.Cos(end), ey = cy + rad * (float)Math.Sin(end), h = s * (tiny ? 0.17f : 0.15f);
        float tx = -(float)Math.Sin(end), ty = (float)Math.Cos(end), nx = (float)Math.Cos(end), ny = (float)Math.Sin(end);
        using (var b = new SolidBrush(Color.White))
        {
            g.FillPolygon(b, new PointF[] { new(ex + nx * h, ey + ny * h), new(ex - nx * h, ey - ny * h), new(ex + tx * h * 1.35f, ey + ty * h * 1.35f) });
            float p = s * (tiny ? 0.15f : 0.135f);
            using var play = new GraphicsPath();
            play.AddPolygon(new PointF[] { new(cx - p * 0.72f, cy - p), new(cx + p * 1.08f, cy), new(cx - p * 0.72f, cy + p) });
            g.FillPath(b, play);
            using var soft = new Pen(Color.White, s * 0.035f) { LineJoin = LineJoin.Round };
            g.DrawPath(soft, play);
        }

        if (look is Look.Recording or Look.Paused)
        {
            float d = s * 0.42f;
            var dot = new RectangleF(r.Right - d, r.Bottom - d, d, d);
            using (var ring = new SolidBrush(Color.FromArgb(20, 20, 24))) g.FillEllipse(ring, RectangleF.Inflate(dot, s * 0.05f, s * 0.05f));
            using (var red = new SolidBrush(look == Look.Paused ? Theme.Warning : Theme.Red)) g.FillEllipse(red, dot);
        }
    }

    public static Bitmap Render(int size, Look look = Look.Normal)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        float m = size >= 32 ? size * 0.03f : 0;
        Draw(g, new RectangleF(m, m, size - 2 * m, size - 2 * m), look);
        return bmp;
    }

    /// <summary>An icon file with every size Windows asks for.</summary>
    public static void WriteIco(Stream to, int[] sizes, Look look = Look.Normal)
    {
        var frames = sizes.Select(n => { using var b = Render(n, look); using var ms = new MemoryStream(); b.Save(ms, ImageFormat.Png); return ms.ToArray(); }).ToList();
        using var w = new BinaryWriter(to, System.Text.Encoding.ASCII, true);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((short)0); w.Write((short)1); w.Write((short)32);
            w.Write(frames[i].Length); w.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var f in frames) w.Write(f);
    }

    static readonly Dictionary<Look, Icon> icons = [];
    /// <summary>For the tray and title bar.</summary>
    public static Icon Icon(Look look = Look.Normal)
    {
        if (icons.TryGetValue(look, out var i)) return i;
        using var ms = new MemoryStream();
        WriteIco(ms, [16, 20, 24, 32, 48, 64], look);
        ms.Position = 0;
        return icons[look] = new Icon(ms);
    }

    /// <summary>Every size next to each other on dark and light, to judge by eye.</summary>
    public static void Preview(string path)
    {
        using var sheet = new Bitmap(860, 520);
        using var g = Graphics.FromImage(sheet);
        g.Clear(Color.FromArgb(20, 20, 24));
        using (var light = new SolidBrush(Color.FromArgb(243, 243, 243))) g.FillRectangle(light, 430, 0, 430, 520);
        foreach (int half in new[] { 0, 430 })
        {
            int x = half + 20;
            foreach (int n in new[] { 128, 64, 48, 32, 24, 16 }) { using var b = Render(n); g.DrawImageUnscaled(b, x, 150 - n); x += n + 14; }
            x = half + 20;
            foreach (var l in Enum.GetValues<Look>()) { using var b = Render(32, l); g.DrawImageUnscaled(b, x, 180); using var c = Render(16, l); g.DrawImageUnscaled(c, x + 40, 188); x += 80; }
            g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half;
            x = half + 20;
            foreach (int n in new[] { 16, 24 }) { using var b = Render(n); g.DrawImage(b, new Rectangle(x, 260, n * 8, n * 8)); x += n * 8 + 20; }
            g.InterpolationMode = InterpolationMode.Default; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }
        sheet.Save(path, ImageFormat.Png);
    }
}
