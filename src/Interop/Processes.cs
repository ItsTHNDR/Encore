using System.Runtime.InteropServices;

namespace Encore.Interop;

public readonly record struct ProcessInfo(uint Pid, uint Parent, string Name, long Created);

/// <summary>Everything running right now, read in one call (about 2 ms), including programs that block being opened.</summary>
public static unsafe class Processes
{
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, void* buffer, uint size, uint* needed);

    static uint lastSize = 1 << 20;

    public static Dictionary<uint, ProcessInfo> Snapshot()
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            uint size = lastSize, needed = 0;
            var buf = (byte*)NativeMemory.Alloc(size);
            try
            {
                int st = NtQuerySystemInformation(5, buf, size, &needed);
                if (st == unchecked((int)0xC0000004)) { lastSize = Math.Max(needed, size) + (256 << 10); continue; }   // too small
                if (st < 0) break;
                var all = new Dictionary<uint, ProcessInfo>(400);
                for (var p = buf; ;)
                {
                    int len = *(ushort*)(p + 56);
                    var name = *(char**)(p + 64);
                    uint pid = (uint)*(ulong*)(p + 80);
                    all[pid] = new ProcessInfo(pid, (uint)*(ulong*)(p + 88), name == null ? "" : new string(name, 0, len / 2), *(long*)(p + 32));
                    uint next = *(uint*)p;
                    if (next == 0) break;
                    p += next;
                }
                return all;
            }
            finally { NativeMemory.Free(buf); }
        }
        return [];
    }

    /// <summary>The process that started this one, if it's still running (ids get reused, so the start times must make sense).</summary>
    public static ProcessInfo? ParentOf(this Dictionary<uint, ProcessInfo> all, ProcessInfo p) =>
        p.Parent != 0 && all.TryGetValue(p.Parent, out var q) && q.Pid != p.Pid && q.Created <= p.Created ? q : null;

    /// <summary>Goes up as long as the parent is the same program: the main process of a browser, Discord and so on.</summary>
    public static ProcessInfo RootOf(this Dictionary<uint, ProcessInfo> all, ProcessInfo p)
    {
        for (int i = 0; i < 64 && all.ParentOf(p) is { } q && q.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase); i++) p = q;
        return p;
    }

    public static bool IsInside(this Dictionary<uint, ProcessInfo> all, ProcessInfo p, uint tree)
    {
        for (int i = 0; i < 64; i++)
        {
            if (p.Pid == tree) return true;
            if (all.ParentOf(p) is not { } q) return false;
            p = q;
        }
        return false;
    }
}
