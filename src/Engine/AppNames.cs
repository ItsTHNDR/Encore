using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Encore.Core;
using Encore.Interop;
using Microsoft.Win32;

namespace Encore.Engine;

/// <summary>What a window belongs to: the folder name for its clips, and whether it's a game.</summary>
public sealed record AppId(string Name, bool Game)
{
    public static readonly AppId Desktop = new(Library.DesktopFolder, false);
}

/// <summary>
/// Turns a program into a name people know it by. Games are looked up in the lists that Steam, Epic, GOG and Windows
/// keep on this PC; everything else uses the name written inside the exe.
/// </summary>
public static partial class AppNames
{
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "zen", "arc", "librewolf", "iexplore", "msedgewebview2",
        "vlc", "mpv", "mpc-hc64", "mpc-hc", "mpc-be64", "potplayermini64", "potplayer64", "wmplayer", "microsoft.media.player", "video.ui", "plex", "stremio", "spotify", "netflix",
        "powerpnt", "winword", "excel", "outlook", "onenote", "ms-teams", "teams", "zoom", "slack", "telegram", "whatsapp", "discord", "discordptb", "discordcanary", "vesktop",
        "mstsc", "vmware", "virtualboxvm", "vmconnect", "parsecd", "anydesk", "teamviewer", "obs64", "streamlabs obs", "encore",
        "code", "devenv", "rider64", "idea64", "claude", "cursor", "windowsterminal", "notepad", "photos", "explorer", "applicationframehost", "systemsettings",
        "steam", "steamwebhelper", "epicgameslauncher", "riotclientux", "riotclientservices", "battle.net", "galaxyclient", "ealauncher", "eadesktop", "upc", "xboxpcapp", "wallpaper64", "wallpaper32", "ui32",
    };

    /// <summary>Things sold on Steam that aren't games.</summary>
    static readonly HashSet<string> SteamTools = ["431960", "431730", "228980", "250820", "365670", "1905180", "993090", "629520", "1118310", "404790", "1070560", "1391110", "1628350", "1493710", "2180100"];

    static readonly Dictionary<string, AppId> cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly object gate = new();
    static List<(string Folder, string Name, bool Game)> installed = [];
    static HashSet<string> knownGames = new(StringComparer.OrdinalIgnoreCase);
    static DateTime loaded = DateTime.MinValue;

    /// <summary>fullscreen: it covers the whole monitor, taskbar and all. An unknown program doing that is most likely a game.</summary>
    public static AppId Of(string exe, string title, string windowClass, bool fullscreen)
    {
        var file = Path.GetFileNameWithoutExtension(exe);
        if (file.Equals("javaw", StringComparison.OrdinalIgnoreCase) || file.Equals("java", StringComparison.OrdinalIgnoreCase)) return Java(title, windowClass);
        lock (gate)
        {
            if (cache.TryGetValue(exe, out var known)) return known.Game || !fullscreen || NotGames.Contains(file) ? known : known with { Game = true };
            if (DateTime.UtcNow - loaded > TimeSpan.FromMinutes(10)) Load();
            var id = Look(exe, file);
            cache[exe] = id;
            return id.Game || !fullscreen || NotGames.Contains(file) ? id : id with { Game = true };
        }
    }

    static AppId Java(string title, string windowClass)
    {
        bool game = windowClass.StartsWith("GLFW", StringComparison.Ordinal) || windowClass.StartsWith("LWJGL", StringComparison.Ordinal);
        if (title.StartsWith("Minecraft", StringComparison.OrdinalIgnoreCase)) return new("Minecraft", true);
        var name = Version().Replace(title, "").Trim(' ', '-', '|', ':', '*');
        return new(name.Length > 0 ? name : "Java", game);
    }

    [GeneratedRegex(@"\s*[-|(\[]?\s*v?\d+(\.\d+)+.*$")] private static partial Regex Version();
    [GeneratedRegex(@"\\steamapps\\common\\([^\\]+)\\", RegexOptions.IgnoreCase)] private static partial Regex SteamPath();
    [GeneratedRegex(@"\\(?:Riot Games|EA Games|Origin Games|Ubisoft Game Launcher\\games|XboxGames|GOG Games|Epic Games)\\([^\\]+)\\", RegexOptions.IgnoreCase)] private static partial Regex StorePath();
    [GeneratedRegex(@"\\([^\\]+)\\[^\\]+\\Binaries\\Win(?:64|GDK|32)\\", RegexOptions.IgnoreCase)] private static partial Regex UnrealPath();
    [GeneratedRegex("\"(\\w+)\"\\s+\"([^\"]*)\"")] private static partial Regex Vdf();

    static AppId Look(string exe, string file)
    {
        if (file.StartsWith("RobloxPlayer", StringComparison.OrdinalIgnoreCase)) return new("Roblox", true);
        if (file.Equals("Minecraft.Windows", StringComparison.OrdinalIgnoreCase)) return new("Minecraft", true);
        if (file.StartsWith("RiotClient", StringComparison.OrdinalIgnoreCase)) return new("Riot Client", false);

        var home = installed.Where(g => exe.StartsWith(g.Folder, StringComparison.OrdinalIgnoreCase)).OrderByDescending(g => g.Folder.Length).FirstOrDefault();
        if (home.Name != null) return new(home.Name, home.Game && !NotGames.Contains(file));

        bool blocked = NotGames.Contains(file);
        if (!blocked && SteamPath().Match(exe) is { Success: true } s) return new(s.Groups[1].Value, true);
        if (!blocked && StorePath().Match(exe) is { Success: true } r && !r.Groups[1].Value.Contains("Launcher", StringComparison.OrdinalIgnoreCase) && r.Groups[1].Value != "GameSave") return new(r.Groups[1].Value, true);

        bool game = !blocked && knownGames.Contains(exe);
        if (UnrealPath().Match(exe) is { Success: true } u && !blocked) return new(u.Groups[1].Value, true);
        return new(Friendly(exe, file), game);
    }

    /// <summary>The name written in the exe, unless it's one of those that say nothing.</summary>
    static string Friendly(string exe, string file)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            foreach (var n in new[] { v.FileDescription, v.ProductName })
            {
                var x = n?.Trim() ?? "";
                if (x.Length is < 2 or > 50 || x.StartsWith("Bootstrap", StringComparison.OrdinalIgnoreCase) || x.Contains("Shipping", StringComparison.OrdinalIgnoreCase) || x.StartsWith("Microsoft® Windows", StringComparison.Ordinal)) continue;
                if (x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) x = x[..^4];
                return x;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return file.Length > 0 ? char.ToUpper(file[0]) + file[1..] : "Other";
    }

    // ---- lists of installed games ----

    static void Load()
    {
        loaded = DateTime.UtcNow;
        var all = new List<(string, string, bool)>();
        Try(() => Steam(all));
        Try(() => Epic(all));
        Try(() => Gog(all));
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Try(() =>
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
            foreach (var k in root?.GetSubKeyNames() ?? [])
            {
                using var g = root!.OpenSubKey(k);
                if (g?.GetValue("MatchedExeFullPath") is string p) games.Add(p);
            }
        });
        installed = all; knownGames = games;
        cache.Clear();
    }

    static void Try(Action a)
    {
        try { a(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or ArgumentException) { Log.Error("Looking for games", e); }
    }

    static string Folder(string f) => Path.GetFullPath(f.Replace('/', '\\')).TrimEnd('\\') + "\\";

    static void Steam(List<(string, string, bool)> all)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (key?.GetValue("SteamPath") is not string steam) return;
        var libs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Folder(steam) };
        var list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(list)) foreach (Match m in Vdf().Matches(File.ReadAllText(list))) if (m.Groups[1].Value == "path") libs.Add(Folder(m.Groups[2].Value.Replace(@"\\", @"\")));
        foreach (var lib in libs)
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var f in Directory.GetFiles(apps, "appmanifest_*.acf"))
            {
                string id = "", name = "", dir = "";
                foreach (Match m in Vdf().Matches(File.ReadAllText(f)))
                {
                    if (m.Groups[1].Value == "appid" && id == "") id = m.Groups[2].Value;
                    else if (m.Groups[1].Value == "name" && name == "") name = m.Groups[2].Value;
                    else if (m.Groups[1].Value == "installdir" && dir == "") dir = m.Groups[2].Value;
                }
                if (name != "" && dir != "") all.Add((Folder(Path.Combine(apps, "common", dir)), name, !SteamTools.Contains(id) && !name.StartsWith("Steam", StringComparison.Ordinal) && !name.StartsWith("Proton", StringComparison.Ordinal)));
            }
        }
    }

    static void Epic(List<(string, string, bool)> all)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.GetFiles(dir, "*.item"))
        {
            using var j = JsonDocument.Parse(File.ReadAllText(f));
            if (!j.RootElement.TryGetProperty("InstallLocation", out var where) || !j.RootElement.TryGetProperty("DisplayName", out var name)) continue;
            bool game = !j.RootElement.TryGetProperty("AppCategories", out var c) || c.ValueKind != JsonValueKind.Array || c.EnumerateArray().Any(x => x.GetString() == "games");
            if (where.GetString() is { Length: > 0 } w && name.GetString() is { Length: > 0 } n) all.Add((Folder(w), n, game));
        }
    }

    static void Gog(List<(string, string, bool)> all)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        foreach (var k in root?.GetSubKeyNames() ?? [])
        {
            using var g = root!.OpenSubKey(k);
            if (g?.GetValue("path") is string { Length: > 0 } p && g.GetValue("gameName") is string { Length: > 0 } n) all.Add((Folder(p), n, true));
        }
    }
}
