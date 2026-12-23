using System.Runtime.InteropServices;
using Encore.Audio;
using Encore.Capture;
using Encore.Core;
using Encore.Interop;
using Encore.Media;
using Microsoft.Win32.SafeHandles;

namespace Encore.Edit;

/// <summary>What the user changed about a clip.</summary>
public sealed class Edit
{
    /// <summary>The part to keep, in seconds. To 0 = until the end.</summary>
    public double From, To;
    /// <summary>Volume by sound track name. Left out = 1, muted = 0.</summary>
    public Dictionary<string, double> Volume = [];
    /// <summary>Comes on top of every track's own volume.</summary>
    public double Overall = 1;
    /// <summary>The part of the picture that's scaled up to fill all of it, in the clip's own pixels.</summary>
    public RectangleF? Zoom;
    /// <summary>The part of the picture to keep, in pixels. Comes after the zoom: what's cropped is what you see then.</summary>
    public RECT? Crop;
    /// <summary>Where the pressed keys are drawn onto it, see KeyOverlay.Spot. Null leaves them out.</summary>
    public PointF? Keys;
    /// <summary>The file may not get bigger than this (Discord). 0 = no limit.</summary>
    public long MaxBytes;

    public double VolumeOf(Track t) => Volume.GetValueOrDefault(t.Name, 1) * Overall;

    /// <summary>The part of the clip's own picture that's still there in the end. Null when that's all of it.</summary>
    public RECT? Part(int width, int height)
    {
        if (Zoom is not { } z) return Crop;
        var c = Crop ?? new RECT(0, 0, width, height);
        float k = z.Width / width;
        return Whole(new RectangleF(z.X + c.Left * k, z.Y + c.Top * k, c.Width * k, c.Height * k), width, height);
    }

    /// <summary>The nearest whole pixels, inside the picture. Step 2 where they're taken over one by one: a video's colors come in blocks of four.</summary>
    public static RECT Whole(RectangleF r, int width, int height, int step = 1)
    {
        int w = Math.Clamp((int)Math.Round(r.Width / step) * step, step, width / step * step), h = Math.Clamp((int)Math.Round(r.Height / step) * step, step, height / step * step);
        int x = Math.Clamp((int)Math.Round(r.X / step) * step, 0, width - w), y = Math.Clamp((int)Math.Round(r.Y / step) * step, 0, height - h);
        return new RECT(x, y, x + w, y + h);
    }
}

/// <summary>
/// Saves an edited clip. Where the picture itself isn't changed it's copied as it is, so trimming and muting cost no
/// quality and take a second. Only the few frames between a cut and the next full picture are made again.
/// </summary>
public static unsafe class Exporter
{
    const int Frame = AacEncoder.Frame, Rate = AacEncoder.Rate;

    /// <summary>Size and speed for a file that has to fit: as sharp as the space allows.</summary>
    public sealed record Fit(int Width, int Height, int Fps, int VideoKbps, int SoundKbps)
    {
        /// <summary>Bits for each pixel shown. Under about 0.04 fast scenes start to fall apart.</summary>
        public double Detail => VideoKbps * 1000.0 / ((double)Width * Height * Fps);
        public bool Rough => Detail < 0.035;
        public string Text => $"{Math.Min(Width, Height)}p, {Fps} fps";
    }

    public static Fit Plan(int width, int height, int fps, double seconds, long bytes, bool sound)
    {
        fps = Math.Max(1, fps);
        Fit? best = null;
        foreach (var (side, rate) in new[] { (int.MaxValue, 60), (1440, 60), (1080, 60), (900, 60), (720, 60), (600, 60), (540, 60), (720, 30), (480, 60), (540, 30), (480, 30), (360, 30), (270, 30) })
        {
            double scale = Math.Min(1, (double)side / Math.Min(width, height));
            int f = fps > rate + 5 ? fps / (int)Math.Round((double)fps / rate) : fps;
            int w = Math.Max(160, (int)Math.Round(width * scale / 2) * 2), h = Math.Max(160, (int)Math.Round(height * scale / 2) * 2);
            double index = (f + (sound ? 47 : 0)) * 6 * seconds + 4000, total = Math.Max(1, bytes * 0.985 - index) * 8 / seconds / 1000;
            int audio = !sound ? 0 : total > 1500 ? 128 : 96;
            best = new Fit(w, h, f, (int)Math.Clamp(total - audio, 60, 60_000), audio);
            if (best.Detail >= 0.045) break;
        }
        return best!;
    }

    /// <summary>Data on its way into the new file, kept on disk so long clips don't fill the memory.</summary>
    sealed class Spool(string path) : IDisposable
    {
        readonly SafeFileHandle file = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);
        long at;
        readonly object gate = new();

        public Sample Add(ReadOnlySpan<byte> d, int duration, bool key)
        {
            lock (gate)
            {
                RandomAccess.Write(file, d, at);
                var s = new Sample { Where = file, Offset = at, Size = d.Length, Duration = duration, Key = key };
                at += d.Length;
                return s;
            }
        }

        public void Dispose() => file.Dispose();
    }

    /// <summary>Writes the edited clip to target. progress goes from 0 to 1.</summary>
    public static void Run(string source, Edit edit, string target, Action<double>? progress = null, CancellationToken cancel = default)
    {
        using var r = new Mp4Reader(source);
        r.Listen();
        var v = r.Tracks.First(t => t.Video);
        long limit = edit.MaxBytes;
        double squeeze = 1;
        for (int go = 1; ; go++)
        {
            using var spool = new Spool(target + ".edit");
            var tracks = Build(r, v, edit, squeeze, spool, p => progress?.Invoke(p * 0.97), cancel);
            Mp4Writer.Write(target, tracks, r.Created == default ? File.GetCreationTime(source) : r.Created, p => progress?.Invoke(0.97 + p * 0.03), cancel);
            long size = new FileInfo(target).Length;
            if (limit <= 0 || size <= limit) return;
            if (go == 4) throw new InvalidOperationException("It doesn't fit, even at the lowest quality. Trim it shorter.");
            Log.Write($"Came out at {size:N0} bytes, {limit:N0} allowed, trying again");
            File.Delete(target);
            squeeze *= (double)limit / size * 0.97;
        }
    }

    static List<Track> Build(Mp4Reader r, Track v, Edit edit, double squeeze, Spool spool, Action<double> progress, CancellationToken cancel)
    {
        // The frames to keep
        var times = Times(v);
        double from = Math.Max(0, edit.From), to = edit.To > 0 ? Math.Min(edit.To, v.Seconds) : v.Seconds;
        long half = v.Table.Durations.List.Count > 0 ? v.Table.Durations.List.MaxBy(x => x.Count).Value / 2 : 0;
        long start = v.Skip + (long)(from * v.Timescale) - half, end = v.Skip + (long)(to * v.Timescale) - half;
        int first = Lower(times, start), last = Lower(times, end);
        if (last <= first) last = Math.Min(first + 1, times.Length - 1);
        if (first >= last) throw new InvalidOperationException("There's nothing left to save");
        double begins = Math.Max(0, (times[first] - v.Skip) / (double)v.Timescale), length = (times[last] - times[first]) / (double)v.Timescale;

        var sounds = r.Tracks.Where(t => !t.Video && !t.Unused).ToList();
        var parts = sounds.Where(t => t.Name != AudioEngine.Names[AudioEngine.All]).ToList();
        if (parts.Count == 0) parts = sounds;
        bool audible = parts.Any(t => edit.VolumeOf(t) > 0);

        var tracks = new List<Track>();
        int fps = Fps(v);
        var look = new Look(edit.Part(v.Width, v.Height), edit.Zoom != null, edit.Keys == null ? null : r.Keys, edit.Keys ?? default);
        var (width, height) = edit.Crop is { } c ? (c.Width, c.Height) : (v.Width, v.Height);
        if (edit.MaxBytes > 0)
        {
            var fit = Plan(width, height, fps, length, (long)(edit.MaxBytes * squeeze), audible);
            Log.Write($"Shrinking to {fit.Text}, {fit.VideoKbps} + {fit.SoundKbps} kbps");
            var cfg = new EncoderConfig(fit.Width, fit.Height, fit.Fps, false, 0, fit.VideoKbps * 2) { AverageKbps = fit.VideoKbps, BFrames = 2, Preset = 6, Lookahead = 20, TwoPass = true };
            tracks.Add(Again(v, times, first, last, cfg, look, fps / fit.Fps, spool, progress, cancel));
            if (audible) tracks.Add(Mix(AudioEngine.Names[AudioEngine.All], parts, edit, begins, length, fit.SoundKbps, spool, cancel));
            return tracks;
        }

        bool plain = v.Table.Shifts.List.All(x => x.Value == 0);
        tracks.Add((plain && look.Untouched ? Copy(v, times, first, last, fps, spool, cancel) : null) ?? Again(v, times, first, last, Same(v, times, width, height, fps), look, 1, spool, progress, cancel));

        bool changed = parts.Any(t => edit.VolumeOf(t) != 1);
        foreach (var t in sounds)
        {
            bool all = !parts.Contains(t);
            double volume = edit.VolumeOf(t);
            if (all ? !audible : volume == 0) continue;
            if (all ? changed : volume != 1) tracks.Add(Mix(t.Name, all ? parts : [t], edit, begins, length, AacEncoder.Kbps, spool, cancel));
            else tracks.Add(CopySound(t, begins, length));
        }
        return tracks;
    }

    /// <summary>When each frame is shown, in the track's units, plus where the last one ends.</summary>
    static long[] Times(Track v)
    {
        var s = CollectionsMarshal.AsSpan(v.Samples);
        var t = new long[s.Length + 1];
        long at = 0;
        for (int i = 0; i < s.Length; i++) { t[i] = at + s[i].Shift; at += s[i].Duration; }
        Array.Sort(t, 0, s.Length);
        t[s.Length] = Math.Max(at, s.Length > 0 ? t[s.Length - 1] + s[^1].Duration : 0);
        return t;
    }

    static int Lower(long[] a, long v) { int i = Array.BinarySearch(a, v); if (i < 0) i = ~i; return Math.Min(i, a.Length - 1); }

    public static int Fps(Track v)
    {
        var d = v.Table.Durations.List;
        return d.Count == 0 ? 60 : Math.Max(1, (int)Math.Round((double)v.Timescale / Math.Max(1, d.MaxBy(x => x.Count).Value)));
    }

    static Track Like(Track v, int width, int height, byte[] entry) => new() { Video = true, Name = "Video", Timescale = v.Timescale, Width = width, Height = height, Entry = entry };

    /// <summary>
    /// Good enough that nobody sees the picture was made again, without blowing up the file. With this many bits the
    /// slower presets look the same and come out the same size, they only take up to three times as long.
    /// </summary>
    static EncoderConfig Same(Track v, long[] times, int w, int h, int fps)
    {
        long bytes = 0;
        foreach (var n in v.Table.Sizes) bytes += n;
        double kbps = bytes * 8.0 / 1000 / Math.Max(0.1, times[^1] / (double)v.Timescale) * ((double)w * h / Math.Max(1, (double)v.Width * v.Height));
        bool hevc = v.Entry.AsSpan(4, 4).SequenceEqual("hvc1"u8);
        return new EncoderConfig(w, h, fps, hevc, hevc ? 21 : 19, (int)Math.Clamp(kbps * 2, 12_000, 200_000)) { Preset = 2 };
    }

    /// <summary>
    /// Keeps the frames as they are. If the cut isn't at a full picture, the frames up to the next one are made again
    /// with the settings the clip was recorded with. Null when that isn't possible.
    /// </summary>
    static Track? Copy(Track v, long[] times, int first, int last, int fps, Spool spool, CancellationToken cancel)
    {
        var o = Like(v, v.Width, v.Height, v.Entry);
        int key = first;
        while (key < last && !v.Samples[key].Key) key++;
        if (key > first)
        {
            using var gpu = new Gpu();
            if (Twin(gpu, v, fps) is not { } cfg) return null;
            using var d = new VideoDecoder(gpu, v);
            foreach (var s in Encode(gpu, d, times, first, key, cfg, new(null, false, null, default), 1, spool, null, cancel).Samples) o.Add(s);
        }
        for (int i = key; i < last; i++) o.Add(v.Samples[i]);
        return o;
    }

    /// <summary>Settings whose decoder setup is exactly the clip's own, so new frames fit in between the old ones.</summary>
    static EncoderConfig? Twin(Gpu gpu, Track v, int fps)
    {
        var want = VideoDecoder.SetupOf(v);
        bool hevc = v.Entry.AsSpan(4, 4).SequenceEqual("hvc1"u8);
        foreach (var q in new[] { Quality.High, Quality.Medium, Quality.Max, Quality.Low })
        {
            var cfg = new VideoSettings(fps, q, 0, hevc).For(v.Width, v.Height) with { Quality = 16 };
            if (cfg.Width != v.Width || cfg.Height != v.Height || cfg.Hevc != hevc) return null;
            using var e = new NvEncoder(gpu, cfg, (_, _, _, _) => { });
            if (e.Header.AsSpan().SequenceEqual(want)) return cfg;
        }
        Log.Write("The clip was made with other settings, making its picture again");
        return null;
    }

    /// <summary>What happens to the picture on the way. Keys: what was pressed, to be drawn on it at this spot.</summary>
    sealed record Look(RECT? Part, bool Fill, KeyTrack? Keys, PointF Spot) { public bool Untouched => Part == null && Keys == null; }

    /// <summary>The overlay as it's laid on each picture. Only drawn again when another key is pressed.</summary>
    sealed class Sticker : IDisposable
    {
        readonly Gpu gpu;
        readonly KeyOverlay art = new();
        readonly Size size;
        nint texture;
        ulong? shown;
        public nint Texture => texture;
        public RECT Place { get; }

        public Sticker(Gpu gpu, PointF spot, int width, int height)
        {
            this.gpu = gpu;
            Place = Edit.Whole(KeyOverlay.Place(spot, width, height), width, height, 2);
            size = new Size(Place.Width, Place.Height);
            texture = gpu.CreateTexture(size.Width, size.Height, Dxgi.Bgra8, 0x20);
        }

        public void Show(ulong down)
        {
            if (shown == down) return;
            var b = art.Picture(size, down);
            var d = b.LockBits(new Rectangle(Point.Empty, size), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try { gpu.Write(texture, d.Scan0, d.Stride); } finally { b.UnlockBits(d); }
            shown = down;
        }

        public void Dispose() { Com.Release(ref texture); art.Dispose(); }
    }

    static Track Again(Track v, long[] times, int first, int last, EncoderConfig cfg, Look look, int every, Spool spool, Action<double> progress, CancellationToken cancel)
    {
        using var gpu = new Gpu();
        using var d = new VideoDecoder(gpu, v);
        var (samples, header) = Encode(gpu, d, times, first, last, cfg, look, every, spool, progress, cancel);
        var o = Like(v, cfg.Width, cfg.Height, Track.ForVideo(new VideoFormat(cfg.Width, cfg.Height, cfg.Fps, cfg.Hevc, header)).Entry);
        // With B-frames some are stored before others that are shown first. Start later by as much as the worst one needs.
        o.Skip = -Math.Min(0, samples.Count == 0 ? 0 : samples.Min(s => s.Shift));
        foreach (var s in samples) o.Add(s with { Shift = s.Shift + (int)o.Skip });
        if (o.Skip > 0) o.Length = o.Duration;   // starting later doesn't make it shorter
        return o;
    }

    /// <summary>Plays frames first..last and encodes them. every: 2 keeps every other frame.</summary>
    static (List<Sample> Samples, byte[] Header) Encode(Gpu gpu, VideoDecoder d, long[] times, int first, int last, EncoderConfig cfg, Look look, int every, Spool spool, Action<double>? progress, CancellationToken cancel)
    {
        // Which frames, and when each is shown in the new clip
        var pick = new List<int>();
        for (int i = first; i < last; i += Math.Max(1, every)) pick.Add(i);
        var at = pick.Select(i => times[i] - times[first]).Append(times[last] - times[first]).ToArray();

        var done = new List<Sample>(pick.Count);
        byte[] room = new byte[1 << 20];
        void Take(byte* data, int size, long n, bool key)
        {
            if (room.Length < size + Nal.Slack) room = new byte[(size + Nal.Slack) * 2];
            int bytes;
            fixed (byte* p = room) bytes = Nal.ToLengths(data, size, p);
            int i = done.Count;
            done.Add(spool.Add(room.AsSpan(0, bytes), (int)(at[i + 1] - at[i]), key) with { Shift = (int)(at[n] - at[i]) });
        }

        using var e = new NvEncoder(gpu, cfg, Take);
        using var scale = new Scaler(gpu, cfg.Width, cfg.Height, Dxgi.YuvStudio709, Dxgi.YuvStudio709);
        using var sticker = look.Keys == null ? null : new Sticker(gpu, look.Spot, cfg.Width, cfg.Height);
        double Moment(int n) => (times[n < pick.Count ? pick[n] : last] - d.Track.Skip) / d.Rate;
        long want = d.Units(times[pick[0]]), slack = d.Units((long)(d.Rate / cfg.Fps / 4));
        d.Start(d.KeyBefore(want + slack));
        int keyEvery = cfg.Fps * 2;
        for (int n = 0; n < pick.Count;)
        {
            cancel.ThrowIfCancellationRequested();
            using var p = d.Next();
            if (!p.Ok) break;
            if (p.Time < d.Units(times[pick[n]]) - slack) continue;
            nint t;
            while ((t = e.NextTexture(1000)) == 0) cancel.ThrowIfCancellationRequested();
            sticker?.Show(look.Keys!.During(Moment(n), Moment(n + 1)));
            scale.Draw(p.Texture, p.Slice, d.Width, d.Height, t, look.Part, look.Fill, sticker?.Texture ?? 0, sticker?.Place ?? default);
            while (!e.Encode(n, n % keyEvery == 0, 1000)) cancel.ThrowIfCancellationRequested();
            n++;
            if (n % 30 == 0) progress?.Invoke((double)n / pick.Count);
        }
        e.Finish();
        scale.Reset();
        if (done.Count == 0) throw new InvalidDataException("The clip's picture couldn't be read");
        if (done.Count < pick.Count)
        {
            // The clip ends early (damaged). Hold the last frame so picture and sound still end together.
            done[^1] = done[^1] with { Duration = (int)(at[^1] - at[done.Count - 1]) };
        }
        return (done, e.Header);
    }

    // ---- sound ----

    /// <summary>The same packets, starting mid-packet where the cut falls. One extra in front, which decoders need to get going.</summary>
    static Track CopySound(Track t, double from, double length)
    {
        var o = new Track { Name = t.Name, Timescale = t.Timescale, Entry = t.Entry, Language = t.Language };
        int step = t.Table.Durations.List.Count > 0 ? t.Table.Durations.List[0].Value : Frame;
        long start = t.Skip + (long)Math.Round(from * t.Timescale), n = (long)Math.Round(length * t.Timescale);
        int p = (int)Math.Clamp(start / step - 1, 0, Math.Max(0, t.Samples.Count - 1));
        o.Skip = start - (long)p * step;
        for (; p < t.Samples.Count && o.Duration < o.Skip + n; p++) o.Add(t.Samples[p]);
        if (step == Frame && AacDecoder.Works(t)) while (o.Duration < o.Skip + n) o.Add(new Sample { Where = AacEncoder.Silence, Size = AacEncoder.Silence.Length, Duration = Frame, Key = true });
        o.Length = Math.Min(n, o.Duration - o.Skip);
        return o;
    }

    /// <summary>Several tracks at their new volumes, mixed into one.</summary>
    static Track Mix(string name, List<Track> parts, Edit edit, double from, double length, int kbps, Spool spool, CancellationToken cancel)
    {
        var o = Track.ForSound(name);
        long n = (long)Math.Round(length * Rate), start = (long)Math.Round(from * Rate);
        var use = parts.Where(t => edit.VolumeOf(t) > 0 && AacDecoder.Works(t)).Select(t => (Decoder: new AacDecoder(t), Volume: (float)edit.VolumeOf(t), Lead: Math.Min(Frame, start + t.Skip), Track: t)).ToList();
        try
        {
            foreach (var u in use) u.Decoder.Seek(start + u.Track.Skip - u.Lead);
            using var enc = new AacEncoder(kbps);
            var mix = stackalloc float[Frame * 2];
            var pcm = stackalloc short[Frame * 2];
            float gain = 1;
            // One packet before the start, which decoders need to get going, and a few after the end to push the last ones out
            int need = (int)((Frame + n + Frame - 1) / Frame), got = 0;
            for (int i = 0; got < need && i < need + 8; i++)
            {
                cancel.ThrowIfCancellationRequested();
                new Span<float>(mix, Frame * 2).Clear();
                foreach (var u in use)
                {
                    int late = i == 0 ? (int)(Frame - u.Lead) : 0;
                    u.Decoder.Read(mix + late * 2, Frame - late, u.Volume);
                }
                Sound.Limit(mix, Frame, Sound.Peak(mix, Frame * 2), ref gain);
                Sound.Pcm(mix, pcm, Frame * 2);
                enc.Encode(pcm, b => { if (got++ < need) o.Add(spool.Add(b, Frame, true)); });
            }
            o.Skip = Frame;
            o.Length = Math.Min(n, o.Duration - o.Skip);
            return o;
        }
        finally { foreach (var u in use) u.Decoder.Dispose(); }
    }
}
