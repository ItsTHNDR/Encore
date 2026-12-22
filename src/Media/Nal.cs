namespace Encore.Media;

/// <summary>
/// Video encoders put a start code before each piece of a frame; MP4 wants its length there instead. Also builds the
/// decoder setup block that goes in the file once.
/// </summary>
public static unsafe class Nal
{
    /// <summary>Extra room a converted frame may need.</summary>
    public const int Slack = 256;

    /// <summary>Copies a frame, start codes replaced by lengths. Returns the new size.</summary>
    public static int ToLengths(byte* src, int size, byte* dst)
    {
        byte* o = dst;
        foreach (var (at, len) in Split(src, size))
        {
            o[0] = (byte)(len >> 24); o[1] = (byte)(len >> 16); o[2] = (byte)(len >> 8); o[3] = (byte)len;
            Buffer.MemoryCopy(src + at, o + 4, len, len);
            o += 4 + len;
        }
        return (int)(o - dst);
    }

    public static List<(int At, int Length)> Split(byte* p, int size)
    {
        var list = new List<(int, int)>(2);
        var s = new ReadOnlySpan<byte>(p, size);
        int start = Next(s, 0, out int codeLength);
        while (start >= 0)
        {
            int body = start + codeLength;
            int next = Next(s, body, out int nextCode);
            int end = next < 0 ? size : next;
            if (end > body) list.Add((body, end - body));
            start = next; codeLength = nextCode;
        }
        return list;
    }

    static int Next(ReadOnlySpan<byte> s, int from, out int length)
    {
        int i = s[from..].IndexOf("\0\0\u0001"u8);
        length = 3;
        if (i < 0) return -1;
        i += from;
        if (i > from && s[i - 1] == 0) { length = 4; return i - 1; }
        return i;
    }

    static List<byte[]> Parts(byte[] header)
    {
        var l = new List<byte[]>();
        fixed (byte* p = header) foreach (var (at, n) in Split(p, header.Length)) l.Add(header.AsSpan(at, n).ToArray());
        return l;
    }

    /// <summary>The "avcC" contents for an H.264 stream.</summary>
    public static byte[] Avc(byte[] header)
    {
        var parts = Parts(header);
        var sps = parts.First(n => (n[0] & 31) == 7);
        var pps = parts.First(n => (n[0] & 31) == 8);
        var b = new List<byte> { 1, sps[1], sps[2], sps[3], 0xFF, 0xE1, (byte)(sps.Length >> 8), (byte)sps.Length };
        b.AddRange(sps);
        b.AddRange([1, (byte)(pps.Length >> 8), (byte)pps.Length]);
        b.AddRange(pps);
        if (sps[1] is 100 or 110 or 122 or 144) b.AddRange([0xFD, 0xF8, 0xF8, 0]);   // 4:2:0, 8 bit
        return [.. b];
    }

    /// <summary>The "hvcC" contents for an HEVC stream.</summary>
    public static byte[] Hevc(byte[] header)
    {
        var parts = Parts(header).Where(n => (n[0] >> 1 & 63) is 32 or 33 or 34).ToList();
        var sps = Unescape(parts.First(n => (n[0] >> 1 & 63) == 33));
        var b = new List<byte> { 1 };
        b.AddRange(sps.AsSpan(3, 12));   // profile, tier, level
        b.AddRange([0xF0, 0, 0xFC, 0xFD, 0xF8, 0xF8, 0, 0, 0x0F, (byte)parts.GroupBy(n => n[0] >> 1 & 63).Count()]);
        foreach (var g in parts.GroupBy(n => n[0] >> 1 & 63))
        {
            b.AddRange([(byte)(0x80 | g.Key), 0, (byte)g.Count()]);
            foreach (var n in g) { b.AddRange([(byte)(n.Length >> 8), (byte)n.Length]); b.AddRange(n); }
        }
        return [.. b];
    }

    static byte[] Unescape(byte[] n)
    {
        var o = new List<byte>(n.Length);
        for (int i = 0, zeros = 0; i < n.Length; i++)
        {
            if (zeros >= 2 && n[i] == 3) { zeros = 0; continue; }
            zeros = n[i] == 0 ? zeros + 1 : 0;
            o.Add(n[i]);
        }
        return [.. o];
    }
}
