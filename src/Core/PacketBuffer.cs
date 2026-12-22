using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Encore.Core;

/// <summary>How a video stream looks. Two pieces of video can go in one file only if this matches.</summary>
public sealed record VideoFormat(int Width, int Height, int Fps, bool Hevc, byte[] Header)
{
    public bool Same(VideoFormat? o) => o != null && Width == o.Width && Height == o.Height && Fps == o.Fps && Hevc == o.Hevc && Header.AsSpan().SequenceEqual(o.Header);
}

/// <summary>A piece of memory full of finished video or sound. Shared between the replay buffer and files being saved.</summary>
public sealed unsafe class Block(int capacity, ReplayMemory owner)
{
    public const int Size = 4 << 20;

    int refs = 1, pins;
    byte* memory = (byte*)NativeMemory.Alloc((nuint)capacity);
    int slot = -1;
    public int Used;
    public int Capacity => capacity;
    public bool InMemory => memory != null;

    /// <summary>Only for the thread filling it.</summary>
    public byte* Tail => memory + Used;

    internal bool OnlyHolder => Volatile.Read(ref refs) == 1;

    public void AddRef() => Interlocked.Increment(ref refs);

    public void Release()
    {
        if (Interlocked.Decrement(ref refs) != 0) return;
        lock (this)
        {
            if (memory != null) { NativeMemory.Free(memory); memory = null; owner.Freed(capacity); }
            if (slot >= 0) { owner.FreeSlot(slot); slot = -1; }
        }
    }

    /// <summary>Calls use with the block's bytes, reading them back from disk if they were moved there.</summary>
    public void Read(int offset, int size, Action<nint> use)
    {
        byte* p = null;
        lock (this) if (memory != null) { pins++; p = memory; }
        if (p != null)
        {
            try { use((nint)(p + offset)); }
            finally { lock (this) if (--pins == 0 && slot >= 0) DropMemory(); }
            return;
        }
        var tmp = (byte*)NativeMemory.Alloc((nuint)size);
        try { owner.ReadSlot(slot, offset, new Span<byte>(tmp, size)); use((nint)tmp); }
        finally { NativeMemory.Free(tmp); }
    }

    /// <summary>Moves the contents to disk. The caller holds a reference and nobody writes to it any more.</summary>
    internal bool MoveToDisk()
    {
        int s = owner.TakeSlot();
        try { owner.WriteSlot(s, new ReadOnlySpan<byte>(memory, Used)); }
        catch { owner.FreeSlot(s); throw; }
        lock (this)
        {
            slot = s;
            if (pins == 0) DropMemory();
        }
        return true;
    }

    void DropMemory()
    {
        if (memory == null) return;
        NativeMemory.Free(memory);
        memory = null;
        owner.Freed(capacity);
    }
}

/// <summary>
/// Hands out memory for the replay and keeps it within a limit. Long replays don't fit: then the oldest part moves to a
/// temporary file, which Windows deletes by itself when the app ends, even after a crash.
/// </summary>
public sealed class ReplayMemory : IDisposable
{
    readonly long limit;
    readonly string folder;
    readonly Queue<Block> full = [];
    readonly Stack<int> freeSlots = [];
    readonly object gate = new();
    readonly AutoResetEvent work = new(false);
    readonly Thread mover;
    SafeFileHandle? file;
    int slots;
    long used;
    volatile bool stopping;

    public long InMemory => Interlocked.Read(ref used);
    public long OnDisk { get { lock (gate) return (long)(slots - freeSlots.Count) * Block.Size; } }
    /// <summary>The temporary file can't be written (disk full?), so the replay is shorter than it should be.</summary>
    public volatile bool DiskProblem;
    long tryAgain;
    public long Limit => limit;

    public ReplayMemory(long limitBytes, string tempFolder)
    {
        limit = limitBytes; folder = tempFolder;
        mover = new Thread(Move) { IsBackground = true, Name = "Replay to disk", Priority = ThreadPriority.BelowNormal };
        mover.Start();
    }

    /// <summary>An eighth of the PC's memory, at least 512 MB and at most 4 GB.</summary>
    public static long DefaultLimit()
    {
        var m = new Interop.Win32.MEMORYSTATUSEX { Length = 64 };
        Interop.Win32.GlobalMemoryStatusEx(ref m);
        return (long)Math.Clamp(m.TotalPhys / 8, 512ul << 20, 4ul << 30);
    }

    public Block New(int atLeast)
    {
        int size = Math.Max(Block.Size, atLeast);
        Interlocked.Add(ref used, size);
        return new Block(size, this);
    }

    /// <summary>Nothing more will be written to this block, so it may move to disk.</summary>
    public void Seal(Block b)
    {
        if (b.Capacity != Block.Size) return;
        b.AddRef();
        lock (gate) full.Enqueue(b);
        if (InMemory > limit) work.Set();
    }

    /// <summary>True when the replay has to be cut short to stay within bounds, because the disk isn't taking it.</summary>
    public bool Overflowing
    {
        get
        {
            if (!DiskProblem || InMemory <= limit || Clock.Now > Interlocked.Read(ref tryAgain)) return false;
            Sweep();
            return InMemory > limit;
        }
    }

    void Move()
    {
        while (true)
        {
            work.WaitOne(2000);
            if (stopping) break;
            Sweep();
            if (DiskProblem && InMemory < limit * 9 / 10) DiskProblem = false;   // fits without the disk now
            while (InMemory > limit && !stopping && (!DiskProblem || Clock.Now > Interlocked.Read(ref tryAgain)))
            {
                Block? b;
                lock (gate) full.TryDequeue(out b);
                if (b == null) break;
                try { b.MoveToDisk(); DiskProblem = false; }
                catch (Exception e)
                {
                    if (!DiskProblem) Log.Error("Moving the replay to disk", e);
                    Interlocked.Exchange(ref tryAgain, Clock.Now + 60 * Clock.Second);
                    DiskProblem = true;
                }
                b.Release();
            }
        }
        lock (gate) { foreach (var b in full) b.Release(); full.Clear(); }
        file?.Dispose();
    }

    /// <summary>Blocks the replay already forgot are only held by our queue: let them go.</summary>
    void Sweep()
    {
        lock (gate)
            for (int i = full.Count; i > 0; i--)
            {
                var b = full.Dequeue();
                if (b.OnlyHolder) b.Release(); else full.Enqueue(b);
            }
    }

    internal void Freed(int bytes) => Interlocked.Add(ref used, -bytes);

    internal int TakeSlot() { lock (gate) return freeSlots.TryPop(out var s) ? s : slots++; }
    internal void FreeSlot(int s) { lock (gate) freeSlots.Push(s); }

    internal void WriteSlot(int slot, ReadOnlySpan<byte> data)
    {
        if (file == null)
        {
            Directory.CreateDirectory(folder);
            foreach (var old in Directory.GetFiles(folder, "replay-*.tmp")) try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            file = File.OpenHandle(Path.Combine(folder, $"replay-{Environment.ProcessId}.tmp"), FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);
        }
        RandomAccess.Write(file, data, (long)slot * Block.Size);
    }

    internal void ReadSlot(int slot, int offset, Span<byte> into)
    {
        long at = (long)slot * Block.Size + offset;
        while (into.Length > 0)
        {
            int n = RandomAccess.Read(file!, into, at);
            if (n <= 0) throw new EndOfStreamException("The replay's temporary file is cut short");
            into = into[n..]; at += n;
        }
    }

    public void Dispose() { stopping = true; work.Set(); mover.Join(3000); }
}

/// <summary>One finished video frame or piece of sound, somewhere in a block.</summary>
public readonly record struct Packet(Block Block, int Offset, int Size, long Time, int Track, bool Key, VideoFormat? Format);

/// <summary>The last few minutes of one monitor's video, or of all the sound. Old packets fall off the end.</summary>
public sealed unsafe class PacketBuffer(ReplayMemory memory) : IDisposable
{
    readonly object gate = new();
    Packet[] ring = new Packet[4096];
    int head, count;
    Block? current;

    public int Count { get { lock (gate) return count; } }
    public long Bytes { get; private set; }

    ref Packet At(int i) => ref ring[(head + i) & (ring.Length - 1)];

    /// <summary>Room for size bytes to write a packet into, in place.</summary>
    public byte* Reserve(int size)
    {
        if (current == null || current.Capacity - current.Used < size)
        {
            var old = current;
            current = memory.New(size);
            if (old != null) { memory.Seal(old); old.Release(); }
        }
        return current.Tail;
    }

    /// <summary>Adds what was just written into the reserved room.</summary>
    public Packet Commit(int size, long time, int track, bool key, VideoFormat? format)
    {
        var packet = new Packet(current!, current!.Used, size, time, track, key, format);
        var b = current!;
        b.Used += size;
        b.AddRef();
        lock (gate)
        {
            if (count == ring.Length)
            {
                var bigger = new Packet[ring.Length * 2];
                for (int i = 0; i < count; i++) bigger[i] = At(i);
                ring = bigger; head = 0;
            }
            ring[(head + count++) & (ring.Length - 1)] = packet;
            Bytes += size;
        }
        return packet;
    }

    public void Add(ReadOnlySpan<byte> data, long time, int track, bool key = true)
    {
        data.CopyTo(new Span<byte>(Reserve(data.Length), data.Length));
        Commit(data.Length, time, track, key, null);
    }

    /// <summary>Forgets everything not needed to play from this moment on. Video keeps the full picture before it.</summary>
    public void TrimBefore(long time)
    {
        lock (gate)
        {
            int drop = 0;
            for (int i = 0; i < count; i++)
            {
                ref var p = ref At(i);
                if (p.Time > time) break;
                if (p.Key) drop = i;
            }
            Drop(drop);
        }
    }

    /// <summary>Forgets the oldest stretch, up to the next full picture.</summary>
    public void DropOldest()
    {
        lock (gate)
        {
            int i = 1;
            while (i < count && !At(i).Key) i++;
            Drop(Math.Min(i, count));
        }
    }

    void Drop(int n)
    {
        for (int i = 0; i < n; i++)
        {
            ref var p = ref At(i);
            Bytes -= p.Size;
            p.Block.Release();
            p = default;
        }
        head = (head + n) & (ring.Length - 1);
        count -= n;
    }

    /// <summary>
    /// Everything from the last full picture at or before from, up to to. The packets stay valid until handed to
    /// Release, no matter what happens to the buffer meanwhile.
    /// </summary>
    public Packet[] Take(long from, long to)
    {
        lock (gate)
        {
            int start = 0, end = count;
            for (int i = 0; i < count; i++)
            {
                ref var p = ref At(i);
                if (p.Time <= from && p.Key) start = i;
                if (p.Time > to) { end = i; break; }
            }
            var list = new Packet[Math.Max(0, end - start)];
            for (int i = 0; i < list.Length; i++) { list[i] = At(start + i); list[i].Block.AddRef(); }
            return list;
        }
    }

    public static void Release(Packet[] packets) { foreach (var p in packets) p.Block.Release(); }

    public long NewestTime { get { lock (gate) return count == 0 ? long.MinValue : At(count - 1).Time; } }
    public long OldestTime { get { lock (gate) return count == 0 ? long.MaxValue : At(0).Time; } }

    public void Clear() { lock (gate) Drop(count); }

    public void Dispose()
    {
        Clear();
        current?.Release();
        current = null;
    }
}
