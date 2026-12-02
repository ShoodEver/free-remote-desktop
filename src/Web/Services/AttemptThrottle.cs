using System.Collections.Concurrent;

namespace AvantRD.Web.Services;

// Locks a key (client IP) for a while after too many failed attempts.
public abstract class AttemptThrottle(int maxFailures, TimeSpan lockTime)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset LockedUntil;
    }

    public bool IsLocked(string key)
    {
        return _entries.TryGetValue(key, out var entry) && entry.LockedUntil > DateTimeOffset.UtcNow;
    }

    public void RegisterFailure(string key)
    {
        var entry = _entries.GetOrAdd(key, _ => new Entry());
        lock (entry)
        {
            var now = DateTimeOffset.UtcNow;
            if (entry.LockedUntil != default && entry.LockedUntil <= now)
            {
                entry.Failures = 0;
                entry.LockedUntil = default;
            }

            entry.Failures++;
            if (entry.Failures >= maxFailures)
                entry.LockedUntil = now + lockTime;
        }
    }

    public void Reset(string key) => _entries.TryRemove(key, out _);

    // IPs locked right now (for the admin page's Unblock list). Kept in memory only - a restart clears them too.
    public IReadOnlyList<(string Key, DateTimeOffset LockedUntil)> Locked()
    {
        var now = DateTimeOffset.UtcNow;
        return _entries
            .Where(pair => pair.Value.LockedUntil > now)
            .Select(pair => (pair.Key, pair.Value.LockedUntil))
            .OrderBy(item => item.LockedUntil)
            .ToList();
    }
}
