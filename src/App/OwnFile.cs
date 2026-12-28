using System.Reflection;
using System.Runtime.InteropServices;
using Encore.Core;

namespace Encore.App;

/// <summary>
/// The exe this runs from. It can be moved or renamed while Encore runs, and Windows goes on giving the old path then. So
/// Encore keeps hold of the file itself and asks where that is.
/// </summary>
public static class OwnFile
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint CreateFileW(string name, uint access, int share, nint security, int how, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetFinalPathNameByHandleW(nint file, [Out] char[] name, int size, int kind);

    static nint file = -1;
    static string? start;
    static string last = Environment.ProcessPath!;

    /// <summary>Comes first when Encore starts, while the path is still right. Nobody is kept from moving, renaming or deleting the file.</summary>
    public static void Remember()
    {
        file = CreateFileW(last, 0, 7, 0, 3, 0, 0);
        start = Look();
    }

    /// <summary>Where it is now, or was last if there's no telling.</summary>
    public static string Path
    {
        // As long as it stays where it was, the path Encore was started with is better: this one has no drive letters for network drives
        get => Look() is { } now ? last = now == start ? Environment.ProcessPath! : now : last;
    }

    static string? Look()
    {
        var name = new char[1024];
        int n = GetFinalPathNameByHandleW(file, name, name.Length, 0);
        if (n > name.Length) n = GetFinalPathNameByHandleW(file, name = new char[n], n, 0);
        if (n <= 0 || n >= name.Length) return null;
        var path = new string(name, 0, n);
        path = path.StartsWith(@"\\?\UNC\") ? @"\\" + path[8..] : path.StartsWith(@"\\?\") ? path[4..] : path;
        return path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) ? null : path;   // thrown away isn't moved
    }

    /// <summary>
    /// .NET is in the exe too, and gets each part of itself out of there when it's first needed, by the old path. Once the
    /// file was moved, whatever needs a part that isn't here yet just doesn't work, starting a recording for example. So
    /// all that Encore can ever need is loaded right away. It takes a fifth of a second and about 1 MB.
    /// </summary>
    public static void LoadAll()
    {
        var todo = new Queue<AssemblyName>(typeof(OwnFile).Assembly.GetReferencedAssemblies());
        var seen = new HashSet<string>();
        while (todo.TryDequeue(out var part))
            try { if (seen.Add(part.Name!)) foreach (var p in Assembly.Load(part).GetReferencedAssemblies()) todo.Enqueue(p); }
            catch (Exception e) when (e is IOException or BadImageFormatException) { Log.Write($"Without {part.Name}: {e.Message}"); }
    }
}
