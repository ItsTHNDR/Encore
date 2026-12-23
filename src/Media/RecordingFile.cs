using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Encore.Audio;
using Encore.Core;
using Encore.Engine;
using Microsoft.Win32.SafeHandles;

namespace Encore.Media;

/// <summary>
/// A recording being written. While it runs, the file is a chain of one-second pieces that each stand on their own, so
/// a crash or power cut loses a second at most. When it's done, the pieces are covered by one normal index at the end.
/// </summary>
public sealed unsafe class RecordingFile : IDisposable
{
    /// <summary>Added to the name until the recording is done.</summary>
    public const string Unfinished = ".recording";
    /// <summary>Recording stops by itself when the drive has less room than this.</summary>
    public const long MinimumFree = 1L << 30;

    readonly string path;
    readonly int[] soundTracks;
    readonly VideoFormat format;
    readonly DateTime created = DateTime.Now;
    readonly BlockingCollection<(Packet Packet, byte[]? Sound)> queue = [];
    readonly Thread writer;
    readonly object gate = new();

    SafeFileHandle? file;
    long end;
    int number = 1;
    Track video = null!;
    readonly List<Track> tracks = [];
    readonly KeyLog? log;
    readonly KeyTrack keys = new();
    long keysUntil = long.MinValue;
    readonly List<SoundLine> lines = [];
    readonly List<(long From, long To, long At)> pieces = [];
    int[] pieceOf = [];
    long lastFlush = Clock.Now;
    Packet held;            // the newest frame waits for the next one, which tells how long it lasts
    bool holding;
    long videoAt;           // where the next frame goes on the file's timeline
    long soundUntil = long.MinValue;
    // Sound whose place isn't known yet. After a pause or a hiccup that depends on when the picture is back.
    readonly Queue<(int Line, long Time, byte[] Data)> waiting = [];

    // The second being collected
    sealed class Part { public readonly List<(Packet P, byte[]? Sound, int Size, int Duration, bool Key)> Items = []; public long Start; public int Bytes; }
    Part[] parts = [];

    long pausedAt = long.MaxValue, resumedAt = long.MaxValue, stopAt = long.MaxValue;
    bool waitingForKey = true;

    public string Path => path;
    public VideoFormat Format => format;
    public Exception? Failed { get; private set; }
    /// <summary>The drive is nearly full: finish now, while there's room for the index.</summary>
    public bool OutOfSpace { get; private set; }
    /// <summary>Length so far, in 100 ns units.</summary>
    public long Duration => Interlocked.Read(ref videoAt);
    public long Bytes => Interlocked.Read(ref end);

    /// <summary>pressed: what the overlay will show, if there is one. corner: where.</summary>
    public RecordingFile(string target, VideoFormat f, int[] sound, KeyLog? pressed = null, Corner corner = default)
    {
        path = target; format = f; soundTracks = sound; log = pressed; keys.Corner = corner;
        writer = new Thread(Run) { IsBackground = true, Name = "Recording", Priority = ThreadPriority.AboveNormal };
        writer.Start();
    }

    /// <summary>Hands over a frame. Takes its own reference to the memory, so it's never copied.</summary>
    public void Video(in Packet p)
    {
        lock (gate)
        {
            if (p.Time >= stopAt || (p.Time >= pausedAt && p.Time < resumedAt)) return;
            if (pausedAt != long.MaxValue && p.Time >= resumedAt) { waitingForKey = true; pausedAt = resumedAt = long.MaxValue; }
            if (waitingForKey) { if (!p.Key) return; waitingForKey = false; }
            if (queue.IsAddingCompleted) return;
        }
        p.Block.AddRef();
        queue.Add((p, null));
    }

    public void Sound(int track, long time, byte[] data)
    {
        lock (gate) if (time > stopAt || (time >= pausedAt && time < resumedAt)) { Volatile.Write(ref soundUntil, Math.Max(soundUntil, time)); return; }
        if (!queue.IsAddingCompleted) try { queue.Add((new Packet(null!, 0, data.Length, time, track, true, null), data)); } catch (InvalidOperationException) { }
    }

    public void Pause(long time) { lock (gate) { pausedAt = time; resumedAt = long.MaxValue; } }
    /// <summary>The caller also asks the camera for a full picture, since video can only continue from one.</summary>
    public void Resume(long time) { lock (gate) { resumedAt = time; pauses.Add((pausedAt, time)); } }

    /// <summary>Nothing from this moment on belongs in here.</summary>
    public void EndAt(long time) { lock (gate) stopAt = Math.Min(stopAt, time); }

    void Run()
    {
        try
        {
            foreach (var (p, sound) in queue.GetConsumingEnumerable())
            {
                if (Failed != null) { if (sound == null) p.Block.Release(); continue; }
                try
                {
                    if (sound == null) AddVideo(p); else AddSound(p, sound);
                    if (file != null && Clock.Now - lastFlush > 2 * Clock.Second) Flush();   // paused: don't leave the last bit in memory
                }
                catch (Exception e) { Failed = e; Log.Error("Recording", e); }
            }
        }
        finally { if (!finishing) Drop(); }
    }

    volatile bool finishing;

    void Drop() { if (holding) { held.Block.Release(); holding = false; } }

    void Open(long start)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        file = File.OpenHandle(path + Unfinished, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        video = Track.ForVideo(format);
        tracks.Add(video);
        foreach (int t in soundTracks) { var l = new SoundLine(AudioEngine.Names[t], start); lines.Add(l); tracks.Add(l.Track); }
        parts = [.. tracks.Select(_ => new Part())];
        pieceOf = new int[soundTracks.Length];

        var b = new Boxes();
        Mp4Writer.FileType(b, tracks);
        b.U32(16).Tag("free").Zero(8);   // turns into the start of one big data box at the end
        b.Box("moov", () =>
        {
            Mp4Writer.MovieHeader(b, 0, 0, tracks.Count + 1);
            for (int i = 0; i < tracks.Count; i++)
                Mp4Writer.TrackBox(b, tracks[i], i + 1, i < 2, 0, () =>
                {
                    b.Full("stts", 0, 0, () => b.U32(0)); b.Full("stsc", 0, 0, () => b.U32(0));
                    b.Full("stsz", 0, 0, () => b.U32(0).U32(0)); b.Full("stco", 0, 0, () => b.U32(0));
                }, edit: true);
            b.Box("mvex", () => { for (int i = 0; i < tracks.Count; i++) b.Full("trex", 0, 0, () => b.U32(i + 1).U32(1).U32(0).U32(0).U32(0)); });
        });
        RandomAccess.Write(file, b.Written, 0);
        Interlocked.Exchange(ref end, b.Length);
    }

    long OneFrame => Clock.Second / format.Fps;

    void AddVideo(in Packet p)
    {
        if (file == null) { Open(p.Time); pieces.Add((p.Time, long.MaxValue, 0)); }
        if (holding)
        {
            long gap = p.Time - held.Time;
            bool cut = p.Key && (PausedBetween(held.Time, p.Time) || ClipBuilder.Slept(gap, Heard(held.Time, p.Time)));
            long step = cut ? 1 : Math.Max(1, (gap * format.Fps + Clock.Second / 2) / Clock.Second);
            Settle((int)step);
            if (cut)
            {
                pieces[^1] = pieces[^1] with { To = held.Time + OneFrame };
                pieces.Add((p.Time, long.MaxValue, videoAt));
            }
        }
        held = p; holding = true;
        Place(p.Time);
        if (parts[0].Items.Count >= format.Fps) Flush();
    }

    readonly List<(long From, long To)> pauses = [];
    /// <summary>A pause is cut out of the video no matter how short it was.</summary>
    bool PausedBetween(long a, long b) { lock (gate) return pauses.Any(x => x.From > a - OneFrame && x.To <= b + OneFrame); }

    /// <summary>The held frame's length is known now: it can go in.</summary>
    void Settle(int frames)
    {
        parts[0].Items.Add((held, null, held.Size, frames * 1000, held.Key));
        parts[0].Bytes += held.Size;
        Interlocked.Add(ref videoAt, frames * Clock.Second / format.Fps);
        holding = false;
    }

    void AddSound(in Packet p, byte[] data)
    {
        int i = Array.IndexOf(soundTracks, p.Track);
        if (i >= 0) waiting.Enqueue((i, p.Time, data));
        if (file != null) Place(held.Time);
        else if (waiting.Count > 1000) waiting.Dequeue();   // no picture yet, so nothing it could go with
        Volatile.Write(ref soundUntil, Math.Max(soundUntil, p.Time));
    }

    /// <summary>How much sound there is from a stretch of time that's still waiting for the picture.</summary>
    long Heard(long from, long to) => waiting.Count(s => s.Line == 0 && s.Time >= from && s.Time < to) * Clock.FromSamples(AacEncoder.Frame);

    /// <summary>The picture is known up to this moment, so sound from before it can go in.</summary>
    void Place(long until)
    {
        long half = Clock.FromSamples(AacEncoder.Frame / 2), whole = Clock.FromSamples(AacEncoder.Frame);
        while (waiting.TryPeek(out var s) && s.Time < until)
        {
            waiting.Dequeue();
            ref int k = ref pieceOf[s.Line];
            while (k < pieces.Count - 1 && s.Time + half >= pieces[k].To) k++;
            var piece = pieces[k];
            if (s.Time + whole <= piece.From || s.Time >= piece.To) continue;
            int gap = lines[s.Line].Fit(s.Time, piece.From, piece.At);
            if (gap < 0) continue;
            for (int j = 0; j < gap; j++) Put(s.Line, AacEncoder.Silence);
            Put(s.Line, s.Data);
        }
    }

    void Put(int line, byte[] data)
    {
        var part = parts[line + 1];
        part.Items.Add((default, data, data.Length, AacEncoder.Frame, true));
        part.Bytes += data.Length;
        lines[line].Hear(data);
        lines[line].Track.Table.Add(data.Length, AacEncoder.Frame);
    }

    /// <summary>Writes the collected second: a small index of its own, then the data.</summary>
    void Flush()
    {
        lastFlush = Clock.Now;
        if (parts.All(p => p.Items.Count == 0)) return;
        var b = new Boxes();
        AddKeys(b);
        var offsets = new int[parts.Length];
        int moof = b.Length;
        b.Box("moof", () =>
        {
            b.Full("mfhd", 0, 0, () => b.U32(number++));
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.Items.Count == 0) continue;
                b.Box("traf", () =>
                {
                    b.Full("tfhd", 0, 0x20000, () => b.U32(i + 1));
                    b.Full("tfdt", 1, 0, () => b.U64(part.Start));
                    b.Full("trun", 0, 0x701, () =>
                    {
                        b.U32(part.Items.Count);
                        offsets[i] = b.Length;
                        b.U32(0);
                        foreach (var x in part.Items) b.U32(x.Duration).U32(x.Size).U32(x.Key ? 0x02000000 : 0x01010000);
                    });
                });
            }
        });
        int total = parts.Sum(p => p.Bytes);
        b.U32(total + 8).Tag("mdat");
        long at = end + b.Length;
        int rel = b.Length - moof;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Items.Count == 0) continue;
            b.Patch32(offsets[i], rel);
            tracks[i].Table.Chunks.Add((at, parts[i].Items.Count));
            rel += parts[i].Bytes; at += parts[i].Bytes;
        }

        using (var o = new Mp4Writer.Out(file!, end))
        {
            fixed (byte* p = b.Written) o.Write(p, b.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                foreach (var x in part.Items)
                {
                    if (x.Sound != null) { o.Copy(new Sample { Where = x.Sound, Size = x.Size }); part.Start += x.Duration; continue; }
                    o.Copy(new Sample { Where = x.P.Block, Offset = x.P.Offset, Size = x.Size });
                    x.P.Block.Release();
                    video.Table.Add(x.Size, x.Duration, 0, x.Key);
                    part.Start += x.Duration;
                }
                part.Items.Clear(); part.Bytes = 0;
            }
            o.Flush();
            Interlocked.Exchange(ref end, o.Position);
        }
        if (number % 5 == 0 && Free(path) is { } free && free < MinimumFree) OutOfSpace = true;
    }

    /// <summary>What was pressed since the last piece, up to the newest frame.</summary>
    void AddKeys(Boxes b)
    {
        if (log == null) return;
        int had = keys.Changes.Count;
        long until = holding ? held.Time : pieces[^1].To;
        if (until <= keysUntil) return;
        log.Fill(keys, pieces, keysUntil, until);
        keysUntil = until;
        if (keys.Changes.Count > had) b.Box(KeyTrack.Box, () => b.Bytes(keys.ToBytes(had)));
    }

    public static long? Free(string path)
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Ends the recording at this moment and turns it into a normal file. Waits a moment for the last bit of sound.
    /// Returns the finished file's path, or null if nothing was recorded.
    /// </summary>
    public string? Finish(long time)
    {
        lock (gate) { stopAt = Math.Min(stopAt, time); time = Math.Min(stopAt, pausedAt); }
        for (int i = 0; i < 100 && Volatile.Read(ref soundUntil) < time && Failed == null && soundTracks.Length > 0; i++) Thread.Sleep(20);
        finishing = true;
        queue.CompleteAdding();
        writer.Join();
        if (file == null) return null;
        try
        {
            if (Failed == null)
            {
                if (holding)
                {
                    // If the picture stopped before the sound did, the last frame stays until the end
                    long left = time - held.Time;
                    int frames = left <= 0 || ClipBuilder.Slept(left, Heard(held.Time, time)) ? 1 : (int)Math.Max(1, (left * format.Fps + Clock.Second / 2) / Clock.Second);
                    pieces[^1] = pieces[^1] with { To = held.Time + frames * OneFrame };
                    Settle(frames);
                    Place(long.MaxValue);
                }
                for (int i = 0; i < lines.Count; i++) for (int n = lines[i].Needed(videoAt) - lines[i].Track.Table.Count; n > 0; n--) Put(i, AacEncoder.Silence);
                Flush();
            }
            Seal(file, end, tracks, created, keys);
        }
        finally
        {
            Drop();
            foreach (var p in parts) { foreach (var x in p.Items) if (x.Sound == null) x.P.Block.Release(); p.Items.Clear(); }
            file.Dispose();
        }
        File.Move(path + Unfinished, path, false);
        return path;
    }

    /// <summary>Writes the normal index at the end and hides the one-second pieces inside one big data box.</summary>
    static void Seal(SafeFileHandle f, long end, List<Track> tracks, DateTime created, KeyTrack? keys)
    {
        tracks.RemoveAll(t => t.Unused);
        RandomAccess.SetLength(f, end);
        var start = new Boxes();
        Mp4Writer.FileType(start, tracks);
        var b = new Boxes();
        Mp4Writer.Movie(b, tracks, created, end > 0xF000_0000L, keys is { Changes.Count: > 0 } ? keys : null);
        RandomAccess.Write(f, b.Written, end);
        RandomAccess.FlushToDisk(f);
        var big = new Boxes();
        big.U32(1).Tag("mdat").U64(end - start.Length);
        RandomAccess.Write(f, big.Written, start.Length);
    }

    /// <summary>Finishes a recording that was cut off by a crash or power loss. Returns the clip's path, or null if there's nothing in it.</summary>
    public static string? Recover(string unfinished)
    {
        var target = unfinished[..^Unfinished.Length];
        List<Track> tracks; long good; bool open; DateTime made = File.GetCreationTime(unfinished); KeyTrack? keys;
        using (var r = new Mp4Reader(unfinished, false)) { r.Listen(10_000); tracks = r.Tracks; good = r.GoodUntil; open = r.Fragmented; keys = r.Keys; }
        if (open)
        {
            tracks.RemoveAll(t => t.Table.Count == 0);
            if (!tracks.Any(t => t.Video)) { File.Delete(unfinished); return null; }
            using var f = File.OpenHandle(unfinished, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            Seal(f, good, tracks, made, keys);
        }
        else if (tracks.All(t => t.Duration == 0)) { File.Delete(unfinished); return null; }   // stopped before the first second was written
        for (int i = 2; File.Exists(target); i++) target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(unfinished)!, $"{System.IO.Path.GetFileNameWithoutExtension(unfinished[..^Unfinished.Length])} ({i}).mp4");
        File.Move(unfinished, target);
        return target;
    }

    /// <summary>Lets go of it without finishing. What's written so far stays, for Recover.</summary>
    public void Dispose()
    {
        if (finishing) return;
        queue.CompleteAdding();
        writer.Join();
        foreach (var p in parts) { foreach (var x in p.Items) if (x.Sound == null) x.P.Block.Release(); p.Items.Clear(); }
        file?.Dispose();
    }
}
