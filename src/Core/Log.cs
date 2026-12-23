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

/// <summary>A small text log. Starts over at 1 MB, keeping the previous one.</summary>
public static class Log
{
    static readonly object gate = new();
    static string role = "app";
    public static bool ToConsole;

    public static void Role(string name) => role = name;

    public static void Write(string text)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{role}] {text}";
        if (ToConsole) Console.WriteLine(line);
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Paths.Data);
                var f = new FileInfo(Paths.LogFile);
                if (f.Exists && f.Length > 1_000_000) File.Move(Paths.LogFile, Path.Combine(Paths.Data, "encore.old.log"), true);
                using var s = new FileStream(Paths.LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                s.Write(Encoding.UTF8.GetBytes(line + Environment.NewLine));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void Error(string doing, Exception e) => Write($"{doing}: {e.GetType().Name}: {e.Message}{(e is Interop.NativeError ? "" : "\n" + e.StackTrace)}");
}
