using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AvantRD.Web.Services;

// STUN/TURN servers for WebRTC (viewer page and agent). Set in appsettings ("Ice").
// TURN = our coturn (deploy\coturn\turnserver.conf, "use-auth-secret").
// Passwords are short-lived: username = "<expiry unix time>:avantrd",
// password = Base64(HMAC-SHA1(TurnSecret, username)). TurnSecret = static-auth-secret on the server.
public sealed class IceOptions
{
    public const string SectionName = "Ice";

    public List<string> Urls { get; set; } = [];      // STUN (no password)
    public List<string> TurnUrls { get; set; } = [];  // coturn
    public string TurnSecret { get; set; } = "";
    public int TurnHours { get; set; } = 12;          // how long a TURN password works

    // Shape expected by the browser's RTCPeerConnection({ iceServers }) - the agent gets the same.
    public List<IceServer> ToRtcIceServers()
    {
        var servers = new List<IceServer>();

        if (Urls.Count > 0)
            servers.Add(new IceServer(Urls, null, null));

        if (TurnUrls.Count > 0 && TurnSecret.Length > 0)
        {
            var expiry = DateTimeOffset.UtcNow.AddHours(TurnHours).ToUnixTimeSeconds();
            var username = expiry + ":avantrd";
            var hash = HMACSHA1.HashData(Encoding.UTF8.GetBytes(TurnSecret), Encoding.UTF8.GetBytes(username));
            servers.Add(new IceServer(TurnUrls, username, Convert.ToBase64String(hash)));
        }

        return servers;
    }
}

public sealed record IceServer(
    [property: JsonPropertyName("urls")] List<string> Urls,
    [property: JsonPropertyName("username"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Username,
    [property: JsonPropertyName("credential"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential);
