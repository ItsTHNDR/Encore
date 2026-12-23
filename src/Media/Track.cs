using Encore.Core;
using Microsoft.Win32.SafeHandles;

namespace Encore.Media;

/// <summary>One frame or piece of sound of a file being written or read.</summary>
public struct Sample
{
    /// <summary>Where the bytes are: a Block (replay memory), a byte[] or an open file.</summary>
    public object? Where;
    public long Offset;
    public int Size;
    /// <summary>In the track's own time units.</summary>
    public int Duration;
    /// <summary>How much later than its place in the file it's shown (only with B-frames).</summary>
    public int Shift;
    public bool Key;
}

/// <summary>A list of numbers that are mostly the same, stored as "this value, this many times".</summary>
public sealed class Runs
{
    public readonly List<(int Count, int Value)> List = [];
    public void Add(int value, int times = 1)
    {
        if (List.Count > 0 && List[^1].Value == value) List[^1] = (List[^1].Count + times, value); else List.Add((times, value));
    }
}

/// <summary>
/// The index of one track: how big each sample is, how long it lasts and where it sits in the file. Kept small, since a
/// recording that runs for hours has millions of them.
/// </summary>
public sealed class Table
{
    public readonly List<int> Sizes = [];
    public readonly Runs Durations = new(), Shifts = new();
    /// <summary>Numbers of the full pictures. Empty with AllKeys set when every sample stands on its own (sound).</summary>
    public readonly List<int> Keys = [];
    public bool AllKeys = true;
    public long Duration;
    /// <summary>Runs of samples that sit next to each other in the file.</summary>
    public readonly List<(long Offset, int Count)> Chunks = [];

    public int Count => Sizes.Count;

    public void Add(int size, int duration, int shift = 0, bool key = true)
    {
        if (key) Keys.Add(Sizes.Count); else AllKeys = false;
        Sizes.Add(size);
        Durations.Add(duration);
        Shifts.Add(shift);
        Duration += duration;
    }
}

/// <summary>A video or sound track of an MP4 file.</summary>
public sealed class Track
{
    public bool Video;
    public string Name = "";
    public uint Timescale;
    public int Width, Height;
    /// <summary>The box that tells players how to decode the track, exactly as it goes in the file.</summary>
    public byte[] Entry = [];
    /// <summary>Where each sample's data is. Recordings don't fill this in: their data goes straight to the file.</summary>
    public readonly List<Sample> Samples = [];
    public readonly Table Table = new();
    /// <summary>What to skip at the start, and how long to play, in the track's time units. Length 0 = to the end.</summary>
    public long Skip, Length;
    public string Language = "und";

    public long Duration => Table.Duration;
    public double Seconds => (Length > 0 ? Length : Duration - Skip) / (double)Timescale;

    /// <summary>Is there anything to hear on it, anywhere from start to end? Null: nobody has looked.</summary>
    public bool? Heard;
    /// <summary>Discord wasn't open, or the mic was muted all along. A track of that is only in the way.</summary>
    public bool Unused => Heard == false && (Name == Audio.AudioEngine.Names[Audio.AudioEngine.Discord] || Name == Audio.AudioEngine.Names[Audio.AudioEngine.Mic]);

    public void Add(in Sample s)
    {
        Samples.Add(s);
        Table.Add(s.Size, s.Duration, s.Shift, s.Key);
    }

    public static Track ForVideo(VideoFormat f) => new() { Video = true, Name = "Video", Timescale = (uint)f.Fps * 1000, Width = f.Width, Height = f.Height, Entry = VideoEntry(f) };
    public static Track ForSound(string name) => new() { Name = name, Timescale = Audio.AacEncoder.Rate, Entry = SoundEntry(Audio.AacEncoder.Config, Audio.AacEncoder.Rate, 2, Audio.AacEncoder.Kbps * 1000) };

    static byte[] VideoEntry(VideoFormat f)
    {
        var b = new Boxes();
        b.Box(f.Hevc ? "hvc1" : "avc1", () =>
        {
            b.Zero(6).U16(1).Zero(16).U16(f.Width).U16(f.Height).U32(0x00480000).U32(0x00480000).U32(0).U16(1).Zero(32).U16(24).U16(0xFFFF);
            b.Box(f.Hevc ? "hvcC" : "avcC", () => b.Bytes(f.Hevc ? Nal.Hevc(f.Header) : Nal.Avc(f.Header)));
            b.Box("colr", () => b.Tag("nclx").U16(1).U16(1).U16(1).U8(0));   // BT.709, video range
            b.Box("pasp", () => b.U32(1).U32(1));
        });
        return b.ToArray();
    }

    static byte[] SoundEntry(byte[] config, int rate, int channels, int bitrate)
    {
        var b = new Boxes();
        b.Box("mp4a", () =>
        {
            b.Zero(6).U16(1).Zero(8).U16(channels).U16(16).U32(0).U32((long)rate << 16);
            b.Full("esds", 0, 0, () =>
            {
                int dsi = config.Length, dec = 13 + 2 + dsi, es = 3 + 2 + dec + 3;
                b.U8(3).U8(es).U16(0).U8(0);
                b.U8(4).U8(dec).U8(0x40).U8(0x15).U8(0).U16(0x1800).U32(bitrate).U32(bitrate);
                b.U8(5).U8(dsi).Bytes(config);
                b.U8(6).U8(1).U8(2);
            });
        });
        return b.ToArray();
    }
}
