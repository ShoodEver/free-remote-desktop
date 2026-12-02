using System.Runtime.InteropServices;
using static AvantRD.Agent.Windows.FullControl.Native;

namespace AvantRD.Agent.Windows.FullControl;

// Keeps one thread on the desktop that currently gets input:
// "Default" (normal), "Winlogon" (UAC prompt, lock screen, Ctrl+Alt+Del screen) or "Screen-saver".
// Works in full control mode (SYSTEM). In limited mode Windows denies the secure desktop, so nothing changes.
// Use one instance per thread; the thread must not own any windows (SetThreadDesktop rule).
internal sealed class DesktopFollower
{
    private IntPtr _desktop;
    private bool _failLogged;

    public string? Name { get; private set; }

    // Call before each capture / input. True = the thread just moved to another desktop.
    public bool Follow()
    {
        var desktop = OpenInputDesktop(0, false, DesktopAllRights);
        if (desktop == IntPtr.Zero)
            return false; // no access (limited mode) - stay where we are

        var name = DesktopName(desktop);
        if (name is not null && string.Equals(name, Name, StringComparison.OrdinalIgnoreCase))
        {
            CloseDesktop(desktop);
            return false;
        }

        if (!SetThreadDesktop(desktop))
        {
            var error = Marshal.GetLastWin32Error();
            CloseDesktop(desktop);
            if (!_failLogged)
            {
                _failLogged = true;
                AgentLog.Write($"Desktop: cannot switch to '{name}' (error {error}).");
            }
            return false;
        }

        // The old desktop is no longer used by this thread, so it can be closed now.
        if (_desktop != IntPtr.Zero)
            CloseDesktop(_desktop);

        _desktop = desktop;
        _failLogged = false;
        var first = Name is null;
        Name = name;
        AgentLog.Write("Desktop: thread " + Environment.CurrentManagedThreadId + " on '" + name + "'.");
        return !first;
    }

    public static bool IsSecure(string? name) =>
        name is not null && !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);

    private static string? DesktopName(IntPtr desktop)
    {
        var buffer = new char[256];
        if (!GetUserObjectInformation(desktop, UoiName, buffer, buffer.Length * sizeof(char), out _))
            return null;

        var length = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, length < 0 ? buffer.Length : length);
    }
}
