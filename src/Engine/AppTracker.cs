using Encore.Capture;
using Encore.Core;
using Encore.Interop;

namespace Encore.Engine;

/// <summary>
/// Remembers which game or maximized program was on each monitor and when, to pick the folder a clip belongs in.
/// </summary>
public sealed class AppTracker : IDisposable
{
    const long Remember = 12 * 3600 * Clock.Second;

    readonly Dictionary<string, List<(long Since, AppId App)>> history = [];
    readonly object gate = new();
    readonly ManualResetEvent stop = new(false);
    readonly Thread thread;

    // Always on top of everything but never "the app on screen"
    static readonly HashSet<string> SkipClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow", "ForegroundStaging",
        "CEF-OSC-WIDGET", "EdgeUiInputTopWndClass", "MultitaskingViewFrame", "TaskListThumbnailWnd", "NarratorHelperWindow", "ThumbnailDeviceHelperWnd",
    };

    public AppTracker()
    {
        thread = new Thread(() =>
        {
            do
            {
                try { Sample(); } catch (Exception e) { Log.Error("Looking at windows", e); stop.WaitOne(5000); }
            }
            while (!stop.WaitOne(500));
        }) { IsBackground = true, Name = "App on screen", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>The game that has the keyboard right now, and the monitor it's on.</summary>
    public sealed record InFront(nint Window, string Device, uint Pid = 0);
    volatile InFront? front, shown;
    volatile bool wantFront, wantShown;
    /// <summary>Null when it isn't a game, or nobody wants to know. Up to half a second old.</summary>
    public InFront? Front => front;
    public bool WantFront { set => wantFront = value; }
    /// <summary>The game being played. Also while you're busy on another monitor, as long as nothing covers it.</summary>
    public InFront? Shown => shown;
    public bool WantShown { set => wantShown = value; }

    static readonly uint Me = (uint)Environment.ProcessId;

    /// <summary>The program filling each monitor right now. windows: gets the window it does that with.</summary>
    static Dictionary<string, AppId> Look(Dictionary<string, nint>? windows = null)
    {
        var found = new Dictionary<string, AppId>();
        var monitors = Monitors.Current;
        var front = Win32.GetForegroundWindow();
        Win32.EnumWindows((h, _) =>   // front to back
        {
            if (found.Count == monitors.Count) return false;
            if (!Win32.IsWindowVisible(h) || Win32.IsIconic(h)) return true;
            long ex = Win32.GetWindowLongPtr(h, -20);
            if ((ex & 0x80) != 0 || (ex & 0x80020) == 0x80020) return true;   // tool windows, see-through overlays
            if (!Win32.GetWindowRect(h, out var r) || r.Width < 200 || r.Height < 150) return true;

            var on = Win32.MonitorFromWindow(h, 0);
            var m = monitors.FirstOrDefault(x => x.Handle == on);
            if (m == null || found.ContainsKey(m.Device)) return true;
            var b = m.Bounds;
            bool full = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
            bool zoomed = Win32.IsZoomed(h);
            long area = Math.Max(0L, Math.Min(r.Right, b.Right) - Math.Max(r.Left, b.Left)) * Math.Max(0, Math.Min(r.Bottom, b.Bottom) - Math.Max(r.Top, b.Top));
            bool fills = full || zoomed || area >= 0.93 * b.Width * b.Height;
            if (!fills && h != front) return true;   // a window in the corner only counts if it's a game being played

            if (Whose(h, full && !zoomed, out uint _) is { } app && (fills || app.Game)) { found[m.Device] = app; if (windows != null) windows[m.Device] = h; }
            return true;
        }, 0);
        foreach (var m in monitors) found.TryAdd(m.Device, AppId.Desktop);
        return found;
    }

    /// <summary>The program a window belongs to. fullscreen: it covers the taskbar too. Null for parts of Windows and for Encore.</summary>
    static AppId? Whose(nint h, bool fullscreen, out uint program)
    {
        program = 0;
        var cls = Win32.ClassName(h);
        if (SkipClasses.Contains(cls) || Win32.IsCloaked(h)) return null;
        Win32.GetWindowThreadProcessId(h, out uint pid);
        if (pid == Me) return null;
        if (cls == "ApplicationFrameWindow") Win32.EnumChildWindows(h, (c, _) => { Win32.GetWindowThreadProcessId(c, out uint p); if (p != pid) { pid = p; return false; } return true; }, 0);
        program = pid;
        return Win32.ExePath(pid) is { } exe ? AppNames.Of(exe, Win32.Title(h), cls, fullscreen) : null;
    }

#if SELFTEST
    /// <summary>For tests: the first window with this title counts as the game being played.</summary>
    public static string? PretendGame = Environment.GetEnvironmentVariable("ENCORE_GAME");
    static InFront? Pretended()
    {
        InFront? it = null;
        Win32.EnumWindows((h, _) =>
        {
            if (Win32.Title(h) != PretendGame || !Win32.IsWindowVisible(h)) return true;
            Win32.GetWindowThreadProcessId(h, out uint pid);
            if (Monitors.Current.FirstOrDefault(m => m.Handle == Win32.MonitorFromWindow(h, 2)) is { } m) it = new(h, m.Device, pid);
            return it == null;
        }, 0);
        return it;
    }
#endif

    /// <summary>Asks Windows right now. Null if it isn't a game.</summary>
    public static InFront? Playing()
    {
#if SELFTEST
        if (PretendGame is { Length: > 0 }) return Pretended();
#endif
        var h = Win32.GetForegroundWindow();
        if (h == 0 || !Win32.IsWindowVisible(h) || Win32.IsIconic(h) || !Win32.GetWindowRect(h, out var r)) return null;
        var on = Win32.MonitorFromWindow(h, 2);
        if (Monitors.Current.FirstOrDefault(m => m.Handle == on) is not { } m) return null;
        var b = m.Bounds;
        bool full = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom && !Win32.IsZoomed(h);
        return Whose(h, full, out uint pid) is { Game: true } ? new(h, m.Device, pid) : null;
    }

    void Sample()
    {
        var now = Clock.Now;
        var windows = wantShown ? new Dictionary<string, nint>() : null;
        var apps = Look(windows);
        var game = wantFront || wantShown ? Playing() : null;
        front = wantFront ? game : null;
        shown = windows == null ? null : game ?? (shown is { } s && windows.GetValueOrDefault(s.Device) == s.Window ? s : null);
        lock (gate)
            foreach (var (device, app) in apps)
            {
                if (!history.TryGetValue(device, out var h)) history[device] = h = [];
                if (h.Count == 0 || h[^1].App != app) h.Add((now, app));
                while (h.Count > 1 && now - h[1].Since > Remember) h.RemoveAt(0);
            }
    }

    /// <summary>What's on that monitor at this very moment.</summary>
    public static AppId Now(string device)
    {
        try { return Look().GetValueOrDefault(device, AppId.Desktop); }
        catch (Exception e) { Log.Error("Looking at windows", e); return AppId.Desktop; }
    }

    public AppId Latest(string device) { lock (gate) return history.TryGetValue(device, out var h) && h.Count > 0 ? h[^1].App : AppId.Desktop; }

    /// <summary>
    /// The folder for a clip that covers from..to. A replay goes with the game being played, or one that was on screen
    /// for a good part of it (you saved from the desktop right after). Then the maximized program, then Desktop.
    /// A recording goes with whatever was on screen most, games first.
    /// </summary>
    public AppId Decide(string device, long from, long to, bool recording)
    {
        List<(long Since, AppId App)> h;
        lock (gate) h = history.TryGetValue(device, out var x) ? [.. x] : [];
        return Pick(h, from, to, recording);
    }

    public static AppId Pick(List<(long Since, AppId App)> h, long from, long to, bool recording)
    {
        var share = new Dictionary<AppId, long>();
        var last = AppId.Desktop;
        for (int i = 0; i < h.Count; i++)
        {
            long a = Math.Max(from, h[i].Since), b = i + 1 < h.Count ? Math.Min(to, h[i + 1].Since) : to;
            if (h[i].Since <= to) last = h[i].App;
            if (b > a) share[h[i].App] = share.GetValueOrDefault(h[i].App) + b - a;
        }
        long total = Math.Max(1, share.Values.Sum());
        var game = share.Where(s => s.Key.Game).OrderByDescending(s => s.Value).FirstOrDefault();
        var most = share.OrderByDescending(s => s.Value).FirstOrDefault();
        if (!recording && last.Game) return last;
        if (game.Key != null && game.Value >= 0.3 * total) return game.Key;
        if (recording) return most.Key ?? last;
        if (last != AppId.Desktop) return last;
        return most.Key != null && most.Value >= 0.5 * total ? most.Key : AppId.Desktop;
    }

    public void Dispose() { stop.Set(); thread.Join(2000); }
}
