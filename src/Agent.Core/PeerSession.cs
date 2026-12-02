using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace AvantRD.Agent.Core;

// One WebRTC connection to the technician's viewer page.
// The agent is the offerer: it sends the screen as H.264 video and opens three data channels:
// "input" (mouse / keyboard), "clipboard" (text / images both ways, see ClipboardMessages) and
// "files" (file copy both ways: JSON control messages + binary chunks) - separate so big data never delays the mouse.
// A new PeerSession is created every time the viewer joins (the old one is disposed).
public sealed class PeerSession : IDisposable
{
    private const int H264PayloadType = 96;
    private const int VideoClockRate = 90000;

    // Constrained Baseline. level-asymmetry-allowed lets the browser accept a higher level than 3.1.
    private const string H264Parameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f";

    private readonly RTCPeerConnection _pc;
    private readonly Func<string, string, Task> _sendSignal;
    private readonly object _iceLock = new();
    private readonly List<RTCIceCandidateInit> _pendingIce = [];
    private bool _remoteDescriptionSet;
    private RTCDataChannel? _input;
    private RTCDataChannel? _clipboard;
    private RTCDataChannel? _files;
    private volatile bool _closed;

    public event Action<string>? Log;
    public event Action? Connected;
    public event Action? Failed;
    public event Action? KeyFrameRequested;
    public event Action<string>? InputReceived; // JSON message from the viewer
    public event Action<string>? ClipboardReceived; // JSON chunk from the viewer
    public event Action<string>? FilesTextReceived; // JSON control message on "files"
    public event Action<byte[]>? FilesDataReceived; // binary file chunk on "files"

    public bool IsConnected => !_closed && _pc.connectionState == RTCPeerConnectionState.connected;

    // relayOnly: test switch - use TURN only (proves coturn works even when a direct path exists).
    public PeerSession(IEnumerable<IceServerInfo> iceServers, Func<string, string, Task> sendSignal, bool relayOnly = false)
    {
        _sendSignal = sendSignal;

        var config = new RTCConfiguration
        {
            iceServers = iceServers
                .Where(server => server.Urls.Count > 0)
                .Select(server => new RTCIceServer
                {
                    urls = string.Join(",", server.Urls),
                    username = server.Username,
                    credential = server.Credential,
                    credentialType = RTCIceCredentialType.password
                })
                .ToList(),
            iceTransportPolicy = relayOnly ? RTCIceTransportPolicy.relay : RTCIceTransportPolicy.all
        };
        _pc = new RTCPeerConnection(config);

        var video = new MediaStreamTrack(
            new VideoFormat(VideoCodecsEnum.H264, H264PayloadType, VideoClockRate, H264Parameters),
            MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(video);

        _pc.onicecandidate += candidate =>
        {
            if (candidate is not null && !_closed)
                _ = SendAsync("ice", candidate.toJSON());
        };

        _pc.onconnectionstatechange += state =>
        {
            if (_closed)
                return;

            Log?.Invoke("Peer: " + state);
            if (state == RTCPeerConnectionState.connected)
                Connected?.Invoke();
            else if (state == RTCPeerConnectionState.failed)
                Failed?.Invoke();
        };

        // The browser asks for a key frame (PLI / FIR) when it lost video data.
        _pc.OnReceiveReport += (_, media, report) =>
        {
            if (media == SDPMediaTypesEnum.video && IsKeyFrameRequest(report.Feedback))
                KeyFrameRequested?.Invoke();
        };
    }

    public async Task StartAsync()
    {
        _input = await _pc.createDataChannel("input", new RTCDataChannelInit { ordered = true });
        _input.onopen += () => Log?.Invoke("Input channel open.");
        _input.onmessage += (_, _, data) => InputReceived?.Invoke(Encoding.UTF8.GetString(data));

        _clipboard = await _pc.createDataChannel("clipboard", new RTCDataChannelInit { ordered = true });
        _clipboard.onmessage += (_, _, data) => ClipboardReceived?.Invoke(Encoding.UTF8.GetString(data));

        _files = await _pc.createDataChannel("files", new RTCDataChannelInit { ordered = true });
        _files.onmessage += (_, protocol, data) =>
        {
            if (protocol == DataChannelPayloadProtocols.WebRTC_Binary)
                FilesDataReceived?.Invoke(data);
            else
                FilesTextReceived?.Invoke(Encoding.UTF8.GetString(data));
        };

        var offer = _pc.createOffer();
        await _pc.setLocalDescription(offer);
        await SendAsync("offer", offer.toJSON());
    }

    // Signal from the viewer: "answer" or "ice". Remote ICE is buffered until the answer is set.
    public void HandleSignal(string type, string data)
    {
        if (_closed)
            return;

        if (type == "answer")
        {
            if (!RTCSessionDescriptionInit.TryParse(data, out var answer))
            {
                Log?.Invoke("Bad answer from viewer.");
                return;
            }

            var result = _pc.setRemoteDescription(answer);
            if (result != SetDescriptionResultEnum.OK)
            {
                Log?.Invoke("Viewer answer rejected: " + result);
                return;
            }

            List<RTCIceCandidateInit> pending;
            lock (_iceLock)
            {
                _remoteDescriptionSet = true;
                pending = [.. _pendingIce];
                _pendingIce.Clear();
            }

            foreach (var candidate in pending)
                AddIce(candidate);
        }
        else if (type == "ice")
        {
            if (!RTCIceCandidateInit.TryParse(data, out var candidate) || string.IsNullOrEmpty(candidate.candidate))
                return;

            lock (_iceLock)
            {
                if (!_remoteDescriptionSet)
                {
                    _pendingIce.Add(candidate);
                    return;
                }
            }

            AddIce(candidate);
        }
    }

    // accessUnit = one encoded H.264 frame (Annex B). duration = RTP units (90 kHz).
    public void SendVideo(uint duration, byte[] accessUnit)
    {
        if (!IsConnected)
            return;

        try
        {
            _pc.SendVideo(duration, accessUnit);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Send video failed: " + ex.Message);
        }
    }

    // Small message to the viewer on the "input" channel, e.g. {t:'cur', c:'ns-resize'} (remote cursor shape).
    public bool SendInputMessage(string json)
    {
        var channel = _input;
        if (!IsConnected || channel is null || channel.readyState != RTCDataChannelState.open)
            return false;

        try
        {
            channel.send(json);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("Input channel send failed: " + ex.Message);
            return false;
        }
    }

    // One clipboard chunk (JSON) to the viewer. False = not connected.
    public bool SendClipboard(string json)
    {
        var channel = _clipboard;
        if (!IsConnected || channel is null || channel.readyState != RTCDataChannelState.open)
            return false;

        try
        {
            channel.send(json);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("Clipboard send failed: " + ex.Message);
            return false;
        }
    }

    // File transfer channel. False = not connected.
    public bool SendFilesText(string json) => SendOnFiles(channel => channel.send(json));

    public bool SendFilesData(byte[] data) => SendOnFiles(channel => channel.send(data));

    private bool SendOnFiles(Action<RTCDataChannel> send)
    {
        var channel = _files;
        if (!IsConnected || channel is null || channel.readyState != RTCDataChannelState.open)
        {
            Log?.Invoke($"Files channel not ready (connected {IsConnected}, state {channel?.readyState}).");
            return false;
        }

        try
        {
            send(channel);
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("File send failed: " + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        if (_closed)
            return;

        _closed = true;
        try
        {
            _input?.close();
            _clipboard?.close();
            _files?.close();
            _pc.close();
        }
        catch
        {
            // closing anyway
        }
    }

    private void AddIce(RTCIceCandidateInit candidate)
    {
        try
        {
            _pc.addIceCandidate(candidate);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Bad ICE candidate: " + ex.Message);
        }
    }

    private async Task SendAsync(string type, string data)
    {
        try
        {
            await _sendSignal(type, data);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Signal send failed: " + ex.Message);
        }
    }

    private static bool IsKeyFrameRequest(RTCPFeedback? feedback) =>
        feedback is not null &&
        feedback.Header.PacketType == RTCPReportTypesEnum.PSFB &&
        feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR;
}
