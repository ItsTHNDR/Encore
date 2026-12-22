using Encore.Core;
using Encore.Interop;

namespace Encore.Capture;

/// <summary>
/// The newest picture of a monitor, whichever way works. Normally that's ScreenCapture. If that goes quiet although the
/// screen moves, the second way takes over until the first one is back.
/// </summary>
public sealed class ScreenView : IDisposable
{
    /// <summary>For tests: pretend the normal way went blind.</summary>
    public static volatile bool Deaf;

    readonly Gpu gpu;
    readonly MonitorInfo monitor;
    readonly bool cursor;
    readonly long interval;
    ScreenCapture screen;
    ScreenDuplicate? second;
    bool any, blind;      // blind: only the second way sees something
    int hits;             // how often the one that isn't in use saw something lately
    int quietFor = 10;    // seconds without anything new before the normal way is set up from scratch
    long began, lastNew, lastHits, nextTry;

    public ScreenView(Gpu gpu, MonitorInfo monitor, bool cursor, long interval)
    {
        this.gpu = gpu; this.monitor = monitor; this.cursor = cursor; this.interval = interval;
        screen = new ScreenCapture(gpu, monitor.Handle, cursor, interval);
        began = lastNew = Clock.Now;
    }

    static void Ignore(nint texture, int width, int height, long time) { }

    /// <summary>Hands the newest picture to draw, valid only inside the call. False if nothing changed since last time.</summary>
    public bool TakeLatest(Action<nint, int, int, long> draw)
    {
        long now = Clock.Now;
        bool seen = !Deaf && screen.TakeLatest(blind ? Ignore : draw);
        if (blind)
        {
            // Back to the normal way when that sees things regularly again, or when this one has nothing to show either
            if (now - lastHits > Clock.Second) { lastHits = now; hits = 0; }
            if (seen) hits++;
            if (hits > 10 || now - lastNew > 5 * Clock.Second)
            {
                Log.Write($"Video {monitor.Device}: back to normal capture");
                blind = false;
                Again(now);
                return false;
            }
            if (!Second(draw, now)) return false;
            lastNew = now;
            return true;
        }
        if (seen)
        {
            if (now - began > Clock.Second / 2) quietFor = 10;   // the first picture of a new capture isn't news
            any = true; lastNew = now; hits = 0;
            if (second != null) { second.Dispose(); second = null; }
            return true;
        }
        // Most of the time the screen really is still. But if the second way sees it move, it isn't.
        if (now - lastNew > 3 * Clock.Second / 2 && Second(hits >= 2 || !any ? draw : Ignore, now) && ++hits > 2)
        {
            Log.Write($"Video {monitor.Device}: normal capture doesn't see this, using the second way");
            blind = any = true; lastNew = lastHits = now; hits = 0;
            return true;
        }
        // It has been known to go deaf after sleep or a mode change, and the second way can't always tell
        if (now - lastNew > quietFor * Clock.Second) { quietFor = Math.Min(quietFor * 2, 60); Again(now); }
        return false;
    }

    /// <summary>Sets the normal way up from scratch. It always starts with a picture.</summary>
    void Again(long now)
    {
        second?.Dispose(); second = null;
        screen.Dispose();
        screen = new ScreenCapture(gpu, monitor.Handle, cursor, interval);
        began = lastNew = now; hits = 0;
    }

    bool Second(Action<nint, int, int, long> draw, long now)
    {
        try
        {
            if (second != null) return second.TakeLatest(draw);
            if (now < nextTry) return false;
            nextTry = now + 3 * Clock.Second;
            second = ScreenDuplicate.TryOpen(gpu, monitor.Device);
            if (second?.TakeLatest(any ? Ignore : draw) == true) any = true;   // what's on screen already isn't news
        }
        catch (NativeError) { second?.Dispose(); second = null; nextTry = now + Clock.Second / 2; }   // Windows took it away: another mode or desktop
        return false;
    }

    public void Dispose() { second?.Dispose(); screen.Dispose(); }
}
