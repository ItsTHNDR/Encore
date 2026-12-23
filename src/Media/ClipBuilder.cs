using Encore.Audio;
using Encore.Core;

namespace Encore.Media;

/// <summary>
/// Lines up frames and sound from the clock onto a file's own timeline. Works the same for a saved replay (all at once)
/// and a recording (bit by bit): both decide here which sound belongs to which moment of video.
/// </summary>
public static class ClipBuilder
{
    const long LongestFreeze = 3 * Clock.Second;
    /// <summary>
    /// What to do about a hole in the video. If there's no sound from then either, the PC slept, and the hole is cut out.
    /// Otherwise the last frame stays until the picture is back.
    /// </summary>
    public static bool Slept(long hole, long heard) => hole > LongestFreeze && heard < hole / 2;
    const int Frame = AacEncoder.Frame;

    /// <summary>
    /// Turns packets into the tracks of one or more files. More than one only if the picture's size changed in between,
    /// since a file can't change size halfway. soundTracks: which sound tracks to put in. end: the moment it was asked for.
    /// Pieces are the stretches of real time that ended up in the file, and where each begins on its timeline.
    /// </summary>
    public static List<(List<Track> Tracks, List<(long From, long To, long At)> Pieces)> Build(Packet[] video, Packet[] sound, int[] soundTracks, long end)
    {
        var files = new List<(List<Track>, List<(long, long, long)>)>();
        for (int a = 0; a < video.Length;)
        {
            var format = video[a].Format!;
            int b = a + 1;
            while (b < video.Length && format.Same(video[b].Format)) b++;
            if (video[a].Key) files.Add(One(video.AsSpan(a, b - a), sound, soundTracks, format, b < video.Length ? video[b].Time : end));
            a = b;
        }
        return files;
    }

    static (List<Track>, List<(long, long, long)>) One(ReadOnlySpan<Packet> video, Packet[] sound, int[] soundTracks, VideoFormat format, long end)
    {
        long one = Clock.Second / format.Fps;
        long Heard(long from, long to) { long n = 0; foreach (var s in sound) if (s.Track == soundTracks[0] && s.Time >= from && s.Time < to) n++; return n * Clock.FromSamples(Frame); }
        var v = Track.ForVideo(format);
        var pieces = new List<(long From, long To, long At)> { (video[0].Time, 0, 0) };
        long at = 0;
        for (int i = 0; i < video.Length; i++)
        {
            ref readonly var p = ref video[i];
            bool last = i + 1 == video.Length;
            long gap = (last ? end : video[i + 1].Time) - p.Time;
            long step = Math.Max(1, (gap * format.Fps + Clock.Second / 2) / Clock.Second);
            if (gap > LongestFreeze && Slept(gap, Heard(p.Time, p.Time + gap))) step = 1;
            if (last || step == 1 && gap > LongestFreeze) pieces[^1] = pieces[^1] with { To = p.Time + step * one };
            if (!last && step == 1 && gap > LongestFreeze) pieces.Add((video[i + 1].Time, 0, at + one));
            v.Add(new Sample { Where = p.Block, Offset = p.Offset, Size = p.Size, Duration = (int)(step * 1000), Key = p.Key });
            at += step * Clock.Second / format.Fps;
        }

        var tracks = new List<Track> { v };
        foreach (int t in soundTracks) tracks.Add(new SoundLine(AudioEngine.Names[t], pieces[0].From).AddAll(sound, t, pieces, at));
        tracks.RemoveAll(t => t.Unused);
        return (tracks, pieces);
    }
}

/// <summary>One sound track being laid out on a file's timeline, always exactly 1024 samples after 1024 samples.</summary>
public sealed class SoundLine
{
    const int Frame = AacEncoder.Frame;
    public Track Track { get; }

    /// <summary>start: the moment the file begins, on the clock.</summary>
    public SoundLine(string name, long start)
    {
        Track = Track.ForSound(name);
        Track.Heard = false;
        Track.Skip = Mod(Clock.ToSamples(start), Frame);   // sound comes in fixed steps, so the first one usually begins a little early
    }

    static long Mod(long a, long b) => (a % b + b) % b;

    /// <summary>
    /// Where a packet recorded at this moment goes, given the piece of time it's in. Returns how many silent packets to
    /// put before it, or -1 to leave it out.
    /// </summary>
    public int Fit(long time, long pieceFrom, long pieceAt)
    {
        long offset = Clock.NearestSample(time) - Clock.ToSamples(pieceFrom) + Clock.ToSamples(pieceAt) + Track.Skip;
        long slot = (long)Math.Floor((offset + Frame / 2) / (double)Frame);
        long missing = slot - Track.Table.Count;
        return missing < 0 ? -1 : (int)missing;
    }

    public void Silence(int packets)
    {
        for (int i = 0; i < packets; i++) Track.Add(new Sample { Where = AacEncoder.Silence, Size = AacEncoder.Silence.Length, Duration = Frame, Key = true });
    }

    /// <summary>Packets needed to cover this much of the file's timeline.</summary>
    public int Needed(long duration) => (int)((Clock.ToSamples(duration) + Track.Skip + Frame - 1) / Frame);

    /// <summary>Notes if this is the first packet with something on it.</summary>
    public void Hear(ReadOnlySpan<byte> packet) { if (Track.Heard == false && !AacEncoder.Empty(packet)) Track.Heard = true; }
    Action<nint>? look;

    /// <summary>Lays out a whole replay's worth of sound at once.</summary>
    public Track AddAll(Packet[] sound, int track, List<(long From, long To, long At)> pieces, long total)
    {
        long half = Clock.FromSamples(Frame / 2), whole = Clock.FromSamples(Frame);
        int k = 0, need = Needed(total);
        foreach (var p in sound)
        {
            if (p.Track != track) continue;
            while (k < pieces.Count - 1 && p.Time + half >= pieces[k].To) k++;
            var piece = pieces[k];
            if (p.Time + whole <= piece.From || p.Time >= piece.To) continue;
            int gap = Fit(p.Time, piece.From, piece.At);
            if (gap < 0 || Track.Table.Count + gap >= need) continue;
            Silence(gap);
            if (Track.Heard == false) p.Block.Read(p.Offset, Math.Min(4, p.Size), look ??= d => { unsafe { Hear(new((void*)d, 3)); } });
            Track.Add(new Sample { Where = p.Block, Offset = p.Offset, Size = p.Size, Duration = Frame, Key = true });
        }
        Silence(need - Track.Table.Count);
        return Track;
    }
}
