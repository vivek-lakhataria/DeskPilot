namespace DeskPilot.Core;

/// <summary>
/// Key name canonicalization and Windows virtual-key lookup shared by the
/// line parser, safety gate and Win32 executor.
/// </summary>
public static class KeyNames
{
    public static readonly IReadOnlySet<string> Modifiers =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ctrl", "shift", "alt", "win" };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "ctrl",
        ["ctl"] = "ctrl",
        ["option"] = "alt",
        ["windows"] = "win",
        ["meta"] = "win",
        ["cmd"] = "win",
        ["command"] = "win",
        ["super"] = "win",
        ["return"] = "enter",
        ["escape"] = "esc",
        ["spacebar"] = "space",
        ["back"] = "backspace",
        ["del"] = "delete",
        ["ins"] = "insert",
        ["arrowup"] = "up",
        ["arrowdown"] = "down",
        ["arrowleft"] = "left",
        ["arrowright"] = "right",
        ["pgup"] = "pageup",
        ["page_up"] = "pageup",
        ["pgdn"] = "pagedown",
        ["page_down"] = "pagedown",
        ["caps"] = "capslock",
        ["prtsc"] = "printscreen",
        ["prtscn"] = "printscreen",
        ["print"] = "printscreen"
    };

    private static readonly Dictionary<string, ushort> VirtualKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["enter"] = 0x0D,
        ["tab"] = 0x09,
        ["esc"] = 0x1B,
        ["space"] = 0x20,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["insert"] = 0x2D,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["capslock"] = 0x14,
        ["printscreen"] = 0x2C,
        ["scrolllock"] = 0x91,
        ["pause"] = 0x13,
        ["numlock"] = 0x90,
        ["apps"] = 0x5D,
        ["f1"] = 0x70,
        ["f2"] = 0x71,
        ["f3"] = 0x72,
        ["f4"] = 0x73,
        ["f5"] = 0x74,
        ["f6"] = 0x75,
        ["f7"] = 0x76,
        ["f8"] = 0x77,
        ["f9"] = 0x78,
        ["f10"] = 0x79,
        ["f11"] = 0x7A,
        ["f12"] = 0x7B,
        [";"] = 0xBA,
        ["="] = 0xBB,
        ["+"] = 0xBB,
        [","] = 0xBC,
        ["-"] = 0xBD,
        ["."] = 0xBE,
        ["/"] = 0xBF,
        ["`"] = 0xC0,
        ["["] = 0xDB,
        ["\\"] = 0xDC,
        ["]"] = 0xDD,
        ["'"] = 0xDE
    };

    /// <summary>Returns the canonical key name, or null when the key is unknown.</summary>
    public static string? Canonicalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var key = raw.Trim();

        // "x2" style count suffixes are not key names, but models sometimes emit
        // keys like "x" or digits; only strip a leading "x" when followed by a digit.
        if (key.Length == 2 && (key[0] == 'x' || key[0] == 'X') && char.IsDigit(key[1]))
            key = key[1..];

        if (Aliases.TryGetValue(key, out var canonical))
            key = canonical;

        key = key.ToLowerInvariant();
        if (key.Length == 1)
        {
            char c = key[0];
            if (char.IsLetterOrDigit(c) || VirtualKeys.ContainsKey(key))
                return key;
            return null;
        }

        if (VirtualKeys.ContainsKey(key))
            return key;

        return Aliases.TryGetValue(key, out var aliased) ? aliased : null;
    }

    public static bool TryGetVirtualKey(string key, out ushort vk)
    {
        var canonical = Canonicalize(key);
        if (canonical is null)
        {
            vk = 0;
            return false;
        }

        if (VirtualKeys.TryGetValue(canonical, out vk))
            return true;

        if (canonical.Length == 1)
        {
            char ch = char.ToUpperInvariant(canonical[0]);
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                vk = ch;
                return true;
            }
        }

        vk = 0;
        return false;
    }

    public static bool IsExtendedKey(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E
        or 0x5B or 0x5C or 0x5D or 0x90;
}
