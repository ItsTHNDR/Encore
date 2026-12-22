using System.Runtime.InteropServices;
using Encore.Engine;

namespace Encore.App;

/// <summary>Short soft sounds, so you know it worked even when a game hides the popup. Made here, no files.</summary>
public static unsafe class Sounds
{
    [DllImport("winmm.dll")] static extern bool PlaySoundW(byte* sound, nint module, uint flags);
    static readonly Dictionary<NoticeKind, nint> made = [];

    public static void Play(NoticeKind kind)
    {
        (double Hz, double At, double Length)[]? notes = kind switch
        {
            NoticeKind.ReplaySaved or NoticeKind.RecordingSaved => [(784, 0, .16), (1175, .09, .28)],
            NoticeKind.RecordingStarted or NoticeKind.RecordingResumed => [(587, 0, .10), (880, .08, .16)],
            NoticeKind.RecordingPaused => [(880, 0, .10), (587, .08, .16)],
            NoticeKind.Screenshot => [(1568, 0, .05), (1175, .05, .08)],
            NoticeKind.MicMuted => [(440, 0, .12)],
            NoticeKind.MicOn => [(740, 0, .12)],
            NoticeKind.Problem => [(330, 0, .16), (262, .15, .3)],
            _ => null,
        };
        if (notes == null) return;
        lock (made)
        {
            if (!made.TryGetValue(kind, out var wav)) made[kind] = wav = Make(notes);
            PlaySoundW((byte*)wav, 0, 0x0004 | 0x0001 | 0x0002);   // from memory, in the background, no default beep
        }
    }

    static nint Make((double Hz, double At, double Length)[] notes)
    {
        const int rate = 48000;
        int n = (int)(notes.Max(x => x.At + x.Length) * rate) + rate / 50;
        var w = (byte*)NativeMemory.AllocZeroed((nuint)(44 + n * 2));   // kept for as long as the app runs
        void Tag(int at, string t) { for (int i = 0; i < 4; i++) w[at + i] = (byte)t[i]; }
        Tag(0, "RIFF"); *(int*)(w + 4) = 36 + n * 2; Tag(8, "WAVE"); Tag(12, "fmt "); *(int*)(w + 16) = 16; *(short*)(w + 20) = 1; *(short*)(w + 22) = 1;
        *(int*)(w + 24) = rate; *(int*)(w + 28) = rate * 2; *(short*)(w + 32) = 2; *(short*)(w + 34) = 16; Tag(36, "data"); *(int*)(w + 40) = n * 2;
        var s = (short*)(w + 44);
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate, v = 0;
            foreach (var (hz, at, length) in notes)
            {
                double x = t - at;
                if (x < 0 || x > length) continue;
                double shape = Math.Min(1, x / 0.004) * Math.Exp(-5 * x / length) * Math.Min(1, (length - x) / 0.01);
                v += shape * (Math.Sin(2 * Math.PI * hz * x) + 0.25 * Math.Sin(4 * Math.PI * hz * x));
            }
            s[i] = (short)(v * 0.13 * 32767);
        }
        return (nint)w;
    }
}
