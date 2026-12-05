using System.Net;
using System.Net.Sockets;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Controllers;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.SecurityTests;

internal static class NetworkTests
{
    public static async Task RunAsync()
    {
        foreach (var ip in new[] { "127.0.0.1", "10.1.2.3", "172.16.0.1", "192.168.1.1", "169.254.169.254",
                     "100.64.0.1", "0.0.0.0", "224.0.0.1", "::1", "fe80::1", "fd00::1", "::ffff:127.0.0.1" })
            Check.That(!PublicNetworkGuard.IsPublic(IPAddress.Parse(ip)), $"{ip} is not public");
        foreach (var ip in new[] { "8.8.8.8", "142.250.70.1", "2606:4700::1111" })
            Check.That(PublicNetworkGuard.IsPublic(IPAddress.Parse(ip)), $"{ip} is public");

        var (notifications, repo) = Fake.Of<INotificationRepository>();
        var controller = new NotificationsController(notifications, Fake.Of<INotificationService>().Instance,
            Fake.Of<ITenantProvider>().Instance);
        foreach (var url in new[] { "https://127.0.0.1/x", "https://localhost/x", "https://[::1]/x",
                     "https://169.254.169.254/latest", "http://fcm.googleapis.com/x" })
        {
            var result = await controller.Subscribe(new SubscribeRequest(url, "k", "a", null, null));
            Check.That(result is BadRequestObjectResult, $"push endpoint {url} is refused");
        }
        Check.That(repo.Calls.Count == 0, "no refused endpoint is stored");
        Check.That(PublicNetworkGuard.IsAcceptableUrl("https://fcm.googleapis.com/fcm/send/abc"),
            "a real push endpoint is still accepted");

        // The connect-time check: a listener on this machine must never be reached.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var http = new HttpClient(PublicNetworkGuard.CreateHandler());
        var blocked = false;
        try { await http.GetAsync($"http://localhost:{port}/"); }
        catch (HttpRequestException) { blocked = true; }
        Check.That(blocked && !listener.Pending(), "outbound handler never connects to a loopback host");
        listener.Stop();
    }
}
