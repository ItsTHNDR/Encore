using System.Runtime.Intrinsics;

namespace Encore.Audio;

/// <summary>Small sound helpers shared by recording, playing and saving edits.</summary>
public static unsafe class Sound
{
    /// <summary>Loudest sample.</summary>
    public static float Peak(float* s, int n)
    {
        var most = Vector256<float>.Zero;
        int i = 0;
        for (; i <= n - 8; i += 8) most = Vector256.Max(most, Vector256.Abs(Vector256.Load(s + i)));
        float m = 0;
        for (int k = 0; k < 8; k++) m = Math.Max(m, most[k]);
        for (; i < n; i++) m = Math.Max(m, Math.Abs(s[i]));
        return m;
    }

    /// <summary>
    /// Several sounds together can get louder than a file can hold. Turns the mix down for that moment instead of
    /// letting it crackle. gain carries over from one call to the next.
    /// </summary>
    public static void Limit(float* mix, int frames, float top, ref float gain)
    {
        float goal = top > 0.98f ? 0.98f / top : 1, start = Math.Min(gain, 1);
        if (goal > start) goal = Math.Min(goal, start + 0.02f);   // back up slowly
        gain = goal;
        if (start == 1 && goal == 1) return;
        for (int i = 0; i < frames; i++)
        {
            float g = i < 128 ? start + (goal - start) * i / 128 : goal;
            mix[i * 2] *= g; mix[i * 2 + 1] *= g;
        }
    }

    /// <summary>Float to 16 bit. n is a multiple of 16.</summary>
    public static void Pcm(float* s, short* d, int n)
    {
        var k = Vector256.Create(32767f);
        for (int i = 0; i < n; i += 16)
            Vector256.NarrowWithSaturation(Vector256.ConvertToInt32(Vector256.Load(s + i) * k), Vector256.ConvertToInt32(Vector256.Load(s + i + 8) * k)).Store(d + i);
    }
}
