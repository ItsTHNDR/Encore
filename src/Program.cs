using System.Diagnostics;
using Encore.App;

namespace Encore;

static class Program
{
    public const string AppName = "Encore";

    [STAThread]
    static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "--guard": return args.Length > 1 && int.TryParse(args[1], out var pid) ? Guard.Run(pid) : 1;
            case "--engine" or "--startup": return Host.Run(args);
            case "--ui": return UI.MainWindow.Run();
            case "--quit":
                if (Ipc.EngineRuns()) using (var c = new Ipc.Client()) c.Send(new() { Do = "quit" }).Wait(5000);
                Ipc.CloseWindow();
                for (int i = 0; i < 200 && (Ipc.EngineRuns() || Ipc.WindowOpen()); i++) Thread.Sleep(100);   // a recording may still be finishing
                return Ipc.EngineRuns() || Ipc.WindowOpen() ? 1 : 0;
            case "--make-icon" when args.Length > 2:
                using (var f = File.Create(args[1])) UI.Logo.WriteIco(f, [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]);
                UI.Logo.Preview(args[2]);
                return 0;
#if SELFTEST   // only on the PC Encore is made on
            case "--dev": return Dev.Run(args[1..]);
#endif
        }

        // Opened by hand: make sure it's running, then show the window
        if (!Ipc.EngineRuns()) Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--engine"]) { UseShellExecute = false })?.Dispose();
        return UI.MainWindow.Run();
    }
}
