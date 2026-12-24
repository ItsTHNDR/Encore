using Encore.Core;

namespace Encore.UI;

/// <summary>All clips, newest first, by day. Several can be picked to do something with all of them.</summary>
sealed class ClipsPage(MainWindow window, ClipStore store) : ClipCanvas(window, store)
{
    static readonly string[] Kinds = ["All", "Replays", "Recordings", "Screenshots", "Favorite"];
    const int Starred = 4;
    int kind;
    string? app;
    protected override bool ByDay => true;

    /// <summary>What this tab shows, newest first.</summary>
    List<Clip> Here => [.. Store.Clips.Where(c => (app == null || c.App == app) &&
        (kind == Starred ? Store.Favorites.Has(c.Path) : (kind == 0 || (int)c.Kind == kind - 1) && !(Window.HideFavorites && Store.Favorites.Has(c.Path))))];

    protected override void Draw(Graphics g)
    {
        int pad = S(30), w = Width - pad * 2, top = S(126), gap = S(16);
        var all = Store.Clips;
        if (app != null && Store.Loaded && !all.Any(c => c.App == app)) app = null;
        if (picked.Count > 0 && !ReferenceEquals(all, known)) picked.IntersectWith(all.Select(c => c.Path));   // some may be gone
        known = all;
        var list = Here;

        int y = BeginScroll(g, new Rectangle(0, top, Width, Math.Max(1, Height - top))) + S(4);
        if (list.Count == 0) Empty(g, all.Count > 0);
        else
        {
            int n = Math.Max(2, (w + gap) / (S(226) + gap)), cw = (w - gap * (n - 1)) / n, ch = CardHeight(cw), i = 0;
            DateTime day = default;
            foreach (var c in list)
            {
                if (c.When.Date != day)
                {
                    if (i % n != 0) y += ch + gap;
                    if (day != default) y += S(12);
                    day = c.When.Date; i = 0;
                    if (y + S(34) > top && y < Height) Write(g, Day(day), Theme.SmallStrong, Theme.Text2, new Rectangle(pad, y, w, S(26)));
                    y += S(34);
                }
                var r = new Rectangle(pad + i % n * (cw + gap), y, cw, ch);
                if (r.Bottom > top && r.Top < Height) ClipCard(g, r, c);   // the rest isn't on screen
                if (++i % n == 0) y += ch + gap;
            }
            if (i % n != 0) y += ch + gap;
        }
        EndScroll(g, y + S(14));

        // The part that stays put
        using (var b = new SolidBrush(Back)) g.FillRectangle(b, 0, 0, Width, top);
        int x = pad + w;
        void Tool(string id, string glyph, string tip, Action click, bool enabled = true, Color? tint = null) { Button(g, id, new Rectangle(x - S(36), S(26), S(36), S(36)), "", click, Look.Quiet, glyph, enabled, tip, tint); x -= S(40); }
        void Text(string id, string text, int width, Action click, string tip, bool enabled = true) { Button(g, id, new Rectangle(x - width, S(26), width, S(36)), text, click, enabled: enabled, tip: tip); x -= width + S(8); }
        Tool("folder", Glyphs.Folder, "Open the clips folder", () => { var f = Window.Link.Settings.Folder; try { Directory.CreateDirectory(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Start(f); });
        Tool("refresh", Glyphs.Refresh, "Look for clips again (F5)", LookAgain, !looking);
        x -= S(6);
        int here = list.Count(c => picked.Contains(c.Path));
        bool every = here > 0 && here == list.Count;
        string on = $"Select all ({here})", off = $"Deselect all ({here})";
        Text("all", every ? off : on, Math.Max(ButtonWidth(on), ButtonWidth(off)) - S(8), () => PickAll(!every), every ? "Deselect everything in this tab" : "Select everything in this tab (Ctrl+A)", list.Count > 0);
        if (picked.Count > 0)
        {
            Text("clear", $"Clear selection ({picked.Count})", ButtonWidth($"Clear selection ({picked.Count})") - S(8), Clear, "Select nothing anymore (Esc)");
            bool stars = picked.All(Store.Favorites.Has);
            Tool("delete", Glyphs.Delete, picked.Count == 1 ? "Delete it" : $"Delete all {picked.Count} (Del)", DeletePicked);
            Tool("copy", Glyphs.Copy, "Copy, to paste it into Discord (Ctrl+C)", () => Copy(AllPicked));
            Tool("star", stars ? Glyphs.StarFull : Glyphs.Star, stars ? "Remove from favorites" : "Add to favorites", () => Star(AllPicked, !stars), tint: stars ? Theme.Gold : null);
        }
        Write(g, "Clips", Theme.Title, Theme.TextMain, new Rectangle(pad, S(26), S(200), S(34)));
        int from = pad + WidthOf("Clips", Theme.Title) + S(14), count = picked.Count > 0 ? picked.Count : list.Count;
        if (count > 0)
        {
            var some = picked.Count > 0 ? $"{count} selected" : $"{count} {(count == 1 ? "clip" : "clips")}";
            var size = $"{some}, {Bytes(picked.Count > 0 ? AllPicked.Sum(c => c.Size) : list.Sum(c => c.Size))}";
            Write(g, WidthOf(size, Theme.Body) < x - from ? size : some, Theme.Body, Theme.Text2, new Rectangle(from, S(32), Math.Max(1, x - from), S(28)));
        }

        int tabs = SegmentsWidth(Kinds);
        Segments(g, "kind", new Rectangle(pad, S(76), tabs, S(38)), Kinds, kind, i => { kind = i; ScrollTo(0); Invalidate(); });
        from = pad + tabs + S(10);
        if (kind != Starred)
        {
            bool hide = Window.HideFavorites;
            int hw = ButtonWidth("Hide Favorite", Glyphs.Star) - S(4);
            Button(g, "hide", new Rectangle(from, S(76), hw, S(38)), "Hide Favorite", () => { Window.HideFavorites = !hide; ScrollTo(0); Invalidate(); }, hide ? Look.Primary : Look.Normal, hide ? Glyphs.Check : Glyphs.Star, tip: hide ? "Show clips with a star here too" : "Leave out clips with a star");
            from += hw + S(10);
        }
        var apps = all.Where(c => c.App != "").GroupBy(c => c.App, StringComparer.OrdinalIgnoreCase).OrderByDescending(a => a.Max(c => c.When)).Select(a => (Name: a.Key, Count: a.Count())).ToList();
        int aw = Math.Min(S(230), pad + w - from);
        if (apps.Count > 1 || app != null)
            Choice(g, "app", new Rectangle(pad + w - aw, S(76), aw, S(38)), app ?? (aw > S(180) ? "All games and apps" : "All apps"), () =>
                apps.Select(a => ($"{a.Name}  ({a.Count})", a.Name == app, (Action)(() => { app = a.Name; ScrollTo(0); Invalidate(); }))).Prepend(("All games and apps", app == null, () => { app = null; ScrollTo(0); Invalidate(); })));
        if (ScrollPosition > 0) using (var line = new Pen(Theme.Line)) g.DrawLine(line, 0, top - 1, Width, top - 1);
    }

    // ---- picking several ----

    /// <summary>The picked ones stay that way in the other tabs too, until they're cleared.</summary>
    readonly HashSet<string> picked = new(StringComparer.OrdinalIgnoreCase);
    List<Clip>? known;
    string? last;   // where Shift+click goes on from
    protected override HashSet<string> Picked => picked;
#if SELFTEST
    public List<string> PickedNow => [.. AllPicked.Select(c => c.Path)];
    public void PickNow(Clip c, bool through) => Pick(c, through);
#endif

    protected override void Pick(Clip c, bool through)
    {
        var list = Here;
        int a = through ? list.FindIndex(x => x.Path == last) : -1, b = list.FindIndex(x => x.Path == c.Path);
        if (a >= 0 && b >= 0) picked.UnionWith(list[Math.Min(a, b)..(Math.Max(a, b) + 1)].Select(x => x.Path));
        else if (!picked.Remove(c.Path)) picked.Add(c.Path);
        last = c.Path;
        Invalidate();
    }

    /// <summary>Everything in this tab. The others keep theirs.</summary>
    void PickAll(bool on)
    {
        var here = Here.Select(c => c.Path);
        if (on) picked.UnionWith(here); else picked.ExceptWith(here);
        Invalidate();
    }

    void Clear() { picked.Clear(); last = null; Invalidate(); }

    protected override void DeletePicked()
    {
        int away = picked.Count - Here.Count(c => picked.Contains(c.Path));
        Delete(AllPicked, away == 0 ? "" : picked.Count == 1 ? " You don't see it in this tab." : $" {away} of them {(away == 1 ? "isn't" : "aren't")} in this tab.");
    }

    protected override void Star(IReadOnlyCollection<Clip> clips, bool on)
    {
        base.Star(clips, on);
        // It's gone from this tab now, so say where it went
        if (on && kind != Starred && Window.HideFavorites) Say(clips.Count == 1 ? "It's in Favorite now" : $"{clips.Count} clips are in Favorite now");
        if (!on && kind == Starred) Say(clips.Count == 1 ? "Removed from favorites" : $"Removed {clips.Count} from favorites");
    }

    bool looking;

    async void LookAgain()
    {
        if (looking) return;
        looking = true;
        int fresh = await Store.Refresh();
        looking = false;
        if (IsDisposed) return;
        Say(fresh > 0 ? $"Found {fresh} new {(fresh == 1 ? "clip" : "clips")}" : Store.Clips.Count > 0 ? "Nothing new, all clips are here" : "No clips in the folder");
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (Busy) return true;
        if (Asking) return base.ProcessCmdKey(ref msg, key);
        switch (key)
        {
            case Keys.F5: LookAgain(); return true;
            case Keys.Control | Keys.A: PickAll(true); return true;
            case Keys.Control | Keys.C when picked.Count > 0: Copy(AllPicked); return true;
            case Keys.Delete when picked.Count > 0: DeletePicked(); return true;
            case Keys.Escape when picked.Count > 0: Clear(); return true;
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    void Empty(Graphics g, bool filtered)
    {
        int y = Height / 2 - S(70);
        var key = KeyCombo.For(Window.Link.Settings, Command.SaveReplay).ToString();
        // Filtered out, or not there at all
        bool stars = filtered && kind == Starred && app == null, hidden = filtered && !stars && Window.HideFavorites && Store.Clips.Any(c => (app == null || c.App == app) && (kind == 0 || (int)c.Kind == kind - 1));
        var (title, text) = !Store.Loaded ? ("Looking for clips...", "") : stars ? ("No favorites yet", "Click the star on a clip and it shows up here.")
            : hidden ? ("Only favorites here", "Hide Favorite is on, so they aren't shown.") : filtered ? ("Nothing of that kind", "")
            : ("No clips yet", key == "" ? "Save a replay and it shows up here." : $"Press {key} after something cool happens and it shows up here.");
        Glyph(g, stars || hidden ? Glyphs.Star : Glyphs.Clips, Theme.Text3, new Rectangle(0, y, Width, S(44)), Theme.IconsBig);
        Write(g, title, Theme.Heading, Theme.TextMain, new Rectangle(0, y + S(50), Width, S(28)), Theme.Center);
        Write(g, text, Theme.Body, Theme.Text2, new Rectangle(0, y + S(80), Width, S(24)), Theme.Center);
    }
}
