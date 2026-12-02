using Microsoft.AspNetCore.SignalR.Client;

namespace AvantRD.Agent.Core;

// Connection to the server hub (/hub/support). Only short setup messages go through here -
// video and input go directly between the two PCs (or through TURN).
// No automatic reconnect: the server ends the session when the agent disconnects.
//
// Event handlers run on SignalR's thread: they must not block or wait for a hub call.
public sealed class SupportClient : IAsyncDisposable
{
    public const string HubPath = "/hub/support";

    private readonly HubConnection _hub;
    private readonly SemaphoreSlim _signalLock = new(1, 1);

    public event Action? ViewerJoined;
    public event Action? ViewerLeft;
    public event Action<string, string>? SignalReceived; // type, data (JSON)
    public event Action? SessionEnded;
    public event Action<Exception?>? Disconnected;

    public SupportClient(string serverUrl)
    {
        _hub = new HubConnectionBuilder()
            .WithUrl(serverUrl.TrimEnd('/') + HubPath)
            .Build();

        _hub.On("ViewerJoined", () => ViewerJoined?.Invoke());
        _hub.On("ViewerLeft", () => ViewerLeft?.Invoke());
        _hub.On<string, string>("Signal", (type, data) => SignalReceived?.Invoke(type, data));
        _hub.On("SessionEnded", () => SessionEnded?.Invoke());
        _hub.Closed += ex =>
        {
            Disconnected?.Invoke(ex);
            return Task.CompletedTask;
        };
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default) => _hub.StartAsync(cancellationToken);

    // False = key wrong, expired or already used.
    public Task<bool> HelloAsync(string key) => _hub.InvokeAsync<bool>("AgentHello", key);

    // The 9-digit code the user typed (agent downloaded earlier). Returns "ok", "invalid" or "locked".
    public Task<string> HelloWithCodeAsync(string code) => _hub.InvokeAsync<string>("AgentHelloCode", code);

    public Task SendApprovalAsync(bool approved) => _hub.InvokeAsync("AgentApproval", approved);

    // STUN + TURN for the peer connection. Asked again for every new viewer (TURN passwords expire).
    public Task<List<IceServerInfo>> GetIceServersAsync() => _hub.InvokeAsync<List<IceServerInfo>>("GetIceServers");

    // type: "offer" / "ice". Sent one at a time so the order is kept.
    public async Task SendSignalAsync(string type, string data)
    {
        await _signalLock.WaitAsync();
        try
        {
            await _hub.InvokeAsync("SignalToViewer", type, data);
        }
        finally
        {
            _signalLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _hub.DisposeAsync();
        _signalLock.Dispose();
    }
}
