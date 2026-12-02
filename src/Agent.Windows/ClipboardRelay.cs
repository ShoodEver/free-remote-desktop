using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AvantRD.Agent.Core;

namespace AvantRD.Agent.Windows;

// What the agent window needs from "the clipboard of this PC".
// Limited mode: ClipboardSync directly (the agent runs as the user).
// Full control: ClipboardPipe -> ClipboardRelay, because the agent window runs as SYSTEM and Windows does not let
// SYSTEM read what Explorer copies (only a "DataObject" format is visible - tested 2026-11-19). So the first agent
// process, which the user started and which runs as the user, stays open (hidden) and does the clipboard work.
internal interface IClipboardBridge : IDisposable
{
    event Action<ClipboardItem>? Changed;                 // copied on this PC (text / image)
    event Action<IReadOnlyList<string>>? FilesCopied;     // files copied on this PC
    event Action<string>? Log;
    void Set(ClipboardItem item);                         // from the technician
    void SetFiles(IReadOnlyList<string> paths);           // received files -> Paste
}

// Local pipe messages, one JSON per line:
//   user -> SYSTEM: {t:'clip', k, d(base64)}  {t:'files', paths:[...]}
//   SYSTEM -> user: {t:'set', k, d(base64)}   {t:'setfiles', paths:[...]}
internal static class ClipboardPipeProtocol
{
    public static string PipeName(int session) => "AvantRD-Clip-" + session;

    public static readonly Encoding Utf8 = new UTF8Encoding(false);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

    public static bool ClientProcessId(NamedPipeServerStream pipe, out int processId)
    {
        var ok = GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id);
        processId = ok ? (int)id : 0;
        return ok;
    }

    // Owner of the pipe = account of the program that created it. SYSTEM (or Administrators) = our agent window.
    public static bool IsOwnedBySystem(PipeStream pipe)
    {
        try
        {
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner is not null &&
                   (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }
        catch (Exception ex)
        {
            AgentLog.Write("Clipboard relay: pipe owner check failed: " + ex.Message);
            return false;
        }
    }

    public static string Item(string type, ClipboardItem item) =>
        JsonSerializer.Serialize(new { t = type, k = item.Kind, d = Convert.ToBase64String(item.Data) });

    public static string Files(string type, IReadOnlyList<string> paths) =>
        JsonSerializer.Serialize(new { t = type, paths });

    public static void Dispatch(string line, Action<string, ClipboardItem> onItem, Action<string, List<string>> onFiles)
    {
        using var doc = JsonDocument.Parse(line);
        var m = doc.RootElement;
        var type = m.GetProperty("t").GetString() ?? "";
        if (m.TryGetProperty("paths", out var paths))
        {
            onFiles(type, [.. paths.EnumerateArray().Select(p => p.GetString() ?? "").Where(p => p.Length > 0)]);
            return;
        }

        var kind = m.GetProperty("k").GetString() ?? "";
        onItem(type, new ClipboardItem(kind, Convert.FromBase64String(m.GetProperty("d").GetString() ?? "")));
    }
}

// ---------- Full control, SYSTEM side (agent window) ----------

internal sealed class ClipboardPipe : IClipboardBridge
{
    private readonly int _session;
    private readonly int _clipPid; // the only process allowed to connect: the user-side relay
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _gate = new();
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;

    public event Action<ClipboardItem>? Changed;
    public event Action<IReadOnlyList<string>>? FilesCopied;
    public event Action<string>? Log;

    public ClipboardPipe(int session, int clipPid)
    {
        _session = session;
        _clipPid = clipPid;
        new Thread(Serve) { IsBackground = true, Name = "ClipboardPipe" }.Start();
    }

    public void Set(ClipboardItem item) => Write(ClipboardPipeProtocol.Item("set", item), $"{ClipboardSync.Describe(item)} from the technician");

    public void SetFiles(IReadOnlyList<string> paths) => Write(ClipboardPipeProtocol.Files("setfiles", paths), $"{paths.Count} file(s)");

    private void Write(string line, string what)
    {
        lock (_gate)
        {
            if (_writer is null)
            {
                Log?.Invoke("Clipboard: user helper not connected - " + what + " not put on the clipboard.");
                return;
            }

            try
            {
                _writer.WriteLine(line);
            }
            catch (Exception ex)
            {
                AgentLog.Write("Clipboard pipe write failed: " + ex.Message);
            }
        }
    }

    private void Serve()
    {
        // Only SYSTEM and users logged on at this PC (the relay runs as the user) can open the pipe.
        // After connecting, only the relay process itself is accepted (process id check below).
        var security = new PipeSecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                // FirstPipeInstance: fails if another program already created a pipe with this name.
                using var pipe = NamedPipeServerStreamAcl.Create(ClipboardPipeProtocol.PipeName(_session), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
                lock (_gate)
                    _pipe = pipe;

                pipe.WaitForConnectionAsync(_cancel.Token).GetAwaiter().GetResult();

                if (!ClipboardPipeProtocol.ClientProcessId(pipe, out var clientPid) || _clipPid <= 0 || clientPid != _clipPid)
                {
                    AgentLog.Write($"Clipboard: rejected a connection from process {clientPid} (expected {_clipPid}).");
                    continue;
                }

                AgentLog.Write("Clipboard: user helper connected.");

                using var reader = new StreamReader(pipe, ClipboardPipeProtocol.Utf8, false, 1 << 16, leaveOpen: true);
                lock (_gate)
                    _writer = new StreamWriter(pipe, ClipboardPipeProtocol.Utf8, 1 << 16, leaveOpen: true) { AutoFlush = true };

                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    try
                    {
                        ClipboardPipeProtocol.Dispatch(line,
                            (type, item) => { if (type == "clip") Changed?.Invoke(item); },
                            (type, paths) => { if (type == "files") FilesCopied?.Invoke(paths); });
                    }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                    {
                        AgentLog.Write("Clipboard pipe: bad message: " + ex.Message);
                    }
                }

                AgentLog.Write("Clipboard: user helper disconnected.");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_cancel.IsCancellationRequested)
                    return;
                AgentLog.Write("Clipboard pipe: " + ex.Message);
                _cancel.Token.WaitHandle.WaitOne(500);
            }
            finally
            {
                lock (_gate)
                {
                    _writer = null;
                    _pipe = null;
                }
            }
        }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        lock (_gate)
        {
            try { _pipe?.Dispose(); } catch { /* closing */ }
        }
    }
}

// ---------- Full control, user side (the first agent process stays open, hidden) ----------

internal static class ClipboardRelay
{
    public static void Run(int session)
    {
        AgentLog.Write("Clipboard relay: started (user side of full control).");

        using var sync = new ClipboardSync();
        sync.Log += AgentLog.Write;

        using var invoker = new Control(); // to run clipboard calls on this (STA) thread
        _ = invoker.Handle;

        var context = new ApplicationContext();
        new Thread(() => Connect(session, sync, invoker, context)) { IsBackground = true, Name = "ClipboardRelay" }.Start();

        Application.Run(context);
        AgentLog.Write("Clipboard relay: stopped.");
    }

    private static void Connect(int session, ClipboardSync sync, Control invoker, ApplicationContext context)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ClipboardPipeProtocol.PipeName(session), PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(60_000); // the agent window starts a few seconds after the service

            // The real pipe is created by the SYSTEM agent window. A pipe made by any other (non-admin) program
            // has that program's account as owner - then nothing is sent or received.
            if (!ClipboardPipeProtocol.IsOwnedBySystem(pipe))
            {
                AgentLog.Write("Clipboard relay: pipe not created by the agent - not used.");
                return;
            }

            AgentLog.Write("Clipboard relay: connected.");

            var gate = new object();
            var writer = new StreamWriter(pipe, ClipboardPipeProtocol.Utf8, 1 << 16, leaveOpen: true) { AutoFlush = true };
            void Send(string line)
            {
                lock (gate)
                {
                    try { writer.WriteLine(line); } catch (Exception ex) { AgentLog.Write("Clipboard relay write failed: " + ex.Message); }
                }
            }

            sync.Changed += item => Task.Run(() => Send(ClipboardPipeProtocol.Item("clip", item)));
            sync.FilesCopied += paths => Task.Run(() => Send(ClipboardPipeProtocol.Files("files", paths)));

            using var reader = new StreamReader(pipe, ClipboardPipeProtocol.Utf8, false, 1 << 16, leaveOpen: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                try
                {
                    ClipboardPipeProtocol.Dispatch(line,
                        (type, item) => { if (type == "set") invoker.BeginInvoke(new Action(() => sync.Set(item))); },
                        (type, paths) => { if (type == "setfiles") invoker.BeginInvoke(new Action(() => sync.SetFiles(paths))); });
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    AgentLog.Write("Clipboard relay: bad message: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AgentLog.Write("Clipboard relay: " + ex.Message);
        }
        finally
        {
            // Session over (agent window closed) or never connected: this process ends.
            try { invoker.BeginInvoke(new Action(context.ExitThread)); } catch { /* already closing */ }
        }
    }
}
