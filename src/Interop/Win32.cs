using System.Runtime.InteropServices;
using System.Text;

namespace Encore.Interop;

[StructLayout(LayoutKind.Sequential)]
public record struct RECT
{
    public int Left, Top, Right, Bottom;
    public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
}

public static unsafe class Win32
{
    // Clock
    [DllImport("kernel32.dll")] static extern int QueryPerformanceCounter(out long v);
    [DllImport("kernel32.dll")] static extern int QueryPerformanceFrequency(out long v);
    static readonly long Freq = GetFreq();
    static long GetFreq() { QueryPerformanceFrequency(out var f); return f; }

    /// <summary>Now in 100 ns units. Same clock the screen capture and audio timestamps use.</summary>
    public static long Now
    {
        get
        {
            QueryPerformanceCounter(out var v);
            return Freq == 10_000_000 ? v : (long)((Int128)v * 10_000_000 / Freq);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(LASTINPUTINFO* i);
    /// <summary>How long nobody has touched the keyboard or mouse, in 100 ns units.</summary>
    public static long IdleTime
    {
        get
        {
            var i = new LASTINPUTINFO { Size = 8 };
            return GetLastInputInfo(&i) ? (uint)(Environment.TickCount - (int)i.Time) * 10_000L : 0;
        }
    }

    // Precise waiting
    [DllImport("kernel32.dll", SetLastError = true)] public static extern nint CreateWaitableTimerExW(nint sa, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern int SetWaitableTimer(nint h, long* due, int period, nint routine, nint arg, int resume);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll")] public static extern int CloseHandle(nint h);

    // Threads and process
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] public static extern nint AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll")] public static extern int AvRevertMmThreadCharacteristics(nint h);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [StructLayout(LayoutKind.Sequential)] struct PowerThrottling { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll")] static extern int SetProcessInformation(nint process, int cls, PowerThrottling* info, uint size);
    [DllImport("psapi.dll")] static extern int EmptyWorkingSet(nint process);

    /// <summary>Tells Windows not to slow this process down in the background (it has no window, so it otherwise would).</summary>
    public static void NoThrottling()
    {
        var t = new PowerThrottling { Version = 1, ControlMask = 0x5, StateMask = 0 };   // execution speed + timer resolution
        SetProcessInformation(GetCurrentProcess(), 4, &t, (uint)sizeof(PowerThrottling));
    }

    public static void TrimMemory() => EmptyWorkingSet(GetCurrentProcess());

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32.dll")] public static extern int GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    // Monitors
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX { public uint Size; public RECT Monitor, Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    public delegate bool MonitorEnumProc(nint monitor, nint hdc, nint rect, nint data);
    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] public static extern nint MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] public static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] public static extern nint MonitorFromRect(RECT* r, uint flags);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplayDevicesW(string? device, uint index, ref DISPLAY_DEVICE d, uint flags);

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode, Size = 220)]
    public struct DEVMODE
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(172)] public uint PelsWidth;
        [FieldOffset(176)] public uint PelsHeight;
        [FieldOffset(184)] public uint Frequency;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettingsW(string device, uint mode, ref DEVMODE dm);

    // Windows on screen
    public delegate bool EnumWindowsProc(nint hwnd, nint data);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc proc, nint data);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(nint parent, EnumWindowsProc proc, nint data);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    /// <summary>How a window is shown and where it goes back to.</summary>
    [StructLayout(LayoutKind.Sequential)] public struct WINDOWPLACEMENT { public uint Length, Flags, Show; public POINT Min, Max; public RECT Normal; }
    [StructLayout(LayoutKind.Sequential)] public struct WINDOWPOS { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(nint hwnd, WINDOWPLACEMENT* p);
    [DllImport("user32.dll")] public static extern bool SetWindowPlacement(nint hwnd, WINDOWPLACEMENT* p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint hwnd, char* s, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint hwnd, char* s, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attr, void* value, int size);

    public static string ClassName(nint hwnd) { var b = stackalloc char[256]; int n = GetClassNameW(hwnd, b, 256); return new string(b, 0, n); }
    public static string Title(nint hwnd) { var b = stackalloc char[512]; int n = GetWindowTextW(hwnd, b, 512); return new string(b, 0, n); }
    /// <summary>Hidden by Windows even though it says it's visible (other virtual desktop, suspended Store app).</summary>
    public static bool IsCloaked(nint hwnd) { int v = 0; return DwmGetWindowAttribute(hwnd, 14, &v, 4) == 0 && v != 0; }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint h, uint flags, char* name, ref uint size);

    /// <summary>Full path of a process's exe. Works for admin processes too. Null when Windows won't say.</summary>
    public static string? ExePath(uint pid)
    {
        var h = OpenProcess(0x1000, false, pid);   // query limited information
        if (h == 0) return null;
        try
        {
            var b = stackalloc char[1024];
            uint n = 1024;
            return QueryFullProcessImageNameW(h, 0, b, ref n) ? new string(b, 0, (int)n) : null;
        }
        finally { CloseHandle(h); }
    }

    // Hotkeys, popup window
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(nint hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessageW(string name);
}

/// <summary>Tells Windows that this thread has picture or sound to deliver on time, busy PC or not. Until it's disposed.</summary>
public readonly struct OnTime : IDisposable
{
    readonly nint h;
    public OnTime(string task) { uint i = 0; h = Win32.AvSetMmThreadCharacteristicsW(task, ref i); }
    public void Dispose() { if (h != 0) Win32.AvRevertMmThreadCharacteristics(h); }
}

/// <summary>Waits for a precise moment (Windows' normal sleep can be up to 15 ms late).</summary>
public sealed unsafe class Timer100ns : IDisposable
{
    readonly nint h = Win32.CreateWaitableTimerExW(0, 0, 2, 0x1F0003);   // high resolution

    /// <summary>Sleeps this long, in 100 ns units.</summary>
    public void Wait(long duration)
    {
        if (duration <= 0) return;
        long due = -duration;
        if (h == 0 || Win32.SetWaitableTimer(h, &due, 0, 0, 0, 0) == 0) { Thread.Sleep((int)(duration / 10_000)); return; }
        Win32.WaitForSingleObject(h, (uint)(duration / 10_000) + 1000);
    }

    public void Dispose() { if (h != 0) Win32.CloseHandle(h); }
}
