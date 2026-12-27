using Encore.Core;

namespace Encore.UI;

/// <summary>One key for each thing Encore does. Click one, press the new key.</summary>
sealed class KeysPage(MainWindow window) : Canvas
{
    static readonly (Command Do, string Name, string About, string Glyph)[] Rows =
    [
        (Command.SaveReplay, "Save replay", "Saves what just happened, as far back as Instant Replay reaches", Glyphs.Replay),
        (Command.SaveOther, "Save replay of the second monitor", "Only that one, without the main monitor", Glyphs.Monitor),
        (Command.Record, "Start or stop recording", "The Recorder, from now until you press it again", Glyphs.Video),
        (Command.RecordOther, "Record the second monitor", "Starts and stops only that one, also while the main one records", Glyphs.Monitor),
        (Command.Pause, "Pause or resume recording", "Only the Recorder. Instant Replay keeps going", Glyphs.Pause),
        (Command.Screenshot, "Screenshot", "The monitor your mouse is on", Glyphs.Camera),
        (Command.MuteMic, "Mute or unmute mic", "In replays and recordings. Discord still hears you", Glyphs.Mic),
        (Command.PerfOverlay, "Performance overlay on or off", "FPS, temperatures and more in a corner of your game", Glyphs.Speed),
        (Command.ReplayOnOff, "Instant Replay on or off", "Good to leave empty, so it never goes off by accident", Glyphs.Power),
    ];

    Command? waiting;

    protected override void Draw(Graphics g)
    {
        var set = window.Link.Settings;
        int pad = S(30), w = Math.Min(Width - pad * 2, S(860));
        int y = BeginScroll(g, ClientRectangle) + S(26);
        Write(g, "Keybinds", Theme.Title, Theme.TextMain, new Rectangle(pad, y, S(300), S(34)));
        y += S(38);
        Write(g, "They work everywhere, in games too. Mouse buttons are fine as well.", Theme.Body, Theme.Text2, new Rectangle(pad, y, w, S(24)));
        y += S(42);

        var used = Rows.Select(r => (r.Do, r.Name, Key: KeyCombo.For(set, r.Do))).Where(k => !k.Key.Empty).ToList();
        foreach (var (what, name, about, glyph) in Rows)
        {
            var key = KeyCombo.For(set, what);
            bool now = waiting == what;
            var twin = used.FirstOrDefault(k => k.Do != what && k.Key == key);
            string? wrong = key.Empty || now ? null : twin.Name != null ? $"Same key as \"{twin.Name}\"" : window.Link.Taken.Contains(what.ToString()) ? "Another program uses this key too" : null;
            var r = new Rectangle(pad, y, w, S(68));
            Theme.Fill(g, now ? Theme.Mix(Theme.Card, Theme.Accent, 0.1f) : Theme.Card, r, S(12));
            var badge = new Rectangle(r.X + S(16), r.Y + S(14), S(40), S(40));
            Theme.Fill(g, Theme.Mix(Theme.Card, Theme.Accent, 0.16f), badge, S(11));
            Glyph(g, glyph, Theme.Accent, badge);
            Write(g, name, Theme.Strong, Theme.TextMain, new Rectangle(r.X + S(72), r.Y + S(13), w - S(380), S(22)));
            Write(g, wrong ?? about, Theme.Small, wrong != null ? Theme.Warning : Theme.Text2, new Rectangle(r.X + S(72), r.Y + S(34), w - S(370), S(20)));

            var clear = new Rectangle(r.Right - S(46), r.Y + S(17), S(34), S(34));
            if (!key.Empty && !now) Button(g, "clear" + what, clear, "", () => Bind(what, default), Look.Quiet, Glyphs.Close, tip: "No key");
            else if (now) Button(g, "stop" + what, clear, "", () => Wait(null), Look.Quiet, Glyphs.Close, tip: "Leave it as it is");

            var field = new Rectangle(r.Right - S(52) - S(220), r.Y + S(14), S(220), S(40));
            var id = "key" + what;
            float h = Ease(id + "~", Hot(id));
            Theme.Fill(g, now ? Theme.Field : Theme.Mix(Theme.Field, Theme.ButtonHover, h), field, S(9));
            if (now)
            {
                Theme.Outline(g, Theme.Accent, field, S(9), S(2));
                var held = new KeyCombo(KeyCombo.ModsDown(), 0x41).ToString()[..^1].TrimEnd('+');
                Write(g, held == "" ? "Press the new key" : held.Replace("+", " + ") + " + ...", Theme.SmallStrong, Theme.Accent, field, Theme.Center);
            }
            else
            {
                var text = key.ToString();
                if (text == "") Write(g, "Not set", Theme.SmallStrong, Theme.Text3, field, Theme.Center);
                else
                {
                    int kw = CapsWidth(text);
                    KeyCaps(g, text, field.X + (field.Width - kw) / 2, field.Y + S(8), S(24), face: Theme.Mix(Theme.Button, Theme.TextMain, 0.1f), ink: Theme.TextMain);
                }
                Hit(id, field, () => Wait(what), "Click, then press the new key");
            }
            y += S(76);
        }

        y += S(8);
        if (Rows.Any(r => KeyCombo.For(set, r.Do) != KeyCombo.Parse(KeyCombo.Defaults[r.Do])))
            Button(g, "reset", new Rectangle(pad, y, ButtonWidth("Back to the normal keys", "x"), S(36)), "Back to the normal keys", () => { Wait(null); window.Link.Set(s => s.Keys.Clear()); }, Look.Normal, Glyphs.Undo);
        EndScroll(g, y + S(60));
    }

    int CapsWidth(string combo) { var keys = combo.EndsWith("++") ? [.. combo[..^2].Split('+'), "+"] : combo.Split('+'); return keys.Sum(k => WidthOf(k, Theme.SmallStrong) + S(14)) + S(4) * (keys.Length - 1); }

    /// <summary>Waits for a key. Until then Encore's keys do nothing, so the old one can be pressed too.</summary>
    void Wait(Command? what)
    {
        if ((waiting == null) != (what == null)) window.Link.Do("keys", what == null);
        waiting = what;
        if (what != null) Focus();
        Invalidate();
    }

    void Bind(Command what, KeyCombo key)
    {
        window.Link.Set(s =>
        {
            // The key moves here if something else had it
            if (!key.Empty) foreach (var other in Enum.GetValues<Command>()) if (other != what && KeyCombo.For(s, other) == key) s.Keys[other.ToString()] = "";
            s.Keys[what.ToString()] = key.ToString();
        });
        Wait(null);
    }

    void Got(uint key)
    {
        if (waiting is not { } what) return;
        uint mods = KeyCombo.ModsDown();
        if (key == 0x1B && mods == 0) { Wait(null); return; }
        if (!KeyCombo.Usable(key)) { Invalidate(); return; }   // just Ctrl or so: wait for the rest
        // Plain letters would fire on every word typed
        if (mods is 0 or KeyCombo.Shift && key is >= 0x30 and <= 0x5A or 0x20 or 0x0D or 0x08 or 0x09 or >= 0xBA and <= 0xE2) { Say("That's a key you type with. Add Ctrl or Alt, or use an F-key."); return; }
        Bind(what, new(mods, key));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (waiting == null) return base.ProcessCmdKey(ref msg, key);
        Got((uint)(key & Keys.KeyCode));
        return true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (waiting == null) return;
        if (e.KeyCode == Keys.PrintScreen) Got(0x2C); else Invalidate();   // Windows only tells about this one when it's let go
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (waiting != null && e.Button is MouseButtons.Middle or MouseButtons.XButton1 or MouseButtons.XButton2) { Got(e.Button switch { MouseButtons.Middle => 4u, MouseButtons.XButton1 => 5u, _ => 6u }); return; }
        base.OnMouseDown(e);
    }

    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); if (waiting != null) Wait(null); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (!Visible && waiting != null) Wait(null); }
}
