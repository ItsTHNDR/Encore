using System.Text.Json;
using Encore.Core;

namespace Encore.UI;

/// <summary>
/// The clips with a star, kept in a file next to the settings. A clip that's gone stays in there: it may come back from
/// the Recycle Bin, and then it still has its star.
/// </summary>
public sealed class Favorites
{
    static string Where => Path.Combine(Paths.Data, "favorites.json");

    readonly HashSet<string> all = new(StringComparer.OrdinalIgnoreCase);

    public Favorites()
    {
        try { foreach (var p in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Where)) ?? []) if (p != null) all.Add(p); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Error("Reading the favorites", e); }
    }

    public bool Has(string path) => all.Contains(path);

    public void Set(IEnumerable<string> paths, bool on)
    {
        bool any = false;
        foreach (var p in paths) any |= on ? all.Add(p) : all.Remove(p);
        if (any) Save();
    }

    /// <summary>A clip has a new name, or the folder it's in.</summary>
    public void Moved(string from, string to)
    {
        var inside = from + Path.DirectorySeparatorChar;
        var with = all.Where(p => p.Equals(from, StringComparison.OrdinalIgnoreCase) || p.StartsWith(inside, StringComparison.OrdinalIgnoreCase)).ToList();
        if (with.Count == 0) return;
        foreach (var p in with) { all.Remove(p); all.Add(to + p[from.Length..]); }
        Save();
    }

    /// <summary>Finds clips again that were put into another folder. Only by a name that has the date and time in it, no other clip has the same.</summary>
    public void Follow(List<Clip> clips)
    {
        if (all.Count == 0) return;
        var here = clips.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = all.Where(p => !here.Contains(p)).ToLookup(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);
        if (lost.Count == 0) return;
        bool any = false;
        foreach (var c in clips.Where(c => c.Unnamed && !all.Contains(c.Path)))
            foreach (var p in lost[Path.GetFileName(c.Path)])
                if (!File.Exists(p)) { all.Remove(p); any |= all.Add(c.Path); }
        if (any) Save();
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            var fresh = Where + ".new";
            File.WriteAllText(fresh, JsonSerializer.Serialize(all.Order(StringComparer.OrdinalIgnoreCase), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(fresh, Where, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Saving the favorites", e); }
    }
}
