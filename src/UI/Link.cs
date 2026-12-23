using System.Diagnostics;
using Encore.App;
using Encore.Core;
using Encore.Engine;

namespace Encore.UI;

/// <summary>The window's line to the running Encore: what it's doing right now, and the settings.</summary>
public sealed class Link : IDisposable
{
    readonly Ipc.Client client = new();
    readonly System.Windows.Forms.Timer look = new() { Interval = 250 }, later = new() { Interval = 250 };
    bool asking, known;
    int changes, told;
    /// <summary>Something was changed here that the running part doesn't know yet. What it says about settings is old news then.</summary>
    bool Newer => changes != told;

    public EngineStatus Status { get; private set; } = new();
    public AppSettings Settings { get; private set; } = AppSettings.Load();
    /// <summary>Commands whose key another program also has.</summary>
    public string[] Taken { get; private set; } = [];
    /// <summary>False when Encore isn't answering.</summary>
    public bool Alive { get; private set; } = true;
    public event Action? Changed;
    /// <summary>The settings were changed, here or by a key.</summary>
    public event Action? SettingsChanged;

    public Link()
    {
        look.Tick += async (_, _) => await Look();
        later.Tick += async (_, _) => { later.Stop(); await Push(); };
    }

    /// <summary>Ask more often while something on screen moves (levels, timers).</summary>
    public int Every { set { if (look.Interval != value) look.Interval = value; } }

    public async Task Start()
    {
        await Refresh();
        await Look();
        look.Start();
    }

    async Task Refresh()
    {
        if (await client.Send(new() { Do = "settings" }) is not { Settings: { } s } a) return;
        Alive = known = true;
        if (Newer) return;
        Settings = s; Taken = a.Taken ?? [];
        SettingsChanged?.Invoke();
    }

    int misses;

    async Task Look()
    {
        if (asking) return;
        asking = true;
        try
        {
            var a = await client.Send(new() { Do = "status" }, 1500);
            bool was = Alive;
            misses = a?.Status == null ? misses + 1 : 0;
            Alive = misses < 3;
            if (a?.Status is { } s)
            {
                Status = s;
                // Changed with a key or from the tray meanwhile
                if (!Newer && (s.ReplayOn != Settings.ReplayOn || s.MicMuted != Settings.MicMuted) || !was || !known) await Refresh();
            }
            Changed?.Invoke();
        }
        finally { asking = false; }
    }

    public async void Do(string what, bool? on = null)
    {
        if (await client.Send(new() { Do = what, On = on }) is { } a) { if (a.Taken != null) Taken = a.Taken; if (a.Status != null) Status = a.Status; }
        Changed?.Invoke();
        await Look();
    }

    /// <summary>For when the window is about to go: waits until it's heard.</summary>
    public void Tell(string what) => Task.Run(() => client.Send(new() { Do = what }, 800)).Wait(1000);

    /// <summary>Changes a setting. Sent a moment later, so dragging a slider doesn't restart anything a hundred times.</summary>
    public void Set(Action<AppSettings> change)
    {
        change(Settings);
        Settings.Fix();
        changes++;
        later.Stop(); later.Start();
        SettingsChanged?.Invoke();
    }

    async Task Push()
    {
        var sent = Settings.Copy();
        int upTo = changes;
        var a = await client.Send(new() { Do = "use", Settings = sent }, 15_000);
        told = upTo;
        if (a != null) { Taken = a.Taken ?? []; Changed?.Invoke(); }
        else try { sent.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Saving the settings", e); }   // it's not running: it'll read them when it starts
    }

    /// <summary>Starts Encore if it isn't running.</summary>
    public static void StartEngine()
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--engine"]) { UseShellExecute = false })?.Dispose(); }
        catch (Exception e) { Log.Error("Starting Encore", e); }
    }

    /// <summary>For pictures of the window: made-up numbers instead of a running engine.</summary>
    public void Gone() => Alive = false;
    public void Pretend(EngineStatus s, AppSettings settings, string[] taken) { Status = s; Settings = settings; Taken = taken; Alive = true; }

    public void Dispose()
    {
        look.Dispose();
        if (Newer) Task.Run(Push).Wait(3000);
        later.Dispose();
        client.Dispose();
    }
}
