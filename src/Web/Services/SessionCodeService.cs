using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AvantRD.Web.Services;

public enum SessionStatus
{
    Waiting,         // code created, user has not entered it yet
    CodeEntered,     // user entered the code and got the download
    AgentConnected,  // agent connected (code used up), waiting for the user to approve
    Approved,        // user approved - technician can connect
    Declined,        // user declined
    InSession,       // technician is connected
    Ended            // session finished
}

public sealed class SupportSession
{
    public required string Code { get; init; }

    // Goes into the downloaded file name, so the agent can find its session.
    public required string AgentKey { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }
    public required DateTimeOffset ExpiresUtc { get; init; }

    public SessionStatus Status { get; set; } = SessionStatus.Waiting;

    public string? AgentConnectionId { get; set; }

    // Technician's viewer page connection.
    public string? ViewerConnectionId { get; set; }

    public DateTimeOffset? EndedUtc { get; set; }

    // Code can still be entered / agent can still connect.
    public bool IsUsable(DateTimeOffset now) =>
        (Status is SessionStatus.Waiting or SessionStatus.CodeEntered) && ExpiresUtc > now;

    // Agent is connected.
    public bool IsLive =>
        Status is SessionStatus.AgentConnected or SessionStatus.Approved or SessionStatus.InSession;
}

// In-memory store of support sessions. Lost if the app restarts (acceptable: short-lived).
public sealed class SessionCodeService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    // Declined / ended sessions stay visible on the admin page for this long.
    public static readonly TimeSpan KeepFinishedFor = TimeSpan.FromMinutes(10);

    // Crockford base32: no I, L, O, U - easy to read, no confusion.
    private const string KeyAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int KeyLength = 10;

    private readonly ConcurrentDictionary<string, SupportSession> _sessions = new();

    public SupportSession Create()
    {
        RemoveExpired();

        while (true)
        {
            var now = DateTimeOffset.UtcNow;
            var session = new SupportSession
            {
                Code = RandomNumberGenerator.GetInt32(0, 1_000_000_000).ToString("D9"),
                AgentKey = RandomNumberGenerator.GetString(KeyAlphabet, KeyLength),
                CreatedUtc = now,
                ExpiresUtc = now + Lifetime
            };

            if (_sessions.TryAdd(session.Code, session))
                return session;
        }
    }

    public IReadOnlyList<SupportSession> GetAll()
    {
        RemoveExpired();
        return _sessions.Values.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    public SupportSession? Find(string? code) =>
        _sessions.TryGetValue(Normalize(code), out var session) ? session : null;

    public bool Remove(string? code) => _sessions.TryRemove(Normalize(code), out _);

    // Called when the user enters the code on the website.
    // The code stays usable (user can enter it again) until the agent connects or it expires.
    public bool TryEnterCode(string? input, out SupportSession? session)
    {
        session = null;
        if (!_sessions.TryGetValue(Normalize(input), out var found))
            return false;

        lock (found)
        {
            if (!found.IsUsable(DateTimeOffset.UtcNow))
                return false;

            if (found.Status == SessionStatus.Waiting)
                found.Status = SessionStatus.CodeEntered;
        }

        session = found;
        return true;
    }

    public SupportSession? FindUsableByKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return null;

        var now = DateTimeOffset.UtcNow;
        return _sessions.Values.FirstOrDefault(s =>
            string.Equals(s.AgentKey, key, StringComparison.OrdinalIgnoreCase) && s.IsUsable(now));
    }

    // Agent connects with the key from its file name. Works once - the code is used up.
    public SupportSession? AttachAgent(string? key, string connectionId)
    {
        var session = FindUsableByKey(key);
        if (session is null)
            return null;

        lock (session)
        {
            if (!session.IsUsable(DateTimeOffset.UtcNow))
                return null;

            session.Status = SessionStatus.AgentConnected;
            session.AgentConnectionId = connectionId;
        }

        return session;
    }

    public SupportSession? FindByAgentConnection(string connectionId) =>
        _sessions.Values.FirstOrDefault(s => s.AgentConnectionId == connectionId);

    public SupportSession? FindByViewerConnection(string connectionId) =>
        _sessions.Values.FirstOrDefault(s => s.ViewerConnectionId == connectionId);

    // Technician opens the viewer. Only after the user approved and while the agent is connected.
    // Returns the previous viewer connection (another tab), if any.
    public bool AttachViewer(SupportSession session, string connectionId, out string? previousViewer)
    {
        lock (session)
        {
            previousViewer = null;
            if (session.Status is not (SessionStatus.Approved or SessionStatus.InSession) || session.AgentConnectionId is null)
                return false;

            previousViewer = session.ViewerConnectionId;
            session.ViewerConnectionId = connectionId;
            session.Status = SessionStatus.InSession;
            return true;
        }
    }

    public void DetachViewer(SupportSession session, string connectionId)
    {
        lock (session)
        {
            if (session.ViewerConnectionId != connectionId)
                return;

            session.ViewerConnectionId = null;
            if (session.Status == SessionStatus.InSession)
                session.Status = SessionStatus.Approved;
        }
    }

    public bool SetApproval(SupportSession session, bool approved)
    {
        lock (session)
        {
            if (session.Status != SessionStatus.AgentConnected)
                return false;

            if (approved)
            {
                session.Status = SessionStatus.Approved;
            }
            else
            {
                session.Status = SessionStatus.Declined;
                session.EndedUtc = DateTimeOffset.UtcNow;
            }

            return true;
        }
    }

    public void End(SupportSession session)
    {
        lock (session)
        {
            if (session.Status is SessionStatus.Ended or SessionStatus.Declined)
                return;

            session.Status = SessionStatus.Ended;
            session.EndedUtc = DateTimeOffset.UtcNow;
        }
    }

    // Keeps digits only, so "123 456 789" and "123-456-789" both work.
    public static string Normalize(string? input) =>
        new((input ?? "").Where(char.IsAsciiDigit).ToArray());

    public static string Format(string code) =>
        code.Length == 9 ? $"{code[..3]} {code[3..6]} {code[6..]}" : code;

    private void RemoveExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _sessions)
        {
            var s = pair.Value;
            var expired = s.Status switch
            {
                SessionStatus.Waiting or SessionStatus.CodeEntered => s.ExpiresUtc <= now,
                SessionStatus.Declined or SessionStatus.Ended => s.EndedUtc + KeepFinishedFor <= now,
                _ => false // live sessions do not expire
            };

            if (expired)
                _sessions.TryRemove(pair.Key, out _);
        }
    }
}
