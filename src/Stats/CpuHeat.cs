using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Encore.Core;
using Microsoft.Win32;

namespace Encore.Stats;

/// <summary>
/// The processor's temperature. Windows keeps that one to itself: only a driver gets at it, and Encore doesn't bring any
/// along (games' anti-cheats don't like those). But the well-known programs that have one tell others what they read.
/// </summary>
public static unsafe partial class CpuHeat
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint OpenFileMappingW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] static extern byte* MapViewOfFile(nint file, uint access, uint high, uint low, nuint size);
    [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(byte* view);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [StructLayout(LayoutKind.Sequential)] struct Region { public nint Base, Allocation; public uint First; public ushort Partition; public nuint Size; public uint State, Protect, Type; }
    [DllImport("kernel32.dll")] static extern nuint VirtualQuery(byte* at, Region* r, nuint size);

#if SELFTEST
    /// <summary>Tests make up programs under another name.</summary>
    public static string Prefix = "";
#else
    const string Prefix = "";
#endif

    /// <summary>What a program shares under this name, as a copy: it goes on writing to it.</summary>
    static byte[]? Shared(string name)
    {
        nint f = OpenFileMappingW(4, false, Prefix + name);
        if (f == 0) return null;
        byte* v = MapViewOfFile(f, 4, 0, 0, 0);
        try
        {
            Region r;
            if (v == null || VirtualQuery(v, &r, (nuint)sizeof(Region)) == 0) return null;
            var copy = new byte[Math.Min(r.Size, 8 << 20)];
            Marshal.Copy((nint)v, copy, 0, copy.Length);
            return copy;
        }
        finally { if (v != null) UnmapViewOfFile(v); CloseHandle(f); }
    }

    static double? Sane(double t) => t is > 5 and < 130 ? t : null;
    static double Celsius(double t, bool fahrenheit) => fahrenheit ? (t - 32) / 1.8 : t;

    static readonly (string Name, Func<double?> Read)[] sources = [("MSI Afterburner", Afterburner), ("Core Temp", CoreTemp), ("AIDA64", Aida), ("HWiNFO", Hwinfo)];
    static int found = -1;
    static long look;

    /// <summary>What it is, and who says so.</summary>
    public static (double?, string?) Read()
    {
        if (found >= 0 && sources[found].Read() is { } t) return (t, sources[found].Name);
        found = -1;
        if (Clock.Now < look) return default;
        for (int i = 0; i < sources.Length; i++) if (sources[i].Read() is { } n) { found = i; return (n, sources[i].Name); }
        look = Clock.Now + 5 * Clock.Second;
        return default;
    }

#if SELFTEST
    public static void Forget() { found = -1; look = 0; }
#endif

    static double? Afterburner()
    {
        if (Shared("MAHMSharedMemory") is not { Length: > 32 } m || BitConverter.ToUInt32(m, 0) != 0x4D41484D) return null;
        uint header = BitConverter.ToUInt32(m, 8), n = BitConverter.ToUInt32(m, 12), size = BitConverter.ToUInt32(m, 16);
        const int text = 260, value = text * 5, of = value + 16, what = value + 20;
        if (header > 4096 || size is < what + 4 or > 65536) return null;
        double? all = null, hottest = null;
        for (uint i = 0; i < n && header + (i + 1) * size <= m.Length; i++)
        {
            int e = (int)(header + i * size);
            if (BitConverter.ToUInt32(m, e + what) != 0x80 || Sane(BitConverter.ToSingle(m, e + value)) is not { } t) continue;
            // One for the whole processor, and one for each core
            if (BitConverter.ToUInt32(m, e + of) == uint.MaxValue || Encoding.ASCII.GetString(m, e, 15) == "CPU temperature") all ??= t;
            hottest = Math.Max(hottest ?? 0, t);
        }
        return all ?? hottest;
    }

    static double? CoreTemp()
    {
        if ((Shared("CoreTempMappingObjectEx") ?? Shared("CoreTempMappingObject")) is not { Length: >= 2686 } m) return null;
        const int limits = 1024, cores = 1536, cpus = 1540, values = 1544, fahrenheit = 2684, below = 2685;
        uint c = BitConverter.ToUInt32(m, cores), p = BitConverter.ToUInt32(m, cpus);
        double? hottest = null;
        for (int i = 0; i < Math.Min(256, (long)c * p); i++)
        {
            double t = BitConverter.ToSingle(m, values + i * 4);
            if (m[below] != 0) t = BitConverter.ToUInt32(m, limits + Math.Min(127, i / (int)Math.Max(1, c)) * 4) - t;   // it can also tell how far it is from the limit
            if (Sane(Celsius(t, m[fahrenheit] != 0)) is { } ok) hottest = Math.Max(hottest ?? 0, ok);
        }
        return hottest;
    }

    [GeneratedRegex(@"<id>(TCPU|TCPUPKG|TCPUDIO)</id>.*?<value>([\d.,]+)</value>", RegexOptions.Singleline)] private static partial Regex AidaValue();

    static double? Aida()
    {
        if (Shared("AIDA64_SensorValues") is not { } m) return null;
        int end = Array.IndexOf(m, (byte)0);
        var all = AidaValue().Matches(Encoding.Latin1.GetString(m, 0, end < 0 ? m.Length : end)).ToDictionary(x => x.Groups[1].Value, x => Number(x.Groups[2].Value));
        foreach (var id in new[] { "TCPUPKG", "TCPUDIO", "TCPU" }) if (all.TryGetValue(id, out var t) && Sane(t) is { } ok) return ok;
        return null;
    }

    static double Number(string s) => double.TryParse(s.Replace(',', '.'), CultureInfo.InvariantCulture, out var d) ? d : 0;

    static long checkedAt = long.MinValue / 2;
    static bool running;

    /// <summary>What was picked for "Report value in Gadget" in HWiNFO. It stays in the registry when HWiNFO is closed.</summary>
    static double? Hwinfo()
    {
        foreach (var version in new[] { "HWiNFO64", "HWiNFO32" })
        {
            using var k = Registry.CurrentUser.OpenSubKey($@"Software\{Prefix}{version}\VSB");
            if (k == null) continue;
            if (Clock.Now - checkedAt > 10 * Clock.Second)
            {
                checkedAt = Clock.Now;
                var all = System.Diagnostics.Process.GetProcessesByName(version);
                running = all.Length > 0 || Prefix != "";
                foreach (var p in all) p.Dispose();
            }
            if (!running) return null;
            var temps = new List<(string Label, double Value)>();
            for (int i = 0; i < 200 && k.GetValue($"Label{i}") is string label; i++)
                if (k.GetValue($"Value{i}") is string shown && (shown.Contains("°C") || shown.Contains("°F")) && k.GetValue($"ValueRaw{i}") is string raw)
                    if (Sane(Celsius(Number(raw), shown.Contains("°F"))) is { } t) temps.Add((label, t));
            foreach (var name in new[] { "CPU Package", "Tctl/Tdie", "CPU Die", "Core Max", "CPU" })
                if (temps.FirstOrDefault(x => x.Label.Contains(name, StringComparison.OrdinalIgnoreCase)) is { Label: not null } hit) return hit.Value;
        }
        return null;
    }
}
