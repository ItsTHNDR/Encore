using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Encore.Capture;
using Encore.Engine;
using Encore.UI;

namespace Encore.App;

/// <summary>
/// The little card that slides in at the top right ("Replay saved"). Clicks go straight through it, it never takes the
/// keyboard, and it's left out of recordings.
/// </summary>
public sealed class Popup : IDisposable
{
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    readonly Layer layer = new("Encore popup");
    Bitmap? card;
    Point home;
    int slide;
    long shownAt, lasts;

    /// <summary>Its window while it's on screen, else 0. From any thread.</summary>
    public nint Window => window;
    volatile nint window;

#if SELFTEST
    /// <summary>For tests: so faint that nobody notices.</summary>
    public static double Strength = 1;
#endif

    public Popup() => timer.Tick += (_, _) => Step();

    public void Show(Notice n)
    {
        layer.Ensure();
        var m = Monitors.Current.FirstOrDefault(x => x.Primary) ?? Monitors.Current.FirstOrDefault();
        if (m == null) return;
        GetDpiForMonitor(m.Handle, 0, out uint dpi, out _);
        float k = Math.Max(96, dpi) / 96f;
        card?.Dispose();
        card = Draw(n, k);
        int gap = (int)(12 * k);
        home = new Point(m.Bounds.Right - card.Width - gap, m.Bounds.Top + gap + (int)(16 * k));
        slide = (int)(26 * k);
        lasts = n.Kind is NoticeKind.Problem or NoticeKind.Tray or NoticeKind.Updated ? 5 * Core.Clock.Second : 26 * Core.Clock.Second / 10;
        shownAt = Core.Clock.Now;
        window = layer.Handle;
        Step();
        layer.Raise();
        timer.Start();
    }

    void Step()
    {
        if (card == null) { timer.Stop(); return; }
        double t = (Core.Clock.Now - shownAt) / 1e7, end = lasts / 1e7;
        double a = t < 0.18 ? 1 - Math.Pow(1 - t / 0.18, 3) : t > end ? Math.Max(0, 1 - (t - end) / 0.25) : 1;
        var at = new Point(home.X + (int)(slide * (1 - Math.Min(1, a))), home.Y);
#if SELFTEST
        a *= Strength;
#endif
        layer.Put(card, at, (byte)(255 * a));
        if (t > end + 0.25) { window = 0; timer.Stop(); layer.Hide(); card.Dispose(); card = null; }
    }

    public static Bitmap Draw(Notice n, float k)
    {
        var (glyph, color) = n.Kind switch
        {
            NoticeKind.ReplaySaved or NoticeKind.Saving => (Glyphs.Replay, Theme.Accent),
            NoticeKind.RecordingStarted or NoticeKind.RecordingResumed => (Glyphs.Record, Theme.Red),
            NoticeKind.RecordingPaused => (Glyphs.Pause, Theme.Warning),
            NoticeKind.RecordingSaved => (Glyphs.Check, Theme.Good),
            NoticeKind.Screenshot => (Glyphs.Camera, Theme.Accent),
            NoticeKind.MicMuted => (Glyphs.MicOff, Theme.Red),
            NoticeKind.MicOn => (Glyphs.Mic, Theme.Good),
            NoticeKind.ReplayOn => (Glyphs.Replay, Theme.Accent),
            NoticeKind.ReplayOff => (Glyphs.Replay, Theme.Text3),
            NoticeKind.PerfOn => (Glyphs.Speed, Theme.Accent),
            NoticeKind.PerfOff => (Glyphs.Speed, Theme.Text3),
            NoticeKind.Tray => (Glyphs.Replay, Theme.Accent),
            NoticeKind.Updating => (Glyphs.Download, Theme.Accent),
            NoticeKind.Updated => (Glyphs.Check, Theme.Good),
            _ => (Glyphs.Warning, Theme.Warning),
        };
        using var title = new Font(Theme.Strong.FontFamily, 14.5f * k, FontStyle.Bold, GraphicsUnit.Pixel);
        using var body = new Font(Theme.Small.FontFamily, 12.5f * k, FontStyle.Regular, GraphicsUnit.Pixel);
        using var icons = new Font(Theme.Icons.FontFamily, 18f * k, FontStyle.Regular, GraphicsUnit.Pixel);
        using var scratch = new Bitmap(1, 1);
        using var mg = Graphics.FromImage(scratch);
        mg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        float tw = Math.Max(mg.MeasureString(n.Title, title, 10000, fmt).Width, n.Detail == "" ? 0 : mg.MeasureString(n.Detail, body, 10000, fmt).Width);
        float textW = Math.Clamp(tw + 4 * k, 90 * k, 330 * k), edge = 10 * k, h = (n.Detail == "" ? 52 : 62) * k, w = 62 * k + textW + 18 * k;

        var bmp = new Bitmap((int)Math.Ceiling(w + edge * 2), (int)Math.Ceiling(h + edge * 2), PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;   // the crisp kind needs a solid background
        for (int i = 6; i >= 1; i--) Theme.Fill(g, Color.FromArgb(9, 0, 0, 0), new RectangleF(edge - i * k, edge - i * k + 2 * k, w + i * 2 * k, h + i * 2 * k), 14 * k + i * k);
        var r = new RectangleF(edge, edge, w, h);
        Theme.Fill(g, Color.FromArgb(246, Theme.Card), r, 14 * k);
        Theme.Outline(g, Color.FromArgb(90, Theme.Text3), r, 14 * k, Math.Max(1, k));
        var dot = new RectangleF(r.X + 13 * k, r.Y + (h - 36 * k) / 2, 36 * k, 36 * k);
        Theme.Fill(g, Color.FromArgb(46, color), dot, 11 * k);
        using (var b = new SolidBrush(color)) g.DrawString(glyph, icons, b, dot, new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        float x = r.X + 62 * k;
        using (var b = new SolidBrush(Theme.TextMain)) g.DrawString(n.Title, title, b, new RectangleF(x, r.Y + (n.Detail == "" ? (h - 20 * k) / 2 : 11 * k), textW, 22 * k), fmt);
        if (n.Detail != "") using (var b = new SolidBrush(Theme.Text2)) g.DrawString(n.Detail, body, b, new RectangleF(x, r.Y + 33 * k, textW, 20 * k), fmt);
        return bmp;
    }

    public void Dispose() { timer.Dispose(); card?.Dispose(); layer.Dispose(); }
}
