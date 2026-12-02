using System.Text.Json;
using AvantRD.Agent.Core;

namespace AvantRD.Agent.Windows;

// File copy over the "files" data channel (one per viewer connection). Files only, no folders.
//
// Technician -> this PC (he drops files on the viewer):
//   viewer: {t:'up-start', count, total}  then per file {t:'file', i, name, size} + binary chunks + {t:'file-end', i}
//           then {t:'up-end'}  (or {t:'up-cancel'})
//   agent:  saves them in a temporary folder, puts them on this PC's clipboard -> user / technician right-click Paste.
//           replies {t:'up-done', count}
//
// This PC -> technician (something copies files here):
//   agent:  {t:'offer', files:[{name, size}], total, skipped}  (skipped = folders, not sent)
//   viewer: {t:'get'} -> agent: {t:'down-start', count, total}, per file {t:'file', i, name, size} + chunks + {t:'file-end', i},
//           then {t:'down-end'}. The viewer confirms with {t:'ack', bytes} and the agent never runs more than
//           1 MB ahead (SIPSorcery has no send buffer limit). {t:'down-cancel'} stops it.
internal sealed class FileTransfer : IDisposable
{
    private const int ChunkSize = 16 * 1024;
    private const long Window = 1024 * 1024;

    private readonly PeerSession _peer;
    private readonly string _root;
    private readonly Action<IReadOnlyList<string>> _putOnClipboard;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    // Receiving (technician -> here). Data channel thread only.
    private string? _batch;
    private FileStream? _file;
    private string? _filePath;
    private readonly List<string> _received = [];

    // Sending (here -> technician).
    private List<string> _offer = [];
    private CancellationTokenSource? _sendCancel;
    private long _acked;
    private readonly AutoResetEvent _ackSignal = new(false);
    private bool _disposed;

    // root = temporary folder the user can read (deleted when the agent closes).
    public FileTransfer(PeerSession peer, string root, Action<IReadOnlyList<string>> putOnClipboard, Action<string> log)
    {
        _peer = peer;
        _root = root;
        _putOnClipboard = putOnClipboard;
        _log = log;
    }

    // ---------- Messages from the viewer ----------

    public void OnText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            switch (m.GetProperty("t").GetString())
            {
                case "up-start":
                    StartBatch();
                    break;
                case "file":
                    OpenFile(m.GetProperty("name").GetString() ?? "file");
                    break;
                case "file-end":
                    CloseFile(keep: true);
                    break;
                case "up-end":
                    FinishBatch();
                    break;
                case "up-cancel":
                    CancelBatch();
                    break;
                case "get":
                    StartSending();
                    break;
                case "down-cancel":
                    _sendCancel?.Cancel();
                    break;
                case "ack":
                    Interlocked.Exchange(ref _acked, m.GetProperty("bytes").GetInt64());
                    _ackSignal.Set();
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            _log("Bad file message: " + ex.Message);
        }
        catch (IOException ex)
        {
            _log("File copy failed: " + ex.Message);
            CancelBatch();
            Send(new { t = "up-failed", error = ex.Message });
        }
    }

    public void OnData(byte[] data)
    {
        try
        {
            _file?.Write(data, 0, data.Length);
        }
        catch (IOException ex)
        {
            _log("File copy failed: " + ex.Message);
            CancelBatch();
            Send(new { t = "up-failed", error = ex.Message });
        }
    }

    // ---------- Technician -> this PC ----------

    private void StartBatch()
    {
        CancelBatch();
        Directory.CreateDirectory(_root);
        _batch = Path.Combine(_root, DateTime.Now.ToString("HHmmss-fff"));
        Directory.CreateDirectory(_batch);
        _received.Clear();
    }

    private void OpenFile(string name)
    {
        CloseFile(keep: false);
        if (_batch is null)
            return;

        var path = UniquePath(_batch, SafeName(name));
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _filePath = path;
    }

    private void CloseFile(bool keep)
    {
        var file = _file;
        var path = _filePath;
        _file = null;
        _filePath = null;
        if (file is null || path is null)
            return;

        file.Dispose();
        if (keep)
            _received.Add(path);
        else
            TryDelete(path);
    }

    private void FinishBatch()
    {
        CloseFile(keep: false); // an unfinished file is not kept
        var files = _received.ToList();
        _received.Clear();
        _batch = null;
        if (files.Count == 0)
            return;

        _putOnClipboard(files);
        _log($"Files received: {files.Count} - right-click Paste to copy them where you want.");
        Send(new { t = "up-done", count = files.Count });
    }

    private void CancelBatch()
    {
        CloseFile(keep: false);
        if (_batch is not null)
        {
            try { Directory.Delete(_batch, recursive: true); } catch { /* best effort */ }
            _batch = null;
        }
        _received.Clear();
    }

    // ---------- This PC -> technician ----------

    // Called when files are copied on this PC. Only files - folders are skipped (zip them first).
    public void Offer(IReadOnlyList<string> paths)
    {
        var files = paths.Where(File.Exists).ToList();
        var skipped = paths.Count - files.Count;
        AgentLog.Write($"Files: offering {files.Count}, skipped {skipped}.");
        lock (_gate)
            _offer = files;

        Send(new
        {
            t = "offer",
            files = files.Select(path => new { name = Path.GetFileName(path), size = new FileInfo(path).Length }),
            total = files.Sum(path => new FileInfo(path).Length),
            skipped
        });
    }

    private void StartSending()
    {
        List<string> files;
        CancellationTokenSource cancel;
        lock (_gate)
        {
            _sendCancel?.Cancel();
            cancel = _sendCancel = new CancellationTokenSource();
            files = [.. _offer];
        }

        Task.Run(() => SendFiles(files, cancel.Token));
    }

    private void SendFiles(List<string> files, CancellationToken cancel)
    {
        long sent = 0;
        Interlocked.Exchange(ref _acked, 0);
        try
        {
            var total = files.Sum(path => new FileInfo(path).Length);
            Send(new { t = "down-start", count = files.Count, total });

            var buffer = new byte[ChunkSize];
            for (var i = 0; i < files.Count; i++)
            {
                var info = new FileInfo(files[i]);
                Send(new { t = "file", i, name = info.Name, size = info.Length });

                using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        // Wait until the viewer is less than 1 MB behind.
                        while (sent - Interlocked.Read(ref _acked) > Window)
                        {
                            cancel.ThrowIfCancellationRequested();
                            _ackSignal.WaitOne(200);
                        }
                        cancel.ThrowIfCancellationRequested();

                        if (!_peer.SendFilesData(buffer[..read]))
                            throw new OperationCanceledException();
                        sent += read;
                    }
                }

                Send(new { t = "file-end", i });
            }

            Send(new { t = "down-end" });
            _log($"Files sent to the technician: {files.Count}.");
        }
        catch (OperationCanceledException)
        {
            Send(new { t = "down-cancelled" });
        }
        catch (Exception ex)
        {
            _log("File send failed: " + ex.Message);
            Send(new { t = "down-failed", error = ex.Message });
        }
    }

    // ---------- Helpers ----------

    private void Send(object message)
    {
        if (!_disposed && !_peer.SendFilesText(JsonSerializer.Serialize(message)))
            AgentLog.Write("Files: message not sent (channel not open).");
    }

    private static string SafeName(string name)
    {
        var file = Path.GetFileName(name.Replace('/', '\\'));
        foreach (var c in Path.GetInvalidFileNameChars())
            file = file.Replace(c, '_');
        return string.IsNullOrWhiteSpace(file) ? "file" : file;
    }

    private static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{stem} ({n}){extension}");
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    public void Dispose()
    {
        _disposed = true;
        _sendCancel?.Cancel();
        CloseFile(keep: false);
    }
}
