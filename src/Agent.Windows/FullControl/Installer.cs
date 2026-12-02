using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace AvantRD.Agent.Windows.FullControl;

// Full control mode (Phase 3):
// 1. The user runs the agent -> Windows asks for admin once (UAC).
// 2. Yes -> the elevated copy (--install) copies the exe to Program Files and installs a TEMPORARY service
//    (LocalSystem, demand start - never starts with Windows), then starts it.
// 3. The service runs the agent window as SYSTEM in the user's session (see AgentService).
// 4. When the agent window closes, the service removes itself, the exe folder and restores the Ctrl+Alt+Del setting.
// No (or no admin password) -> the agent runs in limited mode, like Phase 2.
internal static class Installer
{
    public const string ServiceName = "AvantRDSupport";
    private const string DisplayName = "AvantRD Remote Support (temporary)";
    private const string Description =
        "Used only during a remote support session that you approved. Removes itself when the session ends.";

    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\" + ServiceName;
    private const string ParametersKey = ServiceKey + @"\Parameters";

    // Windows policy that allows services to send Ctrl+Alt+Del (1 = services, 3 = services + Ease of Access).
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string SasValue = "SoftwareSASGeneration";
    private const int SasNotSet = -1;

    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AvantRD");

    private const string ExeName = "AvantRD-Agent.exe";

    // ---------- 1. User mode: ask for admin ----------

    // True = full control started (the service shows the agent window). False = continue in limited mode.
    public static bool TryStartFullControl(string server, string? key, bool relayOnly)
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return false;

        // --clip-pid: this process stays open as the clipboard helper; the agent window accepts only this process.
        var arguments = $"--install --session {Process.GetCurrentProcess().SessionId} --clip-pid {Environment.ProcessId} --server \"{server}\"";
        if (key is not null)
            arguments += " --key " + key;
        if (relayOnly)
            arguments += " --relay";

        try
        {
            AgentLog.Write("Asking Windows for admin (full control).");
            using var process = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, Verb = "runas" });
            if (process is null)
                return false;

            if (!process.WaitForExit(TimeSpan.FromSeconds(90)))
            {
                AgentLog.Write("Install did not finish in time - limited mode.");
                try { process.Kill(); } catch { /* already gone */ }
                return false;
            }

            AgentLog.Write("Install exit code: " + process.ExitCode);
            return process.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Native.ErrorCancelled)
        {
            AgentLog.Write("User said No to the admin prompt - limited mode.");
            return false;
        }
        catch (Exception ex)
        {
            AgentLog.Write("Admin start failed - limited mode: " + ex.Message);
            return false;
        }
    }

    // ---------- 2. Elevated: install + start the temporary service ----------

    public static bool Install(int session, string server, string? key, bool relayOnly, int clipPid)
    {
        try
        {
            if (session < 0)
                throw new InvalidOperationException("Missing --session.");

            RemoveExisting();

            // The service is created before the exe is copied (see ScheduleFolderDelete).
            var exe = ServiceExePath();
            Scm.Create(ServiceName, DisplayName, Description, $"\"{exe}\" --service");
            AgentLog.Write("Service created: " + exe);

            using (var parameters = Registry.LocalMachine.CreateSubKey(ParametersKey))
            {
                parameters.SetValue("SasOriginal", ReadSas(), RegistryValueKind.DWord);
#if !DEBUG
                parameters.SetValue("Folder", Folder, RegistryValueKind.String);
#endif
            }

#if !DEBUG
            CopyExe(exe);

            // .NET unpacks a few native files on start - keep them inside our folder so nothing is left behind.
            using (var serviceKey = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: true))
                serviceKey?.SetValue("Environment",
                    new[] { "DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + Path.Combine(Folder, "run") },
                    RegistryValueKind.MultiString);
#endif

            EnableSas();

            var args = new List<string> { "--session", session.ToString(), "--clip-pid", clipPid.ToString(), "--server", server };
            if (key is not null)
                args.AddRange(["--key", key]);
            if (relayOnly)
                args.Add("--relay");

            Scm.Start(ServiceName, [.. args]);
            if (!Scm.WaitFor(ServiceName, Native.ServiceRunning, TimeSpan.FromSeconds(20)))
                throw new InvalidOperationException("Service did not start.");

            AgentLog.Write("Service running.");
            return true;
        }
        catch (Exception ex)
        {
            AgentLog.Write("Install failed: " + ex);
            try
            {
                Cleanup();
            }
            catch (Exception cleanupError)
            {
                AgentLog.Write("Cleanup failed: " + cleanupError.Message);
            }
            return false;
        }
    }

    // An old session's service (still running or left by a crash / power cut) is removed first.
    private static void RemoveExisting()
    {
        var state = Scm.State(ServiceName);
        if (state == 0)
            return;

        AgentLog.Write("Old service found (state " + state + ") - removing it.");
        if (state != Native.ServiceStopped)
        {
            Scm.Stop(ServiceName); // its own cleanup runs and deletes it
            Scm.WaitFor(ServiceName, 0, TimeSpan.FromSeconds(20));
        }

        if (Scm.State(ServiceName) != 0)
            Cleanup(scheduleFolderDelete: false);

        if (!Scm.WaitFor(ServiceName, 0, TimeSpan.FromSeconds(10)))
            throw new InvalidOperationException("Old service could not be removed.");
    }

    private static string ServiceExePath()
    {
#if DEBUG
        // Dev: run in place (bin\Debug has the DLLs next to the exe).
        return Environment.ProcessPath!;
#else
        return Path.Combine(Folder, ExeName);
#endif
    }

    private static void CopyExe(string target)
    {
        Directory.CreateDirectory(Folder);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(Environment.ProcessPath!, target, overwrite: true);
                if (File.Exists(target))
                    return;
            }
            catch (IOException) when (attempt < 10)
            {
                // old helper still closing
            }
            catch (UnauthorizedAccessException) when (attempt < 10)
            {
            }

            if (attempt >= 10)
                throw new IOException("Cannot copy the agent to " + target);
            Thread.Sleep(500);
            Directory.CreateDirectory(Folder);
        }
    }

    // ---------- 4. Cleanup (service at the end, or installer for leftovers) ----------

    public static void Cleanup(bool scheduleFolderDelete = true)
    {
        string? folder = null;
        int? sasOriginal = null;
        using (var parameters = Registry.LocalMachine.OpenSubKey(ParametersKey))
        {
            if (parameters is not null)
            {
                folder = parameters.GetValue("Folder") as string;
                if (parameters.GetValue("SasOriginal") is int value)
                    sasOriginal = value;
            }
        }

        if (sasOriginal is not null)
            RestoreSas(sasOriginal.Value);

        Scm.Delete(ServiceName);
        AgentLog.Write("Service marked for removal.");

        if (!string.IsNullOrEmpty(folder))
        {
            if (scheduleFolderDelete)
                ScheduleFolderDelete(folder);
            else
                TryDeleteFolder(folder);
        }
    }

    // The service exe can't delete its own folder while running: a hidden cmd deletes it a few seconds
    // after the service has stopped. It skips the delete if a new session has installed the service again.
    private static void ScheduleFolderDelete(string folder)
    {
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var step = $"(\"{sc}\" query {ServiceName} >nul 2>&1 || rmdir /s /q \"{folder}\" >nul 2>&1)";
        var command = $"/c ping -n 6 127.0.0.1 >nul & {step} & ping -n 11 127.0.0.1 >nul & {step}";

        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            })?.Dispose();
            AgentLog.Write("Folder delete scheduled: " + folder);
        }
        catch (Exception ex)
        {
            AgentLog.Write("Folder delete not scheduled: " + ex.Message);
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex)
        {
            AgentLog.Write("Old folder not deleted (will be replaced): " + ex.Message);
        }
    }

    // ---------- Ctrl+Alt+Del policy ----------

    private static int ReadSas()
    {
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKey);
        return key?.GetValue(SasValue) is int value ? value : SasNotSet;
    }

    private static void EnableSas()
    {
        var original = ReadSas();
        var wanted = original == SasNotSet ? 1 : original | 1;
        if (wanted == original)
            return;

        using var key = Registry.LocalMachine.CreateSubKey(PolicyKey);
        key.SetValue(SasValue, wanted, RegistryValueKind.DWord);
        AgentLog.Write($"Ctrl+Alt+Del policy: {original} -> {wanted}.");
    }

    private static void RestoreSas(int original)
    {
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKey, writable: true);
        if (key is null)
            return;

        if (original == SasNotSet)
            key.DeleteValue(SasValue, throwOnMissingValue: false);
        else
            key.SetValue(SasValue, original, RegistryValueKind.DWord);

        AgentLog.Write("Ctrl+Alt+Del policy restored: " + original);
    }
}
