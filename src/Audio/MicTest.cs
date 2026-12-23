using Encore.Core;
using Encore.Interop;

namespace Encore.Audio;

/// <summary>
/// Hear yourself the way clips do: records the microphone for five seconds and plays it back, with the noise in it or
/// without. It's only ever in memory, and gone when the settings are closed.
/// </summary>
public sealed unsafe class MicTest : IDisposable
{
    public const int Seconds = 5;
    const int Length = Seconds * Wasapi.Rate;

    readonly object gate = new();
    volatile float[]? plain, clean;
    volatile int turn;   // every start and stop is a new turn, and what's still running from the one before ends

#if SELFTEST
    public (float[]? Plain, float[]? Clean) Got => (plain, clean);
#endif

    public bool Recording { get; private set; }
    public bool Playing { get; private set; }
    /// <summary>Which one is playing, or played last.</summary>
    public bool Cleaned { get; private set; }
    public bool Ready => clean != null;
    /// <summary>What went wrong, in words for the user.</summary>
    public string? Problem { get; private set; }
    /// <summary>How far it is, from 0 to 1.</summary>
    public double Part { get; private set; }
    /// <summary>How loud the last moment was, with the volume.</summary>
    public float Level { get; private set; }
    /// <summary>The mic volume from the settings. Can change while it plays.</summary>
    public float Volume { get; set; } = 1;

    /// <summary>Records, then plays it the way clips have it.</summary>
    public void Record(string? chosen, Func<bool> cleaned)
    {
        Begin(record: true, mine =>
        {
            float[] d = new float[Length * 2], c = new float[Length * 2];
            int have = -Wasapi.Rate / 5, done = 0;   // some mics crackle when they're switched on
            // In a clip the noise is long known by the time somebody talks. So here it's listened to twice: now, and for real after.
            bool real = false;
            float loudest = 0;
            var cleaner = new NoiseCleaner((p, n, _, _) =>
            {
                if (!real) return;
                new ReadOnlySpan<float>(p, n * 2).CopyTo(c.AsSpan(done * 2));
                done += n;
            });
            var id = Wasapi.Pick(chosen);
            if (id == null) return "No microphone found";
            using (var mic = Wasapi.OpenMicrophone(id))
            {
                long until = Clock.Now + (Seconds + 3) * Clock.Second;
                while (have < Length)
                {
                    if (turn != mine) return null;
                    if (Clock.Now > until) return "The microphone sends nothing";
                    float most = 0;
                    mic.Read((p, n, _, _) =>
                    {
                        int skip = Math.Clamp(-have, 0, n), k = Math.Min(n - skip, Length - Math.Max(have, 0));
                        if (p != null && k > 0)
                        {
                            new ReadOnlySpan<float>(p + skip * 2, k * 2).CopyTo(d.AsSpan(Math.Max(have, 0) * 2));
                            most = Math.Max(most, Sound.Peak(p + skip * 2, k * 2));
                            cleaner.Push(p + skip * 2, k, 0, false);
                        }
                        have += n;
                    });
                    loudest = Math.Max(loudest, most);
                    Level = Math.Max(most * Volume, Level * 0.8f);
                    Part = Math.Clamp(have / (double)Length, 0, 1);
                    Thread.Sleep(15);
                }
            }
            if (loudest < 1e-4f)
            {
                // Muted with the button on the mic, it still sends sound. There's just nothing in it.
                lock (gate) if (turn == mine) plain = clean = null;
                return "Only silence came from the microphone. Is it muted?";
            }
            cleaner.Flush();
            real = true;
            fixed (float* p = d) cleaner.Push(p, Length, 0, false);
            cleaner.Flush();
            lock (gate)
            {
                if (turn != mine) return null;
                (plain, clean) = (d, c);
                Play(cleaned());
            }
            return null;
        });
    }

    public void Play(bool cleaned)
    {
        if ((cleaned ? clean : plain) is not { } d) return;
        Cleaned = cleaned;
        Begin(record: false, mine =>
        {
            int at = 0;   // what the speakers have been given, with the silence after the end
            float limit = 1;
            using var speakers = new Speakers();
            void Fill(float* to, int n)
            {
                float v = Volume;
                for (int i = 0, k = Math.Min(n, Length - at) * 2; i < k; i++) to[i] = d[at * 2 + i] * v;
                Sound.Limit(to, n, Sound.Peak(to, n * 2), ref limit);
                at += n;
            }
            speakers.Write(Fill);
            speakers.Start();
            while (turn == mine)
            {
                int now = at - speakers.Waiting;
                if (now >= Length) return null;
                Part = now / (double)Length;
                float most = 0;
                for (int i = Math.Max(0, now - Wasapi.Rate / 40) * 2; i < now * 2; i++) most = Math.Max(most, Math.Abs(d[i]));
                Level = most * Volume;
                Thread.Sleep(10);
                speakers.Write(Fill);
            }
            return null;
        });
    }

    void Begin(bool record, Func<int, string?> work)
    {
        int mine;
        lock (gate)
        {
            mine = ++turn;
            Problem = null; Part = 0; Level = 0;
            (Recording, Playing) = (record, !record);
        }
        new Thread(() =>
        {
            Com.RoInitialize(1);
            using var _ = new OnTime("Audio");
            string? problem = null;
            try { problem = work(mine); }
            catch (Exception e)
            {
                Log.Error("Mic test", e);
                problem = !record ? "The speakers didn't open" : e is NativeError { Code: unchecked((int)0x80070005) } ? "Windows is blocking the mic for desktop apps" : "The microphone didn't open";
            }
            lock (gate) if (turn == mine) { Stop(); Problem = problem; }
        }) { IsBackground = true, Name = "Mic test" }.Start();
    }

    public void Stop()
    {
        lock (gate)
        {
            turn++;
            (Recording, Playing, Level) = (false, false, 0);
        }
    }

    /// <summary>Stops, and forgets what was recorded.</summary>
    public void Dispose() { lock (gate) { Stop(); plain = clean = null; Problem = null; } }
}
