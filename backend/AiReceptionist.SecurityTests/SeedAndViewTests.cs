using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using AiReceptionist.Api.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReceptionist.SecurityTests;

internal static class SeedAndViewTests
{
    public static void Run()
    {
        var empty = new ConfigurationBuilder().Build();
        string Seed(bool development) => DbInitializer.SeedPassword(
            empty, "Seed:SuperAdminPassword", "Super123!", development, NullLogger.Instance);
        Check.That(Seed(true) == "Super123!", "Development keeps the documented demo password");
        Check.That(Seed(false) != "Super123!" && Seed(false).Length >= 32 && Seed(false) != Seed(false),
            "outside Development an unconfigured seed password is random");

        // Razor HTML-encodes, but the browser decodes an attribute before running it as script.
        const string name = "x');alert(1);//";
        var inHandler = WebUtility.HtmlDecode($"confirm('Disable {HtmlEncoder.Default.Encode(name)}?')");
        Check.That(inHandler.Contains("');alert(1)"), "(why) encoded text still breaks out inside a handler");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AiReceptionist.SuperAdmin", "Views")))
            dir = dir.Parent;
        Check.That(dir is not null, "super admin views found");
        if (dir is null) return;

        var unsafeViews = Directory
            .EnumerateFiles(Path.Combine(dir.FullName, "AiReceptionist.SuperAdmin", "Views"), "*.cshtml",
                SearchOption.AllDirectories)
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "\\son[a-z]+=\"[^\"]*@"))
            .Select(Path.GetFileName)
            .ToList();
        Check.That(unsafeViews.Count == 0,
            $"no view puts server data inside an inline event handler {string.Join(' ', unsafeViews)}");
    }
}
