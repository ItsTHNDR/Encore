using System.Runtime.InteropServices;
using System.Text;
using Encore.Core;
using Encore.Interop;

namespace Encore.Stats;

/// <summary>How the PC is doing. Null: nobody here can tell. Shares from 0 to 1, temperatures in °C, memory in bytes.</summary>
public sealed record Health
{
    public double? GpuUse, GpuTemp, GpuMhz, GpuWatts, CpuUse, CpuTemp;
    public (double Used, double All)? Vram, Ram;
    /// <summary>The program that tells the processor's temperature.</summary>
    public string? CpuTempFrom;
}

/// <summary>Reads all of that. For one thread, about once a second: shares are the average since the last time.</summary>
public sealed unsafe class Sensors : IDisposable
{
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(long* idle, long* kernel, long* user);

    Kmt.Card? card;
    Nvidia? nvidia;
    long tryAgain, lastIdle, lastAll;

    /// <summary>The card games run on, by the name it's known.</summary>
    public string Name { get; private set; } = "";

    void Open()
    {
        if (card != null || Clock.Now < tryAgain) return;
        tryAgain = Clock.Now + 5 * Clock.Second;
        if (Gpu.Cards().FirstOrDefault() is not { } c) return;
        Name = c.Name;
        card = Kmt.Card.Open(c.Luid);
        if (c.IsNvidia && card?.Slot is { } slot) nvidia = Nvidia.Open(slot.Bus, slot.Device);
    }

    public Health Read()
    {
        Open();
        var h = new Health { Ram = Memory(), CpuUse = Processor(), Vram = card?.Memory, GpuTemp = card?.Temperature, GpuMhz = card?.Clock };
        if (card != null && h.Vram == null) { card.Dispose(); card = null; nvidia = null; }   // the driver was updated: it's another card to Windows now
        // Windows counts the time something waits in line at the card as work if the card does its own scheduling. Nvidia's driver knows better.
        double? busy = card?.Busy();
        if (nvidia?.Read() is { } n) { h.GpuUse = n.Use; h.GpuWatts = n.Watts; }
        else { nvidia = null; h.GpuUse = busy; }
        (h.CpuTemp, h.CpuTempFrom) = CpuHeat.Read();
        return h;
    }

    double? Processor()
    {
        long idle, kernel, user;
        if (!GetSystemTimes(&idle, &kernel, &user)) return null;
        long all = kernel + user, passed = all - lastAll, slept = idle - lastIdle;   // the kernel's time includes doing nothing
        bool first = lastAll == 0;
        (lastIdle, lastAll) = (idle, all);
        return first || passed <= 0 ? null : Math.Clamp(1 - (double)slept / passed, 0, 1);
    }

    static (double, double)? Memory()
    {
        var m = new Win32.MEMORYSTATUSEX { Length = 64 };
        return Win32.GlobalMemoryStatusEx(ref m) != 0 ? (m.TotalPhys - m.AvailPhys, m.TotalPhys) : null;
    }

    public void Dispose() { card?.Dispose(); card = null; nvidia = null; }
}

/// <summary>What only Nvidia's own driver knows.</summary>
sealed unsafe class Nvidia
{
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByPciBusId_v2(byte* where, nint* card);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(nint card, uint* use);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(nint card, uint* milliwatts);

    readonly nint card;
    Nvidia(nint c) => card = c;

    public static Nvidia? Open(uint bus, uint device)
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            nint c;
            fixed (byte* w = Encoding.ASCII.GetBytes($"00000000:{bus:X2}:{device:X2}.0\0")) return nvmlDeviceGetHandleByPciBusId_v2(w, &c) == 0 ? new(c) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>Null if it doesn't answer anymore.</summary>
    public (double Use, double? Watts)? Read()
    {
        var use = stackalloc uint[2];   // of the card, of the way to its memory
        uint mw;
        if (nvmlDeviceGetUtilizationRates(card, use) != 0) return null;
        return (use[0] / 100.0, nvmlDeviceGetPowerUsage(card, &mw) == 0 ? mw / 1000.0 : null);
    }
}
