using Encore.Core;
using Microsoft.Win32;

namespace Encore.App;

/// <summary>"Start with Windows": one entry for your own account, nothing for the whole PC.</summary>
public static class Autostart
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run", Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", Entry = "Encore";

    public static void Set(bool on)
    {
        var want = $"\"{OwnFile.Path}\" --startup";
#if SELFTEST
        if (Paths.Scratch) Log.Write($"Start with Windows: {(on ? want : "no")}");
#endif
        if (Paths.Scratch) return;   // a test copy
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Run);
            if (!on) { if (k.GetValue(Entry) != null) k.DeleteValue(Entry, false); }
            else if (k.GetValue(Entry) as string != want) k.SetValue(Entry, want);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Log.Error("Start with Windows", e); }
    }

    /// <summary>Whether it was switched off in Task Manager or Windows' own settings, which wins over ours.</summary>
    public static bool BlockedByWindows
    {
        get
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(Approved); return k?.GetValue(Entry) is byte[] { Length: > 0 } b && (b[0] & 1) != 0; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
        }
    }
}
