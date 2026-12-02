namespace AvantRD.Agent.Windows.Input;

// Browser KeyboardEvent.code -> keyboard scan code (set 1).
// Scan codes are physical keys, so the user's own keyboard layout on the remote PC decides the character.
internal static class KeyMap
{
    public readonly record struct Key(ushort ScanCode, bool Extended);

    // Keys that have no usable scan code: sent as virtual keys.
    public static readonly Dictionary<string, ushort> VirtualKeys = new()
    {
        ["Pause"] = 0x13,               // VK_PAUSE
        ["AudioVolumeMute"] = 0xAD,     // VK_VOLUME_MUTE
        ["AudioVolumeDown"] = 0xAE,     // VK_VOLUME_DOWN
        ["AudioVolumeUp"] = 0xAF,       // VK_VOLUME_UP
        ["MediaTrackNext"] = 0xB0,      // VK_MEDIA_NEXT_TRACK
        ["MediaTrackPrevious"] = 0xB1,  // VK_MEDIA_PREV_TRACK
        ["MediaStop"] = 0xB2,           // VK_MEDIA_STOP
        ["MediaPlayPause"] = 0xB3       // VK_MEDIA_PLAY_PAUSE
    };

    public static readonly Dictionary<string, Key> ScanCodes = Build();

    private static Dictionary<string, Key> Build()
    {
        var map = new Dictionary<string, Key>
        {
            ["Escape"] = new(0x01, false),
            ["Minus"] = new(0x0C, false),
            ["Equal"] = new(0x0D, false),
            ["Backspace"] = new(0x0E, false),
            ["Tab"] = new(0x0F, false),
            ["BracketLeft"] = new(0x1A, false),
            ["BracketRight"] = new(0x1B, false),
            ["Enter"] = new(0x1C, false),
            ["ControlLeft"] = new(0x1D, false),
            ["Semicolon"] = new(0x27, false),
            ["Quote"] = new(0x28, false),
            ["Backquote"] = new(0x29, false),
            ["ShiftLeft"] = new(0x2A, false),
            ["Backslash"] = new(0x2B, false),
            ["Comma"] = new(0x33, false),
            ["Period"] = new(0x34, false),
            ["Slash"] = new(0x35, false),
            ["ShiftRight"] = new(0x36, false),
            ["NumpadMultiply"] = new(0x37, false),
            ["AltLeft"] = new(0x38, false),
            ["Space"] = new(0x39, false),
            ["CapsLock"] = new(0x3A, false),
            ["NumLock"] = new(0x45, true),
            ["ScrollLock"] = new(0x46, false),
            ["Numpad7"] = new(0x47, false),
            ["Numpad8"] = new(0x48, false),
            ["Numpad9"] = new(0x49, false),
            ["NumpadSubtract"] = new(0x4A, false),
            ["Numpad4"] = new(0x4B, false),
            ["Numpad5"] = new(0x4C, false),
            ["Numpad6"] = new(0x4D, false),
            ["NumpadAdd"] = new(0x4E, false),
            ["Numpad1"] = new(0x4F, false),
            ["Numpad2"] = new(0x50, false),
            ["Numpad3"] = new(0x51, false),
            ["Numpad0"] = new(0x52, false),
            ["NumpadDecimal"] = new(0x53, false),
            ["IntlBackslash"] = new(0x56, false),
            ["F11"] = new(0x57, false),
            ["F12"] = new(0x58, false),
            ["IntlRo"] = new(0x73, false),
            ["IntlYen"] = new(0x7D, false),

            // Extended keys (E0 prefix)
            ["NumpadEnter"] = new(0x1C, true),
            ["ControlRight"] = new(0x1D, true),
            ["NumpadDivide"] = new(0x35, true),
            ["PrintScreen"] = new(0x37, true),
            ["AltRight"] = new(0x38, true),
            ["Home"] = new(0x47, true),
            ["ArrowUp"] = new(0x48, true),
            ["PageUp"] = new(0x49, true),
            ["ArrowLeft"] = new(0x4B, true),
            ["ArrowRight"] = new(0x4D, true),
            ["End"] = new(0x4F, true),
            ["ArrowDown"] = new(0x50, true),
            ["PageDown"] = new(0x51, true),
            ["Insert"] = new(0x52, true),
            ["Delete"] = new(0x53, true),
            ["MetaLeft"] = new(0x5B, true),
            ["MetaRight"] = new(0x5C, true),
            ["ContextMenu"] = new(0x5D, true)
        };

        // Digit1..Digit9 = 0x02..0x0A, Digit0 = 0x0B
        for (var i = 1; i <= 9; i++)
            map["Digit" + i] = new((ushort)(0x01 + i), false);
        map["Digit0"] = new(0x0B, false);

        // Letter rows
        AddRow(map, "QWERTYUIOP", 0x10);
        AddRow(map, "ASDFGHJKL", 0x1E);
        AddRow(map, "ZXCVBNM", 0x2C);

        // F1..F10 = 0x3B..0x44
        for (var i = 1; i <= 10; i++)
            map["F" + i] = new((ushort)(0x3A + i), false);

        return map;
    }

    private static void AddRow(Dictionary<string, Key> map, string letters, ushort first)
    {
        for (var i = 0; i < letters.Length; i++)
            map["Key" + letters[i]] = new((ushort)(first + i), false);
    }
}
