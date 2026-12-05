using AiReceptionist.Api.Services.Interface;
using Microsoft.Extensions.Caching.Memory;

namespace AiReceptionist.Api.Services;

/// <summary>
/// After <c>Auth:MaxFailedLogins</c> wrong passwords for one email, that email is refused until
/// <c>Auth:LockoutMinutes</c> after the first of them, wherever the attempts come from. Applies to
/// unknown addresses too, so a lock says nothing about whether an account exists.
/// Held in memory: a restart clears it, and several instances each count separately.
/// </summary>
public sealed class LoginThrottle : ILoginThrottle
{
    private sealed class Counter
    {
        public int Failures;
    }

    private readonly IMemoryCache _cache;
    private readonly int _maxFailures;
    private readonly TimeSpan _window;
    private readonly object _gate = new();

    public LoginThrottle(IMemoryCache cache, IConfiguration config)
    {
        _cache = cache;
        _maxFailures = Math.Max(3, config.GetValue("Auth:MaxFailedLogins", 20));
        _window = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Auth:LockoutMinutes", 15)));
    }

    public bool IsLocked(string email) =>
        _cache.TryGetValue(Key(email), out Counter? counter) && counter!.Failures >= _maxFailures;

    public void RecordFailure(string email)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(Key(email), out Counter? counter))
                counter = _cache.Set(Key(email), new Counter(), _window);
            counter!.Failures++;
        }
    }

    public void Reset(string email) => _cache.Remove(Key(email));

    private static string Key(string email) => "login-failures:" + email.Trim().ToLowerInvariant();
}
