using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Edit;
using Encore.Engine;
using Encore.Interop;
using Encore.Media;

namespace Encore.UI;

/// <summary>A page that shows clips: draws their cards and knows what can be done with one.</summary>
public abstract class ClipCanvas(MainWindow window, ClipStore store) : Canvas
{
    protected readonly MainWindow Window = window;
    protected readonly ClipStore Store = store;

    /// <summary>The page already says which day each clip is from.</summary>
    protected virtual bool ByDay => false;

    /// <summary>The clips that are picked, by path, to do something with all of them. Null where that can't be done.</summary>
    protected virtual HashSet<string>? Picked => null;

    /// <summary>Picks a clip, or not anymore. through: and everything between it and the last one.</summary>
    protected virtual void Pick(Clip c, bool through) { }

    /// <summary>Height of a card this wide.</summary>
    protected int CardHeight(int width) => width * 9 / 16 + S(62);

    public static string Bytes(long bytes) => bytes switch
    {
        < 1_000_000 => $"{Math.Max(1, bytes / 1000)} KB",
        < 100_000_000 => $"{bytes / 1e6:0.0} MB",
        < 1_000_000_000 => $"{bytes / 1e6:0} MB",
        _ => $"{bytes / 1e9:0.0} GB",
    };

    public static string Length(double s) { int n = (int)Math.Round(s); return n < 3600 ? $"{n / 60}:{n % 60:00}" : $"{n / 3600}:{n / 60 % 60:00}:{n % 60:00}"; }

    public static string Day(DateTime t) => t.Date == DateTime.Today ? "Today" : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : t.Date > DateTime.Today.AddDays(-7) ? t.ToString("dddd") : t.Year == DateTime.Today.Year ? t.ToString("MMMM d") : t.ToString("MMMM d, yyyy");

    protected static string TitleOf(Clip c) => c.Unnamed && c.App != "" ? c.App + (c.Edited ? " (edited)" : "") : c.Name;
    public static string KindName(ClipKind k) => k switch { ClipKind.Replay => "Replay", ClipKind.Recording => "Recording", _ => "Screenshot" };
    static string KindGlyph(ClipKind k) => k switch { ClipKind.Replay => Glyphs.Replay, ClipKind.Recording => Glyphs.Video, _ => Glyphs.Camera };

    protected void ClipCard(Graphics g, Rectangle r, Clip c)
    {
        string id = "clip:" + c.Path;
        float h = Ease(id + "~", Hot(id) || Hot(id + ":folder") || Hot(id + ":more") || Hot(id + ":star") || Hot(id + ":pick"));
        if (h > 0) { DrawCard(g, r, c, h); Marks(g, r, c, Ease(id + ":star~", Hot(id + ":star")), Ease(id + ":pick~", Hot(id + ":pick"))); }
        else g.DrawImageUnscaled(Still(c, r.Size, g), r.Location);
        Hit(id, r, () =>
        {
            bool through = (ModifierKeys & Keys.Shift) != 0;
            if (Picked != null && (through || (ModifierKeys & Keys.Control) != 0)) Pick(c, through); else Window.Open(c);
        }, menu: at => More(c, at));
        CardButtons(g, r, c, drawn: h <= 0);
    }

    void CardButtons(Graphics g, Rectangle r, Clip c, bool drawn)
    {
        string id = "clip:" + c.Path;
        int y = r.Y + r.Width * 9 / 16 + S(14);
        Button(g, id + ":folder", new Rectangle(r.Right - S(76), y, S(34), S(34)), "", () => Reveal(c.Path), Look.Quiet, Glyphs.Folder, tip: "Open where it's saved", drawn: drawn);
        Button(g, id + ":more", new Rectangle(r.Right - S(42), y, S(34), S(34)), "", () => More(c, new Point(r.Right - S(42), y + S(36))), Look.Quiet, Glyphs.More, drawn: drawn);
        bool star = Store.Favorites.Has(c.Path);
        Hit(id + ":star", Rectangle.Inflate(StarRoom(r), S(4), S(4)), () => Star([c], !star), star ? "Remove from favorites" : "Add to favorites");
        if (Picked is { } p) Hit(id + ":pick", Rectangle.Inflate(PickRoom(r), S(4), S(4)), () => Pick(c, (ModifierKeys & Keys.Shift) != 0), p.Contains(c.Path) ? "Deselect" : "Select");
    }

    Rectangle StarRoom(Rectangle card) => new(card.Right - S(37), card.Y + S(8), S(29), S(29));
    Rectangle PickRoom(Rectangle card) => new(card.X + S(8), card.Y + S(8), S(29), S(29));

    /// <summary>The star and the circle on a card's picture. star, pick: how much the mouse is on them.</summary>
    void Marks(Graphics g, Rectangle r, Clip c, float star, float pick)
    {
        bool favorite = Store.Favorites.Has(c.Path);
        var s = StarRoom(r);
        using (var b = new SolidBrush(Color.FromArgb(150 + (int)(70 * star), 0, 0, 0))) g.FillEllipse(b, s);
        Glyph(g, favorite ? Glyphs.StarFull : Glyphs.Star, favorite ? Theme.Gold : Theme.Mix(Color.FromArgb(225, 225, 230), Color.White, star), s);
        if (Picked is not { } picked) return;
        bool on = picked.Contains(c.Path);
        var o = RectangleF.Inflate(PickRoom(r), -S(3), -S(3));
        using (var b = new SolidBrush(on ? Theme.Mix(Theme.AccentButton, Theme.AccentHover, pick) : Color.FromArgb(110 + (int)(70 * pick), 0, 0, 0))) g.FillEllipse(b, o);
        using (var ring = new Pen(Color.FromArgb(on || pick > 0.5f ? 255 : 220, 255, 255, 255), Math.Max(1.5f, 1.8f * K))) g.DrawEllipse(ring, o);
        if (!on) return;
        float x = o.X + o.Width / 2, y = o.Y + o.Height / 2;
        using var tick = new Pen(Color.White, 2.2f * K) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(tick, new PointF[] { new(x - 4.8f * K, y + 0.4f * K), new(x - 1.4f * K, y + 3.8f * K), new(x + 5 * K, y - 3.4f * K) });
    }

    readonly Dictionary<string, (string Of, Bitmap Picture)> stills = [];
    long stillPixels;

    /// <summary>A card nobody points at, as a picture. Drawing dozens of them for every little thing that moves would be slow in a big window.</summary>
    Bitmap Still(Clip c, Size size, Graphics to)
    {
        var of = $"{size} {K} {Theme.Current.Name} {DateTime.Today:d} {TitleOf(c)} {c.When} {c.Size} {c.Info?.Seconds} {c.Broken} {Store.Thumb(c)?.GetHashCode()} {Store.Favorites.Has(c.Path)} {Picked?.Contains(c.Path)}";
        if (stills.TryGetValue(c.Path, out var had))
        {
            if (had.Of == of) return had.Picture;
            stillPixels -= had.Picture.Width * had.Picture.Height;
            had.Picture.Dispose();
        }
        if (stillPixels > 20_000_000) DropStills();   // more than twice a 4K screen
        var b = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        b.SetResolution(to.DpiX, to.DpiY);
        var r = new Rectangle(Point.Empty, size);
        // Straight onto a bitmap, Windows blends the edges of text with black. So it's drawn on the side and copied.
        using (var sheet = BufferedGraphicsManager.Current.Allocate(to, r))
        {
            var g = sheet.Graphics;
            g.Clear(Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            DrawCard(g, r, c, 0);
            Marks(g, r, c, 0, 0);
            int y = r.Width * 9 / 16 + S(14);
            Glyph(g, Glyphs.Folder, Theme.Text2, new Rectangle(r.Right - S(76), y, S(34), S(34)));
            Glyph(g, Glyphs.More, Theme.Text2, new Rectangle(r.Right - S(42), y, S(34), S(34)));
            using var picture = Graphics.FromImage(b);
            sheet.Render(picture);
        }
        stills[c.Path] = (of, b);
        stillPixels += size.Width * size.Height;
        return b;
    }

    void DropStills() { foreach (var s in stills.Values) s.Picture.Dispose(); stills.Clear(); stillPixels = 0; }
    protected override void Dispose(bool disposing) { if (disposing) DropStills(); base.Dispose(disposing); }

    void DrawCard(Graphics g, Rectangle r, Clip c, float h)
    {
        Theme.Fill(g, Theme.Mix(Theme.Card, Theme.CardHover, h), r, S(12));
        var p = new Rectangle(r.X, r.Y, r.Width, r.Width * 9 / 16);

        // The picture, with the card's round corners on top
        using (var shape = new GraphicsPath())
        {
            float d = S(24);
            shape.AddArc(p.X, p.Y, d, d, 180, 90); shape.AddArc(p.Right - d, p.Y, d, d, 270, 90);
            shape.AddLine(p.Right, p.Bottom, p.X, p.Bottom); shape.CloseFigure();
            if (Store.Thumb(c) is { } t) g.DrawImageUnscaled(Cut(t, p.Size, g), p.Location);
            else
            {
                using (var b = new SolidBrush(Theme.Mix(Theme.Card, Color.Black, 0.35f))) g.FillPath(b, shape);
                Glyph(g, c.Broken ? Glyphs.Warning : KindGlyph(c.Kind), Theme.Text3, p, Theme.IconsBig);
            }
            if (h > 0) { using var veil = new SolidBrush(Color.FromArgb((int)(70 * h), 0, 0, 0)); g.FillPath(veil, shape); }
        }
        if (h > 0 && !c.Broken)
        {
            int n = S(46);
            var o = new RectangleF(p.X + (p.Width - n) / 2f, p.Y + (p.Height - n) / 2f, n, n);
            using (var b = new SolidBrush(Color.FromArgb((int)(210 * h), Theme.AccentButton))) g.FillEllipse(b, o);
            if (h > 0.5f) Glyph(g, c.Picture ? Glyphs.Open : Glyphs.Play, Color.White, Rectangle.Round(o));
        }
        if (c.Info is { } info && info.Seconds > 0)
        {
            var text = Length(info.Seconds);
            int w = WidthOf(text, Theme.SmallStrong) + S(14);
            var badge = new Rectangle(p.Right - w - S(8), p.Bottom - S(30), w, S(22));
            Theme.Fill(g, Color.FromArgb(180, 0, 0, 0), badge, S(6));
            Write(g, text, Theme.SmallStrong, Color.White, badge, Theme.Center);
        }

        int x = r.X + S(14), y = p.Bottom + S(10), buttons = S(76);
        Write(g, TitleOf(c), Theme.Strong, Theme.TextMain, new Rectangle(x, y, r.Width - S(20) - buttons, S(22)));
        // The day only where the page doesn't say it, and the size only if there's room
        var when = $"{(ByDay || c.When.Date == DateTime.Today ? "" : Day(c.When) + ", ")}{c.When:h:mm tt}";
        var full = $"{when} \u00b7 {Bytes(c.Size)}";
        int room = r.Width - S(20) - buttons;
        Write(g, WidthOf(full, Theme.Small) <= room ? full : when, Theme.Small, Theme.Text2, new Rectangle(x, y + S(21), room, S(20)));
        if (Picked?.Contains(c.Path) == true) Theme.Outline(g, Theme.Accent, r, S(12), Math.Max(2, 2 * K));
    }

    static readonly Dictionary<Bitmap, Bitmap> cuts = [];

    /// <summary>A clip's picture in the size it's shown at, with the card's round corners. Kept, so scrolling and hovering stay smooth.</summary>
    Bitmap Cut(Bitmap t, Size size, Graphics to)
    {
        if (cuts.TryGetValue(t, out var had) && had.Size == size) return had;
        if (cuts.Count > 40) { foreach (var old in cuts.Values) old.Dispose(); cuts.Clear(); }
        had?.Dispose();
        var r = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        r.SetResolution(to.DpiX, to.DpiY);
        using var g = Graphics.FromImage(r);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        using var b = new TextureBrush(t, WrapMode.Clamp);
        b.ScaleTransform((float)size.Width / t.Width, (float)size.Height / t.Height);
        using var shape = new GraphicsPath();
        float d = S(24);
        shape.AddArc(0, 0, d, d, 180, 90); shape.AddArc(size.Width - d, 0, d, d, 270, 90);
        shape.AddLine(size.Width, size.Height, 0, size.Height); shape.CloseFigure();
        g.FillPath(b, shape);
        return cuts[t] = r;
    }

    void More(Clip c, Point at)
    {
        bool star = Store.Favorites.Has(c.Path);
        if (Picked?.Contains(c.Path) == true && Picked.Count > 1)
        {
            var all = AllPicked;
            star = all.All(x => Store.Favorites.Has(x.Path));
            OpenMenu(
            [
                (star ? $"Remove {all.Count} from favorites" : $"Add {all.Count} to favorites", false, () => Star(all, !star)),
                ($"Copy {all.Count}", false, () => Copy(all)),
                ($"Delete {all.Count}", false, DeletePicked),
                ("-", false, () => { }),
                ("Deselect this one", false, () => Pick(c, false)),
            ], at);
            return;
        }
        OpenMenu(
        [
            (c.Picture ? "Open" : "Play and edit", false, () => Window.Open(c)),
            ("Open in the default app", false, () => Start(c.Path)),
            ("Show in folder", false, () => Reveal(c.Path)),
            ("-", false, () => { }),
            (star ? "Remove from favorites" : "Add to favorites", false, () => Star([c], !star)),
            .. Picked is { } p ? new (string, bool, Action)[] { (p.Contains(c.Path) ? "Deselect" : "Select", false, () => Pick(c, false)) } : [],
            ("-", false, () => { }),
            ("Copy", false, () => Copy(c)),
            ("Rename", false, () => Rename(c)),
            ("Delete", false, () => Delete(c)),
        ], at);
    }

    /// <summary>Everything that's picked, in the order of the page.</summary>
    protected List<Clip> AllPicked => Picked is { } p ? [.. Store.Clips.Where(c => p.Contains(c.Path))] : [];

    /// <summary>Gives clips a star, or takes it away.</summary>
    protected virtual void Star(IReadOnlyCollection<Clip> clips, bool on) { Store.Favorites.Set(clips.Select(c => c.Path), on); Invalidate(); }

    // ---- what can be done with a clip ----

    public static void Start(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { Log.Error("Opening the file", e); }
    }

    /// <summary>Opens the folder with this file selected.</summary>
    public static void Reveal(string path)
    {
        try { Process.Start("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"")?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { Log.Error("Opening the folder", e); }
    }

    /// <summary>Puts a clip on the clipboard, ready to paste into Discord. Screenshots also go as a picture.</summary>
    protected void Copy(Clip c) { if (ForOthers(c) is { } edit) CopyWith(c, edit); else CopyFile(c.Path, c.Picture); }

    /// <summary>Several at once. The ones that have to be made first come one after the other.</summary>
    protected async void Copy(List<Clip> clips)
    {
        if (clips.Count == 1) { Copy(clips[0]); return; }
        var all = clips.Select(c => (Clip: c, Edit: ForOthers(c))).ToList();
        int n = 0, of = all.Count(c => c.Edit != null);
        if (of > 0) SweepCopies();
        var files = new List<string>();
        foreach (var (c, edit) in all)
        {
            if (edit == null) { files.Add(c.Path); continue; }
            if (CopyOf(c) is not { } target || !await Make(of == 1 ? "Copying" : $"Copying, {++n} of {of}", c.Path, edit, target)) return;
            files.Add(target);
        }
        CopyFiles(files);
    }

    /// <summary>Keyboard and mouse are a layer that only Encore shows, so they have to be drawn into the picture first. Null if there are none.</summary>
    static Edit.Edit? ForOthers(Clip c)
    {
        var info = c.Info;
        try { if (!c.Picture) info ??= Mp4Reader.Info(c.Path); } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        return info?.Keys is { } corner ? new Edit.Edit { Keys = KeyOverlay.Spot(corner, info.Width, info.Height) } : null;
    }

#if SELFTEST
    /// <summary>Gets what would be copied, so tests leave alone what's on the user's clipboard.</summary>
    public static Action<object>? Copied;
    /// <summary>Gets what would go to the Recycle Bin.</summary>
    public static Action<string[]>? Trashed;
#endif

    protected void CopyFile(string path, bool picture) => CopyFiles([path], picture);

    /// <summary>picture: there's just one and it's a screenshot, so it goes as a picture too.</summary>
    void CopyFiles(List<string> paths, bool picture = false)
    {
#if SELFTEST
        if (Copied != null) { Copied(paths.Count == 1 ? paths[0] : paths); return; }
#endif
        try
        {
            var d = new DataObject();
            d.SetFileDropList([.. paths]);
            if (picture) { using var full = Image.FromFile(paths[0]); d.SetImage(new Bitmap(full)); }
            Clipboard.SetDataObject(d, true);
            Window.Toast(paths.Count == 1 ? "Copied. Paste it wherever you want." : $"Copied {paths.Count}. Paste them wherever you want.");
        }
        catch (Exception e) when (e is ExternalException or IOException or OutOfMemoryException) { Log.Error("Copying", e); Window.Toast("Couldn't copy that"); }
    }

    // ---- making a new file out of a clip ----

    CancellationTokenSource? making;
    string makingWhat = "";
    double made;

    /// <summary>A file is being made. The page is covered until it's done.</summary>
    public bool Busy => making != null;

    /// <summary>
    /// Makes a file out of a clip with everything that was changed about it, and shows how far it is. False if that was
    /// cancelled or didn't work, which it says by itself.
    /// </summary>
    protected async Task<bool> Make(string what, string source, Edit.Edit edit, string target)
    {
        if (making != null) return false;
        var stop = making = new CancellationTokenSource();
        makingWhat = what; made = 0;
        Focus();
        Invalidate();
        Exception? wrong = null;
        var done = new TaskCompletionSource();
        new Thread(() =>
        {
            Com.RoInitialize(1);
            try { Exporter.Run(source, edit, target, p => { made = p; try { BeginInvoke(Invalidate); } catch (InvalidOperationException) { } }, stop.Token); }
            catch (Exception e) { wrong = e; }
            done.SetResult();
        }) { IsBackground = true, Name = what }.Start();
        await done.Task;
        making = null;
        bool cancelled = stop.IsCancellationRequested;
        stop.Dispose();
        Invalidate();
        if (wrong == null) return true;
        try { File.Delete(target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (cancelled) { Window.Toast("Cancelled"); return false; }
        Log.Error(what, wrong);
        Ask("That didn't work", wrong is InvalidOperationException ? wrong.Message : wrong is IOException ? "The file couldn't be written. Is the drive full?" : "Something went wrong with that clip. The original is untouched.", ("OK", Look.Primary, null));
        return false;
    }

    protected override void DrawCover(Graphics g)
    {
        if (making == null) return;
        Cover(g);
        var b = Box(g, S(380), S(150));
        int x = b.X + S(24), w = b.Width - S(48);
        Write(g, makingWhat + "...", Theme.Heading, Theme.TextMain, new Rectangle(x, b.Y + S(20), w, S(28)));
        Write(g, $"{made * 100:0}%", Theme.Strong, Theme.Text2, new Rectangle(x, b.Y + S(20), w, S(28)), Theme.Right);
        Theme.Fill(g, Theme.Track, new RectangleF(x, b.Y + S(62), w, S(6)), S(3));
        Theme.Fill(g, Theme.Accent, new RectangleF(x, b.Y + S(62), Math.Max(S(6), (float)(w * made)), S(6)), S(3));
        Button(g, "cancel", new Rectangle(b.Right - S(24) - S(90), b.Bottom - S(20) - S(36), S(90), S(36)), "Cancel", () => making?.Cancel());
    }

    static readonly string Copies = Path.Combine(Path.GetTempPath(), Paths.Scratch ? "EncoreTest" : "Encore", "Copies");

    /// <summary>Copies a clip the way it looks after this edit. The clipboard only takes files, so it's made into one first.</summary>
    protected async void CopyWith(Clip c, Edit.Edit edit)
    {
        SweepCopies();
        if (CopyOf(c) is { } target && await Make("Copying", c.Path, edit, target)) CopyFile(target, false);
    }

    /// <summary>Where a file goes that's only made to be pasted. Null if that doesn't work, which it says by itself.</summary>
    string? CopyOf(Clip c)
    {
        var target = Path.Combine(Copies, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}", c.Name + ".mp4");
        try { Directory.CreateDirectory(Path.GetDirectoryName(target)!); return target; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Copying", e); Window.Toast("Couldn't copy that"); return null; }
    }

    /// <summary>
    /// Files that were only made to be pasted somewhere. Nobody says when that's done, so they stay for a while, and as
    /// long as they're the thing that would be pasted.
    /// </summary>
    public static void SweepCopies()
    {
        if (!Directory.Exists(Copies)) return;
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { foreach (var f in Clipboard.GetFileDropList()) if (Path.GetDirectoryName(f) is { } d) held.Add(d); } catch (ExternalException) { return; }   // somebody else has it open, next time then
        foreach (var d in Directory.GetDirectories(Copies))
            if (!held.Contains(d) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > TimeSpan.FromHours(1))
                try { Directory.Delete(d, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    protected void Rename(Clip c, Action<string>? after = null) => AskText("Rename", c.Name, "Rename", n =>
    {
        foreach (var bad in Path.GetInvalidFileNameChars()) n = n.Replace(bad, ' ');
        n = n.Trim(' ', '.');
        if (n == "" || n == c.Name) return;
        try
        {
            var to = Library.Free(Path.GetDirectoryName(c.Path)!, n, Path.GetExtension(c.Path));
            File.Move(c.Path, to);
            if (Picked?.Remove(c.Path) == true) Picked.Add(to);
            Store.Renamed(c, to);
            after?.Invoke(to);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Window.Toast("Couldn't rename it. Is it open somewhere?"); }
    });

    protected void Delete(Clip c, Action? after = null) => Ask($"Delete this {KindName(c.Kind).ToLowerInvariant()}?", "It goes to the Recycle Bin, so you can still get it back.",
        ("Cancel", Look.Normal, null), ("Delete", Look.Red, () =>
        {
            after?.Invoke();
            if (!Trash(c.Path)) Window.Toast("Couldn't delete it. Is it open somewhere?");
            Store.Scan();
        }));

    protected virtual void DeletePicked() => Delete(AllPicked);

    /// <summary>Several at once. note: anything about them that's good to know first.</summary>
    protected void Delete(List<Clip> clips, string note = "")
    {
        if (clips.Count == 0) return;
        if (clips.Count == 1 && note == "") { Delete(clips[0]); return; }
        int stars = clips.Count(c => Store.Favorites.Has(c.Path));
        if (stars > 0) note = $" {(stars == clips.Count ? clips.Count == 1 ? "It's a favorite" : "All of them are favorites" : stars == 1 ? "One of them is a favorite" : $"{stars} of them are favorites")}.{note}";
        Ask(clips.Count == 1 ? $"Delete this {KindName(clips[0].Kind).ToLowerInvariant()}?" : $"Delete these {clips.Count} clips?", $"{(clips.Count == 1 ? "It goes" : "They go")} to the Recycle Bin, so you can still get {(clips.Count == 1 ? "it" : "them")} back.{note}",
            ("Cancel", Look.Normal, null), ("Delete", Look.Red, () =>
            {
                int left = Trash([.. clips.Select(c => c.Path)]);
                Window.Toast(left == 0 ? clips.Count == 1 ? "It's in the Recycle Bin" : $"{clips.Count} clips are in the Recycle Bin" : $"Couldn't delete {left} of them. Are they open somewhere?");
                Store.Scan();
            }));
    }

    /// <summary>An edit was saved. Says so, with what people usually want next.</summary>
    public void Saved(string path, string? note)
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch (IOException) { }
        Ask("Saved", note ?? $"{Path.GetFileName(path)}, {Bytes(size)}",
            ("Show in folder", Look.Normal, () => Reveal(path)), ("Copy", Look.Normal, () => CopyFile(path, path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))), ("Done", Look.Primary, null));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOp { public nint Window; public uint Do; public string From; public string? To; public ushort Flags; public int Aborted; public nint Map; public string? Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOp op);

    /// <summary>Moves a file to the Recycle Bin. Never deletes for good: a drive without one says no.</summary>
    public static bool Trash(string path) => Trash([path]) == 0;

    /// <summary>All in one go, so Explorer's undo brings all of them back. Says how many are still there.</summary>
    static int Trash(string[] paths)
    {
#if SELFTEST
        if (Trashed != null) { Trashed(paths); return paths.Count(File.Exists); }
#endif
        var op = new FileOp { Do = 3, From = string.Join('\0', paths) + "\0\0", Flags = 0x40 | 0x10 | 0x400 | 0x4 | 0x4000 };   // undoable, no questions, no windows, but refuse if it can't be undone
        int r = SHFileOperationW(ref op);
        var left = paths.Where(File.Exists).ToArray();
        if (r != 0 || op.Aborted != 0) Log.Write($"Recycle Bin said no ({r:X}) to {left.Length} of {paths.Length}: {left.FirstOrDefault()}");
        // It stops at the first one that doesn't work, the ones after it may still go
        return paths.Length > 1 ? left.Count(p => !Trash(p)) : left.Length;
    }
}
