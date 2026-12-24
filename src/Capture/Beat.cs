using Encore.Core;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// The refreshes of the monitor a window is on: how far apart they are and when the next ones come. Watched from a
/// thread of its own a few times a second, so nobody who asks has to wait for one.
/// </summary>
public sealed unsafe class Beat : IDisposable
{
    static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    [System.Runtime.InteropServices.DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(Guid* iid, nint* factory);

    readonly nint window;
    readonly Thread thread;
    readonly ManualResetEvent stop = new(false);
    readonly AutoResetEvent wake = new(false);
    readonly Queue<long> times = new();
    readonly object gate = new();
    volatile bool on;
    nint output, monitor;
    long at, period;

    public Beat(nint window)
    {
        this.window = window;
        thread = new Thread(Watch) { IsBackground = true, Name = "Refreshes", Priority = ThreadPriority.Highest };
        thread.Start();
    }

    /// <summary>Only watched while somebody needs it.</summary>
    public bool On { get => on; set { if (on == value) return; on = value; if (value) wake.Set(); } }

    /// <summary>How long one refresh takes, in 100 ns units. 0 while that isn't known, or if they don't come at a steady pace.</summary>
    public long Period { get { lock (gate) return at == 0 ? 0 : period; } }

    /// <summary>The refresh nearest to this moment. The moment itself if there's no steady pace.</summary>
    public long Near(long time)
    {
        lock (gate) return at == 0 ? time : at + (long)Math.Round((time - at) / (double)period) * period;
    }

    void Watch()
    {
        int lost = 0;
        while (!stop.WaitOne(0))
        {
            if (!on) { lock (gate) { times.Clear(); at = 0; } WaitHandle.WaitAny([stop, wake]); continue; }
            try
            {
                var m = Win32.MonitorFromWindow(window, 2);
                if (m != monitor || output == 0 || lost > 20) { Find(m); lost = 0; }   // no beat for a while: maybe it was set to another speed
                if (output != 0 && ((delegate* unmanaged<nint, int>)Com.Vt(output)[10])(output) >= 0) Note(Clock.Now);   // WaitForVBlank
                else { Com.Release(ref output); lock (gate) at = 0; }
            }
            catch (NativeError e) { Log.Write($"Refreshes: {e.Message}"); lock (gate) at = 0; }
            lost = Period == 0 ? lost + 1 : 0;
            stop.WaitOne(times.Count < 4 ? 20 : 230);
        }
        Com.Release(ref output);
    }

    /// <summary>One refresh just happened, or a moment ago: waking up takes a bit.</summary>
    void Note(long now)
    {
        lock (gate)
        {
            if (period == 0) { at = 0; return; }
            times.Enqueue(now);
            while (times.Count > 12) times.Dequeue();
            if (times.Count < 3) return;
            // The earliest one is right, the others were noticed late
            long first = long.MaxValue, last = long.MinValue;
            foreach (var t in times) { long off = t - now - (long)Math.Round((t - now) / (double)period) * period; first = Math.Min(first, off); last = Math.Max(last, off); }
            // All over the place: the monitor waits for pictures instead of the other way around (G-Sync), or it's off
            at = last - first > period / 3 ? 0 : now + first;
        }
    }

    void Find(nint m)
    {
        Com.Release(ref output);
        lock (gate) { times.Clear(); at = 0; period = 0; }
        monitor = m;
        nint factory = 0;
        fixed (Guid* g = &IidFactory1) Com.Check(CreateDXGIFactory1(g, &factory), "CreateDXGIFactory1");
        try
        {
            var desc = stackalloc byte[96];
            for (uint i = 0; output == 0; i++)
            {
                nint a = 0;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(factory)[12])(factory, i, &a) < 0) break;   // EnumAdapters1
                for (uint k = 0; output == 0; k++)
                {
                    nint o = 0;
                    if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Vt(a)[7])(a, k, &o) < 0) break;   // EnumOutputs
                    ((delegate* unmanaged<nint, byte*, int>)Com.Vt(o)[7])(o, desc);                          // GetDesc
                    if (*(nint*)(desc + 88) == m) { output = o; double hz = Monitors.Rate(new string((char*)desc)); lock (gate) period = hz > 10 ? (long)Math.Round(Clock.Second / hz) : 0; }
                    else Com.Release(ref o);
                }
                Com.Release(ref a);
            }
        }
        finally { Com.Release(ref factory); }
    }

    public void Dispose() { stop.Set(); wake.Set(); if (thread.Join(1000)) { stop.Dispose(); wake.Dispose(); } }
}
