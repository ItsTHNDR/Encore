using System.Runtime.ExceptionServices;
using Encore.Interop;
using Encore.Media;

namespace Encore.Edit;

/// <summary>One picture that's ready to be shown. Give it back to where it came from.</summary>
readonly record struct Frame(nint Texture, long Time) { public bool Ok => Texture != 0; }

/// <summary>
/// Decodes a few pictures ahead on a thread of its own, so nobody sees when the drive or the graphics card is slow for a
/// moment. They're copies: a decoder has only a few of its own and waits forever if too many of them are kept.
/// </summary>
sealed class DecodeAhead : IDisposable
{
    const int Most = 6;   // one on screen and five to come: 80 ms at 60 a second
    /// <summary>Times get rounded on the way. This is well under a frame.</summary>
    public const long Close = 20_000;

    readonly Gpu gpu;
    readonly VideoDecoder d;
    readonly long[] order;   // when each picture is shown, sorted
    readonly Thread thread;
    readonly AutoResetEvent go = new(false);
    readonly List<nint> made = [];
    volatile bool closing;

    // Under the lock
    readonly object gate = new();
    readonly Queue<Frame> ready = new();
    readonly Stack<nint> free = new();
    int start = -1, key = -1;         // the full picture to start over from, and the one it started from last
    long wanted, newest = long.MinValue;   // nothing before this one is needed, and how far it got
    bool ended;
    Exception? wrong;

    /// <summary>There's something to take, or nothing more to come.</summary>
    public readonly AutoResetEvent Ready = new(false);

    public DecodeAhead(Gpu gpu, Track video)
    {
        this.gpu = gpu;
        d = new VideoDecoder(gpu, video);
        order = new long[d.Count];
        for (int i = 0; i < order.Length; i++) order[i] = d.TimeOf(i);
        Array.Sort(order);
        thread = new Thread(Work) { IsBackground = true, Name = "Player decoder", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    /// <summary>In 100 ns units of the track.</summary>
    public long Units(long t) => d.Units(t);

    /// <summary>When the picture that's on screen at this moment comes up.</summary>
    public long At(long time)
    {
        if (order.Length == 0) return 0;
        int i = Array.BinarySearch(order, time);
        return order[Math.Max(0, i < 0 ? ~i - 1 : i)];
    }

    /// <summary>Makes this picture the next one. On a long way there, a few others come first, to have something to show.</summary>
    public void Go(long goal)
    {
        lock (gate)
        {
            wanted = goal;
            while (ready.TryPeek(out var f) && f.Time < goal - Close) free.Push(ready.Dequeue().Texture);
            if (ready.TryPeek(out var first) && first.Time < goal + Close) { go.Set(); return; }
            // Going on is quicker than starting over, unless there's a full picture closer by
            int from = d.KeyBefore(goal + Close);
            bool on = ready.Count == 0 && (newest == long.MinValue ? from == key : newest < goal - Close && d.TimeOf(from) <= newest);
            if (!on)
            {
                while (ready.TryDequeue(out var f)) free.Push(f.Texture);
                start = key = from; newest = long.MinValue; ended = false;
            }
        }
        go.Set();
    }

    /// <summary>The next picture, if it's there already. It stays the next one until it's taken.</summary>
    public bool Peek(out Frame f)
    {
        lock (gate)
        {
            if (wrong != null) ExceptionDispatchInfo.Throw(wrong);
            return ready.TryPeek(out f);
        }
    }

    public Frame Take() { lock (gate) return ready.Dequeue(); }
    /// <summary>That was the last one.</summary>
    public bool Ended { get { lock (gate) return ended && ready.Count == 0; } }

    public void GiveBack(ref Frame f)
    {
        if (!f.Ok) return;
        lock (gate) free.Push(f.Texture);
        f = default;
        go.Set();
    }

    void Work()
    {
        Com.RoInitialize(1);
        int since = 0;
        try
        {
            while (!closing)
            {
                int from;
                bool idle;
                lock (gate)
                {
                    from = start; start = -1;
                    idle = from < 0 && (key < 0 || ended || free.Count == 0 && made.Count >= Most);
                }
                if (idle) { go.WaitOne(); continue; }
                if (from >= 0) { d.Start(from); since = 0; }

                using var p = d.Next();
                nint to;
                lock (gate)
                {
                    if (start >= 0) continue;   // somewhere else is wanted by now
                    if (!p.Ok) { ended = true; Ready.Set(); continue; }
                    newest = p.Time;
                    if (p.Time < wanted - Close && ++since % 40 != 0) continue;
                    free.TryPop(out to);
                }
                var like = Gpu.Describe(p.Texture);
                if (to != 0 && Gpu.Describe(to) is var had && (had.Width != like.Width || had.Height != like.Height)) { made.Remove(to); Com.Release(ref to); }
                if (to == 0) made.Add(to = gpu.CreateTexture((int)like.Width, (int)like.Height, like.Format, 0x20));
                gpu.CopyRegion(to, p.Texture, p.Slice);
                lock (gate) if (start >= 0) free.Push(to); else ready.Enqueue(new Frame(to, p.Time));
                Ready.Set();
            }
        }
        catch (Exception e) { lock (gate) wrong = e; Ready.Set(); }
    }

    public void Dispose()
    {
        closing = true;
        go.Set();
        thread.Join();
        d.Dispose();
        foreach (var t in made) { var x = t; Com.Release(ref x); }
        go.Dispose(); Ready.Dispose();
    }
}
