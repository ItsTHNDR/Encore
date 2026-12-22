using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Encore.Capture;
using Encore.Core;
using Encore.Interop;

namespace Encore.Engine;

/// <summary>A picture of one monitor, saved as PNG.</summary>
public static class Screenshot
{
    public static MonitorInfo UnderMouse()
    {
        Win32.GetCursorPos(out var p);
        var h = Win32.MonitorFromPoint(p, 2);
        var all = Monitors.All();
        return all.FirstOrDefault(m => m.Handle == h) ?? all[0];
    }

    public static void Take(MonitorInfo monitor, string path)
    {
        byte[]? px = null;
        int w = 0, h = 0;
        try { px = Capture(monitor, out w, out h); }
        catch (Exception e) when (e is NativeError or InvalidOperationException) { Log.Error("Screenshot", e); }

        var pin = px != null ? GCHandle.Alloc(px, GCHandleType.Pinned) : default;
        try
        {
            using var bmp = px != null ? new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject()) : Simple(monitor);
            var tmp = path + ".part";
            bmp.Save(tmp, ImageFormat.Png);
            File.Move(tmp, path, false);
        }
        finally { if (px != null) pin.Free(); }
    }

    /// <summary>The way the recordings see the screen. Null if nothing comes.</summary>
    static byte[]? Capture(MonitorInfo monitor, out int width, out int height)
    {
        var gpu = Gpu.Borrow();
        bool fine = false;
        try { var px = Capture(gpu, monitor, out width, out height); fine = true; return px; }
        finally { if (fine) gpu.GiveBack(); else gpu.Dispose(); }
    }

    static byte[]? Capture(Gpu gpu, MonitorInfo monitor, out int width, out int height)
    {
        using var screen = new ScreenCapture(gpu, monitor.Handle, cursor: false, 0);
        byte[]? px = null;
        int w = 0, h = 0;
        for (int i = 0; i < 300 && px == null; i++)
        {
            screen.TakeLatest((t, _, _, _) => px = gpu.ReadPixels(t, out w, out h));
            if (px == null) Thread.Sleep(5);
        }
        for (int i = 3; px != null && i < px.Length; i += 4) px[i] = 255;
        (width, height) = (w, h);
        return px;
    }

    /// <summary>The old way, in case the normal one doesn't answer. Misses some fullscreen games, but beats having nothing.</summary>
    static Bitmap Simple(MonitorInfo m)
    {
        Log.Write("Screenshot the old way");
        var b = new Bitmap(m.Bounds.Width, m.Bounds.Height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.CopyFromScreen(m.Bounds.Left, m.Bounds.Top, 0, 0, b.Size);
        return b;
    }
}
