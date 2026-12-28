using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Encore.Core;

namespace Encore.App;

/// <summary>The newest Encore on GitHub, as far as it's known.</summary>
public sealed class Newest
{
    public string Version { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary>When GitHub last answered, in UTC.</summary>
    public DateTime? Checked { get; set; }
    /// <summary>Why the last try didn't work.</summary>
    public string? Problem { get; set; }
    /// <summary>The last version that was put in. If that one doesn't work here, it isn't tried again without being asked.</summary>
    public string? Tried { get; set; }
}

/// <summary>What the window shows about it.</summary>
public sealed class UpdateStatus
{
    /// <summary>Only set if it's newer than the one that's running.</summary>
    public string? Version { get; set; }
    public DateTime? Checked { get; set; }
    public string? Problem { get; set; }
    public bool Looking { get; set; }
    /// <summary>How much of it is here already, from 0 to 1.</summary>
    public double? Got { get; set; }
    /// <summary>It's here, and goes in as soon as nothing is being recorded.</summary>
    public bool Ready { get; set; }
    /// <summary>Nobody asked for it, so it waits until the game is over.</summary>
    public bool Waits { get; set; }
}

/// <summary>
/// Looks for a newer Encore on GitHub and puts it in place of this one. Each step is a process of its own that's gone
/// again right after, so the part that records never loads anything for the network and can't get stuck on it.
/// </summary>
public static class Updates
{
#if SELFTEST
    static readonly string Test = Environment.GetEnvironmentVariable("ENCORE_SITE") ?? "";
    static string Api => Test != "" ? Test + "/latest" : Releases;
    static string Files => Test != "" ? Test + "/" : Downloads;
#else
    static string Api => Releases;
    static string Files => Downloads;
#endif
    const string Releases = "https://api.github.com/repos/ItsTHNDR/Encore/releases/latest", Downloads = "https://github.com/ItsTHNDR/Encore/releases/download/";
    public const string Page = "https://github.com/ItsTHNDR/Encore/releases/latest", Issues = "https://github.com/ItsTHNDR/Encore/issues";
    /// <summary>The problem that trying again doesn't help with.</summary>
    public const string ByHand = "Encore can't change its own file where it is, so get the new one from GitHub";

    static string KnownFile => Path.Combine(Paths.Data, "update.json");
    static string Folder => Path.Combine(Paths.Data, "update");
    static string Fresh => Path.Combine(Folder, "Encore.exe");

    public static string Current => Application.ProductVersion.Split('+')[0];

    public static bool IsNewer(string version) => Version.TryParse(version, out var v) && Version.TryParse(Current, out var me) && v > me;

    /// <summary>What the last look said.</summary>
    public static Newest Load()
    {
        try { return JsonSerializer.Deserialize<Newest>(File.ReadAllText(KnownFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    static void Keep(Newest n)
    {
        try { Directory.CreateDirectory(Paths.Data); File.WriteAllText(KnownFile, JsonSerializer.Serialize(n)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("Keeping what's known about updates", e); }
    }

    /// <summary>Starts one of the steps below.</summary>
    /// <param name="says">Gets how far it is, from 0 to 1.</param>
    /// <param name="done">Gets the exit code, 0 if it worked.</param>
    public static Process? Start(string step, Action<double> says, Action<int> done)
    {
        try
        {
            var p = new Process { StartInfo = new(OwnFile.Path, [step]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (double.TryParse(e.Data, CultureInfo.InvariantCulture, out var d)) says(d); };
            p.Exited += (_, _) => done(p.ExitCode);
            p.Start();
            p.BeginOutputReadLine();
            return p;
        }
        catch (Exception e) { Log.Error("Looking for updates", e); return null; }
    }

    static HttpClient Client()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"Encore/{Current}");   // GitHub wants to know what's asking
        return h;
    }

    const string Offline = "Couldn't reach GitHub";

    static string Why(Exception e) => e switch
    {
        InvalidDataException => e.Message,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "There's nothing to download on GitHub yet",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } => "GitHub is busy, trying again later",
        HttpRequestException { StatusCode: { } code } => $"GitHub answered with error {(int)code}",
        HttpRequestException or OperationCanceledException => Offline,
        JsonException or KeyNotFoundException or InvalidOperationException or FormatException => "GitHub's answer didn't make sense",
        HttpIOException or IOException { InnerException: System.Net.Sockets.SocketException } => "The download was cut off",
        IOException { HResult: unchecked((int)0x80070070) } => "The drive is full",
        _ => e.Message,
    };

    // ---- step 1: is there a newer one? ----

    /// <returns>0 if GitHub answered, 1 if there's no internet right now, 2 if it's something that takes longer.</returns>
    public static async Task<int> Check()
    {
        Log.Role("update");
        try
        {
            using var http = Client();
            using var limit = new CancellationTokenSource(20_000);
            using var a = await http.GetAsync(Api, limit.Token);
            a.EnsureSuccessStatusCode();
            var n = Read(await a.Content.ReadAsStringAsync(limit.Token));
            n.Checked = DateTime.UtcNow;
            n.Tried = Load().Tried;
            Keep(n);
            Log.Write($"The newest Encore is {n.Version}, this is {Current}");
            return 0;
        }
        catch (Exception e)
        {
            var n = Load();   // what was found before still counts
            n.Problem = Why(e);
            Keep(n);
            Log.Write($"Looking for updates: {n.Problem} ({e.Message})");
            return n.Problem == Offline ? 1 : 2;
        }
    }

    /// <summary>What GitHub says about the newest release.</summary>
    public static Newest Read(string json)
    {
        using var j = JsonDocument.Parse(json);
        var r = j.RootElement;
        var version = r.GetProperty("tag_name").GetString()!.TrimStart('v', 'V');
        if (!Version.TryParse(version, out _)) throw new FormatException(version);
        foreach (var f in r.GetProperty("assets").EnumerateArray())
        {
            if (f.GetProperty("name").GetString() != Program.Download) continue;   // the one for AMD cards updates to the next one for AMD cards
            var sum = f.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            return new() { Version = version, Url = f.GetProperty("browser_download_url").GetString()!, Size = f.GetProperty("size").GetInt64(), Sha256 = sum.StartsWith("sha256:") ? sum[7..] : "" };
        }
        throw new InvalidDataException($"Encore {version} has no download for {Program.Card} cards yet");
    }

    // ---- step 2: get it ----

    /// <summary>Downloads the new exe and makes sure it's exactly the one GitHub has. Prints how far it is.</summary>
    public static async Task<int> Get()
    {
        Log.Role("update");
        var n = Load();
        n.Problem = null;
        try
        {
            if (!IsNewer(n.Version)) return 1;
            if (!MayChange(OwnFile.Path)) throw new InvalidDataException(ByHand);   // before all of it is downloaded for nothing
            if (!n.Url.StartsWith(Files, StringComparison.Ordinal) || n.Sha256.Length != 64) throw new InvalidDataException("The download can't be checked, so it's left alone");
            Directory.CreateDirectory(Folder);
            var part = Path.Combine(Folder, "Encore.part");
            using var http = Client();
            using var limit = new CancellationTokenSource(30_000);   // for every piece, not for all of it
            using var a = await http.GetAsync(n.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            a.EnsureSuccessStatusCode();
            using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var to = File.Create(part))
            {
                using var from = await a.Content.ReadAsStreamAsync(limit.Token);
                var b = new byte[1 << 18];
                long got = 0, told = -1;
                while (true)
                {
                    limit.CancelAfter(30_000);
                    int k = await from.ReadAsync(b, limit.Token);
                    if (k == 0) break;
                    if ((got += k) > n.Size) throw new InvalidDataException("The download is bigger than it should be");
                    sum.AppendData(b, 0, k);
                    to.Write(b, 0, k);
                    if (got * 100 / n.Size is var now && now != told) { told = now; Console.WriteLine((now / 100.0).ToString(CultureInfo.InvariantCulture)); }
                }
                if (got < n.Size) throw new InvalidDataException("The download was cut off");
            }
            if (!Convert.ToHexString(sum.GetHashAndReset()).Equals(n.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download is damaged");
            var v = FileVersionInfo.GetVersionInfo(part);
            if (v.ProductName != Program.AppName || v.ProductVersion?.Split('+')[0] != n.Version) throw new InvalidDataException("The download isn't the version it should be");
            if (v.FileDescription?.Contains("AMD") != (Program.Card == "AMD")) throw new InvalidDataException("The download is the one for other graphics cards");
            File.Move(part, Fresh, true);
            Keep(n);
            Log.Write($"Encore {n.Version} is here");
            return 0;
        }
        catch (Exception e)
        {
            n.Problem = Why(e);
            Keep(n);
            Log.Write($"Getting Encore {n.Version}: {n.Problem} ({e.Message})");
            return 1;
        }
    }

    // ---- step 3: put it in place of the old one ----

    /// <summary>Hands over to the new exe, which closes this Encore. The code it ends with only matters if this one is still here then.</summary>
    public static Process? StartInstall(bool window, Action<int> done)
    {
        var n = Load();
        n.Tried = n.Version;
        Keep(n);
        try
        {
            var p = new Process { StartInfo = new(Fresh, ["--install", OwnFile.Path, .. window ? new[] { "--window" } : []]) { UseShellExecute = false }, EnableRaisingEvents = true };
            p.Exited += (_, _) => done(p.ExitCode);
            p.Start();
            return p;
        }
        catch (Exception e) { Log.Error("Starting the update", e); return null; }
    }

    /// <summary>
    /// Runs in the new exe, which writes itself over the old one. That way it keeps its place on the desktop, and nothing
    /// else shows up next to it. If the new one doesn't come up, the old one is put back.
    /// </summary>
    public static int Install(string target, bool window)
    {
        Log.Role("update");
        var before = Path.Combine(Folder, "before.exe");
        try
        {
            if (!MayChange(target)) throw new InvalidDataException(ByHand);
            File.Copy(target, before, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { Log.Error("Updating", e); Fail(Why(e)); return 1; }   // nothing was touched
        if (!Ipc.Quit()) { Fail("Encore didn't close, so nothing was changed"); if (!Ipc.EngineRuns()) Open(target, false, "--again"); return 1; }

        bool wrote = Write(Environment.ProcessPath!, target);
        if (wrote && Open(target, window, "--updated") && Up()) { Log.Write($"Updated to {Current}"); return 0; }

        Log.Write($"Encore {Current} doesn't come up, putting the old one back");
        using (var heart = new Heart()) heart.Quit = true;   // its guard shouldn't keep trying
        Ipc.Quit();
        Write(before, target);
        Fail(wrote ? $"Encore {Current} didn't start on this PC, so the old one is back" : "Encore's file is in use, so nothing was changed");
        return Open(target, window, "--again") ? 1 : 2;
    }

    static void Fail(string why) { var n = Load(); n.Problem = why; Keep(n); Log.Write(why); }

    /// <summary>Whether this Windows account may write to the file. One that's running can't be written to right now, but that's another matter.</summary>
    static bool MayChange(string file)
    {
        try { using var f = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); return true; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Writes one file over another. The old Encore may need a moment to let go of it.</summary>
    static bool Write(string from, string to)
    {
        for (int i = 0; ; i++)
            try
            {
                using (var a = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var b = new FileStream(to, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    if (b.Length < a.Length) b.SetLength(a.Length);   // if the drive is full, that comes out before anything is overwritten
                    a.CopyTo(b, 1 << 20);
                    b.SetLength(a.Length);
                    b.Flush(true);
                }
                NewIcon(to);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (i == 100) { Log.Error("Updating", e); return false; }
                Thread.Sleep(100);
            }
    }

    [DllImport("shell32.dll")] static extern void SHChangeNotify(int what, uint how, nint a, nint b);

    /// <summary>The desktop goes on showing the icon it has once seen in a file, until it's told that things changed.</summary>
    static void NewIcon(string file)
    {
        var path = Marshal.StringToHGlobalUni(file);
        SHChangeNotify(0x2000, 0x3005, path, 0);     // this file has changed
        SHChangeNotify(0x8000000, 0, 0, 0);          // and icons have to be looked up again
        Marshal.FreeHGlobal(path);
    }

    static bool Open(string exe, bool window, string how)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe, ["--engine", how]) { UseShellExecute = false })?.Dispose();
            if (window) Process.Start(new ProcessStartInfo(exe, ["--ui"]) { UseShellExecute = false })?.Dispose();
            return true;
        }
        catch (Exception e) { Log.Error("Starting Encore", e); return false; }
    }

    /// <summary>Whether it's running, and still is a few seconds later.</summary>
    static bool Up()
    {
        for (int i = 0; i < 150 && !Ipc.EngineRuns(); i++) Thread.Sleep(100);
        for (int i = 0; i < 40; i++) { if (!Ipc.EngineRuns()) return false; Thread.Sleep(100); }
        return true;
    }

    /// <summary>What an update left behind.</summary>
    public static void CleanUp()
    {
        try
        {
            if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // next time
    }
}
