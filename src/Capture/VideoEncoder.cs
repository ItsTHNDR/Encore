using Encore.Core;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>What to encode. Quality is the "constant quality" number: lower looks better and takes more space.</summary>
public sealed record EncoderConfig(int Width, int Height, int Fps, bool Hevc, int Quality, int MaxKbps)
{
    public int FpsDen { get; init; } = 1;
    /// <summary>Set for a fixed size (exports that must fit a limit). 0 = quality decides.</summary>
    public int AverageKbps { get; init; }
    public int BFrames { get; init; }
    /// <summary>1 = fastest, 7 = best.</summary>
    public int Preset { get; init; } = 4;
    public int Lookahead { get; init; }
    public bool TwoPass { get; init; }
    public bool Spread { get; init; } = true;
}

/// <summary>This card can't do it, but the PC has another one. Once more from the start, please.</summary>
public sealed class OtherCard() : Exception("Going on with the other graphics card");

/// <summary>One finished video frame, still in the encoder's own format (start codes between the pieces).</summary>
public unsafe delegate void EncodedFrame(byte* data, int size, long pts, bool key);

/// <summary>
/// The video encoder on the graphics card. Draw into a texture from here and submit it; finished frames come from a
/// thread of its own, so a busy card never makes the one who draws late.
/// </summary>
public abstract class VideoEncoder(EncoderConfig config) : IDisposable
{
    public EncoderConfig Settings => config;

    /// <summary>Codec setup data every player needs first (SPS/PPS), with start codes.</summary>
    public byte[] Header { get; protected set; } = [];

    /// <summary>What it's called, for the log.</summary>
    public string Name { get; protected set; } = "";

    /// <summary>A texture to draw the next picture into. 0 if the card is so far behind that none is free.</summary>
    public abstract nint NextTexture(int waitMs = 50);

    /// <summary>Encodes the current picture (again, if nothing new was drawn). False = the card is too busy, frame skipped.</summary>
    public abstract bool Encode(long pts, bool key, int waitMs = 50);

    /// <summary>No more frames: push out what's left and wait for it.</summary>
    public abstract void Finish();

    public abstract void Dispose();

    /// <summary>
    /// Nvidia's encoder is driven directly: it can aim for a quality instead of a bitrate, which no other way offers. All
    /// other cards are reached through Windows. Both kinds are in every Encore, whichever one was downloaded.
    /// </summary>
    public static VideoEncoder Open(Gpu gpu, EncoderConfig config, EncodedFrame onFrame)
    {
#if SELFTEST
        if (Plain && !config.Hevc && config.Height > Tallest) throw new NativeError(unchecked((int)0xC00D36B4), $"Video encoder: setup {config.Width}x{config.Height}");
        if (Plain) return new MfEncoder(gpu, config, onFrame);
#endif
        return gpu.IsNvidia && NvEncoder.Available ? new NvEncoder(gpu, config, onFrame) : new MfEncoder(gpu, config, onFrame);
    }

    /// <summary>
    /// The first of these the card can do. Many can't make H.264 higher than about 2200 pixels, which a monitor standing
    /// upright is, and old ones don't know HEVC.
    /// </summary>
    public static VideoEncoder Open(Gpu gpu, IEnumerable<EncoderConfig> configs, EncodedFrame onFrame)
    {
        Exception? first = null;
        foreach (var c in configs.Distinct())
            try
            {
                var e = Open(gpu, c, onFrame);
                gpu.Works();
                if (first != null) Log.Write($"{first.Message}. Using {(c.Hevc ? "HEVC" : "H.264")} at {c.Width}x{c.Height} instead.");
                return e;
            }
            catch (Exception e) when (e is NativeError or NotSupportedException && gpu.LostReason == 0) { first ??= e; }
        if (gpu.GiveUp()) throw new OtherCard();
        throw first!;
    }

#if SELFTEST
    /// <summary>Tests can act as if this wasn't an Nvidia card...</summary>
    public static volatile bool Plain = Environment.GetEnvironmentVariable("ENCORE_PLAIN") == "1";
    /// <summary>...or as if the card never finished a frame.</summary>
    public static volatile bool Silent;
    /// <summary>...or couldn't do H.264 higher than this...</summary>
    public static int Tallest = int.TryParse(Environment.GetEnvironmentVariable("ENCORE_TALLEST"), out int n) ? n : int.MaxValue;
    /// <summary>...or took this many ms for each frame, unless it's told to hurry.</summary>
    public static volatile int Slow;
    /// <summary>...or left out every so many frames.</summary>
    public static volatile int Drops;
#endif
}
