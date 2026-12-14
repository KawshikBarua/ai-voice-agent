using AiReceptionist.SuperAdmin.Security;

namespace AiReceptionist.SecurityTests;

/// <summary>A console cookie is honoured only while its sign-in is (ConsoleSessions), so a copy of it
/// is worth nothing after signing out or a new password.</summary>
internal static class ConsoleSessionTests
{
    public static void Run()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var sessions = new ConsoleSessions(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Platform:SessionHours"] = "8" }).Build());

        var first = sessions.Start(1, "hash", now);
        var second = sessions.Start(1, "hash", now);
        Check.That(first != second && sessions.IsLive(first, "hash", now), "a console sign-in is honoured");
        Check.That(!sessions.IsLive(null, "hash", now) && !sessions.IsLive("made-up", "hash", now),
            "a console cookie from before sign-ins were tracked, or naming none, is refused");

        sessions.End(first);
        Check.That(!sessions.IsLive(first, "hash", now), "signing out of the console ends every copy of its cookie");
        Check.That(sessions.IsLive(second, "hash", now), "another browser's console sign-in is unaffected");

        Check.That(!sessions.IsLive(second, "new-hash", now), "a new console password ends the sign-ins made with the old one");
        Check.That(!sessions.IsLive(second, "hash", now), "a refused console sign-in stays refused");

        var third = sessions.Start(1, "hash", now);
        Check.That(!sessions.IsLive(third, null, now), "losing the super admin role ends the console sign-in");

        var fourth = sessions.Start(1, "hash", now);
        Check.That(sessions.IsLive(fourth, "hash", now.AddHours(7)) && sessions.IsLive(fourth, "hash", now.AddHours(14)),
            "a console sign-in in use stays live");
        Check.That(!sessions.IsLive(fourth, "hash", now.AddHours(23)), "one left unused past the limit does not");
    }
}
