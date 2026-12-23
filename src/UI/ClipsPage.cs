using Encore.Core;

namespace Encore.UI;

/// <summary>All clips, newest first, by day.</summary>
sealed class ClipsPage(MainWindow window, ClipStore store) : ClipCanvas(window, store)
{
    static readonly string[] Kinds = ["All", "Replays", "Recordings", "Screenshots"];
    int kind;
    string? app;
    protected override bool ByDay => true;

    protected override void Draw(Graphics g)
    {
        int pad = S(30), w = Width - pad * 2, top = S(126), gap = S(16);
        var all = Store.Clips;
        if (app != null && Store.Loaded && !all.Any(c => c.App == app)) app = null;
        var list = all.Where(c => (kind == 0 || (int)c.Kind == kind - 1) && (app == null || c.App == app)).ToList();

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
        Write(g, "Clips", Theme.Title, Theme.TextMain, new Rectangle(pad, S(26), S(200), S(34)));
        int tw = WidthOf("Clips", Theme.Title);
        if (list.Count > 0) Write(g, $"{list.Count} {(list.Count == 1 ? "clip" : "clips")}, {Bytes(list.Sum(c => c.Size))}", Theme.Body, Theme.Text2, new Rectangle(pad + tw + S(14), S(32), S(260), S(28)));
        Button(g, "folder", new Rectangle(pad + w - S(36), S(26), S(36), S(36)), "", () => { var f = Window.Link.Settings.Folder; try { Directory.CreateDirectory(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Start(f); }, Look.Quiet, Glyphs.Folder, tip: "Open the clips folder");
        Button(g, "refresh", new Rectangle(pad + w - S(76), S(26), S(36), S(36)), "", LookAgain, Look.Quiet, Glyphs.Refresh, enabled: !looking, tip: "Look for clips again (F5)");

        Segments(g, "kind", new Rectangle(pad, S(76), SegmentsWidth(Kinds), S(38)), Kinds, kind, i => { kind = i; ScrollTo(0); Invalidate(); });
        var apps = all.Where(c => c.App != "").GroupBy(c => c.App, StringComparer.OrdinalIgnoreCase).OrderByDescending(a => a.Max(c => c.When)).Select(a => (Name: a.Key, Count: a.Count())).ToList();
        if (apps.Count > 1 || app != null)
            Choice(g, "app", new Rectangle(pad + w - S(230), S(76), S(230), S(38)), app ?? "All games and apps", () =>
                apps.Select(a => ($"{a.Name}  ({a.Count})", a.Name == app, (Action)(() => { app = a.Name; ScrollTo(0); Invalidate(); }))).Prepend(("All games and apps", app == null, () => { app = null; ScrollTo(0); Invalidate(); })));
        if (ScrollPosition > 0) using (var line = new Pen(Theme.Line)) g.DrawLine(line, 0, top - 1, Width, top - 1);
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
        if (key != Keys.F5 || Asking) return base.ProcessCmdKey(ref msg, key);
        LookAgain();
        return true;
    }

    void Empty(Graphics g, bool filtered)
    {
        int y = Height / 2 - S(70);
        Glyph(g, Glyphs.Clips, Theme.Text3, new Rectangle(0, y, Width, S(44)), Theme.IconsBig);
        Write(g, !Store.Loaded ? "Looking for clips..." : filtered ? "Nothing of that kind" : "No clips yet", Theme.Heading, Theme.TextMain, new Rectangle(0, y + S(50), Width, S(28)), Theme.Center);
        var key = KeyCombo.For(Window.Link.Settings, Command.SaveReplay).ToString();
        if (Store.Loaded && !filtered) Write(g, key == "" ? "Save a replay and it shows up here." : $"Press {key} after something cool happens and it shows up here.", Theme.Body, Theme.Text2, new Rectangle(0, y + S(80), Width, S(24)), Theme.Center);
    }
}
