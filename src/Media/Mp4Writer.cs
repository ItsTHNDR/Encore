using System.Runtime.InteropServices;
using Encore.Core;
using Microsoft.Win32.SafeHandles;

namespace Encore.Media;

/// <summary>Writes finished MP4 files: the index first, then video and sound in half-second turns, so any player can start right away.</summary>
public static unsafe class Mp4Writer
{
    const int MovieScale = 1000;

    /// <summary>Writes to a temporary name next to path and renames it at the end, so a half-written file never shows up as a clip.</summary>
    public static void Write(string path, List<Track> tracks, DateTime created, Action<double>? progress = null, CancellationToken cancel = default, KeyTrack? keys = null)
    {
        var tmp = path + ".part";
        try
        {
            var order = Interleave(tracks);
            long media = 0;
            foreach (var t in tracks) foreach (var s in t.Samples) media += s.Size;
            bool big = media > 0xF000_0000L;
            Place(tracks, order, 0);
            int size = Header(tracks, created, big, keys).Length;   // only the number of pieces matters for this, not where they are
            Place(tracks, order, size + 16);
            var head = Header(tracks, created, big, keys);

            using var f = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, head.Length + 16 + media);
            RandomAccess.Write(f, head, 0);
            var mdat = new Boxes();
            mdat.U32(1).Tag("mdat").U64(media + 16);
            RandomAccess.Write(f, mdat.Written, head.Length);

            using var o = new Out(f, head.Length + 16);
            long done = 0;
            foreach (var (t, first, count) in order)
            {
                cancel.ThrowIfCancellationRequested();
                var samples = CollectionsMarshal.AsSpan(tracks[t].Samples);
                for (int i = first; i < first + count; i++) { o.Copy(samples[i]); done += samples[i].Size; }
                progress?.Invoke(media == 0 ? 1 : (double)done / media);
            }
            o.Flush();
        }
        catch { try { File.Delete(tmp); } catch (IOException) { } throw; }
        File.Move(tmp, path, false);
    }

    /// <summary>Gathers small pieces and writes them 1 MB at a time.</summary>
    internal sealed class Out(SafeFileHandle file, long at) : IDisposable
    {
        const int Size = 1 << 20;
        readonly byte* buf = (byte*)NativeMemory.Alloc(Size);
        int used;
        public long Position => at + used;

        public void Copy(in Sample s)
        {
            switch (s.Where)
            {
                case Block b: sizeNow = s.Size; b.Read((int)s.Offset, s.Size, fromBlock ??= p => Write((byte*)p, sizeNow)); break;
                case byte[] a: fixed (byte* p = a) Write(p + s.Offset, s.Size); break;
                case SafeFileHandle h: FromFile(h, s.Offset, s.Size); break;
                default: throw new InvalidOperationException("Sample without data");
            }
        }

        int sizeNow;
        Action<nint>? fromBlock;

        public void Write(byte* p, int n)
        {
            while (n > 0)
            {
                if (used == 0 && n >= Size) { RandomAccess.Write(file, new ReadOnlySpan<byte>(p, n), at); at += n; return; }
                int k = Math.Min(n, Size - used);
                Buffer.MemoryCopy(p, buf + used, k, k);
                used += k; p += k; n -= k;
                if (used == Size) Flush();
            }
        }

        void FromFile(SafeFileHandle h, long from, int n)
        {
            while (n > 0)
            {
                if (used == Size) Flush();
                int k = RandomAccess.Read(h, new Span<byte>(buf + used, Math.Min(n, Size - used)), from);
                if (k <= 0) throw new EndOfStreamException("The clip is cut short");
                used += k; from += k; n -= k;
            }
        }

        public void Flush()
        {
            if (used == 0) return;
            RandomAccess.Write(file, new ReadOnlySpan<byte>(buf, used), at);
            at += used; used = 0;
        }

        public void Dispose() => NativeMemory.Free(buf);
    }

    /// <summary>Which samples go where: half a second of each track in turn.</summary>
    static List<(int Track, int First, int Count)> Interleave(List<Track> tracks)
    {
        var order = new List<(int, int, int)>();
        var next = new int[tracks.Count];
        var time = new long[tracks.Count];
        for (double until = 0.5; ; until += 0.5)
        {
            bool left = false;
            for (int t = 0; t < tracks.Count; t++)
            {
                var s = CollectionsMarshal.AsSpan(tracks[t].Samples);
                int first = next[t];
                long limit = (long)(until * tracks[t].Timescale) + (tracks[t].Video ? 0 : tracks[t].Skip);
                while (next[t] < s.Length && time[t] < limit) time[t] += s[next[t]++].Duration;
                if (next[t] > first) order.Add((t, first, next[t] - first));
                left |= next[t] < s.Length;
            }
            if (!left) return order;
        }
    }

    static void Place(List<Track> tracks, List<(int Track, int First, int Count)> order, long at)
    {
        foreach (var t in tracks) t.Table.Chunks.Clear();
        foreach (var (t, first, count) in order)
        {
            tracks[t].Table.Chunks.Add((at, count));
            var s = CollectionsMarshal.AsSpan(tracks[t].Samples);
            for (int i = first; i < first + count; i++) at += s[i].Size;
        }
    }

    static byte[] Header(List<Track> tracks, DateTime created, bool big, KeyTrack? keys)
    {
        var b = new Boxes();
        FileType(b, tracks);
        Movie(b, tracks, created, big, keys);
        return b.ToArray();
    }

    internal static void FileType(Boxes b, List<Track> tracks) =>
        b.Box("ftyp", () => b.Tag("isom").U32(0x200).Tag("isom").Tag("iso2").Tag(tracks.Any(t => t.Video && t.Entry.AsSpan(4, 4).SequenceEqual("hvc1"u8)) ? "hvc1" : "avc1").Tag("mp41"));

    /// <summary>The index of a finished file.</summary>
    public static void Movie(Boxes b, List<Track> tracks, DateTime created, bool big, KeyTrack? keys = null)
    {
        long stamp = Stamp(created);
        long longest = Math.Max(0, (long)(tracks.Max(t => t.Seconds) * MovieScale));
        b.Box("moov", () =>
        {
            MovieHeader(b, stamp, longest, tracks.Count + 1);
            bool firstSound = true;
            for (int i = 0; i < tracks.Count; i++)
            {
                var t = tracks[i];
                bool on = t.Video || firstSound;
                if (!t.Video) firstSound = false;
                TrackBox(b, t, i + 1, on, stamp, () => Index(b, t, big), edit: true);
            }
            b.Box("udta", () =>
            {
                b.Full("meta", 0, 0, () =>
                {
                    b.Full("hdlr", 0, 0, () => b.U32(0).Tag("mdir").Tag("appl").Zero(9));
                    b.Box("ilst", () => b.Box("\u00a9too", () => b.Box("data", () => b.U32(1).U32(0).Text("Encore"))));
                });
                if (keys != null) b.Box(KeyTrack.Box, () => b.Bytes(keys.ToBytes()));
            });
        });
    }

    static long Stamp(DateTime t) => (long)(t.ToUniversalTime() - new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    internal static void MovieHeader(Boxes b, long stamp, long duration, int nextId) =>
        b.Full("mvhd", 1, 0, () => { b.U64(stamp).U64(stamp).U32(MovieScale).U64(duration).U32(0x10000).U16(0x100).Zero(10); Matrix(b); b.Zero(24).U32(nextId); });

    static void Matrix(Boxes b) => b.U32(0x10000).Zero(12).U32(0x10000).Zero(12).U32(0x40000000);

    internal static void TrackBox(Boxes b, Track t, int id, bool on, long stamp, Action index, bool edit)
    {
        long duration = edit ? Math.Max(0, (long)(t.Seconds * MovieScale)) : 0;
        b.Box("trak", () =>
        {
            b.Full("tkhd", 1, on ? 7 : 6, () =>
            {
                b.U64(stamp).U64(stamp).U32(id).U32(0).U64(duration).Zero(8).U16(0).U16(t.Video ? 0 : 1).U16(t.Video ? 0 : 0x100).U16(0);
                Matrix(b);
                b.U32((long)t.Width << 16).U32((long)t.Height << 16);
            });
            if (edit) b.Box("edts", () => b.Full("elst", 1, 0, () => b.U32(1).U64(duration).U64(t.Skip).U16(1).U16(0)));
            b.Box("mdia", () =>
            {
                int lang = t.Language.Length == 3 ? t.Language.Aggregate(0, (a, c) => a << 5 | (c - 0x60) & 31) : 0x55C4;
                b.Full("mdhd", 1, 0, () => b.U64(stamp).U64(stamp).U32(t.Timescale).U64(edit ? t.Duration : 0).U16(lang).U16(0));
                b.Full("hdlr", 0, 0, () => b.U32(0).Tag(t.Video ? "vide" : "soun").Zero(12).Text(t.Name).U8(0));
                b.Box("minf", () =>
                {
                    if (t.Video) b.Full("vmhd", 0, 1, () => b.Zero(8)); else b.Full("smhd", 0, 0, () => b.Zero(4));
                    b.Box("dinf", () => b.Full("dref", 0, 0, () => { b.U32(1); b.Full("url ", 0, 1, () => { }); }));
                    b.Box("stbl", () => { b.Full("stsd", 0, 0, () => b.U32(1).Bytes(t.Entry)); index(); });
                });
            });
            if (!t.Video) b.Box("udta", () => b.Box("name", () => b.Text(t.Name)));
        });
    }

    static void Index(Boxes b, Track t, bool big)
    {
        var x = t.Table;
        b.Full("stts", 0, 0, () => List(b, x.Durations));
        if (x.Shifts.List.Any(r => r.Value != 0)) b.Full("ctts", 1, 0, () => List(b, x.Shifts));
        if (t.Video && !x.AllKeys) b.Full("stss", 0, 0, () => { b.U32(x.Keys.Count); foreach (var k in x.Keys) b.U32(k + 1); });
        b.Full("stsc", 0, 0, () =>
        {
            var runs = new List<(int Chunk, int Count)>();
            for (int i = 0; i < x.Chunks.Count; i++) if (runs.Count == 0 || runs[^1].Count != x.Chunks[i].Count) runs.Add((i + 1, x.Chunks[i].Count));
            b.U32(runs.Count);
            foreach (var (c, n) in runs) b.U32(c).U32(n).U32(1);
        });
        b.Full("stsz", 0, 0, () => { b.U32(0).U32(x.Count); foreach (var n in x.Sizes) b.U32(n); });
        b.Full(big ? "co64" : "stco", 0, 0, () => { b.U32(x.Chunks.Count); foreach (var c in x.Chunks) if (big) b.U64(c.Offset); else b.U32(c.Offset); });
    }

    static void List(Boxes b, Runs r)
    {
        b.U32(r.List.Count);
        foreach (var (n, v) in r.List) b.U32(n).U32(v);
    }
}
