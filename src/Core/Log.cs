using System.Security.AccessControl;
using System.Text;

namespace Encore.Core;

/// <summary>Where Encore keeps its own files (settings, log, temporary data). Clips live wherever the user says.</summary>
public static class Paths
{
    public static readonly string Data = Environment.GetEnvironmentVariable("ENCORE_DATA") is { Length: > 0 } d
        ? Path.GetFullPath(d) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Encore");
    /// <summary>Set when running from a scratch folder for tests, so nothing touches the real one.</summary>
    public static readonly bool Scratch = Environment.GetEnvironmentVariable("ENCORE_DATA") is { Length: > 0 };
#if SELFTEST
    /// <summary>No popups, and windows stay behind everything else.</summary>
    public static readonly bool Quiet = Environment.GetEnvironmentVariable("ENCORE_QUIET") is { Length: > 0 };
#endif
    public static string Settings => Path.Combine(Data, "settings.json");
    public static string LogFile => Path.Combine(Data, "encore.log");
}

/// <summary>
/// A small text log. Starts over at 1 MB, keeping the previous one. Written by a thread of its own: while something big is
/// being copied or installed, Windows can keep even one line waiting for many seconds, and nothing here may wait that long.
/// </summary>
public static class Log
{
    static readonly object gate = new();
    static readonly List<string> waiting = [];
    static bool writing, running;
    static string role = "app";
    public static bool ToConsole;

    public static void Role(string name) => role = name;

    public static void Write(string text)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{role}] {text}";
        if (ToConsole) Console.WriteLine(line);
        lock (gate)
        {
            if (waiting.Count < 5000) waiting.Add(line);
            if (!running)
            {
                running = true;
                new Thread(Run) { IsBackground = true, Name = "Log" }.Start();
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
            }
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>Waits until everything is in the file, but not forever. For right before the end.</summary>
    public static void Flush(int ms = 2000)
    {
        long until = Environment.TickCount64 + ms;
        lock (gate) while ((waiting.Count > 0 || writing) && until - Environment.TickCount64 is > 0 and var left) Monitor.Wait(gate, (int)left);
    }

    static void Run()
    {
        while (true)
        {
            string text;
            lock (gate)
            {
                writing = false;
                Monitor.PulseAll(gate);
                while (waiting.Count == 0) Monitor.Wait(gate);
                text = string.Concat(waiting.Select(l => l + Environment.NewLine));
                waiting.Clear();
                writing = true;
            }
            try
            {
                Directory.CreateDirectory(Paths.Data);
                var f = new FileInfo(Paths.LogFile);
                if (f.Exists && f.Length > 1_000_000) f.MoveTo(Path.Combine(Paths.Data, "encore.old.log"), true);
                // Only the right to add something: that way the engine, the guard and the window never write over each other's lines
                using var s = new FileInfo(Paths.LogFile).Create(FileMode.OpenOrCreate, FileSystemRights.AppendData | FileSystemRights.Synchronize, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None, null);
                s.Write(Encoding.UTF8.GetBytes(text));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void Error(string doing, Exception e) => Write($"{doing}: {e.GetType().Name}: {e.Message}{(e is Interop.NativeError ? "" : "\n" + e.StackTrace)}");
}
