using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Encore.Capture;
using Encore.Engine;
using Encore.Interop;
using Encore.UI;

namespace Encore.App;

/// <summary>
/// The little card that slides in at the top right ("Replay saved"). Clicks go straight through it, it never takes the
/// keyboard, and it's left out of recordings.
/// </summary>
public sealed unsafe class Popup : NativeWindow, IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(nint hwnd, nint dc, Win32.POINT* at, Size* size, nint src, Win32.POINT* from, uint key, Blend* blend, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint o);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    Bitmap? card;
    Point home;
    int slide;
    long shownAt, lasts;
    bool visible;

    /// <summary>Whether Windows agreed to leave it out of recordings.</summary>
    public bool Hidden { get; private set; }

    public Popup() => timer.Tick += (_, _) => Step();

    void Ensure()
    {
        if (Handle != 0) return;
        // Popup, always on top, see-through, click-through, not in alt-tab, never active
        CreateHandle(new CreateParams { Caption = "Encore popup", Style = unchecked((int)0x80000000), ExStyle = 0x8 | 0x80000 | 0x20 | 0x80 | 0x08000000 });
        Hidden = Win32.SetWindowDisplayAffinity(Handle, 0x11);
        if (!Hidden) Core.Log.Write($"Popups will show up in clips ({Marshal.GetLastPInvokeError()})");
    }

    public void Show(Notice n)
    {
        Ensure();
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
        visible = true;
        Step();
        Win32.SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40);   // back on top, shown, not activated
        timer.Start();
    }

    void Step()
    {
        if (!visible || card == null) { timer.Stop(); return; }
        double t = (Core.Clock.Now - shownAt) / 1e7, end = lasts / 1e7;
        double a = t < 0.18 ? 1 - Math.Pow(1 - t / 0.18, 3) : t > end ? Math.Max(0, 1 - (t - end) / 0.25) : 1;
        Put(new Point(home.X + (int)(slide * (1 - Math.Min(1, a))), home.Y), (byte)(255 * a));
        if (t > end + 0.25) { visible = false; timer.Stop(); Win32.ShowWindow(Handle, 0); card.Dispose(); card = null; }
    }

    void Put(Point at, byte alpha)
    {
        nint dc = CreateCompatibleDC(0), bmp = card!.GetHbitmap(Color.FromArgb(0)), old = SelectObject(dc, bmp);
        try
        {
            var p = new Win32.POINT { X = at.X, Y = at.Y };
            var from = new Win32.POINT();
            var size = card.Size;
            var blend = new Blend { Alpha = alpha, Format = 1 };
            UpdateLayeredWindow(Handle, 0, &p, &size, dc, &from, 0, &blend, 2);
        }
        finally { SelectObject(dc, old); DeleteObject(bmp); DeleteDC(dc); }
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

    public void Dispose() { timer.Dispose(); card?.Dispose(); if (Handle != 0) DestroyHandle(); }
}
