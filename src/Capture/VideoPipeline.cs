using Encore.Core;
using Encore.Interop;
using Encore.Media;

namespace Encore.Capture;

public enum Quality { Low, Medium, High, Max }

/// <summary>How to record one monitor. MaxHeight limits the short side (1080 = "1080p"), 0 keeps the monitor's own size.</summary>
public sealed record VideoSettings(int Fps = 60, Quality Quality = Quality.High, int MaxHeight = 0, bool Hevc = false, bool Cursor = true)
{
    /// <summary>Encoder setup for a picture this big. Quiet scenes stay small; only wild ones reach the limit.</summary>
    public EncoderConfig For(int width, int height)
    {
        double scale = MaxHeight > 0 ? Math.Min(1, (double)MaxHeight / Math.Min(width, height)) : 1;
        int w = Math.Max(160, (int)Math.Round(width * scale / 2) * 2), h = Math.Max(160, (int)Math.Round(height * scale / 2) * 2);
        bool hevc = Hevc || w > 4096 || h > 4096;
        var (q, kbps) = Quality switch { Quality.Low => (29, 18_000), Quality.Medium => (25, 35_000), Quality.High => (21, 60_000), _ => (17, 130_000) };
        double load = (double)w * h * Fps / (2560.0 * 1440 * 60);
        kbps = (int)(kbps * Math.Pow(load, 0.8) * (hevc ? 0.7 : 1));
        return new EncoderConfig(w, h, Fps, hevc, hevc ? q + 2 : q, Math.Clamp(kbps, 4_000, hevc ? 400_000 : 240_000));
    }

    /// <summary>The same, and what comes closest in case the card can't do that: the other format, then a smaller picture.</summary>
    public IEnumerable<EncoderConfig> Choices(int width, int height)
    {
        var best = For(width, height);
        yield return best;
        yield return (this with { Hevc = !best.Hevc }).For(width, height);
        foreach (var (w, h) in new[] { (4096, 2160), (1920, 1080) })
        {
            double fits = Math.Min(1, Math.Min((double)w / best.Width, (double)h / best.Height));
            yield return (this with { Hevc = false, MaxHeight = (int)(Math.Min(best.Width, best.Height) * fits) }).For(width, height);
        }
    }
}

/// <summary>Gets every finished video frame of a monitor. Called from the encoder's own thread, one at a time.</summary>
public interface IVideoSink
{
    unsafe void Video(byte* data, int size, long time, bool key, VideoFormat format);
}

/// <summary>
/// Films one monitor at a steady frame rate for as long as it exists. Anything that goes wrong (driver reset, monitor
/// unplugged, resolution change, sleep) ends in a fresh start a moment later, never in silence.
/// </summary>
public sealed unsafe class VideoPipeline : IDisposable
{
    readonly VideoSettings settings;
    readonly IVideoSink sink;
    readonly Thread thread;
    readonly ManualResetEvent stop = new(false);
    readonly AutoResetEvent retry = new(false);
    volatile bool wantKey;
    bool hurry;   // the card is too slow to make the frames look their best
    long lastFrame = Clock.Now, lastTry = Clock.Now;

    public string Device { get; }
    public VideoSettings Settings => settings;
    public VideoFormat? Format { get; private set; }
    /// <summary>When the last frame was finished. If this gets old, the picture is stuck.</summary>
    public long LastFrame => Interlocked.Read(ref lastFrame);
    /// <summary>It hangs: no frames, and it isn't trying again either.</summary>
    public bool Stuck => Clock.Now - LastFrame > 12 * Clock.Second && Clock.Now - Interlocked.Read(ref lastTry) > 12 * Clock.Second;
    public long Frames { get; private set; }
    public long Skipped { get; private set; }
    public int Restarts { get; private set; }
    /// <summary>What's wrong right now, for the user. Null while all is well.</summary>
    public string? Problem { get; private set; }

    public VideoPipeline(string device, VideoSettings s, IVideoSink onVideo)
    {
        Device = device; settings = s; sink = onVideo;
        thread = new Thread(Run) { IsBackground = true, Name = "Video " + device.TrimStart('\\', '.'), Priority = ThreadPriority.Highest };
        thread.Start();
    }

    /// <summary>If it's waiting to try again: now is a good moment.</summary>
    public void Retry() => retry.Set();

    /// <summary>Makes the next frame a full picture, so a recording can begin there.</summary>
    public void RequestKey() => wantKey = true;

    void Run()
    {
        Com.RoInitialize(1);
        using var _ = new OnTime("Capture");
        int wait = 250;
        while (!stop.WaitOne(0))
        {
            long began = Clock.Now;
            Interlocked.Exchange(ref lastTry, began);
            try { Film(); }
            catch (OtherCard) { continue; }
            catch (Exception e)
            {
                Problem = e is NativeError n && Dxgi.IsDeviceLost(n.Code) ? "The graphics driver restarted" : e.Message;
                Log.Error($"Video {Device}", e);
            }
            if (stop.WaitOne(0)) break;
            Restarts++;
            wait = Clock.Now - began > 30 * Clock.Second ? 250 : Math.Min(wait * 2, 5000);
            WaitHandle.WaitAny([stop, retry], wait);
        }
    }

    void Film()
    {
        var monitor = Monitors.All().FirstOrDefault(m => m.Device == Device);
        if (monitor == null) { Problem = "The monitor is off or unplugged"; return; }
#if SELFTEST
        if (Gpu.Crashed) throw new NativeError(unchecked((int)0x887A0007), "Graphics card");
#endif

        var gpu = Gpu.Borrow();
        bool fine = false;
        try { Film(gpu, monitor); fine = true; }
        finally { if (fine) gpu.GiveBack(); else gpu.Dispose(); }
    }

    void Film(Gpu gpu, MonitorInfo monitor)
    {
        gpu.RaisePriority();
        VideoFormat? format = null;
        void Done(byte* d, int n, long time, bool key)
        {
            if (format == null || stop.WaitOne(0)) return;   // told to stop: whoever comes next writes from here
            sink.Video(d, n, time, key, format);
            Frames++;
            Problem = null;
            Interlocked.Exchange(ref lastFrame, Clock.Now);
        }
        using var encoder = VideoEncoder.Open(gpu, settings.Choices(monitor.DesktopWidth, monitor.DesktopHeight).Select(c => hurry ? c with { Preset = 1 } : c), Done);
        var config = encoder.Settings;
        Format = format = new VideoFormat(config.Width, config.Height, config.Fps, config.Hevc, encoder.Header);
        using var scaler = new Scaler(gpu, config.Width, config.Height, Dxgi.RgbFull709, Dxgi.YuvStudio709);
        long period = Clock.Second / config.Fps;
        using var screen = new ScreenView(gpu, monitor, settings.Cursor, period / 2);
        Log.Write($"Video {Device} ({monitor.Name}): {config.Width}x{config.Height} at {config.Fps} fps, {(config.Hevc ? "HEVC" : "H.264")}, up to {config.MaxKbps / 1000} Mbps, on {gpu.Name} with {encoder.Name}");
        Loop(gpu, encoder, scaler, screen, monitor, config);
    }

    void Loop(Gpu gpu, VideoEncoder encoder, Scaler scaler, ScreenView screen, MonitorInfo monitor, EncoderConfig config)
    {
        using var timer = new Timer100ns();
        bool any = false;
        void Draw(nint texture, int w, int h, long time)
        {
            var target = encoder.NextTexture();
            if (target == 0) return;
            scaler.Draw(texture, 0, w, h, target);
            any = true;
        }

        // Frame numbers count from the start of the clock, so every monitor and every restart lands on the same grid
        long i = Clock.Now * config.Fps / Clock.Second + 1;
        long sinceKey = long.MaxValue / 2, began = Clock.Now, lastCheck = Clock.Now;
        int keyEvery = config.Fps * 2, behind = 0;
        long skipped = Skipped;
        while (!stop.WaitOne(0))
        {
            long due = i * Clock.Second / config.Fps;
            timer.Wait(due - Clock.Now);
            long now = Clock.Now;

            screen.TakeLatest(Draw);
            if (!any)
            {
                if (now - began > 3 * Clock.Second) throw new TimeoutException("Windows isn't sending the screen's picture");
                i++;
                continue;
            }

            bool key = wantKey || sinceKey >= keyEvery;
            if (encoder.Encode(due, key)) { sinceKey = key ? 1 : sinceKey + 1; if (key) wantKey = false; }
            else Skipped++;

            if (now - lastCheck > Clock.Second)
            {
                lastCheck = now;
                int lost = gpu.LostReason;
                if (lost != 0) throw new NativeError(lost, "Graphics card");
                var m = Monitors.Current.FirstOrDefault(x => x.Device == Device);
                if (m == null || m.Handle != monitor.Handle || m.DesktopWidth != monitor.DesktopWidth || m.DesktopHeight != monitor.DesktopHeight)
                {
                    Log.Write($"Video {Device}: the monitor changed, starting over");
                    return;
                }
                // Leaving out a few frames every second, ten seconds long: that's not the game being busy, that's an encoder that's too slow
                behind = Skipped - skipped > config.Fps / 30 ? behind + 1 : 0;
                skipped = Skipped;
                if (behind >= 10 && !hurry && encoder is MfEncoder)
                {
                    Log.Write($"Video {Device}: {encoder.Name} can't keep up, using its fastest setting");
                    hurry = true;
                    return;
                }
            }

            long next = Clock.Now * config.Fps / Clock.Second;
            if (next > i + 1) { Skipped += next - i - 1; i = next; } else i++;
        }
    }

    public void Dispose()
    {
        stop.Set();
        if (!thread.Join(5000)) Log.Write($"Video {Device}: didn't stop in time, leaving it behind");
    }
}
