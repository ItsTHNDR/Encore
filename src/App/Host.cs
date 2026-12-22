using System.Diagnostics;
using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Engine;
using Encore.Interop;
using Encore.UI;
using Microsoft.Win32;

namespace Encore.App;

/// <summary>The part that's always running: tray icon, keys and popups around the engine. The window is a separate process.</summary>
public sealed class Host : ApplicationContext
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    readonly Control ui = new();   // to get back onto this thread
    readonly RecordingEngine engine;
    readonly Hotkeys keys;
    readonly Popup popup = new();
    readonly NotifyIcon tray = new();
    readonly ContextMenuStrip menu = new();
    readonly Ipc.Server server;
    readonly Heart heart = new();
    readonly System.Windows.Forms.Timer second = new() { Interval = 1000 };
    readonly ToolStripMenuItem save, record, pause, shot, mute, replay;
    AppSettings settings;
    Process? guard;
    Logo.Look look = (Logo.Look)(-1);
    int beats;
    bool quitting;

    public static int Run(string[] args)
    {
        Log.Role("engine");
        using var only = new Mutex(false, Ipc.Name("Engine"));
        if (!Ipc.Take(only, args.Contains("--again") ? 10_000 : 0)) return 0;
        Win32.NoThrottling();
        try { using var me = Process.GetCurrentProcess(); me.PriorityClass = ProcessPriorityClass.AboveNormal; } catch (System.ComponentModel.Win32Exception) { }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("Message loop", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Crash: {e.ExceptionObject}");
        ApplicationConfiguration.Initialize();
        using var host = new Host(args);
        Application.Run(host);
        return 0;
    }

    Host(string[] args)
    {
        _ = ui.Handle;
        heart.Quit = false;
        settings = AppSettings.Load();
        Theme.Apply(Themes.ByName(settings.Theme));
        bool again = args.Contains("--again");
        Log.Write($"Encore {Application.ProductVersion.Split('+')[0]} starts{(again ? " again" : "")}, replay {(settings.ReplayOn ? $"{settings.ReplayMinutes} min" : "off")}");
        engine = new RecordingEngine(settings);
        engine.Notify += Show;
        keys = new Hotkeys(Do);
        keys.Set(settings);

        menu.Renderer = new MenuLook();
        menu.Font = Theme.Body;
        ToolStripMenuItem Item(string text, Action run) { var i = new ToolStripMenuItem(text, null, (_, _) => run()); menu.Items.Add(i); return i; }
        Item("Open Encore", OpenWindow).Font = Theme.Strong;
        menu.Items.Add(new ToolStripSeparator());
        save = Item("Save replay", () => Do(Command.SaveReplay));
        record = Item("Start recording", () => Do(Command.Record));
        pause = Item("Pause recording", () => Do(Command.Pause));
        shot = Item("Screenshot", () => Task.Delay(350).ContinueWith(_ => Do(Command.Screenshot)));   // after the menu is gone
        mute = Item("Mute mic", () => Do(Command.MuteMic));
        menu.Items.Add(new ToolStripSeparator());
        replay = Item("Instant Replay", () => Do(Command.ReplayOnOff));
        Item("Open clips folder", () => { Directory.CreateDirectory(settings.Folder); Process.Start("explorer.exe", $"\"{settings.Folder}\"")?.Dispose(); });
        menu.Items.Add(new ToolStripSeparator());
        Item("Quit Encore", Quit);
        menu.Opening += (_, _) => Label();
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };
        Label();
        tray.Visible = true;

        SystemEvents.DisplaySettingsChanged += (_, _) => engine.DisplaysChanged();
        SystemEvents.PowerModeChanged += (_, e) => { Log.Write($"Power: {e.Mode}"); if (e.Mode == PowerModes.Resume) engine.DisplaysChanged(); };
        SystemEvents.SessionSwitch += (_, e) => { if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock) { Log.Write(e.Reason == SessionSwitchReason.SessionLock ? "Locked" : "Unlocked"); engine.Locked = e.Reason == SessionSwitchReason.SessionLock; } };
        // Only once it's certain. A shutdown can still be called off after Windows asked everyone, and then Encore has to be running.
        SystemEvents.SessionEnded += (_, _) => { Log.Write("Windows is closing"); Close(); };
        server = new Ipc.Server(Handle, () => ui.BeginInvoke(() => keys.Enable(true, settings)));

        int g = Array.IndexOf(args, "--guard-is");
        if (g >= 0 && g + 1 < args.Length && int.TryParse(args[g + 1], out var pid)) try { guard = Process.GetProcessById(pid); } catch (ArgumentException) { }
        second.Tick += (_, _) => Tick();
        second.Start();
        Tick();
        Autostart.Set(settings.StartWithWindows);
        Task.Run(engine.RecoverLeftovers);
        if (again) Show(new(NoticeKind.Problem, "Encore had to restart", "Instant Replay is running again"));
        if (args.Contains("--open")) OpenWindow();
    }

    void Tick()
    {
        // No beat while the engine is stuck: the guard then starts everything over
        if (Clock.Now - engine.LastRound < 20 * Clock.Second) heart.Beats++;
        if (!quitting && engine.Hopeless)
        {
            Log.Write("The picture doesn't come back, starting over");
            engine.StopRecording().Wait(10_000);
            tray.Visible = false;
            Environment.Exit(3);   // the guard starts a new one
        }
        if (beats++ % 10 == 0 && !quitting && guard is not { HasExited: false }) { guard?.Dispose(); guard = Guard.Hire(); }
        if (beats == 20) Win32.TrimMemory();   // what starting up needed isn't needed again
        Label();
    }

    /// <summary>Tray icon, its tooltip and the menu, all in line with what's going on.</summary>
    void Label()
    {
        var s = engine.Status();
        var now = s.Recording ? s.Paused ? Logo.Look.Paused : Logo.Look.Recording : s.ReplayOn ? Logo.Look.Normal : Logo.Look.Off;
        if (now != look) { look = now; tray.Icon = Logo.Icon(now); }
        string text = s.Recording ? $"Encore: {(s.Paused ? "paused" : "recording")} {RecordingEngine.Short(s.RecordedSeconds)}"
            : s.ReplayOn ? $"Encore: keeping the last {RecordingEngine.Say(settings.ReplayMinutes)}" : "Encore: Instant Replay is off";
        if (s.Problem != null) text = "Encore: " + s.Problem;
        if (text.Length > 120) text = text[..120];
        if (tray.Text != text) tray.Text = text;
        if (!menu.Visible && beats > 1) return;
        save.Text = $"Save the last {RecordingEngine.Say(settings.ReplayMinutes)}";
        save.Enabled = s.ReplayOn;
        record.Text = s.Recording ? "Stop recording" : "Start recording";
        pause.Text = s.Paused ? "Resume recording" : "Pause recording";
        pause.Enabled = s.Recording;
        mute.Text = s.MicMuted ? "Unmute mic" : "Mute mic";
        mute.Enabled = s.MicOn;
        replay.Checked = s.ReplayOn;
        foreach (var (i, c) in new[] { (save, Command.SaveReplay), (record, Command.Record), (pause, Command.Pause), (shot, Command.Screenshot), (mute, Command.MuteMic), (replay, Command.ReplayOnOff) })
            i.ShortcutKeyDisplayString = KeyCombo.For(settings, c).ToString();
    }

    /// <summary>What a key or menu item does. From any thread.</summary>
    void Do(Command c)
    {
        switch (c)
        {
            case Command.SaveReplay: engine.SaveReplay(); break;
            case Command.Screenshot: engine.TakeScreenshot(); break;
            case Command.Record: Task.Run(engine.ToggleRecording); break;
            case Command.Pause: engine.TogglePause(); break;
            case Command.MuteMic: ui.BeginInvoke(() => Mute(!settings.MicMuted)); break;
            case Command.ReplayOnOff: ui.BeginInvoke(() => Replay(!settings.ReplayOn)); break;
        }
    }

    void Mute(bool on)
    {
        if (!settings.Mic) return;
        engine.SetMicMuted(on);
        Save();
    }

    void Replay(bool on)
    {
        if (on == settings.ReplayOn) return;
        var s = settings.Copy();
        s.ReplayOn = on;
        Use(s);
        Show(on ? new(NoticeKind.ReplayOn, "Instant Replay is on") : new(NoticeKind.ReplayOff, "Instant Replay is off", "Nothing is kept until it's on again"));
    }

    /// <summary>Takes over new settings, here and in the engine, and keeps them.</summary>
    void Use(AppSettings s)
    {
        settings = s.Fix();
        Theme.Apply(Themes.ByName(settings.Theme));
        engine.Apply(settings);
        keys.Set(settings);
        Autostart.Set(settings.StartWithWindows);
        Save();
        Label();
    }

    void Save() { try { settings.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Saving the settings", e); } }

    void Show(Notice n)
    {
        if (settings.Sounds) App.Sounds.Play(n.Kind);
        if (settings.Popups || n.Kind == NoticeKind.Problem) ui.BeginInvoke(() => popup.Show(n));
    }

    /// <summary>The window asks. Runs on the pipe's thread.</summary>
    Answer Handle(Ask a)
    {
        T On<T>(Func<T> f) => (T)ui.Invoke(f)!;
        switch (a.Do)
        {
            case "status": return new() { Status = engine.Status() };
            case "settings": return On(() => new Answer { Settings = settings, Taken = keys.Taken });
            case "use" when a.Settings is { } s: return On(() => { (s.MicMuted, s.ReplayOn) = (settings.MicMuted, settings.ReplayOn); Use(s); return new Answer { Settings = settings, Taken = keys.Taken }; });
            case "keys": return On(() => { keys.Enable(a.On ?? true, settings); return new Answer { Taken = keys.Taken }; });   // off while a new key is being picked
            case "save": Do(Command.SaveReplay); break;
            case "record": Do(Command.Record); break;
            case "pause": Do(Command.Pause); break;
            case "shot": Do(Command.Screenshot); break;
            case "mute": On(() => { Mute(a.On ?? !settings.MicMuted); return 0; }); break;
            case "replay": On(() => { Replay(a.On ?? !settings.ReplayOn); return 0; }); break;
            case "quit": ui.BeginInvoke(Quit); break;
#if SELFTEST
            case "crash": Gpu.Crashed = true; break;
            case "menu": On(() => { Label(); menu.CreateControl(); menu.PerformLayout(); using var b = new Bitmap(menu.Width, menu.Height); menu.DrawToBitmap(b, new(0, 0, b.Width, b.Height)); b.Save(Path.Combine(Paths.Data, "menu.png")); return 0; }); break;
#endif
            default: return new() { Error = $"Don't know \"{a.Do}\"" };
        }
        return new() { Status = engine.Status() };
    }

    static void OpenWindow()
    {
        try
        {
            AllowSetForegroundWindow(-1);   // clicking the tray made us the active program, pass that on
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--ui"]) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception e) { Log.Error("Opening the window", e); }
    }

    void Quit() { Log.Write("Quit"); Ipc.CloseWindow(); Close(); ExitThread(); }

    /// <summary>Finishes what's being written, then stops everything.</summary>
    void Close()
    {
        if (quitting) return;
        quitting = true;
        heart.Quit = true;
        second.Stop();
        tray.Visible = false;
        keys.Dispose();
        server.Dispose();
        engine.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Close(); tray.Dispose(); menu.Dispose(); popup.Dispose(); heart.Dispose(); ui.Dispose(); }
        base.Dispose(disposing);
    }
}
