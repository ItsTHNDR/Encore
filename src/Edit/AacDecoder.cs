using System.Runtime.InteropServices;
using Encore.Audio;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>Turns one sound track of a clip back into sound, 1024 stereo frames per packet.</summary>
public sealed unsafe class AacDecoder : IDisposable
{
    public const int Frame = AacEncoder.Frame;
    static readonly Guid Clsid = new("32d186a7-218f-4c75-8876-dd77273a8999"), Iid = new("bf94c121-5b05-4e6f-8000-ba598961414d"), UserData = new("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");
    [StructLayout(LayoutKind.Sequential)] struct OutputData { public uint Stream; public nint Sample; public uint Status; public nint Events; }

    readonly Track track;
    nint mft, outSample, outBuffer;
    int next, skip;
    byte[] packet = new byte[8192];
    readonly float[] pending = new float[Frame * 2 * 4];
    int have;

    /// <summary>Only what Encore makes: AAC, 48 kHz, stereo.</summary>
    public static bool Works(Track t) => !t.Video && t.Timescale == AacEncoder.Rate && SetupOf(t) is { Length: >= 2 } c && c[0] == 0x11 && (c[1] & 0xF8) == 0x90;

    /// <summary>The decoder setup bytes inside the track's description.</summary>
    static byte[]? SetupOf(Track t)
    {
        var e = t.Entry;
        int at = e.AsSpan().IndexOf("esds"u8);
        if (at < 0) return null;
        int p = at + 8;
        int Length() { int n = 0, b; do { b = e[p++]; n = n << 7 | b & 127; } while ((b & 128) != 0); return n; }
        try
        {
            if (e[p++] != 3) return null;
            Length(); p += 3;
            if (e[p++] != 4) return null;
            Length(); p += 13;
            if (e[p++] != 5) return null;
            int n = Length();
            return e.AsSpan(p, n).ToArray();
        }
        catch (Exception x) when (x is IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    public AacDecoder(Track sound)
    {
        track = sound;
        Mf.Start();
        mft = Com.Create(Clsid, Iid, "AAC decoder");
        nint input = 0, output = 0;
        try
        {
            input = Mf.MediaType();
            Mf.Set(input, Mf.MajorType, Mf.Audio);
            Mf.Set(input, Mf.Subtype, Mf.Aac);
            Mf.Set(input, Mf.SamplesPerSecond, AacEncoder.Rate);
            Mf.Set(input, Mf.Channels, 2);
            Mf.Set(input, Mf.BitsPerSample, 16);
            Mf.Set(input, Mf.AacPayload, 0);
            Mf.Set(input, Mf.AacProfile, 0x29);
            var setup = SetupOf(sound) ?? AacEncoder.Config;
            var info = new byte[12 + setup.Length];
            info[2] = 0x29;
            setup.CopyTo(info, 12);
            fixed (Guid* k = &UserData) fixed (byte* b = info) Com.Check(((delegate* unmanaged<nint, Guid*, byte*, uint, int>)Com.Vt(input)[26])(input, k, b, (uint)info.Length), "SetBlob");
            Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[15])(mft, 0, input, 0), "AAC decoder input");

            // Take its own offer that has plain float samples
            for (uint i = 0; output == 0; i++)
            {
                nint t = 0;
                Com.Check(((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Vt(mft)[14])(mft, 0, i, &t), "AAC decoder output");
                Guid sub;
                fixed (Guid* k = &Mf.Subtype) ((delegate* unmanaged<nint, Guid*, Guid*, int>)Com.Vt(t)[10])(t, k, &sub);
                if (sub == Mf.Float && Mf.Get(t, Mf.Channels) == 2 && Mf.Get(t, Mf.SamplesPerSecond) == AacEncoder.Rate) output = t; else Com.Release(ref t);
            }
            Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[16])(mft, 0, output, 0), "AAC decoder output");
            uint* size = stackalloc uint[3];
            Com.Check(((delegate* unmanaged<nint, uint, uint*, int>)Com.Vt(mft)[7])(mft, 0, size), "AAC decoder size");
            outSample = Mf.Sample(null, (int)Math.Max(size[1], Frame * 8 * 4), 0, 0);
            outBuffer = Mf.BufferOf(outSample);
            Message(0x10000000);
            Message(0x10000003);
        }
        catch { Dispose(); throw; }
        finally { Com.Release(ref input); Com.Release(ref output); }
    }

    void Message(int what) => ((delegate* unmanaged<nint, int, nuint, int>)Com.Vt(mft)[23])(mft, what, 0);

    /// <summary>The next Read gives this sample first (counted from the start of the track).</summary>
    public void Seek(long sample)
    {
        Message(0);
        // Each packet needs the one before it to sound right
        int p = (int)Math.Max(0, sample / Frame - 1);
        next = p;
        skip = (int)Math.Max(0, sample - (long)p * Frame);
        have = 0;
    }

    /// <summary>Adds the next n frames to d, times volume. Past the end there's just nothing to add.</summary>
    public void Read(float* d, int n, float volume)
    {
        while (n > 0)
        {
            if (have == 0 && !Decode()) return;
            if (skip > 0) { int k = Math.Min(skip, have); skip -= k; Drop(k); continue; }
            int take = Math.Min(n, have);
            if (volume != 0) for (int i = 0; i < take * 2; i++) d[i] += pending[i] * volume;
            Drop(take);
            d += take * 2; n -= take;
        }
    }

    void Drop(int frames)
    {
        have -= frames;
        if (have > 0) Array.Copy(pending, frames * 2, pending, 0, have * 2);
    }

    bool Decode()
    {
        while (true)
        {
            Mf.SetLength(outBuffer, 0);
            var o = new OutputData { Sample = outSample };
            uint status;
            int hr = ((delegate* unmanaged<nint, uint, uint, OutputData*, uint*, int>)Com.Vt(mft)[25])(mft, 0, 1, &o, &status);
            Com.Release(ref o.Events);
            if (hr == Mf.NeedMoreInput)
            {
                if (next >= track.Samples.Count) return false;
                var s = track.Samples[next++];
                if (packet.Length < s.Size) packet = new byte[s.Size * 2];
                VideoDecoder.Read(s, packet.AsSpan(0, s.Size));
                fixed (byte* p = packet)
                {
                    var sample = Mf.Sample(p, s.Size, (long)(next - 1) * 640_000 / 3, 213_333);
                    try { Com.Check(((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Vt(mft)[24])(mft, 0, sample, 0), "AAC decoder"); }
                    finally { Com.Release(ref sample); }
                }
                continue;
            }
            Com.Check(hr, "AAC decoder");
            var data = (float*)Mf.Lock(outBuffer, out int bytes);
            int frames = Math.Min(bytes / 8, pending.Length / 2 - have);
            new ReadOnlySpan<float>(data, frames * 2).CopyTo(pending.AsSpan(have * 2));
            Mf.Unlock(outBuffer);
            have += frames;
            if (have > 0) return true;
        }
    }

    public void Dispose() { Com.Release(ref outBuffer); Com.Release(ref outSample); Com.Release(ref mft); }
}
