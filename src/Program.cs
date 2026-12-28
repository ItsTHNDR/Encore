using System.Diagnostics;
using System.Runtime.InteropServices;
using Encore.App;

// Everything Encore uses is Windows' own or a driver's. Not whatever goes by that name in the downloads folder, next to Encore.exe.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Encore;

static class Program
{
    public const string AppName = "Encore";
    /// <summary>Which of the two downloads this is, and what it's called on GitHub.</summary>
#if AMD
    public const string Card = "AMD", Download = "Encore-AMD.exe";
#else
    public const string Card = "NVIDIA", Download = "Encore.exe";
#endif

    [STAThread]
    static int Main(string[] args)
    {
        OwnFile.Remember();
#if SELFTEST
        Dev.WatchParts();
#endif
        switch (args.FirstOrDefault())
        {
            case "--guard": return args.Length > 1 && int.TryParse(args[1], out var pid) ? Guard.Run(pid) : 1;
            case "--engine" or "--startup": return Host.Run(args);
            case "--ui": return UI.MainWindow.Run();
            case "--quit": return Ipc.Quit() ? 0 : 1;
            case "--check": return Updates.Check().GetAwaiter().GetResult();
            case "--get": return Updates.Get().GetAwaiter().GetResult();
            case "--install" when args.Length > 1: return Updates.Install(args[1], args.Contains("--window"));
            case "--make-icon" when args.Length > 2:
                using (var f = File.Create(args[1])) UI.Logo.WriteIco(f, [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]);
                UI.Logo.Preview(args[2]);
                return 0;
#if SELFTEST   // only on the PC Encore is made on
            case "--dev": return Dev.Run(args[1..]);
#endif
            case { } other when other.StartsWith("--"): return 1;   // nothing this version knows, and no reason to take over from the Encore that runs
        }

        // Opened by hand: make sure it's running, and that it's this one, then show the window
        if (Ipc.EngineRuns() && Ipc.TakeOver() is { } running && File.Exists(running)) { Process.Start(new ProcessStartInfo(running, ["--ui"]) { UseShellExecute = false })?.Dispose(); return 0; }
        if (!Ipc.EngineRuns()) Process.Start(new ProcessStartInfo(OwnFile.Path, ["--engine"]) { UseShellExecute = false })?.Dispose();
        return UI.MainWindow.Run();
    }
}
