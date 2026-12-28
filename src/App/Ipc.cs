using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Encore.Core;
using Encore.Engine;
using Microsoft.Win32.SafeHandles;

namespace Encore.App;

/// <summary>One thing the window asks of the running Encore.</summary>
public sealed class Ask
{
    public string Do { get; set; } = "";
    public bool? On { get; set; }
    public AppSettings? Settings { get; set; }
}

public sealed class Answer
{
    public string? Error { get; set; }
    public EngineStatus? Status { get; set; }
    public AppSettings? Settings { get; set; }
    /// <summary>Commands whose key another program already has.</summary>
    public string[]? Taken { get; set; }
}

/// <summary>How the running Encore, its guard and its window find each other. Only your own Windows account can connect.</summary>
public static class Ipc
{
    static readonly string Suffix = Paths.Scratch ? "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.Data.ToLowerInvariant())))[..8] : "";
    /// <summary>Names of shared Windows objects. Test copies get names of their own.</summary>
    public static string Name(string what) => $@"Local\Encore.{what}{Suffix}";
    static readonly string Pipe = $"Encore.{System.Diagnostics.Process.GetCurrentProcess().SessionId}{Suffix}";
    static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Takes a "there's only one of me" lock. The previous owner crashing counts as free.</summary>
    public static bool Take(Mutex m, int wait)
    {
        try { return m.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }

    /// <summary>Is there an engine right now?</summary>
    public static bool EngineRuns() => Runs("Engine");
    public static bool WindowOpen() => Runs("Window");
    /// <summary>It's open, and neither minimized nor hidden in the tray.</summary>
    public static bool WindowSeen()
    {
        if (!WindowOpen() || !EventWaitHandle.TryOpenExisting(Name("WindowSeen"), out var seen)) return false;
        using (seen) return seen.WaitOne(0);
    }

    /// <summary>The window goes when Encore is quit. It still asks first if a clip has changes that aren't saved.</summary>
    public static void CloseWindow() { if (EventWaitHandle.TryOpenExisting(Name("CloseWindow"), out var close)) using (close) close.Set(); }

    /// <summary>Brings up the window if there is one, hidden in the tray or not.</summary>
    public static bool ShowWindow()
    {
        if (!WindowOpen() || !EventWaitHandle.TryOpenExisting(Name("ShowWindow"), out var show)) return false;
        using (show) return show.Set();
    }

    /// <summary>Closes all of Encore and waits for it. False if something is still there after 20 seconds.</summary>
    public static bool Quit()
    {
        if (EngineRuns()) using (var c = new Client()) c.Send(new() { Do = "quit" }).Wait(5000);
        CloseWindow();
        for (int i = 0; i < 200 && (EngineRuns() || WindowOpen()); i++) Thread.Sleep(100);   // a recording may still be finishing
        return !EngineRuns() && !WindowOpen();
    }

    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    /// <summary>The exe of the Encore that's running, where it was when that one started.</summary>
    static string? EngineFile()
    {
        try
        {
            using var p = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            p.Connect(1500);
            if (!GetNamedPipeServerProcessId(p.SafePipeHandle, out int pid)) return null;
            using var e = System.Diagnostics.Process.GetProcessById(pid);
            return e.MainModule?.FileName;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// Opened by hand while another copy of Encore runs, an older one say. This is the one that's wanted then, so the
    /// other one closes. But never in the middle of a recording.
    /// </summary>
    /// <returns>The other copy, if it stays.</returns>
    public static string? TakeOver()
    {
        if (EngineFile() is not { } other) return null;
        EngineStatus? s;
        using (var c = new Client()) s = c.Send(new() { Do = "status" }).GetAwaiter().GetResult()?.Status;
        other = s?.File ?? other;   // it knows better, since 0.1.5
        if (other.Equals(OwnFile.Path, StringComparison.OrdinalIgnoreCase)) return null;
        if (s is { Recording: true }) return other;
        Log.Write($"Taking over from {other}");
        Quit();
        return null;
    }

    static bool Runs(string what)
    {
        if (!Mutex.TryOpenExisting(Name(what), out var m)) return false;
        using (m)
        {
            if (!Take(m, 0)) return true;
            m.ReleaseMutex();
            return false;
        }
    }

    /// <summary>Answers the window. One line of JSON in, one line out, as often as they like.</summary>
    public sealed class Server : IDisposable
    {
        readonly Func<Ask, Answer> handle;
        readonly Action gone;
        readonly CancellationTokenSource stop = new();

        /// <param name="gone">Called whenever someone disconnects.</param>
        public Server(Func<Ask, Answer> handle, Action gone)
        {
            this.handle = handle; this.gone = gone;
            for (int i = 0; i < 4; i++) Task.Run(Listen);
        }

        async Task Listen()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var p = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await p.WaitForConnectionAsync(stop.Token);
                    try
                    {
                        using var r = new StreamReader(p, new UTF8Encoding(false), false, 4096, true);
                        while (await r.ReadLineAsync(stop.Token) is { } line)
                        {
                            Answer a;
                            try { a = handle(JsonSerializer.Deserialize<Ask>(line, Json) ?? new()); }
                            catch (Exception e) { Log.Error("Answering the window", e); a = new() { Error = e.Message }; }
                            await p.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(a, Json) + "\n"), stop.Token);
                        }
                    }
                    finally { gone(); }
                }
                catch (OperationCanceledException) { return; }
                catch (IOException) { }   // it closed
                catch (Exception e) { Log.Error("Pipe", e); await Task.Delay(1000); }
            }
        }

        public void Dispose() => stop.Cancel();
    }

    /// <summary>The window's side. Connects when needed, and again if the engine was restarted.</summary>
    public sealed class Client : IDisposable
    {
        readonly SemaphoreSlim one = new(1);
        NamedPipeClientStream? pipe;
        StreamReader? reader;
        volatile bool gone;

        /// <summary>Null when there's no engine to answer. Closed while something is on its way: null as well.</summary>
        public async Task<Answer?> Send(Ask ask, int timeout = 3000)
        {
            await one.WaitAsync();
            try
            {
                using var limit = new CancellationTokenSource(timeout);
                for (int go = 0; go < 2; go++)
                    try
                    {
                        if (gone) return null;
                        var (to, from) = (pipe, reader);
                        if (to is not { IsConnected: true } || from == null)
                        {
                            Drop();
                            pipe = to = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                            await to.ConnectAsync(Math.Min(timeout, 1500), limit.Token);
                            if (gone) { to.Dispose(); return null; }   // closed right while it was connecting: the line would stay open and keep the engine waiting for a question
                            reader = from = new StreamReader(to, new UTF8Encoding(false), false, 4096, true);
                        }
                        await to.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ask, Json) + "\n"), limit.Token);
                        if (await from.ReadLineAsync(limit.Token) is { } line) return JsonSerializer.Deserialize<Answer>(line, Json);
                        Drop();
                    }
                    catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or JsonException or InvalidOperationException) { Drop(); if (e is not IOException) return null; }
                return null;
            }
            finally { one.Release(); }
        }

        void Drop() { reader?.Dispose(); reader = null; pipe?.Dispose(); pipe = null; }
        public void Dispose() { gone = true; Drop(); }
    }
}
