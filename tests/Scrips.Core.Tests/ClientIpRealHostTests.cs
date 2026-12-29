using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task Tcp_WhenAMiddlewareClearsThePeerAndTheConnectionId_ForgedHeadersAreStillIgnored()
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

    [Fact]
    public async Task SignalRLongPolling_OverAUnixSocket_ForgedHeadersAreStillIgnored()
    {
        // SignalR copies the caller's request into a new context: the plain request feature, the caller's headers and,
        // over a Unix socket, no peer address. Only the connection id tells it from a context made by our own code.
        var socketPath = NewSocketPath();
        var seen = new HubResult();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(seen);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath));

        await using var app = builder.Build();
        app.MapHub<ProbeHub>("/hub");
        try
        {
            await app.StartAsync();
            using var client = NewClient(socketPath);
            client.DefaultRequestHeaders.TryAddWithoutValidation("IpAddress", Forged);
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-For", Forged);

            using var negotiated = await client.PostAsync("http://localhost/hub/negotiate?negotiateVersion=1", null);
            negotiated.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await negotiated.Content.ReadAsStringAsync());
            var url = "http://localhost/hub?id=" + json.RootElement.GetProperty("connectionToken").GetString();

            using var firstPoll = await client.GetAsync(url);
            firstPoll.EnsureSuccessStatusCode();
            using var handshake = await client.PostAsync(url, new StringContent("{\"protocol\":\"json\",\"version\":1}\u001e"));
            handshake.EnsureSuccessStatusCode();

            var result = await seen.Value.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("peer=none plain=True header=1.2.3.4 ip=0.0.0.0", result);
            using var closed = await client.DeleteAsync(url);
        }
        finally
        {
            await app.StopAsync();
            File.Delete(socketPath);
        }
    }

    private sealed class HubResult
    {
        public TaskCompletionSource<string> Value { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProbeHub(HubResult seen) : Hub
    {
        public override Task OnConnectedAsync()
        {
            var http = Context.GetHttpContext()!;
            var peer = http.Connection.RemoteIpAddress?.ToString() ?? "none";
            var plain = http.Features.Get<IHttpRequestFeature>()?.GetType() == typeof(HttpRequestFeature);
            seen.Value.TrySetResult($"peer={peer} plain={plain} header={http.Request.Headers["IpAddress"]} ip={ClientIpResolver.Resolve(http, Trust)}");
            return Task.CompletedTask;
        }
    }

    private static string NewSocketPath() => Path.Combine(Path.GetTempPath(), $"ip{Guid.NewGuid():N}"[..14] + ".sock");

    private static HttpClient NewClient(string? socketPath)
    {
        var handler = new SocketsHttpHandler();
        if (socketPath != null)
        {
            handler.ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token);
                return new NetworkStream(socket, ownsSocket: true);
            };
        }

        return new HttpClient(handler);
    }

    private static async Task<string> SendAsync(bool unixSocket, bool clearPeer = false, string? ownContextAddress = null)
    {
        var socketPath = NewSocketPath();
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
            {
                // Only the server's own request feature is left to tell this request from one made by our own code.
                context.Connection.RemoteIpAddress = null;
                context.Connection.Id = "";
            }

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

            using var client = NewClient(unixSocket ? socketPath : null);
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
