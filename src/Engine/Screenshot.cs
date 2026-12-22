using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Encore.Capture;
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

    public static (int Width, int Height) Take(MonitorInfo monitor, string path)
    {
        using var gpu = new Gpu();
        using var screen = new ScreenCapture(gpu, monitor.Handle, cursor: false, 0);
        byte[]? px = null;
        int w = 0, h = 0;
        for (int i = 0; i < 400 && px == null; i++)
        {
            screen.TakeLatest((t, _, _, _) => px = gpu.ReadPixels(t, out w, out h));
            if (px == null) Thread.Sleep(5);
        }
        if (px == null) throw new TimeoutException("Windows isn't sending the screen's picture");
        for (int i = 3; i < px.Length; i += 4) px[i] = 255;
        var pin = GCHandle.Alloc(px, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
            var tmp = path + ".part";
            bmp.Save(tmp, ImageFormat.Png);
            File.Move(tmp, path, false);
        }
        finally { pin.Free(); }
        return (w, h);
    }
}
