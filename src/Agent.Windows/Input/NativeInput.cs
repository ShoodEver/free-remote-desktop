using System.Runtime.InteropServices;

namespace AvantRD.Agent.Windows.Input;

// Windows SendInput (user32.dll). Values match the Windows SDK (winuser.h).
internal static class NativeInput
{
    public const uint InputMouse = 0;
    public const uint InputKeyboard = 1;

    public const uint MouseMove = 0x0001;
    public const uint MouseLeftDown = 0x0002;
    public const uint MouseLeftUp = 0x0004;
    public const uint MouseRightDown = 0x0008;
    public const uint MouseRightUp = 0x0010;
    public const uint MouseMiddleDown = 0x0020;
    public const uint MouseMiddleUp = 0x0040;
    public const uint MouseXDown = 0x0080;
    public const uint MouseXUp = 0x0100;
    public const uint MouseWheel = 0x0800;
    public const uint MouseHWheel = 0x1000;
    public const uint MouseVirtualDesk = 0x4000;
    public const uint MouseAbsolute = 0x8000;

    public const uint XButton1 = 1;
    public const uint XButton2 = 2;

    public const uint KeyFlagExtended = 0x0001;
    public const uint KeyFlagUp = 0x0002;
    public const uint KeyFlagUnicode = 0x0004;
    public const uint KeyFlagScanCode = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint Type;
        public InputUnion Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    // Returns false if Windows blocked it (e.g. an admin window has focus - Phase 3).
    public static bool Send(params INPUT[] inputs) =>
        SendInput((uint)inputs.Length, inputs, InputSize) == inputs.Length;

    public static INPUT Mouse(uint flags, int dx = 0, int dy = 0, uint data = 0) => new()
    {
        Type = InputMouse,
        Data = new InputUnion { Mouse = new MouseInput { Dx = dx, Dy = dy, MouseData = data, Flags = flags } }
    };

    public static INPUT KeyScan(ushort scanCode, bool extended, bool up) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                ScanCode = scanCode,
                Flags = KeyFlagScanCode | (extended ? KeyFlagExtended : 0) | (up ? KeyFlagUp : 0)
            }
        }
    };

    public static INPUT KeyVirtual(ushort virtualKey, bool up) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Flags = up ? KeyFlagUp : 0 } }
    };

    public static INPUT KeyUnicode(char c, bool up) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeyboardInput { ScanCode = c, Flags = KeyFlagUnicode | (up ? KeyFlagUp : 0) } }
    };
}
