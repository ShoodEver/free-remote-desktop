using System.ComponentModel;
using System.Runtime.InteropServices;
using static AvantRD.Agent.Windows.FullControl.Native;

namespace AvantRD.Agent.Windows.FullControl;

// Small wrapper around the Windows Service Control Manager (create / start / stop / delete one service).
// Needs admin (or SYSTEM).
internal static class Scm
{
    // Demand start (never starts with Windows), runs as LocalSystem.
    public static void Create(string name, string displayName, string description, string binaryPath)
    {
        var manager = OpenManager(ScManagerConnect | ScManagerCreateService);
        try
        {
            var service = CreateService(manager, name, displayName, ServiceAllAccess, ServiceWin32OwnProcess,
                ServiceDemandStart, ServiceErrorNormal, binaryPath, null, IntPtr.Zero, null, null, null);
            if (service == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateService failed");

            var info = new ServiceDescription { Description = description };
            ChangeServiceConfig2(service, ServiceConfigDescription, ref info); // description is optional
            CloseServiceHandle(service);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    // 0 = the service does not exist.
    public static uint State(string name)
    {
        var manager = OpenManager(ScManagerConnect);
        try
        {
            var service = OpenService(manager, name, ServiceQueryStatus);
            if (service == IntPtr.Zero)
                return 0;

            try
            {
                return QueryServiceStatus(service, out var status) ? status.CurrentState : 0;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static void Start(string name, string[] args)
    {
        WithService(name, ServiceStart, service =>
        {
            if (!StartService(service, args.Length, args))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "StartService failed");
        });
    }

    public static void Stop(string name)
    {
        WithService(name, ServiceStop, service =>
        {
            if (!ControlService(service, ServiceControlStop, out _))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorServiceNotActive)
                    throw new Win32Exception(error, "Stop service failed");
            }
        });
    }

    // Marks the service for deletion (Windows removes it when it stops). No error if it does not exist.
    public static void Delete(string name)
    {
        var manager = OpenManager(ScManagerConnect);
        try
        {
            var service = OpenService(manager, name, Native.Delete);
            if (service == IntPtr.Zero)
                return;

            DeleteService(service); // already marked = fine
            CloseServiceHandle(service);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    // state 0 = wait until the service is gone.
    public static bool WaitFor(string name, uint state, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            if (State(name) == state)
                return true;
            if (DateTime.UtcNow > until)
                return false;
            Thread.Sleep(250);
        }
    }

    private static void WithService(string name, uint access, Action<IntPtr> action)
    {
        var manager = OpenManager(ScManagerConnect);
        try
        {
            var service = OpenService(manager, name, access);
            if (service == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenService failed");

            try
            {
                action(service);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private static IntPtr OpenManager(uint access)
    {
        var manager = OpenSCManager(null, null, access);
        if (manager == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenSCManager failed");
        return manager;
    }
}
