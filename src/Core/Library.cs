using System.Text;

namespace Encore.Core;

public enum ClipKind { Replay, Recording, Screenshot }

/// <summary>Decides where files go: one folder per game or program, inside the folder(s) the user picked.</summary>
public static class Library
{
    public const string DesktopFolder = "Desktop";

    public static string Root(this AppSettings s, ClipKind kind) => kind switch
    {
        ClipKind.Replay => s.ReplayFolder, ClipKind.Recording => s.RecordingFolder, _ => s.ScreenshotFolder,
    } ?? s.Folder;

    /// <summary>Everywhere clips can be right now.</summary>
    public static IEnumerable<string> Roots(this AppSettings s) =>
        Enum.GetValues<ClipKind>().Select(s.Root).Append(s.Folder).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>A free file name, like ...\Minecraft\Replay 2026-12-23 23-41-07.mp4. side: number of a monitor that isn't the main one.</summary>
    public static string NewFile(this AppSettings s, ClipKind kind, string app, DateTime when, int? side = null)
    {
        var folder = Path.Combine(s.Root(kind), FolderName(app));
        Directory.CreateDirectory(folder);
        var name = $"{kind} {when:yyyy-MM-dd HH-mm-ss}{(side is { } n ? $" monitor {n}" : "")}";
        lock (given)
        {
            var path = Free(folder, name, kind == ClipKind.Screenshot ? ".png" : ".mp4", given);
            if (given.Count >= 20) given.Dequeue();
            given.Enqueue(path);
            return path;
        }
    }

    /// <summary>The last names that were handed out. Two keys at once can want the same one before either file is there.</summary>
    static readonly Queue<string> given = [];

    /// <summary>That name, or with (2), (3) after it if it's taken.</summary>
    public static string Free(string folder, string name, string ext, IReadOnlyCollection<string>? taken = null)
    {
        for (int i = 1; ; i++)
        {
            var p = Path.Combine(folder, name + (i > 1 ? $" ({i})" : "") + ext);
            if (!File.Exists(p) && !File.Exists(p + Media.RecordingFile.Unfinished) && !File.Exists(p + ".part") && taken?.Contains(p) != true) return p;
        }
    }

    static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>A game's name as Windows accepts it for a folder.</summary>
    public static string FolderName(string app)
    {
        var bad = Path.GetInvalidFileNameChars();
        var b = new StringBuilder(app.Length);
        foreach (var c in app.Normalize())
            if (c is ':' or '/' or '\\' or '|') { if (b.Length > 0 && b[^1] != ' ') b.Append(' '); b.Append(c == ':' ? "" : "- "); }
            else if (c is '\u2122' or '\u00ae' or '\u00a9' || Array.IndexOf(bad, c) >= 0 || char.IsControl(c)) continue;   // TM, (R), (C)
            else b.Append(c);
        var s = string.Join(' ', b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.', '-');
        if (s.Length > 60) s = s[..60].TrimEnd(' ', '.', '-');
        if (s.Length == 0) return "Other";
        return Reserved.Contains(s, StringComparer.OrdinalIgnoreCase) ? s + "_" : s;
    }
}
