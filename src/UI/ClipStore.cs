using System.Collections.Concurrent;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using Encore.Core;
using Encore.Edit;
using Encore.Interop;
using Encore.Media;

namespace Encore.UI;

/// <summary>One file in the clips tab.</summary>
public sealed class Clip
{
    public required string Path;
    public required string App;
    public ClipKind Kind;
    public DateTime When;
    public long Size;
    /// <summary>Filled in a moment after the list appears. Null while it's being looked at.</summary>
    public ClipInfo? Info;
    public bool Broken;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public bool Picture => Kind == ClipKind.Screenshot;
    /// <summary>Whether it still has the name Encore gave it. Then the date says it better.</summary>
    public bool Unnamed;
    public bool Edited;
}

/// <summary>Knows every clip in the save folders, with a small picture of each. Notices when files come and go.</summary>
public sealed class ClipStore : IDisposable
{
    readonly Control ui;
    readonly System.Windows.Forms.Timer soon = new() { Interval = 350 };
    readonly Dictionary<string, FileSystemWatcher?> watchers = new(StringComparer.OrdinalIgnoreCase);
    readonly BlockingCollection<Action> work = new(new ConcurrentStack<Action>());   // newest first: what's on screen now
    readonly Dictionary<string, (Bitmap? Picture, long Used)> thumbs = [];
    readonly HashSet<string> asked = [];
    readonly Thread worker;
    AppSettings settings;
    long uses;
    bool scanning, again;
    volatile bool closing;
    Gpu? gpu;

#if SELFTEST
    public bool Blind;
#endif
    public const int ThumbWidth = 400, ThumbHeight = 225;
    public List<Clip> Clips { get; private set; } = [];
    public Favorites Favorites { get; } = new();
    public bool Loaded { get; private set; }
    public event Action? Changed;

    public ClipStore(Control ui, AppSettings s)
    {
        this.ui = ui; settings = s;
        soon.Tick += (_, _) => { soon.Stop(); Scan(); };
        worker = new Thread(Work) { IsBackground = true, Name = "Clip pictures", Priority = ThreadPriority.BelowNormal };
        worker.Start();
    }

    /// <summary>Reads the folders again if they aren't the ones from before.</summary>
    public void Use(AppSettings s)
    {
        bool same = Loaded && All(settings).SequenceEqual(All(s), StringComparer.OrdinalIgnoreCase);
        settings = s;
        if (!same) Scan();
    }

    /// <summary>
    /// Keeps an eye on the folders that are there. The clips folder only appears with the first clip, and may be deleted
    /// and come back, so this is looked at again every time.
    /// </summary>
    /// <returns>True if a folder is new.</returns>
    bool Watch(List<string> there)
    {
        foreach (var gone in watchers.Keys.Except(there, StringComparer.OrdinalIgnoreCase).ToList()) { watchers[gone]?.Dispose(); watchers.Remove(gone); }
        bool any = false;
        foreach (var root in there)
        {
            if (watchers.ContainsKey(root)) continue;
            any = true;
            FileSystemWatcher? w = null;
            try
            {
                w = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size, SynchronizingObject = ui };
                void Look(object? _, EventArgs __)
                {
#if SELFTEST
                    if (Blind) return;
#endif
                    soon.Stop(); soon.Start();
                }
                w.Created += Look; w.Deleted += Look; w.Changed += Look;
                w.Renamed += (o, e) => { Favorites.Moved(e.OldFullPath, e.FullPath); Look(o, e); };
                w.Error += (_, _) => { if (closing) return; if (watchers.Remove(root, out var dead)) dead?.Dispose(); soon.Stop(); soon.Start(); };   // it's gone, or too much happened at once
                w.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { Log.Error($"Watching {root}", e); w?.Dispose(); w = null; }
            watchers[root] = w;   // some places can't be watched, no use trying again and again
        }
        return any;
    }

    /// <summary>Reads the folders again.</summary>
    public async void Scan() => await Look();

    /// <summary>Reads the folders again, also what didn't work before. Says how many clips are new.</summary>
    public async Task<int> Refresh()
    {
        while (scanning) await Task.Delay(20);
        var had = Clips.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Clips = [.. Clips.Where(c => !c.Broken)];
        lock (thumbs) foreach (var bad in thumbs.Where(t => t.Value.Picture == null).ToList()) thumbs.Remove(bad.Key);
        await Look();
        return Clips.Count(c => !had.Contains(c.Path));
    }

    async Task Look()
    {
        if (scanning) { again = true; return; }
        scanning = true;
        var before = Clips.ToDictionary(c => c.Path, StringComparer.OrdinalIgnoreCase);
        var s = settings;
        var (there, found) = await Task.Run(() => { var t = All(s).Where(Directory.Exists).ToList(); return (t, Find(s, t, before)); });
        scanning = false;
        if (closing) return;
        Clips = found; Loaded = true;
        Favorites.Follow(found);
        foreach (var c in found) if (c.Info == null && !c.Picture && !c.Broken) work.Add(() => Look(c));
        Changed?.Invoke();
        if (Watch(there) | again) { again = false; soon.Start(); }   // something may have come in between
    }

    /// <summary>A clip got a new name. Shows it right away instead of after the next look.</summary>
    public void Renamed(Clip c, string path)
    {
        // Another clip with this name may have had a star once
        if (Favorites.Has(c.Path)) Favorites.Moved(c.Path, path); else Favorites.Set([path], false);
        var (kind, when, extra, ours) = Parse(new FileInfo(path), !c.Picture);
        Clips = [.. Clips.Select(x => x == c ? new Clip { Path = path, App = c.App, Kind = ours ? kind : c.Kind, When = ours ? when : c.When, Size = c.Size, Info = c.Info, Broken = c.Broken, Edited = extra.StartsWith(" edited"), Unnamed = ours && extra == "" } : x)];
        Changed?.Invoke();
        Scan();
    }

    static IEnumerable<string> All(AppSettings s) => s.Roots().Concat(s.OldFolders).Distinct(StringComparer.OrdinalIgnoreCase);

    static List<Clip> Find(AppSettings s, List<string> roots, Dictionary<string, Clip> before)
    {
        var list = new List<Clip>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            bool old = s.OldFolders.Contains(root, StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Safe(() => Directory.GetDirectories(root)).Prepend(root))
                foreach (var f in Safe(() => new DirectoryInfo(dir).GetFiles()))
                {
                    bool mp4 = f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase), png = f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase);
                    if (!mp4 && !png || !seen.Add(f.FullName)) continue;
                    if (before.TryGetValue(f.FullName, out var had) && had.Size == f.Length) { list.Add(had); continue; }
                    var (kind, when, extra, ours) = Parse(f, mp4);
                    if (old && !ours) continue;   // not the clips folder anymore, so only what surely came from Encore
                    list.Add(new Clip { Path = f.FullName, App = dir == root ? "" : System.IO.Path.GetFileName(dir), Kind = kind, When = when, Size = f.Length, Edited = extra.StartsWith(" edited"), Unnamed = ours && (extra == "" || extra.StartsWith(" edited") || extra.StartsWith(" monitor") || extra.StartsWith(" (")) });
                }
        }
        return [.. list.OrderByDescending(c => c.When).ThenByDescending(c => c.Edited)];
    }

    static T[] Safe<T>(Func<T[]> f) { try { return f(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; } }

    static (ClipKind, DateTime, string Extra, bool Ours) Parse(FileInfo f, bool video)
    {
        var n = System.IO.Path.GetFileNameWithoutExtension(f.Name);
        foreach (var k in Enum.GetValues<ClipKind>())
        {
            var p = k + " ";
            if (!n.StartsWith(p, StringComparison.OrdinalIgnoreCase) || n.Length < p.Length + 19) continue;
            if (DateTime.TryParseExact(n.Substring(p.Length, 19), "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return (k, t, n[(p.Length + 19)..], true);
        }
        return (video ? ClipKind.Recording : ClipKind.Screenshot, f.CreationTime < f.LastWriteTime ? f.CreationTime : f.LastWriteTime, "", false);
    }

    // ---- pictures ----

    /// <summary>The clip's picture, or null while it's being made.</summary>
    public Bitmap? Thumb(Clip c)
    {
        var key = c.Path + c.Size;
        lock (thumbs)
        {
            if (thumbs.TryGetValue(key, out var t)) { thumbs[key] = (t.Picture, ++uses); return t.Picture; }
            if (!asked.Add(key)) return null;
        }
        work.Add(() => Make(c, key));
        return null;
    }

    void Look(Clip c)
    {
        try { c.Info = Mp4Reader.Info(c.Path); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { c.Broken = e is not IOException || e is EndOfStreamException; }
        Tell();
    }

    void Make(Clip c, string key)
    {
        Bitmap? b = null;
        try { b = c.Picture ? Small(c.Path) : Still(c.Path); }
        catch (Exception e) { Log.Write($"No picture for {System.IO.Path.GetFileName(c.Path)}: {e.Message}"); if (e is NativeError) { gpu?.Dispose(); gpu = null; } }
        lock (thumbs)
        {
            asked.Remove(key);
            thumbs[key] = (b, ++uses);
            if (thumbs.Count > 160) foreach (var old in thumbs.OrderBy(t => t.Value.Used).Take(40).ToList()) thumbs.Remove(old.Key);   // left to the garbage collector: the window may be drawing it
        }
        Tell();
    }

    static Bitmap Small(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var full = Image.FromStream(s, false, false);
        var b = new Bitmap(ThumbWidth, ThumbHeight, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.Black);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var r = Capture.Scaler.Fit(full.Width, full.Height, ThumbWidth, ThumbHeight);
        g.DrawImage(full, new Rectangle(r.Left, r.Top, r.Width, r.Height));
        return b;
    }

    /// <summary>A frame from a third of the way in, where something is usually going on.</summary>
    Bitmap? Still(string path)
    {
        using var r = new Mp4Reader(path);
        var v = r.Tracks.FirstOrDefault(t => t.Video);
        if (v == null || v.Samples.Count == 0) return null;
        gpu ??= new Gpu();
        using var d = new VideoDecoder(gpu, v);
        using var m = new BitmapMaker(gpu, ThumbWidth, ThumbHeight);
        d.Start(d.KeyBefore(d.TimeOf(v.Samples.Count / 3)));
        using var p = d.Next();
        return p.Ok ? m.Make(p, v.Width, v.Height) : null;
    }

    bool telling;
    void Tell()
    {
        if (telling || closing) return;
        telling = true;
        try { ui.BeginInvoke(() => { telling = false; Changed?.Invoke(); }); } catch (InvalidOperationException) { telling = false; }
    }

    void Work()
    {
        Com.RoInitialize(1);
        foreach (var a in work.GetConsumingEnumerable())
        {
            if (closing) break;
            try { a(); } catch (Exception e) { Log.Error("Clip pictures", e); }
        }
        gpu?.Dispose();
    }

    public void Dispose()
    {
        closing = true;
        work.CompleteAdding();
        foreach (var w in watchers.Values) w?.Dispose();
        soon.Dispose();
    }
}
