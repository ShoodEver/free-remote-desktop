using System.Runtime.InteropServices;
using AvantRD.Agent.Windows.FullControl;

namespace AvantRD.Agent.Windows.Input;

// Watches the remote mouse cursor shape (the video does not contain the cursor) and reports it as a CSS cursor
// name, so the viewer shows the same shape: resize arrows on window borders, text I-beam, hand, busy, ...
// Only Windows' standard cursors are recognised; an app's own custom cursor is shown as the normal arrow.
// Own thread, follows the input desktop (UAC / lock screen in full control mode). Polls 20 times a second.
internal sealed class CursorWatcher : IDisposable
{
    private readonly Func<string, bool> _changed; // false = not delivered yet (channel opening) - try again
    private readonly Thread _thread;
    private volatile bool _stop;

    public CursorWatcher(Func<string, bool> changed)
    {
        _changed = changed;
        _thread = new Thread(Run) { IsBackground = true, Name = "CursorWatcher" };
        _thread.Start();
    }

    private void Run()
    {
        var desktop = new DesktopFollower();
        string? last = null;
        try
        {
            while (!_stop)
            {
                desktop.Follow();
                var css = Current();
                if (css != last && _changed(css))
                    last = css;
                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            AgentLog.Write("Cursor watcher stopped: " + ex.Message);
        }
    }

    private static string Current()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.Flags & CursorShowing) == 0)
            return "default";

        foreach (var (id, css) in StandardCursors)
        {
            if (LoadCursor(IntPtr.Zero, id) == info.Cursor)
                return css;
        }
        return "default";
    }

    // Windows IDC_* ids (winuser.h) -> CSS cursor names.
    private static readonly (int Id, string Css)[] StandardCursors =
    [
        (32512, "default"),      // IDC_ARROW
        (32513, "text"),         // IDC_IBEAM
        (32514, "wait"),         // IDC_WAIT
        (32515, "crosshair"),    // IDC_CROSS
        (32642, "nwse-resize"),  // IDC_SIZENWSE
        (32643, "nesw-resize"),  // IDC_SIZENESW
        (32644, "ew-resize"),    // IDC_SIZEWE
        (32645, "ns-resize"),    // IDC_SIZENS
        (32646, "move"),         // IDC_SIZEALL
        (32648, "not-allowed"),  // IDC_NO
        (32649, "pointer"),      // IDC_HAND
        (32650, "progress"),     // IDC_APPSTARTING
        (32651, "help")          // IDC_HELP
    ];

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(1));
    }

    private const int CursorShowing = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    private static IntPtr LoadCursor(IntPtr instance, int id) => LoadCursor(instance, new IntPtr(id));
}
