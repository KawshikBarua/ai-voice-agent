namespace AiReceptionist.SuperAdmin.Security;

/// <summary>
/// The second sign-in step for the console. On when <c>ConsoleMfa:TotpSecret</c> is set. A code is
/// accepted once only, so one seen over a shoulder cannot be replayed.
/// </summary>
public sealed class ConsoleMfa
{
    public const string ConfigKey = "ConsoleMfa:TotpSecret";

    private readonly byte[]? _key;
    private readonly Dictionary<int, long> _lastStep = new();
    private readonly object _gate = new();

    public ConsoleMfa(IConfiguration config)
    {
        var secret = config[ConfigKey];
        if (string.IsNullOrWhiteSpace(secret)) return;

        _key = Totp.DecodeBase32(secret);
        if (_key.Length < 16)
            throw new InvalidOperationException($"{ConfigKey} is too short. Generate one with `-- totp`.");
    }

    public bool Enabled => _key is not null;

    public bool Verify(int userId, string? code, DateTimeOffset now)
    {
        if (_key is null) return true;
        if (Totp.Match(_key, code, now) is not { } step) return false;

        lock (_gate)
        {
            if (_lastStep.TryGetValue(userId, out var last) && step <= last) return false;
            _lastStep[userId] = step;
            return true;
        }
    }
}
