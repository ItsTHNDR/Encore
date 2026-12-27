using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.App;

/// <summary>
/// A picture floating above everything else. Clicks go straight through it and it never takes the keyboard. It's a window
/// of its own, so whatever is below doesn't know about it.
/// </summary>
public sealed unsafe class Layer(string name) : NativeWindow, IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(nint hwnd, nint dc, Win32.POINT* at, Size* size, nint src, Win32.POINT* from, uint key, Blend* blend, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint o);

    bool? filmed;

    /// <summary>On screen right now.</summary>
    public bool Visible { get; private set; }

    /// <summary>Makes the window if there is none yet. film: whether recordings have it too.</summary>
    public void Ensure(bool film = false)
    {
        // Popup, always on top, see-through, click-through, not in alt-tab, never active
        if (Handle == 0) { filmed = null; CreateHandle(new CreateParams { Caption = name, Style = unchecked((int)0x80000000), ExStyle = 0x8 | 0x80000 | 0x20 | 0x80 | 0x08000000 }); }
        if (filmed == film) return;
        filmed = film;
        if (!Win32.SetWindowDisplayAffinity(Handle, film ? 0 : 0x11u) && !film) Core.Log.Write($"{name}: will show up in clips ({Marshal.GetLastPInvokeError()})");
    }

    public void Put(Bitmap picture, Point at, byte alpha = 255)
    {
        nint dc = CreateCompatibleDC(0), bmp = picture.GetHbitmap(Color.FromArgb(0)), old = SelectObject(dc, bmp);
        try
        {
            var p = new Win32.POINT { X = at.X, Y = at.Y };
            var from = new Win32.POINT();
            var size = picture.Size;
            var blend = new Blend { Alpha = alpha, Format = 1 };
            UpdateLayeredWindow(Handle, 0, &p, &size, dc, &from, 0, &blend, 2);
        }
        finally { SelectObject(dc, old); DeleteObject(bmp); DeleteDC(dc); }
    }

    /// <summary>Shows it above everything (again), or right below another one of these.</summary>
    public void Raise(nint below = 0)
    {
        Visible = true;
        Win32.SetWindowPos(Handle, below != 0 ? below : -1, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40);   // not moved, not activated
    }

    public void Hide()
    {
        if (!Visible) return;
        Visible = false;
        Win32.ShowWindow(Handle, 0);
    }

    public void Dispose() { Visible = false; if (Handle != 0) DestroyHandle(); }
}
