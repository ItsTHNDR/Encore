using System.Runtime.InteropServices;
using Encore.App;
using Encore.Capture;
using Encore.Core;
using Encore.Edit;
using Encore.Engine;
using Encore.Interop;

namespace Encore.Stats;

/// <summary>
/// FPS, temperatures and so on in a corner of the game while it's played. A small picture floating above the game, like
/// the popups: nothing goes into the game itself. Unless it's wanted in clips, Windows leaves it out of everything that
/// films the screen. Measures and draws on a thread of its own, which only exists while the overlay is on.
/// </summary>
/// <param name="popup">The popup's window while there is one: that goes on top.</param>
public sealed unsafe class PerfOverlay(AppTracker apps, Func<nint> popup) : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Message { public nint Window; public uint What; public nint W, L; public uint Time; public Win32.POINT At; public uint More; }
    [DllImport("user32.dll")] static extern bool PeekMessageW(Message* m, nint window, uint from, uint to, uint remove);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(Message* m);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint ms, uint wake, uint flags);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint window, Win32.POINT* p);

    const long Draws = Clock.Second / 2, Reads = Clock.Second, Raises = Clock.Second, Forgets = 10 * Clock.Second;

    readonly AutoResetEvent wake = new(false);
    Thread? thread;
    volatile PerfChoice choice = new();
    /// <summary>Goes up when it's turned off. A thread that was stuck in the driver just then doesn't go on next to a new one.</summary>
    volatile int round;

#if SELFTEST
    /// <summary>What's on screen: where, and the text.</summary>
    public (Rectangle At, string Text)? Seen;
    public string Way = "";
    /// <summary>How long one round took lately, in ms.</summary>
    public readonly List<double> Took = [];
#endif

    /// <summary>Takes over what was chosen. On or off right away.</summary>
    public void Use(PerfChoice c)
    {
        choice = c;
        apps.WantShown = c.On;
        if (c.On && thread is not { IsAlive: true })
        {
            int mine = round;
            thread = new Thread(() => Run(mine)) { IsBackground = true, Name = "Performance overlay" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        else if (!c.On && thread != null) { round++; wake.Set(); thread.Join(3000); thread = null; }
        wake.Set();
    }

    public void Dispose() { Use(new()); wake.Dispose(); }

    void Run(int mine)
    {
        int misses = 0;
        while (round == mine)
            try { Work(mine); }
            catch (Exception e)
            {
                Log.Error("The performance overlay", e);
                if (++misses >= 3) { Log.Write("Leaving the performance overlay out"); return; }
                Thread.Sleep(1000);
            }
    }

    void Work(int mine)
    {
        using var layer = new Layer("Encore performance overlay");
        using var sensors = new Sensors();
        using var frames = new FrameCounter(() => Gpu.Cards().Select(c => c.Luid));
        Health? health = null;
        PerfChoice? drawn = null;
        string text = "";
        Bitmap? picture = null;
        Point at = default;
        float size = 0;
        long read = 0, draw = 0, raise = 0, last = long.MinValue / 2;
        bool measured = false;
        try
        {
            nint signal = wake.SafeWaitHandle.DangerousGetHandle();
            while (round == mine)
            {
                MsgWaitForMultipleObjectsEx(1, &signal, layer.Visible ? 100u : 250u, 0x4FF, 4);
                Message m;
                while (PeekMessageW(&m, 0, 0, 0, 1)) DispatchMessageW(&m);
                if (round != mine) break;

                long now = Clock.Now;
#if SELFTEST
                var began = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var c = choice;
                if (Game() is not { } game || Monitors.Current.FirstOrDefault(x => x.Device == game.Device) is not { } monitor || Area(game, monitor) is not { } area)
                {
                    layer.Hide();
#if SELFTEST
                    Seen = null;
#endif
                    // Whoever just looked something up on the desktop is back soon
                    if (now - last > Forgets) { frames.Watch(0); (health, measured) = (null, false); }
                    continue;
                }
                last = now;
                frames.Watch(game.Pid);
                if (now >= read) { read = now + Reads; measured = health != null; health = sensors.Read(); if (!measured) read = now + Reads / 2; }
                if (!measured) continue;   // shares need a moment to look at

                float want = PerfPicture.SizeOn(new(monitor.Bounds.Width, monitor.Bounds.Height), c.Size, area.Size);
                if (now >= draw || c != drawn || want != size)
                {
                    draw = now + Draws;
                    var r = new PerfReading(frames.Read(), health!, DateTime.Now);
                    var say = PerfPicture.Text(c, r);
                    if (say != text || c != drawn || want != size)
                    {
                        picture?.Dispose();
                        picture = PerfPicture.Draw(c, r, want);
                        (text, drawn, size, at) = (say, c, want, new(int.MinValue, 0));
                    }
                }
                if (picture == null) { layer.Hide(); continue; }

                int edge = (int)Math.Round(KeyOverlay.Margin(area.Width, area.Height));
                var spot = new Point(
                    c.Corner is Media.Corner.TopLeft or Media.Corner.BottomLeft ? area.Left + edge : area.Right - edge - picture.Width,
                    c.Corner is Media.Corner.TopLeft or Media.Corner.TopRight ? area.Top + edge : area.Bottom - edge - picture.Height);
                layer.Ensure(c.InClips);
                if (spot != at) { layer.Put(picture, spot); at = spot; }
                if (!layer.Visible || now >= raise) { raise = now + Raises; layer.Raise(popup()); }
#if SELFTEST
                Seen = (new Rectangle(spot, picture.Size), text); Way = frames.Way;
                lock (Took) { if (Took.Count > 1000) Took.RemoveAt(0); Took.Add(System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds); }
#endif
            }
        }
        finally { picture?.Dispose(); }
    }

    /// <summary>The game to show it on. Faster than waiting for the tracker when something else comes up in front of it.</summary>
    AppTracker.InFront? Game()
    {
        if (apps.Shown is not { } g || Win32.IsIconic(g.Window) || !Win32.IsWindowVisible(g.Window)) return null;
#if SELFTEST
        if (AppTracker.PretendGame is { Length: > 0 }) return g;
#endif
        var front = Win32.GetForegroundWindow();
        if (front == 0 || front == g.Window || Win32.MonitorFromWindow(front, 2) != Win32.MonitorFromWindow(g.Window, 2)) return g;
        Win32.GetWindowThreadProcessId(front, out uint pid);
        return pid == g.Pid ? g : null;
    }

    /// <summary>What there is to see of it, without its frame.</summary>
    static Rectangle? Area(AppTracker.InFront g, MonitorInfo on)
    {
        if (!Win32.GetClientRect(g.Window, out var r) || r.Width < 200 || r.Height < 150) return null;
        var p = new Win32.POINT();
        if (!ClientToScreen(g.Window, &p)) return null;
        var a = new Rectangle(p.X, p.Y, r.Width, r.Height);
        a.Intersect(Rectangle.FromLTRB(on.Bounds.Left, on.Bounds.Top, on.Bounds.Right, on.Bounds.Bottom));
        return a.Width < 200 || a.Height < 150 ? null : a;
    }
}
