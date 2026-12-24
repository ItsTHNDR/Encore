using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>
/// Draws the keyboard and mouse that show what was pressed: white outlines on dark glass, and a key that's down lights up.
/// </summary>
public sealed class KeyOverlay : IDisposable
{
    // In units of its own. A key is 60 wide and the next one starts 68 further on.
    const float Edge = 4, Next = 68, KeyWidth = 60, KeyHeight = 62, Slant = 16, MouseX = 456, MouseY = 30, Wide = MouseX + 190 + Edge, High = Next * 4 + KeyHeight + Edge * 2;

    sealed record Part(OverlayKey Key, GraphicsPath Shape, GraphicsPath? Label);
    readonly List<Part> parts = [];
    readonly GraphicsPath body;

    public KeyOverlay()
    {
        OverlayKey[][] rows =
        [
            [OverlayKey.Tilde, OverlayKey.D1, OverlayKey.D2, OverlayKey.D3, OverlayKey.D4, OverlayKey.D5], [OverlayKey.Tab, OverlayKey.Q, OverlayKey.W, OverlayKey.E, OverlayKey.R, OverlayKey.T],
            [OverlayKey.A, OverlayKey.S, OverlayKey.D, OverlayKey.F, OverlayKey.G], [OverlayKey.Shift, OverlayKey.Z, OverlayKey.X, OverlayKey.C, OverlayKey.V, OverlayKey.B], [OverlayKey.Ctrl, OverlayKey.Alt, OverlayKey.Space],
        ];
        for (int y = 0; y < rows.Length; y++)
            for (int i = 0; i < rows[y].Length; i++)
            {
                var k = rows[y][i];
                int column = y == 2 ? i + 1 : y == 4 ? i == 0 ? 0 : i + 1 : i;   // no Caps Lock and no Windows key, so there's a gap
                Add(k, Edge + column * Next, Edge + y * Next, k == OverlayKey.Space ? Next * 2 + KeyWidth : KeyWidth);
            }

        // The mouse. Its buttons run around the wheel, and the two for the thumb sit in its side.
        PointF[] left = [new(29, 0), new(91, 0), new(91, 42), new(70, 42), new(70, 115), new(0, 115)];
        float[] round = [11, 5, 3, 20, 15, 8];
        Mouse(OverlayKey.Left, left, round);
        Mouse(OverlayKey.Right, [.. left.Select(p => new PointF(190 - p.X, p.Y))], round);
        Mouse(OverlayKey.Middle, [new(80, 50), new(110, 50), new(110, 115), new(80, 115)], [15, 15, 15, 15]);
        Mouse(OverlayKey.Forward, [new(0, 141), new(16, 141), new(25, 180), new(9, 180)], [5, 5, 5, 5]);
        Mouse(OverlayKey.Back, [new(11, 187), new(27, 187), new(36, 226), new(20, 226)], [5, 5, 5, 5]);
        body = Rounded([new(0, 122), new(190, 122), new(162, 281), new(28, 281), new(21, 233), new(44, 233), new(21, 134), new(2, 134)], [9, 9, 16, 16, 4, 6, 4, 4]);
        Move(body, MouseX, MouseY);
    }

    void Mouse(OverlayKey k, PointF[] corners, float[] round)
    {
        var p = Rounded(corners, round);
        Move(p, MouseX, MouseY);
        parts.Add(new(k, p, null));
    }

    static void Move(GraphicsPath p, float x, float y) { using var m = new Matrix(1, 0, 0, 1, x, y); p.Transform(m); }

    void Add(OverlayKey k, float x, float y, float width)
    {
        // Leaning like in a race: the top is further right than the bottom
        using var lean = new Matrix(1, 0, -Slant / KeyHeight, 1, x + Slant, y);
        var shape = Rounded([new(0, 0), new(width, 0), new(width, KeyHeight), new(0, KeyHeight)], [7, 7, 7, 7]);
        shape.Transform(lean);
        GraphicsPath? label = null;
        if (k != OverlayKey.Space)
        {
            var text = k switch { OverlayKey.Tilde => "~", >= OverlayKey.D1 and <= OverlayKey.D5 => ((char)('1' + (k - OverlayKey.D1))).ToString(), _ => k.ToString().ToUpperInvariant() };
            label = new GraphicsPath(FillMode.Winding);
            label.AddString(text, face.Family, (int)face.Style, 100, PointF.Empty, StringFormat.GenericTypographic);
            // As high as it looks right, but never wider than the key
            var b = label.GetBounds();
            float high = text.Length switch { 1 => 32, 3 => 28, _ => 26 }, sy = high / face.Capitals, sx = Math.Min(sy * face.Squeeze, (width - 11) / b.Width);
            using var fit = new Matrix(sx, 0, 0, sy, width / 2 - (b.X + b.Width / 2) * sx, KeyHeight / 2 - (text == "~" ? b.Y + b.Height / 2 : face.Baseline - face.Capitals / 2) * sy);
            label.FillMode = FillMode.Winding;   // the strokes of a letter overlap
            label.Transform(fit);
            label.Transform(lean);
        }
        parts.Add(new(k, shape, label));
    }

    /// <summary>A shape with a round corner of its own size at every point.</summary>
    static GraphicsPath Rounded(PointF[] at, float[] round)
    {
        var p = new GraphicsPath();
        for (int i = 0; i < at.Length; i++)
        {
            PointF c = at[i], a = at[(i + at.Length - 1) % at.Length], b = at[(i + 1) % at.Length];
            PointF Toward(PointF t) { float dx = t.X - c.X, dy = t.Y - c.Y, n = MathF.Sqrt(dx * dx + dy * dy), k = Math.Min(round[i], n / 2) / n; return new(c.X + dx * k, c.Y + dy * k); }
            static PointF Bend(PointF from, PointF to) => new(from.X + (to.X - from.X) * 0.6f, from.Y + (to.Y - from.Y) * 0.6f);
            PointF s = Toward(a), e = Toward(b);
            p.AddBezier(s, Bend(s, c), Bend(e, c), e);
        }
        p.CloseFigure();
        return p;
    }

    /// <summary>The letters: narrow and bold. Baseline and height of the capitals are for a size of 100.</summary>
    static readonly (FontFamily Family, FontStyle Style, float Baseline, float Capitals, float Squeeze) face = Face();

    static (FontFamily, FontStyle, float, float, float) Face()
    {
        foreach (var (name, squeeze) in new[] { ("Bahnschrift SemiBold Condensed", 1f), ("Bahnschrift Condensed", 1f), ("Bahnschrift", 0.72f), ("Impact", 0.85f), ("Arial", 0.68f) })
        {
            FontFamily f;
            try { f = new FontFamily(name); } catch (ArgumentException) { continue; }
            var style = f.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
            if (!f.IsStyleAvailable(style)) { f.Dispose(); continue; }
            using var p = new GraphicsPath();
            p.AddString("H", f, (int)style, 100, PointF.Empty, StringFormat.GenericTypographic);
            var b = p.GetBounds();
            if (b.Height > 20) return (f, style, b.Bottom, b.Height, squeeze);
            f.Dispose();
        }
        throw new InvalidOperationException("No font for the overlay");
    }

    // ---- where it goes ----

    /// <summary>How big it is on a picture of this size.</summary>
    public static SizeF SizeOn(float width, float height)
    {
        float h = Math.Min(width, height) * 0.21f, w = h * Wide / High;
        if (w > width * 0.6f) { w = width * 0.6f; h = w * High / Wide; }
        return new(w, h);
    }

    /// <summary>How far from the border it sits in a corner.</summary>
    public static float Margin(float width, float height) => Math.Min(width, height) * 0.025f;

    /// <summary>
    /// A spot on a picture is kept as a fraction of the room there is: 0 is all the way left or at the top, 1 right or at
    /// the bottom. That way it stays put when the picture is cropped or made smaller.
    /// </summary>
    public static PointF Spot(Corner c, float width, float height)
    {
        var s = SizeOn(width, height);
        float edge = Margin(width, height), x = edge / (width - s.Width), y = edge / (height - s.Height);
        return new(c is Corner.TopLeft or Corner.BottomLeft ? x : 1 - x, c is Corner.TopLeft or Corner.TopRight ? y : 1 - y);
    }

    public static RectangleF Place(PointF spot, float width, float height)
    {
        var s = SizeOn(width, height);
        return new((width - s.Width) * spot.X, (height - s.Height) * spot.Y, s.Width, s.Height);
    }

    // ---- drawing ----

    Bitmap? made;
    ulong madeOf;

    /// <summary>A picture of it, this big and with these keys down. It's kept and drawn again only when something changes, so don't dispose it.</summary>
    public Bitmap Picture(Size size, ulong down)
    {
        if (made != null && made.Size == size && madeOf == down) return made;
        if (made?.Size != size) { made?.Dispose(); made = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb); }
        using var g = Graphics.FromImage(made);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.ScaleTransform(size.Width / Wide, size.Height / High);
        Draw(g, down);
        madeOf = down;
        return made;
    }

    void Draw(Graphics g, ulong down)
    {
        using var glass = new SolidBrush(Color.FromArgb(150, 8, 8, 12));
        using var lit = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
        using var ink = new SolidBrush(Color.FromArgb(255, 18, 18, 22));
        using var edge = new Pen(Color.FromArgb(80, 0, 0, 0), 6) { LineJoin = LineJoin.Round };
        using var line = new Pen(Color.White, 2.6f) { LineJoin = LineJoin.Round };
        void Shape(GraphicsPath p, Brush b) { g.DrawPath(edge, p); g.FillPath(b, p); g.DrawPath(line, p); }

        Shape(body, glass);
        foreach (var (key, shape, label) in parts)
        {
            bool on = (down & KeyTrack.Bit(key)) != 0;
            Shape(shape, on ? lit : glass);
            if (label != null) g.FillPath(on ? ink : Brushes.White, label);
            if (key != OverlayKey.Middle || on) continue;
            // Turning the wheel lights up the half it's turned to
            foreach (var (way, half) in new[] { (OverlayKey.WheelUp, new RectangleF(MouseX + 70, MouseY + 40, 50, 42)), (OverlayKey.WheelDown, new RectangleF(MouseX + 70, MouseY + 83, 50, 42)) })
            {
                if ((down & KeyTrack.Bit(way)) == 0) continue;
                var was = g.Save();
                g.SetClip(half);
                g.FillPath(lit, shape);
                g.Restore(was);
            }
        }
    }

    public void Dispose() { foreach (var p in parts) { p.Shape.Dispose(); p.Label?.Dispose(); } body.Dispose(); made?.Dispose(); }
}

/// <summary>The keyboard and mouse as something the graphics card can lay on a picture. Only drawn again when something about it changes.</summary>
sealed class KeySticker(Gpu gpu) : IDisposable
{
    readonly KeyOverlay art = new();
    nint texture;
    Size size;
    ulong shown;

    /// <summary>The texture with it, this big and with these keys down. letGo: the one from before is about to be destroyed.</summary>
    public nint Show(Size s, ulong down, Action<nint>? letGo = null)
    {
        if (texture != 0 && s == size && down == shown) return texture;
        if (s != size)
        {
            if (texture != 0) letGo?.Invoke(texture);
            Com.Release(ref texture);
            texture = gpu.CreateTexture(s.Width, s.Height, Dxgi.Bgra8, 0x20);
            size = s;
        }
        var b = art.Picture(s, down);
        var d = b.LockBits(new Rectangle(Point.Empty, s), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { gpu.Write(texture, d.Scan0, d.Stride); } finally { b.UnlockBits(d); }
        shown = down;
        return texture;
    }

    public void Dispose() { Com.Release(ref texture); art.Dispose(); }
}
