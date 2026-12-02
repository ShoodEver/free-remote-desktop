using AvantRD.Agent.Core;
using AvantRD.Agent.Windows.FullControl;
using AvantRD.Agent.Windows.Input;
using AvantRD.Agent.Windows.Video;

namespace AvantRD.Agent.Windows;

// Agent window: key from the file name or a typed code, Approve / Decline,
// then stream the screen and apply mouse/keyboard while the technician's viewer is open.
// fullControl (Phase 3): runs as SYSTEM, started by the temporary service - also UAC, lock screen,
// admin windows and Ctrl+Alt+Del. The window closes itself when the session is over, so the service is removed.
internal sealed class MainForm : Form
{
    private readonly string _serverUrl;
    private readonly string? _initialKey;
    private readonly bool _relayOnly;
    private readonly bool _fullControl;
    private readonly int _clipPid;        // full control: process id of the user-side clipboard helper
    private readonly object _gate = new();

    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 48, Font = new Font("Segoe UI", 11f) };
    private readonly Panel _codePanel = new() { Dock = DockStyle.Top, Height = 72, Visible = false };
    private readonly Label _codeLabel = new() { Text = "Enter the 9-digit code from your technician:", AutoSize = true, Left = 0, Top = 0 };
    private readonly TextBox _codeBox = new() { Width = 170, Left = 0, Top = 26, MaxLength = 64, Font = new Font("Segoe UI", 13f) };
    private readonly Button _connectButton = new() { Text = "Connect", Left = 180, Top = 26, Width = 100, Height = 32 };
    private readonly Panel _approvePanel = new() { Dock = DockStyle.Top, Height = 44, Visible = false };
    private readonly Button _approveButton = new() { Text = "Approve", Left = 0, Top = 6, Width = 110, Height = 32 };
    private readonly Button _declineButton = new() { Text = "Decline", Left = 120, Top = 6, Width = 110, Height = 32 };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };

    private volatile SupportClient? _client;
    private volatile PeerSession? _peer;
    private volatile ScreenStreamer? _streamer;
    private volatile InputInjector? _input;
    private volatile FileTransfer? _files;
    private volatile CursorWatcher? _cursor;
    private IReadOnlyList<string>? _lastCopiedFiles; // re-offered when the viewer (re)connects
    private readonly string _transferRoot; // received files wait here until pasted (deleted on close)
    private IClipboardBridge? _clipboard; // ClipboardSync (limited) or ClipboardPipe (full control)
    private readonly ClipboardMessages.Assembler _clipboardIn = new();
    private int _clipboardId;
    private volatile bool _accepted;     // key or code accepted by the server
    private volatile bool _sessionOver;

    public MainForm(string serverUrl, string? initialKey, bool relayOnly, bool fullControl, int clipPid = 0)
    {
        _serverUrl = serverUrl;
        _initialKey = initialKey;
        _relayOnly = relayOnly;
        _fullControl = fullControl;
        _clipPid = clipPid;

        // Must be readable by the user's Explorer (Paste). SYSTEM's own temp folder is not, so full control uses
        // C:\Program Files\AvantRD\Files: readable by users, but only admins / SYSTEM can create or change anything
        // there (a normal account can't prepare or redirect the folder before a session).
        _transferRoot = fullControl
            ? Path.Combine(Installer.Folder, "Files")
            : Path.Combine(Path.GetTempPath(), "AvantRD-Files");

        Text = "AvantRD Remote Support";
        ClientSize = new Size(460, 360);
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(12);

        _codePanel.Controls.AddRange([_codeLabel, _codeBox, _connectButton]);
        _approvePanel.Controls.AddRange([_approveButton, _declineButton]);
        Controls.Add(_log);
        Controls.Add(_approvePanel);
        Controls.Add(_codePanel);
        Controls.Add(_status);
        AcceptButton = _connectButton; // Enter = Connect

        _connectButton.Click += async (_, _) => await ConnectWithCodeAsync();
        _approveButton.Click += async (_, _) => await AnswerAsync(true);
        _declineButton.Click += async (_, _) => await AnswerAsync(false);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Log("Server: " + _serverUrl);
        Log(_fullControl
            ? "Mode: full control (admin prompts, lock screen, Ctrl+Alt+Del)."
            : "Mode: limited (admin prompts and the lock screen can't be controlled).");
        if (_relayOnly)
            Log("Test mode: TURN relay only.");

        _clipboard = _fullControl
            ? new ClipboardPipe(System.Diagnostics.Process.GetCurrentProcess().SessionId, _clipPid)
            : new ClipboardSync();
        _clipboard.Log += Log;
        _clipboard.Changed += OnLocalClipboardChanged;
        _clipboard.FilesCopied += OnLocalFilesCopied;
        DeleteTransferFolder(); // leftovers from an earlier run

        // Started by the service: make sure the window is in front of the user.
        if (_fullControl)
        {
            TopMost = true;
            Activate();
            TopMost = false;
        }

        _ = StartAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _sessionOver = true;
        StopPeer();
        _clipboard?.Dispose();
        _clipboard = null;
        DeleteTransferFolder();
        var client = _client;
        _client = null;
        if (client is not null)
            Task.Run(() => client.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(2));

        base.OnFormClosing(e);
    }

    // ---------- Server ----------

    // First run: key from the file name. Used up / expired / missing: the user types the code.
    // So the user downloads the agent once and only types a new code next time.
    private async Task StartAsync()
    {
        if (_initialKey is not null)
        {
            SetStatus("Connecting...");
            if (await EnsureConnectedAsync() && await HelloWithKeyAsync(_initialKey))
                return;

            Log("The key in the file name is used or expired - asking for a code.");
        }

        ShowCodeEntry("Enter the 9-digit code from your technician.");
    }

    private void ShowCodeEntry(string status)
    {
        SetStatus(status);
        Ui(() =>
        {
            _codePanel.Visible = true;
            _codeBox.Focus();
        });
    }

    private async Task ConnectWithCodeAsync()
    {
        var input = _codeBox.Text;
        var digits = new string(input.Where(char.IsAsciiDigit).ToArray());

        _connectButton.Enabled = false;
        try
        {
#if DEBUG
            // Dev: the key, the /Join/... address or the file name also work.
            if (digits.Length != 9 && SessionKey.Parse(input) is { } key)
            {
                SetStatus("Connecting...");
                if (await EnsureConnectedAsync() && !await HelloWithKeyAsync(key))
                    SetStatus("This key is not valid or has expired.");
                return;
            }
#endif
            if (digits.Length != 9)
            {
                SetStatus("The code has 9 digits. Please check it and try again.");
                return;
            }

            SetStatus("Connecting...");
            if (!await EnsureConnectedAsync())
                return;

            var result = await _client!.HelloWithCodeAsync(digits);
            switch (result)
            {
                case "ok":
                    Log("Code accepted.");
                    OnAccepted();
                    break;
                case "locked":
                    SetStatus("Too many wrong codes. Please try again in 15 minutes.");
                    break;
                default:
                    SetStatus("This code is not valid or has expired. Ask your technician for a new code and enter it here.");
                    break;
            }
        }
        catch (Exception ex)
        {
            SetStatus("Cannot connect to the server. Check the internet connection and click Connect again.");
            Log("Connect failed: " + ex.Message);
        }
        finally
        {
            Ui(() => _connectButton.Enabled = true);
        }
    }

    // One connection to the server, reused for key and code attempts.
    private async Task<bool> EnsureConnectedAsync()
    {
        if (_client is not null)
            return true;

        var client = new SupportClient(_serverUrl);
        client.ViewerJoined += () => _ = StartPeerAsync();
        client.ViewerLeft += OnViewerLeft;
        client.SignalReceived += (type, data) => _peer?.HandleSignal(type, data);
        client.SessionEnded += OnSessionEnded;
        client.Disconnected += OnDisconnected;

        try
        {
            await client.ConnectAsync();
        }
        catch (Exception ex)
        {
            Log("Connect failed: " + ex.Message);
            await client.DisposeAsync();
            ShowCodeEntry("Cannot connect to the server. Check the internet connection and click Connect.");
            return false;
        }

        _client = client;
        return true;
    }

    private async Task<bool> HelloWithKeyAsync(string key)
    {
        if (!await _client!.HelloAsync(key))
            return false;

        Log("Key accepted.");
        OnAccepted();
        return true;
    }

    private void OnAccepted()
    {
        _accepted = true;
        SetStatus("Your technician wants to connect to this PC.");
        Ui(() =>
        {
            _codePanel.Visible = false;
            _approvePanel.Visible = true;
        });
    }

    private async Task AnswerAsync(bool approved)
    {
        _approvePanel.Visible = false;
        if (_client is null)
            return;

        try
        {
            await _client.SendApprovalAsync(approved);
        }
        catch (Exception ex)
        {
            Log("Approval send failed: " + ex.Message);
            return;
        }

        if (approved)
        {
            SetStatus("Approved. Waiting for your technician...");
        }
        else
        {
            _sessionOver = true;
            SetStatus("Declined. You can close this window.");
            CloseSoon();
        }
    }

    private void OnViewerLeft()
    {
        Log("Technician closed the viewer.");
        StopPeer();
        if (!_sessionOver)
            SetStatus("Approved. Waiting for your technician...");
    }

    private void OnSessionEnded()
    {
        _sessionOver = true;
        StopPeer();
        SetStatus("Session ended. You can close this window.");
        CloseSoon();
    }

    private void OnDisconnected(Exception? ex)
    {
        StopPeer();

        // Not accepted yet: the next Connect click opens a new connection.
        if (!_accepted)
        {
            _client = null;
            return;
        }

        if (!_sessionOver)
        {
            _sessionOver = true;
            SetStatus("Disconnected from the server.");
            if (ex is not null)
                Log("Disconnected: " + ex.Message);
            CloseSoon();
        }
    }

    // ---------- Peer (video) ----------

    // Viewer opened: new peer connection + offer (any old one is closed).
    private async Task StartPeerAsync()
    {
        var client = _client;
        if (client is null || _sessionOver)
            return;

        StopPeer();
        Log("Technician opened the viewer.");

        var iceServers = await GetIceServersAsync(client);
        if (!ReferenceEquals(client, _client) || _sessionOver)
            return;

        var peer = new PeerSession(iceServers, client.SendSignalAsync, _relayOnly);
        peer.Log += Log;
        peer.Connected += () => OnPeerConnected(peer);
        peer.Failed += () => Log("Connection failed (network). TURN server may be needed.");
        peer.KeyFrameRequested += () => _streamer?.RequestKeyFrame();
        peer.InputReceived += OnInput;
        peer.ClipboardReceived += OnClipboardFromViewer;

        var files = new FileTransfer(peer, _transferRoot, paths => Ui(() => _clipboard?.SetFiles(paths)), Log);
        peer.FilesTextReceived += files.OnText;
        peer.FilesDataReceived += files.OnData;

        lock (_gate)
        {
            _peer = peer;
            _files = files;
        }

        try
        {
            await peer.StartAsync();
        }
        catch (Exception ex)
        {
            Log("Peer start failed: " + ex.Message);
        }
    }

    // STUN + TURN from the server; STUN only if the server can't give them.
    private async Task<IReadOnlyList<IceServerInfo>> GetIceServersAsync(SupportClient client)
    {
        try
        {
            var servers = await client.GetIceServersAsync();
            if (servers.Count > 0)
            {
                Log("ICE: " + string.Join(", ", servers.SelectMany(server => server.Urls)));
                return servers;
            }
        }
        catch (Exception ex)
        {
            Log("ICE servers not available: " + ex.Message);
        }

        Log("ICE: STUN only (no TURN).");
        return IceServerInfo.StunOnly;
    }

    private void OnPeerConnected(PeerSession peer)
    {
        if (!ReferenceEquals(peer, _peer))
            return;

        SetStatus("Your technician is connected.");
        lock (_gate)
        {
            if (_input is null)
            {
                var input = new InputInjector(CaptureArea());
                input.Log += Log;
                input.SasRequested += OnSasRequested;
                _input = input;
            }

            if (_lastCopiedFiles is { } copied && _files is { } transfer)
            {
                // Give the "files" channel a moment to open, then offer the last copied files again.
                Task.Delay(2000).ContinueWith(_ =>
                {
                    if (ReferenceEquals(transfer, _files))
                        transfer.Offer(copied);
                });
            }

            // Remote cursor shape -> viewer (the video has no cursor). Sent again for each new viewer.
            _cursor?.Dispose();
            var cursorPeer = peer;
            _cursor = new CursorWatcher(css =>
                cursorPeer.SendInputMessage(System.Text.Json.JsonSerializer.Serialize(new { t = "cur", c = css })));

            if (_streamer is null)
            {
                _streamer = new ScreenStreamer((duration, frame) => _peer?.SendVideo(duration, frame), Log);
                _streamer.Start();
            }
            else
            {
                _streamer.RequestKeyFrame();
            }
        }
    }

    private void StopPeer()
    {
        PeerSession? peer;
        ScreenStreamer? streamer;
        InputInjector? input;
        FileTransfer? files;
        CursorWatcher? cursor;
        lock (_gate)
        {
            cursor = _cursor;
            _cursor = null;
            peer = _peer;
            streamer = _streamer;
            input = _input;
            files = _files;
            _peer = null;
            _streamer = null;
            _input = null;
            _files = null;
        }

        cursor?.Dispose();
        files?.Dispose();
        input?.Dispose(); // no keys or buttons left held down
        streamer?.Dispose();
        peer?.Dispose();
    }

    private void OnInput(string json) => _input?.Handle(json);

    // ---------- Clipboard (both ways, text and images) ----------

    // Chunk from the technician's viewer. When complete: put it on this PC's clipboard.
    private void OnClipboardFromViewer(string json)
    {
        var item = _clipboardIn.Add(json);
        if (item is not null)
            Ui(() => _clipboard?.Set(item));
    }

    // Something was copied on this PC: send it to the technician (only while the viewer is connected).
    private void OnLocalClipboardChanged(ClipboardItem item)
    {
        var peer = _peer;
        if (peer is null || !peer.IsConnected)
        {
            AgentLog.Write("Clipboard: viewer not connected - not sent.");
            return;
        }

        var chunks = ClipboardMessages.Split(item, Interlocked.Increment(ref _clipboardId));
        Task.Run(() =>
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                if (!peer.SendClipboard(chunks[i]))
                {
                    AgentLog.Write("Clipboard: send failed at chunk " + i + ".");
                    return;
                }
                if (i % 16 == 15)
                    Thread.Sleep(10); // don't flood the connection with a big image
            }

            Log($"Clipboard: sent {ClipboardSync.Describe(item)} to the technician.");
        });
    }

    // ---------- Files (Explorer copy / viewer drop) ----------

    // Files copied on this PC: offer them to the technician (he clicks Download in the viewer).
    private void OnLocalFilesCopied(IReadOnlyList<string> paths)
    {
        _lastCopiedFiles = paths;
        var files = _files;
        if (files is null || _peer?.IsConnected != true)
        {
            AgentLog.Write("Files copied, viewer not connected - offered when it connects.");
            return;
        }

        try
        {
            files.Offer(paths);
        }
        catch (Exception ex)
        {
            Log("File offer failed: " + ex.Message);
        }
    }

    private void DeleteTransferFolder()
    {
        try
        {
            if (Directory.Exists(_transferRoot))
                Directory.Delete(_transferRoot, recursive: true);

            // Full control (Debug): also remove C:\Program Files\AvantRD if nothing else is in it.
            var parent = Path.GetDirectoryName(_transferRoot);
            if (_fullControl && parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex)
        {
            AgentLog.Write("Transfer folder not deleted: " + ex.Message);
        }
    }

    // Ctrl+Alt+Del from the viewer. Only the service can send it (Windows rule).
    private void OnSasRequested()
    {
        if (!_fullControl)
        {
            Log("Ctrl+Alt+Del needs full control (the admin prompt was not accepted).");
            return;
        }

        Task.Run(() =>
        {
            if (SasPipe.Send(out var error))
                Log("Ctrl+Alt+Del sent.");
            else
                Log("Ctrl+Alt+Del failed: " + error);
        });
    }

    // Full control: close the window (and so remove the temporary service) shortly after the session is over.
    private void CloseSoon()
    {
        if (!_fullControl)
            return;

        Log("This window closes in 10 seconds.");
        Ui(() =>
        {
            var timer = new System.Windows.Forms.Timer { Interval = 10_000 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                Close();
            };
            timer.Start();
        });
    }

    // Same area the streamer captures: primary screen, even size.
    private static Rectangle CaptureArea()
    {
        var bounds = Screen.PrimaryScreen!.Bounds;
        return new Rectangle(bounds.Left, bounds.Top, bounds.Width & ~1, bounds.Height & ~1);
    }

    // ---------- UI helpers ----------

    private void SetStatus(string text)
    {
        AgentLog.Write("Status: " + text);
        Ui(() => _status.Text = text);
    }

    private void Log(string text)
    {
        AgentLog.Write(text);
        Ui(() => _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine));
    }

    private void Ui(Action action)
    {
        if (IsDisposed || Disposing)
            return;

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // window is closing
            }
        }
        else
        {
            action();
        }
    }
}
