using System.Buffers.Binary;
using Encore.Core;
using Microsoft.Win32.SafeHandles;

namespace Encore.Media;

/// <summary>Quick facts about a clip, for the list. Keys: it has the keyboard and mouse with it, for this corner.</summary>
public sealed record ClipInfo(double Seconds, int Width, int Height, double Fps, DateTime Created, string[] Sound, Corner? Keys = null);

/// <summary>An MP4 file opened for reading: its tracks, and where every frame and piece of sound is.</summary>
public sealed class Mp4Reader : IDisposable
{
    public SafeFileHandle File { get; }
    public long Length { get; }
    public List<Track> Tracks { get; } = [];
    public DateTime Created { get; private set; }
    /// <summary>For a recording that was cut off: where the last complete piece ends.</summary>
    public long GoodUntil { get; private set; }
    public bool Fragmented { get; private set; }
    /// <summary>What was pressed during the clip, for the overlay. Null if it has none.</summary>
    public KeyTrack? Keys { get; private set; }

    readonly List<uint> ids = [];
    readonly bool samples;

    public static ClipInfo Info(string path)
    {
        using var r = new Mp4Reader(path, false);
        var v = r.Tracks.FirstOrDefault(t => t.Video);
        double seconds = r.Tracks.Count == 0 ? 0 : r.Tracks.Max(t => t.Seconds);
        double fps = v is { Table.Durations.List: { Count: > 0 } d } ? (double)v.Timescale / d.MaxBy(x => x.Count).Value : 0;
        return new ClipInfo(seconds, v?.Width ?? 0, v?.Height ?? 0, fps, r.Created, [.. r.Tracks.Where(t => !t.Video).Select(t => t.Name)], r.Keys?.Corner);
    }

    /// <summary>withSamples: also find every single sample, which takes a moment for a long recording.</summary>
    public Mp4Reader(string path, bool withSamples = true)
    {
        samples = withSamples;
        File = System.IO.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            Length = RandomAccess.GetLength(File);
            Scan();
        }
        catch { File.Dispose(); throw; }
    }

    byte[] Read(long at, long n)
    {
        if (n is < 0 or > 1 << 30 || at + n > Length) throw new InvalidDataException("The clip's index is damaged");
        var b = new byte[n];
        for (int got = 0; got < n;)
        {
            int k = RandomAccess.Read(File, b.AsSpan(got), at + got);
            if (k <= 0) throw new EndOfStreamException();
            got += k;
        }
        return b;
    }

    static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b[at..]);
    static long U64(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt64BigEndian(b[at..]);
    static int U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b[at..]);
    static string Tag(ReadOnlySpan<byte> b, int at) => string.Create(4, (b[at], b[at + 1], b[at + 2], b[at + 3]), (s, v) => { s[0] = (char)v.Item1; s[1] = (char)v.Item2; s[2] = (char)v.Item3; s[3] = (char)v.Item4; });

    void Scan()
    {
        long at = 0;
        byte[]? moov = null, moof = null;
        long moofAt = 0;
        while (at + 8 <= Length)
        {
            var h = Read(at, Math.Min(16, Length - at));
            long size = U32(h, 0);
            var type = Tag(h, 4);
            if (size == 1 && h.Length == 16) size = U64(h, 8);
            else if (size == 0) size = Length - at;
            if (size < 8 || at + size > Length) break;   // cut off here
            if (type == "moov") { moov = Read(at + 8, size - 8); if (Tracks.Count == 0) Movie(moov); GoodUntil = at + size; }
            else if (type == "moof") { moof = Read(at + 8, size - 8); moofAt = at; Fragmented = true; }
            else if (type == "mdat" && moof != null) { Fragment(moof, moofAt); moof = null; GoodUntil = at + size; }
            else if (type == KeyTrack.Box && size < 1 << 20) Overlay(Read(at + 8, size - 8));   // a recording that was cut off has them bit by bit
            at += size;
        }
        if (moov == null) throw new InvalidDataException("Not a finished MP4 file");
    }

    /// <summary>
    /// Finds out which sound tracks have nothing on them at all. A track with sound gives itself away after a few packets,
    /// an empty one has to be read to its end. If that takes too long, nothing is claimed about it.
    /// </summary>
    public void Listen(int milliseconds = 1000)
    {
        long until = Environment.TickCount64 + milliseconds;
        var b = new byte[16 << 10];
        foreach (var t in Tracks) if (!t.Video && t.Heard == null && Edit.AacDecoder.Works(t)) t.Heard = HasSound(t, b, until);
    }

    bool? HasSound(Track t, byte[] b, long until)
    {
        long from = 0; int filled = 0;
        foreach (var (at, size) in Packets(t))
        {
            if (size < 3) return null;
            if (at < from || at + 3 > from + filled)
            {
                if (Environment.TickCount64 > until) return null;
                from = at; filled = RandomAccess.Read(File, b, at);
                if (filled < 3) return null;
            }
            if (!Audio.AacEncoder.Empty(b.AsSpan((int)(at - from), 3))) return true;
        }
        return false;
    }

    static IEnumerable<(long At, int Size)> Packets(Track t)
    {
        if (t.Samples.Count > 0) { foreach (var s in t.Samples) yield return (s.Offset, s.Size); yield break; }
        int i = 0;
        foreach (var (start, count) in t.Table.Chunks)
        {
            long at = start;
            for (int n = 0; n < count && i < t.Table.Count; n++, i++) { yield return (at, t.Table.Sizes[i]); at += t.Table.Sizes[i]; }
        }
    }

    delegate void Visit(string type, int from, int to);

    static void Each(byte[] b, int from, int to, Visit use)
    {
        while (from + 8 <= to)
        {
            long size = U32(b, from);
            int head = 8;
            if (size == 1 && from + 16 <= to) { size = U64(b, from + 8); head = 16; }
            else if (size == 0) size = to - from;
            if (size < head || from + size > to) return;
            use(Tag(b, from + 4), from + head, (int)(from + size));
            from += (int)size;
        }
    }

    void Movie(byte[] b) => Each(b, 0, b.Length, (type, from, to) =>
    {
        if (type == "mvhd")
        {
            long s = b[from] == 1 ? U64(b, from + 4) : U32(b, from + 4);
            if (s > 0 && s < 1L << 34) Created = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s).ToLocalTime();
            movieScale = U32(b, from + (b[from] == 1 ? 20 : 12));
        }
        else if (type == "trak") TrackBox(b, from, to);
        else if (type == "udta") Each(b, from, to, (name, f, e) => { if (name == KeyTrack.Box) Overlay(b.AsSpan(f, e - f)); });
    });

    void Overlay(ReadOnlySpan<byte> b)
    {
        var k = Keys ?? new();
        if (k.Read(b) && k.Changes.Count > 0) Keys = k;
    }

    uint movieScale = 1000;

    void TrackBox(byte[] b, int from, int to)
    {
        var t = new Track();
        uint id = 0;
        long editLength = 0;
        string handler = "", handlerName = "";
        (int From, int To) stts = default, ctts = default, stss = default, stsc = default, stsz = default, stco = default, co64 = default;
        void Look(string type, int f, int e)
        {
            switch (type)
            {
                case "mdia" or "minf" or "stbl" or "edts": Each(b, f, e, Look); break;
                case "udta": Each(b, f, e, (n, x, y) => { if (n == "name" && y - x is > 0 and < 200) t.Name = System.Text.Encoding.UTF8.GetString(b, x, y - x).Trim('\0'); }); break;
                case "tkhd":
                    id = U32(b, f + (b[f] == 1 ? 20 : 12));
                    t.Width = (int)(U32(b, e - 8) >> 16); t.Height = (int)(U32(b, e - 4) >> 16);
                    break;
                case "elst":
                    int n = (int)U32(b, f + 4), v = b[f];
                    for (int i = 0, p = f + 8; i < n; i++, p += v == 1 ? 20 : 12)
                    {
                        long len = v == 1 ? U64(b, p) : U32(b, p), start = v == 1 ? U64(b, p + 8) : (int)U32(b, p + 4);
                        if (start < 0) continue;   // an empty stretch before the track begins
                        t.Skip = start; editLength = len;
                        break;
                    }
                    break;
                case "mdhd":
                    t.Timescale = U32(b, f + (b[f] == 1 ? 20 : 12));
                    int lang = U16(b, f + (b[f] == 1 ? 32 : 20));
                    t.Language = new string([(char)((lang >> 10 & 31) + 0x60), (char)((lang >> 5 & 31) + 0x60), (char)((lang & 31) + 0x60)]);
                    break;
                case "hdlr" when handler == "": handler = Tag(b, f + 8); handlerName = System.Text.Encoding.UTF8.GetString(b, f + 24, Math.Max(0, e - f - 24)).Trim('\0'); break;
                case "stsd":
                    int size = (int)U32(b, f + 8);
                    if (U32(b, f + 4) >= 1 && f + 8 + size <= e) t.Entry = b.AsSpan(f + 8, size).ToArray();
                    break;
                case "stts": stts = (f, e); break;
                case "ctts": ctts = (f, e); break;
                case "stss": stss = (f, e); break;
                case "stsc": stsc = (f, e); break;
                case "stsz": stsz = (f, e); break;
                case "stco": stco = (f, e); break;
                case "co64": co64 = (f, e); break;
            }
        }
        Each(b, from, to, Look);
        if (handler is not ("vide" or "soun") || t.Timescale == 0 || t.Entry.Length == 0) return;
        t.Video = handler == "vide";
        if (t.Name == "") t.Name = handlerName;
        if (!t.Video) t.Width = t.Height = 0;
        // The size of the picture itself. The one of the track is how big it should look, and that's something else if the pixels aren't square.
        if (t.Video && t.Entry.Length > 36 && U16(t.Entry, 32) is > 0 and var w && U16(t.Entry, 34) is > 0 and var h) (t.Width, t.Height) = (w, h);

        if (samples && stsz.To > 0) Samples(b, t, stts, ctts, stss, stsc, stsz, stco, co64);
        else if (stts.To > 0)
            for (int i = 0, p = stts.From + 8; i < U32(b, stts.From + 4); i++, p += 8) { t.Table.Durations.List.Add(((int)U32(b, p), (int)U32(b, p + 4))); t.Table.Duration += (long)U32(b, p) * U32(b, p + 4); }

        long full = t.Table.Duration - t.Skip, edit = editLength * t.Timescale / Math.Max(1, movieScale);
        if (edit > 0 && Math.Abs(edit - full) > t.Timescale / 100) t.Length = edit;
        ids.Add(id);
        Tracks.Add(t);
    }

    void Samples(byte[] b, Track t, (int From, int To) stts, (int From, int To) ctts, (int From, int To) stss, (int From, int To) stsc, (int From, int To) stsz, (int From, int To) stco, (int From, int To) co64)
    {
        int fixedSize = (int)U32(b, stsz.From + 4), count = (int)U32(b, stsz.From + 8);
        var keys = new HashSet<int>();
        if (stss.To > 0) for (int i = 0; i < U32(b, stss.From + 4); i++) keys.Add((int)U32(b, stss.From + 8 + i * 4) - 1);
        var durations = new RunReader(b, stts);
        var shifts = new RunReader(b, ctts);
        bool big = co64.To > 0;
        var (cf, _) = big ? co64 : stco;
        int chunks = (int)U32(b, cf + 4), runs = (int)U32(b, stsc.From + 4), run = 0, s = 0;
        for (int c = 0; c < chunks && s < count; c++)
        {
            while (run + 1 < runs && U32(b, stsc.From + 8 + (run + 1) * 12) <= c + 1) run++;
            int per = (int)U32(b, stsc.From + 8 + run * 12 + 4);
            long at = big ? U64(b, cf + 8 + c * 8) : U32(b, cf + 8 + c * 4);
            for (int i = 0; i < per && s < count; i++, s++)
            {
                int size = fixedSize > 0 ? fixedSize : (int)U32(b, stsz.From + 12 + s * 4);
                t.Add(new Sample { Where = File, Offset = at, Size = size, Duration = durations.Next(), Shift = shifts.Next(), Key = stss.To == 0 || keys.Contains(s) });
                at += size;
            }
        }
    }

    struct RunReader(byte[] b, (int From, int To) box)
    {
        int left, value, next = box.From + 8;
        public int Next()
        {
            if (box.To == 0) return 0;
            while (left == 0 && next + 8 <= box.To) { left = (int)U32(b, next); value = (int)U32(b, next + 4); next += 8; }
            left--;
            return value;
        }
    }

    /// <summary>One piece of a recording that was still being written.</summary>
    void Fragment(byte[] b, long moofAt) => Each(b, 0, b.Length, (type, from, to) =>
    {
        if (type != "traf") return;
        Track? t = null;
        Each(b, from, to, (n, f, e) =>
        {
            if (n == "tfhd") { int i = ids.IndexOf(U32(b, f + 4)); t = i < 0 ? null : Tracks[i]; }
            else if (n == "trun" && t != null)
            {
                int flags = (int)(U32(b, f) & 0xFFFFFF), count = (int)U32(b, f + 4), p = f + 8;
                long at = moofAt;
                if ((flags & 1) != 0) { at += (int)U32(b, p); p += 4; }
                if ((flags & 4) != 0) p += 4;
                t.Table.Chunks.Add((at, count));
                for (int i = 0; i < count; i++)
                {
                    int duration = 0, size = 0; uint flag = 0;
                    if ((flags & 0x100) != 0) { duration = (int)U32(b, p); p += 4; }
                    if ((flags & 0x200) != 0) { size = (int)U32(b, p); p += 4; }
                    if ((flags & 0x400) != 0) { flag = U32(b, p); p += 4; }
                    if ((flags & 0x800) != 0) p += 4;
                    bool key = (flag & 0x10000) == 0;
                    if (samples) t.Add(new Sample { Where = File, Offset = at, Size = size, Duration = duration, Key = key });
                    else t.Table.Add(size, duration, 0, key);
                    at += size;
                }
            }
        });
    });

    public void Dispose() => File.Dispose();
}
