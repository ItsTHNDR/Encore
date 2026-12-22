using Encore.Interop;

namespace Encore.Core;

/// <summary>One clock for everything: pictures and sound are both placed on it, which is what keeps them in sync.</summary>
public static class Clock
{
    public const long Second = 10_000_000;
    /// <summary>When this process started, in 100 ns units.</summary>
    public static readonly long Epoch = Win32.Now;
    /// <summary>100 ns units since the start.</summary>
    public static long Now => Win32.Now - Epoch;
    /// <summary>Position in 48 kHz sound for a time since the start, and back.</summary>
    public static long ToSamples(long t) => (long)Math.Floor(t * 0.0048);
    public static long FromSamples(long s) => s * 625 / 3;
    /// <summary>Undoes FromSamples exactly.</summary>
    public static long NearestSample(long t) => (t * 3 + 312) / 625;
    public static DateTime ToLocal(long t) => DateTime.Now.AddTicks(t - Now);
}
