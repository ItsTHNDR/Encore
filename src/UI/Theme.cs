using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Encore.UI;

/// <summary>One look for the whole app. Every color the window and popups paint comes from here.</summary>
public sealed record Palette(
    string Name, bool Dark,
    string Window, string Side, string Card, string CardHover, string Line, string Track, string Field,
    string Button, string ButtonHover, string ButtonDown,
    string Text, string Text2, string Text3,
    string Accent, string AccentButton, string AccentHover, string AccentDown);

public static class Themes
{
    public static readonly Palette[] All =
    [
        new("Encore", true, "#121216", "#0D0D10", "#1B1B21", "#23232B", "#2A2A33", "#30303A", "#25252D", "#2A2A33", "#353540", "#232329", "#F0F0F4", "#A1A1AD", "#70707C", "#9C7DFF", "#6D4AE0", "#7C5AF0", "#5A3BC4"),
        new("Dark", true, "#141414", "#0F0F0F", "#1E1E1E", "#262626", "#2A2A2A", "#2E2E2E", "#242424", "#2A2A2A", "#343434", "#242424", "#EFEFEF", "#9C9C9C", "#6E6E6E", "#338CED", "#2370CD", "#338CED", "#1B64BE"),
        new("Midnight", true, "#0E1220", "#0A0D18", "#161B2E", "#1D2338", "#232A42", "#262E48", "#1B2136", "#20273F", "#29314D", "#1A2035", "#E8ECF8", "#98A2C0", "#66708F", "#6E8BFF", "#4A63E0", "#5C76F0", "#3C52C4"),
        new("Ocean", true, "#0B1518", "#081012", "#111F23", "#17292E", "#1B2E33", "#1F3439", "#15252A", "#1A2D32", "#22383E", "#15262A", "#E6F2F4", "#93AAB0", "#63797F", "#22B8CF", "#0E7C8E", "#128EA2", "#0A6676"),
        new("Rose", true, "#171013", "#110B0E", "#22171C", "#2B1E24", "#31232A", "#35262D", "#271B21", "#2F2128", "#3B2A32", "#281C22", "#F6ECF0", "#B39BA6", "#806A74", "#F0508C", "#C4306A", "#D63B78", "#A3245A"),
        new("Neon", true, "#000000", "#000000", "#0E0E0E", "#171717", "#1C1C1C", "#232323", "#141414", "#1A1A1A", "#242424", "#141414", "#F5F5F5", "#9A9A9A", "#666666", "#8BDB3A", "#4C8A16", "#5A9E1C", "#3D7211"),
        new("Light", false, "#F4F4F6", "#EAEAEE", "#FFFFFF", "#F2F1F8", "#E4E4EA", "#DDDDE5", "#EDEDF2", "#E6E6EC", "#DADAE3", "#CECED9", "#1B1B20", "#5B5B66", "#8A8A95", "#6D4AE0", "#6A45E0", "#5B37CC", "#4A2BAD"),
    ];

    public static Palette ByName(string? name) => All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

/// <summary>Current colors, fonts and small drawing helpers.</summary>
public static class Theme
{
    public static Palette Current { get; private set; } = null!;
    public static Color Window, Side, Card, CardHover, Line, Track, Field, Button, ButtonHover, ButtonDown, TextMain, Text2, Text3, Accent, AccentButton, AccentHover, AccentDown;
    public static readonly Color Good = Hex("#2DB55D"), Warning = Hex("#FBB315"), Gold = Hex("#FFC83D"), Red = Hex("#F0444B"), RedHover = Hex("#FF5A60"), RedDown = Hex("#C9343B");

    static Theme() => Apply(Themes.All[0]);

    public static void Apply(Palette p)
    {
        Current = p;
        Window = Hex(p.Window); Side = Hex(p.Side); Card = Hex(p.Card); CardHover = Hex(p.CardHover); Line = Hex(p.Line); Track = Hex(p.Track); Field = Hex(p.Field);
        Button = Hex(p.Button); ButtonHover = Hex(p.ButtonHover); ButtonDown = Hex(p.ButtonDown);
        TextMain = Hex(p.Text); Text2 = Hex(p.Text2); Text3 = Hex(p.Text3);
        Accent = Hex(p.Accent); AccentButton = Hex(p.AccentButton); AccentHover = Hex(p.AccentHover); AccentDown = Hex(p.AccentDown);
    }

    static readonly string Display = Pick("Segoe UI Variable Display", "Segoe UI"), Reading = Pick("Segoe UI Variable Text", "Segoe UI"), IconFont = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");

    public static readonly Font Title = new(Display, 19f, FontStyle.Bold), Big = new(Display, 24f, FontStyle.Bold), Heading = new(Display, 12.5f, FontStyle.Bold), Brand = new(Display, 14.5f, FontStyle.Bold);
    public static readonly Font Strong = new(Reading, 10f, FontStyle.Bold), Body = new(Reading, 10f), Small = new(Reading, 9f), SmallStrong = new(Reading, 9f, FontStyle.Bold), Tiny = new(Reading, 8f, FontStyle.Bold);
    public static readonly Font Icons = new(IconFont, 12f), IconsBig = new(IconFont, 17f), IconsSmall = new(IconFont, 9f);

    static readonly Dictionary<(Font, int), Font> sized = [];
    /// <summary>The same font for a monitor that shows everything k times as big.</summary>
    public static Font At(Font f, float k)
    {
        int px = Math.Max(1, (int)Math.Round(f.SizeInPoints * 96 / 72 * k * 4));   // quarter pixels
        if (!sized.TryGetValue((f, px), out var r)) sized[(f, px)] = r = new Font(f.FontFamily, px / 4f, f.Style, GraphicsUnit.Pixel);
        return r;
    }

    static string Pick(params string[] names)
    {
        using var have = new InstalledFontCollection();
        var all = have.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.FirstOrDefault(all.Contains) ?? "Segoe UI";
    }

    public static Color Hex(string hex) => ColorTranslator.FromHtml(hex);
    public static Color Mix(Color a, Color b, float t) => Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    /// <summary>A size in design pixels, scaled to the monitor the control is on.</summary>
    public static int S(this Control c, float v) => (int)Math.Round(v * c.Zoom());
    /// <summary>1 at 100% scaling, 1.5 at 150%.</summary>
#if SELFTEST
    public static float Pretend;
    public static float Zoom(this Control c) => Pretend > 0 ? Pretend : c.DeviceDpi / 96f;
#else
    public static float Zoom(this Control c) => c.DeviceDpi / 96f;
#endif

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Fill(Graphics g, Color c, RectangleF r, float radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var path = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    public static void Outline(Graphics g, Color c, RectangleF r, float radius, float width)
    {
        using var path = Round(RectangleF.Inflate(r, -width / 2, -width / 2), radius);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    /// <summary>Four round corners like brackets around a picture: make it fill the screen. inward: and back again.</summary>
    public static void Brackets(Graphics g, Color c, RectangleF r, bool inward)
    {
        float size = Math.Min(r.Width, r.Height), w = Math.Max(1.5f, size * 0.115f), half = (size - w) / 2, arm = size * 0.36f - w, round = size * 0.1f;
        using var pen = new Pen(c, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        foreach (var (x, y) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
        {
            // From the corner the arms go to the middle, or out of it
            float at = inward ? half - arm : half, way = inward ? 1 : -1, cx = r.X + r.Width / 2 + x * at, cy = r.Y + r.Height / 2 + y * at;
            PointF P(float along, float down) => new(cx + x * way * along, cy + y * way * down);
            using var p = new GraphicsPath();
            p.AddLine(P(arm, 0), P(round, 0));
            p.AddBezier(P(round, 0), P(round * 0.45f, 0), P(0, round * 0.45f), P(0, round));
            p.AddLine(P(0, round), P(0, arm));
            g.DrawPath(pen, p);
        }
    }

    public const TextFormatFlags Left = TextFormatFlags.VerticalCenter, Center = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter, Right = TextFormatFlags.VerticalCenter | TextFormatFlags.Right;

    public static void Text(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags = Left) =>
        TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

    /// <summary>A line of text on something see-through. The usual kind only works on solid ground.</summary>
    public static void TextOnGlass(Graphics g, string s, Font f, Color c, RectangleF r, TextFormatFlags flags)
    {
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip, LineAlignment = StringAlignment.Center };
        fmt.Alignment = (flags & TextFormatFlags.HorizontalCenter) != 0 ? StringAlignment.Center : (flags & TextFormatFlags.Right) != 0 ? StringAlignment.Far : StringAlignment.Near;
        using var b = new SolidBrush(c);
        g.DrawString(s, f, b, r, fmt);
    }

    /// <summary>Text that may take several lines.</summary>
    public static void Paragraph(Graphics g, string s, Font f, Color c, Rectangle r) =>
        TextRenderer.DrawText(g, s, f, r, c, TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);

    public static int ParagraphHeight(string s, Font f, int width) => TextRenderer.MeasureText(s, f, new Size(width, int.MaxValue), TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
    public static int Width(string s, Font f) => TextRenderer.MeasureText(s, f, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

    public static void Glyph(Graphics g, string glyph, Color c, Rectangle r, Font? font = null) =>
        TextRenderer.DrawText(g, glyph, font ?? Icons, r, c, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(nint hwnd, string? app, string? list);

    /// <summary>Colors a window's own title bar to match (Windows 11).</summary>
    public static void TitleBar(nint hwnd)
    {
        int dark = Current.Dark ? 1 : 0, caption = ColorTranslator.ToWin32(Side);
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
        DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
        DwmSetWindowAttribute(hwnd, 34, ref caption, 4);
    }

    public static void Scrollbars(Control c) { if (c.IsHandleCreated) SetWindowTheme(c.Handle, Current.Dark ? "DarkMode_Explorer" : "Explorer", null); }
}

/// <summary>Icons from Windows' own icon font.</summary>
public static class Glyphs
{
    public const string Home = "\uE80F", Clips = "\uE8B2", Keyboard = "\uE765", Settings = "\uE713", Replay = "\uE777", Record = "\uE7C8", Stop = "\uE71A", Pause = "\uE769", Play = "\uE768",
        Camera = "\uE722", Mic = "\uE720", MicOff = "\uF781", Folder = "\uE838", Delete = "\uE74D", Cut = "\uE8C6", Edit = "\uE70F", Back = "\uE72B", Close = "\uE8BB", Check = "\uE73E", Warning = "\uE7BA",
        Volume = "\uE767", Mute = "\uE74F", Crop = "\uE7A8", More = "\uE712", Down = "\uE70D", Search = "\uE721", Refresh = "\uE72C", Photo = "\uE8B9", Power = "\uE7E8", Monitor = "\uE7F4", Info = "\uE946",
        Start = "\uE892", End = "\uE893", Copy = "\uE8C8", Save = "\uE74E", Rename = "\uE8AC", Shrink = "\uE73F", Left = "\uE76B", Right = "\uE76C", Undo = "\uE7A7", Video = "\uE714", Open = "\uE8A7", Bolt = "\uE945", Download = "\uE896", Star = "\uE734", StarFull = "\uE735", Speed = "\uEC4A";
    /// <summary>These two aren't in the font, Encore draws them itself.</summary>
    public const string Full = "[ ]", Unfull = "] [";
}
