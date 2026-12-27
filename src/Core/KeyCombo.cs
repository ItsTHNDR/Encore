using System.Runtime.InteropServices;
using System.Text;

namespace Encore.Core;

/// <summary>What a key can do.</summary>
public enum Command { SaveReplay, Record, Pause, Screenshot, MuteMic, ReplayOnOff, SaveOther, RecordOther, PerfOverlay }

/// <summary>A key or mouse button, with Ctrl, Alt, Shift or Win held.</summary>
public readonly record struct KeyCombo(uint Mods, uint Key)
{
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;
    public bool IsMouse => Key is 4 or 5 or 6;
    public bool Empty => Key == 0;

    /// <summary>The keys Encore starts with. Alt+F9 and friends belong to Nvidia's overlay, so these use Ctrl.</summary>
    public static readonly Dictionary<Command, string> Defaults = new()
    {
        [Command.SaveReplay] = "Ctrl+F10", [Command.Record] = "Ctrl+F9", [Command.Pause] = "Ctrl+F8",
        [Command.Screenshot] = "Ctrl+F11", [Command.MuteMic] = "Ctrl+F7", [Command.ReplayOnOff] = "",
        [Command.SaveOther] = "Alt+F11", [Command.RecordOther] = "Alt+F8", [Command.PerfOverlay] = "Ctrl+F6",
    };

    static readonly Dictionary<uint, string> Special = new()
    {
        [4] = "Mouse 3", [5] = "Mouse 4", [6] = "Mouse 5", [0x08] = "Backspace", [0x09] = "Tab", [0x0D] = "Enter", [0x13] = "Pause", [0x14] = "Caps Lock", [0x1B] = "Esc", [0x20] = "Space",
        [0x21] = "Page Up", [0x22] = "Page Down", [0x23] = "End", [0x24] = "Home", [0x25] = "Left", [0x26] = "Up", [0x27] = "Right", [0x28] = "Down", [0x2C] = "Print Screen", [0x2D] = "Insert", [0x2E] = "Delete",
        [0x6A] = "Num *", [0x6B] = "Num +", [0x6D] = "Num -", [0x6E] = "Num .", [0x6F] = "Num /", [0x90] = "Num Lock", [0x91] = "Scroll Lock",
        [0xAD] = "Volume Mute", [0xAE] = "Volume Down", [0xAF] = "Volume Up", [0xB0] = "Next Track", [0xB1] = "Previous Track", [0xB2] = "Stop Media", [0xB3] = "Play/Pause",
        [0xBA] = ";", [0xBB] = "=", [0xBC] = ",", [0xBD] = "-", [0xBE] = ".", [0xBF] = "/", [0xC0] = "`", [0xDB] = "[", [0xDC] = "\\", [0xDD] = "]", [0xDE] = "'", [0xE2] = "<",
    };

    static string? NameOf(uint k) => k switch
    {
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)k).ToString(),
        >= 0x60 and <= 0x69 => $"Num {k - 0x60}",
        >= 0x70 and <= 0x87 => $"F{k - 0x6F}",
        _ => Special.GetValueOrDefault(k),
    };

    /// <summary>Keys that can't be bound: the modifiers themselves, left and right click.</summary>
    public static bool Usable(uint key) => NameOf(key) != null;

    public override string ToString()
    {
        if (Empty) return "";
        var b = new StringBuilder();
        if ((Mods & Ctrl) != 0) b.Append("Ctrl+");
        if ((Mods & Alt) != 0) b.Append("Alt+");
        if ((Mods & Shift) != 0) b.Append("Shift+");
        if ((Mods & Win) != 0) b.Append("Win+");
        return b.Append(NameOf(Key) ?? $"Key {Key}").ToString();
    }

    public static KeyCombo Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        uint mods = 0;
        var rest = text.Trim();
        while (true)
        {
            var (name, bit) = rest switch
            {
                _ when rest.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase) => (5, Ctrl), _ when rest.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase) => (4, Alt),
                _ when rest.StartsWith("Shift+", StringComparison.OrdinalIgnoreCase) => (6, Shift), _ when rest.StartsWith("Win+", StringComparison.OrdinalIgnoreCase) => (4, Win), _ => (0, 0u),
            };
            if (name == 0 || rest.Length == name) break;
            mods |= bit; rest = rest[name..];
        }
        for (uint k = 1; k < 0xFF; k++) if (string.Equals(NameOf(k), rest, StringComparison.OrdinalIgnoreCase)) return new(mods, k);
        return rest.StartsWith("Key ", StringComparison.Ordinal) && uint.TryParse(rest[4..], out var n) && n < 0xFF ? new(mods, n) : default;
    }

    /// <summary>The key the user picked, or the normal one. A normal key never gets in the way of one that was picked for something else.</summary>
    public static KeyCombo For(AppSettings s, Command c)
    {
        if (s.Keys.TryGetValue(c.ToString(), out var t)) return Parse(t);
        var k = Parse(Defaults[c]);
        return Defaults.Keys.Any(o => o != c && s.Keys.TryGetValue(o.ToString(), out var u) && Parse(u) == k) ? default : k;
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    static bool Down(int k) => (GetAsyncKeyState(k) & 0x8000) != 0;

    public static uint ModsDown() => (Down(0x11) ? Ctrl : 0) | (Down(0x12) ? Alt : 0) | (Down(0x10) ? Shift : 0) | (Down(0x5B) || Down(0x5C) ? Win : 0);
    /// <summary>Is exactly this held right now? Works while a game has the keyboard.</summary>
    public bool Held() => !Empty && Down((int)Key) && ModsDown() == Mods;
}
