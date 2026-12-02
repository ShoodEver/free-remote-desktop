using System.Reflection;
using AvantRD.Agent.Core;
using AvantRD.Agent.Windows.FullControl;

namespace AvantRD.Agent.Windows;

internal static class Program
{
    // Debug: local web app. Release: the server URL set at build time in AgentServer.props
    // (see Agent.Windows.csproj). --server <url> overrides both.
    private static readonly string DefaultServer =
#if DEBUG
        "http://localhost:5050";
#else
        BuildSetting("AgentServerUrl");
#endif

    // One exe, four modes:
    //   (none)     the user runs it: Windows asks for admin once (UAC). Yes = full control (this process then stays
    //              open hidden as the clipboard helper, see ClipboardRelay.cs). No = limited mode (Phase 2).
    //   --install  elevated copy: installs + starts the temporary service, then exits (FullControl\Installer.cs).
    //   --service  started by Windows: runs the agent window as SYSTEM in the user's session (FullControl\AgentService.cs).
    //   --helper   the agent window in full control mode (started by the service).
    // Test arguments: --server <url>  --key <key>  --relay (TURN only)  --limited (no admin prompt, Phase 2 mode)
    [STAThread]
    private static int Main(string[] args)
    {
        if (HasFlag(args, "--service"))
        {
            StartLog("Service");
            AgentService.Run();
            return 0;
        }

        var server = ArgValue(args, "--server") ?? DefaultServer;
        var key = SessionKey.FromFileName(Environment.ProcessPath) ?? SessionKey.Parse(ArgValue(args, "--key"));
        var relayOnly = HasFlag(args, "--relay");

        if (HasFlag(args, "--install"))
        {
            StartLog("Install");
            var session = int.TryParse(ArgValue(args, "--session"), out var value) ? value : -1;
            var clipPid = int.TryParse(ArgValue(args, "--clip-pid"), out var pid) ? pid : 0;
            return Installer.Install(session, server, key, relayOnly, clipPid) ? 0 : 1;
        }

        var fullControl = HasFlag(args, "--helper");
        StartLog(fullControl ? "Helper" : "Agent");

        Application.ThreadException += (_, e) => AgentLog.Write("UI THREAD: " + e.Exception);
        ApplicationConfiguration.Initialize();

        // Full control: the service shows the agent window. This process stays open, hidden, as the user's
        // clipboard helper (SYSTEM can't read what Explorer copies) and ends with the session.
        if (!fullControl && !HasFlag(args, "--limited") && Installer.TryStartFullControl(server, key, relayOnly))
        {
            ClipboardRelay.Run(System.Diagnostics.Process.GetCurrentProcess().SessionId);
            return 0;
        }
        var helperClipPid = int.TryParse(ArgValue(args, "--clip-pid"), out var helperPid) ? helperPid : 0;
        Application.Run(new MainForm(server, key, relayOnly, fullControl, helperClipPid));
        return 0;
    }

    private static void StartLog(string name)
    {
        AgentLog.Start(name);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AgentLog.Write("UNHANDLED: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => AgentLog.Write("UNOBSERVED TASK: " + e.Exception);
    }

    private static string BuildSetting(string key) =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value ?? "";

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static string? ArgValue(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
