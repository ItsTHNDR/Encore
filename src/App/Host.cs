using System.Diagnostics;
using System.Runtime.InteropServices;
using Encore.Core;
using Encore.Engine;
using Encore.Interop;
using Encore.Stats;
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
    readonly PerfOverlay perf;
    readonly NotifyIcon tray = new();
    readonly ContextMenuStrip menu = new();
    readonly Ipc.Server server;
    readonly Heart heart = new();
    readonly System.Windows.Forms.Timer second = new() { Interval = 1000 };
    readonly ToolStripMenuItem update, save, saveOther, record, recordOther, pause, shot, mute, replay, numbers;
    AppSettings settings;
    Process? guard;
    Logo.Look look = (Logo.Look)(-1);
    int beats;
    string file = OwnFile.Path;
    bool quitting;

    public static int Run(string[] args)
    {
        Log.Role("engine");
#if SELFTEST
        if (File.Exists(Path.Combine(Paths.Data, "broken-" + Updates.Current))) { Log.Write("Broken on purpose"); return 5; }
#endif
        using var only = new Mutex(false, Ipc.Name("Engine"));
        if (!Ipc.Take(only, args.Contains("--again") ? 10_000 : 0)) return 0;
        Task.Run(OwnFile.LoadAll);
        Win32.NoThrottling();
        try { using var me = Process.GetCurrentProcess(); me.PriorityClass = ProcessPriorityClass.AboveNormal; } catch (System.ComponentModel.Win32Exception) { }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("Message loop", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log.Write($"Crash: {e.ExceptionObject}"); Log.Flush(); };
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
        launched = !again;
        Log.Write($"Encore {Updates.Current} ({Program.Card}) starts{(again ? " again" : "")}, replay {(settings.ReplayOn ? $"{settings.ReplayMinutes} min" : "off")}");
        engine = new RecordingEngine(settings);
        engine.Notify += Show;
        perf = new PerfOverlay(engine.Apps, () => popup.Window);
        perf.Use(settings.Perf);
        keys = new Hotkeys(Do);
        keys.Set(settings);

        menu.Renderer = new MenuLook();
        menu.Font = Theme.Body;
        ToolStripMenuItem Item(string text, Action run) { var i = new ToolStripMenuItem(text, null, (_, _) => run()); menu.Items.Add(i); return i; }
        Item("Open Encore", OpenWindow).Font = Theme.Strong;
        update = Item("Update", () => GetUpdate(false));
        menu.Items.Add(new ToolStripSeparator());
        save = Item("Save replay", () => Do(Command.SaveReplay));
        saveOther = Item("Save only the second monitor", () => Do(Command.SaveOther));
        record = Item("Start recording", () => Do(Command.Record));
        recordOther = Item("Record only the second monitor", () => Do(Command.RecordOther));
        pause = Item("Pause recording", () => Do(Command.Pause));
        shot = Item("Screenshot", () => Task.Delay(350).ContinueWith(_ => Do(Command.Screenshot)));   // after the menu is gone
        mute = Item("Mute mic", () => Do(Command.MuteMic));
        menu.Items.Add(new ToolStripSeparator());
        replay = Item("Instant Replay", () => Do(Command.ReplayOnOff));
        numbers = Item("Performance overlay", () => Do(Command.PerfOverlay));
        Item("Open clips folder", () => { Directory.CreateDirectory(settings.Folder); Process.Start("explorer.exe", $"\"{settings.Folder}\"")?.Dispose(); });
        menu.Items.Add(new ToolStripSeparator());
        Item("Quit Encore", Quit);
        menu.Opening += (_, _) => Label(true);
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };
        tray.BalloonTipClicked += (_, _) => GetUpdate(false);   // the only thing it's used for
        tray.BalloonTipShown += (_, _) => Log.Write($"Told that {newest.Version} is out");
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
        if (args.Contains("--updated")) Show(new(NoticeKind.Updated, "Encore is updated", $"You're on {Updates.Current} now"));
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
        if (beats == 90 && got == null) Task.Run(Updates.CleanUp);
        if (OwnFile.Path is var now && now != file)
        {
            Log.Write($"Encore's file is {now} now");
            file = now;
            Autostart.Set(settings.StartWithWindows);
        }
        if (!quitting) CareForUpdates();
        Label();
    }

    /// <summary>Tray icon, its tooltip and the menu, all in line with what's going on.</summary>
    void Label(bool opening = false)
    {
        var s = engine.Status();
        var now = s.Recording ? s.Paused ? Logo.Look.Paused : Logo.Look.Recording : s.ReplayOn ? Logo.Look.Normal : Logo.Look.Off;
        if (now != look) { look = now; tray.Icon = Logo.Icon(now); }
        string text = s.Recording ? $"Encore: {(s.Paused ? "paused" : "recording")} {RecordingEngine.Short(s.RecordedSeconds)}"
            : s.ReplayOn ? $"Encore: keeping the last {RecordingEngine.Say(settings.ReplayMinutes)}" : "Encore: Instant Replay is off";
        if (s.Problem != null) text = "Encore: " + s.Problem;
        if (text.Length > 120) text = text[..120];
        if (tray.Text != text) tray.Text = text;
        if (!menu.Visible && !opening && beats > 1) return;
        save.Text = $"Save the last {RecordingEngine.Say(settings.ReplayMinutes)}";
        save.Enabled = s.ReplayOn;
        saveOther.Visible = s.Screens > 1 && s.ReplayOn && settings.OtherMonitors;
        bool side = s.Recordings.Any(r => r.Side);
        record.Text = s.Recordings.Any(r => r.Main) ? "Stop recording" : "Start recording";
        recordOther.Text = side ? "Stop recording the second monitor" : "Record only the second monitor";
        recordOther.Visible = side || s.Screens > 1;
        pause.Text = s.Paused ? "Resume recording" : "Pause recording";
        pause.Enabled = s.Recording;
        mute.Text = s.MicMuted ? "Unmute mic" : "Mute mic";
        mute.Enabled = s.MicOn;
        replay.Checked = s.ReplayOn;
        numbers.Checked = settings.Perf.On;
        update.Visible = Updates.IsNewer(newest.Version);
        update.Enabled = got == null;
        update.Text = got != null ? $"Getting Encore {newest.Version}..." : $"Update to {newest.Version}";
        foreach (var (i, c) in new[] { (save, Command.SaveReplay), (record, Command.Record), (pause, Command.Pause), (shot, Command.Screenshot), (mute, Command.MuteMic), (replay, Command.ReplayOnOff), (numbers, Command.PerfOverlay), (saveOther, Command.SaveOther), (recordOther, Command.RecordOther) })
            i.ShortcutKeyDisplayString = KeyCombo.For(settings, c).ToString();
    }

    /// <summary>What a key or menu item does. From any thread.</summary>
    void Do(Command c)
    {
        switch (c)
        {
            case Command.SaveReplay: engine.SaveReplay(); break;
            case Command.Screenshot: engine.TakeScreenshot(); break;
            case Command.SaveOther: engine.SaveReplay(true); break;
            case Command.Record: Task.Run(engine.ToggleRecording); break;
            case Command.RecordOther: Task.Run(engine.ToggleSideRecording); break;
            case Command.Pause: engine.TogglePause(); break;
            case Command.MuteMic: ui.BeginInvoke(() => Mute(!settings.MicMuted)); break;
            case Command.ReplayOnOff: ui.BeginInvoke(() => Replay(!settings.ReplayOn)); break;
            case Command.PerfOverlay: ui.BeginInvoke(() => Numbers(!settings.Perf.On)); break;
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

    /// <summary>The performance overlay. In a game you see it come and go, anywhere else it has to be said.</summary>
    void Numbers(bool on)
    {
        if (on == settings.Perf.On) return;
        var s = settings.Copy();
        s.Perf.On = on;
        Use(s);
        if (AppTracker.Playing() == null) Show(on ? new(NoticeKind.PerfOn, "Performance overlay is on", "You'll see it while you play") : new(NoticeKind.PerfOff, "Performance overlay is off"));
    }

    /// <summary>Takes over new settings, here and in the engine, and keeps them.</summary>
    void Use(AppSettings s)
    {
        settings = s.Fix();
        Theme.Apply(Themes.ByName(settings.Theme));
        engine.Apply(settings);
        perf.Use(settings.Perf);
        keys.Set(settings);
        Autostart.Set(settings.StartWithWindows);
        Save();
        Label();
    }

    Task saved = Task.CompletedTask;

    /// <summary>One after another in the background. A busy disk can take half a minute for it, and a guard that sees nothing move for that long starts Encore over.</summary>
    void Save()
    {
        var s = settings.Copy();
        saved = saved.ContinueWith(_ =>
        {
            for (int i = 0; ; i++)
                try { s.Save(); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)   // the window may be reading it just now
                {
                    if (i == 5) { Log.Error("Saving the settings", e); return; }
                    Thread.Sleep(100);
                }
        }, TaskScheduler.Default);
    }

    void Show(Notice n)
    {
#if SELFTEST
        if (Paths.Quiet) { Log.Write($"Popup: {n.Title} | {n.Detail}"); return; }
#endif
        if (settings.Sounds) App.Sounds.Play(n.Kind);
        if (settings.Popups || n.Kind == NoticeKind.Problem) ui.BeginInvoke(() => popup.Show(n));
    }

    /// <summary>The window asks. Runs on the pipe's thread.</summary>
    Answer Handle(Ask a)
    {
        T On<T>(Func<T> f) => (T)ui.Invoke(f)!;
        switch (a.Do)
        {
            case "status": return new() { Status = Status() };
            case "settings": return On(() => new Answer { Settings = settings, Taken = keys.Taken });
            case "use" when a.Settings is { } s: return On(() => { (s.MicMuted, s.ReplayOn) = (settings.MicMuted, settings.ReplayOn); Use(s); return new Answer { Settings = settings, Taken = keys.Taken }; });
            case "keys": return On(() => { keys.Enable(a.On ?? true, settings); return new Answer { Taken = keys.Taken }; });   // off while a new key is being picked
            case "save": Do(Command.SaveReplay); break;
            case "record": Do(Command.Record); break;
            case "save-other": Do(Command.SaveOther); break;
            case "record-other": Do(Command.RecordOther); break;
            case "pause": Do(Command.Pause); break;
            case "shot": Do(Command.Screenshot); break;
            case "mute": On(() => { Mute(a.On ?? !settings.MicMuted); return 0; }); break;
            case "replay": On(() => { Replay(a.On ?? !settings.ReplayOn); return 0; }); break;
            case "perf": On(() => { Numbers(a.On ?? !settings.Perf.On); return 0; }); break;
            case "quit": ui.BeginInvoke(Quit); break;
            case "tray": Show(new(NoticeKind.Tray, "Encore is still running", "Its icon is down by the clock")); break;
            case "look": On(() => { Look(); return 0; }); break;
            case "update": On(() => { GetUpdate(true); return 0; }); break;
#if SELFTEST
            case "crash": Gpu.Crashed = true; break;
            case "open": On(() => { OpenWindow(); return 0; }); break;
            case "parts": return new() { Error = string.Join(" ", AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetName().Name).Order()) };
            case "toast": On(() => { typeof(NotifyIcon).GetMethod("OnBalloonTipClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(tray, null); return 0; }); break;
            case "menu": On(() => { Label(true); menu.CreateControl(); menu.PerformLayout(); using var b = new Bitmap(menu.Width, menu.Height); menu.DrawToBitmap(b, new(0, 0, b.Width, b.Height)); b.Save(Path.Combine(Paths.Data, "menu.png")); return 0; }); break;
#endif
            default: return new() { Error = $"Don't know \"{a.Do}\"" };
        }
        return new() { Status = Status() };
    }

    EngineStatus Status()
    {
        var s = engine.Status();
        s.PerfOn = settings.Perf.On;
        s.File = file;
        s.Update = new() { Version = Updates.IsNewer(newest.Version) ? newest.Version : null, Checked = newest.Checked, Problem = newest.Problem, Looking = helper != null && got == null, Got = got, Ready = ready, Waits = ready && auto && !Calm };
        return s;
    }

    // ---- a newer Encore ----

    Newest newest = Updates.Load();
    Process? helper, installer;
    double? got;
    bool ready, reopen, asked;
    bool launched;           // nothing was found out since Encore was opened, by hand or by Windows
    bool wanted, auto;       // it should go in by itself, and it's doing that
    long played = -Rest;
    const long Rest = 30_000;
    /// <summary>No game for a while. An update throws the replay away, and switching to another window for a second doesn't mean it's over.</summary>
    bool Calm => Environment.TickCount64 - played >= Rest;
    string told = "";
    int misses;
    long lookAt = Environment.TickCount64 + 2000;

    /// <summary>Once a second: is it time to look, or can the one that was downloaded go in?</summary>
    void CareForUpdates()
    {
        if (settings.Updates && Environment.TickCount64 >= lookAt) Look();
        if (wanted || auto)
        {
            if (AppTracker.Playing() != null) played = Environment.TickCount64;
            if (!settings.Updates || !settings.AutoUpdate)   // switched off in the meantime
            {
                wanted = false;
                if (auto && ready && installer == null) (auto, ready, got) = (false, false, null);
            }
            if (wanted && Calm && helper == null) GetUpdate(false, true);
            if (auto && !Calm) return;
        }
        if (!ready || installer != null || engine.Status() is { Recording: true } or { Saving: > 0 }) return;
        if (auto && !asked) reopen = Ipc.WindowSeen();   // back to how it was: just the tray if that's all there was
        if (Ipc.WindowOpen()) { if (!asked) Ipc.CloseWindow(); asked = true; return; }   // it asks first if a clip isn't saved
        installer = Updates.StartInstall(reopen, _ => ui.BeginInvoke(NotInstalled));
        if (installer == null) NotInstalled();
    }

    void Look()
    {
        if (helper != null || ready) return;
        lookAt = Environment.TickCount64 + 24 * 3600_000;
        helper = Updates.Start("--check", _ => { }, code => ui.BeginInvoke(() =>
        {
            Done();
            if (code == 0) misses = 0;
            else lookAt = Environment.TickCount64 + (code == 1 ? Math.Min(6 * 3600_000, 60_000 << Math.Min(misses++, 10)) : 6 * 3600_000);   // the internet may be back in a minute
            bool first = launched;
            if (code == 0) launched = false;
            if (!Updates.IsNewer(newest.Version) || told == newest.Version) return;
            if (first && code == 0 && settings.Updates && settings.AutoUpdate && newest.Tried != newest.Version) { told = newest.Version; wanted = true; return; }
            told = newest.Version;
            if (!settings.Popups) return;
#if SELFTEST
            if (Paths.Quiet) { Log.Write($"Toast: {newest.Version}"); return; }
#endif
            tray.ShowBalloonTip(15_000, $"Encore {newest.Version} is out", "Click here to update. It only takes a moment.", ToolTipIcon.None);
        }));
        if (helper == null) lookAt = Environment.TickCount64 + 3600_000;
    }

    void GetUpdate(bool fromWindow, bool byItself = false)
    {
        if (got != null || !Updates.IsNewer(newest.Version)) return;
        if (helper != null) { ui.BeginInvoke(async () => { await Task.Delay(500); GetUpdate(fromWindow, byItself); }); return; }   // still looking
        (got, reopen, asked, wanted, auto) = (0, fromWindow, false, false, byItself);
        if (!fromWindow) Show(new(NoticeKind.Updating, $"Getting Encore {newest.Version}", "It restarts by itself when it's here"));
        helper = Updates.Start("--get", d => ui.BeginInvoke(() => { if (helper != null) got = d; }), code => ui.BeginInvoke(() =>
        {
            Done();
            if (code == 0) (got, ready) = (1, true);
            else NotInstalled();
        }));
        if (helper == null) NotInstalled();
    }

    void Done() { helper?.Dispose(); helper = null; newest = Updates.Load(); Label(); }

    void NotInstalled()
    {
        installer?.Dispose(); installer = null;
        (got, ready, auto) = (null, false, false);
        newest = Updates.Load();
        if (!reopen) Show(new(NoticeKind.Problem, "The update didn't work", newest.Problem ?? "Encore just goes on as it was"));
    }

    static void OpenWindow()
    {
        try
        {
            AllowSetForegroundWindow(-1);   // clicking the tray made us the active program, pass that on
            if (Ipc.ShowWindow()) return;
            Process.Start(new ProcessStartInfo(OwnFile.Path, ["--ui"]) { UseShellExecute = false })?.Dispose();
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
        perf.Dispose();
        engine.Dispose();
        saved.Wait(10_000);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Close(); tray.Dispose(); menu.Dispose(); popup.Dispose(); heart.Dispose(); ui.Dispose(); }
        base.Dispose(disposing);
    }
}
