namespace AvantRD.Agent.Core;

// One STUN/TURN server from the hub (GetIceServers) - same shape as the browser's iceServers.
// TURN has a short-lived username / password made by the server.
public sealed class IceServerInfo
{
    public List<string> Urls { get; set; } = [];
    public string? Username { get; set; }
    public string? Credential { get; set; }

    // Used if the server can't give any (e.g. an older server version): STUN only, no TURN.
    public static readonly IReadOnlyList<IceServerInfo> StunOnly =
        [new IceServerInfo { Urls = ["stun:stun.l.google.com:19302"] }];
}
