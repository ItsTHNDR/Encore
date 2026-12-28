using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Interop;

namespace Encore.App;

/// <summary>A few bytes the engine and its guard both see.</summary>
public sealed class Heart : IDisposable
{
    readonly MemoryMappedFile file = MemoryMappedFile.CreateOrOpen(Ipc.Name("Heart"), 64);
    readonly MemoryMappedViewAccessor view;
    public Heart() => view = file.CreateViewAccessor();

    /// <summary>Goes up once a second while everything works.</summary>
    public long Beats { get => view.ReadInt64(0); set => view.Write(0, value); }
    /// <summary>The user chose to quit, so don't bring it back.</summary>
    public bool Quit { get => view.ReadInt32(8) != 0; set => view.Write(8, value ? 1 : 0); }

    public void Dispose() { view.Dispose(); file.Dispose(); }
}

/// <summary>
/// A second, tiny copy of Encore that only watches the first. If that one crashes or freezes, it's running again a
/// second or two later. The engine watches the guard in turn.
/// </summary>
public static class Guard
{
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out int code);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, int code);
    static bool WindowsIsClosing => GetSystemMetrics(0x2000) != 0;

    static readonly int[] Pauses = [300, 2000, 5000, 15000, 30000, 60000];
    const int Look = 5000, Frozen = 7;   // looks without a beat before it counts as frozen

    public static int Run(int pid)
    {
        Log.Role("guard");
        using var only = new Mutex(false, Ipc.Name("Guard"));
        if (!Ipc.Take(only, 0)) return 0;
        using var heart = new Heart();
        int quick = 0;
        bool back = false;
        OwnFile.LoadAll();
        Win32.TrimMemory();
        while (true)
        {
            var since = Stopwatch.StartNew();
            int code = Watch(pid, heart);
            if (heart.Quit || code == 0 || WindowsIsClosing) return 0;

            // Ended by hand right after it was brought back: someone really wants it gone
            if (code == 1 && back && since.Elapsed.TotalSeconds < 30) { Log.Write("Ended by hand twice, staying off"); return 0; }

            quick = since.Elapsed.TotalSeconds < 60 ? Math.Min(quick + 1, Pauses.Length - 1) : 0;
            Log.Write($"Encore ended unexpectedly ({code:X8}), starting it again{(quick > 1 ? $" in {Pauses[quick] / 1000} s" : "")}");
            Thread.Sleep(Pauses[quick]);
            if (heart.Quit || WindowsIsClosing) return 0;
            pid = Start();
            back = true;
            Win32.TrimMemory();
        }
    }

    /// <summary>Waits until it ends, or ends it if it froze. Returns its exit code.</summary>
    static int Watch(int pid, Heart heart)
    {
        nint engine = pid == 0 ? 0 : OpenProcess(0x100000 | 0x1000 | 1, false, pid);   // wait for it, ask about it, end it
        if (engine == 0) return -1;
        try
        {
            long last = heart.Beats;
            int still = 0;
            while (true)
            {
                if (Win32.WaitForSingleObject(engine, Look) == 0) return GetExitCodeProcess(engine, out int code) ? code : -1;
                if (heart.Quit) return 0;
                long now = heart.Beats;
                // Counted in looks, not in time, so the PC sleeping doesn't look like a freeze
                still = now == last ? still + 1 : 0;
                last = now;
                if (still < Frozen) continue;
                Log.Write("Encore is frozen, ending it");
                TerminateProcess(engine, -2);
                Win32.WaitForSingleObject(engine, 5000);
                return -2;
            }
        }
        finally { Win32.CloseHandle(engine); }
    }

    static int Start()
    {
        try { using var p = Process.Start(new ProcessStartInfo(OwnFile.Path, ["--engine", "--again", "--guard-is", Environment.ProcessId.ToString()]) { UseShellExecute = false }); return p?.Id ?? 0; }
        catch (Exception e) { Log.Error("Starting Encore", e); return 0; }   // the exe is being replaced, say. Tried again.
    }

    /// <summary>Starts a guard for this process.</summary>
    public static Process? Hire()
    {
        try { return Process.Start(new ProcessStartInfo(OwnFile.Path, ["--guard", Environment.ProcessId.ToString()]) { UseShellExecute = false }); }
        catch (Exception e) { Log.Error("Starting the guard", e); return null; }
    }
}
