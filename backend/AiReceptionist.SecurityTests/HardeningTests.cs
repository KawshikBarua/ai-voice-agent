using AiReceptionist.Api.Common;
using AiReceptionist.Api.Services;
using AiReceptionist.SuperAdmin.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReceptionist.SecurityTests;

internal static class HardeningTests
{
    public static void Run()
    {
        Lockout();
        Secrets();
        Sessions();
        TwoStep();
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value)))
            .Build();

    private static void Lockout()
    {
        var throttle = new LoginThrottle(new MemoryCache(new MemoryCacheOptions()),
            Config(("Auth:MaxFailedLogins", "5")));
        for (var i = 0; i < 4; i++) throttle.RecordFailure("a@x.test");
        Check.That(!throttle.IsLocked("a@x.test"), "account stays open below the failure limit");
        throttle.RecordFailure(" A@X.test ");
        Check.That(throttle.IsLocked("a@x.test"), "account locks at the limit, however the email is typed");
        Check.That(!throttle.IsLocked("b@x.test"), "another account is unaffected");
        throttle.Reset("a@x.test");
        Check.That(!throttle.IsLocked("a@x.test"), "a successful sign-in clears the count");
    }

    private static void Secrets()
    {
        var keyed = Config((SecretProtector.ConfigKey, SecretProtector.NewKey()));
        var stored = SecretProtector.Protect(keyed, "example-secret")!;
        Check.That(stored.StartsWith("enc:v1:") && !stored.Contains("example-secret"), "secret is stored encrypted");
        Check.That(SecretProtector.Unprotect(keyed, stored) == "example-secret", "secret reads back with the key");
        Check.That(SecretProtector.Unprotect(Config((SecretProtector.ConfigKey, SecretProtector.NewKey())), stored) is null,
            "another key cannot read it");
        var tampered = stored[..^3] + (stored[^3] == 'A' ? "B" : "A") + stored[^2..];
        Check.That(SecretProtector.Unprotect(keyed, tampered) is null, "a tampered value is rejected");
        Check.That(SecretProtector.Unprotect(keyed, "old-plain-value") == "old-plain-value", "values saved before still read");
        Check.That(SecretProtector.Protect(Config(), "x") == "x", "with no key nothing changes");
        var threw = false;
        try { SecretProtector.ReadKey(Config((SecretProtector.ConfigKey, "short"))); }
        catch (InvalidOperationException) { threw = true; }
        Check.That(threw, "a malformed key stops the app instead of storing plain text");
    }

    private static void Sessions()
    {
        using var ring = new PayloadKeyRing(Config(("Encryption:MaxSessions", "20")),
            NullLogger<PayloadKeyRing>.Instance);
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(ring.PublicKeySpki), out _);
        var wrapped = Convert.ToBase64String(rsa.Encrypt(new byte[32],
            System.Security.Cryptography.RSAEncryptionPadding.OaepSHA256));

        string last = "";
        for (var i = 0; i < 100; i++) last = ring.OpenSession(wrapped)!.SessionId;
        Check.That(ring.SessionCount <= 20, "anonymous encryption sessions are capped");
        Check.That(ring.Resolve(last) is not null, "the newest session survives the cap");
    }

    private static void TwoStep()
    {
        // RFC 6238 appendix B (SHA-1), last six digits.
        var key = System.Text.Encoding.ASCII.GetBytes("12345678901234567890");
        Check.That(Totp.Code(key, 59 / 30) == "287082" && Totp.Code(key, 1111111109 / 30) == "081804",
            "one-time codes match the RFC 6238 vectors");

        var secret = Totp.NewSecret();
        var mfa = new ConsoleMfa(Config((ConsoleMfa.ConfigKey, secret)));
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var code = Totp.Code(Totp.DecodeBase32(secret), now.ToUnixTimeSeconds() / 30);
        Check.That(!mfa.Verify(1, null, now) && !mfa.Verify(1, "", now), "console refuses a sign-in with no code");
        Check.That(!mfa.Verify(1, code, now.AddMinutes(5)), "an expired code is refused");
        Check.That(mfa.Verify(1, code, now), "the current code is accepted");
        Check.That(!mfa.Verify(1, code, now), "the same code cannot be used twice");
        Check.That(!new ConsoleMfa(Config()).Enabled, "two-step sign-in is off until configured");
    }
}
