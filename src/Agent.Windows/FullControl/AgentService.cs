using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static AvantRD.Agent.Windows.FullControl.Native;

namespace AvantRD.Agent.Windows.FullControl;

// The temporary Windows service (--service), started by Installer.
// It runs the agent window (--helper) as SYSTEM inside the user's session, so the agent can see and control
// UAC prompts, the lock screen and admin windows. It also sends Ctrl+Alt+Del for the helper (SasPipe).
// When the helper ends (session over, window closed, user logged off) the service removes itself.
internal static class AgentService
{
    // Kept in static fields so the garbage collector never frees them while Windows can call them.
    private static ServiceMainProc? _main;
    private static ServiceHandlerEx? _handler;
    private static IntPtr _statusHandle;
    private static readonly ManualResetEvent StopRequested = new(false);

    public static void Run()
    {
        _main = ServiceMain;
        _handler = Handler;

        ServiceTableEntry[] table =
        [
            new() { ServiceName = Installer.ServiceName, ServiceProc = Marshal.GetFunctionPointerForDelegate(_main) },
            new() { ServiceName = null, ServiceProc = IntPtr.Zero }
        ];

        // Blocks until the service has stopped.
        if (!StartServiceCtrlDispatcher(table))
            AgentLog.Write("Not started by Windows as a service (error " + Marshal.GetLastWin32Error() + ").");
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(Installer.ServiceName, _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            AgentLog.Write("RegisterServiceCtrlHandlerEx failed: " + Marshal.GetLastWin32Error());
            return;
        }

        SetState(ServiceStartPending);
        try
        {
            Work(ReadArgs(argc, argv));
        }
        catch (Exception ex)
        {
            AgentLog.Write("Service error: " + ex);
        }
        finally
        {
            SetState(ServiceStopPending);
            try
            {
                Installer.Cleanup();
            }
            catch (Exception ex)
            {
                AgentLog.Write("Cleanup failed: " + ex.Message);
            }

            AgentLog.Write("Service stopped.");
            SetState(ServiceStopped);
        }
    }

    private static void Work(string[] args)
    {
        AgentLog.Write("Service started. Args: " + string.Join(" ", args));

        var sessionText = ArgValue(args, "--session");
        if (!int.TryParse(sessionText, out var session))
            throw new InvalidOperationException("Missing --session.");

        var helperArgs = "--helper --server \"" + (ArgValue(args, "--server") ?? "") + "\"";
        if (ArgValue(args, "--key") is { } key)
            helperArgs += " --key " + key;
        if (int.TryParse(ArgValue(args, "--clip-pid"), out var clipPid))
            helperArgs += " --clip-pid " + clipPid;
        if (args.Contains("--relay", StringComparer.OrdinalIgnoreCase))
            helperArgs += " --relay";

        using var cancel = new CancellationTokenSource();
        SasPipe.StartServer(cancel.Token);

        var process = StartInSession(session, Environment.ProcessPath!, helperArgs);
        SetState(ServiceRunning);
        AgentLog.Write("Agent window started as SYSTEM in session " + session + ".");

        using var helper = new ProcessWaitHandle(process);
        if (WaitHandle.WaitAny([helper, StopRequested]) == 1)
        {
            AgentLog.Write("Stop requested - closing the agent window.");
            TerminateProcess(process, 0);
        }
        else
        {
            GetExitCodeProcess(process, out var exitCode);
            AgentLog.Write("Agent window closed (exit code " + exitCode + ").");
        }

        cancel.Cancel();
    }

    // Same exe, as SYSTEM, on the user's normal desktop (winsta0\default) in their session.
    private static IntPtr StartInSession(int session, string exe, string arguments)
    {
        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero, commandLine = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(),
                    TokenDuplicate | TokenQuery | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId, out token))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed");

            if (!DuplicateTokenEx(token, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed");

            if (!SetTokenInformation(primary, TokenSessionId, ref session, sizeof(int)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation failed");

            var startup = new StartupInfo { Cb = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            commandLine = Marshal.StringToHGlobalUni($"\"{exe}\" {arguments}");

            if (!CreateProcessAsUser(primary, null, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                    Path.GetDirectoryName(exe), ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser failed");

            CloseHandle(info.Thread);
            return info.Process;
        }
        finally
        {
            if (commandLine != IntPtr.Zero)
                Marshal.FreeHGlobal(commandLine);
            if (primary != IntPtr.Zero)
                CloseHandle(primary);
            if (token != IntPtr.Zero)
                CloseHandle(token);
        }
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                SetState(ServiceStopPending);
                StopRequested.Set();
                return 0;
            case ServiceControlInterrogate:
                return 0;
            default:
                return ErrorCallNotImplemented;
        }
    }

    private static void SetState(uint state)
    {
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == ServiceRunning ? ServiceAcceptStop | ServiceAcceptShutdown : 0,
            WaitHint = state is ServiceStartPending or ServiceStopPending ? 30_000u : 0
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    // argv[0] is the service name, then the StartService arguments.
    private static string[] ReadArgs(int argc, IntPtr argv)
    {
        var args = new List<string>();
        for (var i = 1; i < argc; i++)
            args.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "");
        return [.. args];
    }

    private static string? ArgValue(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr process) => SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: false);
    }
}
