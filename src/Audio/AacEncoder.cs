using Encore.Interop;

namespace Encore.Audio;

/// <summary>Windows' built-in AAC encoder, 48 kHz stereo, normally at 192 kbps. Takes 1024 frames at a time.</summary>
public sealed unsafe class AacEncoder : IDisposable
{
    public const int Frame = 1024, Rate = 48000, Kbps = 192;
    /// <summary>What players need to know to decode the sound: AAC-LC, 48 kHz, stereo.</summary>
    public static readonly byte[] Config = [0x11, 0x90];

    static readonly Lazy<byte[]> silence = new(() =>
    {
        using var e = new AacEncoder();
        var zero = stackalloc short[Frame * 2];
        new Span<short>(zero, Frame * 2).Clear();
        byte[] last = [];
        for (int i = 0; i < 12; i++) e.Encode(zero, b => last = b);
        return last;
    });
    /// <summary>One packet of nothing.</summary>
    public static byte[] Silence => silence.Value;

    /// <summary>
    /// Is there nothing at all to hear in this packet? Its size doesn't tell, the encoder pads silence to the full
    /// bitrate. But a packet says right at its start up to which frequency it goes, and for silence that's none.
    /// </summary>
    public static bool Empty(ReadOnlySpan<byte> packet) =>
        packet.Length >= 3 && (packet[0] & 0xE1) == 0x21   // both sides together, which is how silence always looks
        && ((packet[1] & 0x60) == 0x40 ? packet[1] & 0x0F : (packet[1] & 0x0F) << 2 | packet[2] >> 6) == 0;

    static readonly Guid Clsid = new("93af0c51-2275-45d2-a35b-f2ba21caed00"), Iid = new("bf94c121-5b05-4e6f-8000-ba598961414d");

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct OutputData { public uint Stream; public nint Sample; public uint Status; public nint Events; }

    nint mft, outSample, outBuffer;
    long time;

    /// <param name="kbps">96, 128, 160 or 192.</param>
    public AacEncoder(int kbps = Kbps)
    {
        Mf.Start();
        mft = Com.Create(Clsid, Iid, "AAC encoder");
        nint input = 0, output = 0;
        try
        {
            input = Mf.MediaType();
            Mf.Set(input, Mf.MajorType, Mf.Audio);
            Mf.Set(input, Mf.Subtype, Mf.Pcm);
            Mf.Set(input, Mf.BitsPerSample, 16);
            Mf.Set(input, Mf.SamplesPerSecond, Rate);
            Mf.Set(input, Mf.Channels, 2);
            Mf.Set(input, Mf.BlockAlign, 4);
            Mf.Set(input, Mf.BytesPerSecond, Rate * 4);
            Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[15])(mft, 0, input, 0), "AAC input");

            output = Mf.MediaType();
            Mf.Set(output, Mf.MajorType, Mf.Audio);
            Mf.Set(output, Mf.Subtype, Mf.Aac);
            Mf.Set(output, Mf.BitsPerSample, 16);
            Mf.Set(output, Mf.SamplesPerSecond, Rate);
            Mf.Set(output, Mf.Channels, 2);
            Mf.Set(output, Mf.BytesPerSecond, (uint)(kbps * 1000 / 8));
            Mf.Set(output, Mf.AacPayload, 0);   // bare frames, as MP4 wants them
            Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[16])(mft, 0, output, 0), "AAC output");

            uint* info = stackalloc uint[3];
            Com.Check(((delegate* unmanaged<nint, uint, uint*, int>)Com.Vt(mft)[7])(mft, 0, info), "AAC output size");
            outSample = Mf.Sample(null, (int)Math.Max(info[1], 8192), 0, 0);
            outBuffer = Mf.BufferOf(outSample);
            ((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, 0x10000000, 0);   // begin streaming
            ((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, 0x10000003, 0);   // start of stream
        }
        catch { Dispose(); throw; }
        finally { Com.Release(ref input); Com.Release(ref output); }
    }

    /// <summary>pcm: 1024 stereo 16-bit frames. Calls done once per finished packet, in the order they went in.</summary>
    public void Encode(short* pcm, Action<byte[]> done)
    {
        var s = Mf.Sample(pcm, Frame * 4, time, 213_333);
        time += 213_333;
        try { Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[24])(mft, 0, s, 0), "AAC encode"); }
        finally { Com.Release(ref s); }
        while (true)
        {
            Mf.SetLength(outBuffer, 0);
            var o = new OutputData { Sample = outSample };
            uint status;
            int hr = ((delegate* unmanaged<nint, uint, uint, OutputData*, uint*, int>)Com.Vt(mft)[25])(mft, 0, 1, &o, &status);
            Com.Release(ref o.Events);
            if (hr == Mf.NeedMoreInput) return;
            Com.Check(hr, "AAC encode");
            var p = Mf.Lock(outBuffer, out int n);
            var bytes = new ReadOnlySpan<byte>(p, n).ToArray();
            Mf.Unlock(outBuffer);
            if (n > 0) done(bytes);
        }
    }

    public void Dispose()
    {
        Com.Release(ref outBuffer);
        Com.Release(ref outSample);
        Com.Release(ref mft);
    }
}
