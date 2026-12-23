namespace Encore.Media;

/// <summary>What's on the keyboard and mouse overlay. The numbers are in saved clips, so they stay as they are.</summary>
public enum OverlayKey
{
    Tilde, D1, D2, D3, D4, D5, Tab, Q, W, E, R, T, A, S, D, F, G, Shift, Z, X, C, V, B, Ctrl, Alt, Space,
    Left, Right, Middle, Back, Forward, WheelUp, WheelDown,
}

public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>
/// Which keys and mouse buttons were down at any moment of a clip. It's kept inside the file in a corner of its own, not
/// in the picture: other players don't see it, and Encore can still move it or leave it out.
/// </summary>
public sealed class KeyTrack
{
    /// <summary>The name of its box in the file.</summary>
    public const string Box = "enkm";
    const byte Version = 1;

    /// <summary>Where it was set to be when the clip was made.</summary>
    public Corner Corner = Corner.BottomLeft;
    /// <summary>From this moment of the file (in ms) on, these are down: one bit per OverlayKey.</summary>
    public readonly List<(long At, ulong Down)> Changes = [];

    public static ulong Bit(OverlayKey k) => 1UL << (int)k;
    /// <summary>Every key there is.</summary>
    public const ulong All = (1UL << (int)OverlayKey.WheelDown + 1) - 1;

    /// <summary>What's down at this moment.</summary>
    public ulong At(double seconds)
    {
        long ms = (long)Math.Floor(seconds * 1000 + 0.5);
        int a = 0, b = Changes.Count;
        while (a < b) { int m = (a + b) / 2; if (Changes[m].At <= ms) a = m + 1; else b = m; }
        return a == 0 ? 0 : Changes[a - 1].Down;
    }

    /// <summary>Everything that was down at some point between these two, however short.</summary>
    public ulong During(double from, double to)
    {
        ulong all = At(from);
        long a = (long)Math.Floor(from * 1000 + 0.5), b = (long)Math.Floor(to * 1000 + 0.5);
        for (int i = Changes.FindIndex(c => c.At > a); i >= 0 && i < Changes.Count && Changes[i].At < b; i++) all |= Changes[i].Down;
        return all;
    }

    /// <summary>Adds a change. Only what's really new is kept.</summary>
    public void Add(long ms, ulong down)
    {
        if (Changes.Count > 0 && Changes[^1].Down == down) return;
        if (Changes.Count > 0 && Changes[^1].At >= ms) Changes[^1] = (Changes[^1].At, down); else Changes.Add((ms, down));
    }

    /// <summary>The box's contents, from this change on.</summary>
    public byte[] ToBytes(int first = 0)
    {
        var b = new List<byte>(16 + (Changes.Count - first) * 4) { Version, (byte)Corner };
        void Number(ulong v) { while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; } b.Add((byte)v); }
        long at = 0;
        for (int i = first; i < Changes.Count; i++) { Number((ulong)(Changes[i].At - at)); Number(Changes[i].Down); at = Changes[i].At; }
        return [.. b];
    }

    /// <summary>Reads a box's contents, after what's in here already. False if it's from a newer Encore or damaged.</summary>
    public bool Read(ReadOnlySpan<byte> b)
    {
        if (b.Length < 2 || b[0] != Version || b[1] > 3) return false;
        Corner = (Corner)b[1];
        int p = 2;
        static bool Number(ReadOnlySpan<byte> b, ref int p, out ulong v)
        {
            v = 0;
            for (int s = 0; p < b.Length && s < 64; s += 7) { byte x = b[p++]; v |= (ulong)(x & 0x7F) << s; if (x < 0x80) return true; }
            return false;
        }
        for (long at = 0; p < b.Length;)
        {
            if (!Number(b, ref p, out var step) || !Number(b, ref p, out var down) || step > int.MaxValue) return false;
            at += (long)step;
            Add(at, down);
        }
        return true;
    }
}
