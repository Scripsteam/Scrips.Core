using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Scrips.BaseDbContext;
using Xunit;

namespace Scrips.Core.Tests;

/// <summary>
/// PROD-4376: the rule for requests made by our own code must never hold for a request from the network. These tests
/// send real requests to a real Kestrel host, also when the host has no peer address.
/// </summary>
public class ClientIpRealHostTests
{
    private const string Forged = "1.2.3.4";

    private static readonly ClientIpResolver.TrustList Trust = ClientIpResolver.TrustList.FromNetworks(new[] { "10.244.0.0/16" });

    [Fact]
    public async Task Tcp_ForgedHeaders_AreIgnored()
    {
        var result = await SendAsync(unixSocket: false);

        Assert.Equal("peer=127.0.0.1 ip=127.0.0.1", result);
    }

    [Fact]
    public async Task UnixSocket_HasNoPeer_AndForgedHeadersAreStillIgnored()
    {
        var result = await SendAsync(unixSocket: true);

        // « peer=none » proves that a real host can have no peer address.
        Assert.Equal("peer=none ip=0.0.0.0", result);
    }

    [Fact]
    public async Task Tcp_WhenAMiddlewareClearsThePeer_ForgedHeadersAreStillIgnored()
    {
        var result = await SendAsync(unixSocket: false, clearPeer: true);

        Assert.Equal("peer=none ip=0.0.0.0", result);
    }

    [Fact]
    public async Task InsideARequest_AContextMadeByOurCode_KeepsTheAddressOurCodeSet()
    {
        var result = await SendAsync(unixSocket: false, ownContextAddress: "203.0.113.5");

        Assert.Equal("peer=none ip=203.0.113.5", result);
    }

    private static async Task<string> SendAsync(bool unixSocket, bool clearPeer = false, string? ownContextAddress = null)
    {
        var socketPath = Path.Combine(Path.GetTempPath(), $"ip{Guid.NewGuid():N}"[..14] + ".sock");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (unixSocket)
                kestrel.ListenUnixSocket(socketPath);
            else
                kestrel.Listen(IPAddress.Loopback, 0);
        });

        await using var app = builder.Build();
        app.Run(async context =>
        {
            if (clearPeer)
                context.Connection.RemoteIpAddress = null;

            var target = context;
            if (ownContextAddress != null)
            {
                // The same three steps as our event handlers.
                target = new DefaultHttpContext();
                target.Request.Headers["ipaddress"] = ownContextAddress;
            }

            var peer = target.Connection.RemoteIpAddress?.ToString() ?? "none";
            await context.Response.WriteAsync($"peer={peer} ip={ClientIpResolver.Resolve(target, Trust)}");
        });

        try
        {
            await app.StartAsync();

            using var handler = new SocketsHttpHandler();
            if (unixSocket)
            {
                handler.ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token);
                    return new NetworkStream(socket, ownsSocket: true);
                };
            }

            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, unixSocket ? "http://localhost/" : app.Urls.Single());
            request.Headers.TryAddWithoutValidation("IpAddress", Forged);
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", Forged);

            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }
        finally
        {
            await app.StopAsync();
            File.Delete(socketPath);
        }
    }
}
