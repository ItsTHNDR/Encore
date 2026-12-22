using System.Buffers.Binary;
using System.Text;

namespace Encore.Media;

/// <summary>Builds the nested boxes an MP4 file is made of. All numbers are big-endian.</summary>
public sealed class Boxes
{
    byte[] buf = new byte[64 << 10];
    int len;

    public int Length => len;
    public ReadOnlySpan<byte> Written => buf.AsSpan(0, len);
    public byte[] ToArray() => Written.ToArray();

    Span<byte> Room(int n)
    {
        if (len + n > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, len + n));
        var s = buf.AsSpan(len, n);
        len += n;
        return s;
    }

    public Boxes U8(int v) { Room(1)[0] = (byte)v; return this; }
    public Boxes U16(int v) { BinaryPrimitives.WriteUInt16BigEndian(Room(2), (ushort)v); return this; }
    public Boxes U32(long v) { BinaryPrimitives.WriteUInt32BigEndian(Room(4), unchecked((uint)v)); return this; }
    public Boxes U64(long v) { BinaryPrimitives.WriteInt64BigEndian(Room(8), v); return this; }
    public Boxes Bytes(ReadOnlySpan<byte> b) { b.CopyTo(Room(b.Length)); return this; }
    public Boxes Zero(int n) { Room(n).Clear(); return this; }
    public Boxes Tag(string t) { for (int i = 0; i < 4; i++) U8(t[i]); return this; }
    public Boxes Text(string s) => Bytes(Encoding.UTF8.GetBytes(s));

    public Boxes Box(string type, Action inside)
    {
        int at = len;
        U32(0).Tag(type);
        inside();
        Patch32(at, len - at);
        return this;
    }

    /// <summary>A box that starts with a version and flags.</summary>
    public Boxes Full(string type, int version, int flags, Action inside) => Box(type, () => { U32((uint)version << 24 | (uint)flags); inside(); });

    public void Patch32(int at, long v) => BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(at), unchecked((uint)v));
}
