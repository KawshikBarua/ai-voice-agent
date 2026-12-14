namespace AiReceptionist.SuperAdmin.Security;

/// <summary>
/// The console sign-ins that are still good. The cookie is not proof by itself: a copy of it would
/// go on working after signing out or changing the password. So the cookie only names an entry here,
/// and every request checks that entry.
///
/// Kept in memory, because the console is a single process. Restarting it signs everyone out.
/// </summary>
public sealed class ConsoleSessions
{
    /// <summary>The cookie's claim that names its entry.</summary>
    public const string Claim = "console_session";

    private sealed record Entry(int UserId, string PasswordHash, DateTimeOffset LastSeen);

    private readonly Dictionary<string, Entry> _entries = new();
    private readonly object _gate = new();
    private readonly TimeSpan _idleLimit;

    public ConsoleSessions(IConfiguration config) => _idleLimit = IdleLimit(config);

    /// <summary>How long a sign-in lasts without being used. The cookie expires by the same setting.</summary>
    public static TimeSpan IdleLimit(IConfiguration config) =>
        TimeSpan.FromHours(config.GetValue("Platform:SessionHours", 8));

    /// <summary>Records a sign-in and returns the id for its cookie.</summary>
    public string Start(int userId, string passwordHash, DateTimeOffset now)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            foreach (var old in _entries.Where(e => now - e.Value.LastSeen > _idleLimit).Select(e => e.Key).ToList())
                _entries.Remove(old);
            _entries[id] = new Entry(userId, passwordHash, now);
        }
        return id;
    }

    /// <summary>Ends a sign-in: its cookie, and any copy of it, is refused from now on.</summary>
    public void End(string? id)
    {
        if (id is null) return;
        lock (_gate) _entries.Remove(id);
    }

    /// <summary>
    /// Whether the sign-in may still be honoured. <paramref name="currentPasswordHash"/> is the
    /// account's hash as the database has it now, null when it is no longer a super admin. Once
    /// refused, a sign-in stays refused.
    /// </summary>
    public bool IsLive(string? id, string? currentPasswordHash, DateTimeOffset now)
    {
        if (id is null) return false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return false;
            if (currentPasswordHash != entry.PasswordHash || now - entry.LastSeen > _idleLimit)
            {
                _entries.Remove(id);
                return false;
            }
            _entries[id] = entry with { LastSeen = now };
            return true;
        }
    }

    /// <summary>The account a sign-in belongs to, or null when there is no such sign-in.</summary>
    public int? UserOf(string? id)
    {
        if (id is null) return null;
        lock (_gate) return _entries.TryGetValue(id, out var entry) ? entry.UserId : null;
    }
}
