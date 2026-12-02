using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using AvantRD.Web.Services;

namespace AvantRD.Web.Hubs;

// One hub for all sides:
// - Admin pages (logged in): live status, viewer, end session.
// - Agent (anonymous): proves itself with the key from its file name.
// The server only relays short WebRTC setup messages. Video and input go directly
// between the two PCs (or through TURN), never through this hub.
public sealed class SupportHub(
    SessionCodeService sessions,
    CodeEntryThrottle codeThrottle,
    IOptions<IceOptions> ice,
    ILogger<SupportHub> log) : Hub
{
    public const string Path = "/hub/support";
    public const string AdminsGroup = "admins";

    // Messages sent to clients
    public const string SessionsChanged = "SessionsChanged"; // -> admins
    public const string SessionEnded = "SessionEnded";       // -> agent, viewer
    public const string ViewerJoined = "ViewerJoined";       // -> agent
    public const string ViewerLeft = "ViewerLeft";           // -> agent
    public const string ViewerReplaced = "ViewerReplaced";   // -> old viewer tab
    public const string AgentLeft = "AgentLeft";             // -> viewer
    public const string Signal = "Signal";                   // -> agent / viewer (type, data)

    private static readonly HashSet<string> SignalTypes = ["offer", "answer", "ice"];
    private const int MaxSignalLength = 60 * 1024;

    public override async Task OnConnectedAsync()
    {
        if (Context.User?.Identity?.IsAuthenticated == true)
            await Groups.AddToGroupAsync(Context.ConnectionId, AdminsGroup);

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var changed = false;

        var agentSession = sessions.FindByAgentConnection(Context.ConnectionId);
        if (agentSession is not null)
        {
            var viewer = agentSession.ViewerConnectionId;
            agentSession.AgentConnectionId = null;
            agentSession.ViewerConnectionId = null;
            sessions.End(agentSession);
            if (viewer is not null)
                await Clients.Client(viewer).SendAsync(AgentLeft);

            log.LogInformation("Agent disconnected from session {Code}", agentSession.Code);
            changed = true;
        }

        var viewerSession = sessions.FindByViewerConnection(Context.ConnectionId);
        if (viewerSession is not null)
        {
            sessions.DetachViewer(viewerSession, Context.ConnectionId);
            if (viewerSession.AgentConnectionId is { } agent)
                await Clients.Client(agent).SendAsync(ViewerLeft);

            changed = true;
        }

        if (changed)
            await NotifyAdmins(Clients);

        await base.OnDisconnectedAsync(exception);
    }

    // ---------- Agent ----------

    // Returns false if the key is wrong, expired or already used.
    public async Task<bool> AgentHello(string key)
    {
        var session = sessions.AttachAgent(key, Context.ConnectionId);
        if (session is null)
        {
            log.LogWarning("Agent hello rejected from {Ip}", Context.GetHttpContext()?.Connection.RemoteIpAddress);
            return false;
        }

        log.LogInformation("Agent connected to session {Code}", session.Code);
        await NotifyAdmins(Clients);
        return true;
    }

    // The user typed the 9-digit code into an agent downloaded earlier (key in its file name used up).
    // Same wrong-code lock as the home page: 10 wrong codes -> IP locked 15 min.
    // Returns "ok", "invalid" or "locked".
    public async Task<string> AgentHelloCode(string code)
    {
        var ip = Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (codeThrottle.IsLocked(ip))
            return "locked";

        SupportSession? session = null;
        if (sessions.TryEnterCode(code, out var found) && found is not null)
            session = sessions.AttachAgent(found.AgentKey, Context.ConnectionId);

        if (session is null)
        {
            codeThrottle.RegisterFailure(ip);
            log.LogWarning("Agent code rejected from {Ip}", ip);
            return "invalid";
        }

        codeThrottle.Reset(ip);
        log.LogInformation("Agent connected to session {Code} (typed code)", session.Code);
        await NotifyAdmins(Clients);
        return "ok";
    }

    public async Task AgentApproval(bool approved)
    {
        var session = sessions.FindByAgentConnection(Context.ConnectionId);
        if (session is null || !sessions.SetApproval(session, approved))
            return;

        log.LogInformation("Session {Code} {Result} by user", session.Code, approved ? "approved" : "declined");
        await NotifyAdmins(Clients);
    }

    // STUN + TURN (short-lived password) for the agent's peer connection. Only after AgentHello.
    public List<IceServer> GetIceServers() =>
        sessions.FindByAgentConnection(Context.ConnectionId) is null ? [] : ice.Value.ToRtcIceServers();

    public async Task SignalToViewer(string type, string data)
    {
        if (!IsValidSignal(type, data))
            return;

        var viewer = sessions.FindByAgentConnection(Context.ConnectionId)?.ViewerConnectionId;
        if (viewer is not null)
            await Clients.Client(viewer).SendAsync(Signal, type, data);
    }

    // ---------- Admin ----------

    // Viewer page joins an approved session. Returns false if not possible.
    [Authorize]
    public async Task<bool> ViewerJoin(string code)
    {
        var session = sessions.Find(code);
        if (session is null || !sessions.AttachViewer(session, Context.ConnectionId, out var previousViewer))
            return false;

        if (previousViewer is not null && previousViewer != Context.ConnectionId)
            await Clients.Client(previousViewer).SendAsync(ViewerReplaced);

        if (session.AgentConnectionId is { } agent)
            await Clients.Client(agent).SendAsync(ViewerJoined);

        log.LogInformation("Technician joined session {Code}", session.Code);
        await NotifyAdmins(Clients);
        return true;
    }

    [Authorize]
    public async Task SignalToAgent(string code, string type, string data)
    {
        if (!IsValidSignal(type, data))
            return;

        var session = sessions.Find(code);
        if (session is null || session.ViewerConnectionId != Context.ConnectionId)
            return;

        if (session.AgentConnectionId is { } agent)
            await Clients.Client(agent).SendAsync(Signal, type, data);
    }

    // Ends a live session, or removes a waiting / finished one from the list.
    [Authorize]
    public async Task EndSession(string code)
    {
        var session = sessions.Find(code);
        if (session is null)
            return;

        if (session.IsLive)
        {
            var agent = session.AgentConnectionId;
            var viewer = session.ViewerConnectionId;
            session.ViewerConnectionId = null;
            sessions.End(session);

            if (agent is not null)
                await Clients.Client(agent).SendAsync(SessionEnded);
            if (viewer is not null)
                await Clients.Client(viewer).SendAsync(SessionEnded);

            log.LogInformation("Technician ended session {Code}", session.Code);
        }
        else
        {
            sessions.Remove(code);
        }

        await NotifyAdmins(Clients);
    }

    public static Task NotifyAdmins(IHubClients<IClientProxy> clients) =>
        clients.Group(AdminsGroup).SendAsync(SessionsChanged);

    private static bool IsValidSignal(string type, string data) =>
        SignalTypes.Contains(type) && !string.IsNullOrEmpty(data) && data.Length <= MaxSignalLength;
}
