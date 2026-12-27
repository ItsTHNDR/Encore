using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Interop;

namespace Encore.App;

/// <summary>
/// The keys, working everywhere. Windows' own hotkeys do the job and keep the key from also reaching the game. A few
/// games shut those off, and mouse buttons can't be one, so the keys are also checked directly 40 times a second.
/// </summary>
public sealed class Hotkeys : NativeWindow, IDisposable
{
    readonly Action<Command> run;
    readonly Dictionary<Command, KeyCombo> keys = [];
    readonly Dictionary<Command, long> last = [];
    readonly HashSet<Command> registered = [];
    readonly object gate = new();
    readonly Thread watcher;
    readonly ManualResetEvent stop = new(false);
    volatile bool off;

    /// <summary>Keys some other program already took. They still work here, but both programs react.</summary>
    public string[] Taken { get; private set; } = [];

    public Hotkeys(Action<Command> onKey)
    {
        run = onKey;
        CreateHandle(new CreateParams { Caption = "Encore keys", Parent = -3 });   // message-only window
        watcher = new Thread(Watch) { IsBackground = true, Name = "Keys" };
        watcher.Start();
    }

    /// <summary>Call on the thread that made this.</summary>
    public void Set(AppSettings s)
    {
        lock (gate)
        {
            Clear();
            var taken = new List<string>();
            foreach (var c in Enum.GetValues<Command>())
            {
                var k = KeyCombo.For(s, c);
                if (k.Empty) continue;
                keys[c] = k;
                if (off || k.IsMouse) continue;
                if (Win32.RegisterHotKey(Handle, (int)c + 1, k.Mods | 0x4000, k.Key)) registered.Add(c);
                else
                {
                    int why = Marshal.GetLastPInvokeError();
                    taken.Add(c.ToString());
                    if (!Taken.Contains(c.ToString())) Log.Write($"{k} for {c} is already used by another program ({why})");   // once, not every time it's tried again
                }
            }
            Taken = [.. taken];
        }
    }

    void Clear()
    {
        foreach (var c in registered) Win32.UnregisterHotKey(Handle, (int)c + 1);
        registered.Clear();
        keys.Clear();
    }

    /// <summary>Quiet while the user is picking a new key in the window.</summary>
    public void Enable(bool on, AppSettings s) { off = !on; Set(s); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312) Fire((Command)((int)m.WParam - 1));   // WM_HOTKEY
        base.WndProc(ref m);
    }

    void Fire(Command c)
    {
        lock (gate)
        {
            long now = Clock.Now;
            if (off || now - last.GetValueOrDefault(c, long.MinValue / 2) < Clock.Second * 3 / 10) return;   // both ways of noticing saw the same press
            last[c] = now;
        }
        run(c);
    }

    void Watch()
    {
        var held = new HashSet<Command>();
        while (!stop.WaitOne(25))
        {
            KeyValuePair<Command, KeyCombo>[] now;
            lock (gate) now = off ? [] : [.. keys];
            foreach (var (c, k) in now)
                if (k.Held()) { if (held.Add(c)) Fire(c); }
                else held.Remove(c);
        }
    }

    public void Dispose()
    {
        stop.Set();
        watcher.Join(500);
        lock (gate) Clear();
        DestroyHandle();
    }
}
