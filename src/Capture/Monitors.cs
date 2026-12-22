using System.Runtime.InteropServices;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>One screen. Device is Windows' name for it, like \\.\DISPLAY1.</summary>
public sealed record MonitorInfo(nint Handle, string Device, string Name, RECT Bounds, bool Primary, int DesktopWidth, int DesktopHeight, int Hz)
{
    public int Number => int.TryParse(new string(Device.Where(char.IsDigit).ToArray()), out var n) ? n : 0;
}

public static unsafe class Monitors
{
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, uint* paths, uint* modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, uint* paths, byte* pathArray, uint* modes, byte* modeArray, nint topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(byte* packet);

    static volatile List<MonitorInfo>? current;
    /// <summary>The screens as of the last look (at most a second old while the engine runs). Costs nothing to ask.</summary>
    public static List<MonitorInfo> Current => current ??= All();
    /// <summary>Looks again. True if anything changed.</summary>
    public static bool Refresh()
    {
        var now = All();
        var before = current;
        if (now.Count == 0 && before != null) return false;   // in the middle of a change
        bool same = before != null && before.SequenceEqual(now);
        if (!same) current = now;
        return !same;
    }

#if SELFTEST
    /// <summary>Pretend this one was unplugged.</summary>
    public static volatile int Hidden;
#endif

    /// <summary>All screens in use, the main one first.</summary>
    public static List<MonitorInfo> All()
    {
        var names = FriendlyNames();
        var list = new List<MonitorInfo>();
        Win32.EnumDisplayMonitors(0, 0, (h, _, _, _) =>
        {
            var mi = new Win32.MONITORINFOEX { Size = 104 };
            if (!Win32.GetMonitorInfoW(h, ref mi)) return true;
            // The resolution set in Windows, not the one a fullscreen game switched to for now
            var dm = new Win32.DEVMODE { Size = 220 };
            int w = mi.Monitor.Width, ht = mi.Monitor.Height, hz = 60;
            if (Win32.EnumDisplaySettingsW(mi.Device, unchecked((uint)-1), ref dm) && dm.Frequency > 1) hz = (int)dm.Frequency;
            if (Win32.EnumDisplaySettingsW(mi.Device, unchecked((uint)-2), ref dm) && dm.PelsWidth > 0) { w = (int)dm.PelsWidth; ht = (int)dm.PelsHeight; }
            list.Add(new MonitorInfo(h, mi.Device, names.GetValueOrDefault(mi.Device, "Monitor"), mi.Monitor, (mi.Flags & 1) != 0, w, ht, hz));
            return true;
        }, 0);
#if SELFTEST
        if (Hidden != 0) { list.RemoveAll(m => m.Number == Hidden); if (list.Count > 0 && !list.Any(m => m.Primary)) list[0] = list[0] with { Primary = true }; }
#endif
        return [.. list.OrderByDescending(m => m.Primary).ThenBy(m => m.Number)];
    }

    static Dictionary<string, string> FriendlyNames()
    {
        var names = new Dictionary<string, string>();
        uint np, nm;
        if (GetDisplayConfigBufferSizes(2, &np, &nm) != 0) return names;   // active paths only
        fixed (byte* p = new byte[np * 72], m = new byte[nm * 64])
        {
            if (QueryDisplayConfig(2, &np, p, &nm, m, 0) != 0) return names;
            var q = stackalloc byte[420];
            for (uint i = 0; i < np; i++)
            {
                byte* path = p + i * 72;
                new Span<byte>(q, 420).Clear();
                *(int*)q = 1; *(int*)(q + 4) = 84; *(long*)(q + 8) = *(long*)path; *(uint*)(q + 16) = *(uint*)(path + 8);
                if (DisplayConfigGetDeviceInfo(q) != 0) continue;
                var device = new string((char*)(q + 20));
                new Span<byte>(q, 420).Clear();
                *(int*)q = 2; *(int*)(q + 4) = 420; *(long*)(q + 8) = *(long*)(path + 20); *(uint*)(q + 16) = *(uint*)(path + 28);
                if (DisplayConfigGetDeviceInfo(q) != 0) continue;
                var name = new string((char*)(q + 36));
                if (name.Length > 0) names[device] = name;
            }
        }
        return names;
    }
}
