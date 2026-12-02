using System.IO.Pipes;
using Microsoft.Win32;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AvantRD.Agent.Windows.FullControl;

// Ctrl+Alt+Del. Windows only lets a service send it (SendSAS), so the agent window (helper)
// asks the service over a local pipe. Only SYSTEM can open the pipe.
internal static class SasPipe
{
    private const string PipeName = "AvantRD-Sas";
    private const byte Request = (byte)'S';
    private const byte Done = 1;

    // ---------- Helper side ----------

    public static bool Send(out string error)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None,
                TokenImpersonationLevel.Impersonation);
            pipe.Connect(3000);
            pipe.WriteByte(Request);
            pipe.Flush();

            var answer = pipe.ReadByte();
            error = answer == Done ? "" : "no answer from the service";
            return answer == Done;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // ---------- Service side ----------

    // SoftwareSASGeneration now (for the log). -1 = not set.
    private static int PolicyValue()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        return key?.GetValue("SoftwareSASGeneration") is int value ? value : -1;
    }

    // Runs until the cancellation token is cancelled.
    public static Thread StartServer(CancellationToken cancel)
    {
        var thread = new Thread(() => Serve(cancel)) { IsBackground = true, Name = "SasPipe" };
        thread.Start();
        return thread;
    }

    private static void Serve(CancellationToken cancel)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        while (!cancel.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                pipe.WaitForConnectionAsync(cancel).GetAwaiter().GetResult();

                if (pipe.ReadByte() != Request)
                    continue;

                // Called directly by the service (not impersonating the helper): with impersonation
                // Windows ignored it (tested 2026-11-19, Windows 10). Goes to the console session.
                Native.SendSAS(false);
                AgentLog.Write("Ctrl+Alt+Del sent (policy " + PolicyValue() + ").");

                pipe.WriteByte(Done);
                pipe.Flush();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AgentLog.Write("SAS pipe: " + ex.Message);
                if (cancel.WaitHandle.WaitOne(500))
                    return;
            }
        }
    }
}
