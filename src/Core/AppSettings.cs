using System.Text.Json;
using System.Text.Json.Serialization;
using Encore.Capture;
using Encore.Media;

namespace Encore.Core;

/// <summary>How to film one kind of monitor (the main one, or all the others).</summary>
public sealed class VideoChoice
{
    public int Fps { get; set; } = 60;
    public Quality Quality { get; set; } = Quality.High;
    /// <summary>Limits the short side: 1080 means 1080p. 0 keeps the monitor's own size.</summary>
    public int MaxHeight { get; set; }
    /// <summary>HEVC makes smaller files, H.264 plays everywhere.</summary>
    public bool Hevc { get; set; }

    public VideoSettings With(bool cursor) => new(Math.Clamp(Fps, 15, 240), Quality, MaxHeight, Hevc, cursor);
}

/// <summary>What the performance overlay can show.</summary>
public enum PerfItem { Fps, Low, FrameTime, GpuUse, GpuTemp, GpuClock, GpuPower, Vram, CpuUse, CpuTemp, Ram, Time }
public enum PerfSize { Small, Medium, Large }

/// <summary>The numbers in a corner of the game while you play.</summary>
public sealed class PerfChoice
{
    public bool On { get; set; }
    /// <summary>Clips and screenshots have them too. Off: only you see them.</summary>
    public bool InClips { get; set; }
    public Corner Corner { get; set; } = Corner.TopLeft;
    public List<PerfItem> Items { get; set; } = [PerfItem.Fps, PerfItem.Low, PerfItem.GpuUse, PerfItem.GpuTemp, PerfItem.Vram, PerfItem.CpuUse, PerfItem.CpuTemp];
    public PerfSize Size { get; set; } = PerfSize.Medium;
    /// <summary>All next to each other instead of below each other.</summary>
    public bool Horizontal { get; set; }
    /// <summary>Colors as #RRGGBB: of the names and units, and of the numbers.</summary>
    public string TextColor { get; set; } = Text;
    public string NumberColor { get; set; } = Number;
    /// <summary>How dark it is behind them. 0: not at all, 1: the game doesn't shine through.</summary>
    public double Background { get; set; } = 0.6;

    public const string Text = "#B9A3FF", Number = "#FFFFFF";

    public PerfChoice Fix()
    {
        Items = [.. (Items ?? []).Where(Enum.IsDefined).Distinct().Order()];
        if (!Enum.IsDefined(Corner)) Corner = Corner.TopLeft;
        if (!Enum.IsDefined(Size)) Size = PerfSize.Medium;
        TextColor = Good(TextColor) ?? Text;
        NumberColor = Good(NumberColor) ?? Number;
        Background = double.IsFinite(Background) ? Math.Clamp(Background, 0, 1) : 0.6;
        return this;
    }

    static string? Good(string? c) => c is ['#', _, _, _, _, _, _] && c[1..].All(char.IsAsciiHexDigit) ? c.ToUpperInvariant() : null;
}

/// <summary>Everything the user can choose.</summary>
public sealed class AppSettings
{
    public bool ReplayOn { get; set; } = true;
    /// <summary>How far back Instant Replay reaches, up to 20.</summary>
    public double ReplayMinutes { get; set; } = 5;

    public VideoChoice Main { get; set; } = new();
    public bool OtherMonitors { get; set; }
    /// <summary>The normal save and record keys are for all monitors. Off: only for the main one.</summary>
    public bool OneKey { get; set; } = true;
    public VideoChoice Others { get; set; } = new() { Fps = 30, Quality = Quality.Medium };
    public bool Cursor { get; set; } = true;
    /// <summary>Clips of games show which keys and mouse buttons were pressed, in this corner unless it's moved in the editor.</summary>
    public bool Overlay { get; set; }
    public Corner OverlayCorner { get; set; } = Corner.BottomLeft;
    public PerfChoice Perf { get; set; } = new();

    public bool Mic { get; set; } = true;
    public string? MicId { get; set; }
    public bool MicMuted { get; set; }
    /// <summary>1 is unchanged, 2 is twice as loud.</summary>
    public double MicVolume { get; set; } = 1;
    /// <summary>Takes the noise out of the mic. Clips only get the clean voice, the original isn't kept.</summary>
    public bool CleanMic { get; set; }
    public bool Discord { get; set; } = true;

    /// <summary>Where clips go. The other three are only set when that kind has a place of its own.</summary>
    public string Folder { get; set; } = DefaultFolder;
    public string? ReplayFolder { get; set; }
    public string? RecordingFolder { get; set; }
    public string? ScreenshotFolder { get; set; }
    /// <summary>Where clips went before the folder was changed. They still show up in the clips tab.</summary>
    public List<string> OldFolders { get; set; } = [];

    public Dictionary<string, string> Keys { get; set; } = [];

    public bool StartWithWindows { get; set; } = true;
    public bool Popups { get; set; } = true;
    public bool Sounds { get; set; } = true;
    /// <summary>Look for a newer Encore at the start and once a day.</summary>
    public bool Updates { get; set; } = true;
    /// <summary>What's found at the start goes in without asking.</summary>
    public bool AutoUpdate { get; set; }
    public string Theme { get; set; } = "Encore";
    /// <summary>Read the note that the AMD version is new.</summary>
    public bool AmdNoted { get; set; }

    public const double MaxMinutes = 20;
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Encore");

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() }, PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Reads the settings. A damaged file is set aside and the last good copy (or the defaults) used instead.</summary>
    public static AppSettings Load()
    {
        foreach (var file in new[] { Paths.Settings, Paths.Settings + ".bak" })
        {
            try
            {
                if (!File.Exists(file)) continue;
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Json);
                if (s != null) return s.Fix();
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { Log.Error($"Reading {Path.GetFileName(file)}", e); }
        }
        return new AppSettings().Fix();
    }

    public void Save()
    {
        Directory.CreateDirectory(Paths.Data);
        var tmp = Paths.Settings + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        if (File.Exists(Paths.Settings)) File.Replace(tmp, Paths.Settings, Paths.Settings + ".bak"); else File.Move(tmp, Paths.Settings);
    }

    /// <summary>Whatever the file said, keep it within what works.</summary>
    public AppSettings Fix()
    {
        ReplayMinutes = double.IsFinite(ReplayMinutes) ? Math.Clamp(ReplayMinutes, 0.25, MaxMinutes) : 5;
        MicVolume = double.IsFinite(MicVolume) ? Math.Clamp(MicVolume, 0, 4) : 1;
        Main ??= new(); Others ??= new(); Keys ??= []; OldFolders ??= [];
        Perf = (Perf ?? new()).Fix();
        Folder = Good(Folder) ?? DefaultFolder;
        ReplayFolder = Good(ReplayFolder); RecordingFolder = Good(RecordingFolder); ScreenshotFolder = Good(ScreenshotFolder);
        var now = this.Roots().ToHashSet(StringComparer.OrdinalIgnoreCase);
        OldFolders = [.. OldFolders.Select(Good).OfType<string>().Where(f => !now.Contains(f)).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(8)];
        return this;
    }

    static string? Good(string? f)
    {
        try { return string.IsNullOrWhiteSpace(f) || !Path.IsPathFullyQualified(f) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    public AppSettings Copy() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, Json), Json)!;

    public Audio.AudioSettings ForAudio() => new(Discord, Mic, MicId, (float)MicVolume, CleanMic: CleanMic);
}
