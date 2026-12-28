using Encore.Interop;

namespace Encore.Audio;

/// <summary>
/// Which processes to listen to. Windows hands over what a process plays together with what the ones it started play, but
/// not what those started in turn. And whenever another one of them starts or stops to play, there's a hole of 50 ms in all of
/// it. So it's best to listen to exactly the ones with the sound, not to the main process of a browser or of Discord.
/// </summary>
static class Family
{
    public sealed class Plan
    {
        /// <summary>The processes to listen to, with their tracks.</summary>
        public readonly Dictionary<uint, int> Open = [];
        /// <summary>Through which of those someone is heard.</summary>
        public readonly Dictionary<uint, uint> Home = [];
        /// <summary>
        /// Who is in the sound of someone above them too, although both are listened to. That's sure for the ones it started
        /// itself. Those further down never were in there, but Windows calls it "the process tree", so better have a look.
        /// </summary>
        public readonly List<(uint Who, uint In, bool Sure)> Also = [];
    }

#if SELFTEST
    /// <summary>Tests can act as if everyone was further down. Then those further down are in there.</summary>
    public static bool Far;
#endif

    /// <summary>
    /// who: everyone with sound. mute: those who haven't played anything yet. open: who is listened to already.
    /// each: nobody is heard through someone else, so it's known what everyone plays by themselves.
    /// </summary>
    public static Plan Listen(Dictionary<uint, ProcessInfo> all, HashSet<uint> who, HashSet<uint> mute, HashSet<uint> open, Func<ProcessInfo, int> trackOf, bool each)
    {
        var plan = new Plan();
        bool Above(uint pid) => who.Any(x => x != pid && all.IsInside(all[x], pid));
        bool Started(ProcessInfo p, ProcessInfo x)
        {
#if SELFTEST
            if (Far) return false;
#endif
            return all.ParentOf(x)?.Pid == p.Pid;
        }

        // Steam and many other launchers always have sound open without ever playing any. All they'd have is the games they started
        var some = who.Where(x => !mute.Contains(x) || !Above(x)).Select(x => all[x]).OrderBy(p => p.Created).ThenBy(p => p.Pid).ToArray();
        foreach (var p in some)   // parents first
        {
            if (plan.Home.ContainsKey(p.Pid)) continue;
            plan.Open[p.Pid] = trackOf(p);
            plan.Home[p.Pid] = p.Pid;
            bool alone = !each;                      // to take p out of someone else's sound, it must be clear what p plays by itself
            var up = all.ParentOf(p);
            for (int i = 0; i < 64 && up is { } u; i++, up = all.ParentOf(u)) if (plan.Open.ContainsKey(u.Pid)) { plan.Also.Add((p.Pid, u.Pid, Started(u, p))); alone = false; }
            if (alone) foreach (var x in some) if (Started(p, x) && trackOf(x) == trackOf(p)) plan.Home[x.Pid] = p.Pid;
        }

        // Keep listening to a program that went quiet: opening it again would cost the start of its next sound
        foreach (var pid in open) if (!who.Contains(pid) && all.TryGetValue(pid, out var p) && !Above(pid)) plan.Open[pid] = trackOf(p);
        return plan;
    }
}
