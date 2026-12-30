using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using DraCode.KoboldLair.Client;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Client;

/// <summary>
/// The client host's server sockets on Birko's WebSocket proxy (TASK-140), end to end over real Kestrel hosts: the
/// caller's token and Dragon session id reach the server escaped and nothing else of the caller's query does; messages
/// and close statuses relay both ways on both paths; the certificate opt-out holds only in Development.
/// </summary>
public class ServerSocketProxiesTests : IAsyncLifetime
{
    private WebApplication _server = null!;
    private WebApplication _proxy = null!;
    private string _proxyUrl = null!;
    private readonly ConcurrentQueue<(string Path, IQueryCollection Query)> _seen = new();

    public async Task InitializeAsync()
    {
        _server = Build();
        _server.UseWebSockets();
        _server.Map("/{socket}", async (HttpContext context) =>
        {
            _seen.Enqueue((context.Request.Path.Value!, context.Request.Query));
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[256];
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(result.CloseStatus!.Value, result.CloseStatusDescription, CancellationToken.None);
                    return;
                }
                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (text == "expire")
                {
                    await socket.CloseOutputAsync((WebSocketCloseStatus)4001, "token expired", CancellationToken.None);
                    return;
                }
                await socket.SendAsync(Encoding.UTF8.GetBytes(context.Request.Path + ":" + text), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        });
        await _server.StartAsync();

        _proxy = Build();
        _proxy.UseWebSockets();
        ServerSocketProxies.Map(_proxy, Address(_server));
        await _proxy.StartAsync();
        _proxyUrl = Address(_proxy).Replace("http://", "ws://");
    }

    public async Task DisposeAsync()
    {
        await _proxy.DisposeAsync();
        await _server.DisposeAsync();
    }

    private static WebApplication Build()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        return builder.Build();
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    private async Task<ClientWebSocket> ConnectAsync(string pathAndQuery)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(_proxyUrl + pathAndQuery), CancellationToken.None);
        return socket;
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var buffer = new byte[256];
        var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    [Fact]
    public async Task The_callers_token_and_session_id_reach_the_server_escaped_and_nothing_else_does()
    {
        using var socket = await ConnectAsync("/dragon?token=" + Uri.EscapeDataString("a+b/c=&d") +
            "&sessionId=" + Uri.EscapeDataString("s 1&x=y") + "&admin=true");

        _seen.Should().ContainSingle();
        _seen.TryPeek(out var seen);
        seen.Path.Should().Be("/dragon");
        seen.Query["token"].ToString().Should().Be("a+b/c=&d");
        seen.Query["sessionId"].ToString().Should().Be("s 1&x=y", "a reconnect resumes its Dragon session with it (TASK-151)");
        seen.Query.ContainsKey("admin").Should().BeFalse("only the token and the session id are passed on");
        seen.Query.ContainsKey("x").Should().BeFalse();
    }

    [Fact]
    public async Task Without_a_token_the_server_gets_none()
    {
        using var socket = await ConnectAsync("/wyvern");

        _seen.TryPeek(out var seen).Should().BeTrue();
        seen.Path.Should().Be("/wyvern");
        seen.Query.Should().BeEmpty("the host never attaches a token of its own (TASK-119)");
    }

    [Theory]
    [InlineData("/dragon")]
    [InlineData("/wyvern")]
    public async Task Messages_relay_both_ways_and_a_browser_close_reaches_the_server(string path)
    {
        using var socket = await ConnectAsync(path + "?token=t");

        await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);
        (await ReceiveTextAsync(socket)).Should().Be(path + ":hello");

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "user left", CancellationToken.None);
        socket.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        socket.CloseStatusDescription.Should().Be("user left", "the server echoed the browser's close back through the proxy");
    }

    [Fact]
    public async Task A_server_close_reaches_the_browser_with_its_status_and_description()
    {
        using var socket = await ConnectAsync("/dragon?token=t");

        await socket.SendAsync(Encoding.UTF8.GetBytes("expire"), WebSocketMessageType.Text, true, CancellationToken.None);
        var close = await socket.ReceiveAsync(new byte[16], CancellationToken.None);

        close.MessageType.Should().Be(WebSocketMessageType.Close);
        close.CloseStatus.Should().Be((WebSocketCloseStatus)4001);
        close.CloseStatusDescription.Should().Be("token expired");
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("own", null, true)]
    [InlineData("https://site.example.com", null, false)]
    [InlineData("http://localhost:1", null, false)]
    [InlineData("null", null, false)]
    [InlineData("http://site.example.com", "site.example.com", false)] // a site whose name points here
    public async Task Without_sign_in_only_this_hosts_own_pages_open_a_socket(string? origin, string? host, bool opened)
    {
        // TASK-380: the server asks such a socket for nothing, and the proxy hides whose page opened it
        await using var proxy = Build();
        proxy.UseWebSockets();
        ServerSocketProxies.Map(proxy, Address(_server), ownPagesOnly: true);
        await proxy.StartAsync();
        using var socket = new ClientWebSocket();
        if (origin != null) socket.Options.SetRequestHeader("Origin", origin == "own" ? Address(proxy) : origin);
        if (host != null) socket.Options.SetRequestHeader("Host", host);

        var connect = () => socket.ConnectAsync(new Uri(Address(proxy).Replace("http://", "ws://") + "/dragon"), CancellationToken.None);

        if (opened) await connect.Should().NotThrowAsync();
        else (await connect.Should().ThrowAsync<WebSocketException>()).WithMessage("*403*");
        _seen.Should().HaveCount(opened ? 1 : 0);
    }

    [Fact]
    public async Task A_request_that_is_not_a_socket_is_refused()
    {
        using var http = new HttpClient();
        (await http.GetAsync(Address(_proxy) + "/dragon")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_server_whose_certificate_does_not_validate_is_refused()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            selfSigned.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        await using var tlsServer = builder.Build();
        var reached = false;
        tlsServer.UseWebSockets();
        tlsServer.Map("/{socket}", async (HttpContext context) =>
        {
            reached = true;
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        });
        await tlsServer.StartAsync();

        await using var proxy = Build();
        proxy.UseWebSockets();
        ServerSocketProxies.Map(proxy, Address(tlsServer));
        await proxy.StartAsync();

        using var socket = new ClientWebSocket();
        var act = () => socket.ConnectAsync(new Uri(Address(proxy).Replace("http://", "ws://") + "/dragon?token=t"), CancellationToken.None);

        await act.Should().ThrowAsync<WebSocketException>("the proxy refuses a server it cannot validate (502)");
        reached.Should().BeFalse();
    }

    [Theory]
    [InlineData("Development", "true", true)]
    [InlineData("Development", "false", false)]
    [InlineData("Development", null, false)]
    [InlineData("Production", "true", false)]
    [InlineData("Staging", "true", false)]
    [InlineData("Testing", "true", false)]
    public void Invalid_certificates_are_accepted_only_with_the_Development_opt_out(
        string environment, string? optOut, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ServerSocketProxies.AllowInvalidCertificateKey] = optOut })
            .Build();

        ServerSocketProxies.AllowsInvalidCertificate(configuration, new FakeEnvironment(environment))
            .Should().Be(expected);
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
